using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Events;
using Jellyfin.Plugin.MetadataLanguage.Configuration;
using Jellyfin.Plugin.MetadataLanguage.Services;
using Jellyfin.Plugin.MetadataLanguage.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.MetadataLanguage.Tests;

[CollectionDefinition("BaseItemStaticState", DisableParallelization = true)]
public sealed class BaseItemStaticStateCollection
{
}

[Collection("BaseItemStaticState")]
public sealed class MetadataLanguageServiceTests : IDisposable
{
    private readonly Mock<ILibraryManager> _libraryManager = new();
    private readonly Mock<IProviderManager> _providerManager = new();
    private readonly Mock<ILocalizationManager> _localizationManager = new();
    private readonly Mock<IFileSystem> _fileSystem = new();
    private readonly Mock<IServerConfigurationManager> _serverConfigManager = new();
    private readonly Guid _moviesLibraryId = Guid.NewGuid();
    private readonly Folder _moviesLibrary;
    private readonly ILibraryManager? _previousLibraryManager;
    private readonly IServerConfigurationManager? _previousConfigurationManager;

    public MetadataLanguageServiceTests()
    {
        // BaseItem.GetPreferredMetadataLanguage() resolves the library manager through this static.
        _previousLibraryManager = BaseItem.LibraryManager;
        BaseItem.LibraryManager = _libraryManager.Object;

        // It falls back to the server configuration through this static when no higher source sets a language.
        _previousConfigurationManager = BaseItem.ConfigurationManager;
        BaseItem.ConfigurationManager = _serverConfigManager.Object;

        _moviesLibrary = new CollectionFolder { Id = _moviesLibraryId, Name = "Movies" };
        _libraryManager
            .Setup(m => m.GetItemById(_moviesLibraryId))
            .Returns(_moviesLibrary);

        _libraryManager
            .Setup(m => m.GetCollectionFolders(It.IsAny<BaseItem>()))
            .Returns([_moviesLibrary]);
        _libraryManager
            .Setup(m => m.GetLibraryOptions(It.IsAny<BaseItem>()))
            .Returns(new LibraryOptions { PreferredMetadataLanguage = "en" });
        _serverConfigManager
            .Setup(m => m.Configuration)
            .Returns(new ServerConfiguration { PreferredMetadataLanguage = "en" });
        _providerManager
            .Setup(m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => item.DateLastRefreshed = DateTime.UtcNow)
            .Returns(Task.CompletedTask);
    }

    private MetadataLanguageService CreateService(PluginConfiguration? config, TimeSpan? reapplyGuardWindow = null, ILogger<MetadataLanguageService>? logger = null)
    {
        return new MetadataLanguageService(
            _libraryManager.Object,
            _providerManager.Object,
            _localizationManager.Object,
            _fileSystem.Object,
            _serverConfigManager.Object,
            logger ?? NullLogger<MetadataLanguageService>.Instance,
            () => config,
            reapplyGuardWindow);
    }

    private void SetupRegionalCultures()
    {
        _localizationManager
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
    }

    [Fact]
    public void PluginConfiguration_DefaultsToNoSelectedLibraries()
    {
        var config = new PluginConfiguration();

        Assert.NotNull(config.EnabledLibraries);
        Assert.Empty(config.EnabledLibraries);
    }

