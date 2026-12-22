using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Xunit;

namespace Jellyfin.Plugin.Musicaar.Tests;

public class ClientTests
{
    [Fact]
    public async Task Search_parses_every_card_type()
    {
        var fake = new FakeMusicaar().On("/api/search", """
            {"items":[
              {"type":"track","source":"youtube","id":"abc","title":"Song","artists":[{"name":"A","id":"UC1"}],"album":{"name":"Al","id":"MPRE1"},"durationSec":200,"thumbnails":[{"url":"http://i/s.jpg","width":60,"height":60},{"url":"http://i/l.jpg","width":544,"height":544}],"kind":"song","webpageUrl":"https://y/abc"},
              {"type":"album","id":"MPRE1","title":"Al","artists":[{"name":"A"}],"year":"2020","thumbnails":[]},
              {"type":"artist","id":"UC1","name":"A","thumbnails":[]},
              {"type":"playlist","id":"PL1","title":"Mix","author":"B","thumbnails":[]}
            ]}
            """);
        var items = await fake.Client().SearchAsync("x y", null, 20, CancellationToken.None);
        Assert.Equal(["track", "album", "artist", "playlist"], items.Select(i => i.Type));
        Assert.Equal("http://i/l.jpg", items[0].BestImage);
        Assert.Equal(["A"], items[0].ArtistNames);
        Assert.Equal(200, items[0].DurationSec);
        Assert.Equal("A", items[2].DisplayName);
        Assert.Contains("/api/search?q=x%20y&limit=20", fake.Requests);
    }

    [Fact]
    public async Task Failures_return_empty_not_throw()
    {
        var fake = new FakeMusicaar().On("/api/charts", "{\"error\":{\"code\":\"feature_disabled\"}}", System.Net.HttpStatusCode.Forbidden);
        Assert.Empty(await fake.Client().ChartsAsync(CancellationToken.None));
        Assert.Null(await fake.Client().AlbumAsync("missing", CancellationToken.None));
        fake.Config.ServerUrl = "not a url";
        Assert.Empty(await fake.Client().HomeAsync(CancellationToken.None));
    }

    [Fact]
    public void Stream_uri_uses_the_configured_server_and_quality()
    {
        var fake = new FakeMusicaar();
        fake.Config.ServerUrl = "http://host:8010/";
        fake.Config.Quality = "max";
        Assert.Equal("http://host:8010/api/stream/youtube/a%2Fb?mode=audio&quality=max", fake.Client().StreamUri("youtube", "a/b")!.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://h:8010/api/stream/youtube/abc?mode=audio&quality=high", "youtube", "abc")]
    [InlineData("https://music.home/prefix/api/stream/soundcloud/x%2Fy", "soundcloud", "x/y")]
    public void Stream_urls_parse_back_to_tracks(string url, string source, string id)
    {
        Assert.True(MusicaarIds.TryParseStreamUrl(url, out var s, out var i));
        Assert.Equal((source, id), (s, i));
    }

    [Theory]
    [InlineData("http://h/api/stream/youtube/abc/details")]
    [InlineData("http://h/other/abc")]
    [InlineData("not a url")]
    public void Other_urls_are_not_tracks(string url) => Assert.False(MusicaarIds.TryParseStreamUrl(url, out _, out _));

    [Fact]
    public void Track_ids_round_trip()
    {
        Assert.True(MusicaarIds.TryParseTrack(MusicaarIds.Track("youtube", "a:b"), out var s, out var i));
        Assert.Equal(("youtube", "a:b"), (s, i));
        Assert.True(MusicaarIds.TryParseTrack(MusicaarIds.ProviderValue("youtube", "x"), out s, out i));
        Assert.Equal(("youtube", "x"), (s, i));
        Assert.False(MusicaarIds.TryParseTrack("nocolon", out _, out _));
    }
}
