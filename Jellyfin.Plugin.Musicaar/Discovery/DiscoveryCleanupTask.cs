using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>
/// Scheduled task "Clean up discovered Musicaar music": removes the tracks search discovery brought in that nobody used
/// for the configured days (not played, not a favorite of any user, in no playlist, not found by a search since), then
/// lets Jellyfin drop them. Its own task, not part of the library sync: discovery works with the sync off, and the
/// cleanup needs Jellyfin's user data, which the sync never reads.
/// </summary>
public class DiscoveryCleanupTask : IScheduledTask
{
    private readonly LibrarySync _sync;
    private readonly IDiscoveryIndexer _indexer;
    private readonly TrackUsage _usage;
    private readonly ILogger<DiscoveryCleanupTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DiscoveryCleanupTask"/> class.
    /// </summary>
    /// <param name="sync">The library sync (owns the files).</param>
    /// <param name="indexer">The Jellyfin side.</param>
    /// <param name="usage">Tells which tracks are in use.</param>
    /// <param name="logger">The logger.</param>
    public DiscoveryCleanupTask(LibrarySync sync, IDiscoveryIndexer indexer, TrackUsage usage, ILogger<DiscoveryCleanupTask> logger)
    {
        _sync = sync;
        _indexer = indexer;
        _usage = usage;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Clean up discovered Musicaar music";

    /// <inheritdoc />
    public string Key => "MusicaarDiscoveryCleanup";

    /// <inheritdoc />
    public string Description => "Removes the songs searches brought in from Musicaar that nobody played, favorited or added to a playlist.";

    /// <inheritdoc />
    public string Category => "Musicaar";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var days = Plugin.Instance?.Configuration.DiscoveryRetentionDays ?? 0;
        if (days > 0)
        {
            var (removed, dirs) = await _sync.PruneDiscoveredAsync(DateTimeOffset.UtcNow, TimeSpan.FromDays(days), _usage.IsInUse, cancellationToken).ConfigureAwait(false);
            progress.Report(60);
            if (dirs.Count > 0)
            {
                await _indexer.RefreshAsync(dirs, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("Musicaar discovery cleanup: {Removed} unused tracks removed", removed);
        }

        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks };
    }
}