    [Fact]
    public async Task ApplyToItemAsync_NoLibrariesSelected_SkipsItem()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.False(service.ShouldProcessItem(movie));
        var updated = await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);

        Assert.False(updated);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_ItemOutsideSelectedLibraries_SkipsItem()
    {
        var otherLibraryId = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            EnabledLibraries = [otherLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.False(service.ShouldProcessItem(movie));
        var updated = await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);

        Assert.False(updated);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_NoLibrariesSelected_SkipsScanAndReturnsZero()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);

        var reportedProgress = new List<double>();
        var progress = new Progress<double>(value => reportedProgress.Add(value));

        var updatedCount = await service.ApplyToLibraryAsync(progress, CancellationToken.None);

        Assert.Equal(0, updatedCount);
        _libraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()), Times.Never);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_OnlyUpdatesItemsInSelectedLibraries()
    {
        var selectedLibrary = new CollectionFolder { Id = Guid.NewGuid(), Name = "Movies" };

        var config = new PluginConfiguration
        {
            EnabledLibraries = [selectedLibrary.Id.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);

        var includedMovie = new Movie { Id = Guid.NewGuid(), Name = "Ida", OriginalLanguage = "pl" };

        _libraryManager
            .Setup(m => m.GetItemById(selectedLibrary.Id))
            .Returns(selectedLibrary);
        _libraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()))
            .Returns([includedMovie]);

        var progress = new Progress<double>();

        var updatedCount = await service.ApplyToLibraryAsync(progress, CancellationToken.None);

        Assert.Equal(1, updatedCount);
        Assert.Equal("pl", includedMovie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.GetItemList(
                It.IsAny<InternalItemsQuery>(),
                It.Is<List<BaseItem>>(parents => parents.Contains(selectedLibrary))),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(includedMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_PolishMovie_UpdatesLanguageAndRefreshesDirectly()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            RefreshImages = true
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        var updated = await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);

        Assert.True(updated);
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(
                movie,
                It.Is<MetadataRefreshOptions>(o =>
                    o.MetadataRefreshMode == MetadataRefreshMode.FullRefresh
                    && o.ReplaceAllMetadata
                    && o.ForceSave
                    && !o.RemoveOldMetadata
                    && o.ReplaceAllImages
                    && o.ImageRefreshMode == MetadataRefreshMode.FullRefresh),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_PolishSeries_RefreshesDirectlyInManualMode()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("D")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            RefreshImages = false
        };
        var service = CreateService(config);
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "The Mire",
            OriginalLanguage = "pl"
        };

        var updated = await service.ApplyToItemAsync(series, applyMode: MetadataApplyMode.Manual, CancellationToken.None);

        Assert.True(updated);
        Assert.Equal("pl", series.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(
                series,
                It.Is<MetadataRefreshOptions>(o =>
                    o.MetadataRefreshMode == MetadataRefreshMode.FullRefresh
                    && o.ReplaceAllMetadata
                    && !o.ReplaceAllImages
                    && o.ImageRefreshMode == MetadataRefreshMode.None),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_LockedItem_SkippedWhenConfigured()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            SkipLockedItems = true
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Locked Movie",
            OriginalLanguage = "pl",
            IsLocked = true
        };

        var updated = await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);

        Assert.False(updated);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_LanguageReappliedWithinGuardWindow_SkipsUpdate()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        // Simulate a refresh reverting the value, e.g. a stale NFO <Language> element.
        movie.PreferredMetadataLanguage = "en";

        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("en", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_LanguageReappliedAfterGuardWindow_UpdatesAgain()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.Zero);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        // Simulate a refresh reverting the value, e.g. a stale NFO <Language> element.
        movie.PreferredMetadataLanguage = "en";

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_NoOriginalLanguagesConfigured_MakesNoChanges()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = []
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var updated = await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);

        Assert.False(updated);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_NonMovieOrSeries_Ignored()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Episode 1",
            OriginalLanguage = "pl"
        };

        var updated = await service.ApplyToItemAsync(episode, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);

        Assert.False(updated);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_UpdatesMatchingItemsAndContinuesAfterFailure()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);

        var failingMovie = new Movie { Id = Guid.NewGuid(), Name = "Failing Polish Movie", OriginalLanguage = "pl" };
        var okMovie = new Movie { Id = Guid.NewGuid(), Name = "Ida", OriginalLanguage = "pl" };
        var englishMovie = new Movie { Id = Guid.NewGuid(), Name = "Inception", OriginalLanguage = "en" };
        var unknownMovie = new Movie { Id = Guid.NewGuid(), Name = "Home Video", OriginalLanguage = null };

        _libraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()))
            .Returns([failingMovie, okMovie, englishMovie, unknownMovie]);

        _providerManager
            .Setup(m => m.RefreshFullItem(failingMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        var reportedProgress = new List<double>();
        var progress = new Progress<double>(value => reportedProgress.Add(value));

        var updatedCount = await service.ApplyToLibraryAsync(progress, CancellationToken.None);

        Assert.Equal(1, updatedCount);
        Assert.Equal("pl", okMovie.PreferredMetadataLanguage);
        Assert.True(string.IsNullOrEmpty(englishMovie.PreferredMetadataLanguage));
        Assert.True(string.IsNullOrEmpty(failingMovie.PreferredMetadataLanguage));
        _providerManager.Verify(
            m => m.RefreshFullItem(okMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(failingMovie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task LibraryItemListener_ProcessesItemUpdatedEventWhenEnabled()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);
        mockService
            .Setup(s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Callback(() => applied.TrySetResult(true))
            .ReturnsAsync(true);

        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var completed = await Task.WhenAny(applied.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(applied.Task, completed);

        await listener.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LibraryItemListener_SkipsEventsWhenApplyOnItemUpdateIsDisabled()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = false
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        await Task.Delay(100);
        await listener.StopAsync(CancellationToken.None);

        mockService.Verify(
            s => s.ApplyToItemAsync(It.IsAny<BaseItem>(), It.IsAny<MetadataApplyMode>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_ConfigurationUnavailable_SkipsItem()
    {
        var service = CreateService(null);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.False(service.ShouldProcessItem(movie));

        var updated = await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);

        Assert.False(updated);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_ConfigurationUnavailable_ReturnsWithoutQuerying()
    {
        var service = CreateService(null);
        var progress = new Progress<double>();

        var updatedCount = await service.ApplyToLibraryAsync(progress, CancellationToken.None);

        Assert.Equal(0, updatedCount);
        _libraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()), Times.Never);
    }

    [Fact]
    public async Task LibraryItemListener_SkipsEventsWhenConfigurationUnavailable()
    {
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var mockService = new Mock<IMetadataLanguageService>();

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => null);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        await Task.Delay(100);
        await listener.StopAsync(CancellationToken.None);

        mockService.Verify(
            s => s.ShouldProcessItem(It.IsAny<BaseItem>()),
            Times.Never);
        mockService.Verify(
            s => s.ApplyToItemAsync(It.IsAny<BaseItem>(), It.IsAny<MetadataApplyMode>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_ManualMode_BypassesReapplyGuardAndClearsIt()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        // Simulate a refresh reverting the value, e.g. a stale NFO <Language> element.
        movie.PreferredMetadataLanguage = "en";

        // Automatic enforces the guard, Manual bypasses it.
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("en", movie.PreferredMetadataLanguage);
        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);

        // Manual cleared the guard entry, so Automatic applies again after another revert.
        movie.PreferredMetadataLanguage = "en";
        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);

        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task ApplyToItemAsync_ReapplyGuard_KeysOnTargetPreferredLanguage()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "de"
        };

        // Make the inherited language differ from the plugin default "en" (library options
        // say "de"), so the default is written explicitly rather than cleared as redundant.
        _libraryManager
            .Setup(m => m.GetLibraryOptions(movie))
            .Returns(new LibraryOptions { PreferredMetadataLanguage = "de" });

        // Applies explicit "en" and records the guard under that target value.
        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("en", movie.PreferredMetadataLanguage);

        // Switching to inherit makes the target preferred language "", which differs from
        // the inherited "de", so it clears and refreshes. It must not be blocked by the
        // "en" guard entry recorded above.
        config.DefaultLanguage = string.Empty;

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_UpdateItemFailure_RestoresPreviousExplicitLanguage()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Database failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("de", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_RefreshFullItemFailure_RollsBackLanguageSoRetrySucceeds()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        Assert.Equal("de", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => item.DateLastRefreshed = DateTime.UtcNow)
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_RefreshFailureWithRollbackFailure_PropagatesOriginalException()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };
        _libraryManager
            .SetupSequence(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .ThrowsAsync(new InvalidOperationException("Rollback database failure"));
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        Assert.Equal("Transient TMDB failure", exception.Message);
        Assert.Equal("de", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToLibraryAsync_ProviderTimeoutWithDifferentToken_ContinuesScan()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var failingMovie = new Movie { Id = Guid.NewGuid(), Name = "Timing Out Movie", OriginalLanguage = "pl" };
        var okMovie = new Movie { Id = Guid.NewGuid(), Name = "Ida", OriginalLanguage = "pl" };

        _libraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()))
            .Returns([failingMovie, okMovie]);

        using var providerTimeout = new CancellationTokenSource();
        _providerManager
            .Setup(m => m.RefreshFullItem(failingMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("Provider timeout", new OperationCanceledException(providerTimeout.Token)));

        var updatedCount = await service.ApplyToLibraryAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, updatedCount);
        Assert.Equal("pl", okMovie.PreferredMetadataLanguage);
        Assert.True(string.IsNullOrEmpty(failingMovie.PreferredMetadataLanguage));
        _providerManager.Verify(
            m => m.RefreshFullItem(okMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_OwnCancellation_RethrowsAndStopsScan()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var failingMovie = new Movie { Id = Guid.NewGuid(), Name = "Cancelled Movie", OriginalLanguage = "pl" };
        var okMovie = new Movie { Id = Guid.NewGuid(), Name = "Ida", OriginalLanguage = "pl" };

        _libraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()))
            .Returns([failingMovie, okMovie]);

        using var cancellation = new CancellationTokenSource();
        _providerManager
            .Setup(m => m.RefreshFullItem(failingMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() => cancellation.Cancel())
            .ThrowsAsync(new TaskCanceledException("Scan cancelled", new OperationCanceledException(cancellation.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ApplyToLibraryAsync(new Progress<double>(), cancellation.Token));

        Assert.True(string.IsNullOrEmpty(failingMovie.PreferredMetadataLanguage));
        Assert.True(string.IsNullOrEmpty(okMovie.PreferredMetadataLanguage));
        _providerManager.Verify(
            m => m.RefreshFullItem(okMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_NoOriginalLanguagesConfigured_ShortCircuitsWithoutQuerying()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["  ", string.Empty]
        };
        var service = CreateService(config);

        var updatedCount = await service.ApplyToLibraryAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, updatedCount);
        _libraryManager.Verify(m => m.GetItemById(_moviesLibraryId), Times.Never);
        _libraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()), Times.Never);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_ConfiguredLibrariesDoNotResolve_ShortCircuitsWithoutQuerying()
    {
        var missingLibraryId = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            EnabledLibraries = [missingLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);

        var updatedCount = await service.ApplyToLibraryAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, updatedCount);
        _libraryManager.Verify(m => m.GetItemById(missingLibraryId), Times.Once);
        _libraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()), Times.Never);
    }

    [Fact]
    public async Task ApplyToLibraryAsync_QueriesGetItemListWithResolvedEnabledLibraries()
    {
        var selectedLibrary = new CollectionFolder { Id = Guid.NewGuid(), Name = "Movies" };
        var config = new PluginConfiguration
        {
            EnabledLibraries = [selectedLibrary.Id.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var includedMovie = new Movie { Id = Guid.NewGuid(), Name = "Ida", OriginalLanguage = "pl" };

        InternalItemsQuery? capturedQuery = null;
        List<BaseItem>? capturedParents = null;
        _libraryManager
            .Setup(m => m.GetItemById(selectedLibrary.Id))
            .Returns(selectedLibrary);
        _libraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()))
            .Callback<InternalItemsQuery, List<BaseItem>>((query, parents) =>
            {
                capturedQuery = query;
                capturedParents = parents;
            })
            .Returns([includedMovie]);

        var updatedCount = await service.ApplyToLibraryAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, updatedCount);
        Assert.NotNull(capturedQuery);
        Assert.NotNull(capturedParents);
        Assert.Contains(selectedLibrary, capturedParents!);
        Assert.Contains(BaseItemKind.Movie, capturedQuery!.IncludeItemTypes);
        Assert.Contains(BaseItemKind.Series, capturedQuery!.IncludeItemTypes);
        Assert.False(capturedQuery.IsVirtualItem ?? true);
        Assert.True(capturedQuery.Recursive);
    }

    [Fact]
    public async Task ApplyToItemAsync_InheritedLanguageFromParent_TakesPrecedenceOverCollectionLibraryAndServer()
    {
        var movie = CreateInheritMovie();
        var parent = new CollectionFolder { Id = Guid.NewGuid(), Name = "Parent", PreferredMetadataLanguage = "fr" };
        movie.SetParent(parent);
        _libraryManager
            .Setup(m => m.GetItemById(parent.Id))
            .Returns(parent);
        _libraryManager
            .Setup(m => m.GetCollectionFolders(movie))
            .Returns([new CollectionFolder { Id = _moviesLibraryId, Name = "Movies", PreferredMetadataLanguage = "de" }]);
        _libraryManager
            .Setup(m => m.GetLibraryOptions(movie))
            .Returns(new LibraryOptions { PreferredMetadataLanguage = "es" });
        _serverConfigManager
            .Setup(m => m.Configuration)
            .Returns(new ServerConfiguration { PreferredMetadataLanguage = "it" });
        var service = CreateService(CreateInheritConfig());

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_InheritedLanguageFromCollectionFolder_TakesPrecedenceOverLibraryAndServer()
    {
        var movie = CreateInheritMovie();
        _libraryManager
            .Setup(m => m.GetCollectionFolders(movie))
            .Returns([new CollectionFolder { Id = _moviesLibraryId, Name = "Movies", PreferredMetadataLanguage = "fr" }]);
        _libraryManager
            .Setup(m => m.GetLibraryOptions(movie))
            .Returns(new LibraryOptions { PreferredMetadataLanguage = "de" });
        _serverConfigManager
            .Setup(m => m.Configuration)
            .Returns(new ServerConfiguration { PreferredMetadataLanguage = "it" });
        var service = CreateService(CreateInheritConfig());

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_InheritedLanguageFromLibraryOptions_TakesPrecedenceOverServer()
    {
        var movie = CreateInheritMovie();
        _libraryManager
            .Setup(m => m.GetCollectionFolders(movie))
            .Returns([new CollectionFolder { Id = _moviesLibraryId, Name = "Movies", PreferredMetadataLanguage = string.Empty }]);
        _libraryManager
            .Setup(m => m.GetLibraryOptions(movie))
            .Returns(new LibraryOptions { PreferredMetadataLanguage = "fr" });
        _serverConfigManager
            .Setup(m => m.Configuration)
            .Returns(new ServerConfiguration { PreferredMetadataLanguage = "de" });
        var service = CreateService(CreateInheritConfig());

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_InheritedLanguageFromServerConfiguration_WhenNoOtherSourceSetsIt()
    {
        var movie = CreateInheritMovie();
        _libraryManager
            .Setup(m => m.GetCollectionFolders(movie))
            .Returns([new CollectionFolder { Id = _moviesLibraryId, Name = "Movies", PreferredMetadataLanguage = string.Empty }]);
        _libraryManager
            .Setup(m => m.GetLibraryOptions(movie))
            .Returns(new LibraryOptions { PreferredMetadataLanguage = string.Empty });
        _serverConfigManager
            .Setup(m => m.Configuration)
            .Returns(new ServerConfiguration { PreferredMetadataLanguage = "fr" });
        var service = CreateService(CreateInheritConfig());

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_ManualRollback_SuppressesShouldProcessItemDuringRollbackUpdate()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        var updateCallCount = 0;
        bool? shouldProcessDuringRollback = null;
        bool? isSelfUpdateDuringRollback = null;
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                updateCallCount++;
                if (updateCallCount == 2)
                {
                    // Core UpdateItemAsync fires ItemUpdated synchronously; listener checks ShouldProcessItem.
                    shouldProcessDuringRollback = service.ShouldProcessItem(movie);
                    isSelfUpdateDuringRollback = service.IsSelfUpdate(movie.Id);
                }
            })
            .Returns(Task.CompletedTask);
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        Assert.Equal(2, updateCallCount);
        Assert.False(shouldProcessDuringRollback);
        Assert.True(isSelfUpdateDuringRollback);
        Assert.Equal("de", movie.PreferredMetadataLanguage);
        Assert.False(service.IsSelfUpdate(movie.Id));
        Assert.True(service.ShouldProcessItem(movie));
    }

    [Fact]
    public async Task ApplyToItemAsync_ConcurrentCallsOnSameItem_SecondCallSkipsWhileInFlight()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        var enteredUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredUpdate.TrySetResult();
                await releaseUpdate.Task.ConfigureAwait(false);
            });

        var firstCall = service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);
        await enteredUpdate.Task;

        Assert.False(service.ShouldProcessItem(movie));
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        releaseUpdate.TrySetResult();
        Assert.True(await firstCall);

        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_AutomaticRefreshFailure_RollsBackAndDoesNotRecordGuard_RetrySucceeds()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("de", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        // The failed pass must not have recorded the reapply guard, so an automatic retry is not blocked.
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => item.DateLastRefreshed = DateTime.UtcNow)
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_AutomaticRefreshFailure_SubsequentManualApplySucceeds()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("de", movie.PreferredMetadataLanguage);

        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => item.DateLastRefreshed = DateTime.UtcNow)
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_PostRefreshNfoRevert_WhenSettingLanguage_RestoresTargetLanguage()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        // Simulate a local NFO reader merging its <language> back during the refresh.
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => { item.PreferredMetadataLanguage = "en"; item.DateLastRefreshed = DateTime.UtcNow; })
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_PostRefreshNfoRevert_WhenClearingLanguage_RestoresEmptyTarget()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = string.Empty,
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "fr"
        };

        // Simulate a local NFO reader merging its <language> back onto the cleared value.
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => { item.PreferredMetadataLanguage = "fr"; item.DateLastRefreshed = DateTime.UtcNow; })
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_PostRefreshNfoReMerge_RedundantOverrideMatchingInherited_RestoresEmptyAndSaves()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "de"
        };

        // Pass 1 targets the redundant-clear "" (default "en" equals the inherited
        // library language). The refresh re-merges "en" via a local NFO <Language>
        // element. Post-refresh evaluation is NoChange, but the re-merged override
        // merely matches the inherited language, so it must be cleared and saved.
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => { item.PreferredMetadataLanguage = "en"; item.DateLastRefreshed = DateTime.UtcNow; })
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("re-merged a redundant preferred metadata language", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyToItemAsync_ManualMode_NoChange_ClearsStaleGuard()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);

        // Already up to date: the manual pass is a no-change, but must clear the stale guard entry.
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        movie.PreferredMetadataLanguage = "en";
        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_GuardRejectionWarning_IsLoggedOnlyOnceWithinWindow()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, TimeSpan.FromMinutes(10), logger);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        movie.PreferredMetadataLanguage = "en";
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        var guardWarnings = logger.Warnings.Count(warning => warning.Contains("already applied within", StringComparison.Ordinal));
        Assert.Equal(1, guardWarnings);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("manual per-item metadata edit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyToItemAsync_KeepBasePt_MatchesPtBrOriginalAndSetsRegionalPtBr()
    {
        SetupRegionalCultures();
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pt"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Brazilian Movie",
            OriginalLanguage = "pt-br",
            PreferredMetadataLanguage = "en"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("pt-br", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_KeepLegacyPtBr_MatchesPtOriginalAndSetsBasePt()
    {
        SetupRegionalCultures();
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pt-br"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Portuguese Movie",
            OriginalLanguage = "pt",
            PreferredMetadataLanguage = "en"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("pt", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_NonMatchingRegionalDefaultPtBr_IsPreservedAndSwitchFromPtRefreshes()
    {
        SetupRegionalCultures();
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "pt-br",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "pt"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("pt-br", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_SwitchingZhCnToZhTwDefault_RefreshesWithRegionalTarget()
    {
        SetupRegionalCultures();
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "zh-tw",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "zh-cn"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("zh-tw", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void ConfigPage_EmbeddedResource_Exists()
    {
        var assembly = typeof(Plugin).Assembly;
        var resourceName = Assert.Single(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("Configuration.configPage.html", StringComparison.Ordinal));

        using var stream = assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);
        Assert.True(stream!.Length > 0);
    }

    [Fact]
    public void PluginServiceRegistrator_RegistersMetadataLanguageServiceAndListener()
    {
        var services = new ServiceCollection();

        new PluginServiceRegistrator().RegisterServices(services, new Mock<IServerApplicationHost>().Object);

        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(IMetadataLanguageService)
                && descriptor.ImplementationType == typeof(MetadataLanguageService)
                && descriptor.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(LibraryItemListener));
    }

    [Fact]
    public async Task LibraryItemListener_CoalescesExternalEventWhileProcessing_RunsAgainAfterCompletion()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var enteredApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCallCount = 0;

        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);
        mockService.Setup(s => s.IsSelfUpdate(movie.Id)).Returns(false);
        mockService
            .Setup(s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var call = Interlocked.Increment(ref applyCallCount);
                if (call == 1)
                {
                    enteredApply.TrySetResult();
                    await releaseApply.Task.ConfigureAwait(false);
                }
                else
                {
                    secondApply.TrySetResult();
                }

                return true;
            });

        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var enteredCompleted = await Task.WhenAny(enteredApply.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredApply.Task, enteredCompleted);

        // A genuine external update arriving while the first pass is still in flight must be
        // coalesced into one re-evaluation after the current run completes, not dropped.
#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        releaseApply.TrySetResult();

        var secondCompleted = await Task.WhenAny(secondApply.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(secondApply.Task, secondCompleted);
        Assert.Equal(2, applyCallCount);

        await listener.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LibraryItemListener_OwnEventDuringApply_DoesNotRequeue()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCallCount = 0;
        var ownEvent = false;

        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);
        mockService.Setup(s => s.IsSelfUpdate(movie.Id)).Returns(() => ownEvent);
        mockService
            .Setup(s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref applyCallCount);

                // Simulate our own UpdateItemAsync/RefreshFullItem firing ItemUpdated
                // synchronously on the applying flow; this must not cause a spurious requeue.
                ownEvent = true;
                try
                {
#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
                    _libraryManager.Raise(
                        m => m.ItemUpdated += null,
                        _libraryManager.Object,
                        new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849
                }
                finally
                {
                    ownEvent = false;
                }

                applied.TrySetResult(true);
                return Task.FromResult(true);
            });

        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var completed = await Task.WhenAny(applied.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(applied.Task, completed);

        await Task.Delay(200);
        Assert.Equal(1, applyCallCount);

        await listener.StopAsync(CancellationToken.None);

        mockService.Verify(
            s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LibraryItemListener_ItemAdded_TriggersProcessing()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);
        mockService
            .Setup(s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Callback(() => applied.TrySetResult(true))
            .ReturnsAsync(true);

        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemAdded is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemAdded += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var completed = await Task.WhenAny(applied.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(applied.Task, completed);

        await listener.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LibraryItemListener_EventsAfterStop_AreNotProcessed()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);
        await listener.StopAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        await Task.Delay(100);

        mockService.Verify(
            s => s.ShouldProcessItem(It.IsAny<BaseItem>()),
            Times.Never);
        mockService.Verify(
            s => s.ApplyToItemAsync(It.IsAny<BaseItem>(), It.IsAny<MetadataApplyMode>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_RefreshChangesOriginalLanguage_SecondPassAppliesNewTargetAndRecordsGuardForFinalTarget()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) =>
            {
                if (Interlocked.Increment(ref refreshCallCount) == 1)
                {
                    // The full refresh replaces the metadata and corrects the original
                    // language, so the target changes from "pl" (keep) to "en" (default).
                    item.OriginalLanguage = "fr";
                }

                item.DateLastRefreshed = DateTime.UtcNow;
            })
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        // Pass 2 targets the plugin default "en", which equals the inherited library
        // language, so the redundant override is cleared instead of written as "en".
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        Assert.Equal(2, refreshCallCount);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        // Simulate a refresh reverting the value again. The re-apply guard must have been
        // recorded for the final (cleared) target "", not the first-pass target "pl", so the
        // automatic retry is blocked.
        movie.PreferredMetadataLanguage = "de";
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("de", movie.PreferredMetadataLanguage);
    }

    [Fact]
    public async Task ApplyToItemAsync_RefreshChangesOriginalLanguageAndSecondPassFails_RollsBackToOriginalExplicitLanguage()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, MetadataRefreshOptions _, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref refreshCallCount) == 1)
                {
                    item.OriginalLanguage = "fr";
                    item.DateLastRefreshed = DateTime.UtcNow;
                    return Task.CompletedTask;
                }

                return Task.FromException(new InvalidOperationException("Second refresh failure"));
            });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        // Rollback must restore the original pre-pass value "de", not the first-pass target "pl".
        Assert.Equal("de", movie.PreferredMetadataLanguage);
        Assert.Equal(2, refreshCallCount);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_RefreshOscillatesOriginalLanguage_StopsAfterMaxRefreshPasses()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, null, logger);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, MetadataRefreshOptions _, CancellationToken _) =>
            {
                var call = Interlocked.Increment(ref refreshCallCount);
                item.OriginalLanguage = call % 2 == 1 ? "fr" : "pl";
                item.DateLastRefreshed = DateTime.UtcNow;
                return Task.CompletedTask;
            });

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        // Pass 2 targets "en", which equals the inherited library language, so the
        // redundant override is cleared instead of written as "en".
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        Assert.Equal(2, refreshCallCount);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        var oscillationWarnings = logger.Warnings.Count(warning => warning.Contains("keeps changing the original language", StringComparison.Ordinal));
        Assert.Equal(1, oscillationWarnings);
    }

    [Fact]
    public async Task LibraryItemListener_ExternalEventWhileManualApplyInFlight_IsCoalescedAndProcessedAfterCompletion()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var enteredUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredUpdate.TrySetResult();
                await releaseUpdate.Task.ConfigureAwait(false);
            });

        var fetchArmed = 0;
        var listenerFetchedItem = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager
            .Setup(m => m.GetItemById(movie.Id))
            .Callback(() =>
            {
                // The listener fetches the item by id before re-evaluating a deferred event.
                // Fetches made by the manual pass itself happen while it is still in flight,
                // so only signal for an armed fetch that happens after it has finished. This
                // cannot miss the listener's fetch even if it runs before the test thread
                // resumes from awaiting the manual task.
                if (Volatile.Read(ref fetchArmed) == 1 && !service.IsInFlight(movie.Id))
                {
                    listenerFetchedItem.TrySetResult();
                }
            })
            .Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            service,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

        // Run the manual pass on a separate flow, as a scheduled scan would, so the external
        // event below is not mistaken for the manual pass's own self-update.
        var manualTask = Task.Run(() => service.ApplyToItemAsync(movie, MetadataApplyMode.Manual, CancellationToken.None));

        var enteredCompleted = await Task.WhenAny(enteredUpdate.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredUpdate.Task, enteredCompleted);
        Assert.True(service.IsInFlight(movie.Id));

        // A genuine external update arriving while the manual pass is still in flight must be
        // coalesced (not dropped via the in-flight guard) and rechecked once it completes.
