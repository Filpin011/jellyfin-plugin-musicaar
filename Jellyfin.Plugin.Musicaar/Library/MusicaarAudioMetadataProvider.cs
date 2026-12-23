using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// Gives synced .strm tracks their metadata from the "{name}.musicaar.json" sidecar the library sync writes.
/// Jellyfin 12.4 does not probe .strm files (AudioFileProber skips shortcuts unless remote probing is asked), so
/// they would otherwise be named after the file and have no artists, album or duration.
/// A custom provider, not a local one: AudioMetadataService.MergeData does not merge album artists and
/// MetadataService.MergeBaseItemData never merges an Audio's runtime (MediaBrowser.Providers, v12.4).
/// It runs after the probe provider (Order 100), and again whenever the sidecar changes.
/// </summary>
public class MusicaarAudioMetadataProvider : ICustomMetadataProvider<Audio>, IHasItemChangeMonitor, IHasOrder
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ILogger<MusicaarAudioMetadataProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarAudioMetadataProvider"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public MusicaarAudioMetadataProvider(ILogger<MusicaarAudioMetadataProvider> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Musicaar";

    /// <inheritdoc />
    public int Order => 1000;

    /// <summary>Gets the sidecar path of a synced track, or null when it is not a .strm file.</summary>
    /// <param name="path">The track's path.</param>
    /// <returns>The sidecar path.</returns>
    public static string? SidecarPath(string? path)
        => path is not null && path.EndsWith(LibraryPaths.StrmExt, StringComparison.OrdinalIgnoreCase)
            ? path[..^LibraryPaths.StrmExt.Length] + LibraryPaths.SidecarExt
            : null;

    /// <summary>Reads a sidecar.</summary>
    /// <param name="path">The sidecar path.</param>
    /// <returns>The metadata, or null.</returns>
    public static TrackSidecar? ReadSidecar(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Applies a sidecar to a track.</summary>
    /// <param name="item">The track.</param>
    /// <param name="meta">The metadata.</param>
    /// <returns>Whether anything changed.</returns>
    public static bool Apply(Audio item, TrackSidecar meta)
    {
        var changed = false;
        var locked = item.LockedFields ?? [];
        if (!locked.Contains(MetadataField.Name) && !string.IsNullOrWhiteSpace(meta.Title) && !string.Equals(item.Name, meta.Title, StringComparison.Ordinal))
        {
            item.Name = meta.Title;
            changed = true;
        }

        var artists = (meta.Artists ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
        if (!locked.Contains(MetadataField.Cast) && artists.Length > 0 && !item.Artists.SequenceEqual(artists, StringComparer.Ordinal))
        {
            item.Artists = artists;
            changed = true;
        }

        var albumArtists = (meta.AlbumArtists ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
        if (albumArtists.Length == 0)
        {
            albumArtists = artists.Take(1).ToArray();
        }

        if (!locked.Contains(MetadataField.Cast) && albumArtists.Length > 0 && !item.AlbumArtists.SequenceEqual(albumArtists, StringComparer.Ordinal))
        {
            item.AlbumArtists = albumArtists;
            changed = true;
        }

        if (!string.Equals(item.Album ?? string.Empty, meta.Album ?? string.Empty, StringComparison.Ordinal))
        {
            item.Album = meta.Album;
            changed = true;
        }

        if (item.IndexNumber != meta.TrackNumber)
        {
            item.IndexNumber = meta.TrackNumber;
            changed = true;
        }

        if (meta.Year is not null && item.ProductionYear != meta.Year)
        {
            item.ProductionYear = meta.Year;
            changed = true;
        }

        if (!locked.Contains(MetadataField.Runtime) && meta.DurationSec is > 0)
        {
            var ticks = TimeSpan.FromSeconds(meta.DurationSec.Value).Ticks;
            if (item.RunTimeTicks != ticks)
            {
                item.RunTimeTicks = ticks;
                changed = true;
            }
        }

        if (!string.IsNullOrEmpty(meta.Source) && !string.IsNullOrEmpty(meta.Id))
        {
            var id = MusicaarIds.ProviderValue(meta.Source, meta.Id);
            if (!string.Equals(item.GetProviderId(MusicaarIds.ProviderKey), id, StringComparison.Ordinal))
            {
                item.SetProviderId(MusicaarIds.ProviderKey, id);
                changed = true;
            }
        }

        return changed;
    }

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Audio item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        var sidecar = SidecarPath(item.Path);
        var meta = sidecar is null ? null : ReadSidecar(sidecar);
        if (meta is null)
        {
            return Task.FromResult(ItemUpdateType.None);
        }

        _logger.LogDebug("Musicaar metadata for {Path}", item.Path);
        var changed = Apply(item, meta);

        // the lyric file next to the .strm: Jellyfin lists it only when it probes the file, which it does not for .strm,
        // and would refresh the track on every scan for an "external lyrics change" (ProbeProvider.HasChanged)
        var lyrics = LibraryPaths.LyricPaths(item.Path).Where(File.Exists).ToArray();
        if (!(item.LyricFiles ?? []).SequenceEqual(lyrics, StringComparer.Ordinal))
        {
            item.LyricFiles = lyrics;
            changed = true;
        }

        return Task.FromResult(changed ? ItemUpdateType.MetadataImport : ItemUpdateType.None);
    }

    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
    {
        var sidecar = SidecarPath(item.Path);
        if (sidecar is null)
        {
            return false;
        }

        // never applied yet (a track search discovery just indexed with validation-only options), or the sidecar changed
        var file = directoryService.GetFile(sidecar);
        return file is not null && (string.IsNullOrEmpty(item.GetProviderId(MusicaarIds.ProviderKey)) || file.LastWriteTimeUtc > item.DateLastSaved);
    }
}
