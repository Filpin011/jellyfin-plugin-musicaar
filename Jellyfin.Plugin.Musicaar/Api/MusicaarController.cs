using System;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Library;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Musicaar.Api;

/// <summary>
/// Admin API of the plugin's settings page: the imported Musicaar backup, the library sync and the server status.
/// Answers are camelCase JSON whatever the client asks (Jellyfin's default is PascalCase).
/// </summary>
[ApiController]
[Route("Musicaar")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public class MusicaarController : ControllerBase
{
    /// <summary>The largest backup accepted (bytes).</summary>
    public const int MaxBackupBytes = 50 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly BackupStore _backup;
    private readonly LibrarySync _sync;
    private readonly MusicaarClient _client;
    private readonly ITaskManager _taskManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarController"/> class.
    /// </summary>
    /// <param name="backup">The backup store.</param>
    /// <param name="sync">The library sync.</param>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="taskManager">The task manager.</param>
    public MusicaarController(BackupStore backup, LibrarySync sync, MusicaarClient client, ITaskManager taskManager)
    {
        _backup = backup;
        _sync = sync;
        _client = client;
        _taskManager = taskManager;
    }

    /// <summary>Imports a Musicaar backup (*.musicaar.json), replacing the previous one.</summary>
    /// <returns>{playlists, libraryTracks, exportedAt}, or 400 {error}.</returns>
    [HttpPost("Backup")]
    [RequestSizeLimit(MaxBackupBytes + (1024 * 1024))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> ImportBackup()
    {
        string text;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
        {
            text = await reader.ReadToEndAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        }

        try
        {
            var data = _backup.Import(text);
            return Camel(new { playlists = data.Playlists!.Count, libraryTracks = data.Library!.Count, exportedAt = data.ExportedAt });
        }
        catch (FormatException e)
        {
            return Camel(new { error = e.Message }, StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>Describes the imported backup.</summary>
    /// <returns>{exportedAt, playlists:[{id, name, trackCount}], libraryTracks}, or 404.</returns>
    [HttpGet("Backup")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetBackup()
    {
        var data = _backup.Load();
        if (data is null)
        {
            return Camel(new { error = "No backup imported." }, StatusCodes.Status404NotFound);
        }

        return Camel(new
        {
            exportedAt = data.ExportedAt,
            playlists = data.Playlists!.Select(p => new { id = p.Id, name = p.Name, trackCount = p.Items.Count }),
            libraryTracks = data.Library!.Count,
        });
    }

    /// <summary>Deletes the imported backup (the next sync removes the files it brought).</summary>
    /// <returns>204.</returns>
    [HttpDelete("Backup")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult DeleteBackup()
    {
        _backup.Delete();
        return NoContent();
    }

    /// <summary>Queues the "Sync Musicaar library" task now.</summary>
    /// <returns>204.</returns>
    [HttpPost("Sync")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Sync()
    {
        _taskManager.QueueIfNotRunning<LibrarySyncTask>();
        return NoContent();
    }

    /// <summary>Tells whether Musicaar answers, and how the last sync went.</summary>
    /// <returns>{reachable, musicaarVersion, syncRunning, lastSync: {time, tracks, playlists, written, removed, skipped, error} | null}.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> Status()
    {
        var health = await _client.HealthAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        var running = _taskManager.ScheduledTasks.Any(t => t.ScheduledTask is LibrarySyncTask && t.State != TaskState.Idle);
        return Camel(new
        {
            reachable = health is not null,
            musicaarVersion = health?.MusicaarVersion,
            syncRunning = running,
            lastSync = _sync.LastResult,
        });
    }

    private static JsonResult Camel(object value, int status = StatusCodes.Status200OK)
        => new(value, Json) { StatusCode = status, ContentType = MediaTypeNames.Application.Json };
}
