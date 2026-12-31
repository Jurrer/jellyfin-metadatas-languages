using System;
using System.Collections.Generic;
using Jellyfin.Plugin.MetadataLanguage.Configuration;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.MetadataLanguage.Services;

/// <summary>
/// Pure rule evaluator that determines the target metadata language for an item.
/// </summary>
public static class MetadataLanguageResolver
{
    /// <summary>
    /// Normalizes a language tag or ISO code to a lowercase base ISO 639-1 code when possible.
    /// Region subtags are always stripped (including regional codes such as "pt-br" in Jellyfin
    /// cultures), so "pt-BR", "pt_BR", "pt-br", "por", and "pt" all normalize to "pt", and
    /// "zh-CN", "zh-TW", "zho", and "zh" all normalize to "zh".
    /// </summary>
    /// <param name="language">The language code or tag to normalize.</param>
    /// <param name="localizationManager">Optional localization manager for ISO 639-2/name resolution.</param>
    /// <returns>The normalized lowercase base language code, or an empty string if unset.</returns>
    public static string NormalizeLanguage(string? language, ILocalizationManager? localizationManager = null)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return string.Empty;
        }

        var trimmed = language.Trim();
        var culture = localizationManager?.FindLanguageInfo(trimmed);
        if (!string.IsNullOrEmpty(culture?.TwoLetterISOLanguageName))
        {
            return ExtractBaseLanguage(culture.TwoLetterISOLanguageName);
        }

        var separatorIndex = trimmed.IndexOfAny(['-', '_']);
        var baseTag = separatorIndex > 0 ? trimmed[..separatorIndex] : trimmed;

        if (separatorIndex > 0)
        {
            culture = localizationManager?.FindLanguageInfo(baseTag);
            if (!string.IsNullOrEmpty(culture?.TwoLetterISOLanguageName))
            {
                return ExtractBaseLanguage(culture.TwoLetterISOLanguageName);
            }
        }

        return ExtractBaseLanguage(trimmed);
    }

    /// <summary>
    /// Normalizes a preferred metadata language tag, preserving valid regional variants
    /// (e.g. "pt-br", "zh-cn", "zh-tw", "es-419") that Jellyfin supports as preferred languages.
    /// Underscores are canonicalized to hyphens before lookup. When a localization manager is
    /// present and the regional tag is unknown, the region subtag is stripped (e.g. "PL-PL" becomes "pl");
    /// without a localization manager the canonicalized tag is returned lowercased as-is.
    /// </summary>
    /// <param name="language">The preferred language code or tag to normalize.</param>
    /// <param name="localizationManager">Optional localization manager for ISO 639-2/name resolution.</param>
    /// <returns>The normalized lowercase preferred language code, or an empty string if unset.</returns>
    public static string NormalizePreferredLanguage(string? language, ILocalizationManager? localizationManager = null)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return string.Empty;
        }

        var canonical = language.Trim().Replace('_', '-');
        var culture = localizationManager?.FindLanguageInfo(canonical);
        if (!string.IsNullOrEmpty(culture?.TwoLetterISOLanguageName))
        {
            return culture.TwoLetterISOLanguageName.ToLowerInvariant();
        }

        if (localizationManager is null)
        {
            return canonical.ToLowerInvariant();
        }

        var separatorIndex = canonical.IndexOf('-', StringComparison.Ordinal);
        if (separatorIndex <= 0)
        {
            return canonical.ToLowerInvariant();
        }

        var baseTag = canonical[..separatorIndex];
        var baseCulture = localizationManager.FindLanguageInfo(baseTag);
        if (!string.IsNullOrEmpty(baseCulture?.TwoLetterISOLanguageName))
        {
            return ExtractBaseLanguage(baseCulture.TwoLetterISOLanguageName);
        }

        return baseTag.ToLowerInvariant();
    }

    /// <summary>
    /// Evaluates whether an item's preferred metadata language should be updated and refreshed.
    /// </summary>
    /// <param name="originalLanguage">The item's original language (e.g. from TMDB or NFO).</param>
    /// <param name="currentExplicitLanguage">The item's explicit <c>PreferredMetadataLanguage</c>.</param>
    /// <param name="currentEffectiveLanguage">The item's current effective preferred metadata language.</param>
    /// <param name="inheritedLibraryLanguage">The language the item inherits when no explicit language is set.</param>
    /// <param name="configuration">The plugin configuration.</param>
    /// <param name="localizationManager">Optional localization manager for language normalization.</param>
    /// <returns>A <see cref="LanguageDecision"/> describing any required update and refresh.</returns>
    public static LanguageDecision Evaluate(
        string? originalLanguage,
        string? currentExplicitLanguage,
        string? currentEffectiveLanguage,
        string? inheritedLibraryLanguage,
        PluginConfiguration configuration,
        ILocalizationManager? localizationManager = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var normalizedOriginal = NormalizeLanguage(originalLanguage, localizationManager);
        if (string.IsNullOrEmpty(normalizedOriginal))
        {
            return LanguageDecision.NoChange;
        }

        var keepOriginalSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (configuration.OriginalLanguages is not null)
        {
            foreach (var lang in configuration.OriginalLanguages)
            {
                var normalized = NormalizeLanguage(lang, localizationManager);
                if (!string.IsNullOrEmpty(normalized))
                {
                    keepOriginalSet.Add(normalized);
                }
            }
        }

        // No keep languages configured: the plugin is inactive and must not fall back to DefaultLanguage.
        if (keepOriginalSet.Count == 0)
        {
            return LanguageDecision.NoChange;
        }

        // Matching is by base language (normalizedOriginal), but the kept target preserves a
        // valid regional variant of the original language (e.g. "zh-tw" kept under "zh",
        // "pt-br" under "pt") instead of collapsing it to the base code.
        string targetLanguage;
        if (keepOriginalSet.Contains(normalizedOriginal))
        {
            targetLanguage = localizationManager is not null
                ? NormalizePreferredLanguage(originalLanguage, localizationManager)
                : normalizedOriginal;
            if (string.IsNullOrEmpty(targetLanguage))
            {
                targetLanguage = normalizedOriginal;
            }
        }
        else
        {
            targetLanguage = NormalizePreferredLanguage(configuration.DefaultLanguage, localizationManager);
        }

        var normalizedCurrentExplicit = NormalizePreferredLanguage(currentExplicitLanguage, localizationManager);
        var normalizedCurrentEffective = NormalizePreferredLanguage(currentEffectiveLanguage, localizationManager);
        var normalizedInherited = NormalizePreferredLanguage(inheritedLibraryLanguage, localizationManager);

        // When targetLanguage is empty, the user wants non-matching items to inherit the library/server default.
        if (string.IsNullOrEmpty(targetLanguage))
        {
            if (string.IsNullOrEmpty(normalizedCurrentExplicit))
            {
                return LanguageDecision.NoChange;
            }

            var effectiveChanged = !string.Equals(normalizedCurrentEffective, normalizedInherited, StringComparison.OrdinalIgnoreCase);
            return new LanguageDecision(
                NeedsSave: true,
                NeedsRefresh: effectiveChanged,
                TargetPreferredLanguage: string.Empty,
                EffectiveLanguage: normalizedInherited);
        }

        // If the item already effectively uses the target language, avoid redundant saves and refreshes.
        if (string.Equals(normalizedCurrentEffective, targetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return LanguageDecision.NoChange;
        }

        // If the target language is exactly what the item would inherit anyway, clear the
        // explicit override instead of redundantly writing the inherited default.
        if (string.Equals(targetLanguage, normalizedInherited, StringComparison.OrdinalIgnoreCase))
        {
            return new LanguageDecision(
                NeedsSave: true,
                NeedsRefresh: true,
                TargetPreferredLanguage: string.Empty,
                EffectiveLanguage: normalizedInherited);
        }

        return new LanguageDecision(
            NeedsSave: true,
            NeedsRefresh: true,
            TargetPreferredLanguage: targetLanguage,
            EffectiveLanguage: targetLanguage);
    }

    private static string ExtractBaseLanguage(string languageTag)
    {
        var separatorIndex = languageTag.IndexOfAny(['-', '_']);
        var baseTag = separatorIndex > 0 ? languageTag[..separatorIndex] : languageTag;
        return baseTag.ToLowerInvariant();
    }
}
