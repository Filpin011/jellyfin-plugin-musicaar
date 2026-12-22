using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Configuration;
using Jellyfin.Plugin.Musicaar.Library;
using Jellyfin.Plugin.Musicaar.MediaSources;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Channels;

/// <summary>
/// The "Musicaar" channel: browse a Musicaar server (home, charts, saved searches, synced collections) and play it.
/// Structure inspired by FaserF/youtube-jellyfin's YouTubeMusicChannel (MIT).
/// </summary>
/// <remarks>
/// Folder ids: "home", "charts", "searches", "synced", "shelf:{home|charts}:{shelfId}", "search:{index}",
/// "search:{index}:{filter}", "album:{id}", "playlist:{id}", "artist:{id}", "artistshelf:{artistId}:{shelfId}";
/// tracks are <see cref="MusicaarIds.Track"/>. Tracks carry no media source: Jellyfin 12.4 saves the sources of a
/// channel item only when it is created or changed (ChannelManager.GetChannelItemEntityAsync), so they would keep an
/// old server URL or quality; the <see cref="IRequiresMediaInfoCallback"/> builds a fresh one at play time
/// (cached 5 minutes by ChannelManager) and, with an empty id, ChannelManager gives it the item id (the default).
/// </remarks>
public class MusicaarChannel : IChannel, IRequiresMediaInfoCallback, IHasCacheKey, ISupportsLatestMedia
{
    /// <summary>The embedded channel image.</summary>
    internal const string ImageResource = "Jellyfin.Plugin.Musicaar.Channels.musicaar.png";

    private const int SearchLimit = 50;

    private static readonly (string Filter, string Name)[] _searchFilters =
    [
        ("songs", "Songs"),
        ("videos", "Videos"),
        ("albums", "Albums"),
        ("artists", "Artists"),
        ("playlists", "Playlists"),
    ];

    private readonly MusicaarClient _client;
    private readonly ILogger<MusicaarChannel> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarChannel"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarChannel(MusicaarClient client, ILogger<MusicaarChannel> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Musicaar";

    /// <inheritdoc />
    public string Description => "Browse and play the music of your Musicaar server.";

    /// <inheritdoc />
    public string DataVersion => ConfigHash(_client.Config);

