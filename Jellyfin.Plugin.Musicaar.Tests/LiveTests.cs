using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Accounts;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Channels;
using Jellyfin.Plugin.Musicaar.Configuration;
using Jellyfin.Plugin.Musicaar.Library;
using Jellyfin.Plugin.Musicaar.MediaSources;
using MediaBrowser.Controller.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Musicaar.Tests;

/// <summary>
/// End-to-end checks against a real Musicaar server: they run only when MUSICAAR_LIVE_URL is set
/// (e.g. MUSICAAR_LIVE_URL=http://localhost:8010 dotnet test).
/// </summary>
public class LiveTests
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("MUSICAAR_LIVE_URL");

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(60) };
    }

    private static MusicaarClient Client(PluginConfiguration config) => new(new Factory(), NullLogger<MusicaarClient>.Instance, () => config);

    [Fact]
    public async Task Channel_browses_and_plays_from_a_real_server()
    {
        if (Url is null)
        {
            return;
        }

        var config = new PluginConfiguration { ServerUrl = Url, SavedSearches = ["daft punk"] };
        var client = Client(config);
        var channel = new MusicaarChannel(client, NullLogger<MusicaarChannel>.Instance);
        var ct = CancellationToken.None;

        var root = await channel.GetChannelItems(new InternalChannelItemQuery { FolderId = string.Empty }, ct);
        Assert.Contains(root.Items, i => i.Name == "Home");

        // search folder → songs → a track with a playable source
        var searches = root.Items.First(i => i.Name == "Searches");
        var search = (await channel.GetChannelItems(new InternalChannelItemQuery { FolderId = searches.Id }, ct)).Items.First();
        var subfolders = (await channel.GetChannelItems(new InternalChannelItemQuery { FolderId = search.Id }, ct)).Items;
        var songs = (await channel.GetChannelItems(new InternalChannelItemQuery { FolderId = subfolders.First().Id }, ct)).Items;
        Assert.NotEmpty(songs);
        var track = songs.First();
        Assert.True(track.RunTimeTicks > 0);
        Assert.False(string.IsNullOrEmpty(track.ImageUrl));

        var sources = (await channel.GetChannelItemMediaInfo(track.Id, ct)).ToList();
        var src = Assert.Single(sources);
        Assert.NotNull(src.Container);
        Assert.StartsWith(Url, src.Path, StringComparison.Ordinal);

        // the stream answers with audio for a ranged request, as Jellyfin's proxy asks
        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, src.Path);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.Equal(System.Net.HttpStatusCode.PartialContent, res.StatusCode);
        Assert.StartsWith("audio/", res.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Aac_stream_and_lyrics_of_a_real_song_suit_jellify_and_finamp()
    {
        if (Url is null)
        {
            return;
        }

        MusicaarMediaSource.ClearCache();
        var client = Client(new PluginConfiguration { ServerUrl = Url });
        var ct = CancellationToken.None;
        var song = (await client.SearchAsync("queen bohemian rhapsody", "songs", 5, ct)).First(i => i.Type == "track");

        // PreferAac (default): details and the source say m4a/aac, which Jellify direct plays
        var details = await client.StreamDetailsAsync(song.Source!, song.Id, ct);
        Assert.Equal("m4a", details!.Ext);
        Assert.StartsWith("mp4a", details.Codec, StringComparison.Ordinal);
        var source = MusicaarMediaSource.Create(client, song.Source!, song.Id, details, null)!;
        Assert.Equal("m4a", source.Container);
        Assert.Equal("aac", source.MediaStreams[0].Codec);
        Assert.True(source.RunTimeTicks > 0);
        Assert.Equal(MediaBrowser.Model.Session.PlayMethod.DirectPlay, ClientAppTests.Optimal(source, ClientAppTests.JellifyProfile("android")).PlayMethod);
        Assert.Equal(MediaBrowser.Model.Session.PlayMethod.DirectPlay, ClientAppTests.Optimal(source, ClientAppTests.JellifyProfile("ios")).PlayMethod);

        // what /Items/{id}/File and /Items/{id}/Download send: audio/mp4 bytes, ranged
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.Range = "bytes=0-1023";
        using var body = new MemoryStream();
        http.Response.Body = body;
        await new MusicaarStreamResult(client, song.Source!, song.Id, "Queen - Bohemian Rhapsody", NullLogger.Instance)
            .ExecuteResultAsync(new Microsoft.AspNetCore.Mvc.ActionContext { HttpContext = http });
        Assert.Equal(206, http.Response.StatusCode);
        Assert.Equal("audio/mp4", http.Response.ContentType);
        Assert.Equal(1024, body.Length);
        Assert.Contains("Queen - Bohemian Rhapsody.m4a", http.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);

        // Manet: plain AAC (ADTS) rewrapped by ffmpeg, the whole song (when an ffmpeg is given, e.g. Jellyfin's)
        if (Environment.GetEnvironmentVariable("MUSICAAR_FFMPEG") is { Length: > 0 } ffmpeg)
        {
            var adtsHttp = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            using var adts = new MemoryStream();
            adtsHttp.Response.Body = adts;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await new MusicaarAdtsResult(client, ffmpeg, song.Source!, song.Id, NullLogger.Instance)
                .ExecuteResultAsync(new Microsoft.AspNetCore.Mvc.ActionContext { HttpContext = adtsHttp });
            Assert.Equal((200, "audio/aac"), (adtsHttp.Response.StatusCode, adtsHttp.Response.ContentType));
            var bytes = adts.ToArray();
            Assert.Equal(0xFF, bytes[0]); // ADTS sync word: 0xFFF
            Assert.Equal(0xF0, bytes[1] & 0xF0);
            Assert.True(bytes.Length > 2_000_000, bytes.Length + " bytes in " + watch.Elapsed);
        }

        // lyrics: synced, as an LRC file for Jellyfin and as lines for /Audio/{id}/Lyrics
        var lyrics = await client.LyricsAsync(song.Source!, song.Id, ct);
        var file = Lyrics.MusicaarLyrics.ToFile(lyrics);
        Assert.Equal("lrc", file!.Value.Format);
        Assert.StartsWith("[00:", file.Value.Text, StringComparison.Ordinal);
        var dto = Lyrics.MusicaarLyrics.ToDto(lyrics, new MediaBrowser.Model.Lyrics.LyricMetadata())!;
        Assert.True(dto.Metadata.IsSynced);
        Assert.True(dto.Lyrics.Count > 10);
        Assert.False(await client.IsFeatureDisabledAsync("track.download", ct));
    }

    [Fact]
    public async Task Library_sync_writes_a_real_album()
    {
        if (Url is null)
        {
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "musicaar-live-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new PluginConfiguration { ServerUrl = Url, LibrarySyncEnabled = true, HomePlaylistsEnabled = false, LyricFilesEnabled = false, LibraryPath = Path.Combine(dir, "lib") };
            var client = Client(config);
            var album = (await client.SearchAsync("random access memories daft punk", "albums", 5, CancellationToken.None)).First(i => i.Type == "album");
            config.SyncedCollections = [album.Id];

            var store = new BackupStore(() => Path.Combine(dir, "data"));
            using var sync = new LibrarySync(client, store, NullLogger<LibrarySync>.Instance);
            var result = await sync.RunAsync(null, CancellationToken.None);
            Assert.Null(result.Error);
            Assert.True(result.Tracks >= 10, $"tracks: {result.Tracks}");

            var strm = Directory.GetFiles(config.LibraryPath, "*.strm", SearchOption.AllDirectories);
            Assert.Equal(result.Tracks, strm.Length);
            Assert.All(strm, f => Assert.True(MusicaarIds.TryParseStreamUrl(File.ReadAllText(f), out _, out _)));
            Assert.NotEmpty(Directory.GetFiles(config.LibraryPath, "folder.jpg", SearchOption.AllDirectories));
            Console.WriteLine(string.Join('\n', strm.Select(f => Path.GetRelativePath(config.LibraryPath, f))));
        }
        finally
        {
            MusicaarMediaSource.ClearCache();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public async Task Playlists_sync_both_ways_with_a_real_account()
    {
        if (Url is null)
        {
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "musicaar-live-" + Guid.NewGuid().ToString("N"));
        var config = new PluginConfiguration { ServerUrl = Url, LibraryPath = Path.Combine(dir, "lib") };
        var client = Client(config);
        var ct = CancellationToken.None;
        var auth = await client.SignInAsync("jf-live-" + Guid.NewGuid().ToString("N")[..12], "password-" + Guid.NewGuid().ToString("N"), create: true, ct);
        try
        {
            var songs = (await client.SearchAsync("daft punk get lucky", "songs", 5, ct)).Where(i => i.Type == "track").ToList();
            Assert.True(songs.Count >= 2);
            var (first, second) = (songs[0], songs[1]);

            var user = Guid.NewGuid();
            var jf = new FakeJellyfin();
            jf.Users.Add(user);
            var road = jf.AddPlaylist(user, "Road", jf.AddItem(MusicaarIds.ProviderValue(first.Source!, first.Id)), jf.AddItem(null));
            var links = new AccountLinks(() => Path.Combine(dir, "data"));
            links.Set(new AccountLink { JellyfinUserId = user, MusicaarUsername = auth.User.Username, Token = auth.Token });
            using var library = new LibrarySync(client, new BackupStore(() => Path.Combine(dir, "data")), NullLogger<LibrarySync>.Instance);
            var sync = new PlaylistSync(client, library, new FakeAccountIndexer(jf), jf, links, NullLogger<PlaylistSync>.Instance);

            // Jellyfin → Musicaar
            var status = await sync.SyncUserAsync(user, ct);
            Assert.Null(status!.Error);
            Assert.Equal(1, status.Pushed);
            var stored = (await client.PlaylistChangesAsync(auth.Token, 0, ct)).Playlists.Single();
            Assert.Equal(("jf-" + road.ToString("N"), "Road"), (stored.Id, stored.Name));
            Assert.Equal(first.Id, Assert.Single(stored.Tracks).Id);

            // Musicaar → Jellyfin: a playlist made in the app, with a track Jellyfin does not have yet
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var put = await client.PutPlaylistAsync(auth.Token, "app-1", new PlaylistWrite { Name = "From the app", Tracks = [second, first], CreatedAt = now, UpdatedAt = now }, ct);
            Assert.False(put.Conflict);
            status = await sync.SyncUserAsync(user, ct);
            Assert.Null(status!.Error);
            Assert.Equal(1, status.Pulled);
            var fromApp = jf.Named("From the app");
            Assert.Equal([MusicaarIds.ProviderValue(second.Source!, second.Id), MusicaarIds.ProviderValue(first.Source!, first.Id)], jf.Keys(fromApp));
            Assert.NotEmpty(Directory.GetFiles(config.LibraryPath, "*.strm", SearchOption.AllDirectories));

            // deleted in Jellyfin → deleted in Musicaar
            jf.Playlists.Remove(road);
            await sync.SyncUserAsync(user, ct);
            var changes = await client.PlaylistChangesAsync(auth.Token, 0, ct);
            Assert.Equal(["app-1"], changes.Playlists.Select(p => p.Id));
            Assert.Contains(changes.Deleted, t => t.Id == stored.Id);
        }
        finally
        {
            await client.SignOutAsync(auth.Token, ct);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
