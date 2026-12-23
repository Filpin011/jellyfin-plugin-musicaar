using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Musicaar.Api;

#pragma warning disable SA1402, SA1649 // the sync's small models stay together

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// The metadata of a synced track, written next to its .strm as "{name}.musicaar.json" and read by
/// <see cref="MusicaarAudioMetadataProvider"/> (Jellyfin does not probe .strm files, so they carry no tags).
/// </summary>
public sealed class TrackSidecar
{
    /// <summary>Gets or sets the source key.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the track id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the artists.</summary>
    public List<string> Artists { get; set; } = [];

    /// <summary>Gets or sets the album, if any.</summary>
    public string? Album { get; set; }

    /// <summary>Gets or sets the album artists.</summary>
    public List<string> AlbumArtists { get; set; } = [];

    /// <summary>Gets or sets the number in the album.</summary>
    public int? TrackNumber { get; set; }

    /// <summary>Gets or sets the release year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets the duration in seconds.</summary>
    public int? DurationSec { get; set; }

    /// <summary>Gets or sets the kind (song, video, ...).</summary>
    public string? Kind { get; set; }
}

/// <summary>The files and folders the sync wrote, kept at "{LibraryPath}/.musicaar-sync.json".</summary>
public sealed class SyncManifest
{
    /// <summary>Gets or sets the files, relative to the library path with '/' separators.</summary>
    public List<string> Files { get; set; } = [];

    /// <summary>Gets or sets the folders the sync (or search discovery) created (removed again once empty).</summary>
    public List<string> Dirs { get; set; } = [];

    /// <summary>Gets or sets the tracks the sync wrote: "source:id" → .strm path (relative).</summary>
    public Dictionary<string, string> Tracks { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets the tracks search discovery wrote: "source:id" → entry. Their files are never in <see cref="Files"/>:
    /// the sync does not remove them, and adopts them when it writes the same track (synced entries always win).
    /// </summary>
    public Dictionary<string, DiscoveredTrack> Discovered { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the covers search discovery downloaded (removed with the last discovered track of their folder).</summary>
    public List<string> DiscoveredFiles { get; set; } = [];

    /// <summary>
    /// Gets or sets the tracks Musicaar had no lyrics for: "source:id" → when it was asked (asked again after a while).
    /// A track's lyric file (.lrc or .txt next to its .strm) is never listed in <see cref="Files"/>: it goes with the track.
    /// </summary>
    public Dictionary<string, DateTimeOffset> NoLyrics { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A track search discovery wrote to the library folder.</summary>
public sealed class DiscoveredTrack
{
    /// <summary>Gets or sets the .strm path, relative to the library path ('/' separators); the sidecar is next to it.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was written.</summary>
    public DateTimeOffset Added { get; set; }

    /// <summary>Gets or sets when it last appeared in a search or was found in use (played, favorite, in a playlist).</summary>
    public DateTimeOffset LastUsed { get; set; }
}

/// <summary>The outcome of a library sync.</summary>
public sealed class SyncResult
{
    /// <summary>Gets or sets when it ended.</summary>
    public DateTimeOffset Time { get; set; }

    /// <summary>Gets or sets the number of tracks in the library.</summary>
    public int Tracks { get; set; }

    /// <summary>Gets or sets the number of playlists.</summary>
    public int Playlists { get; set; }

    /// <summary>Gets or sets the number of lyric files written.</summary>
    public int Lyrics { get; set; }

    /// <summary>Gets or sets the number of files written or rewritten.</summary>
    public int Written { get; set; }

    /// <summary>Gets or sets the number of files removed.</summary>
    public int Removed { get; set; }

    /// <summary>Gets or sets the number of files left alone because they are not the sync's own.</summary>
    public int Skipped { get; set; }

    /// <summary>Gets or sets why the sync failed or was incomplete, if it did.</summary>
    public string? Error { get; set; }

    /// <summary>
    /// Gets or sets the playlists of this sync, with the full .strm path of each track, in order: made Jellyfin playlists of one
    /// user after the scan (<see cref="LibraryPlaylists"/>). Null when the sync did not get that far.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<PlaylistFiles>? PlaylistFiles { get; set; }

    /// <summary>Gets or sets a value indicating whether every collection was read (playlists no longer listed may go).</summary>
    [JsonIgnore]
    public bool Complete { get; set; }

    /// <summary>Gets a value indicating whether anything on disk changed.</summary>
    [JsonIgnore]
    public bool Changed => Written > 0 || Removed > 0;
}

/// <summary>A track to write, with the album it is filed under.</summary>
/// <param name="Track">The track.</param>
/// <param name="Album">The album title, or null (filed under "Singles").</param>
/// <param name="AlbumArtists">The album artists (the first names the artist folder).</param>
/// <param name="TrackNumber">The number in the album, when synced as part of it.</param>
/// <param name="AlbumSize">The number of tracks of the album (0 when unknown).</param>
/// <param name="Year">The release year.</param>
/// <param name="Cover">The album cover URL.</param>
internal sealed record PlannedTrack(Item Track, string? Album, IReadOnlyList<string> AlbumArtists, int? TrackNumber, int AlbumSize, int? Year, string? Cover);

/// <summary>A playlist to write.</summary>
/// <param name="Name">The name.</param>
/// <param name="Keys">The tracks ("source:id"), in order.</param>
internal sealed record PlannedPlaylist(string Name, IReadOnlyList<string> Keys);

/// <summary>A playlist of the library sync, as Jellyfin items will be found: by their .strm files.</summary>
/// <param name="Name">The name.</param>
/// <param name="Tracks">The .strm path of each track, in order (relative in a plan, full in a result).</param>
public sealed record PlaylistFiles(string Name, IReadOnlyList<string> Tracks);

/// <summary>The files a sync wants on disk.</summary>
internal sealed class LibraryPlan
{
    /// <summary>Gets the text files: relative path ('/' separators) → content.</summary>
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the .strm file of each track: "source:id" → relative path.</summary>
    public Dictionary<string, string> TrackPaths { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the album covers to download if missing: relative path → image URL.</summary>
    public Dictionary<string, string> Covers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the number of tracks.</summary>
    public int Tracks { get; set; }

    /// <summary>Gets the playlists, by their tracks' .strm files (relative paths).</summary>
    public List<PlaylistFiles> Playlists { get; } = [];
}

/// <summary>What search discovery wrote.</summary>
internal sealed class DiscoveryWrite
{
    /// <summary>Gets the full .strm path of each track found ("source:id" → path), new or already there.</summary>
    public Dictionary<string, string> Tracks { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the folders (full paths) where files were written.</summary>
    public HashSet<string> ChangedDirs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the number of tracks written.</summary>
    public int Written { get; set; }
}
