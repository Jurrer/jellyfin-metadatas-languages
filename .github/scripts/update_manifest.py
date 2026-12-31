#!/usr/bin/env python3
"""Upsert a release into the Jellyfin plugin repository manifest (manifest.json).

Reads meta.json from the packaged plugin zip (name/guid/description/owner/
category/version/targetAbi/changelog/timestamp), computes the zip's MD5
(Jellyfin verifies install downloads against this checksum), and points the
matching version entry at the GitHub Release asset. Re-running for the same
version replaces that entry instead of duplicating it.
"""

import argparse
import hashlib
import json
import zipfile
from pathlib import Path


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--zip", required=True, help="Packaged plugin zip (contains meta.json)")
    parser.add_argument("--tag", required=True, help="Release tag, e.g. v1.1.0")
    parser.add_argument("--repository", required=True, help="owner/repo, e.g. Jurrer/jellyfin-metadatas-languages")
    parser.add_argument("--manifest", default="manifest.json", help="Manifest file to update")
    args = parser.parse_args()

    zip_path = Path(args.zip)
    with zipfile.ZipFile(zip_path) as archive:
        meta = json.loads(archive.read("meta.json"))

    checksum = hashlib.md5(zip_path.read_bytes()).hexdigest()
    version_entry = {
        "version": meta["version"],
        "changelog": meta.get("changelog", "").strip(),
        "targetAbi": meta.get("targetAbi", ""),
        "sourceUrl": f"https://github.com/{args.repository}/releases/download/{args.tag}/{zip_path.name}",
        "checksum": checksum,
        "timestamp": meta.get("timestamp", ""),
    }

    manifest_path = Path(args.manifest)
    manifest = json.loads(manifest_path.read_text()) if manifest_path.exists() else []

    plugin = next((p for p in manifest if p.get("guid", "").lower() == meta["guid"].lower()), None)
    if plugin is None:
        plugin = {"guid": meta["guid"], "versions": []}
        manifest.append(plugin)

    for field in ("guid", "name", "description", "overview", "owner", "category"):
        if meta.get(field):
            plugin[field] = meta[field].strip() if isinstance(meta[field], str) else meta[field]

    versions = plugin.setdefault("versions", [])
    for index, existing in enumerate(versions):
        if existing.get("version") == version_entry["version"]:
            versions[index] = version_entry
            break
    else:
        versions.insert(0, version_entry)

    # Stable key order matching Jellyfin's own repository manifests.
    ordered = [
        {
            "guid": p.get("guid", ""),
            "name": p.get("name", ""),
            "description": p.get("description", ""),
            "overview": p.get("overview", ""),
            "owner": p.get("owner", ""),
            "category": p.get("category", ""),
            "versions": p.get("versions", []),
        }
        for p in manifest
    ]
    manifest_path.write_text(json.dumps(ordered, indent=4) + "\n")
    print(f"{plugin['name']} {version_entry['version']}: {version_entry['sourceUrl']} (md5 {checksum})")


if __name__ == "__main__":
    main()
