using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Library;

#pragma warning disable SA1402, SA1649 // the candidate record belongs with its planner

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>A track a search found, with how well it, its album and its artist match the search.</summary>
/// <param name="Track">The track, filed like the sync files it.</param>
/// <param name="TrackScore">The score of the track.</param>
/// <param name="AlbumScore">The score of its album.</param>
/// <param name="ArtistScore">The score of its artists.</param>
internal sealed record DiscoveryCandidate(PlannedTrack Track, float TrackScore, float AlbumScore, float ArtistScore);

/// <summary>
/// The pure part of search discovery: which searches trigger it, and which Musicaar tracks a search brings in.
/// Scores follow Jellyfin's database search (exact 100, prefix 80, word prefix 75, contains 50) so results mix sensibly.
/// </summary>
internal static class DiscoveryPlanner
{
    /// <summary>The shortest search that triggers discovery.</summary>
    public const int MinTermLength = 2;

    /// <summary>The number of song results brought in.</summary>
    public const int Songs = 10;

    /// <summary>The number of album results whose whole tracklist is brought in.</summary>
    public const int Albums = 2;

    /// <summary>The number of artist results whose top songs are brought in.</summary>
    public const int Artists = 2;

    /// <summary>The most top songs brought in per artist.</summary>
    public const int SongsPerArtist = 10;

    /// <summary>The most tracks one search brings in.</summary>
    public const int MaxTracks = 60;

    /// <summary>The score of what matched only through another result (the album of a song, the artist of an album).</summary>
    public const float RelatedScore = 50f;

    /// <summary>The artist search results looked at to find an opened artist on Musicaar (exact name only).</summary>
    public const int ArtistMatches = 5;

    /// <summary>The most albums and singles read when an artist is opened.</summary>
    public const int MaxArtistReleases = 30;

    /// <summary>The most tracks an opened artist brings in.</summary>
    public const int ArtistMaxTracks = 400;

    /// <summary>The item types discovery can produce.</summary>
    private static readonly BaseItemKind[] Produced = [BaseItemKind.Audio, BaseItemKind.MusicAlbum, BaseItemKind.MusicArtist];

    /// <summary>
    /// Normalizes a search for the cache: trimmed, single spaces, lower case. Null when too short to search.
    /// </summary>
    /// <param name="term">The search text.</param>
    /// <returns>The normalized text, or null.</returns>
    public static string? Normalize(string? term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return null;
        }

        var s = string.Join(' ', term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        return s.Length >= MinTermLength ? s : null;
    }

    /// <summary>
    /// Tells whether a search asks for something discovery can produce (tracks, albums or artists; any type when none is named).
    /// </summary>
    /// <param name="include">The item types asked for (empty: all).</param>
    /// <param name="exclude">The item types excluded.</param>
    /// <param name="mediaTypes">The media types asked for (empty: all).</param>
    /// <returns>Whether discovery should run.</returns>
    public static bool WantsMusic(IReadOnlyCollection<BaseItemKind> include, IReadOnlyCollection<BaseItemKind> exclude, IReadOnlyCollection<MediaType> mediaTypes)
    {
        if (mediaTypes.Count > 0 && !mediaTypes.Contains(MediaType.Audio))
        {
            return false;
        }

        var wanted = include.Count == 0 ? Produced : Produced.Where(include.Contains).ToArray();
        return wanted.Any(k => !exclude.Contains(k));
    }

