using Jellyfin.Plugin.MetadataLanguage.Configuration;
using Jellyfin.Plugin.MetadataLanguage.Services;
using MediaBrowser.Model.Globalization;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.MetadataLanguage.Tests;

public class MetadataLanguageResolverTests
{
    [Fact]
    public void Evaluate_MatchingOriginalLanguage_SetsOriginalLanguageAndRefreshes()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pl",
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("pl", decision.TargetPreferredLanguage);
        Assert.Equal("pl", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_MatchingOriginalLanguage_AlreadySet_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pl",
            currentExplicitLanguage: "pl",
            currentEffectiveLanguage: "pl",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
    }

    [Fact]
    public void Evaluate_NonMatchingLanguage_AlreadyEffectiveDefault_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
    }

    [Fact]
    public void Evaluate_NonMatchingLanguage_PreviouslySetToRemovedOriginal_ClearsRedundantDefaultAndRefreshes()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "fr",
            currentEffectiveLanguage: "fr",
            inheritedLibraryLanguage: "en",
            configuration: config);

        // The plugin default "en" is exactly what the item already inherits, so the
        // explicit override is cleared instead of redundantly rewritten as "en".
        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal("en", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_NonMatchingLanguage_LibraryDefaultDiffersFromPluginDefault_SetsDefaultAndRefreshes()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "ja",
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "pl",
            inheritedLibraryLanguage: "pl",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("en", decision.TargetPreferredLanguage);
        Assert.Equal("en", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_InheritLibraryDefault_ClearsExplicitLanguageAndRefreshesWhenEffectiveDiffers()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = string.Empty,
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "fr",
            currentEffectiveLanguage: "fr",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal("en", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_InheritLibraryDefault_ClearsExplicitWithoutRefreshWhenEffectiveMatches()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = string.Empty,
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "en",
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
    }

    [Fact]
    public void Evaluate_InheritLibraryDefault_NoExplicitLanguage_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = string.Empty,
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Evaluate_MissingOriginalLanguage_ReturnsNoChange(string? originalLanguage)
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: originalLanguage,
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
    }

    [Fact]
    public void Evaluate_EmptyOriginalLanguages_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = []
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pl",
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "de",
            inheritedLibraryLanguage: "de",
            configuration: config);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
    }

    [Fact]
    public void Evaluate_NullOriginalLanguages_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = null!
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pl",
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "de",
            inheritedLibraryLanguage: "de",
            configuration: config);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
    }

    [Fact]
    public void NormalizeLanguage_HandlesThreeLetterCodesAndRegionTags()
    {
        var localization = new Mock<ILocalizationManager>();
        localization
            .Setup(m => m.FindLanguageInfo("pol"))
            .Returns(new CultureDto("Polish", "Polish", "pl", ["pol"]));
        localization
            .Setup(m => m.FindLanguageInfo("pl"))
            .Returns(new CultureDto("Polish", "Polish", "pl", ["pol"]));

        Assert.Equal("pl", MetadataLanguageResolver.NormalizeLanguage("pol", localization.Object));
        Assert.Equal("pl", MetadataLanguageResolver.NormalizeLanguage("PL-PL", localization.Object));
        Assert.Equal("en", MetadataLanguageResolver.NormalizeLanguage("en_US", localization.Object));
        Assert.Equal(string.Empty, MetadataLanguageResolver.NormalizeLanguage("  ", localization.Object));
    }

    [Theory]
    [InlineData("pt-BR", "pt")]
    [InlineData("pt_BR", "pt")]
    [InlineData("pt-br", "pt")]
    [InlineData("pt-pt", "pt")]
    [InlineData("pt", "pt")]
    [InlineData("por", "pt")]
    [InlineData("zh-CN", "zh")]
    [InlineData("zh-TW", "zh")]
    [InlineData("zh-cn", "zh")]
    [InlineData("zh-tw", "zh")]
    [InlineData("zho", "zh")]
    [InlineData("zh", "zh")]
    [InlineData("es-419", "es")]
    [InlineData("spa", "es")]
    [InlineData("es-ES", "es")]
    public void NormalizeLanguage_RegionalAndThreeLetterCodes_ReturnBaseLanguage(string language, string expected)
    {
        var localization = CreateRegionalLocalizationManager();

        Assert.Equal(expected, MetadataLanguageResolver.NormalizeLanguage(language, localization));
    }

    [Theory]
    [InlineData("pt-BR", "pt-br")]
    [InlineData("pt_BR", "pt-br")]
    [InlineData("pt-br", "pt-br")]
    [InlineData("pt-pt", "pt-pt")]
    [InlineData("pt", "pt")]
    [InlineData("por", "pt")]
    [InlineData("zh-CN", "zh-cn")]
    [InlineData("zh-TW", "zh-tw")]
    [InlineData("zho", "zh")]
    [InlineData("zh", "zh")]
    [InlineData("es-419", "es-419")]
    [InlineData("PL-PL", "pl")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void NormalizePreferredLanguage_PreservesValidRegionalCodesAndStripsUnknownRegions(string? language, string expected)
    {
        var localization = CreateRegionalLocalizationManager();

        Assert.Equal(expected, MetadataLanguageResolver.NormalizePreferredLanguage(language, localization));
    }

    [Fact]
    public void Evaluate_KeepBasePt_MatchesRegionalPtBrOriginal()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pt"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pt-br",
            currentExplicitLanguage: "en",
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("pt-br", decision.TargetPreferredLanguage);
        Assert.Equal("pt-br", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_KeepRegionalPtBr_MatchesBasePtOriginal()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pt-br"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pt",
            currentExplicitLanguage: "en",
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("pt", decision.TargetPreferredLanguage);
        Assert.Equal("pt", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_NonMatchingRegionalDefault_IsPreservedAsTarget()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "pt-br",
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "de",
            currentEffectiveLanguage: "de",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("pt-br", decision.TargetPreferredLanguage);
        Assert.Equal("pt-br", decision.EffectiveLanguage);
    }

    [Theory]
    [InlineData("pt-br")]
    [InlineData("zh-cn")]
    [InlineData("zh-tw")]
    [InlineData("es-419")]
    public void Evaluate_NonMatchingRegionalDefaults_ArePreserved(string defaultLanguage)
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = defaultLanguage,
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "de",
            currentEffectiveLanguage: "de",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(defaultLanguage, decision.TargetPreferredLanguage);
        Assert.Equal(defaultLanguage, decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_SwitchingBasePtToRegionalPtBrDefault_TriggersSaveAndRefresh()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "pt-br",
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "pt",
            currentEffectiveLanguage: "pt",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("pt-br", decision.TargetPreferredLanguage);
    }

    [Fact]
    public void Evaluate_SwitchingRegionalPtBrToBasePtDefault_TriggersSaveAndRefresh()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "pt",
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "pt-br",
            currentEffectiveLanguage: "pt-br",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("pt", decision.TargetPreferredLanguage);
    }

    [Fact]
    public void Evaluate_SwitchingZhCnToZhTwDefault_TriggersSaveAndRefresh()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "zh-tw",
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "zh-cn",
            currentEffectiveLanguage: "zh-cn",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("zh-tw", decision.TargetPreferredLanguage);
    }

    [Fact]
    public void Evaluate_AlreadyEffectiveRegionalDefault_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "pt-br",
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "pt-br",
            currentEffectiveLanguage: "pt-br",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
    }

    [Fact]
    public void Evaluate_KeptRegionalOriginalWithRegionalEffective_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pt"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pt-br",
            currentExplicitLanguage: "pt-br",
            currentEffectiveLanguage: "pt-br",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
    }

    [Fact]
    public void Evaluate_KeptRegionalOriginalWithBaseEffective_TriggersSaveToRegional()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pt"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pt-br",
            currentExplicitLanguage: "pt",
            currentEffectiveLanguage: "pt",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("pt-br", decision.TargetPreferredLanguage);
        Assert.Equal("pt-br", decision.EffectiveLanguage);
    }

    [Theory]
    [InlineData("zh", "zh-tw", "zh-tw")]
    [InlineData("pt", "pt_BR", "pt-br")]
    [InlineData("pl", "PL-PL", "pl")]
    [InlineData("zh", "zh", "zh")]
    [InlineData("pt", "por", "pt")]
    [InlineData("pl", "pol", "pl")]
    public void Evaluate_KeptOriginal_PreservesValidRegionalVariant(string keepLanguage, string originalLanguage, string expectedTarget)
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = [keepLanguage]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: originalLanguage,
            currentExplicitLanguage: "en",
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(expectedTarget, decision.TargetPreferredLanguage);
        Assert.Equal(expectedTarget, decision.EffectiveLanguage);
    }

    [Theory]
    [InlineData("pt-br", "pt")]
    [InlineData("PL-PL", "pl")]
    // "en_US" targets the base "en", which equals the inherited language in this test,
    // so the redundant explicit override is cleared instead of written as "en".
    [InlineData("en_US", "")]
    public void Evaluate_KeptOriginal_WithoutLocalizationManager_UsesBaseLanguage(string originalLanguage, string expectedTarget)
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pt", "pl", "en"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: originalLanguage,
            currentExplicitLanguage: "fr",
            currentEffectiveLanguage: "fr",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.Equal(expectedTarget, decision.TargetPreferredLanguage);
    }

    [Fact]
    public void Evaluate_InheritWithRegionalInheritedLanguage_PreservesInheritedEffectiveLanguage()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = string.Empty,
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "pt-br",
            currentEffectiveLanguage: "pt-br",
            inheritedLibraryLanguage: "zh-cn",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal("zh-cn", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_RemovedKeepLanguageWithPluginDefaultEqualToLibraryDefault_ClearsPolishOverride()
    {
        // Library default is "en" and the plugin DefaultLanguage is also "en"; "pl" has
        // been removed from OriginalLanguages (another language such as "ja" may remain).
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["ja"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pl",
            currentExplicitLanguage: "pl",
            currentEffectiveLanguage: "pl",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal("en", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_TargetEqualsInheritedButAlreadyEffective_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "en",
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config);

        // Already effectively using the target language: no redundant write to clear it.
        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal(string.Empty, decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_TargetEqualsInheritedWithoutExplicit_ReturnsNoChange()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: null,
            currentEffectiveLanguage: "en",
            inheritedLibraryLanguage: "en",
            configuration: config);

        Assert.False(decision.NeedsSave);
        Assert.False(decision.NeedsRefresh);
    }

    [Fact]
    public void Evaluate_TargetMatchesInheritedCaseInsensitively_ClearsOverride()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "EN",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "pl",
            currentEffectiveLanguage: "pl",
            inheritedLibraryLanguage: "En",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal("en", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_KeptOriginalEqualsInherited_ClearsOverrideInsteadOfWritingIt()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "pl",
            currentExplicitLanguage: "de",
            currentEffectiveLanguage: "de",
            inheritedLibraryLanguage: "pl",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal("pl", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_TargetEqualsRegionalInherited_ClearsOverrideAndPreservesInheritedEffectiveLanguage()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "pt-br",
            OriginalLanguages = ["pl"]
        };
        var localization = CreateRegionalLocalizationManager();

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "de",
            currentEffectiveLanguage: "de",
            inheritedLibraryLanguage: "pt-BR",
            configuration: config,
            localizationManager: localization);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal(string.Empty, decision.TargetPreferredLanguage);
        Assert.Equal("pt-br", decision.EffectiveLanguage);
    }

    [Fact]
    public void Evaluate_TargetDiffersFromInherited_WritesExplicitTarget()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };

        var decision = MetadataLanguageResolver.Evaluate(
            originalLanguage: "fr",
            currentExplicitLanguage: "fr",
            currentEffectiveLanguage: "fr",
            inheritedLibraryLanguage: "de",
            configuration: config);

        Assert.True(decision.NeedsSave);
        Assert.True(decision.NeedsRefresh);
        Assert.Equal("en", decision.TargetPreferredLanguage);
        Assert.Equal("en", decision.EffectiveLanguage);
    }

    private static ILocalizationManager CreateRegionalLocalizationManager()
    {
        var localization = new Mock<ILocalizationManager>();

        // Mirrors the real manager's case-insensitive lookup, including regional variants
        // whose TwoLetterISOLanguageName carries a region subtag (pt-br, zh-cn, es-419, ...).
        localization
            .Setup(m => m.FindLanguageInfo(It.IsAny<string>()))
            .Returns((string language) => language.Replace('_', '-').ToLowerInvariant() switch
            {
                "pt-br" => new CultureDto("pt-br", "Portuguese (Brazil)", "pt-br", ["pt-br", "por"]),
                "pt-pt" => new CultureDto("pt-pt", "Portuguese (Portugal)", "pt-pt", ["pt-pt", "por"]),
                "pt" or "por" => new CultureDto("pt", "Portuguese", "pt", ["por"]),
                "zh-cn" => new CultureDto("zh-cn", "Chinese (Simplified)", "zh-cn", ["zh-cn", "zho"]),
                "zh-tw" => new CultureDto("zh-tw", "Chinese (Traditional)", "zh-tw", ["zh-tw", "zho"]),
                "zh" or "zho" => new CultureDto("zh", "Chinese", "zh", ["zho"]),
                "es-419" => new CultureDto("es-419", "Spanish; Latin", "es-419", ["es-419", "spa"]),
                "es" or "spa" => new CultureDto("es", "Spanish", "es", ["spa"]),
                "pl" or "pol" => new CultureDto("pl", "Polish", "pl", ["pol"]),
                "en" => new CultureDto("en", "English", "en", ["eng"]),
                "fr" => new CultureDto("fr", "French", "fr", ["fra"]),
                _ => null
            });

        return localization.Object;
    }
}
