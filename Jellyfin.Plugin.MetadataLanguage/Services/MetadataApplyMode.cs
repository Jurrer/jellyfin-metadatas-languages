namespace Jellyfin.Plugin.MetadataLanguage.Services;

/// <summary>
/// Indicates how metadata language rules should be applied to an item.
/// </summary>
public enum MetadataApplyMode
{
    /// <summary>
    /// Applies rules automatically and enforces the re-apply guard. Awaits the metadata refresh directly
    /// (rolling back the language change if the refresh fails) and records a guard entry only on success.
    /// </summary>
    Automatic,

    /// <summary>
    /// Applies rules manually, bypasses the re-apply guard, and clears any existing guard entry at the start
    /// of the pass (even when no change is needed or the pass fails). Awaits the metadata refresh directly,
    /// rolling back the language change if the refresh fails.
    /// </summary>
    Manual
}
