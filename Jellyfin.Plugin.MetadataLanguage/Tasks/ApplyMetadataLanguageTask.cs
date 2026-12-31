using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MetadataLanguage.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.MetadataLanguage.Tasks;

/// <summary>
/// Scheduled task that applies metadata language rules across the library.
/// </summary>
public class ApplyMetadataLanguageTask : IScheduledTask
{
    private readonly IMetadataLanguageService _languageService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApplyMetadataLanguageTask"/> class.
    /// </summary>
    /// <param name="languageService">Instance of the <see cref="IMetadataLanguageService"/> interface.</param>
    public ApplyMetadataLanguageTask(IMetadataLanguageService languageService)
    {
        _languageService = languageService;
    }

    /// <inheritdoc />
    public string Name => "Apply metadata language rules";

    /// <inheritdoc />
    public string Key => "ApplyMetadataLanguage";

    /// <inheritdoc />
    public string Description => "Applies the Metadata Language plugin rules to all movies and series in the selected libraries and refreshes items whose language changed.";

    /// <inheritdoc />
    public string Category => "Library";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _languageService.ApplyToLibraryAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return [];
    }
}
