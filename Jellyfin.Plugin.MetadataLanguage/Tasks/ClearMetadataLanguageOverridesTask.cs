using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MetadataLanguage.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.MetadataLanguage.Tasks;

/// <summary>
/// Scheduled task that clears explicit per-item preferred metadata language overrides
/// across the library.
/// </summary>
public class ClearMetadataLanguageOverridesTask : IScheduledTask
{
    private readonly IMetadataLanguageService _languageService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClearMetadataLanguageOverridesTask"/> class.
    /// </summary>
    /// <param name="languageService">Instance of the <see cref="IMetadataLanguageService"/> interface.</param>
    public ClearMetadataLanguageOverridesTask(IMetadataLanguageService languageService)
    {
        _languageService = languageService;
    }

    /// <inheritdoc />
    public string Name => "Clear metadata language overrides";

    /// <inheritdoc />
    public string Key => "ClearMetadataLanguageOverrides";

    /// <inheritdoc />
    public string Description => "Clears explicit per-item preferred metadata language overrides on movies and series in the selected libraries so they inherit the library or server default, and refreshes items whose effective language changed.";

    /// <inheritdoc />
    public string Category => "Library";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _languageService.ClearLibraryOverridesAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return [];
    }
}
