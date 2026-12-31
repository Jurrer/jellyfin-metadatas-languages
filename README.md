# Jellyfin Metadata Language Plugin

> Automatically control per-item metadata languages in Jellyfin based on each movie or series' original language.

Designed for multi-language households — for example, keeping Polish movies and TV shows in Polish while displaying all other titles in English (or your library/server default).

## Features

- **Original-language matching** — Reads each movie or series' native `OriginalLanguage` (populated by a metadata provider such as TMDB) to set `PreferredMetadataLanguage`. In Jellyfin 12.x, a local NFO `<language>` element sets `PreferredMetadataLanguage`, not `OriginalLanguage`; newer Jellyfin versions or plugins that populate `OriginalLanguage` from NFOs also work.
- **Safe, opt-in defaults** — No libraries or languages are selected out of the box, so nothing is modified until you explicitly configure both.
- **Automatic & on-demand updates** — Applies rules automatically when items are added or updated, or across existing libraries via a scheduled task.
- **No redundant overrides** — When a language change targets the language already inherited from the library/server, the plugin clears the explicit override instead of writing the default redundantly. When **Default metadata language** is set to *Use library / server default*, existing explicit overrides on non-kept items are cleared without refreshing if the effective language already matches; existing redundant overrides whose effective language already matches a non-empty default are left untouched by Apply (use **Clear Overrides in Library** to clear them). A **Clear Overrides in Library** button (and the **Clear metadata language overrides** scheduled task) clears all explicit per-item overrides on movies and series in the selected libraries, including manually set ones (respecting **Skip items with locked metadata**; seasons and episodes with manual per-item overrides are not cleared), and refreshes items whose effective language changed.
- **Regional language support** — Matches kept languages by base code while preserving valid regional variants (e.g. keeping `pt` preserves `pt-br`, keeping `zh` preserves `zh-tw`), and supports regional codes as the fallback default.
- **Optional artwork refresh** — Optionally refreshes posters and logos to match the new metadata language.
- **Metadata & loop safeguards** — Respects locked items and per-field locks, rolls back on refresh failure, and guards against NFO conflicts or oscillating provider updates.

## Requirements

- **Jellyfin 12.0+** (uses `BaseItem.OriginalLanguage`)
- A metadata provider that populates each item's original language (such as TMDB). In Jellyfin 12.x, local NFO `<language>` sets `PreferredMetadataLanguage`, not `OriginalLanguage`; newer Jellyfin versions or plugins that populate `OriginalLanguage` from NFOs also work.
- **.NET 10 SDK** (to build from source)

## Installation

### Recommended: Jellyfin plugin repository

Add this plugin's repository once, then install (and receive updates) from Jellyfin itself:

1. Open **Dashboard → Plugins → Repositories** and add a repository:
   - **Name:** `Metadata Language` (any name works)
   - **Repository URL:** `https://raw.githubusercontent.com/Jurrer/jellyfin-metadatas-languages/main/manifest.json`
