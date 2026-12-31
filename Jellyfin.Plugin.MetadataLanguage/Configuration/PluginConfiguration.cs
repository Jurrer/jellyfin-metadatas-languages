using System.Diagnostics.CodeAnalysis;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MetadataLanguage.Configuration;

/// <summary>
/// Plugin configuration for Metadata Language.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        EnabledLibraries = [];
        DefaultLanguage = "en";
        OriginalLanguages = [];
        ApplyOnItemUpdate = true;
        RefreshImages = false;
        SkipLockedItems = true;
    }

    /// <summary>
    /// Gets or sets the IDs of libraries to which metadata language rules are applied.
    /// Empty by default so no libraries are modified until explicitly selected.
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Required for XML and JSON plugin configuration serialization.")]
    public string[] EnabledLibraries { get; set; }

    /// <summary>
    /// Gets or sets the default fallback metadata language (ISO 639-1 code, e.g. "en") for items whose original language is not kept.
    /// Only applied when <see cref="OriginalLanguages"/> is not empty; leave empty to inherit the library or server default language.
    /// </summary>
    public string DefaultLanguage { get; set; }

    /// <summary>
    /// Gets or sets the ISO 639-1 language codes for which items should keep their original metadata language.
    /// When empty, the plugin makes no changes to any item.
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Required for XML and JSON plugin configuration serialization.")]
    public string[] OriginalLanguages { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether rules are applied automatically when movies or series are added or updated.
    /// </summary>
    public bool ApplyOnItemUpdate { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether item images should also be refreshed when the metadata language changes.
    /// </summary>
    public bool RefreshImages { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether items with locked metadata should be skipped.
    /// </summary>
    public bool SkipLockedItems { get; set; }
}
