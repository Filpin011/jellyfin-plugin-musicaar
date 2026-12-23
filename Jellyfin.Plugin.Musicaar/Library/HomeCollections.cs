using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Musicaar.Api;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// What the Musicaar home and charts bring into the library, so every app shows them (apps list playlists, not channel
/// shelves): a shelf of songs becomes a playlist named after it, the playlists on the shelves (chart playlists,
/// featured ones) are synced as playlists, the albums (new releases) as albums. Refreshed on every library sync.
/// </summary>
/// <param name="SongShelves">Playlists made of a shelf's songs: name and tracks.</param>
/// <param name="Collections">Albums and playlists to sync.</param>
internal sealed record HomeCollections(IReadOnlyList<(string Name, IReadOnlyList<Item> Tracks)> SongShelves, IReadOnlyList<CollectionRef> Collections)
{
    /// <summary>The fewest songs a shelf needs to become a playlist.</summary>
    public const int MinShelfSongs = 3;

    /// <summary>The most playlists taken from one shelf.</summary>
    public const int PlaylistsPerShelf = 5;

    /// <summary>The most albums taken from one shelf.</summary>
    public const int AlbumsPerShelf = 6;

    /// <summary>The most albums and playlists brought in overall.</summary>
    public const int MaxCollections = 20;

    /// <summary>Picks what the home and chart shelves bring in (charts first: they are what people look for).</summary>
    /// <param name="home">The home shelves.</param>
    /// <param name="charts">The chart shelves.</param>
    /// <returns>The plan.</returns>
    public static HomeCollections From(IReadOnlyList<Shelf> home, IReadOnlyList<Shelf> charts)
    {
        var songShelves = new List<(string, IReadOnlyList<Item>)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collections = new List<CollectionRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shelf in charts.Concat(home))
        {
            var songs = shelf.Items.Where(IsTrack).ToList();
            if (songs.Count >= MinShelfSongs && !string.IsNullOrWhiteSpace(shelf.Title) && names.Add(shelf.Title.Trim()))
            {
                songShelves.Add((shelf.Title.Trim(), songs));
            }

            var playlists = 0;
            var albums = 0;
            foreach (var item in shelf.Items.Where(i => i.Id.Length > 0))
            {
                if (collections.Count >= MaxCollections)
                {
                    break;
                }

                var r = item.Type switch
                {
                    "playlist" when playlists < PlaylistsPerShelf && !IsRadio(item.Id) => new CollectionRef(CollectionKind.Playlist, item.Id),
                    "album" when albums < AlbumsPerShelf => new CollectionRef(CollectionKind.Album, item.Id),
                    _ => null,
                };
                if (r is not null && seen.Add(r.Id))
                {
                    collections.Add(r);
                    playlists += r.Kind == CollectionKind.Playlist ? 1 : 0;
                    albums += r.Kind == CollectionKind.Album ? 1 : 0;
                }
            }
        }

        return new HomeCollections(songShelves, collections);
    }

    // RD… ids are generated radios (mixes): Musicaar cannot read them as playlists
    private static bool IsRadio(string id) => id.StartsWith("RD", StringComparison.Ordinal);

    private static bool IsTrack(Item t)
        => !string.IsNullOrEmpty(t.Source) && t.Id.Length > 0 && (string.IsNullOrEmpty(t.Type) || t.Type == "track");
}
