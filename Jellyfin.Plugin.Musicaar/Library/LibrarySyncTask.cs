using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Accounts;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// Scheduled task "Sync Musicaar library": writes the .strm library, scans it, then makes the sync's playlists private
/// Jellyfin playlists of their owner (they need the items the scan added).
/// </summary>
public class LibrarySyncTask : IScheduledTask
{
    /// <summary>The task key.</summary>
    public const string TaskKey = "MusicaarLibrarySync";

    private readonly LibrarySync _sync;
    private readonly ILibraryManager _libraryManager;
    private readonly TrackUsage _usage;
    private readonly IJellyfinPlaylists _jellyfin;
    private readonly ILogger<LibrarySyncTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibrarySyncTask"/> class.
    /// </summary>
    /// <param name="sync">The library sync.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="usage">Tells which tracks are in use (never removed).</param>
    /// <param name="jellyfin">Jellyfin's playlists (the sync's playlists are made there).</param>
    /// <param name="logger">The logger.</param>
    public LibrarySyncTask(LibrarySync sync, ILibraryManager libraryManager, TrackUsage usage, IJellyfinPlaylists jellyfin, ILogger<LibrarySyncTask> logger)
    {
        _sync = sync;
        _libraryManager = libraryManager;
        _usage = usage;
        _jellyfin = jellyfin;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Sync Musicaar library";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <inheritdoc />
    public string Description => "Writes the Musicaar albums, playlists and saved songs chosen in the plugin settings to the library folder, then scans it.";

    /// <inheritdoc />
    public string Category => "Musicaar";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var result = await _sync.RunAsync(new Progress<double>(p => progress.Report(p * 0.8)), cancellationToken, LibraryWarning(), _usage.IsInUse).ConfigureAwait(false);
        if (result.Changed)
        {
            await _libraryManager.ValidateMediaLibrary(new Progress<double>(p => progress.Report(80 + (p * 0.15))), cancellationToken).ConfigureAwait(false);
        }

        // after the scan: the items of the tracks exist now
        if (result.PlaylistFiles is { } playlists)
        {
            await _sync.Playlists.ApplyAsync(_jellyfin, Plugin.Instance?.Configuration.PlaylistOwnerId, playlists, result.Complete, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(12).Ticks };
    }

    private string? LibraryWarning()
    {
        var path = Plugin.Instance?.Configuration.LibraryPath?.Trim();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var inMusicLibrary = _libraryManager.GetVirtualFolders()
                .Where(f => f.CollectionType is null || f.CollectionType == CollectionTypeOptions.music)
                .SelectMany(f => f.Locations ?? [])
                .Select(l => Path.TrimEndingDirectorySeparator(Path.GetFullPath(l)))
                .Any(l => full.Equals(l, StringComparison.OrdinalIgnoreCase) || full.StartsWith(l + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            return inMusicLibrary ? null : "The library folder is not in a Jellyfin Music library yet: add it in Dashboard > Libraries.";
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            _logger.LogDebug(e, "Could not check the Musicaar library folder");
            return null;
        }
    }
}