    /// <summary>
    /// Turns Musicaar search results into tracks to bring in: the top songs, the tracklists of the top albums and the
    /// top songs of the top artists. One entry per track (album entries win: they are numbered), capped.
    /// </summary>
    /// <param name="songs">The song results, best first.</param>
    /// <param name="albums">The top albums, best first.</param>
    /// <param name="artists">The top artists, best first.</param>
    /// <returns>The candidates, best first.</returns>
    public static List<DiscoveryCandidate> Plan(IReadOnlyList<Item> songs, IReadOnlyList<AlbumResponse> albums, IReadOnlyList<ArtistResponse> artists)
    {
        var all = new List<DiscoveryCandidate>();
        var i = 0;
        foreach (var s in songs.Where(IsTrack).Take(Songs))
        {
            all.Add(new DiscoveryCandidate(LibrarySync.FromTrack(s), 90f - i++, RelatedScore, RelatedScore));
        }

        for (var a = 0; a < albums.Count && a < Albums; a++)
        {
            foreach (var t in LibrarySync.AlbumTracks(albums[a], albums[a].Album.Id))
            {
                all.Add(new DiscoveryCandidate(t, 70f - (5 * a), 88f - (3 * a), RelatedScore));
            }
        }

        for (var r = 0; r < artists.Count && r < Artists; r++)
        {
            var top = artists[r].Shelves.FirstOrDefault(s => string.Equals(s.Id, "songs", StringComparison.Ordinal))?.Items ?? [];
            var j = 0;
            foreach (var s in top.Where(IsTrack).Take(SongsPerArtist))
            {
                all.Add(new DiscoveryCandidate(LibrarySync.FromTrack(s), 60f - (5 * r) - (0.5f * j++), RelatedScore, 89f - (3 * r)));
            }
        }

        // one per track: keep the numbered (album) filing, and the best score of each kind
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var unique = new List<DiscoveryCandidate>();
        foreach (var c in all)
        {
            var key = MusicaarIds.ProviderValue(c.Track.Track.Source!, c.Track.Track.Id);
            if (!byKey.TryGetValue(key, out var at))
            {
                byKey[key] = unique.Count;
                unique.Add(c);
                continue;
            }

            var old = unique[at];
            unique[at] = new DiscoveryCandidate(
                old.Track.TrackNumber is null && c.Track.TrackNumber is not null ? c.Track : old.Track,
                Math.Max(old.TrackScore, c.TrackScore),
                Math.Max(old.AlbumScore, c.AlbumScore),
                Math.Max(old.ArtistScore, c.ArtistScore));
        }

        return unique.OrderByDescending(c => c.TrackScore).Take(MaxTracks).ToList();
    }

    /// <summary>The albums, then singles and EPs, of an artist page: ids to read, newest first as Musicaar lists them.</summary>
    /// <param name="page">The artist page.</param>
    /// <returns>The album ids, unique, capped.</returns>
    public static List<string> ArtistReleases(ArtistResponse page)
        => page.Shelves
            .Where(s => s.Id is "albums" or "singles")
            .OrderBy(s => s.Id == "albums" ? 0 : 1)
            .SelectMany(s => s.Items)
            .Where(a => a.Type == "album" && a.Id.Length > 0)
            .Select(a => a.Id)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxArtistReleases)
            .ToList();

    /// <summary>
    /// The tracks an opened artist brings in: every track of their albums and singles (filed in their album), then their
    /// top songs not already among them. One entry per track, capped.
    /// </summary>
    /// <param name="page">The artist page.</param>
    /// <param name="releases">The artist's albums and singles, read.</param>
    /// <returns>The candidates.</returns>
    public static List<DiscoveryCandidate> PlanArtist(ArtistResponse page, IReadOnlyList<AlbumResponse> releases)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<DiscoveryCandidate>();
        void Add(PlannedTrack t, float score)
        {
            if (all.Count < ArtistMaxTracks && seen.Add(MusicaarIds.ProviderValue(t.Track.Source!, t.Track.Id)))
            {
                all.Add(new DiscoveryCandidate(t, score, score, 100f));
            }
        }

        for (var a = 0; a < releases.Count; a++)
        {
            foreach (var t in LibrarySync.AlbumTracks(releases[a], releases[a].Album.Id).Where(t => IsTrack(t.Track)))
            {
                Add(t, 80f - Math.Min(a, 60));
            }
        }

        var top = page.Shelves.FirstOrDefault(s => s.Id == "songs")?.Items ?? [];
        foreach (var s in top.Where(IsTrack))
        {
            Add(LibrarySync.FromTrack(s), 90f);
        }

        return all;
    }

    private static bool IsTrack(Item t)
        => !string.IsNullOrEmpty(t.Source) && !string.IsNullOrEmpty(t.Id) && (string.IsNullOrEmpty(t.Type) || t.Type == "track");
}