    /// <inheritdoc />
    public string HomePageUrl => _client.Config.GetServerUri()?.AbsoluteUri ?? string.Empty;

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Audio],
        ContentTypes = [ChannelMediaContentType.Song],
        DefaultSortFields = [],
        SupportsSortOrderToggle = false,
        // Musicaar's track.download feature is UI-only there; here downloading is simply never offered
        SupportsContentDownloading = false,
    };

    /// <inheritdoc />
    public bool IsEnabledFor(string userId) => true;

    /// <inheritdoc />
    public string GetCacheKey(string? userId) => ConfigHash(_client.Config);

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary, ImageType.Thumb];

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        var stream = typeof(MusicaarChannel).Assembly.GetManifestResourceStream(ImageResource);
        return Task.FromResult(stream is null
            ? new DynamicImageResponse { HasImage = false }
            : new DynamicImageResponse { HasImage = true, Format = ImageFormat.Png, Stream = stream });
    }

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var items = await ListAsync(query.FolderId ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return Page(items, query.StartIndex, query.Limit);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        // only track items carry media (folder ids like "album:x" would parse as "{source}:{id}")
        if (!id.StartsWith("track:", StringComparison.Ordinal) || !MusicaarIds.TryParseTrack(id, out var source, out var trackId))
        {
            return [];
        }

        var info = await MusicaarMediaSource.CreateAsync(_client, source, trackId, null, string.Empty, _logger, cancellationToken).ConfigureAwait(false);
        return info is null ? [] : [info];
    }

    /// <inheritdoc />
    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
    {
        var shelves = await _client.HomeAsync(cancellationToken).ConfigureAwait(false);
        return shelves.SelectMany(s => s.Items).Where(i => i.Type == "track").Select(t => ToItem(t, null, null)).OfType<ChannelItemInfo>().Take(24).ToList();
    }

    /// <summary>Applies StartIndex/Limit paging.</summary>
    /// <param name="all">Every item of the folder.</param>
    /// <param name="startIndex">The first item.</param>
    /// <param name="limit">The page size.</param>
    /// <returns>The page, with the total count.</returns>
    internal static ChannelItemResult Page(IReadOnlyList<ChannelItemInfo> all, int? startIndex, int? limit)
    {
        var start = Math.Clamp(startIndex ?? 0, 0, all.Count);
        var count = limit is > 0 ? Math.Min(limit.Value, all.Count - start) : all.Count - start;
        return new ChannelItemResult { Items = all.Skip(start).Take(count).ToList(), TotalRecordCount = all.Count };
    }

    /// <summary>Hashes the settings that change what the channel shows (cache key / data version).</summary>
    /// <param name="config">The configuration.</param>
    /// <returns>A short hash.</returns>
    internal static string ConfigHash(PluginConfiguration config)
    {
        var raw = string.Join(
            '\n',
            "v1",
            config.GetServerUri()?.AbsoluteUri ?? string.Empty,
            config.Quality ?? string.Empty,
            config.ChartsCountry ?? string.Empty,
            string.Join('\u001f', config.SavedSearches ?? []),
            string.Join('\u001f', config.SyncedCollections ?? []));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)).AsSpan(0, 8)).ToLowerInvariant();
    }

    /// <summary>Lists a folder.</summary>
    /// <param name="folderId">The folder id ("" for the root).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Every item of the folder.</returns>
    internal async Task<IReadOnlyList<ChannelItemInfo>> ListAsync(string folderId, CancellationToken ct)
    {
        switch (folderId)
        {
            case "":
                return await RootAsync(ct).ConfigureAwait(false);
            case "home":
                return ShelfFolders("home", await _client.HomeAsync(ct).ConfigureAwait(false));
            case "charts":
                return await ChartsEnabledAsync(ct).ConfigureAwait(false)
                    ? ShelfFolders("charts", await _client.ChartsAsync(ct).ConfigureAwait(false))
                    : [];
            case "searches":
                return Searches().Select((q, i) => Folder($"search:{i.ToString(CultureInfo.InvariantCulture)}", q, ChannelFolderType.Container)).ToList();
            case "synced":
                return await SyncedAsync(ct).ConfigureAwait(false);
        }

        var colon = folderId.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return [];
        }

        var kind = folderId[..colon];
        var rest = folderId[(colon + 1)..];
        switch (kind)
        {
            case "shelf":
                return await ShelfAsync(rest, ct).ConfigureAwait(false);
            case "search":
                return await SearchAsync(rest, ct).ConfigureAwait(false);
            case "album":
                return await AlbumAsync(rest, ct).ConfigureAwait(false);
            case "playlist":
                var playlist = await _client.PlaylistAsync(rest, ct).ConfigureAwait(false);
                return Tracks(playlist?.Tracks ?? [], null, numbered: false);
            case "artist":
                var artist = await _client.ArtistAsync(rest, ct).ConfigureAwait(false);
                return artist is null ? [] : ShelfFolders("artistshelf:" + rest, artist.Shelves);
            case "artistshelf":
                return await ArtistShelfAsync(rest, ct).ConfigureAwait(false);
            default:
                return [];
        }
    }

    private static ChannelItemInfo Folder(string id, string name, ChannelFolderType type, string? image = null) => new()
    {
        Id = id,
        Name = name,
        Type = ChannelItemType.Folder,
        FolderType = type,
        ImageUrl = image,
    };

    private static ChannelItemInfo AlbumFolder(string id, Item album)
    {
        var folder = Folder("album:" + id, album.DisplayName, ChannelFolderType.MusicAlbum, album.BestImage);
        folder.Artists = album.ArtistNames.ToList();
        folder.AlbumArtists = album.ArtistNames.ToList();
        folder.ProductionYear = int.TryParse(album.Year, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ? year : null;
        folder.Overview = album.Description;
        return folder;
    }

    private static string ShelfKey(Shelf shelf, int index)
        => string.IsNullOrEmpty(shelf.Id) ? "#" + index.ToString(CultureInfo.InvariantCulture) : shelf.Id;

    private static Shelf? FindShelf(IReadOnlyList<Shelf> shelves, string key)
        => shelves.Where((s, i) => ShelfKey(s, i) == key).FirstOrDefault();

    /// <summary>One folder per shelf; ids "{prefix}:{shelfKey}" ("home"/"charts" get "shelf:" in front).</summary>
    private static List<ChannelItemInfo> ShelfFolders(string prefix, IReadOnlyList<Shelf> shelves)
    {
        var idPrefix = prefix is "home" or "charts" ? "shelf:" + prefix : prefix;
        return shelves
            .Select((s, i) => (Shelf: s, Index: i))
            .Where(x => x.Shelf.Items.Count > 0)
            .Select(x => Folder(
                $"{idPrefix}:{ShelfKey(x.Shelf, x.Index)}",
                string.IsNullOrWhiteSpace(x.Shelf.Title) ? "Shelf " + (x.Index + 1).ToString(CultureInfo.InvariantCulture) : x.Shelf.Title,
                ChannelFolderType.Container,
                x.Shelf.Items.Select(i => i.BestImage).FirstOrDefault(u => u is not null)))
            .ToList();
    }

    /// <summary>Maps any card: tracks to media, albums/artists/playlists to folders; unknown types are skipped.</summary>
    private static List<ChannelItemInfo> Cards(IEnumerable<Item> items)
        => items.Select(i => ToItem(i, null, null)).OfType<ChannelItemInfo>().ToList();

    private static List<ChannelItemInfo> Tracks(IEnumerable<Item> tracks, IReadOnlyList<string>? albumArtists, bool numbered)
        => tracks.Where(t => t.Type == "track")
            .Select((t, i) => ToItem(t, albumArtists, numbered ? i + 1 : null))
            .OfType<ChannelItemInfo>()
            .ToList();

    /// <summary>Maps a Musicaar card to a channel item.</summary>
    /// <param name="item">The card.</param>
    /// <param name="albumArtists">The album artists (album pages), or null.</param>
    /// <param name="index">The position in its album, or null.</param>
    /// <returns>The item, or null for unknown types.</returns>
    internal static ChannelItemInfo? ToItem(Item item, IReadOnlyList<string>? albumArtists, int? index)
    {
        if (string.IsNullOrEmpty(item.Id))
        {
            return null;
        }

        switch (item.Type)
        {
            case "track":
                if (string.IsNullOrEmpty(item.Source))
                {
                    return null;
                }

                var artists = item.ArtistNames.ToList();
                return new ChannelItemInfo
                {
                    Id = MusicaarIds.Track(item.Source, item.Id),
                    Name = item.DisplayName,
                    Type = ChannelItemType.Media,
                    MediaType = ChannelMediaType.Audio,
                    ContentType = ChannelMediaContentType.Song,
                    Artists = artists,
                    AlbumArtists = albumArtists?.Count > 0 ? albumArtists.ToList() : artists,
                    IndexNumber = index,
                    RunTimeTicks = item.DurationSec is > 0 ? TimeSpan.FromSeconds(item.DurationSec.Value).Ticks : null,
                    ImageUrl = item.BestImage,
                    // 12.4's ChannelItemInfo has no Album field: the album name is shown in the overview
                    Overview = item.Album?.Name,
                    ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [MusicaarIds.ProviderKey] = MusicaarIds.ProviderValue(item.Source, item.Id),
                    },
                    MediaSources = [],
                };
            case "album":
                return AlbumFolder(item.Id, item);
            case "playlist":
                var playlist = Folder("playlist:" + item.Id, item.DisplayName, ChannelFolderType.Container, item.BestImage);
                playlist.Overview = item.Author ?? item.Description;
                return playlist;
            case "artist":
                var artist = Folder("artist:" + item.Id, item.DisplayName, ChannelFolderType.MusicArtist, item.BestImage);
                artist.Overview = item.Description;
                return artist;
            default:
                return null;
        }
    }

    private string[] Searches()
        => (_client.Config.SavedSearches ?? []).Select(s => s?.Trim() ?? string.Empty).Where(s => s.Length > 0).ToArray();

    private CollectionRef[] Collections()
        => (_client.Config.SyncedCollections ?? []).Select(CollectionRef.Parse).OfType<CollectionRef>().Distinct().ToArray();

    private async Task<bool> ChartsEnabledAsync(CancellationToken ct)
        => !(await _client.DisabledFeaturesAsync(ct).ConfigureAwait(false)).Contains("nav.charts");

    private async Task<IReadOnlyList<ChannelItemInfo>> RootAsync(CancellationToken ct)
    {
        var root = new List<ChannelItemInfo> { Folder("home", "Home", ChannelFolderType.Container) };
        if (await ChartsEnabledAsync(ct).ConfigureAwait(false))
        {
            root.Add(Folder("charts", "Charts", ChannelFolderType.Container));
        }

        if (Searches().Length > 0)
        {
            root.Add(Folder("searches", "Searches", ChannelFolderType.Container));
        }

        if (Collections().Length > 0)
        {
            root.Add(Folder("synced", "Synced", ChannelFolderType.Container));
        }

        return root;
    }

    private async Task<IReadOnlyList<ChannelItemInfo>> ShelfAsync(string rest, CancellationToken ct)
    {
        // rest = "{home|charts}:{shelfKey}"
        var colon = rest.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return [];
        }

        var page = rest[..colon];
        IReadOnlyList<Shelf> shelves = page switch
        {
            "home" => await _client.HomeAsync(ct).ConfigureAwait(false),
            "charts" when await ChartsEnabledAsync(ct).ConfigureAwait(false) => await _client.ChartsAsync(ct).ConfigureAwait(false),
            _ => [],
        };
        return Cards(FindShelf(shelves, rest[(colon + 1)..])?.Items ?? []);
    }

    private async Task<IReadOnlyList<ChannelItemInfo>> SearchAsync(string rest, CancellationToken ct)
    {
        // rest = "{index}" or "{index}:{filter}"
        var parts = rest.Split(':', 2);
        var searches = Searches();
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= searches.Length)
        {
            return [];
        }

        if (parts.Length == 1)
        {
            return _searchFilters.Select(f => Folder($"search:{parts[0]}:{f.Filter}", f.Name, ChannelFolderType.Container)).ToList();
        }

        if (!_searchFilters.Any(f => f.Filter == parts[1]))
        {
            return [];
        }

        return Cards(await _client.SearchAsync(searches[index], parts[1], SearchLimit, ct).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<ChannelItemInfo>> AlbumAsync(string id, CancellationToken ct)
    {
        var album = await _client.AlbumAsync(id, ct).ConfigureAwait(false);
        return album is null ? [] : Tracks(album.Tracks, album.Album.ArtistNames, numbered: true);
    }

    private async Task<IReadOnlyList<ChannelItemInfo>> ArtistShelfAsync(string rest, CancellationToken ct)
    {
        // rest = "{artistId}:{shelfKey}" (artist ids have no colon)
        var colon = rest.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return [];
        }

        var artist = await _client.ArtistAsync(rest[..colon], ct).ConfigureAwait(false);
        return Cards(artist is null ? [] : FindShelf(artist.Shelves, rest[(colon + 1)..])?.Items ?? []);
    }

    private async Task<IReadOnlyList<ChannelItemInfo>> SyncedAsync(CancellationToken ct)
    {
        var tasks = Collections().Select(async c =>
        {
            if (c.Kind == CollectionKind.Album)
            {
                var album = await _client.AlbumAsync(c.Id, ct).ConfigureAwait(false);
                return album is null ? Folder("album:" + c.Id, c.Id, ChannelFolderType.MusicAlbum) : AlbumFolder(c.Id, album.Album);
            }

            var playlist = await _client.PlaylistAsync(c.Id, ct).ConfigureAwait(false);
            return playlist is null
                ? Folder("playlist:" + c.Id, c.Id, ChannelFolderType.Container)
                : Folder("playlist:" + c.Id, playlist.Playlist.DisplayName, ChannelFolderType.Container, playlist.Playlist.BestImage);
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