#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        Volatile.Write(ref fetchArmed, 1);
        releaseUpdate.TrySetResult();
        Assert.True(await manualTask);

        var fetchedCompleted = await Task.WhenAny(listenerFetchedItem.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(listenerFetchedItem.Task, fetchedCompleted);

        await listener.StopAsync(CancellationToken.None);

        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_RefreshChangesOriginalFromFrToPlAndSetsPreferredPl_DoesNotOverwriteBackToEmpty()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = string.Empty,
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "fr"
        };

        // Pass 1 clears PreferredMetadataLanguage to "" (target for a non-keep original
        // language with an empty default). The refresh then corrects OriginalLanguage
        // to "pl" and sets PreferredMetadataLanguage to "pl", which already satisfies
        // the rules, so the service must accept "pl" instead of overwriting it back
        // to the stale pass-1 target "".
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) =>
            {
                item.OriginalLanguage = "pl";
                item.PreferredMetadataLanguage = "pl";
                item.DateLastRefreshed = DateTime.UtcNow;
            })
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("pl", movie.OriginalLanguage);
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // The re-apply guard must have been recorded for "pl", not for the stale "" target,
        // so an automatic retry after a revert to "en" is blocked.
        movie.PreferredMetadataLanguage = "en";
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("en", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_SecondPassUpdateFailure_PersistsRollbackToOriginalExplicitLanguage()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        // Pass 1 persists "pl"; its refresh corrects OriginalLanguage to "fr", so pass 2
        // targets "en". Pass 2's UpdateItemAsync then fails, which must roll back to the
        // original explicit language "de" and persist that rollback (pass 1 already
        // persisted a different value to the database).
        _libraryManager
            .SetupSequence(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .ThrowsAsync(new InvalidOperationException("Second pass database failure"))
            .Returns(Task.CompletedTask);

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) =>
            {
                if (Interlocked.Increment(ref refreshCallCount) == 1)
                {
                    item.OriginalLanguage = "fr";
                }

                item.DateLastRefreshed = DateTime.UtcNow;
            })
            .Returns(Task.CompletedTask);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        Assert.Equal("Second pass database failure", exception.Message);
        Assert.Equal("de", movie.PreferredMetadataLanguage);
        Assert.Equal(1, refreshCallCount);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LibraryItemListener_PendingItemWithManualApplyInFlight_DefersAndReevaluatesAfterCompletion()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var service = CreateService(config);
        var blockerMovie = new Movie { Id = Guid.NewGuid(), Name = "Blocker", OriginalLanguage = "pl" };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Zimna wojna", OriginalLanguage = "pl" };

        var enteredBlockerUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlockerUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredManualUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseManualUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _libraryManager
            .Setup(m => m.UpdateItemAsync(blockerMovie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredBlockerUpdate.TrySetResult();
                await releaseBlockerUpdate.Task.ConfigureAwait(false);
            });
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredManualUpdate.TrySetResult();
                await releaseManualUpdate.Task.ConfigureAwait(false);
            });

        var fetchArmed = 0;
        var listenerFetchedItem = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager.Setup(m => m.GetItemById(blockerMovie.Id)).Returns(blockerMovie);
        _libraryManager
            .Setup(m => m.GetItemById(movie.Id))
            .Callback(() =>
            {
                // The listener fetches the item by id before re-evaluating a deferred event.
                // Fetches made while the manual pass is still in flight must not signal; only
                // the post-completion re-evaluation fetches after the in-flight guard clears.
                if (Volatile.Read(ref fetchArmed) == 1 && !service.IsInFlight(movie.Id))
                {
                    listenerFetchedItem.TrySetResult();
                }
            })
            .Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            service,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

        // Keep the listener busy with the blocker so the target item stays queued as
        // Pending in the channel instead of being processed immediately.
