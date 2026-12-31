using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Data.Events;
using Jellyfin.Plugin.MetadataLanguage.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetadataLanguage.Services;

/// <summary>
/// Background service that listens for library item additions and updates and applies metadata language rules.
/// </summary>
public sealed class LibraryItemListener : BackgroundService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMetadataLanguageService _languageService;
    private readonly IProviderManager _providerManager;
    private readonly ILogger<LibraryItemListener> _logger;
    private readonly Func<PluginConfiguration?> _configurationProvider;
    private readonly TimeSpan _scanSettleDelay;
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private readonly Dictionary<Guid, ItemState> _itemStates = new();
    private readonly HashSet<Guid> _deferredRechecks = new();
    private readonly object _itemStatesLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryItemListener"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="languageService">Instance of the <see cref="IMetadataLanguageService"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{LibraryItemListener}"/> interface.</param>
    public LibraryItemListener(
        ILibraryManager libraryManager,
        IMetadataLanguageService languageService,
        IProviderManager providerManager,
        ILogger<LibraryItemListener> logger)
        : this(
            libraryManager,
            languageService,
            providerManager,
            logger,
            static () => Plugin.Instance?.Configuration,
            TimeSpan.FromMilliseconds(500))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryItemListener"/> class with a custom configuration provider for testing.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="languageService">Instance of the <see cref="IMetadataLanguageService"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{LibraryItemListener}"/> interface.</param>
    /// <param name="configurationProvider">Function returning the active plugin configuration, or null when the plugin is not loaded.</param>
    /// <param name="scanSettleDelay">Optional delay given to a running library scan to enter a series refresh before busy checks; defaults to zero.</param>
    internal LibraryItemListener(
        ILibraryManager libraryManager,
        IMetadataLanguageService languageService,
        IProviderManager providerManager,
        ILogger<LibraryItemListener> logger,
        Func<PluginConfiguration?> configurationProvider,
        TimeSpan? scanSettleDelay = null)
    {
        _libraryManager = libraryManager;
        _languageService = languageService;
        _providerManager = providerManager;
        _logger = logger;
        _configurationProvider = configurationProvider;
        _scanSettleDelay = scanSettleDelay ?? TimeSpan.Zero;
    }

    private enum ItemState
    {
        Pending,
        Processing,
        Requeue
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemUpdated += OnItemChanged;
        _languageService.ItemApplicationCompleted += OnItemApplicationCompleted;
        _providerManager.RefreshCompleted += OnProviderRefreshCompleted;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemChanged;
        _libraryManager.ItemUpdated -= OnItemChanged;
        _languageService.ItemApplicationCompleted -= OnItemApplicationCompleted;
        _providerManager.RefreshCompleted -= OnProviderRefreshCompleted;
        _channel.Writer.TryComplete();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        lock (_itemStatesLock)
        {
            _itemStates.Clear();
            _deferredRechecks.Clear();
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var itemId in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            lock (_itemStatesLock)
            {
                _itemStates[itemId] = ItemState.Processing;
            }

            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    var config = _configurationProvider();
                    if (config is null || !config.ApplyOnItemUpdate)
                    {
                        break;
                    }

                    if (_scanSettleDelay > TimeSpan.Zero && _libraryManager.IsScanRunning)
                    {
                        var possibleSeries = _libraryManager.GetItemById(itemId);
                        if (possibleSeries is Series)
                        {
                            try
                            {
                                await Task.Delay(_scanSettleDelay, stoppingToken).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                            {
                                break;
                            }
                        }
                    }

                    if (TryDeferIfBusy(itemId))
                    {
                        break;
                    }

                    var applied = false;
                    var applyResult = ItemApplyResult.NoChange;
                    try
                    {
                        var item = _libraryManager.GetItemById(itemId);
                        if (item is not null)
                        {
                            if (_languageService is MetadataLanguageService service)
                            {
                                applyResult = await service.ApplyToItemWithResultAsync(item, MetadataApplyMode.Automatic, stoppingToken).ConfigureAwait(false);
                                applied = applyResult == ItemApplyResult.Applied;
                            }
                            else
                            {
                                applied = await _languageService.ApplyToItemAsync(item, applyMode: MetadataApplyMode.Automatic, stoppingToken).ConfigureAwait(false);
                                applyResult = applied ? ItemApplyResult.Applied : ItemApplyResult.NoChange;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error applying metadata language rule to item {ItemId}", itemId);
                    }

                    if (applyResult == ItemApplyResult.SkippedInFlight)
                    {
                        if (TryDeferIfBusy(itemId))
                        {
                            break;
                        }

                        continue;
                    }

                    if (!applied && TryDeferIfBusy(itemId))
                    {
                        break;
                    }

                    bool requeue;
                    lock (_itemStatesLock)
                    {
                        if (_itemStates.TryGetValue(itemId, out var state) && state == ItemState.Requeue)
                        {
                            _itemStates[itemId] = ItemState.Processing;
                            requeue = true;
                        }
                        else
                        {
                            _itemStates.Remove(itemId);
                            requeue = false;
                        }
                    }

                    if (!requeue)
                    {
                        break;
                    }
                }
            }
            finally
            {
                lock (_itemStatesLock)
                {
                    if (_itemStates.TryGetValue(itemId, out var state)
                        && (state == ItemState.Processing || state == ItemState.Requeue))
                    {
                        _itemStates.Remove(itemId);
                    }
                }
            }
        }
    }

    private bool IsItemBusy(Guid itemId)
    {
        return _languageService.IsInFlight(itemId) || _providerManager.GetRefreshProgress(itemId).HasValue;
    }

    private bool TryDeferIfBusy(Guid itemId)
    {
        if (!IsItemBusy(itemId))
        {
            return false;
        }

        lock (_itemStatesLock)
        {
            _deferredRechecks.Add(itemId);
            _itemStates.Remove(itemId);
        }

        if (!IsItemBusy(itemId))
        {
            lock (_itemStatesLock)
            {
                if (_deferredRechecks.Remove(itemId))
                {
                    _itemStates[itemId] = ItemState.Processing;
                    return false;
                }

                return true;
            }
        }

        return true;
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        var config = _configurationProvider();
        if (config is null || !config.ApplyOnItemUpdate)
        {
            return;
        }

        var item = e.Item;
        if (item is null || _languageService.IsSelfUpdate(item.Id))
        {
            return;
        }

        lock (_itemStatesLock)
        {
            if (_itemStates.TryGetValue(item.Id, out var state))
            {
                if (state == ItemState.Processing)
                {
                    _itemStates[item.Id] = ItemState.Requeue;
                }

                // Pending or Requeue: the item is already scheduled, or will be re-evaluated
                // once the current run finishes, so coalesce this event into that pass.
                return;
            }
        }

        // An application for this item may be in flight on another flow (e.g. a manual library
        // scan), or Jellyfin may still be refreshing the item, rather than in this listener's own
        // processing loop. ShouldProcessItem would reject the event because of the in-flight guard,
        // so coalesce it into a deferred recheck that picks it up once the item is no longer busy.
        if (IsItemBusy(item.Id))
        {
            lock (_itemStatesLock)
            {
                _deferredRechecks.Add(item.Id);
            }

            if (!IsItemBusy(item.Id))
            {
                // The in-flight application finished in the race window above; its completion
                // notification may already have run (and missed the deferred entry) or may
                // still run and find it removed here. Either way, fall through to the normal
                // enqueue path instead of waiting for a notification that already fired.
                lock (_itemStatesLock)
                {
                    _deferredRechecks.Remove(item.Id);
                }
            }
            else
            {
                return;
            }
        }

        if (!_languageService.ShouldProcessItem(item))
        {
            return;
        }

        bool enqueue;
        lock (_itemStatesLock)
        {
            if (_itemStates.TryGetValue(item.Id, out var state))
            {
                if (state == ItemState.Processing)
                {
                    _itemStates[item.Id] = ItemState.Requeue;
                }

                enqueue = false;
            }
            else
            {
                _itemStates[item.Id] = ItemState.Pending;
                enqueue = true;
            }
        }

        if (enqueue && !_channel.Writer.TryWrite(item.Id))
        {
            lock (_itemStatesLock)
            {
                if (_itemStates.TryGetValue(item.Id, out var state) && state == ItemState.Pending)
                {
                    _itemStates.Remove(item.Id);
                }
            }
        }
    }

    private void OnProviderRefreshCompleted(object? sender, GenericEventArgs<BaseItem> e)
    {
        var itemId = e.Argument?.Id ?? Guid.Empty;
        if (itemId == Guid.Empty)
        {
            return;
        }

        TryEnqueueDeferredRecheck(itemId);
    }

    private void OnItemApplicationCompleted(object? sender, Guid itemId)
    {
        TryEnqueueDeferredRecheck(itemId);
    }

    private void TryEnqueueDeferredRecheck(Guid itemId)
    {
        if (IsItemBusy(itemId))
        {
            return;
        }

        lock (_itemStatesLock)
        {
            if (!_deferredRechecks.Contains(itemId) || _itemStates.ContainsKey(itemId) || IsItemBusy(itemId))
            {
                return;
            }

            _deferredRechecks.Remove(itemId);

            var config = _configurationProvider();
            if (config is null || !config.ApplyOnItemUpdate)
            {
                return;
            }

            _itemStates[itemId] = ItemState.Pending;
            if (!_channel.Writer.TryWrite(itemId))
            {
                _itemStates.Remove(itemId);
            }
        }
    }
}
