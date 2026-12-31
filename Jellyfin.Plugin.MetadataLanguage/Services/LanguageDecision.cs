namespace Jellyfin.Plugin.MetadataLanguage.Services;

/// <summary>
/// Represents the computed metadata language action for a library item.
/// </summary>
/// <param name="NeedsSave">Whether the item's preferred metadata language should be updated and saved.</param>
/// <param name="NeedsRefresh">Whether the item's metadata should be refreshed from providers.</param>
/// <param name="TargetPreferredLanguage">The value to assign to <c>PreferredMetadataLanguage</c>.</param>
/// <param name="EffectiveLanguage">The resulting effective metadata language.</param>
public readonly record struct LanguageDecision(
    bool NeedsSave,
    bool NeedsRefresh,
    string TargetPreferredLanguage,
    string EffectiveLanguage)
{
    /// <summary>
    /// Gets a decision indicating that no changes are required.
    /// </summary>
    public static LanguageDecision NoChange => new(false, false, string.Empty, string.Empty);
}
