using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Lyrics;
using Jellyfin.Plugin.Musicaar.MediaSources;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Lyrics;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Musicaar.Tests;

/// <summary>What Jellify and Finamp need: AAC streams they direct play, file/download/lyrics endpoints, lyrics.</summary>
public sealed class ClientAppTests : IDisposable
{
    private static readonly StreamDetails Aac = new() { Ext = "m4a", MimeType = "audio/mp4", Codec = "mp4a.40.2", Bitrate = 129.5, SampleRate = 44100, Channels = 2, Filesize = 5_736_965 };
    private static readonly StreamDetails Opus = new() { Ext = "webm", MimeType = "audio/webm", Codec = "opus", Bitrate = 130, SampleRate = 48000, Channels = 2 };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "musicaar-apps-" + Guid.NewGuid().ToString("N"));

    public ClientAppTests()
    {
        Directory.CreateDirectory(_dir);
        MusicaarMediaSource.ClearCache();
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Aac_is_asked_for_by_default_in_the_stream_and_the_details()
    {
        var fake = new FakeMusicaar();
        var client = fake.Client();
        Assert.Equal(FakeMusicaar.BaseUrl + "/api/stream/youtube/abc?mode=audio&quality=high&codec=aac", client.PlaybackUri("youtube", "abc")!.AbsoluteUri);
        // the .strm URL stays the same whatever the option, so toggling it rewrites no file
        Assert.Equal(FakeMusicaar.BaseUrl + "/api/stream/youtube/abc?mode=audio&quality=high", client.StreamUri("youtube", "abc")!.AbsoluteUri);
        await client.StreamDetailsAsync("youtube", "abc", CancellationToken.None);
        Assert.Contains("/api/stream/youtube/abc/details?quality=high&codec=aac", fake.Requests);

        fake.Config.PreferAac = false;
        Assert.Equal(client.StreamUri("youtube", "abc"), client.PlaybackUri("youtube", "abc"));
        await client.StreamDetailsAsync("youtube", "abc", CancellationToken.None);
        Assert.Contains("/api/stream/youtube/abc/details?quality=high", fake.Requests);

        fake.Config.Quality = string.Empty;
        fake.Config.PreferAac = true;
        await client.StreamDetailsAsync("youtube", "abc", CancellationToken.None);
        Assert.Contains("/api/stream/youtube/abc/details?codec=aac", fake.Requests);
    }

    [Fact]
    public void Aac_source_is_an_m4a_with_an_aac_stream()
    {
        var s = MusicaarMediaSource.Create(new FakeMusicaar().Client(), "youtube", "abc", Aac, null)!;
        Assert.EndsWith("&codec=aac", s.Path, StringComparison.Ordinal);
        Assert.Equal("m4a", s.Container);
        Assert.Equal("aac", Assert.Single(s.MediaStreams).Codec);
        // no duration known: estimated from size and bitrate (~354 s), so HLS lists segments
        Assert.InRange(TimeSpan.FromTicks(s.RunTimeTicks!.Value).TotalSeconds, 350, 360);
    }

    [Theory]
    [InlineData(5_000_000L, 125.0, 320.0)]
    [InlineData(null, 125.0, null)]
    [InlineData(5_000_000L, null, null)]
    public void Duration_is_estimated_only_from_a_size_and_a_bitrate(long? size, double? kbps, double? seconds)
    {
        var ticks = MusicaarMediaSource.EstimateRunTimeTicks(new StreamDetails { Filesize = size, Bitrate = kbps });
        Assert.Equal(seconds, ticks is null ? null : Math.Round(TimeSpan.FromTicks(ticks.Value).TotalSeconds));
    }

    [Theory]
    [InlineData("android", true)]
    [InlineData("ios", true)]
    public void Jellify_direct_plays_the_aac_source(string platform, bool directPlay)
    {
        var info = Optimal(MusicaarMediaSource.Create(new FakeMusicaar().Client(), "youtube", "abc", Aac, 3_550_000_000)!, JellifyProfile(platform));
        Assert.Equal(directPlay ? PlayMethod.DirectPlay : PlayMethod.Transcode, info.PlayMethod);
    }

    [Fact]
    public void Jellify_android_transcodes_opus_in_webm_over_hls()
    {
        var info = Optimal(MusicaarMediaSource.Create(new FakeMusicaar().Client(), "youtube", "abc", Opus, 3_550_000_000)!, JellifyProfile("android"));
        Assert.Equal(PlayMethod.Transcode, info.PlayMethod);
        Assert.Equal(MediaStreamProtocol.hls, info.SubProtocol);
    }

    [Theory]
    [InlineData("Daft Punk", "Get Lucky", "Daft Punk - Get Lucky")]
    [InlineData("AC/DC", "Back In Black", "AC DC - Back In Black")]
    [InlineData(null, "What? \"Is\" <this>*", "What Is this")]
    [InlineData("  ", "...", "track")]
    [InlineData("A", "x\ty\n z", "A - x y z")]
    public void Download_names_are_portable(string? artist, string title, string expected)
        => Assert.Equal(expected, MusicaarStreamResult.SafeFileName(artist, title));

    [Theory]
    [InlineData("Library", "GetFile", "GET", "File")]
    [InlineData("Library", "GetDownload", "GET", "Download")]
    [InlineData("Lyrics", "GetLyrics", "GET", "Lyrics")]
    [InlineData("Lyrics", "UploadLyrics", "POST", "None")]
    [InlineData("Library", "GetFile", "DELETE", "None")]
    [InlineData("Items", "GetItems", "GET", "None")]
    public void Filter_handles_only_the_file_download_and_lyrics_actions(string controller, string action, string method, string expected)
        => Assert.Equal(expected, MusicaarItemFileFilter.Classify(new ControllerActionDescriptor { ControllerName = controller, ActionName = action }, method).ToString());

    [Fact]
    public async Task Items_file_of_a_musicaar_track_streams_inline_for_finamp()
    {
        var item = Track();
        var (result, nextCalled) = await RunFilter("Library", "GetFile", item, new FakeMusicaar(), new PhysicalFileResult(item.Path, "application/octet-stream"));
        Assert.True(nextCalled);
        var stream = Assert.IsType<MusicaarStreamResult>(result);
        Assert.Null(stream.DownloadName);
    }

    [Fact]
    public async Task Items_download_streams_an_attachment_named_after_the_track()
    {
        var item = Track();
        var (result, _) = await RunFilter("Library", "GetDownload", item, new FakeMusicaar(), new PhysicalFileResult(item.Path, "application/octet-stream"));
        Assert.Equal("Queen - Bohemian Rhapsody", Assert.IsType<MusicaarStreamResult>(result).DownloadName);
    }

    [Fact]
    public async Task Items_download_is_refused_when_musicaar_turned_downloads_off_but_file_still_plays()
    {
        var fake = new FakeMusicaar().On("/api/features", "{\"features\":[{\"id\":\"track.download\",\"enabled\":false}]}");
        var item = Track();
        var (result, nextCalled) = await RunFilter("Library", "GetDownload", item, fake, new PhysicalFileResult(item.Path, "text/plain"));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result).StatusCode);

        (result, nextCalled) = await RunFilter("Library", "GetFile", item, fake, new PhysicalFileResult(item.Path, "text/plain"));
        Assert.True(nextCalled);
        Assert.IsType<MusicaarStreamResult>(result);
    }

    [Fact]
    public async Task Other_items_and_failed_actions_are_untouched()
    {
        var real = new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, "real.mp3"), Name = "x" };
        var file = new PhysicalFileResult(real.Path, "audio/mpeg");
        var (result, _) = await RunFilter("Library", "GetFile", real, new FakeMusicaar(), file);
        Assert.Same(file, result);

        // no access for this user (the action answered 404): nothing is streamed
        var notFound = new NotFoundResult();
        (result, _) = await RunFilter("Library", "GetFile", Track(), new FakeMusicaar(), notFound);
        Assert.Same(notFound, result);
    }

    [Fact]
    public async Task Lyrics_endpoint_falls_back_to_musicaar_when_jellyfin_has_none()
    {
        var fake = new FakeMusicaar().On("/api/tracks/youtube/BSTsnWoslP4/lyrics", "{\"synced\":[{\"timeMs\":7330,\"text\":\"Caught in a landslide\"},{\"timeMs\":280,\"text\":\"Is this the real life?\"}],\"plain\":\"x\",\"source\":\"lrclib\"}");
        var (result, _) = await RunFilter("Lyrics", "GetLyrics", Track(), fake, new NotFoundResult());
        var dto = Assert.IsType<LyricDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.True(dto.Metadata.IsSynced);
        Assert.Equal("Bohemian Rhapsody", dto.Metadata.Title);
        Assert.Equal(["Is this the real life?", "Caught in a landslide"], dto.Lyrics.Select(l => l.Text));
        Assert.Equal([TimeSpan.FromMilliseconds(280).Ticks, TimeSpan.FromMilliseconds(7330).Ticks], dto.Lyrics.Select(l => l.Start!.Value));

        // player.lyrics off on Musicaar (403): Jellyfin's 404 stays
        var off = new FakeMusicaar().On("/api/tracks/youtube/BSTsnWoslP4/lyrics", "{}", HttpStatusCode.Forbidden);
        (result, _) = await RunFilter("Lyrics", "GetLyrics", Track(), off, new NotFoundResult());
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public void Lyrics_become_lrc_when_synced_and_txt_when_plain()
    {
        var synced = MusicaarLyrics.ToFile(new LyricsResponse { Synced = [new() { TimeMs = 61_230, Text = "b" }, new() { TimeMs = 280, Text = "a\nx" }], Plain = "p" });
        Assert.Equal(("lrc", "[00:00.28]a x\n[01:01.23]b\n"), synced);

        Assert.Equal(("txt", "one\ntwo"), MusicaarLyrics.ToFile(new LyricsResponse { Plain = " one\r\ntwo \n" }));
        Assert.Null(MusicaarLyrics.ToFile(new LyricsResponse { Synced = [], Plain = " " }));
        Assert.Null(MusicaarLyrics.ToFile(null));

        var plain = MusicaarLyrics.ToDto(new LyricsResponse { Plain = "one\ntwo" }, new LyricMetadata())!;
        Assert.False(plain.Metadata.IsSynced);
        Assert.All(plain.Lyrics, l => Assert.Null(l.Start));
    }

    [Fact]
    public async Task Lyric_provider_finds_the_track_of_a_strm_and_serves_lrc()
    {
        var fake = new FakeMusicaar().On("/api/tracks/youtube/q_1/lyrics", "{\"synced\":[{\"timeMs\":1000,\"text\":\"hi\"}],\"source\":\"lrclib\"}");
        var provider = new MusicaarLyricProvider(fake.Client(), NullLogger<MusicaarLyricProvider>.Instance);
        var strm = Path.Combine(_dir, "song.strm");
        await File.WriteAllTextAsync(strm, "http://h/api/stream/youtube/q_1?mode=audio\n");

        var found = Assert.Single(await provider.SearchAsync(new LyricSearchRequest { MediaPath = strm, SongName = "Song", Duration = 5 }, CancellationToken.None));
        Assert.Equal("youtube:q_1", found.Id);
        Assert.Equal("lrc", found.Lyrics.Format);
        Assert.True(found.Metadata.IsSynced);
        Assert.Equal("[00:01.00]hi\n", await new StreamReader(found.Lyrics.Stream).ReadToEndAsync());

        // LyricManager strips its "{hash}_" prefix (only up to the first underscore) and asks again by id
        var again = await provider.GetLyricsAsync("youtube:q_1", CancellationToken.None);
        Assert.Equal("lrc", again!.Format);

        Assert.Empty(await provider.SearchAsync(new LyricSearchRequest { MediaPath = Path.Combine(_dir, "real.flac") }, CancellationToken.None));
        Assert.Null(await provider.GetLyricsAsync("nonsense", CancellationToken.None));
    }

    [Fact]
    public async Task Stream_result_proxies_range_status_and_headers()
    {
        var upstream = new BytesHandler(req =>
        {
            Assert.Equal("bytes=0-3", req.Headers.GetValues("Range").Single());
            Assert.StartsWith("Jellyfin-Musicaar/", req.Headers.UserAgent.ToString(), StringComparison.Ordinal);
            Assert.EndsWith("&codec=aac", req.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            var res = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1, 2, 3, 4]) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            res.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 100);
            res.Headers.AcceptRanges.Add("bytes");
            return res;
        });
        var client = new MusicaarClient(upstream, NullLogger<MusicaarClient>.Instance, () => new Configuration.PluginConfiguration { ServerUrl = FakeMusicaar.BaseUrl });
        var http = new DefaultHttpContext();
        http.Request.Headers.Range = "bytes=0-3";
        var body = new MemoryStream();
        http.Response.Body = body;

        await new MusicaarStreamResult(client, "youtube", "abc", "Queen - Song", NullLogger.Instance).ExecuteResultAsync(new ActionContext { HttpContext = http });

        Assert.Equal(206, http.Response.StatusCode);
        Assert.Equal("audio/mp4", http.Response.ContentType);
        Assert.Equal("bytes 0-3/100", http.Response.Headers.ContentRange.ToString());
        Assert.Equal("bytes", http.Response.Headers.AcceptRanges.ToString());
        Assert.Equal(4, http.Response.ContentLength);
        Assert.Contains("attachment", http.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);
        Assert.Contains("Queen - Song.m4a", http.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);
        Assert.Equal([1, 2, 3, 4], body.ToArray());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 403)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, 416)]
    [InlineData(HttpStatusCode.BadGateway, 502)]
    [InlineData(HttpStatusCode.InternalServerError, 502)]
    public void Musicaar_errors_map_to_client_statuses(HttpStatusCode upstream, int expected)
        => Assert.Equal(expected, MusicaarStreamResult.MapErrorStatus(upstream));

    [Fact]
    public async Task Disabled_features_are_cached()
    {
        var fake = new FakeMusicaar().On("/api/features", "{\"features\":[{\"id\":\"track.download\",\"enabled\":false}]}");
        var client = fake.Client();
        Assert.True(await client.IsFeatureDisabledAsync("track.download", CancellationToken.None));
        Assert.False(await client.IsFeatureDisabledAsync("player.lyrics", CancellationToken.None));
        Assert.Single(fake.Requests, r => r == "/api/features");
    }

    internal static StreamInfo Optimal(MediaSourceInfo source, DeviceProfile profile)
        => new StreamBuilder(new AllEncoders(), NullLogger.Instance).GetOptimalAudioStream(new MediaOptions
        {
            ItemId = Guid.NewGuid(),
            MediaSources = [source],
            Profile = profile,
            Context = EncodingContext.Streaming,
            MaxBitrate = 320_000,
        })!;

    /// <summary>Jellify's player profiles at "high" quality (src/utils/audio/device-profiles.ts).</summary>
    internal static DeviceProfile JellifyProfile(string platform) => platform == "android"
        ? new DeviceProfile
        {
            MaxStreamingBitrate = 320_000,
            MaxStaticBitrate = 320_000,
            MusicStreamingTranscodingBitrate = 320_000,
            DirectPlayProfiles =
            [
                new() { Container = "mp3", Type = DlnaProfileType.Audio },
                new() { Container = "ogg", Type = DlnaProfileType.Audio },
                new() { Container = "m4a", AudioCodec = "aac", Type = DlnaProfileType.Audio },
                new() { Container = "mp4", AudioCodec = "aac", Type = DlnaProfileType.Audio },
                new() { Container = "aac", Type = DlnaProfileType.Audio },
            ],
            TranscodingProfiles =
            [
                new() { AudioCodec = "aac", Container = "ts", Context = EncodingContext.Streaming, MaxAudioChannels = "6", MinSegments = 1, Protocol = MediaStreamProtocol.hls, Type = DlnaProfileType.Audio },
            ],
        }
        : new DeviceProfile
        {
            MaxStreamingBitrate = 320_000,
            MaxStaticBitrate = 320_000,
            MusicStreamingTranscodingBitrate = 320_000,
            DirectPlayProfiles =
            [
                new() { Container = "aac", Type = DlnaProfileType.Audio },
                new() { Container = "m4a", AudioCodec = "aac", Type = DlnaProfileType.Audio },
                new() { Container = "m4b", AudioCodec = "aac", Type = DlnaProfileType.Audio },
                new() { Container = "mp3", Type = DlnaProfileType.Audio },
            ],
            TranscodingProfiles =
            [
                new() { AudioCodec = "aac", Container = "aac", Context = EncodingContext.Streaming, MaxAudioChannels = "6", Protocol = MediaStreamProtocol.http, Type = DlnaProfileType.Audio },
            ],
        };

    private Audio Track()
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".strm");
        File.WriteAllText(path, "http://h/api/stream/youtube/BSTsnWoslP4?mode=audio\n");
        return new Audio { Id = Guid.NewGuid(), Path = path, Name = "Bohemian Rhapsody", Artists = ["Queen"], Album = "A Night At The Opera" };
    }

    private static async Task<(IActionResult? Result, bool NextCalled)> RunFilter(string controller, string action, BaseItem item, FakeMusicaar fake, IActionResult actionResult, string app = "Finamp")
    {
        var library = DispatchProxy.Create<ILibraryManager, OneItemLibrary>();
        ((OneItemLibrary)(object)library).Item = item;
        var filter = new MusicaarItemFileFilter(library, fake.Client(), NullLogger<MusicaarItemFileFilter>.Instance, () => "ffmpeg");

        var claims = new ClaimsIdentity([new Claim("Jellyfin-UserId", Guid.NewGuid().ToString()), new Claim("Jellyfin-Client", app)]);
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(claims) };
        http.Request.Method = "GET";
        var actionContext = new ActionContext(http, new RouteData(), new ControllerActionDescriptor { ControllerName = controller, ActionName = action });
        var executing = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?> { ["itemId"] = item.Id }, new object());
        var nextCalled = false;
        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(executing, () =>
        {
            nextCalled = true;
            executed = new ActionExecutedContext(actionContext, [], new object()) { Result = actionResult };
            return Task.FromResult(executed);
        });

        return (nextCalled ? executed!.Result : executing.Result, nextCalled);
    }

    [Fact]
    public async Task Manet_gets_plain_aac_it_can_play_as_it_arrives()
    {
        // Manet plays a fragmented MP4 (YouTube's m4a) only once it is whole: it gets ADTS, rewrapped by ffmpeg
        var item = Track();
        var (result, _) = await RunFilter("Library", "GetFile", item, new FakeMusicaar(), new PhysicalFileResult(item.Path, "application/octet-stream"), app: "Manet");
        Assert.IsType<MusicaarAdtsResult>(result);

        // downloads (attachment) and other apps keep the original stream
        (result, _) = await RunFilter("Library", "GetDownload", item, new FakeMusicaar(), new PhysicalFileResult(item.Path, "application/octet-stream"), app: "Manet");
        Assert.IsType<MusicaarStreamResult>(result);
        Assert.True(MusicaarAdtsResult.IsFor("Manet iOS"));
        Assert.False(MusicaarAdtsResult.IsFor("Finamp"));
        Assert.False(MusicaarAdtsResult.IsFor(null));

        var input = new Uri("http://m/api/stream/youtube/x?codec=aac");
        var copy = MusicaarAdtsResult.Arguments(input, copy: true);
        Assert.Equal(["-c:a", "copy", "-f", "adts", "pipe:1"], copy.TakeLast(5));
        Assert.Contains(input.AbsoluteUri, copy);
        Assert.Equal(["-c:a", "aac", "-b:a", "256k", "-f", "adts", "pipe:1"], MusicaarAdtsResult.Arguments(input, copy: false).TakeLast(7));
    }

    /// <summary>An ILibraryManager that knows one item (GetItemById overloads); everything else throws.</summary>
    public class OneItemLibrary : DispatchProxy
    {
        public BaseItem? Item { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "GetItemById" && args?[0] is Guid id)
            {
                return Item is not null && Item.Id == id ? Item : null;
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private sealed class AllEncoders : ITranscoderSupport
    {
        public bool CanEncodeToAudioCodec(string codec) => true;

        public bool CanEncodeToSubtitleCodec(string codec) => true;

        public bool CanExtractSubtitles(string codec) => true;
    }

    private sealed class BytesHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(answer(request));
    }
}
