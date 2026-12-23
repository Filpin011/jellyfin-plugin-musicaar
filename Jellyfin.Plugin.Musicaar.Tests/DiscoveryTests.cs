using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Configuration;
using Jellyfin.Plugin.Musicaar.Discovery;
using Jellyfin.Plugin.Musicaar.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

#pragma warning disable CA1849 // synchronous file checks are fine in tests

namespace Jellyfin.Plugin.Musicaar.Tests;

public sealed class DiscoveryTests : IDisposable
{
    private const string Q = "/api/search?q=queen&limit=";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "musicaar-disc-" + Guid.NewGuid().ToString("N"));

    private string Lib => Path.Combine(_dir, "lib");

    public void Dispose()
    {
        foreach (var s in _syncs)
        {
            s.Dispose();
        }

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Theory]
    [InlineData("  Queen   II ", "queen ii")]
    [InlineData("AB", "ab")]
    [InlineData("a", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Searches_are_normalized(string? term, string? expected) => Assert.Equal(expected, DiscoveryPlanner.Normalize(term));

    [Fact]
    public void Discovery_triggers_only_for_music_searches_it_can_serve()
    {
        var config = new PluginConfiguration { ServerUrl = "http://m:8010" };
        BaseItemKind[] jellify = [BaseItemKind.MusicArtist, BaseItemKind.Audio, BaseItemKind.MusicAlbum, BaseItemKind.Playlist];
        bool Run(string? term, BaseItemKind[] include, BaseItemKind[]? exclude = null, MediaType[]? media = null, bool folder = true, bool scope = true)
            => SearchDiscovery.ShouldRun(config, term, folder, () => scope, include, exclude ?? [], media ?? []);

        Assert.True(Run("queen", jellify));
        Assert.True(Run("queen", [])); // web client: every type
        Assert.True(Run("queen", [BaseItemKind.MusicArtist])); // Finamp's /Artists/AlbumArtists
        Assert.False(Run("q", jellify)); // too short
        Assert.False(Run("queen", [BaseItemKind.Playlist])); // Android Auto's playlist pass
        Assert.False(Run("queen", [BaseItemKind.Movie]));
        Assert.False(Run("queen", [], [BaseItemKind.Audio, BaseItemKind.MusicAlbum, BaseItemKind.MusicArtist]));
        Assert.False(Run("queen", [], media: [MediaType.Video]));
        Assert.False(Run("queen", jellify, folder: false)); // no library folder
        Assert.False(Run("queen", jellify, scope: false)); // another library, or the folder is in none
        config.SearchDiscoveryEnabled = false;
        Assert.False(Run("queen", jellify));
    }

    [Fact]
    public void Artist_listings_are_recognized_by_name()
    {
        Assert.True(ArtistSearchFilter.IsArtistSearch("Artists", "GetAlbumArtists"));
        Assert.True(ArtistSearchFilter.IsArtistSearch("Artists", "GetArtists"));
        Assert.False(ArtistSearchFilter.IsArtistSearch("Artists", "GetArtistByName"));
        Assert.False(ArtistSearchFilter.IsArtistSearch("Items", "GetItems"));
    }

    [Fact]
    public void Plan_keeps_one_numbered_entry_per_track_with_the_best_scores()
    {
        var song = Track("aaa", "Song A", album: "Album One");
        var album = new AlbumResponse
        {
            Album = new Item { Type = "album", Id = "MPRE1", Title = "Album One", Artists = [new Ref { Name = "Queen" }], Year = "1975" },
            Tracks = [Track("aaa", "Song A"), Track("bbb", "Song B")],
        };
        var artist = new ArtistResponse
        {
            Artist = new Item { Type = "artist", Id = "UC1", Name = "Queen" },
            Shelves = [new Shelf { Id = "albums", Items = [Track("zzz", "Not a song shelf")] }, new Shelf { Id = "songs", Items = [Track("bbb", "Song B"), Track("ccc", "Song C")] }],
        };

        var plan = DiscoveryPlanner.Plan([song, new Item { Type = "video", Id = "v" }], [album], [artist]);
        Assert.Equal(["youtube:aaa", "youtube:bbb", "youtube:ccc"], plan.Select(c => c.Track.Track.Source + ":" + c.Track.Track.Id));
        var a = plan[0];
        Assert.Equal((1, "Album One", 90f, 88f), (a.Track.TrackNumber, a.Track.Album, a.TrackScore, a.AlbumScore)); // album filing, song score
        var b = plan[1];
        Assert.Equal((2, 70f, 89f), (b.Track.TrackNumber, b.TrackScore, b.ArtistScore)); // artist score from the top songs
        Assert.Null(plan[2].Track.TrackNumber);
    }

    [Fact]
    public async Task Discovery_writes_new_tracks_as_discovered_and_never_touches_synced_ones()
    {
        var (fake, sync) = Setup();
        fake.Config.SyncedCollections = ["MPRE1"];
        await sync.RunAsync(null, CancellationToken.None); // syncs aaa (01 - Song A) and ddd
        var synced = Path.Combine(Lib, "Artist One", "Album First", "01 - Song A.strm");
        var syncedText = File.ReadAllText(synced);

        // someone else's file where the new track would go
        var foreign = Path.Combine(Lib, "Queen", "Singles", "Song X.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "http://elsewhere/x");

        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var tracks = new List<PlannedTrack>
        {
            LibrarySync.FromTrack(Track("aaa", "Song A", album: "Album First", artist: "Artist One")),
            LibrarySync.FromTrack(Track("xxx", "Song X", artist: "Queen")),
            LibrarySync.FromTrack(Track("yyy", "Song Y", album: "A Night", artist: "queen")),
        };
        var w = await sync.WriteDiscoveredAsync(tracks, new Dictionary<string, string>(), now, CancellationToken.None);

        Assert.Equal(2, w.Written);
        Assert.Equal(synced, w.Tracks["youtube:aaa"]); // the synced file is reported, not rewritten
        Assert.Equal(syncedText, File.ReadAllText(synced));
        Assert.Equal("http://elsewhere/x", File.ReadAllText(foreign));
        var x = Path.Combine(Lib, "Queen", "Singles", "Song X [xxx].strm");
        Assert.Equal(x, w.Tracks["youtube:xxx"]);
        Assert.Equal(Path.Combine(Lib, "Queen", "A Night", "Song Y.strm"), w.Tracks["youtube:yyy"]); // "queen" reuses "Queen"
        Assert.True(File.Exists(Path.Combine(Lib, "Queen", "A Night", "Song Y.musicaar.json")));
        Assert.Contains(Path.Combine(Lib, "Queen", "A Night"), w.ChangedDirs);

        var m = Manifest();
        Assert.Equal(["youtube:xxx", "youtube:yyy"], m.Discovered.Keys.Order());
        Assert.Equal(now, m.Discovered["youtube:xxx"].LastUsed);
        Assert.DoesNotContain(m.Files, f => f.Contains("Song X", StringComparison.Ordinal) || f.Contains("Song Y", StringComparison.Ordinal));
        Assert.Equal("Artist One/Album First/01 - Song A.strm", m.Tracks["youtube:aaa"]);

        // found again later: nothing written, the track counts as used
        var later = now.AddDays(3);
        var w2 = await sync.WriteDiscoveredAsync(tracks, new Dictionary<string, string>(), later, CancellationToken.None);
        Assert.Equal(0, w2.Written);
        Assert.Empty(w2.ChangedDirs);
        Assert.Equal(later, Manifest().Discovered["youtube:yyy"].LastUsed);

        // a sync run keeps discovered tracks (they are not its files)
        var r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal(0, r.Removed);
        Assert.True(File.Exists(x));
    }

    [Fact]
    public async Task Sync_adopts_discovered_tracks_it_writes_itself()
    {
        var (fake, sync) = Setup();
        var now = DateTimeOffset.UtcNow;
        await sync.WriteDiscoveredAsync([LibrarySync.FromTrack(Track("aaa", "Song A", album: "Album First", artist: "Artist One"))], new Dictionary<string, string>(), now, CancellationToken.None);
        var discovered = Path.Combine(Lib, "Artist One", "Album First", "Song A.strm");
        Assert.True(File.Exists(discovered));

        fake.On("/api/playlists/PL1", """
            {"playlist": {"type": "playlist", "id": "PL1", "title": "Mix"},
             "tracks": [{"type": "track", "source": "youtube", "id": "aaa", "title": "Song A", "artists": [{"name": "Artist One"}]}]}
            """);
        fake.Config.SyncedCollections = ["MPRE1", "PL1"];
        var r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Null(r.Error);

        // the same file (the same Jellyfin item, with its playlists and favorites), now with its number in the album
        Assert.True(File.Exists(discovered));
        Assert.False(File.Exists(Path.Combine(Lib, "Artist One", "Album First", "01 - Song A.strm")));
        Assert.True(File.Exists(Path.Combine(Lib, "Artist One", "Album First", "02 - Song D.strm")));
        var meta = JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllText(Path.Combine(Lib, "Artist One", "Album First", "Song A.musicaar.json")), WebJson)!;
        Assert.Equal(1, meta.TrackNumber);
        Assert.Contains(Path.Combine(Lib, "Artist One", "Album First", "Song A.strm"), r.PlaylistFiles!.Single(p => p.Name == "Mix").Tracks);
        var m = Manifest();
        Assert.Empty(m.Discovered);
        Assert.Equal("Artist One/Album First/Song A.strm", m.Tracks["youtube:aaa"]);

        // a later run keeps it there
        var r2 = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal((0, 0), (r2.Written, r2.Removed));
    }

    [Fact]
    public async Task Sync_hands_tracks_in_use_over_to_discovery_instead_of_deleting_them()
    {
        var (fake, sync) = Setup();
        fake.On("/img/first.jpg", "first-bytes")
            .On("/api/albums/MPRE2", """
                {"album": {"type": "album", "id": "MPRE2", "title": "Album First", "artists": [{"name": "Artist One"}], "thumbnails": [{"url": "/img/first.jpg"}]},
                 "tracks": [
                   {"type": "track", "source": "youtube", "id": "aaa", "title": "Song A", "artists": [{"name": "Artist One"}]},
                   {"type": "track", "source": "youtube", "id": "ddd", "title": "Song D", "artists": [{"name": "Artist One"}]}
                 ]}
                """);
        fake.Config.SyncedCollections = ["MPRE2"];
        await sync.RunAsync(null, CancellationToken.None);
        var dir = Path.Combine(Lib, "Artist One", "Album First");
        var a = Path.Combine(dir, "01 - Song A.strm");
        var d = Path.Combine(dir, "02 - Song D.strm");
        Assert.True(File.Exists(Path.Combine(dir, "folder.jpg")));

        // Song A is in a Jellyfin playlist (or a favorite, or played), Song D is not
        fake.Config.SyncedCollections = [];
        var asked = new List<string>();
        var r = await sync.RunAsync(null, CancellationToken.None, isKept: p =>
        {
            asked.Add(p);
            return p == a;
        });

        Assert.Null(r.Error);
        Assert.Equal([a, d], asked.Order(StringComparer.Ordinal));
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(Path.Combine(dir, "01 - Song A.musicaar.json")));
        Assert.True(File.Exists(Path.Combine(dir, "folder.jpg")));
        Assert.False(File.Exists(d));
        Assert.False(File.Exists(Path.Combine(dir, "02 - Song D.musicaar.json")));
        var m = Manifest();
        Assert.Equal("Artist One/Album First/01 - Song A.strm", m.Discovered["youtube:aaa"].Path);
        Assert.True(DateTimeOffset.UtcNow - m.Discovered["youtube:aaa"].LastUsed < TimeSpan.FromMinutes(1));
        Assert.Empty(m.Tracks);
        Assert.DoesNotContain(m.Files, f => f.StartsWith("Artist One/", StringComparison.Ordinal));
        Assert.Equal(["Artist One/Album First/folder.jpg"], m.DiscoveredFiles);

        // from then on the discovery cleanup decides: gone once no longer in use, with its cover and folders
        var (removed, _) = await sync.PruneDiscoveredAsync(DateTimeOffset.UtcNow.AddDays(40), TimeSpan.FromDays(30), _ => false, CancellationToken.None);
        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(Path.Combine(Lib, "Artist One")));
    }

    [Fact]
    public async Task Sync_deletes_dropped_tracks_nobody_uses_and_keeps_them_while_a_collection_fails()
    {
        var (fake, sync) = Setup();
        fake.Config.SyncedCollections = ["MPRE1"];
        await sync.RunAsync(null, CancellationToken.None);
        var a = Path.Combine(Lib, "Artist One", "Album First", "01 - Song A.strm");

        // a collection that cannot be read: nothing removed, nobody asked
        fake.Config.SyncedCollections = ["PLmissing"];
        var calls = 0;
        await sync.RunAsync(null, CancellationToken.None, isKept: _ => ++calls > 0);
        Assert.Equal(0, calls);
        Assert.True(File.Exists(a));

        fake.Config.SyncedCollections = [];
        var r = await sync.RunAsync(null, CancellationToken.None, isKept: _ => false);
        Assert.True(r.Removed > 0);
        Assert.False(File.Exists(a));
        Assert.False(Directory.Exists(Path.Combine(Lib, "Artist One")));
        Assert.Empty(Manifest().Discovered);
    }

    [Fact]
    public void Retention_picks_stale_unused_tracks_only()
    {
        var now = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var m = new SyncManifest { Files = ["S/A/synced.strm"], Tracks = { ["y:synced"] = "S/A/synced.strm" } };
        m.Discovered["y:fresh"] = new DiscoveredTrack { Path = "a.strm", LastUsed = now.AddDays(-29) };
        m.Discovered["y:stale"] = new DiscoveredTrack { Path = "b.strm", LastUsed = now.AddDays(-31) };
        m.Discovered["y:fav"] = new DiscoveredTrack { Path = "c.strm", LastUsed = now.AddDays(-90) };
        m.Discovered["y:synced"] = new DiscoveredTrack { Path = "S/A/other.strm", LastUsed = now.AddDays(-90) };
        m.Discovered["y:samefile"] = new DiscoveredTrack { Path = "S/A/synced.strm", LastUsed = now.AddDays(-90) };
        var asked = new List<string>();

        var expired = LibrarySync.SelectExpired(m, now, TimeSpan.FromDays(30), (k, _) =>
        {
            asked.Add(k);
            return k == "y:fav";
        });

        Assert.Equal(["y:stale"], expired);
        Assert.Equal(["y:fav", "y:stale"], asked.Order()); // only stale, non-synced tracks are checked
        Assert.Equal(now, m.Discovered["y:fav"].LastUsed); // in use: counts as used now
    }

    [Fact]
    public async Task Pruning_removes_unused_tracks_their_cover_and_folders()
    {
        var (fake, sync) = Setup();
        fake.On("/img/night.jpg", "night-bytes");
        var t = LibrarySync.FromTrack(Track("yyy", "Song Y", album: "A Night", artist: "Queen", image: "/img/night.jpg"));
        var keep = LibrarySync.FromTrack(Track("kkk", "Song K", artist: "Queen"));
        var then = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await sync.WriteDiscoveredAsync([t, keep], new Dictionary<string, string>(), then, CancellationToken.None);
        Assert.Equal("night-bytes", File.ReadAllText(Path.Combine(Lib, "Queen", "A Night", "folder.jpg")));

        var kept = Path.Combine(Lib, "Queen", "Singles", "Song K.strm");
        var (removed, dirs) = await sync.PruneDiscoveredAsync(then.AddDays(40), TimeSpan.FromDays(30), p => p == kept, CancellationToken.None);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(Path.Combine(Lib, "Queen", "A Night")));
        Assert.True(File.Exists(kept));
        Assert.Contains(Path.Combine(Lib, "Queen", "A Night"), dirs);
        var m = Manifest();
        Assert.Equal(["youtube:kkk"], m.Discovered.Keys);
        Assert.Empty(m.DiscoveredFiles);
    }

    [Fact]
    public async Task One_job_per_search_shared_by_concurrent_requests()
    {
        var (fake, sync) = Setup();
        fake.On(Q + "10&filter=songs", """{"items": [{"type": "track", "source": "youtube", "id": "s1", "title": "Bohemian", "artists": [{"name": "Queen"}], "album": {"name": "A Night"}}]}""")
            .On(Q + "2&filter=albums", """{"items": []}""")
            .On(Q + "2&filter=artists", """{"items": []}""");
        var indexer = new FakeIndexer();
        var discovery = new SearchDiscovery(fake.Client(), sync, indexer, NullLogger<SearchDiscovery>.Instance, TimeProvider.System, TimeSpan.FromSeconds(5), TimeSpan.Zero);

        var results = await Task.WhenAll(
            discovery.SearchAsync("Queen", Guid.NewGuid(), CancellationToken.None),
            discovery.SearchAsync(" queen ", null, CancellationToken.None));
        await discovery.SearchAsync("QUEEN", null, CancellationToken.None); // cached

        Assert.All(results, r => Assert.Single(r));
        Assert.Single(fake.Requests, r => r.EndsWith("filter=songs", StringComparison.Ordinal));
        Assert.Equal(1, indexer.Calls);
        Assert.Contains(Path.Combine(Lib, "Queen", "A Night"), indexer.Dirs);
        Assert.Equal(90f, results[0][0].Score);
    }

    [Fact]
    public async Task Requests_give_up_after_the_budget_and_never_fail()
    {
        var (fake, sync) = Setup();
        fake.On(Q + "10&filter=songs", """{"items": [{"type": "track", "source": "youtube", "id": "s1", "title": "T", "artists": [{"name": "Queen"}]}]}""");
        var slow = new FakeIndexer { Delay = TimeSpan.FromSeconds(2) };
        var discovery = new SearchDiscovery(fake.Client(), sync, slow, NullLogger<SearchDiscovery>.Instance, TimeProvider.System, TimeSpan.FromMilliseconds(200), TimeSpan.Zero);
        Assert.Empty(await discovery.SearchAsync("queen", null, CancellationToken.None)); // too slow: answered without it

        var broken = new SearchDiscovery(fake.Client(), sync, new FakeIndexer { Throw = true }, NullLogger<SearchDiscovery>.Instance, TimeProvider.System, TimeSpan.FromSeconds(5), TimeSpan.Zero);
        Assert.Empty(await broken.SearchAsync("queen", null, CancellationToken.None)); // the indexer throws
    }

    [Fact]
    public async Task A_newer_search_of_the_same_user_supersedes_one_not_started()
    {
        var (fake, sync) = Setup();
        var discovery = new SearchDiscovery(fake.Client(), sync, new FakeIndexer(), NullLogger<SearchDiscovery>.Instance, TimeProvider.System, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(300));
        var user = Guid.NewGuid();
        var first = discovery.SearchAsync("que", user, CancellationToken.None);
        await Task.Delay(50);
        await Task.WhenAll(first, discovery.SearchAsync("queen", user, CancellationToken.None));
        Assert.DoesNotContain(fake.Requests, r => r.Contains("q=que&", StringComparison.Ordinal));
        Assert.Contains(fake.Requests, r => r.Contains("q=queen&", StringComparison.Ordinal));
    }

    private const string ArtistPage = """
        {"artist": {"type": "artist", "id": "UC1", "name": "Artist One"},
         "shelves": [
           {"id": "songs", "title": "Top songs", "items": [
             {"type": "track", "source": "youtube", "id": "aaa", "title": "Song A", "artists": [{"name": "Artist One"}]},
             {"type": "track", "source": "youtube", "id": "top", "title": "Hit", "artists": [{"name": "Artist One"}], "album": {"name": "Hits"}}]},
           {"id": "albums", "title": "Albums", "items": [{"type": "album", "id": "MPRE1", "title": "Album First"}]},
           {"id": "singles", "title": "Singles", "items": [{"type": "album", "id": "MPRE9", "title": "One Single"}, {"type": "album", "id": "MPRE1"}]},
           {"id": "related", "title": "Related", "items": [{"type": "artist", "id": "UC2", "name": "Someone"}]}]}
        """;

    [Fact]
    public async Task Opening_an_artist_brings_in_albums_singles_and_top_songs_once()
    {
        var (fake, sync) = Setup();
        fake.On("/api/search", """{"items": [{"type": "artist", "id": "UC0", "name": "Artist One Tribute"}, {"type": "artist", "id": "UC1", "name": "artist one"}]}""")
            .On("/api/artists/UC1", ArtistPage)
            .On("/api/albums/MPRE9", """
                {"album": {"type": "album", "id": "MPRE9", "title": "One Single", "artists": [{"name": "Artist One"}]},
                 "tracks": [{"type": "track", "source": "youtube", "id": "sss", "title": "Single", "artists": [{"name": "Artist One"}]}]}
                """);
        var indexer = new FakeIndexer();
        using var discovery = new ArtistDiscovery(fake.Client(), sync, indexer, NullLogger<ArtistDiscovery>.Instance, TimeProvider.System, TimeSpan.FromSeconds(5));

        var counts = await Task.WhenAll(
            discovery.BringInAsync("Artist One", CancellationToken.None),
            discovery.BringInAsync(" ARTIST ONE ", CancellationToken.None));
        await discovery.BringInAsync("artist one", CancellationToken.None); // cached

        Assert.All(counts, c => Assert.Equal(4, c)); // aaa + ddd (album), sss (single), top (top song)
        Assert.Equal(1, indexer.Calls);
        Assert.Single(fake.Requests, r => r.StartsWith("/api/artists/UC1", StringComparison.Ordinal));
        Assert.DoesNotContain(fake.Requests, r => r.Contains("UC0", StringComparison.Ordinal)); // only the exact name
        Assert.Single(fake.Requests, r => r == "/api/albums/MPRE1"); // listed twice, read once
        Assert.Contains(Path.Combine(Lib, "Artist One", "Album First"), indexer.Dirs);
        Assert.Contains(Path.Combine(Lib, "Artist One", "One Single"), indexer.Dirs);
        Assert.Equal(["youtube:aaa", "youtube:ddd", "youtube:sss", "youtube:top"], Manifest().Discovered.Keys.Order());
    }

    [Fact]
    public async Task An_artist_unknown_to_Musicaar_brings_nothing()
    {
        var (fake, sync) = Setup();
        fake.On("/api/search", """{"items": [{"type": "artist", "id": "UC0", "name": "Somebody Else"}]}""");
        var indexer = new FakeIndexer();
        using var discovery = new ArtistDiscovery(fake.Client(), sync, indexer, NullLogger<ArtistDiscovery>.Instance, TimeProvider.System, TimeSpan.FromSeconds(5));

        Assert.Equal(0, await discovery.BringInAsync("My Local Band", CancellationToken.None));
        Assert.Equal(0, indexer.Calls);
        Assert.DoesNotContain(fake.Requests, r => r.StartsWith("/api/artists/", StringComparison.Ordinal));
    }

    [Fact]
    public void Artist_pages_are_item_listings_filtered_by_one_or_two_artists()
    {
        Assert.True(ArtistPageFilter.IsItemListing("Items", "GetItems"));
        Assert.True(ArtistPageFilter.IsItemListing("Items", "GetItemsByUserIdLegacy"));
        Assert.False(ArtistPageFilter.IsItemListing("Items", "GetResumeItems"));

        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Equal([a], ArtistPageFilter.ArtistIds(new Dictionary<string, object?> { ["albumArtistIds"] = new[] { a }, ["artistIds"] = new[] { a } }));
        Assert.Equal(2, ArtistPageFilter.ArtistIds(new Dictionary<string, object?> { ["artistIds"] = new[] { a }, ["contributingArtistIds"] = new[] { b } }).Count);
        Assert.Empty(ArtistPageFilter.ArtistIds(new Dictionary<string, object?> { ["artistIds"] = new[] { a, b, Guid.NewGuid() } }));
        Assert.Empty(ArtistPageFilter.ArtistIds(new Dictionary<string, object?> { ["artistIds"] = Array.Empty<Guid>(), ["searchTerm"] = "x" }));
    }

    private static Item Track(string id, string title, string? album = null, string artist = "Artist One", string? image = null) => new()
    {
        Type = "track",
        Source = "youtube",
        Id = id,
        Title = title,
        Artists = [new Ref { Name = artist }],
        Album = album is null ? null : new Ref { Name = album },
        Thumbnails = image is null ? [] : [new Thumbnail { Url = image }],
    };

    private SyncManifest Manifest()
        => JsonSerializer.Deserialize<SyncManifest>(File.ReadAllText(Path.Combine(Lib, LibrarySync.ManifestName)), WebJson)!;

    private (FakeMusicaar Fake, LibrarySync Sync) Setup()
    {
        var fake = new FakeMusicaar()
            .On("/api/health", """{"status":"ok"}""")
            .On("/api/albums/MPRE1", """
                {"album": {"type": "album", "id": "MPRE1", "title": "Album First", "artists": [{"name": "Artist One"}]},
                 "tracks": [
                   {"type": "track", "source": "youtube", "id": "aaa", "title": "Song A", "artists": [{"name": "Artist One"}]},
                   {"type": "track", "source": "youtube", "id": "ddd", "title": "Song D", "artists": [{"name": "Artist One"}]}
                 ]}
                """);
        fake.Config.LibrarySyncEnabled = true;
        fake.Config.HomePlaylistsEnabled = false;
        fake.Config.LyricFilesEnabled = false; // the lyrics tests turn it on
        fake.Config.LibraryPath = Lib;
        var sync = new LibrarySync(fake.Client(), new BackupStore(() => Path.Combine(_dir, "data")), NullLogger<LibrarySync>.Instance);
        _syncs.Add(sync);
        return (fake, sync);
    }

    private readonly List<LibrarySync> _syncs = [];

    private sealed class FakeIndexer : IDiscoveryIndexer
    {
        public int Calls { get; private set; }

        public List<string> Dirs { get; } = [];

        public TimeSpan Delay { get; init; }

        public bool Throw { get; init; }

        public bool IsInLibrary(string path) => true;

        public bool IsInScope(Guid? parentId, string path) => true;

        public Task RefreshAsync(IReadOnlyCollection<string> dirs, CancellationToken ct) => Task.CompletedTask;

        public async Task<IReadOnlyList<SearchHit>> IndexAsync(IReadOnlyCollection<string> changedDirs, IReadOnlyList<IndexRequest> tracks, CancellationToken ct)
        {
            Calls++;
            Dirs.AddRange(changedDirs);
            await Task.Delay(Delay, ct);
            if (Throw)
            {
                throw new InvalidOperationException("boom");
            }

            return tracks.Select(t => new SearchHit(Guid.NewGuid(), BaseItemKind.Audio, t.TrackScore)).ToList();
        }
    }
}