2. Go to **Dashboard → Plugins → Catalog**, find **Metadata Language**, and click **Install**.
3. Restart Jellyfin, then configure it under **Dashboard → Plugins → Metadata Language** (see [Configuration](#configuration) below).

New releases are added to the same repository automatically, so updates appear in **Dashboard → Plugins → Catalog** — no manual re-download needed.

### Alternative: manual zip install

1. Download the plugin zip from the [latest GitHub Release](https://github.com/Jurrer/jellyfin-metadatas-languages/releases), and unzip its contents into the target folder below (create it if it does not exist):

   ```text
   <jellyfin-config>/plugins/MetadataLanguage/
   ```

2. Restart Jellyfin.

### Alternative: build from source

```bash
dotnet build -c Release
```

Copy `Jellyfin.Plugin.MetadataLanguage/bin/Release/net10.0/Jellyfin.Plugin.MetadataLanguage.dll` into `<jellyfin-config>/plugins/MetadataLanguage/` (create it if it does not exist), then restart Jellyfin.

## Configuration

Open **Dashboard → Plugins → Metadata Language**.

| Setting | Default | Description |
| --- | --- | --- |
| **Libraries** | *None selected* | Movie, TV Show, or Mixed libraries managed by the plugin. Nothing is modified until at least one library is selected. |
| **Default metadata language** | `English (en)` | Fallback language for items whose original language is not kept. Choose *Use library / server default* to clear per-item overrides and inherit the library or server language. |
| **Keep original language for** | *Empty* | Languages that should stay in their original metadata language (e.g. `Polish (pl)`). Leaving this empty keeps the plugin inactive. |
| **Apply automatically when items are added or updated** | Enabled | Automatically evaluates newly scanned or updated movies and series once their original language is available. |
| **Refresh images when language changes** | Disabled | Also replaces posters and logos with artwork in the new metadata language. |
| **Skip items with locked metadata** | Enabled | Skips items that have full metadata locking enabled. If unchecked, `PreferredMetadataLanguage` is updated, but Jellyfin core still does not run metadata providers on locked items themselves until unlocked (unlocked seasons and episodes of a locked series still refresh). |

Use **Save** to store settings for future updates, or **Save & Apply to Library Now** to save and immediately run the **Apply metadata language rules** scheduled task across your selected libraries. Use **Clear Overrides in Library** (after confirming) to save and immediately run the **Clear metadata language overrides** scheduled task, which clears all explicit per-item preferred metadata language overrides — including manually set ones — on movies and series in the selected libraries (seasons and episodes with manual per-item overrides are not cleared) so items inherit the library or server default, refreshing items whose effective language changed. Clearing does not require any languages to be kept, and respects **Skip items with locked metadata**.

> [!TIP]
> **Example setup:** Select your *Movies* and *Shows* libraries, leave **Default metadata language** set to *English (en)*, add *Polish (pl)* under **Keep original language for**, and click **Save & Apply to Library Now**.

> [!NOTE]
> **Manually using Jellyfin's per-item language override field?** This plugin is intentionally simple: it derives one target language per item from the settings above (**Keep original language for** vs. **Default metadata language**) and applies it library-wide, overwriting any manually set per-item override in selected libraries (unless **Skip items with locked metadata** is enabled and the item is locked). When the language changes, the metadata refresh updates all unlocked provider-managed fields to that configured language — there is no per-item or per-field language exception.

### Scheduled Task

You can also run or schedule library-wide passes manually under **Dashboard → Scheduled Tasks → Library → Apply metadata language rules**. The task has no default schedule triggers and bypasses the automatic re-apply guard when run manually.

Similarly, **Dashboard → Scheduled Tasks → Library → Clear metadata language overrides** (or the **Clear Overrides in Library** button on the plugin settings page) clears every explicit per-item preferred metadata language override on movies and series in the selected libraries — including overrides set manually or before a language was removed from **Keep original language for** (seasons and episodes with manual per-item overrides are not cleared) — so items inherit the library or server default (respecting **Skip items with locked metadata**). It refreshes only items whose effective language actually changes, and has no default schedule triggers.

## How It Works

When at least one library and at least one language in **Keep original language for** are configured, the plugin evaluates each non-virtual Movie and TV Series as follows:

1. Reads `OriginalLanguage` from the item. Items without an original language are skipped.
2. Normalizes ISO 639-1, ISO 639-2, and regional tags against Jellyfin's localization database.
3. Determines the target `PreferredMetadataLanguage`:
   - If the item's base original language is in **Keep original language for**, sets `PreferredMetadataLanguage` to the item's original language (preserving valid regional variants).
   - Otherwise, sets `PreferredMetadataLanguage` to **Default metadata language** (or clears the explicit override if set to *Use library / server default*). If that target equals the language the item would inherit from its library/server anyway, the explicit override is cleared instead of writing the redundant default. When **Default metadata language** is *Use library / server default*, existing explicit overrides on non-kept items are cleared without refreshing if the effective language already matches. Existing redundant overrides whose effective language already matches a non-empty default are left untouched by Apply — use **Clear Overrides in Library** to clear them.
4. Refreshes metadata from your configured providers **only when the effective language actually changes** (clearing a redundant explicit override when the effective language already matches still saves the cleared field without refreshing).

**Example** (`Default = en`, `Keep original language for = pl, pt`):

| Item Original Language | Resulting `PreferredMetadataLanguage` | Refreshes Metadata? |
| --- | --- | --- |
| `pl` | `pl` | Only if effective language was not `pl` |
| `pt-BR` | `pt-br` | Only if effective language was not `pt-br` |
| `ja` | *(empty — inherits `en`)* | Only if effective language was not `en` |
| *(empty)* | *(unchanged)* | No |

> [!IMPORTANT]
> When an item's language changes, the metadata refresh replaces unlocked provider-managed fields (`RemoveOldMetadata = false`), so manual edits to unlocked fields will be overwritten. Use per-field locks (*Locked Fields*) to protect specific fields, or enable full metadata locking together with **Skip items with locked metadata**.

### Edge Cases & Safeguards

- **TV series** — Seasons and episodes without an explicit per-item language override inherit the series language and refresh automatically. Changing a series' language triggers a refresh of the series along with all its seasons and episodes, which can take time on large TV libraries.
- **Local NFO files** — NFO `<language>` conflicts primarily occur when clearing overrides to inherit the library/server default (or if a custom provider overwrites `PreferredMetadataLanguage`). If a conflicting value is re-merged during refresh, the plugin restores the target language (post-refresh restore), logs a warning, and suppresses repeated automatic re-applications for 10 minutes to avoid refresh loops.
- **Provider failures & corrections** — If a metadata/image provider refresh fails or throws, `PreferredMetadataLanguage` is rolled back to its previous value so a subsequent retry/scan can re-apply it (rollback restores the language field and does not undo partial metadata already merged before failure). If a refresh updates `OriginalLanguage` to a different language, the plugin re-evaluates and applies the updated target (capped at two passes to prevent loops).

## Development

Build and run the unit test suite (requires .NET 10 SDK):

```bash
dotnet build -c Release
dotnet test
```

### Release

CI (`.github/workflows/build.yaml`) runs on every push/pull request to `main`: it verifies that the version in `build.yaml` matches `Directory.Build.props`, then builds, tests (181 tests), packages the plugin with JPRM, and uploads the zip as a workflow artifact.

To cut a release:

1. Bump **both** `Directory.Build.props` (`Version`/`AssemblyVersion`/`FileVersion`) and `build.yaml` (`version`, plus `changelog`) to the same four-part version, e.g. `1.1.0.0`. CI fails if they disagree.
2. Commit, then tag and push the tag (three-part tags are padded with `.0`):

   ```bash
   git tag v1.1.0
   git push origin v1.1.0
   ```

3. `.github/workflows/release.yaml` re-checks tag ↔ `build.yaml` ↔ `Directory.Build.props`, rebuilds, retests, packages, and creates a GitHub Release containing the plugin zip plus `.md5`/`.sha256` checksums. Re-pushing an existing tag replaces the release assets. Afterwards it updates `manifest.json` (the Jellyfin plugin repository manifest served from `main`) with the new version's download URL and MD5 checksum and commits it back to `main`, so repository installs pick the release up automatically — don't edit `manifest.json` by hand for a release.

## License

This project is licensed under the GNU General Public License v3.0 (GPLv3). See [LICENSE](LICENSE) for details.