#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = blockerMovie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var enteredBlockerCompleted = await Task.WhenAny(enteredBlockerUpdate.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredBlockerUpdate.Task, enteredBlockerCompleted);

        // Queue the target as Pending while the listener is busy with the blocker.
#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        // A manual pass starts updating the target before the listener processes it.
        // Run it on a separate flow, as a scheduled scan would, so external events below
        // are not mistaken for the manual pass's own self-updates.
        var manualTask = Task.Run(() => service.ApplyToItemAsync(movie, MetadataApplyMode.Manual, CancellationToken.None));

        var enteredManualCompleted = await Task.WhenAny(enteredManualUpdate.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredManualUpdate.Task, enteredManualCompleted);
        Assert.True(service.IsInFlight(movie.Id));

        // An external update arriving while the item is Pending (and the manual pass is
        // still in flight) is coalesced into the Pending pass rather than queued separately.
#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        Volatile.Write(ref fetchArmed, 1);
        releaseBlockerUpdate.TrySetResult();

        // The listener now dequeues the Pending target, sees the manual pass is still in
        // flight, and must defer it for re-evaluation via ItemApplicationCompleted instead
        // of dropping the event when its own ApplyToItemAsync call is rejected.
        var deferredDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!IsListenerDeferred(listener, movie.Id) && DateTime.UtcNow < deferredDeadline)
        {
            await Task.Delay(10);
        }

        Assert.True(IsListenerDeferred(listener, movie.Id));

        releaseManualUpdate.TrySetResult();
        Assert.True(await manualTask);

        var fetchedCompleted = await Task.WhenAny(listenerFetchedItem.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(listenerFetchedItem.Task, fetchedCompleted);

        await listener.StopAsync(CancellationToken.None);

        Assert.Equal("pl", blockerMovie.PreferredMetadataLanguage);
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(blockerMovie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(blockerMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LibraryItemListener_StopWhileItemInRequeue_CleansUpListenerState()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var enteredApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCallCount = 0;

        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);
        mockService.Setup(s => s.IsSelfUpdate(movie.Id)).Returns(false);
        mockService.Setup(s => s.IsInFlight(movie.Id)).Returns(false);
        mockService
            .Setup(s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref applyCallCount) == 1)
                {
                    enteredApply.TrySetResult();
                    await releaseApply.Task.ConfigureAwait(false);
                    throw new OperationCanceledException();
                }

                return true;
            });

        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var enteredCompleted = await Task.WhenAny(enteredApply.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredApply.Task, enteredCompleted);

        // A second external event while processing puts the item into the Requeue state.
