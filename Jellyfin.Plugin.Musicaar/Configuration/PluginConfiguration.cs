using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Musicaar.Configuration;

/// <summary>
/// Plugin configuration (edited on the plugin's page in the Jellyfin dashboard).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the base URL of the Musicaar server, as Jellyfin reaches it (e.g. http://localhost:8010).
    /// Clients never need to reach it: Jellyfin streams through itself.
    /// </summary>
    public string ServerUrl { get; set; } = "http://localhost:8010";

    /// <summary>
    /// Gets or sets the stream quality key asked to Musicaar (a key of GET /api/stream/qualities; empty = the server default).
    /// </summary>
    public string Quality { get; set; } = "high";

    /// <summary>
    /// Gets or sets a value indicating whether Jellyfin asks Musicaar for AAC (m4a) instead of the source's default
    /// (Opus in webm on YouTube): phones play and keep AAC as is, without a transcode.
    /// </summary>
    public bool PreferAac { get; set; } = true;

    /// <summary>
    /// Gets or sets the chart country (ISO 3166-1 alpha-2, or ZZ for global).
    /// </summary>
    public string ChartsCountry { get; set; } = "ZZ";

    /// <summary>
    /// Gets or sets the searches shown as folders in the channel (one query per entry).
    /// </summary>
    public string[] SavedSearches { get; set; } = [];

    /// <summary>
    /// Gets or sets the albums and playlists to keep in the music library: Musicaar ids
    /// (album/playlist browse ids) or YouTube Music URLs.
    /// </summary>
    public string[] SyncedCollections { get; set; } = [];

    /// <summary>
    /// Gets or sets the ids of the playlists of the imported Musicaar backup (*.musicaar.json) to keep in the music library.
    /// </summary>
    public string[] SyncedBackupPlaylists { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the songs saved in the imported Musicaar backup's library are kept in the music library.
    /// </summary>
    public bool SyncBackupLibrary { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the library sync task writes .strm files.
    /// </summary>
    public bool LibrarySyncEnabled { get; set; }

    /// <summary>
    /// Gets or sets the folder the library sync writes to (add it to a Music library in Jellyfin).
    /// </summary>
    public string LibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether searching a music library also brings in matching Musicaar music
    /// (written to <see cref="LibraryPath"/> and indexed right away, so it plays and can be favorited like any track).
    /// </summary>
    public bool SearchDiscoveryEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether opening an artist (in any app) brings in their albums, singles and top
    /// songs from Musicaar, like search discovery (same folder, same retention).
    /// </summary>
    public bool ArtistDiscoveryEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the library sync brings in the Musicaar home and charts: song shelves and
    /// chart/featured playlists as playlists, new releases as albums, refreshed on every sync (every app shows them).
    /// </summary>
    public bool HomePlaylistsEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the Jellyfin user (id, "N" format) who owns the library sync's playlists (charts, home mixes, the
    /// synced playlists). They are private to that user; empty means the first administrator.
    /// </summary>
    public string PlaylistOwnerId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a lyric file (.lrc, or .txt) is written next to each track of the library
    /// folder when Musicaar has lyrics for it, so every app shows them at once.
    /// </summary>
    public bool LyricFilesEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets how many days a track brought in by a search stays when nobody uses it (plays, favorites or adds it
    /// to a playlist). 0 keeps them forever.
    /// </summary>
    public int DiscoveryRetentionDays { get; set; } = 30;

    /// <summary>
    /// Gets the server URL without a trailing slash, or null when it is not a valid http(s) URL.
    /// </summary>
    /// <returns>The normalized base URL.</returns>
    public Uri? GetServerUri()
    {
        var raw = (ServerUrl ?? string.Empty).Trim().TrimEnd('/');
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
    }
}
