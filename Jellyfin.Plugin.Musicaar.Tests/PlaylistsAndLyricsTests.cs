using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Library;
using Jellyfin.Plugin.Musicaar.MediaSources;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

#pragma warning disable CA1849 // synchronous file checks are fine in tests

namespace Jellyfin.Plugin.Musicaar.Tests;

/// <summary>The library sync's playlists (private to one user) and lyric files (shown at once).</summary>
public sealed class PlaylistsAndLyricsTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "musicaar-pl-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _disposables = [];

    private string Lib => Path.Combine(_dir, "lib");

    private string Data => Path.Combine(_dir, "data");

    public void Dispose()
    {
        foreach (var d in _disposables)
        {
            d.Dispose();
        }

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public async Task Playlists_are_private_to_their_owner_and_follow_the_sync()
    {
        var jf = new FakeJellyfin();
        var admin = Guid.NewGuid();
        var friend = Guid.NewGuid();
        jf.Users.Add(admin);
        jf.Users.Add(friend);
        var a = jf.AddItem("youtube:a");
        var b = jf.AddItem("youtube:b");
        jf.Paths["/lib/a.strm"] = a;
        jf.Paths["/lib/b.strm"] = b;
        var mine = jf.AddPlaylist(admin, "Mine", a);
        var lp = Track(new LibraryPlaylists(() => Data, NullLogger.Instance));

        // made for the first administrator; one whose tracks Jellyfin does not know yet waits
        await lp.ApplyAsync(jf, string.Empty, [new PlaylistFiles("Charts", ["/lib/a.strm", "/lib/b.strm"]), new PlaylistFiles("Later", ["/lib/new.strm"])], true, CancellationToken.None);
        var charts = jf.Playlists.Single(p => p.Value.Name == "Charts");
        Assert.Equal(admin, charts.Value.Owner);
        Assert.Equal([a, b], charts.Value.Items);
        Assert.DoesNotContain(jf.Playlists.Values, p => p.Name == "Later");
        Assert.True(lp.IsManaged(charts.Key));
        Assert.False(lp.IsManaged(mine));

        // updated in place (same playlist), remembered across restarts
        await lp.ApplyAsync(jf, string.Empty, [new PlaylistFiles("Charts", ["/lib/b.strm"])], true, CancellationToken.None);
        Assert.Equal([b], jf.Playlists[charts.Key].Items);
        Assert.True(Track(new LibraryPlaylists(() => Data, NullLogger.Instance)).IsManaged(charts.Key));

        // a collection could not be read: nothing goes; once read without it, it goes (never the user's own)
        await lp.ApplyAsync(jf, string.Empty, [], false, CancellationToken.None);
        Assert.True(jf.Playlists.ContainsKey(charts.Key));
        await lp.ApplyAsync(jf, string.Empty, [], true, CancellationToken.None);
        Assert.False(jf.Playlists.ContainsKey(charts.Key));
        Assert.True(jf.Playlists.ContainsKey(mine));

        // another owner: the old owner's copies go, the new owner gets them
        await lp.ApplyAsync(jf, string.Empty, [new PlaylistFiles("Charts", ["/lib/a.strm"])], true, CancellationToken.None);
        await lp.ApplyAsync(jf, friend.ToString("N"), [new PlaylistFiles("Charts", ["/lib/a.strm"])], true, CancellationToken.None);
        var moved = jf.Playlists.Single(p => p.Value.Name == "Charts");
        Assert.Equal(friend, moved.Value.Owner);
        Assert.True(lp.IsManaged(moved.Key));
    }

    [Fact]
    public async Task Old_playlist_files_are_removed()
    {
        using var sync = NewSync(out var fake);
        Assert.Null((await sync.RunAsync(null, CancellationToken.None)).Error);

        // what 0.3.0 wrote: a playlist file, public to every user of the library
        var manifestPath = Path.Combine(Lib, LibrarySync.ManifestName);
        var manifest = JsonSerializer.Deserialize<SyncManifest>(File.ReadAllText(manifestPath), WebJson)!;
        Directory.CreateDirectory(Path.Combine(Lib, "Playlists"));
        File.WriteAllText(Path.Combine(Lib, "Playlists", "Old.m3u8"), "#EXTM3U\n");
        manifest.Files.Add("Playlists/Old.m3u8");
        manifest.Dirs.Add("Playlists");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, WebJson));

        var r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Null(r.Error);
        Assert.False(Directory.Exists(Path.Combine(Lib, "Playlists")));
    }

    [Fact]
    public async Task Lyric_files_are_written_with_their_tracks_and_go_with_them()
    {
        using var sync = NewSync(out var fake);
        fake.Config.LyricFilesEnabled = true;
        fake.On("/api/tracks/youtube/aaa/lyrics", """{"synced":[{"timeMs":61500,"text":"second"},{"timeMs":1000,"text":"first"}],"plain":"x"}""")
            .On("/api/tracks/youtube/ddd/lyrics", """{"plain":"just\r\ntext"}""")
            .On("/api/tracks/youtube/eee/lyrics", "{}", System.Net.HttpStatusCode.NotFound);

        var r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Null(r.Error);
        Assert.Equal(2, r.Lyrics);
        var album = Path.Combine(Lib, "Artist One", "Album First");
        Assert.Equal("[00:01.00]first\n[01:01.50]second\n", File.ReadAllText(Path.Combine(album, "01 - Song A.lrc")));
        Assert.Equal("just\ntext", File.ReadAllText(Path.Combine(album, "02 - Song D.txt")));
        Assert.False(File.Exists(Path.Combine(album, "03 - Song E.lrc")));
        Assert.Equal(6, r.Written); // .strm and sidecar of each track: lyric files are counted apart

        // asked once: neither the found ones nor the missing one are asked again soon
        var asked = fake.Requests.Count(q => q.Contains("/lyrics", StringComparison.Ordinal));
        var again = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal(0, again.Lyrics);
        Assert.Equal(asked, fake.Requests.Count(q => q.Contains("/lyrics", StringComparison.Ordinal)));

        // a removed track takes its lyrics along, and the folder goes
        fake.Config.SyncedCollections = [];
        await sync.RunAsync(null, CancellationToken.None);
        Assert.False(Directory.Exists(album));
    }

    [Fact]
    public async Task Lyrics_stop_when_Musicaar_does_not_answer_and_the_next_sync_goes_on()
    {
        using var sync = NewSync(out var fake);
        fake.Config.LyricFilesEnabled = true;
        var ids = Enumerable.Range(1, LibrarySync.MaxLyricFailures + 2).Select(i => "t" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        fake.On("/api/albums/MPRE1", JsonSerializer.Serialize(new
        {
            album = new { type = "album", id = "MPRE1", title = "Album First", artists = new[] { new { name = "Artist One" } } },
            tracks = ids.Select(id => new { type = "track", source = "youtube", id, title = "Song " + id, artists = new[] { new { name = "Artist One" } } }),
        }));
        foreach (var id in ids)
        {
            fake.On($"/api/tracks/youtube/{id}/lyrics", $$"""{"plain":"{{id}}"}""");
        }

        // Musicaar down (502 from a proxy): a few lookups, then it stops; no track is taken for one without lyrics
        var down = true;
        fake.Handler = (q, _) => down && q.RequestUri!.AbsolutePath.EndsWith("/lyrics", StringComparison.Ordinal)
            ? new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadGateway)
            : null;
        var r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Null(r.Error);
        Assert.Equal(0, r.Lyrics);
        Assert.Equal(LibrarySync.MaxLyricFailures, fake.Requests.Count(q => q.EndsWith("/lyrics", StringComparison.Ordinal)));

        // back up: the next sync writes them all
        down = false;
        r = await sync.RunAsync(null, CancellationToken.None);
        Assert.Equal(ids.Count, r.Lyrics);
        Assert.Equal(ids.Count, Directory.EnumerateFiles(Path.Combine(Lib, "Artist One", "Album First"), "*.txt").Count());
    }

    [Fact]
    public async Task Discovered_tracks_get_their_lyrics_in_the_background()
    {
        using var sync = NewSync(out var fake);
        fake.Config.LyricFilesEnabled = true;
        fake.On("/api/tracks/youtube/zzz/lyrics", """{"synced":[{"timeMs":0,"text":"hello"}]}""");
        var track = new Item { Type = "track", Source = "youtube", Id = "zzz", Title = "Found", Artists = [new Ref { Name = "Someone" }] };

        var write = await sync.WriteDiscoveredAsync([LibrarySync.FromTrack(track)], new Dictionary<string, string>(), DateTimeOffset.UtcNow, CancellationToken.None);
        await sync.PendingLyrics;

        var strm = write.Tracks["youtube:zzz"];
        Assert.Equal("[00:00.00]hello\n", File.ReadAllText(Path.ChangeExtension(strm, ".lrc")));
        Assert.Equal(Path.ChangeExtension(strm, ".lrc"), LibrarySync.LyricFileOf(strm));
    }

    [Fact]
    public async Task A_top_song_gets_its_number_when_its_album_comes_in()
    {
        using var sync = NewSync(out _);
        var track = new Item { Type = "track", Source = "youtube", Id = "top", Title = "Hit", Artists = [new Ref { Name = "Singer" }] };

        // first on its own (a top song): no number
        var first = await sync.WriteDiscoveredAsync([new PlannedTrack(track, "The Album", ["Singer"], null, 0, null, null)], new Dictionary<string, string>(), DateTimeOffset.UtcNow, CancellationToken.None);
        var strm = first.Tracks["youtube:top"];
        var sidecar = Path.ChangeExtension(strm, null) + ".musicaar.json";
        Assert.Null(JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllText(sidecar), WebJson)!.TrackNumber);

        // then with its album: same file, now numbered, and its folder is indexed again
        var album = await sync.WriteDiscoveredAsync([new PlannedTrack(track, "The Album", ["Singer"], 7, 12, 2025, null)], new Dictionary<string, string>(), DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(strm, album.Tracks["youtube:top"]);
        Assert.Equal(7, JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllText(sidecar), WebJson)!.TrackNumber);
        Assert.Contains(Path.GetDirectoryName(strm)!, album.ChangedDirs);

        // another album with the same song does not move it
        await sync.WriteDiscoveredAsync([new PlannedTrack(track, "Greatest Hits", ["Singer"], 1, 20, 2026, null)], new Dictionary<string, string>(), DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(7, JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllText(sidecar), WebJson)!.TrackNumber);
    }

    [Fact]
    public void A_tracks_lyric_file_is_its_lyric_stream()
    {
        Directory.CreateDirectory(_dir);
        var strm = Path.Combine(_dir, "01 - Song.strm");
        File.WriteAllText(strm, FakeMusicaar.BaseUrl + "/api/stream/youtube/q1");
        var item = new Audio { Id = Guid.NewGuid(), Path = strm, ShortcutPath = FakeMusicaar.BaseUrl + "/api/stream/youtube/q1" };
        var audio = new MediaStream { Type = MediaStreamType.Audio, Index = 0 };

        // no lyric file: nothing added
        Assert.Same(audio, Assert.Single(MusicaarMediaSourceManager.WithLyricFile(item, null, [audio])));

        File.WriteAllText(Path.ChangeExtension(strm, ".lrc"), "[00:00.00]hi\n");
        var streams = MusicaarMediaSourceManager.WithLyricFile(item, null, [audio]);
        var lyric = Assert.Single(streams, s => s.Type == MediaStreamType.Lyric);
        Assert.Equal((Path.ChangeExtension(strm, ".lrc"), 1, "lrc", true), (lyric.Path, lyric.Index, lyric.Codec, lyric.IsExternal));

        // asked for lyric streams only, or for other streams
        Assert.Single(MusicaarMediaSourceManager.WithLyricFile(item, new MediaStreamQuery { ItemId = item.Id, Type = MediaStreamType.Lyric }, []));
        Assert.Empty(MusicaarMediaSourceManager.WithLyricFile(item, new MediaStreamQuery { ItemId = item.Id, Type = MediaStreamType.Audio }, []));

        // real audio files are Jellyfin's business
        var mp3 = new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, "real.mp3") };
        Assert.Empty(MusicaarMediaSourceManager.WithLyricFile(mp3, null, []));
    }

    private T Track<T>(T disposable)
        where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private LibrarySync NewSync(out FakeMusicaar fake)
    {
        fake = new FakeMusicaar()
            .On("/api/health", """{"status":"ok"}""")
            .On("/api/albums/MPRE1", """
                {"album": {"type": "album", "id": "MPRE1", "title": "Album First", "artists": [{"name": "Artist One"}]},
                 "tracks": [
                   {"type": "track", "source": "youtube", "id": "aaa", "title": "Song A", "artists": [{"name": "Artist One"}]},
                   {"type": "track", "source": "youtube", "id": "ddd", "title": "Song D", "artists": [{"name": "Artist One"}]},
                   {"type": "track", "source": "youtube", "id": "eee", "title": "Song E", "artists": [{"name": "Artist One"}]}
                 ]}
                """);
        fake.Config.LibrarySyncEnabled = true;
        fake.Config.HomePlaylistsEnabled = false;
        fake.Config.LyricFilesEnabled = false;
        fake.Config.LibraryPath = Lib;
        fake.Config.SyncedCollections = ["MPRE1"];
        return new LibrarySync(fake.Client(), new BackupStore(() => Data), NullLogger<LibrarySync>.Instance) { LyricPause = TimeSpan.Zero };
    }
}
