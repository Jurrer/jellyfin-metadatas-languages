using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetadataLanguage.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetadataLanguage.Services;

/// <summary>
/// Evaluates and applies metadata language rules to movies and series in the library.
/// </summary>
public sealed class MetadataLanguageService : IMetadataLanguageService, IDisposable
{
    private const int MaxRefreshPasses = 2;
    private const int ReapplyCachePruneThreshold = 512;
    private const long ReapplyCachePruneIntervalTicks = TimeSpan.TicksPerMinute;

    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly ILocalizationManager _localizationManager;
    private readonly IFileSystem _fileSystem;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly ILogger<MetadataLanguageService> _logger;
    private readonly Func<PluginConfiguration?> _configurationProvider;
    private readonly TimeSpan _reapplyGuardWindow;
    private readonly ConcurrentDictionary<Guid, (string Language, DateTimeOffset Timestamp, bool WarningLogged)> _recentApplications = new();
    private readonly ConcurrentDictionary<Guid, Guid> _inFlightApplications = new();
    private readonly AsyncLocal<Guid> _selfUpdateToken = new();
    private readonly SemaphoreSlim _libraryScanLock = new(1, 1);
    private long _lastPruneUtcTicks;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="MetadataLanguageService"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="localizationManager">Instance of the <see cref="ILocalizationManager"/> interface.</param>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface.</param>
    /// <param name="serverConfigurationManager">Instance of the <see cref="IServerConfigurationManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{MetadataLanguageService}"/> interface.</param>
    public MetadataLanguageService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        ILocalizationManager localizationManager,
        IFileSystem fileSystem,
        IServerConfigurationManager serverConfigurationManager,
        ILogger<MetadataLanguageService> logger)
        : this(
            libraryManager,
            providerManager,
            localizationManager,
            fileSystem,
            serverConfigurationManager,
            logger,
            static () => Plugin.Instance?.Configuration)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MetadataLanguageService"/> class with a custom configuration provider for testing.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="localizationManager">Instance of the <see cref="ILocalizationManager"/> interface.</param>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface.</param>
    /// <param name="serverConfigurationManager">Instance of the <see cref="IServerConfigurationManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{MetadataLanguageService}"/> interface.</param>
    /// <param name="configurationProvider">Function returning the active plugin configuration, or null when the plugin is not loaded.</param>
    /// <param name="reapplyGuardWindow">How long a successfully applied language suppresses re-applying the same value; defaults to ten minutes.</param>
    internal MetadataLanguageService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        ILocalizationManager localizationManager,
        IFileSystem fileSystem,
        IServerConfigurationManager serverConfigurationManager,
        ILogger<MetadataLanguageService> logger,
        Func<PluginConfiguration?> configurationProvider,
        TimeSpan? reapplyGuardWindow = null)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _localizationManager = localizationManager;
        _fileSystem = fileSystem;
        _serverConfigurationManager = serverConfigurationManager;
        _logger = logger;
        _configurationProvider = configurationProvider;
        _reapplyGuardWindow = reapplyGuardWindow ?? TimeSpan.FromMinutes(10);
    }

    /// <inheritdoc />
#pragma warning disable CA1003 // The event payload is the completed item id itself; a dedicated EventArgs type would add no information.
    public event EventHandler<Guid>? ItemApplicationCompleted;
