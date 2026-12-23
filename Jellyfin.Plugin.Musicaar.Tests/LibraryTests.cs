using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Library;
using MediaBrowser.Controller.Entities.Audio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

#pragma warning disable CA1849 // synchronous file checks are fine in tests

namespace Jellyfin.Plugin.Musicaar.Tests;

public sealed class LibraryTests : IDisposable
{
    // A realistic export (frontend/src/lib/db/backup.ts: exportAll), with an unknown extra field and settings.
    private const string Backup = """
        {
          "format": "musicaar/v1",
          "exportedAt": "2026-12-20T10:00:00.000Z",
          "playlists": [
            {"id": "p1", "name": "Road trip", "items": [{"source": "youtube", "id": "aaa"}, {"source": "youtube", "id": "ccc"}, {"source": "youtube", "id": "zzz"}],
             "createdAt": 1766000000000, "updatedAt": 1766000000001, "origin": {"service": "spotify"}},
            {"id": "p2", "name": "  ", "items": []}
          ],
          "library": [
            {"key": "youtube:aaa", "ref": {"source": "youtube", "id": "aaa"}, "addedAt": 1766000000000,
             "track": {"source": "youtube", "id": "aaa", "title": "Song A", "artists": [{"name": "Artist/One", "id": "UC1"}],
                       "album": {"name": "Album: First", "id": "MPRE1"}, "durationSec": 201,
                       "thumbnails": [{"url": "http://musicaar.test:8010/img/a.jpg", "width": 544, "height": 544}],
                       "kind": "song", "explicit": false, "webpageUrl": "https://music.youtube.com/watch?v=aaa"}},
            {"key": "youtube:bbb", "ref": {"source": "youtube", "id": "bbb"}, "addedAt": 1766000000000, "customTitle": "My B",
             "track": {"source": "youtube", "id": "bbb", "title": "Video B", "artists": [{"name": "Artist Two"}], "thumbnails": [], "kind": "video", "webpageUrl": ""}},
            {"key": "broken", "ref": {"source": "", "id": ""}, "addedAt": 1}
          ],
          "tracks": [
            {"source": "youtube", "id": "ccc", "title": "Song C", "artists": [{"name": "artist/one"}], "album": {"name": "Other"}, "durationSec": 99, "thumbnails": [], "kind": "song", "webpageUrl": ""}
          ],
          "settings": {"theme": "dark"},
          "somethingNew": 1
        }
        """;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "musicaar-tests-" + Guid.NewGuid().ToString("N"));

    private string Lib => Path.Combine(_dir, "lib");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public void Backup_is_parsed_leniently()
    {
        var b = BackupStore.Parse(Backup);
        Assert.Equal("2026-12-20T10:00:00.000Z", b.ExportedAt);
        Assert.Equal(2, b.Playlists!.Count);
        Assert.Equal("p2", b.Playlists[1].Name); // blank name → id
        Assert.Equal(2, b.Library!.Count); // the broken entry is dropped
        var lib = BackupStore.LibraryTracks(b);
        Assert.Equal("My B", lib[1].Title);
        var index = BackupStore.TrackIndex(b);
        Assert.Equal(["youtube:aaa", "youtube:bbb", "youtube:ccc"], index.Keys.Order());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"format\":\"musicaar/v2\",\"playlists\":[],\"library\":[]}")]
    [InlineData("{\"format\":\"musicaar/v1\",\"playlists\":[]}")]
    [InlineData("not json")]
    public void Backup_rejects_other_files(string json)
    {
        Assert.Throws<FormatException>(() => BackupStore.Parse(json));
    }

    [Fact]
    public void Backup_store_round_trips()
    {
        var store = new BackupStore(() => _dir);
        Assert.Null(store.Load());
        store.Import(Backup);
        Assert.Equal(2, new BackupStore(() => _dir).Load()!.Playlists!.Count);
        Assert.True(store.Delete());
        Assert.Null(store.Load());
    }

    [Theory]
    [InlineData("AC/DC", "AC_DC")]
    [InlineData("What?: \"x\" <y>|*", "What__ _x_ _y___")]
    [InlineData("...Hidden.", "Hidden")]
    [InlineData("  ", "Unknown")]
    [InlineData("CON", "CON _")]
    [InlineData("Extras", "Extras _")]
    [InlineData("sample", "sample _")]
    [InlineData("a\tb", "a b")]
    public void Names_are_safe(string name, string expected)
    {
        Assert.Equal(expected, LibraryPaths.Sanitize(name, 80));
    }

    [Fact]
    public void Names_are_capped_and_numbered()
    {
        Assert.Equal(80, LibraryPaths.Sanitize(new string('x', 300), 80).Length);
        Assert.Equal("03 - Song", LibraryPaths.TrackFileName("Song", 3, 12));
        Assert.Equal("003 - Song", LibraryPaths.TrackFileName("Song", 3, 120));
        Assert.Equal("Song", LibraryPaths.TrackFileName("Song", null, 0));
    }

    [Theory]
    [InlineData("MPREb_abc", CollectionKind.Album, "MPREb_abc")]
    [InlineData("OLAK5uy_xyz", CollectionKind.Album, "OLAK5uy_xyz")]
    [InlineData("PLabc", CollectionKind.Playlist, "PLabc")]
    [InlineData("https://music.youtube.com/playlist?list=OLAK5uy_xyz", CollectionKind.Album, "OLAK5uy_xyz")]
    [InlineData("https://music.youtube.com/playlist?list=PL123&si=x", CollectionKind.Playlist, "PL123")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=RDabc", CollectionKind.Playlist, "RDabc")]
    [InlineData("https://music.youtube.com/browse/MPREb_abc", CollectionKind.Album, "MPREb_abc")]
    [InlineData("https://music.youtube.com/browse/VLPL123", CollectionKind.Playlist, "VLPL123")]
    [InlineData("music.youtube.com/playlist?list=PL9", CollectionKind.Playlist, "PL9")]
    [InlineData("http://musicaar.lan/album/MPREb_q", CollectionKind.Album, "MPREb_q")]
    public void Collections_are_parsed(string value, CollectionKind kind, string id)
    {
        Assert.Equal(new CollectionRef(kind, id), CollectionRef.Parse(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://music.youtube.com/watch?v=abc")]
    [InlineData("https://music.youtube.com/channel/UC123")]
    [InlineData("UC123")]
    [InlineData("hello world")]
    public void Non_collections_are_rejected(string value)
    {
        Assert.Null(CollectionRef.Parse(value));
    }

    [Fact]
    public async Task Sync_writes_updates_and_removes_only_its_own_files()
    {
        var fake = NewFake();
        fake.Config.SyncedCollections = ["https://music.youtube.com/browse/MPRE1"];
        fake.Config.SyncedBackupPlaylists = ["p1"];
        var store = new BackupStore(() => Path.Combine(_dir, "data"));
        store.Import(Backup);
        using var sync = new LibrarySync(fake.Client(), store, NullLogger<LibrarySync>.Instance);

        var r1 = await sync.RunAsync(null, CancellationToken.None);
        Assert.Null(r1.Error);
        Assert.Equal(4, r1.Tracks); // aaa+ddd (album), bbb (library), ccc (playlist, fetched from the backup cache)

        // album tracks are numbered, filed under the album artist, with metadata and a cover
        var a = Path.Combine(Lib, "Artist_One", "Album_ First", "01 - Song A.strm");
        Assert.Equal(FakeMusicaar.BaseUrl + "/api/stream/youtube/aaa?mode=audio&quality=high", File.ReadAllText(a));
        var meta = JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllText(Path.ChangeExtension(a, null) + ".musicaar.json"), WebJson)!;
        Assert.Equal(("Song A", "Album: First", 1, 2020, 201), (meta.Title, meta.Album, meta.TrackNumber, meta.Year, meta.DurationSec));
        Assert.Equal(["Artist/One"], meta.AlbumArtists);
        Assert.Equal("jpg-bytes", File.ReadAllText(Path.Combine(Lib, "Artist_One", "Album_ First", "folder.jpg")));
        Assert.True(File.Exists(Path.Combine(Lib, "Artist_One", "Album_ First", "02 - Song D.strm")));
        Assert.Equal("artist-bytes", File.ReadAllText(Path.Combine(Lib, "Artist_One", "folder.jpg")));

        // no album → Singles; same artist folder whatever the case; "Other" would be skipped by Jellyfin as an extras folder
        Assert.True(File.Exists(Path.Combine(Lib, "Artist Two", "Singles", "My B.strm")));
        Assert.True(File.Exists(Path.Combine(Lib, "Artist_One", "Other _", "Song C.strm")));

        // playlists are not files (a playlist file is public to every user): their tracks' .strm files, unknown ones left out
        Assert.False(Directory.Exists(Path.Combine(Lib, "Playlists")));
        var road = Assert.Single(r1.PlaylistFiles!);
        Assert.Equal("Road trip", road.Name);
        Assert.Equal([a, Path.Combine(Lib, "Artist_One", "Other _", "Song C.strm")], road.Tracks);
        Assert.True(r1.Complete);

        // a second run changes nothing
        var r2 = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal((0, 0), (r2.Written, r2.Removed));

        // someone else's files are never touched; dropped tracks and empty folders go
        var mine = Path.Combine(Lib, "Artist Two", "Singles", "notes.txt");
        File.WriteAllText(mine, "keep me");
        var theirs = Path.Combine(Lib, "Mine", "song.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, "http://elsewhere/x");
        fake.Config.SyncedCollections = [];
        fake.Config.SyncBackupLibrary = false;
        var r3 = await sync.RunAsync(null, CancellationToken.None);
        Assert.True(r3.Removed > 0);
        Assert.True(File.Exists(a)); // still in the playlist: it stays where it is (same Jellyfin item)
        Assert.False(File.Exists(Path.Combine(Lib, "Artist_One", "Album_ First", "Song A.strm")));
        Assert.False(File.Exists(Path.Combine(Lib, "Artist_One", "Album_ First", "02 - Song D.strm")));
        Assert.Null(JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllText(Path.ChangeExtension(a, null) + ".musicaar.json"), WebJson)!.TrackNumber);
        Assert.True(File.Exists(Path.Combine(Lib, "Artist_One", "Album_ First", "folder.jpg")));
        Assert.True(File.Exists(Path.Combine(Lib, "Artist_One", "Other _", "Song C.strm")));
        Assert.False(Directory.Exists(Path.Combine(Lib, "Artist Two", "Video B")));
        Assert.False(File.Exists(Path.Combine(Lib, "Artist Two", "Singles", "My B.strm")));
        Assert.True(File.Exists(mine));
        Assert.True(File.Exists(theirs));

        // the quality changes → the .strm files are rewritten, not the sidecars
        fake.Config.Quality = "low";
        var r4 = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal(2, r4.Written);
        Assert.Equal(r4.Time, sync.LastResult!.Time);

        // without anything chosen, every file of the sync goes, with the folders it created
        fake.Config.SyncedBackupPlaylists = [];
        await sync.RunAsync(null, CancellationToken.None);
        Assert.False(Directory.Exists(Path.Combine(Lib, "Artist_One")));
        Assert.False(Directory.Exists(Path.Combine(Lib, "Playlists")));
        Assert.True(File.Exists(mine));
    }

    [Fact]
    public async Task Sync_changes_nothing_when_musicaar_is_down_or_a_collection_fails()
    {
        var fake = NewFake();
        fake.Config.SyncedCollections = ["MPRE1"];
        using var sync = new LibrarySync(fake.Client(), new BackupStore(() => Path.Combine(_dir, "data")), NullLogger<LibrarySync>.Instance);
        await sync.RunAsync(null, CancellationToken.None);
        var a = Path.Combine(Lib, "Artist_One", "Album_ First", "01 - Song A.strm");
        Assert.True(File.Exists(a));

        fake.Config.SyncedCollections = ["MPRE1", "PLmissing"];
        fake.On("/api/albums/MPRE1", "{}", System.Net.HttpStatusCode.InternalServerError);
        var r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal(0, r.Removed);
        Assert.Contains("could not be read", r.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(a));

        fake.On("/api/health", "{}", System.Net.HttpStatusCode.BadGateway);
        r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Contains("not reachable", r.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void Sidecar_gives_the_track_its_metadata()
    {
        var item = new Audio { Name = "01 - Song A", Path = "/m/A/B/01 - Song A.strm" };
        var meta = new TrackSidecar
        {
            Source = "youtube",
            Id = "aaa",
            Title = "Song A",
            Artists = ["A", "B"],
            Album = "Al",
            AlbumArtists = ["A"],
            TrackNumber = 1,
            Year = 2020,
            DurationSec = 201,
        };
        Assert.Equal("/m/A/B/01 - Song A.musicaar.json", MusicaarAudioMetadataProvider.SidecarPath(item.Path));
        Assert.True(MusicaarAudioMetadataProvider.Apply(item, meta));
        Assert.Equal(("Song A", "Al", 1, 2020), (item.Name, item.Album, item.IndexNumber, item.ProductionYear));
        Assert.Equal(["A", "B"], item.Artists);
        Assert.Equal(["A"], item.AlbumArtists);
        Assert.Equal(TimeSpan.FromSeconds(201).Ticks, item.RunTimeTicks);
        Assert.Equal("youtube:aaa", item.ProviderIds["Musicaar"]);
        Assert.False(MusicaarAudioMetadataProvider.Apply(item, meta));
    }

    [Fact]
    public void Home_and_charts_pick_song_shelves_playlists_and_albums()
    {
        static Api.Item T(string id) => new() { Type = "track", Source = "youtube", Id = id, Title = id };
        var charts = new[]
        {
            new Api.Shelf { Id = "videos", Title = "Top music videos", Items = [new() { Type = "playlist", Id = "PLtop" }, new() { Type = "playlist", Id = "PLtop" }] },
            new Api.Shelf { Id = "artists", Title = "Top artists", Items = [new() { Type = "artist", Id = "UC1" }] },
        };
        var home = new[]
        {
            new Api.Shelf { Id = "mixes", Title = "Song mixes", Items = [T("a"), T("b"), T("c")] },
            new Api.Shelf { Id = "few", Title = "Too few", Items = [T("d"), T("e")] },
            new Api.Shelf { Id = "new", Title = "New releases", Items = [new() { Type = "album", Id = "MPRE1" }, new() { Type = "playlist", Id = "RDTMAK5uy_x" }] },
            new Api.Shelf { Id = "again", Title = "song MIXES", Items = [T("f"), T("g"), T("h")] },
        };

        var plan = HomeCollections.From(home, charts);

        Assert.Equal(["Song mixes"], plan.SongShelves.Select(s => s.Name)); // 3+ songs, one per name
        Assert.Equal(["a", "b", "c"], plan.SongShelves[0].Tracks.Select(t => t.Id));
        Assert.Equal(
            [new CollectionRef(CollectionKind.Playlist, "PLtop"), new CollectionRef(CollectionKind.Album, "MPRE1")],
            plan.Collections); // charts first, no duplicates, no generated radios, no artists
    }

    [Fact]
    public async Task Sync_brings_in_home_and_charts_as_playlists()
    {
        var fake = NewFake();
        fake.Config.HomePlaylistsEnabled = true;
        fake.On("/api/home", """
                {"shelves": [{"id": "trending", "title": "Trending songs", "items": [
                    {"type": "track", "source": "youtube", "id": "t1", "title": "One", "artists": [{"name": "X"}]},
                    {"type": "track", "source": "youtube", "id": "t2", "title": "Two", "artists": [{"name": "X"}]},
                    {"type": "track", "source": "youtube", "id": "t3", "title": "Three", "artists": [{"name": "Y"}]}]},
                  {"id": "new", "title": "New releases", "items": [{"type": "album", "id": "MPRE1", "title": "Album: First"}]}]}
                """)
            .On("/api/charts", """{"shelves": [{"id": "videos", "title": "Top music videos", "items": [{"type": "playlist", "id": "PLtop", "title": "Top 100 Italy"}]}]}""")
            .On("/api/playlists/PLtop", """
                {"playlist": {"type": "playlist", "id": "PLtop", "title": "Top 100 Italy"}, "tracks": [
                    {"type": "track", "source": "youtube", "id": "t3", "title": "Three", "artists": [{"name": "Y"}]},
                    {"type": "track", "source": "youtube", "id": "c1", "title": "Charting", "artists": [{"name": "Z"}]}]}
                """);
        using var sync = new LibrarySync(fake.Client(), new BackupStore(() => Path.Combine(_dir, "data")), NullLogger<LibrarySync>.Instance);

        var r = await sync.RunAsync(null, CancellationToken.None);

        Assert.Null(r.Error);
        Assert.Equal(6, r.Tracks); // t1 t2 t3 c1 + the new release's aaa ddd
        Assert.Contains(r.PlaylistFiles!, p => p.Name == "Trending songs" && p.Tracks.Count == 3);
        Assert.Contains(r.PlaylistFiles!.Single(p => p.Name == "Top 100 Italy").Tracks, t => t.EndsWith("Charting.strm", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(Lib, "Artist_One", "Album_ First", "01 - Song A.strm")));

        // the home is down: nothing is removed
        fake.On("/api/home", "{}", System.Net.HttpStatusCode.InternalServerError).On("/api/charts", "{}", System.Net.HttpStatusCode.InternalServerError);
        var down = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal(0, down.Removed);
        Assert.Contains("could not be read", down.Error, StringComparison.Ordinal);
    }

    private FakeMusicaar NewFake()
    {
        var fake = new FakeMusicaar()
            .On("/api/health", """{"status":"ok","musicaarVersion":"1.2.3"}""")
            .On("/api/albums/MPRE1", """
                {"album": {"type": "album", "id": "MPRE1", "title": "Album: First", "artists": [{"name": "Artist/One"}], "year": "2020",
                           "thumbnails": [{"url": "http://musicaar.test:8010/img/small.jpg", "width": 60, "height": 60}, {"url": "/img/big.jpg", "width": 544, "height": 544}]},
                 "tracks": [
                   {"type": "track", "source": "youtube", "id": "aaa", "title": "Song A", "artists": [{"name": "Artist/One", "id": "UC1"}], "durationSec": 201, "thumbnails": [], "kind": "song"},
                   {"type": "track", "source": "youtube", "id": "ddd", "title": "Song D", "artists": [{"name": "Artist/One"}], "durationSec": 180, "thumbnails": [], "kind": "song"}
                 ]}
                """)
            .On("/api/artists/UC1", """{"artist": {"type": "artist", "id": "UC1", "name": "Artist/One", "thumbnails": [{"url": "/img/artist.jpg"}]}, "shelves": []}""")
            .On("/img/artist.jpg", "artist-bytes")
            .On("/img/big.jpg", "jpg-bytes");
        fake.Config.LibrarySyncEnabled = true;
        fake.Config.LibraryPath = Lib;
        fake.Config.HomePlaylistsEnabled = false; // the home/charts tests turn it on
        fake.Config.LyricFilesEnabled = false; // the lyrics tests turn it on
        return fake;
    }
}
