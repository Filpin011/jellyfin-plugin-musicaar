using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.MediaSources;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Musicaar.Tests;

public sealed class MediaSourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "musicaar-tests-" + Guid.NewGuid().ToString("N"));

    public MediaSourceTests()
    {
        Directory.CreateDirectory(_dir);
        MusicaarMediaSource.ClearCache();
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Webm_opus_details_make_a_direct_playable_proxied_source()
    {
        var fake = new FakeMusicaar();
        var details = new StreamDetails { Ext = "webm", MimeType = "audio/webm", Codec = "opus", Bitrate = 130.5, SampleRate = 48000, Channels = 2, Filesize = 4_000_000 };
        var s = MusicaarMediaSource.Create(fake.Client(), "youtube", "abc", details, 123)!;

        Assert.Equal(FakeMusicaar.BaseUrl + "/api/stream/youtube/abc?mode=audio&quality=high&codec=aac", s.Path);
        Assert.Equal(MediaProtocol.Http, s.Protocol);
        Assert.True(s.SupportsDirectPlay);
        Assert.True(s.SupportsDirectStream);
        Assert.True(s.SupportsTranscoding);
        Assert.False(s.SupportsProbing);
        Assert.False(s.RequiresOpening);
        Assert.False(s.IsRemote); // the universal endpoint would otherwise redirect clients to Musicaar
        Assert.NotEmpty(s.RequiredHttpHeaders); // jellyfin-web then never plays Path itself
        Assert.Equal("webm", s.Container);
        Assert.Equal(130500, s.Bitrate);
        Assert.Equal(4_000_000, s.Size);
        Assert.Equal(123, s.RunTimeTicks);
        var audio = Assert.Single(s.MediaStreams);
        Assert.Equal(MediaStreamType.Audio, audio.Type);
        Assert.Equal("opus", audio.Codec);
        Assert.Equal(48000, audio.SampleRate);
        Assert.Equal(2, audio.Channels);
        Assert.Equal(MusicaarMediaSource.StableId("youtube", "abc", "high"), s.Id);
        Assert.True(Guid.TryParseExact(s.Id, "N", out _));
    }

    [Theory]
    [InlineData("m4a", null, "mp4a.40.2", "m4a", "aac")]
    [InlineData(null, "audio/mp4", "aac", "m4a", "aac")]
    [InlineData("webm", null, null, "webm", "opus")]
    [InlineData("mp3", null, "mp3", "mp3", "mp3")]
    [InlineData("opus", null, "opus", "ogg", "opus")]
    public void Formats_map_to_jellyfin_containers_and_codecs(string? ext, string? mime, string? codec, string container, string jellyfinCodec)
    {
        Assert.Equal(container, MusicaarMediaSource.MapContainer(ext, mime));
        Assert.Equal(jellyfinCodec, MusicaarMediaSource.MapCodec(codec, container));
    }

    [Fact]
    public async Task Unknown_format_still_plays_by_transcoding()
    {
        var fake = new FakeMusicaar().On("/api/stream/youtube/x/details", "{}", System.Net.HttpStatusCode.BadGateway);
        var s = (await MusicaarMediaSource.CreateAsync(fake.Client(), "youtube", "x", null, null, NullLogger.Instance, CancellationToken.None))!;
        Assert.False(s.SupportsDirectPlay);
        Assert.True(s.SupportsTranscoding);
        Assert.Null(s.Container);
        Assert.Equal(MediaStreamType.Audio, Assert.Single(s.MediaStreams).Type);

        // item lists still say what it usually is (Manet cannot read a source without a container): no direct play
        MusicaarMediaSource.AssumeUsualFormat(s, preferAac: true);
        Assert.Equal(("m4a", "aac", false), (s.Container, s.MediaStreams[0].Codec, s.SupportsDirectPlay));
        var opus = (await MusicaarMediaSource.CreateAsync(fake.Client(), "youtube", "x", null, null, NullLogger.Instance, CancellationToken.None))!;
        MusicaarMediaSource.AssumeUsualFormat(opus, preferAac: false);
        Assert.Equal(("webm", "opus"), (opus.Container, opus.MediaStreams[0].Codec));
    }

    [Fact]
    public async Task Details_are_cached_per_track()
    {
        var fake = new FakeMusicaar().On("/api/stream/youtube/c/details", """{"ext":"m4a","codec":"mp4a.40.2"}""");
        await MusicaarMediaSource.CreateAsync(fake.Client(), "youtube", "c", null, null, NullLogger.Instance, CancellationToken.None);
        var s = await MusicaarMediaSource.CreateAsync(fake.Client(), "youtube", "c", null, null, NullLogger.Instance, CancellationToken.None);
        Assert.Equal("m4a", s!.Container);
        Assert.Single(fake.Requests, r => r.StartsWith("/api/stream/youtube/c/details", StringComparison.Ordinal));
    }

    [Fact]
    public void Stable_id_depends_on_track_and_quality()
    {
        Assert.Equal(MusicaarMediaSource.StableId("youtube", "a", "high"), MusicaarMediaSource.StableId("youtube", "a", "high"));
        Assert.NotEqual(MusicaarMediaSource.StableId("youtube", "a", "high"), MusicaarMediaSource.StableId("youtube", "a", "low"));
        Assert.NotEqual(MusicaarMediaSource.StableId("youtube", "a", "high"), MusicaarMediaSource.StableId("youtube", "b", "high"));
    }

    [Fact]
    public void No_server_url_no_source()
    {
        var fake = new FakeMusicaar();
        fake.Config.ServerUrl = string.Empty;
        Assert.Null(MusicaarMediaSource.Create(fake.Client(), "youtube", "a", null, null));
    }

    [Fact]
    public async Task Provider_streams_strm_tracks_through_the_current_server_url()
    {
        var fake = new FakeMusicaar();
        var item = StrmItem("http://old-host:9999/api/stream/youtube/abc?mode=audio&quality=low");

        var sources = (await Provider(fake).GetMediaSources(item, CancellationToken.None)).ToList();

        var s = Assert.Single(sources);
        Assert.Equal(FakeMusicaar.BaseUrl + "/api/stream/youtube/abc?mode=audio&quality=high&codec=aac", s.Path);
        Assert.Equal(item.Id.ToString("N", CultureInfo.InvariantCulture), s.Id); // the item's default source
    }

    [Fact]
    public async Task Provider_ignores_other_items()
    {
        var fake = new FakeMusicaar();
        var provider = Provider(fake);

        Assert.Empty(await provider.GetMediaSources(StrmItem("http://example.com/radio.mp3"), CancellationToken.None));
        Assert.Empty(await provider.GetMediaSources(new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, "real.mp3") }, CancellationToken.None));

        var channelItem = StrmItem("http://h/api/stream/youtube/abc");
        channelItem.ChannelId = Guid.NewGuid();
        Assert.Empty(await provider.GetMediaSources(channelItem, CancellationToken.None));

        await Assert.ThrowsAsync<NotSupportedException>(() => provider.OpenMediaSource("x", [], CancellationToken.None));
    }

    [Fact]
    public void Library_tracks_are_found_by_strm_content_shortcut_or_provider_id()
    {
        var byContent = StrmItem("# written by Musicaar\n\nhttps://music.home/prefix/api/stream/soundcloud/x%2Fy\n");
        Assert.True(MusicaarMediaSourceProvider.TryGetLibraryTrack(byContent, out var s, out var i));
        Assert.Equal(("soundcloud", "x/y"), (s, i));

        var byShortcut = new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, "missing.strm"), ShortcutPath = "http://h/api/stream/youtube/q1" };
        Assert.True(MusicaarMediaSourceProvider.TryGetLibraryTrack(byShortcut, out s, out i));
        Assert.Equal(("youtube", "q1"), (s, i));

        var byProviderId = new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, "missing2.strm") };
        byProviderId.ProviderIds[MusicaarIds.ProviderKey] = "youtube:p1";
        Assert.True(MusicaarMediaSourceProvider.TryGetLibraryTrack(byProviderId, out s, out i));
        Assert.Equal(("youtube", "p1"), (s, i));
    }

    [Fact]
    public async Task Decorator_replaces_the_strm_file_source_with_the_musicaar_stream()
    {
        var fake = new FakeMusicaar();
        var item = StrmItem("http://old/api/stream/youtube/abc");
        var itemId = item.Id.ToString("N", CultureInfo.InvariantCulture);
        var strmSource = new MediaSourceInfo { Id = itemId, Path = item.Path, Protocol = MediaProtocol.File, Container = "strm" };
        var ours = (await Provider(fake).GetMediaSources(item, CancellationToken.None)).Single();
        var other = new MediaSourceInfo { Id = "other", Path = "http://elsewhere/x.mp3", Protocol = MediaProtocol.Http };
        var inner = FakeManager.Create([strmSource], [strmSource, ours, other]);
        var manager = new MusicaarMediaSourceManager(inner, fake.Client(), NullLogger<MusicaarMediaSourceManager>.Instance);

        var playback = await manager.GetPlaybackMediaSources(item, null!, true, false, CancellationToken.None);
        Assert.Equal([ours, other], playback);
        Assert.False(((FakeManager)(object)inner).LastAllowMediaProbe); // no remote probe of every .strm play

        Assert.Same(ours, await manager.GetMediaSource(item, itemId, null!, false, CancellationToken.None));

        var stat = Assert.Single(manager.GetStaticMediaSources(item, false));
        Assert.Equal(itemId, stat.Id);
        Assert.Equal(MediaProtocol.Http, stat.Protocol);
        Assert.Equal(FakeMusicaar.BaseUrl + "/api/stream/youtube/abc?mode=audio&quality=high&codec=aac", stat.Path);
        Assert.Equal("m4a", stat.Container); // nothing cached about it yet: what it usually is (Manet needs a container)
        Assert.False(stat.SupportsDirectPlay);

        // other items are untouched
        var plain = new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, "real.mp3") };
        Assert.Equal([strmSource], manager.GetStaticMediaSources(plain, false));
    }

    [Fact]
    public void Decorate_wraps_the_registered_manager()
    {
        var services = new ServiceCollection();
        var inner = FakeManager.Create([], []);
        services.AddSingleton(inner);
        services.AddSingleton<MusicaarClient>(_ => new FakeMusicaar().Client());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        MusicaarMediaSourceManager.Decorate(services);
        MusicaarMediaSourceManager.Decorate(services); // idempotent

        using var sp = services.BuildServiceProvider();
        var manager = sp.GetRequiredService<IMediaSourceManager>();
        Assert.IsType<MusicaarMediaSourceManager>(manager);
        Assert.Single(services, d => d.ServiceType == typeof(IMediaSourceManager));
        Assert.Equal(MediaProtocol.Rtsp, manager.GetPathProtocol("rtsp://x"));
    }

    private static MusicaarMediaSourceProvider Provider(FakeMusicaar fake) => new(fake.Client(), NullLogger<MusicaarMediaSourceProvider>.Instance);

    private Audio StrmItem(string content)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".strm");
        File.WriteAllText(path, content);
        return new Audio { Id = Guid.NewGuid(), Path = path };
    }

    /// <summary>A minimal IMediaSourceManager: canned static and playback sources, the rest unsupported.</summary>
    public class FakeManager : DispatchProxy
    {
        public IReadOnlyList<MediaSourceInfo> Static { get; set; } = [];

        public IReadOnlyList<MediaSourceInfo> Playback { get; set; } = [];

        public bool? LastAllowMediaProbe { get; private set; }

        public static IMediaSourceManager Create(IReadOnlyList<MediaSourceInfo> staticSources, IReadOnlyList<MediaSourceInfo> playback)
        {
            var proxy = Create<IMediaSourceManager, FakeManager>();
            var fake = (FakeManager)(object)proxy;
            fake.Static = staticSources;
            fake.Playback = playback;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IMediaSourceManager.GetStaticMediaSources):
                    return Static;
                case nameof(IMediaSourceManager.GetPlaybackMediaSources):
                    LastAllowMediaProbe = (bool)args![2]!;
                    return Task.FromResult(Playback);
                case nameof(IMediaSourceManager.GetPathProtocol):
                    return MediaProtocol.Rtsp;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }
}
