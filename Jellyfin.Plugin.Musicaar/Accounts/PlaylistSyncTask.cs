using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Musicaar.Accounts;

/// <summary>
/// Scheduled task "Sync Musicaar playlists": syncs the playlists of every linked Jellyfin user with their Musicaar
/// account, both ways (every 15 minutes, and on demand from the plugin page).
/// </summary>
public class PlaylistSyncTask : IScheduledTask
{
    /// <summary>The task key.</summary>
    public const string TaskKey = "MusicaarPlaylistSync";

    private readonly PlaylistSync _sync;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaylistSyncTask"/> class.
    /// </summary>
    /// <param name="sync">The playlist sync.</param>
    public PlaylistSyncTask(PlaylistSync sync)
    {
        _sync = sync;
    }

    /// <inheritdoc />
    public string Name => "Sync Musicaar playlists";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <inheritdoc />
    public string Description => "Syncs the playlists of the Jellyfin users linked to a Musicaar account, both ways.";

    /// <inheritdoc />
    public string Category => "Musicaar";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _sync.SyncAllAsync(progress, cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromMinutes(15).Ticks };
    }
}