#pragma warning restore CA1003

    /// <inheritdoc />
    public bool ShouldProcessItem(BaseItem? item)
    {
        if (item is null || IsSelfUpdate(item.Id) || _inFlightApplications.ContainsKey(item.Id))
        {
            return false;
        }

        var config = _configurationProvider();
        if (config is null || !IsEligibleItem(item, config))
        {
            return false;
        }

        var decision = EvaluateItem(item, config);
        return decision.NeedsSave;
    }

    /// <inheritdoc />
    public bool IsSelfUpdate(Guid itemId)
    {
        var token = _selfUpdateToken.Value;
        return itemId != Guid.Empty
            && token != Guid.Empty
            && _inFlightApplications.TryGetValue(itemId, out var inFlightToken)
            && inFlightToken == token;
    }

    /// <inheritdoc />
    public bool IsInFlight(Guid itemId)
    {
        return _inFlightApplications.ContainsKey(itemId);
    }

    /// <inheritdoc />
    public async Task<bool> ApplyToItemAsync(BaseItem item, MetadataApplyMode applyMode, CancellationToken cancellationToken)
    {
        var result = await ApplyToItemWithResultAsync(item, applyMode, cancellationToken).ConfigureAwait(false);
        return result == ItemApplyResult.Applied;
    }

    internal async Task<ItemApplyResult> ApplyToItemWithResultAsync(BaseItem item, MetadataApplyMode applyMode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);

        var config = _configurationProvider();
        if (config is null)
        {
            return ItemApplyResult.NoChange;
        }

        if (applyMode == MetadataApplyMode.Automatic && !config.ApplyOnItemUpdate)
        {
            return ItemApplyResult.NoChange;
        }

        return await ApplyToItemCoreAsync(item, config, applyMode, skipLibraryMembershipCheck: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ItemApplyResult> ApplyToItemCoreAsync(
        BaseItem item,
        PluginConfiguration config,
        MetadataApplyMode applyMode,
        bool skipLibraryMembershipCheck,
        CancellationToken cancellationToken)
    {
        var applicationToken = Guid.NewGuid();
        if (!_inFlightApplications.TryAdd(item.Id, applicationToken))
        {
            return ItemApplyResult.SkippedInFlight;
        }

        // Mark this async flow as the owner of this item for the duration of the pass, so
        // ItemUpdated events raised synchronously by our own UpdateItemAsync / RefreshFullItem
        // calls (including a rollback update) can be told apart from external events arriving
        // on other flows. External events are handled by LibraryItemListener coalescing.
        // The marker is a fresh per-application token rather than the item id: a background
        // task spawned during the pass captures this ExecutionContext, but once the pass
        // finishes (and any later pass uses a new token) the stale token can never match
        // the in-flight entry again. See IsSelfUpdate.
        var previousSelfUpdateToken = _selfUpdateToken.Value;
        _selfUpdateToken.Value = applicationToken;
        try
        {
            if (applyMode == MetadataApplyMode.Manual)
            {
                _recentApplications.TryRemove(item.Id, out _);
            }

            if (!IsEligibleItem(item, config, checkEnabledLibrary: !skipLibraryMembershipCheck))
            {
                return ItemApplyResult.NoChange;
            }

            var decision = EvaluateItem(item, config);
            if (!decision.NeedsSave)
            {
                return ItemApplyResult.NoChange;
            }

            if (applyMode == MetadataApplyMode.Automatic
                && WasRecentlyApplied(item.Id, decision.TargetPreferredLanguage))
            {
                if (TryMarkGuardWarningLogged(item.Id, decision.TargetPreferredLanguage))
                {
                    _logger.LogWarning(
                        "Skipping metadata language update for {ItemType} {Name} ({ItemId}): {Language} was already applied within the last {GuardWindow} but keeps reverting. A local NFO file with a conflicting <Language> element or a manual per-item metadata edit is the most likely cause.",
                        item.GetType().Name,
                        item.Name,
                        item.Id,
                        decision.TargetPreferredLanguage,
                        _reapplyGuardWindow);
                }

                return ItemApplyResult.NoChange;
            }

            if (item.IsLocked)
            {
                _logger.LogWarning(
                    "Updating metadata language for locked {ItemType} {Name} ({ItemId}): the item has full metadata locking enabled, so Jellyfin will not run metadata providers on the item itself until unlocked; for a TV series, unlocked seasons and episodes will still refresh.",
                    item.GetType().Name,
                    item.Name,
                    item.Id);
            }

            var previousExplicit = item.PreferredMetadataLanguage;
            var previousEffective = item.GetPreferredMetadataLanguage();
            _logger.LogInformation(
                "Updating metadata language for {ItemType} {Name} (original: {OriginalLanguage}): {PreviousLanguage} -> {TargetLanguage}",
                item.GetType().Name,
                item.Name,
                item.OriginalLanguage,
                previousEffective,
                decision.EffectiveLanguage);

            var currentDecision = decision;
            var finalTargetLanguage = decision.TargetPreferredLanguage;

            // A full refresh replaces all metadata, so a provider may correct OriginalLanguage
            // (and with it the target language) during the refresh. Re-evaluate after each refresh
            // and, bounded by MaxRefreshPasses, apply a differing new target in a further pass.
            // previousExplicit intentionally stays at the pre-pass value across passes so a failure
            // in a later pass rolls back to the value from before this whole application.
            for (var pass = 1; pass <= MaxRefreshPasses; pass++)
            {
                item.PreferredMetadataLanguage = currentDecision.TargetPreferredLanguage;
                try
                {
                    await _libraryManager.UpdateItemAsync(item, item.GetParent()!, ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    if (pass > 1)
                    {
                        await RollbackPreferredLanguageAsync(item, previousExplicit).ConfigureAwait(false);
                    }
                    else
                    {
                        item.PreferredMetadataLanguage = previousExplicit;
                    }

                    throw;
                }

                if (!currentDecision.NeedsRefresh)
                {
                    break;
                }

                var refreshOptions = CreateRefreshOptions(config);
                var previousDateLastRefreshed = item.DateLastRefreshed;
                var refreshSentinel = previousDateLastRefreshed > DateTime.MinValue
                    ? previousDateLastRefreshed.AddTicks(-1)
                    : DateTime.MinValue;
                item.DateLastRefreshed = refreshSentinel;
                try
                {
                    await _providerManager.RefreshFullItem(item, refreshOptions, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await RollbackPreferredLanguageAsync(item, previousExplicit, previousDateLastRefreshed).ConfigureAwait(false);
                    throw;
                }

                if (item.DateLastRefreshed == refreshSentinel)
                {
                    _logger.LogWarning(
                        "Metadata refresh for {ItemType} {Name} ({ItemId}) completed without updating DateLastRefreshed, indicating a provider failure swallowed by Jellyfin (the metadata/image refresh did not succeed); rolling back PreferredMetadataLanguage from {TargetLanguage} to {PreviousLanguage} so a later retry can re-apply it.",
                        item.GetType().Name,
                        item.Name,
                        item.Id,
                        currentDecision.TargetPreferredLanguage,
                        previousExplicit);
                    await RollbackPreferredLanguageAsync(item, previousExplicit, previousDateLastRefreshed).ConfigureAwait(false);
                    return ItemApplyResult.NoChange;
                }

                var postRefreshDecision = EvaluateItem(item, config);
                if (!postRefreshDecision.NeedsSave)
                {
                    // Under the redundant-clear rule the pass target is empty; if the refresh
                    // re-merged an explicit override that merely matches the inherited language
                    // (likely a local NFO <Language> element), clear it again instead of
                    // accepting the redundant value.
                    if (string.IsNullOrEmpty(currentDecision.TargetPreferredLanguage)
                        && !string.IsNullOrEmpty(item.PreferredMetadataLanguage))
                    {
                        var reMergedLanguage = MetadataLanguageResolver.NormalizePreferredLanguage(item.PreferredMetadataLanguage, _localizationManager);
                        var inheritedAfterRefresh = MetadataLanguageResolver.NormalizePreferredLanguage(GetInheritedLibraryLanguage(item), _localizationManager);
                        if (string.Equals(reMergedLanguage, inheritedAfterRefresh, StringComparison.OrdinalIgnoreCase))
                        {
                            _logger.LogWarning(
                                "Metadata refresh for {ItemType} {Name} ({ItemId}) re-merged a redundant preferred metadata language {Language} matching the inherited language {InheritedLanguage}; clearing it again. A local NFO file with a conflicting <Language> element is the most likely cause.",
                                item.GetType().Name,
                                item.Name,
                                item.Id,
                                reMergedLanguage,
                                inheritedAfterRefresh);
                            var valueBeforeRestore = item.PreferredMetadataLanguage;
                            item.PreferredMetadataLanguage = string.Empty;
                            try
                            {
                                await _libraryManager.UpdateItemAsync(item, item.GetParent()!, ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                item.PreferredMetadataLanguage = valueBeforeRestore;
                                throw;
                            }

                            finalTargetLanguage = string.Empty;
                            break;
                        }
                    }

                    // The item already satisfies the rules after the refresh, either because
                    // PreferredMetadataLanguage stayed at the target or because the refresh
                    // updated OriginalLanguage and PreferredMetadataLanguage together to a
                    // valid state (or OriginalLanguage became empty). Accept the refreshed
                    // value instead of restoring against the stale pass target.
                    finalTargetLanguage = MetadataLanguageResolver.NormalizePreferredLanguage(item.PreferredMetadataLanguage, _localizationManager);
                    break;
                }

                if (!string.Equals(postRefreshDecision.TargetPreferredLanguage, currentDecision.TargetPreferredLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    if (pass < MaxRefreshPasses)
                    {
                        currentDecision = postRefreshDecision;
                        finalTargetLanguage = currentDecision.TargetPreferredLanguage;
                        continue;
                    }

                    _logger.LogWarning(
                        "Metadata refresh for {ItemType} {Name} ({ItemId}) keeps changing the original language: after pass {Pass} the target language would change from {CurrentTargetLanguage} to {NewTargetLanguage}; stopping after {MaxRefreshPasses} passes to avoid an infinite refresh loop.",
                        item.GetType().Name,
                        item.Name,
                        item.Id,
                        pass,
                        currentDecision.TargetPreferredLanguage,
                        postRefreshDecision.TargetPreferredLanguage,
                        MaxRefreshPasses);
                    break;
                }

                // The item still wants the same target language, so a local NFO
                // reader/provider run during the refresh must have merged a <language>
                // value back onto the item and silently undone the change we just saved.
                var languageAfterRefresh = MetadataLanguageResolver.NormalizePreferredLanguage(item.PreferredMetadataLanguage, _localizationManager);
                _logger.LogWarning(
                    "Metadata refresh for {ItemType} {Name} ({ItemId}) reverted the preferred metadata language to {LanguageAfterRefresh}; restoring the target language {TargetLanguage}. A local NFO file with a conflicting <Language> element is the most likely cause.",
                    item.GetType().Name,
                    item.Name,
                    item.Id,
                    languageAfterRefresh,
                    currentDecision.TargetPreferredLanguage);
                var valueBeforeNfoRestore = item.PreferredMetadataLanguage;
                item.PreferredMetadataLanguage = currentDecision.TargetPreferredLanguage;
                try
                {
                    await _libraryManager.UpdateItemAsync(item, item.GetParent()!, ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    item.PreferredMetadataLanguage = valueBeforeNfoRestore;
                    throw;
                }

                break;
            }

            if (applyMode == MetadataApplyMode.Automatic)
            {
                RecordApplication(item.Id, finalTargetLanguage);
            }

            return ItemApplyResult.Applied;
        }
        finally
        {
            _selfUpdateToken.Value = previousSelfUpdateToken;
            _inFlightApplications.TryRemove(new KeyValuePair<Guid, Guid>(item.Id, applicationToken));
            try
            {
                ItemApplicationCompleted?.Invoke(this, item.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to notify listeners that metadata language application completed for {Name} ({ItemId}).",
                    item.Name,
                    item.Id);
            }
        }
    }

    private async Task RollbackPreferredLanguageAsync(BaseItem item, string? previousExplicit, DateTime? previousDateLastRefreshed = null)
    {
        item.PreferredMetadataLanguage = previousExplicit;
        if (previousDateLastRefreshed.HasValue)
        {
            item.DateLastRefreshed = previousDateLastRefreshed.Value;
        }

        try
        {
            await _libraryManager.UpdateItemAsync(item, item.GetParent()!, ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackException)
        {
            _logger.LogWarning(
                rollbackException,
                "Failed to roll back metadata language for {Name} ({ItemId}).",
                item.Name,
                item.Id);
        }
    }

    /// <inheritdoc />
    public async Task<int> ApplyToLibraryAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        await _libraryScanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ApplyToLibraryCoreAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _libraryScanLock.Release();
        }
    }

    private async Task<int> ApplyToLibraryCoreAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = _configurationProvider();
        if (config is null)
        {
            _logger.LogWarning("Metadata language scan skipped: plugin configuration is unavailable.");
            progress.Report(100);
            return 0;
        }

        var enabledLibraryIds = GetEnabledLibraryIds(config);
        if (enabledLibraryIds.Count == 0)
        {
            _logger.LogInformation("Metadata language scan skipped: no libraries are selected.");
            progress.Report(100);
            return 0;
        }

        if (config.OriginalLanguages is null || !config.OriginalLanguages.Any(static language => !string.IsNullOrWhiteSpace(language)))
        {
            _logger.LogInformation("Metadata language scan skipped: no original languages are configured to keep.");
            progress.Report(100);
            return 0;
        }

        List<BaseItem> parents = enabledLibraryIds.Select(_libraryManager.GetItemById).Where(static folder => folder is not null).ToList()!;
        if (parents.Count == 0)
        {
            _logger.LogWarning("Metadata language scan skipped: none of the selected libraries could be found.");
            progress.Report(100);
            return 0;
        }

        var items = _libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                IsVirtualItem = false,
                Recursive = true
            },
            parents);

        var total = items.Count;
        if (total == 0)
        {
            progress.Report(100);
            return 0;
        }

        var updatedCount = 0;
        var missingOriginalLanguageCount = 0;

        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = items[i];
            if (string.IsNullOrWhiteSpace(item.OriginalLanguage))
            {
                missingOriginalLanguageCount++;
            }
            else
            {
                try
                {
                    if (await ApplyToItemCoreAsync(item, config, MetadataApplyMode.Manual, skipLibraryMembershipCheck: true, cancellationToken).ConfigureAwait(false) == ItemApplyResult.Applied)
                    {
                        updatedCount++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to update metadata language for {Name} ({ItemId})", item.Name, item.Id);
                }
            }

            progress.Report(((double)(i + 1) / total) * 100);
        }

        _logger.LogInformation(
            "Metadata language scan finished: updated {UpdatedCount} of {TotalCount} items ({MissingCount} skipped without original language, default: {DefaultLanguage}, keep original: [{OriginalLanguages}])",
            updatedCount,
            total,
            missingOriginalLanguageCount,
            config.DefaultLanguage,
            string.Join(", ", config.OriginalLanguages ?? []));

        return updatedCount;
    }

    /// <inheritdoc />
    public async Task<int> ClearLibraryOverridesAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        await _libraryScanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ClearLibraryOverridesCoreAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _libraryScanLock.Release();
        }
    }

    private async Task<int> ClearLibraryOverridesCoreAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = _configurationProvider();
        if (config is null)
        {
            _logger.LogWarning("Metadata language override clearing skipped: plugin configuration is unavailable.");
            progress.Report(100);
            return 0;
        }

        var enabledLibraryIds = GetEnabledLibraryIds(config);
        if (enabledLibraryIds.Count == 0)
        {
            _logger.LogInformation("Metadata language override clearing skipped: no libraries are selected.");
            progress.Report(100);
            return 0;
        }

        List<BaseItem> parents = enabledLibraryIds.Select(_libraryManager.GetItemById).Where(static folder => folder is not null).ToList()!;
        if (parents.Count == 0)
        {
            _logger.LogWarning("Metadata language override clearing skipped: none of the selected libraries could be found.");
            progress.Report(100);
            return 0;
        }

        var items = _libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                IsVirtualItem = false,
                Recursive = true
            },
            parents);

        var total = items.Count;
        if (total == 0)
        {
            progress.Report(100);
            return 0;
        }

        var clearedCount = 0;

        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = items[i];
            try
            {
                if (await ClearLibraryOverrideAsync(item, config, cancellationToken).ConfigureAwait(false))
                {
                    clearedCount++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to clear metadata language override for {Name} ({ItemId})", item.Name, item.Id);
            }

            progress.Report(((double)(i + 1) / total) * 100);
        }

        _logger.LogInformation(
            "Metadata language override clearing finished: cleared {ClearedCount} of {TotalCount} items",
            clearedCount,
            total);

        return clearedCount;
    }

    private async Task<bool> ClearLibraryOverrideAsync(BaseItem item, PluginConfiguration config, CancellationToken cancellationToken)
    {
        if ((config.SkipLockedItems && item.IsLocked)
            || string.IsNullOrEmpty(item.PreferredMetadataLanguage))
        {
            return false;
        }

        var applicationToken = Guid.NewGuid();
        if (!_inFlightApplications.TryAdd(item.Id, applicationToken))
        {
            _logger.LogWarning(
                "Skipping clearing metadata language override for {ItemType} {Name} ({ItemId}): an update is already in flight for this item.",
                item.GetType().Name,
                item.Name,
                item.Id);
            return false;
        }

        // As in ApplyToItemCoreAsync, mark this async flow as the owner of the item so our
        // own UpdateItemAsync / RefreshFullItem calls (including a rollback update) are not
        // mistaken for genuine external updates by LibraryItemListener.
        var previousSelfUpdateToken = _selfUpdateToken.Value;
        _selfUpdateToken.Value = applicationToken;
        try
        {
            _recentApplications.TryRemove(item.Id, out _);

            var previousExplicit = item.PreferredMetadataLanguage;
            var previousEffective = item.GetPreferredMetadataLanguage();
            var inheritedLanguage = GetInheritedLibraryLanguage(item);
            var normalizedPreviousEffective = MetadataLanguageResolver.NormalizePreferredLanguage(previousEffective, _localizationManager);
            var normalizedInherited = MetadataLanguageResolver.NormalizePreferredLanguage(inheritedLanguage, _localizationManager);
            var needsRefresh = !string.Equals(normalizedPreviousEffective, normalizedInherited, StringComparison.OrdinalIgnoreCase);

            if (item.IsLocked)
            {
                _logger.LogWarning(
                    "Clearing metadata language override for locked {ItemType} {Name} ({ItemId}): the item has full metadata locking enabled, so Jellyfin will not run metadata providers on the item itself until unlocked; for a TV series, unlocked seasons and episodes will still refresh.",
                    item.GetType().Name,
                    item.Name,
                    item.Id);
            }

            _logger.LogInformation(
                "Clearing metadata language override for {ItemType} {Name}: {PreviousLanguage} -> inherited {InheritedLanguage}",
                item.GetType().Name,
                item.Name,
                previousEffective,
                normalizedInherited);

            item.PreferredMetadataLanguage = string.Empty;
            try
            {
                await _libraryManager.UpdateItemAsync(item, item.GetParent()!, ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                item.PreferredMetadataLanguage = previousExplicit;
                throw;
            }

            if (needsRefresh)
            {
                var previousDateLastRefreshed = item.DateLastRefreshed;
                var refreshSentinel = previousDateLastRefreshed > DateTime.MinValue
                    ? previousDateLastRefreshed.AddTicks(-1)
                    : DateTime.MinValue;
                item.DateLastRefreshed = refreshSentinel;
                try
                {
                    await _providerManager.RefreshFullItem(item, CreateRefreshOptions(config), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await RollbackPreferredLanguageAsync(item, previousExplicit, previousDateLastRefreshed).ConfigureAwait(false);
                    throw;
                }

                if (item.DateLastRefreshed == refreshSentinel)
                {
                    _logger.LogWarning(
                        "Metadata refresh for {ItemType} {Name} ({ItemId}) completed without updating DateLastRefreshed, indicating a provider failure swallowed by Jellyfin (the metadata/image refresh did not succeed); rolling back PreferredMetadataLanguage from {TargetLanguage} to {PreviousLanguage} so a later retry can re-apply it.",
                        item.GetType().Name,
                        item.Name,
                        item.Id,
                        string.Empty,
                        previousExplicit);
                    await RollbackPreferredLanguageAsync(item, previousExplicit, previousDateLastRefreshed).ConfigureAwait(false);
                    return false;
                }

                if (!string.IsNullOrEmpty(item.PreferredMetadataLanguage))
                {
                    _logger.LogWarning(
                        "Metadata refresh for {ItemType} {Name} ({ItemId}) re-merged preferred metadata language {LanguageAfterRefresh}; clearing it again. A local NFO file with a conflicting <Language> element is the most likely cause.",
                        item.GetType().Name,
                        item.Name,
                        item.Id,
                        item.PreferredMetadataLanguage);
                    var valueBeforeRestore = item.PreferredMetadataLanguage;
                    item.PreferredMetadataLanguage = string.Empty;
                    try
                    {
                        await _libraryManager.UpdateItemAsync(item, item.GetParent()!, ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        item.PreferredMetadataLanguage = valueBeforeRestore;
                        throw;
                    }
                }
            }

            return true;
        }
        finally
        {
            _selfUpdateToken.Value = previousSelfUpdateToken;
            _inFlightApplications.TryRemove(new KeyValuePair<Guid, Guid>(item.Id, applicationToken));
            try
            {
                ItemApplicationCompleted?.Invoke(this, item.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to notify listeners that metadata language application completed for {Name} ({ItemId}).",
                    item.Name,
                    item.Id);
            }
        }
    }

    private static HashSet<Guid> GetEnabledLibraryIds(PluginConfiguration config)
    {
        var result = new HashSet<Guid>();
        if (config.EnabledLibraries is null)
        {
            return result;
        }

        foreach (var libraryId in config.EnabledLibraries)
        {
            if (Guid.TryParse(libraryId, out var parsed) && parsed != Guid.Empty)
            {
                result.Add(parsed);
            }
        }

        return result;
    }

    private bool IsEligibleItem(BaseItem? item, PluginConfiguration config)
    {
        return IsEligibleItem(item, config, checkEnabledLibrary: true);
    }

    private bool IsEligibleItem(BaseItem? item, PluginConfiguration config, bool checkEnabledLibrary)
    {
        if (item is not (Movie or Series))
        {
            return false;
        }

        if (item.IsVirtualItem)
        {
            return false;
        }

        if (config.SkipLockedItems && item.IsLocked)
        {
            return false;
        }

        // Cheap checks first: avoid the GetCollectionFolders walks in IsInEnabledLibrary on
        // Jellyfin's scan/update thread when the item has no original language yet or the
        // plugin has no languages configured to keep.
        if (string.IsNullOrWhiteSpace(item.OriginalLanguage))
        {
            return false;
        }

        if (config.OriginalLanguages is null || !config.OriginalLanguages.Any(static language => !string.IsNullOrWhiteSpace(language)))
        {
            return false;
        }

        return !checkEnabledLibrary || IsInEnabledLibrary(item, GetEnabledLibraryIds(config));
    }

    private bool IsInEnabledLibrary(BaseItem item, HashSet<Guid> enabledLibraryIds)
    {
        if (enabledLibraryIds.Count == 0)
        {
            return false;
        }

        var folders = _libraryManager.GetCollectionFolders(item);
        if (folders is null || folders.Count == 0)
        {
            return false;
        }

        return folders.Any(folder => enabledLibraryIds.Contains(folder.Id));
    }

    private LanguageDecision EvaluateItem(BaseItem item, PluginConfiguration config)
    {
        var currentEffective = item.GetPreferredMetadataLanguage();

        // Without an explicit value the effective language already is the inherited one, so skip the walk.
        var inheritedLanguage = string.IsNullOrEmpty(item.PreferredMetadataLanguage)
            ? currentEffective
            : GetInheritedLibraryLanguage(item);

        return MetadataLanguageResolver.Evaluate(
            item.OriginalLanguage,
            item.PreferredMetadataLanguage,
            currentEffective,
            inheritedLanguage,
            config,
            _localizationManager);
    }

    private string GetInheritedLibraryLanguage(BaseItem item)
    {
        // Mirrors BaseItem.GetPreferredMetadataLanguage() without the item's own value.
        var parentLang = item.GetParents()
            .Select(i => i.PreferredMetadataLanguage)
            .FirstOrDefault(i => !string.IsNullOrEmpty(i));
        if (!string.IsNullOrEmpty(parentLang))
        {
            return parentLang;
        }

        var collectionLang = _libraryManager.GetCollectionFolders(item)
            ?.Select(i => i.PreferredMetadataLanguage)
            .FirstOrDefault(i => !string.IsNullOrEmpty(i));
        if (!string.IsNullOrEmpty(collectionLang))
        {
            return collectionLang;
        }

        var libraryLang = _libraryManager.GetLibraryOptions(item)?.PreferredMetadataLanguage;
        if (!string.IsNullOrEmpty(libraryLang))
        {
            return libraryLang;
        }

        return _serverConfigurationManager.Configuration.PreferredMetadataLanguage ?? string.Empty;
    }

    private MetadataRefreshOptions CreateRefreshOptions(PluginConfiguration config)
    {
        return new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = config.RefreshImages ? MetadataRefreshMode.FullRefresh : MetadataRefreshMode.None,
            ReplaceAllMetadata = true,
            ReplaceAllImages = config.RefreshImages,
            ForceSave = true,
            IsAutomated = true,
            RemoveOldMetadata = false
        };
    }

    private bool WasRecentlyApplied(Guid itemId, string language)
    {
        return _recentApplications.TryGetValue(itemId, out var recent)
            && string.Equals(recent.Language, language, StringComparison.OrdinalIgnoreCase)
            && DateTimeOffset.UtcNow - recent.Timestamp < _reapplyGuardWindow;
    }

    private bool TryMarkGuardWarningLogged(Guid itemId, string language)
    {
        while (_recentApplications.TryGetValue(itemId, out var recent))
        {
            if (recent.WarningLogged
                || !string.Equals(recent.Language, language, StringComparison.OrdinalIgnoreCase)
                || DateTimeOffset.UtcNow - recent.Timestamp >= _reapplyGuardWindow)
            {
                return false;
            }

            var updated = (recent.Language, recent.Timestamp, true);
            if (_recentApplications.TryUpdate(itemId, updated, recent))
            {
                return true;
            }
        }

        return false;
    }

    private void RecordApplication(Guid itemId, string language)
    {
        // Prune expired entries so the dictionary stays bounded over long server uptimes.
        // Throttle pruning to at most once per minute: concurrent callers that lose the
        // CompareExchange race (or arrive within the interval) skip the O(n) walk.
        if (_recentApplications.Count > ReapplyCachePruneThreshold)
        {
            var now = DateTimeOffset.UtcNow;
            var lastPruneUtcTicks = Interlocked.Read(ref _lastPruneUtcTicks);
            if (now.UtcTicks - lastPruneUtcTicks >= ReapplyCachePruneIntervalTicks
                && Interlocked.CompareExchange(ref _lastPruneUtcTicks, now.UtcTicks, lastPruneUtcTicks) == lastPruneUtcTicks)
            {
                var cutoff = now - _reapplyGuardWindow;
                foreach (var entry in _recentApplications)
                {
                    if (entry.Value.Timestamp < cutoff)
                    {
                        _recentApplications.TryRemove(entry);
                    }
                }
            }
        }

        _recentApplications[itemId] = (language, DateTimeOffset.UtcNow, false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _libraryScanLock.Dispose();
        }

        _disposed = true;
    }
}
