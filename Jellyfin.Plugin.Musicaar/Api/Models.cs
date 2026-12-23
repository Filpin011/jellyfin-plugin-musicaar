using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

#pragma warning disable SA1402, SA1649 // the wire models stay together, one file per API

namespace Jellyfin.Plugin.Musicaar.Api;

// Wire models of the Musicaar HTTP API (docs/api-contract.md, backend/app/models). JSON is camelCase and
// fields that are null on the server are left out, so everything optional is nullable here.

/// <summary>An image of an item.</summary>
public sealed class Thumbnail
{
    /// <summary>Gets or sets the absolute image URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the width in px.</summary>
    public int? Width { get; set; }

    /// <summary>Gets or sets the height in px.</summary>
    public int? Height { get; set; }
}

/// <summary>A reference to an artist or an album.</summary>
public sealed class Ref
{
    /// <summary>Gets or sets the browse id, if any.</summary>
    public string? Id { get; set; }

    /// <summary>Gets or sets the display name.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Any card Musicaar returns (track, album, artist, playlist), discriminated by <see cref="Type"/>.
/// One flat class instead of a polymorphic hierarchy: unknown types are kept and skipped by callers.
/// </summary>
public sealed class Item
{
    /// <summary>Gets or sets the type: track, album, artist or playlist.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Gets or sets the source key (tracks always; cards only when searching every source).</summary>
    public string? Source { get; set; }

    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the title (tracks, albums, playlists).</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the name (artists).</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the artists (tracks, albums).</summary>
    public List<Ref> Artists { get; set; } = [];

    /// <summary>Gets or sets the album (tracks).</summary>
    public Ref? Album { get; set; }

    /// <summary>Gets or sets the duration in seconds (tracks).</summary>
    public int? DurationSec { get; set; }

    /// <summary>Gets or sets the images, smallest first.</summary>
    public List<Thumbnail> Thumbnails { get; set; } = [];

    /// <summary>Gets or sets the kind of track: song, video, episode or unknown.</summary>
    public string? Kind { get; set; }

    /// <summary>Gets or sets a value indicating whether the track is explicit, when known (tracks).</summary>
    public bool? Explicit { get; set; }

    /// <summary>Gets or sets the page of the track on its source (tracks).</summary>
    public string? WebpageUrl { get; set; }

    /// <summary>Gets or sets the release year (albums).</summary>
    public string? Year { get; set; }

    /// <summary>Gets or sets the author (playlists).</summary>
    public string? Author { get; set; }

    /// <summary>Gets or sets the description (album/artist details).</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the number of tracks (album/playlist details).</summary>
    public int? TrackCount { get; set; }

    /// <summary>Gets the display name whatever the type.</summary>
    [JsonIgnore]
    public string DisplayName => Title ?? Name ?? Id;

    /// <summary>Gets the artist names joined for display.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ArtistNames => Artists.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();

    /// <summary>Gets the largest image URL, or null.</summary>
    [JsonIgnore]
    public string? BestImage => Thumbnails.OrderByDescending(t => (t.Width ?? 0) * (t.Height ?? 0)).FirstOrDefault()?.Url;
}

/// <summary>A row of items (home, charts, artist pages).</summary>
public sealed class Shelf
{
    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the items.</summary>
    public List<Item> Items { get; set; } = [];
}

/// <summary>GET /api/search.</summary>
public sealed class ItemsResponse
{
    /// <summary>Gets or sets the items.</summary>
    public List<Item> Items { get; set; } = [];
}

/// <summary>GET /api/home and GET /api/charts.</summary>
public sealed class ShelvesResponse
{
    /// <summary>Gets or sets the shelves.</summary>
    public List<Shelf> Shelves { get; set; } = [];
}

/// <summary>GET /api/albums/{id}.</summary>
public sealed class AlbumResponse
{
    /// <summary>Gets or sets the album.</summary>
    public Item Album { get; set; } = new();

    /// <summary>Gets or sets the tracks.</summary>
    public List<Item> Tracks { get; set; } = [];
}

/// <summary>GET /api/playlists/{id}.</summary>
public sealed class PlaylistResponse
{
    /// <summary>Gets or sets the playlist.</summary>
    public Item Playlist { get; set; } = new();

    /// <summary>Gets or sets the tracks.</summary>
    public List<Item> Tracks { get; set; } = [];
}

/// <summary>GET /api/artists/{id}.</summary>
public sealed class ArtistResponse
{
    /// <summary>Gets or sets the artist.</summary>
    public Item Artist { get; set; } = new();

    /// <summary>Gets or sets the shelves (songs, albums, singles…).</summary>
    public List<Shelf> Shelves { get; set; } = [];
}

/// <summary>GET /api/stream/{source}/{id}/details: the format Musicaar will serve.</summary>
public sealed class StreamDetails
{
    /// <summary>Gets or sets the format id.</summary>
    public string? FormatId { get; set; }

    /// <summary>Gets or sets the mime type, e.g. audio/webm.</summary>
    public string? MimeType { get; set; }

    /// <summary>Gets or sets the container extension, e.g. webm or m4a.</summary>
    public string? Ext { get; set; }

    /// <summary>Gets or sets the codec, e.g. opus or aac.</summary>
    public string? Codec { get; set; }

    /// <summary>Gets or sets the bitrate in kbps.</summary>
    public double? Bitrate { get; set; }

    /// <summary>Gets or sets the sample rate in Hz.</summary>
    public int? SampleRate { get; set; }

    /// <summary>Gets or sets the channel count.</summary>
    public int? Channels { get; set; }

    /// <summary>Gets or sets the file size in bytes.</summary>
    public long? Filesize { get; set; }
}

/// <summary>A synced lyric line.</summary>
public sealed class LyricLineInfo
{
    /// <summary>Gets or sets the start of the line, in milliseconds.</summary>
    public long TimeMs { get; set; }

    /// <summary>Gets or sets the text.</summary>
    public string Text { get; set; } = string.Empty;
}

/// <summary>GET /api/tracks/{source}/{id}/lyrics (403 when the player.lyrics feature is off).</summary>
public sealed class LyricsResponse
{
    /// <summary>Gets or sets the synced lines, when known.</summary>
    public List<LyricLineInfo>? Synced { get; set; }

    /// <summary>Gets or sets the plain text, when known.</summary>
    public string? Plain { get; set; }

    /// <summary>Gets or sets where the lyrics come from (lrclib, ytmusic).</summary>
    public string? Source { get; set; }
}

/// <summary>GET /api/features: an app feature and whether a plugin turned it off.</summary>
public sealed class Feature
{
    /// <summary>Gets or sets the id, e.g. nav.charts.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the feature is on.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>GET /api/features.</summary>
public sealed class FeaturesResponse
{
    /// <summary>Gets or sets the features.</summary>
    public List<Feature> Features { get; set; } = [];
}

/// <summary>GET /api/health (the fields this plugin uses).</summary>
public sealed class HealthResponse
{
    /// <summary>Gets or sets the status ("ok").</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Gets or sets the Musicaar version.</summary>
    public string? MusicaarVersion { get; set; }
}