#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var stopTask = listener.StopAsync(CancellationToken.None);
        releaseApply.TrySetResult();

        var stopCompleted = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(stopTask, stopCompleted);
        await stopTask;

        Assert.Equal(1, applyCallCount);
        Assert.Equal(0, GetListenerStateCount(listener, "_itemStates"));
        Assert.Equal(0, GetListenerStateCount(listener, "_deferredRechecks"));
    }

    [Fact]
    public async Task ApplyToItemAsync_SpawnedTaskCapturingExecutionContext_IsNotSelfUpdateAfterCompletionOrDuringLaterPass()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "en"
        };

        var refreshCallCount = 0;
        var releaseLeakedAfterFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLeakedDuringSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterFirstResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var duringSecondResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredSecondRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, MetadataRefreshOptions _, CancellationToken _) =>
            {
                var call = Interlocked.Increment(ref refreshCallCount);
                if (call == 1)
                {
                    // Spawned while the first pass holds the self-update marker, so this
                    // task captures that ExecutionContext for its whole lifetime.
                    _ = Task.Run(async () =>
                    {
                        await releaseLeakedAfterFirst.Task.ConfigureAwait(false);
                        afterFirstResult.TrySetResult(service.IsSelfUpdate(movie.Id));
                        await releaseLeakedDuringSecond.Task.ConfigureAwait(false);
                        duringSecondResult.TrySetResult(service.IsSelfUpdate(movie.Id));
                    }, CancellationToken.None);
                    item.DateLastRefreshed = DateTime.UtcNow;
                    return Task.CompletedTask;
                }

                item.DateLastRefreshed = DateTime.UtcNow;
                enteredSecondRefresh.TrySetResult();
                return releaseSecondRefresh.Task;
            });

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));
        Assert.False(service.IsSelfUpdate(movie.Id));
        Assert.False(service.IsInFlight(movie.Id));

        releaseLeakedAfterFirst.TrySetResult();
        var afterFirstCompleted = await Task.WhenAny(afterFirstResult.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(afterFirstResult.Task, afterFirstCompleted);
        Assert.False(await afterFirstResult.Task);

        // A later pass on the same item must not revive the leaked marker either: the
        // leaked task still carries the first pass's token, which no longer matches.
        movie.PreferredMetadataLanguage = "en";
        var secondCall = Task.Run(() => service.ApplyToItemAsync(movie, MetadataApplyMode.Manual, CancellationToken.None));

        var enteredCompleted = await Task.WhenAny(enteredSecondRefresh.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredSecondRefresh.Task, enteredCompleted);
        Assert.True(service.IsInFlight(movie.Id));

        releaseLeakedDuringSecond.TrySetResult();
        var duringCompleted = await Task.WhenAny(duringSecondResult.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(duringSecondResult.Task, duringCompleted);
        Assert.False(await duringSecondResult.Task);

        // The leaked check ran while the second pass was still blocked in its refresh.
        Assert.True(service.IsInFlight(movie.Id));

        releaseSecondRefresh.TrySetResult();
        Assert.True(await secondCall);
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        Assert.Equal(2, refreshCallCount);
    }

    [Fact]
    public async Task ApplyToItemAsync_VirtualItem_IsSkippedByShouldProcessItemAndApply()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Virtual Movie",
            OriginalLanguage = "pl",
            IsVirtualItem = true
        };
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Virtual Series",
            OriginalLanguage = "pl",
            IsVirtualItem = true
        };

        Assert.False(service.ShouldProcessItem(movie));
        Assert.False(service.ShouldProcessItem(series));
        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));
        Assert.False(await service.ApplyToItemAsync(series, applyMode: MetadataApplyMode.Manual, CancellationToken.None));
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        Assert.True(string.IsNullOrEmpty(series.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_NoParent_UpdatesCleanlyWithoutThrowing()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "en"
        };

        Assert.Null(movie.GetParent());

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void PluginConfiguration_XmlSerializationRoundTrip_PreservesEmptyValuesAndBooleans()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = string.Empty,
            EnabledLibraries = [],
            OriginalLanguages = [],
            ApplyOnItemUpdate = false,
            RefreshImages = true,
            SkipLockedItems = false
        };
        var serializer = new XmlSerializer(typeof(PluginConfiguration));

        string xml;
        using (var writer = new StringWriter())
        {
            serializer.Serialize(writer, config);
            xml = writer.ToString();
        }

        PluginConfiguration? deserialized;
        using (var reader = new StringReader(xml))
        {
            deserialized = serializer.Deserialize(reader) as PluginConfiguration;
        }

        Assert.NotNull(deserialized);
        Assert.Equal(string.Empty, deserialized!.DefaultLanguage);
        Assert.NotNull(deserialized.EnabledLibraries);
        Assert.Empty(deserialized.EnabledLibraries);
        Assert.NotNull(deserialized.OriginalLanguages);
        Assert.Empty(deserialized.OriginalLanguages);
        Assert.False(deserialized.ApplyOnItemUpdate);
        Assert.True(deserialized.RefreshImages);
        Assert.False(deserialized.SkipLockedItems);
    }

    [Fact]
    public async Task ShouldProcessItem_MissingOriginalOrNoKeepLanguages_DoesNotWalkCollectionFolders()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movieWithoutOriginal = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Home Video",
            OriginalLanguage = null
        };

        Assert.False(service.ShouldProcessItem(movieWithoutOriginal));
        Assert.False(await service.ApplyToItemAsync(movieWithoutOriginal, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        var noKeepConfig = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = []
        };
        var noKeepService = CreateService(noKeepConfig);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.False(noKeepService.ShouldProcessItem(movie));
        Assert.False(await noKeepService.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        _libraryManager.Verify(m => m.GetCollectionFolders(It.IsAny<BaseItem>()), Times.Never);
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("collection")]
    [InlineData("library")]
    [InlineData("server")]
    public async Task ApplyToItemAsync_ClearedPreferred_InheritedLanguageMatchesBaseItem(string source)
    {
        var movie = CreateInheritMovie();

        switch (source)
        {
            case "parent":
                var parent = new CollectionFolder { Id = Guid.NewGuid(), Name = "Parent", PreferredMetadataLanguage = "fr" };
                movie.SetParent(parent);
                _libraryManager
                    .Setup(m => m.GetItemById(parent.Id))
                    .Returns(parent);
                break;
            case "collection":
                _libraryManager
                    .Setup(m => m.GetCollectionFolders(movie))
                    .Returns([new CollectionFolder { Id = _moviesLibraryId, Name = "Movies", PreferredMetadataLanguage = "fr" }]);
                break;
            case "library":
                _libraryManager
                    .Setup(m => m.GetCollectionFolders(movie))
                    .Returns([new CollectionFolder { Id = _moviesLibraryId, Name = "Movies", PreferredMetadataLanguage = string.Empty }]);
                _libraryManager
                    .Setup(m => m.GetLibraryOptions(movie))
                    .Returns(new LibraryOptions { PreferredMetadataLanguage = "fr" });
                _serverConfigManager
                    .Setup(m => m.Configuration)
                    .Returns(new ServerConfiguration { PreferredMetadataLanguage = "de" });
                break;
            case "server":
                _libraryManager
                    .Setup(m => m.GetCollectionFolders(movie))
                    .Returns([new CollectionFolder { Id = _moviesLibraryId, Name = "Movies", PreferredMetadataLanguage = string.Empty }]);
                _libraryManager
                    .Setup(m => m.GetLibraryOptions(movie))
                    .Returns(new LibraryOptions { PreferredMetadataLanguage = string.Empty });
                _serverConfigManager
                    .Setup(m => m.Configuration)
                    .Returns(new ServerConfiguration { PreferredMetadataLanguage = "fr" });
                break;
        }

        var service = CreateService(CreateInheritConfig());

        Assert.Equal("fr", movie.GetPreferredMetadataLanguage());

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));

        // With the explicit value cleared, BaseItem resolves the same inherited "fr" the
        // service mirrored, so the effective language is unchanged and no refresh is needed.
        Assert.Equal("fr", movie.GetPreferredMetadataLanguage());
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ApplyToItemAsync_RemovedKeepLanguageAndDefaultEqualsLibraryDefault_ClearsOverrideAndRefreshes()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["ja"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyToItemAsync_DefaultEqualsInheritedButAlreadyEffective_DoesNotClearRedundantOverride()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "en"
        };

        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("en", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_ConfigurationUnavailable_ReturnsZeroReports100AndDoesNotQuery()
    {
        var service = CreateService(null);
        var progress = new Mock<IProgress<double>>();

        var clearedCount = await service.ClearLibraryOverridesAsync(progress.Object, CancellationToken.None);

        Assert.Equal(0, clearedCount);
        progress.Verify(p => p.Report(100), Times.Once);
        _libraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()), Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_NoLibrariesSelected_ReturnsZeroReports100AndDoesNotQuery()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = []
        };
        var service = CreateService(config);
        var progress = new Mock<IProgress<double>>();

        var clearedCount = await service.ClearLibraryOverridesAsync(progress.Object, CancellationToken.None);

        Assert.Equal(0, clearedCount);
        progress.Verify(p => p.Report(100), Times.Once);
        _libraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()), Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_ConfiguredLibrariesDoNotResolve_ReturnsZeroWithoutQuerying()
    {
        var missingLibraryId = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            EnabledLibraries = [missingLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = []
        };
        var service = CreateService(config);
        var progress = new Mock<IProgress<double>>();

        var clearedCount = await service.ClearLibraryOverridesAsync(progress.Object, CancellationToken.None);

        Assert.Equal(0, clearedCount);
        progress.Verify(p => p.Report(100), Times.Once);
        _libraryManager.Verify(m => m.GetItemById(missingLibraryId), Times.Once);
        _libraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()), Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_QueriesNonVirtualMoviesAndSeriesRecursivelyInSelectedLibraries()
    {
        var selectedLibrary = new CollectionFolder { Id = Guid.NewGuid(), Name = "Movies" };
        var config = new PluginConfiguration
        {
            EnabledLibraries = [selectedLibrary.Id.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = []
        };
        var service = CreateService(config);

        InternalItemsQuery? capturedQuery = null;
        List<BaseItem>? capturedParents = null;
        _libraryManager
            .Setup(m => m.GetItemById(selectedLibrary.Id))
            .Returns(selectedLibrary);
        _libraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()))
            .Callback<InternalItemsQuery, List<BaseItem>>((query, parents) =>
            {
                capturedQuery = query;
                capturedParents = parents;
            })
            .Returns(new List<BaseItem>());

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, clearedCount);
        Assert.NotNull(capturedQuery);
        Assert.NotNull(capturedParents);
        Assert.Contains(selectedLibrary, capturedParents!);
        Assert.Contains(BaseItemKind.Movie, capturedQuery!.IncludeItemTypes);
        Assert.Contains(BaseItemKind.Series, capturedQuery!.IncludeItemTypes);
        Assert.False(capturedQuery.IsVirtualItem ?? true);
        Assert.True(capturedQuery.Recursive);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_ClearsOverrideAndRefreshesWhenEffectiveDiffersFromInherited()
    {
        // No kept languages configured and the item has no original language: clearing
        // must still work for a manually set explicit override.
        var config = CreateClearConfig();
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Manually Set Movie",
            OriginalLanguage = null,
            PreferredMetadataLanguage = "pl"
        };
        SetupLibraryItems(movie);

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, clearedCount);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_NoRefreshWhenEffectiveMatchesInherited()
    {
        var config = CreateClearConfig();
        var service = CreateService(config);
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Manually Set Series",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "en"
        };
        SetupLibraryItems(series);

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, clearedCount);
        Assert.True(string.IsNullOrEmpty(series.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(series, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_SkipsItemsWithoutExplicitOverride()
    {
        var config = CreateClearConfig();
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "No Override Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = string.Empty
        };
        SetupLibraryItems(movie);

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, clearedCount);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_ClearsWhitespaceOnlyOverride()
    {
        var config = CreateClearConfig();
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Whitespace Override Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "   "
        };
        SetupLibraryItems(movie);

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, clearedCount);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_InFlightItem_SkipsAndLogsWarning()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        var enteredUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredUpdate.TrySetResult();
                await releaseUpdate.Task.ConfigureAwait(false);
            });

        var applyTask = service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None);
        await enteredUpdate.Task;
        Assert.True(service.IsInFlight(movie.Id));

        SetupLibraryItems(movie);
        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, clearedCount);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("already in flight", StringComparison.Ordinal)
                && warning.Contains("Cold War", StringComparison.Ordinal));

        releaseUpdate.TrySetResult();
        Assert.True(await applyTask);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_SkipsLockedItemsWhenConfigured()
    {
        var config = CreateClearConfig(skipLockedItems: true);
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Locked Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl",
            IsLocked = true
        };
        SetupLibraryItems(movie);

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, clearedCount);
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_ClearsLockedItemsWhenSkipLockedDisabled()
    {
        var config = CreateClearConfig(skipLockedItems: false);
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Locked Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl",
            IsLocked = true
        };
        SetupLibraryItems(movie);

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, clearedCount);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_RefreshFailure_RollsBackAndContinuesWithNextItem()
    {
        var config = CreateClearConfig();
        var service = CreateService(config);
        var failingMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Failing Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl"
        };
        var okMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Ok Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "fr"
        };
        var noOverrideMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "No Override Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = string.Empty
        };
        SetupLibraryItems(failingMovie, okMovie, noOverrideMovie);
        _providerManager
            .Setup(m => m.RefreshFullItem(failingMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        var progress = new Mock<IProgress<double>>();
        var clearedCount = await service.ClearLibraryOverridesAsync(progress.Object, CancellationToken.None);

        Assert.Equal(1, clearedCount);
        Assert.Equal("pl", failingMovie.PreferredMetadataLanguage);
        Assert.True(string.IsNullOrEmpty(okMovie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(failingMovie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(okMovie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        progress.Verify(p => p.Report(It.IsAny<double>()), Times.Exactly(3));
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_SaveFailure_RestoresPreviousExplicitAndContinuesWithNextItem()
    {
        var config = CreateClearConfig();
        var service = CreateService(config);
        var failingMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Failing Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl"
        };
        var okMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Ok Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "fr"
        };
        SetupLibraryItems(failingMovie, okMovie);
        _libraryManager
            .Setup(m => m.UpdateItemAsync(failingMovie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Database failure"));

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, clearedCount);
        Assert.Equal("pl", failingMovie.PreferredMetadataLanguage);
        Assert.True(string.IsNullOrEmpty(okMovie.PreferredMetadataLanguage));
        _providerManager.Verify(
            m => m.RefreshFullItem(failingMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_PostRefreshNfoReMerge_ClearsAgainAndLogsWarning()
    {
        var config = CreateClearConfig();
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "NFO Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl"
        };
        SetupLibraryItems(movie);
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => { item.PreferredMetadataLanguage = "pl"; item.DateLastRefreshed = DateTime.UtcNow; })
            .Returns(Task.CompletedTask);

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, clearedCount);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("re-merged preferred metadata language", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_CancellationBetweenItems_RethrowsAndStops()
    {
        var config = CreateClearConfig();
        var service = CreateService(config);
        var firstMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "First Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl"
        };
        var secondMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Second Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "fr"
        };
        SetupLibraryItems(firstMovie, secondMovie);

        using var cancellation = new CancellationTokenSource();
        _providerManager
            .Setup(m => m.RefreshFullItem(firstMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) =>
            {
                item.DateLastRefreshed = DateTime.UtcNow;
                cancellation.Cancel();
            })
            .Returns(Task.CompletedTask);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ClearLibraryOverridesAsync(new Progress<double>(), cancellation.Token));

        Assert.True(string.IsNullOrEmpty(firstMovie.PreferredMetadataLanguage));
        Assert.Equal("fr", secondMovie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(secondMovie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_FiresItemApplicationCompletedAndGuardsSelfUpdateDuringRollback()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };
        SetupLibraryItems(movie);

        var completedItemIds = new List<Guid>();
        service.ItemApplicationCompleted += (_, itemId) => completedItemIds.Add(itemId);

        var updateCallCount = 0;
        bool? isSelfUpdateDuringRollback = null;
        bool? isInFlightDuringRollback = null;
        bool? shouldProcessDuringRollback = null;
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                updateCallCount++;
                if (updateCallCount == 2)
                {
                    isSelfUpdateDuringRollback = service.IsSelfUpdate(movie.Id);
                    isInFlightDuringRollback = service.IsInFlight(movie.Id);
                    shouldProcessDuringRollback = service.ShouldProcessItem(movie);
                }
            })
            .Returns(Task.CompletedTask);
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient TMDB failure"));

        var clearedCount = await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, clearedCount);
        Assert.Equal("de", movie.PreferredMetadataLanguage);
        Assert.Equal(2, updateCallCount);
        Assert.True(isSelfUpdateDuringRollback);
        Assert.True(isInFlightDuringRollback);
        Assert.False(shouldProcessDuringRollback);
        Assert.False(service.IsSelfUpdate(movie.Id));
        Assert.False(service.IsInFlight(movie.Id));
        Assert.Contains(movie.Id, completedItemIds);
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_ClearsRecentApplicationsGuardForItem()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl"
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);

        // Clearing removes the explicit override (and the recent-applications guard entry).
        movie.PreferredMetadataLanguage = "en";
        SetupLibraryItems(movie);
        Assert.Equal(1, await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None));
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));

        // Automatic re-apply is not blocked by the stale guard anymore.
        movie.PreferredMetadataLanguage = "en";
        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public void ClearMetadataLanguageOverridesTask_HasExpectedMetadataAndNoDefaultTriggers()
    {
        var task = new ClearMetadataLanguageOverridesTask(new Mock<IMetadataLanguageService>().Object);

        Assert.Equal("Clear metadata language overrides", task.Name);
        Assert.Equal("ClearMetadataLanguageOverrides", task.Key);
        Assert.Equal(
            "Clears explicit per-item preferred metadata language overrides on movies and series in the selected libraries so they inherit the library or server default, and refreshes items whose effective language changed.",
            task.Description);
        Assert.Equal("Library", task.Category);
        Assert.Empty(task.GetDefaultTriggers());
    }

    [Fact]
    public async Task ClearMetadataLanguageOverridesTask_ExecuteAsync_DelegatesToClearLibraryOverridesAsync()
    {
        var languageService = new Mock<IMetadataLanguageService>();
        languageService
            .Setup(s => s.ClearLibraryOverridesAsync(It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);
        var task = new ClearMetadataLanguageOverridesTask(languageService.Object);
        var progress = new Mock<IProgress<double>>();
        using var cancellation = new CancellationTokenSource();

        await task.ExecuteAsync(progress.Object, cancellation.Token);

        languageService.Verify(
            s => s.ClearLibraryOverridesAsync(progress.Object, cancellation.Token),
            Times.Once);
    }

    [Fact]
    public void ConfigPage_ContainsClearOverridesButtonAndScheduledTaskKey()
    {
        var assembly = typeof(Plugin).Assembly;
        var resourceName = Assert.Single(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("Configuration.configPage.html", StringComparison.Ordinal));

        using var stream = assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var html = reader.ReadToEnd();

        Assert.Contains("ClearOverridesBtn", html, StringComparison.Ordinal);
        Assert.Contains("Clear Overrides in Library", html, StringComparison.Ordinal);
        Assert.Contains("ClearMetadataLanguageOverrides", html, StringComparison.Ordinal);
        Assert.Contains("window.confirm", html, StringComparison.Ordinal);
        Assert.Contains("including manually set ones", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyToItemAsync_SilentProviderFailureFirstPass_RollsBackLanguageAndDateLastRefreshedAndRetrySucceeds()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, TimeSpan.FromMinutes(10), logger);
        var previousDateLastRefreshed = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de",
            DateLastRefreshed = previousDateLastRefreshed
        };

        // Jellyfin swallows provider failures: RefreshFullItem completes without stamping DateLastRefreshed.
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("de", movie.PreferredMetadataLanguage);
        Assert.Equal(previousDateLastRefreshed, movie.DateLastRefreshed);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("completed without updating DateLastRefreshed", StringComparison.Ordinal)
                && warning.Contains("provider failure", StringComparison.Ordinal));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        // No re-apply guard was recorded, so the automatic retry is not blocked.
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => item.DateLastRefreshed = DateTime.UtcNow)
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyToItemAsync_SilentProviderFailureSecondPass_RollsBackToPrePassLanguageAndDate()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, TimeSpan.FromMinutes(10), logger);
        var firstPassDateLastRefreshed = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de",
            DateLastRefreshed = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, MetadataRefreshOptions _, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref refreshCallCount) == 1)
                {
                    item.OriginalLanguage = "fr";
                    item.DateLastRefreshed = firstPassDateLastRefreshed;
                }

                return Task.CompletedTask;
            });

        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("de", movie.PreferredMetadataLanguage);
        Assert.Equal(firstPassDateLastRefreshed, movie.DateLastRefreshed);
        Assert.Equal(2, refreshCallCount);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("completed without updating DateLastRefreshed", StringComparison.Ordinal));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(3));

        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => item.DateLastRefreshed = DateTime.UtcNow)
            .Returns(Task.CompletedTask);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_SilentProviderFailure_RollsBackLanguageAndDateAndRetrySucceeds()
    {
        var config = CreateClearConfig();
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var previousDateLastRefreshed = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Manually Set Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl",
            DateLastRefreshed = previousDateLastRefreshed
        };
        SetupLibraryItems(movie);

        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        Assert.Equal(0, await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None));

        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        Assert.Equal(previousDateLastRefreshed, movie.DateLastRefreshed);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("completed without updating DateLastRefreshed", StringComparison.Ordinal)
                && warning.Contains("provider failure", StringComparison.Ordinal));
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, MetadataRefreshOptions, CancellationToken>((item, _, _) => item.DateLastRefreshed = DateTime.UtcNow)
            .Returns(Task.CompletedTask);

        Assert.Equal(1, await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None));
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
    }

    [Fact]
    public async Task ApplyToItemAsync_LockedMovieWithSkipLockedDisabled_UpdatesAndLogsWarning()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            SkipLockedItems = false
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Locked Movie",
            OriginalLanguage = "pl",
            IsLocked = true
        };

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("full metadata locking enabled", StringComparison.Ordinal)
                && warning.Contains("will not run metadata providers on the item itself until unlocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyToItemAsync_LockedSeriesWithSkipLockedDisabled_UpdatesAndLogsWarning()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            SkipLockedItems = false
        };
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Locked Series",
            OriginalLanguage = "pl",
            IsLocked = true
        };

        Assert.True(await service.ApplyToItemAsync(series, applyMode: MetadataApplyMode.Manual, CancellationToken.None));

        Assert.Equal("pl", series.PreferredMetadataLanguage);
        _providerManager.Verify(
            m => m.RefreshFullItem(series, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("full metadata locking enabled", StringComparison.Ordinal)
                && warning.Contains("unlocked seasons and episodes will still refresh", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_LockedMovieWithSkipLockedDisabled_ClearsAndLogsWarning()
    {
        var config = CreateClearConfig(skipLockedItems: false);
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Locked Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl",
            IsLocked = true
        };
        SetupLibraryItems(movie);

        Assert.Equal(1, await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("full metadata locking enabled", StringComparison.Ordinal)
                && warning.Contains("will not run metadata providers on the item itself until unlocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_LockedSeriesWithSkipLockedDisabled_ClearsAndLogsWarning()
    {
        var config = CreateClearConfig(skipLockedItems: false);
        var logger = new CapturingLogger();
        var service = CreateService(config, logger: logger);
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Locked Series",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "pl",
            IsLocked = true
        };
        SetupLibraryItems(series);

        Assert.Equal(1, await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None));

        Assert.True(string.IsNullOrEmpty(series.PreferredMetadataLanguage));
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("full metadata locking enabled", StringComparison.Ordinal)
                && warning.Contains("unlocked seasons and episodes will still refresh", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LibraryItemListener_DefersWhileProviderRefreshInProgressAndProcessesOnRefreshCompleted()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);
        mockService
            .Setup(s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Callback(() => applied.TrySetResult(true))
            .ReturnsAsync(true);

        double? refreshProgress = 50;
        _providerManager.Setup(m => m.GetRefreshProgress(movie.Id)).Returns(() => refreshProgress);
        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        await Task.Delay(200);
        mockService.Verify(
            s => s.ApplyToItemAsync(It.IsAny<BaseItem>(), It.IsAny<MetadataApplyMode>(), It.IsAny<CancellationToken>()),
            Times.Never);

        refreshProgress = null;
#pragma warning disable CA1849 // RefreshCompleted is a synchronous EventHandler<GenericEventArgs<BaseItem>>, not an async delegate.
        _providerManager.Raise(
            m => m.RefreshCompleted += null,
            _providerManager.Object,
            new GenericEventArgs<BaseItem>(movie));
#pragma warning restore CA1849

        var completed = await Task.WhenAny(applied.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(applied.Task, completed);

        await listener.StopAsync(CancellationToken.None);
        mockService.Verify(
            s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LibraryItemListener_RefreshCompletedWhileInFlight_WaitsForItemApplicationCompleted()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = true;
        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);
        mockService.Setup(s => s.IsInFlight(movie.Id)).Returns(() => inFlight);
        mockService
            .Setup(s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Callback(() => applied.TrySetResult(true))
            .ReturnsAsync(true);

        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

#pragma warning disable CA1849 // RefreshCompleted is a synchronous EventHandler<GenericEventArgs<BaseItem>>, not an async delegate.
        _providerManager.Raise(
            m => m.RefreshCompleted += null,
            _providerManager.Object,
            new GenericEventArgs<BaseItem>(movie));
#pragma warning restore CA1849

        await Task.Delay(200);
        mockService.Verify(
            s => s.ApplyToItemAsync(It.IsAny<BaseItem>(), It.IsAny<MetadataApplyMode>(), It.IsAny<CancellationToken>()),
            Times.Never);

        inFlight = false;
#pragma warning disable CA1849 // ItemApplicationCompleted is a synchronous EventHandler<Guid>, not an async delegate.
        mockService.Raise(s => s.ItemApplicationCompleted += null, mockService.Object, movie.Id);
#pragma warning restore CA1849

        var completed = await Task.WhenAny(applied.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(applied.Task, completed);

        await listener.StopAsync(CancellationToken.None);
        mockService.Verify(
            s => s.ApplyToItemAsync(movie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LibraryItemListener_StopAsync_UnsubscribesRefreshCompleted()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(movie)).Returns(true);

        double? refreshProgress = 50;
        _providerManager.Setup(m => m.GetRefreshProgress(movie.Id)).Returns(() => refreshProgress);
        _libraryManager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        await listener.StopAsync(CancellationToken.None);

        refreshProgress = null;
#pragma warning disable CA1849 // RefreshCompleted is a synchronous EventHandler<GenericEventArgs<BaseItem>>, not an async delegate.
        _providerManager.Raise(
            m => m.RefreshCompleted += null,
            _providerManager.Object,
            new GenericEventArgs<BaseItem>(movie));
#pragma warning restore CA1849

        await Task.Delay(150);

        mockService.Verify(
            s => s.ApplyToItemAsync(It.IsAny<BaseItem>(), It.IsAny<MetadataApplyMode>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Contains(
            _providerManager.Invocations,
            invocation => invocation.Method.Name == "remove_RefreshCompleted");
    }

    [Fact]
    public async Task ApplyToItemAsync_AutomaticDisabledReturnsFalseWhileManualStillWorks()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = false
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        Assert.False(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("de", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _providerManager.Verify(
            m => m.RefreshFullItem(It.IsAny<BaseItem>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);

        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Manual, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
    }

    [Fact]
    public async Task LibraryItemListener_DisablingApplyOnItemUpdate_DrainsQueuedItemsWithoutFetching()
    {
        var config = new PluginConfiguration
        {
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var blockerMovie = new Movie { Id = Guid.NewGuid(), Name = "Blocker", OriginalLanguage = "pl" };
        var targetMovie = new Movie { Id = Guid.NewGuid(), Name = "Target", OriginalLanguage = "pl" };

        var enteredBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var mockService = new Mock<IMetadataLanguageService>();
        mockService.Setup(s => s.ShouldProcessItem(It.IsAny<BaseItem>())).Returns(true);
        mockService
            .Setup(s => s.ApplyToItemAsync(blockerMovie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredBlocker.TrySetResult();
                await releaseBlocker.Task.ConfigureAwait(false);
                return true;
            });
        mockService
            .Setup(s => s.ApplyToItemAsync(targetMovie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _libraryManager.Setup(m => m.GetItemById(blockerMovie.Id)).Returns(blockerMovie);
        _libraryManager.Setup(m => m.GetItemById(targetMovie.Id)).Returns(targetMovie);

        using var listener = new LibraryItemListener(
            _libraryManager.Object,
            mockService.Object,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = blockerMovie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var enteredCompleted = await Task.WhenAny(enteredBlocker.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredBlocker.Task, enteredCompleted);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = targetMovie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        config.ApplyOnItemUpdate = false;
        releaseBlocker.TrySetResult();

        await Task.Delay(300);
        await listener.StopAsync(CancellationToken.None);

        mockService.Verify(
            s => s.ApplyToItemAsync(blockerMovie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()),
            Times.Once);
        mockService.Verify(
            s => s.ApplyToItemAsync(targetMovie, MetadataApplyMode.Automatic, It.IsAny<CancellationToken>()),
            Times.Never);
        _libraryManager.Verify(m => m.GetItemById(targetMovie.Id), Times.Never);
    }

    [Fact]
    public async Task LibraryItemListener_InFlightRaceBetweenDeferCheckAndApply_EventIsNotDropped()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"],
            ApplyOnItemUpdate = true
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Zimna wojna",
            OriginalLanguage = "pl"
        };

        var enteredManualUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseManualUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredManualUpdate.TrySetResult();
                await releaseManualUpdate.Task.ConfigureAwait(false);
            });

        LibraryItemListener? listenerRef = null;
        Task<bool>? manualTask = null;
        var hookState = 0;
        var listenerRefetchedAfterManual = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager
            .Setup(m => m.GetItemById(movie.Id))
            .Callback(() =>
            {
                if (Interlocked.CompareExchange(ref hookState, 1, 0) == 0)
                {
                    // The listener has passed its busy check and is fetching the item.
                    // Start a competing manual application now so the listener's own
                    // apply is rejected as in-flight, then release the manual pass as
                    // soon as the listener defers it (the narrow race window).
                    manualTask = Task.Run(() => service.ApplyToItemAsync(movie, MetadataApplyMode.Manual, CancellationToken.None));
                    _ = enteredManualUpdate.Task.Wait(TimeSpan.FromSeconds(5));
                    _ = Task.Run(async () =>
                    {
                        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                        while (listenerRef is null || (!IsListenerDeferred(listenerRef, movie.Id) && DateTime.UtcNow < deadline))
                        {
                            await Task.Delay(5).ConfigureAwait(false);
                        }

                        releaseManualUpdate.TrySetResult();
                    });
                    return;
                }

                if (Volatile.Read(ref hookState) == 1 && !service.IsInFlight(movie.Id))
                {
                    listenerRefetchedAfterManual.TrySetResult();
                }
            })
            .Returns(movie);

        var listener = new LibraryItemListener(
            _libraryManager.Object,
            service,
            _providerManager.Object,
            NullLogger<LibraryItemListener>.Instance,
            () => config);
        listenerRef = listener;
        using var listenerScope = listener;

        await listener.StartAsync(CancellationToken.None);

#pragma warning disable CA1849 // ItemUpdated is a synchronous EventHandler<ItemChangeEventArgs>, not an async delegate.
        _libraryManager.Raise(
            m => m.ItemUpdated += null,
            _libraryManager.Object,
            new ItemChangeEventArgs { Item = movie, UpdateReason = ItemUpdateType.MetadataDownload });
#pragma warning restore CA1849

        var refetchCompleted = await Task.WhenAny(listenerRefetchedAfterManual.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(listenerRefetchedAfterManual.Task, refetchCompleted);
        Assert.NotNull(manualTask);
        Assert.True(await manualTask!);

        await listener.StopAsync(CancellationToken.None);

        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
        _providerManager.Verify(
            m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApplyAndClearLibraryScans_SerializeWithoutSkippingItems()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };
        SetupLibraryItems(movie);

        var updateCallCount = 0;
        var enteredFirstUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref updateCallCount) == 1)
                {
                    enteredFirstUpdate.TrySetResult();
                    await releaseFirstUpdate.Task.ConfigureAwait(false);
                }
            });

        var applyTask = service.ApplyToLibraryAsync(new Progress<double>(), CancellationToken.None);
        var enteredCompleted = await Task.WhenAny(enteredFirstUpdate.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(enteredFirstUpdate.Task, enteredCompleted);

        var clearTask = service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None);
        await Task.Delay(200);
        Assert.False(clearTask.IsCompleted);

        releaseFirstUpdate.TrySetResult();

        Assert.Equal(1, await applyTask);
        Assert.Equal(1, await clearTask);
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
    }

    [Fact]
    public async Task ApplyToItemAsync_PostRefreshRestoreUpdateFailure_RestoresInMemoryValueAndRecordsNoGuard()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cold War",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "de"
        };

        var updateCallCount = 0;
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns((BaseItem _, BaseItem _, ItemUpdateType _, CancellationToken _) =>
            {
                return Interlocked.Increment(ref updateCallCount) == 2
                    ? Task.FromException(new InvalidOperationException("Restore database failure"))
                    : Task.CompletedTask;
            });

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, MetadataRefreshOptions _, CancellationToken _) =>
            {
                item.DateLastRefreshed = DateTime.UtcNow;
                if (Interlocked.Increment(ref refreshCallCount) == 1)
                {
                    item.PreferredMetadataLanguage = "en";
                }

                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        // The in-memory value reverts to the post-refresh value so it matches the database.
        Assert.Equal("en", movie.PreferredMetadataLanguage);

        // No guard entry was recorded, so the automatic retry is not blocked.
        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);
        _libraryManager.Verify(
            m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task ApplyToItemAsync_RedundantClearRestoreUpdateFailure_RestoresInMemoryValueAndRecordsNoGuard()
    {
        var config = new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = ["pl"]
        };
        var service = CreateService(config, TimeSpan.FromMinutes(10));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Some French Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "de"
        };

        var updateCallCount = 0;
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns((BaseItem _, BaseItem _, ItemUpdateType _, CancellationToken _) =>
            {
                return Interlocked.Increment(ref updateCallCount) == 2
                    ? Task.FromException(new InvalidOperationException("Restore database failure"))
                    : Task.CompletedTask;
            });

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, MetadataRefreshOptions _, CancellationToken _) =>
            {
                item.DateLastRefreshed = DateTime.UtcNow;
                if (Interlocked.Increment(ref refreshCallCount) == 1)
                {
                    item.PreferredMetadataLanguage = "en";
                }

                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));

        Assert.Equal("en", movie.PreferredMetadataLanguage);

        movie.PreferredMetadataLanguage = "de";
        Assert.True(await service.ApplyToItemAsync(movie, applyMode: MetadataApplyMode.Automatic, CancellationToken.None));
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
    }

    [Fact]
    public async Task ClearLibraryOverridesAsync_PostRefreshClearUpdateFailure_RestoresInMemoryValueAndRecordsNoGuard()
    {
        var config = CreateClearConfig();
        var service = CreateService(config);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "NFO Movie",
            OriginalLanguage = "pl",
            PreferredMetadataLanguage = "pl"
        };
        SetupLibraryItems(movie);

        var updateCallCount = 0;
        _libraryManager
            .Setup(m => m.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns((BaseItem _, BaseItem _, ItemUpdateType _, CancellationToken _) =>
            {
                return Interlocked.Increment(ref updateCallCount) == 2
                    ? Task.FromException(new InvalidOperationException("Restore database failure"))
                    : Task.CompletedTask;
            });

        var refreshCallCount = 0;
        _providerManager
            .Setup(m => m.RefreshFullItem(movie, It.IsAny<MetadataRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, MetadataRefreshOptions _, CancellationToken _) =>
            {
                item.DateLastRefreshed = DateTime.UtcNow;
                if (Interlocked.Increment(ref refreshCallCount) == 1)
                {
                    item.PreferredMetadataLanguage = "pl";
                }

                return Task.CompletedTask;
            });

        Assert.Equal(0, await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None));
        Assert.Equal("pl", movie.PreferredMetadataLanguage);

        Assert.Equal(1, await service.ClearLibraryOverridesAsync(new Progress<double>(), CancellationToken.None));
        Assert.True(string.IsNullOrEmpty(movie.PreferredMetadataLanguage));
    }

    [Fact]
    public void PackagingMetadata_PluginIdAndVersion_MatchBuildYamlAndProps()
    {
        var root = FindRepositoryRoot();
        var buildYamlLines = File.ReadAllLines(Path.Combine(root, "build.yaml"));
        var yamlGuid = GetBuildYamlValue(buildYamlLines, "guid");
        var yamlVersion = GetBuildYamlValue(buildYamlLines, "version");

        var pluginSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.MetadataLanguage", "Plugin.cs"));
        var pluginIdMatch = Regex.Match(pluginSource, "Guid.Parse\\(\"([^\"]+)\"\\)");
        Assert.True(pluginIdMatch.Success);

        var configPage = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.MetadataLanguage", "Configuration", "configPage.html"));
        var pageIdMatch = Regex.Match(configPage, "pluginUniqueId = '([^']+)'");
        Assert.True(pageIdMatch.Success);

        var props = File.ReadAllText(Path.Combine(root, "Directory.Build.props"));
        var versionMatch = Regex.Match(props, "<Version>([^<]+)</Version>");
        Assert.True(versionMatch.Success);

        Assert.Equal(yamlGuid, pluginIdMatch.Groups[1].Value, ignoreCase: true);
        Assert.Equal(yamlGuid, pageIdMatch.Groups[1].Value, ignoreCase: true);
        Assert.Equal(yamlVersion, versionMatch.Groups[1].Value);
    }

    private PluginConfiguration CreateClearConfig(bool skipLockedItems = true)
    {
        return new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = "en",
            OriginalLanguages = [],
            SkipLockedItems = skipLockedItems
        };
    }

    private void SetupLibraryItems(params BaseItem[] items)
    {
        _libraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>()))
            .Returns(items.ToList());
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build.yaml")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private static string GetBuildYamlValue(string[] lines, string key)
    {
        var line = lines.First(l => l.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));
        return line[(key.Length + 1)..].Trim().Trim('"');
    }

    private static bool IsListenerDeferred(LibraryItemListener listener, Guid itemId)
    {
        var lockField = typeof(LibraryItemListener).GetField("_itemStatesLock", BindingFlags.Instance | BindingFlags.NonPublic);
        var deferredField = typeof(LibraryItemListener).GetField("_deferredRechecks", BindingFlags.Instance | BindingFlags.NonPublic);
        var statesField = typeof(LibraryItemListener).GetField("_itemStates", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        Assert.NotNull(deferredField);
        Assert.NotNull(statesField);

        lock (lockField!.GetValue(listener)!)
        {
            var deferredRechecks = Assert.IsAssignableFrom<HashSet<Guid>>(deferredField!.GetValue(listener));
            var itemStates = Assert.IsAssignableFrom<System.Collections.IDictionary>(statesField!.GetValue(listener));
            return deferredRechecks.Contains(itemId) && !itemStates.Contains(itemId);
        }
    }

    private static int GetListenerStateCount(LibraryItemListener listener, string fieldName)
    {
        var field = typeof(LibraryItemListener).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var value = field!.GetValue(listener);
        var enumerable = Assert.IsAssignableFrom<System.Collections.IEnumerable>(value);
        return enumerable.Cast<object>().Count();
    }

    private PluginConfiguration CreateInheritConfig()
    {
        return new PluginConfiguration
        {
            EnabledLibraries = [_moviesLibraryId.ToString("N")],
            DefaultLanguage = string.Empty,
            OriginalLanguages = ["pl"]
        };
    }

    private static Movie CreateInheritMovie()
    {
        return new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Inherited Movie",
            OriginalLanguage = "fr",
            PreferredMetadataLanguage = "fr"
        };
    }

    public void Dispose()
    {
        BaseItem.LibraryManager = _previousLibraryManager!;
        BaseItem.ConfigurationManager = _previousConfigurationManager!;
    }

    private sealed class CapturingLogger : ILogger<MetadataLanguageService>
    {
        private readonly List<string> _warnings = new();

        public IReadOnlyList<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }
}
