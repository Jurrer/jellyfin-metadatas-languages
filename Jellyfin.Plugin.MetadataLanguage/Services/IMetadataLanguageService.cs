using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.MetadataLanguage.Services;

/// <summary>
/// Service responsible for evaluating and applying metadata language rules to library items.
/// </summary>
public interface IMetadataLanguageService
{
    /// <summary>
    /// Occurs when an application for an item finishes (successfully or not), after the item has been
    /// removed from the in-flight set. Listeners can use this to re-check items whose external update
    /// events were coalesced while the application was in flight.
    /// </summary>
#pragma warning disable CA1003 // The event payload is the completed item id itself; a dedicated EventArgs type would add no information.
    event EventHandler<Guid>? ItemApplicationCompleted;
#pragma warning restore CA1003

    /// <summary>
    /// Determines whether an item should be updated under the current plugin configuration.
    /// Returns <c>false</c> for our own updates (raised synchronously during our
    /// <c>UpdateItemAsync</c>/<c>RefreshFullItem</c> calls on the current async flow) and while an
    /// application for the item is already in flight; callers that coalesce events (such as
    /// <see cref="LibraryItemListener"/>) distinguish those cases via <see cref="IsSelfUpdate(Guid)"/>.
    /// </summary>
    /// <param name="item">The candidate library item.</param>
    /// <returns><c>true</c> if the item is eligible and requires a language update; otherwise <c>false</c>.</returns>
    bool ShouldProcessItem(BaseItem? item);

    /// <summary>
    /// Determines whether the current async flow is inside our own update/refresh for the given item,
    /// so an <c>ItemUpdated</c> event raised synchronously by that work is a self-event to ignore
    /// rather than a genuine external change to re-evaluate.
    /// </summary>
    /// <param name="itemId">The item id to check.</param>
    /// <returns><c>true</c> if this is our own in-flow update for the item; otherwise <c>false</c>.</returns>
    bool IsSelfUpdate(Guid itemId);

    /// <summary>
    /// Determines whether an application is currently in flight for the given item on any async flow.
    /// Callers that coalesce external events (such as <see cref="LibraryItemListener"/>) use this to
    /// defer an external event that arrives while a manual scan is updating the item, instead of
    /// dropping it because <see cref="ShouldProcessItem(BaseItem?)"/> returns <c>false</c> for in-flight items.
    /// </summary>
    /// <param name="itemId">The item id to check.</param>
    /// <returns><c>true</c> if an application for the item is in flight; otherwise <c>false</c>.</returns>
    bool IsInFlight(Guid itemId);

    /// <summary>
    /// Applies the metadata language rules to a single item.
    /// </summary>
    /// <param name="item">The item to evaluate and update.</param>
    /// <param name="applyMode">
    /// Both modes await <see cref="MediaBrowser.Controller.Providers.IProviderManager.RefreshFullItem"/> directly
    /// (never fire-and-forget queueing) and roll back <c>PreferredMetadataLanguage</c> if the refresh fails.
    /// <see cref="MetadataApplyMode.Automatic"/> additionally enforces the re-apply guard and records a guard
    /// entry only after a successful refresh (or a successful save that needs no refresh).
    /// <see cref="MetadataApplyMode.Manual"/> bypasses the re-apply guard and clears any existing guard entry
    /// for the item at the start of the pass, even if the item turns out to need no change or the pass fails.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if the item was updated; otherwise <c>false</c>.</returns>
    Task<bool> ApplyToItemAsync(BaseItem item, MetadataApplyMode applyMode, CancellationToken cancellationToken);

    /// <summary>
    /// Applies the metadata language rules to all eligible movies and series in the library.
    /// </summary>
    /// <param name="progress">Progress reporter (0 to 100).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of items updated.</returns>
    Task<int> ApplyToLibraryAsync(IProgress<double> progress, CancellationToken cancellationToken);

    /// <summary>
    /// Clears explicit per-item preferred metadata language overrides on all eligible movies
    /// and series in the selected libraries, so they inherit the library or server default,
    /// and refreshes items whose effective language changed.
    /// Unlike <see cref="ApplyToLibraryAsync"/>, this does not require any original languages
    /// to be configured to keep, nor any item to have an original language set.
    /// </summary>
    /// <param name="progress">Progress reporter (0 to 100).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of items whose overrides were cleared.</returns>
    Task<int> ClearLibraryOverridesAsync(IProgress<double> progress, CancellationToken cancellationToken);
}
