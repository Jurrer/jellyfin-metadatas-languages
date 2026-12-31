namespace Jellyfin.Plugin.MetadataLanguage.Services;

/// <summary>
/// Outcome of applying metadata language rules to a single item, internal to the plugin.
/// </summary>
internal enum ItemApplyResult
{
    /// <summary>
    /// The item was updated.
    /// </summary>
    Applied,

    /// <summary>
    /// No update was applied (the item was ineligible, already matched, guarded, or a refresh failed).
    /// </summary>
    NoChange,

    /// <summary>
    /// The item was skipped because another application for it was already in flight.
    /// </summary>
    SkippedInFlight
}
