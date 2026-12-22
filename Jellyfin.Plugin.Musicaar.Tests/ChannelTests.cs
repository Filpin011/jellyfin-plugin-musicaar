using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Channels;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Musicaar.Tests;

public class ChannelTests
{
    private const string Track1 = """{"type":"track","source":"youtube","id":"t1","title":"One","artists":[{"name":"A"},{"name":"B"}],"album":{"name":"Al","id":"MPRE1"},"durationSec":200,"thumbnails":[{"url":"http://i/1.jpg","width":544,"height":544}],"kind":"song"}""";
    private const string Track2 = """{"type":"track","source":"youtube","id":"t2","title":"Two","artists":[{"name":"C"}],"durationSec":61,"thumbnails":[],"kind":"video"}""";

    private static MusicaarChannel Channel(FakeMusicaar fake) => new(fake.Client(), NullLogger<MusicaarChannel>.Instance);

    private static Task<ChannelItemResult> Items(FakeMusicaar fake, string folder, int? start = null, int? limit = null)
        => Channel(fake).GetChannelItems(new InternalChannelItemQuery { FolderId = folder, StartIndex = start, Limit = limit }, CancellationToken.None);

    [Fact]
    public async Task Root_lists_home_and_charts_and_only_configured_extras()
    {
        var fake = new FakeMusicaar();
        var root = await Items(fake, string.Empty);
        Assert.Equal(["home", "charts"], root.Items.Select(i => i.Id));
        Assert.All(root.Items, i => Assert.Equal(ChannelItemType.Folder, i.Type));

        fake.Config.SavedSearches = ["queen", " "];
        fake.Config.SyncedCollections = ["https://music.youtube.com/playlist?list=PL123"];
        root = await Items(fake, string.Empty);
        Assert.Equal(["home", "charts", "searches", "synced"], root.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Charts_are_hidden_when_a_musicaar_plugin_turned_them_off()
    {
        var fake = new FakeMusicaar().On("/api/features", """{"features":[{"id":"nav.charts","enabled":false},{"id":"track.download","enabled":true}]}""");
        Assert.Equal(["home"], (await Items(fake, string.Empty)).Items.Select(i => i.Id));
        Assert.Empty((await Items(fake, "charts")).Items);
        Assert.Empty((await Items(fake, "shelf:charts:top")).Items);
        Assert.DoesNotContain(fake.Requests, r => r.StartsWith("/api/charts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Home_shelves_are_folders_and_paging_is_honored()
    {
        var shelves = string.Join(',', Enumerable.Range(1, 5).Select(i => $$"""{"id":"s{{i}}","title":"Shelf {{i}}","items":[{{Track1}}]}"""));
        var fake = new FakeMusicaar().On("/api/home", $$"""{"shelves":[{{shelves}},{"id":"","title":"No id","items":[{{Track2}}]},{"id":"empty","title":"Empty","items":[]}]}""");

        var all = await Items(fake, "home");
        Assert.Equal(6, all.TotalRecordCount);
        Assert.Equal("shelf:home:s1", all.Items[0].Id);
        Assert.Equal("shelf:home:#5", all.Items[5].Id);
        Assert.Equal("http://i/1.jpg", all.Items[0].ImageUrl);

        var page = await Items(fake, "home", start: 1, limit: 2);
        Assert.Equal(6, page.TotalRecordCount);
        Assert.Equal(["shelf:home:s2", "shelf:home:s3"], page.Items.Select(i => i.Id));

        var shelf = await Items(fake, "shelf:home:#5");
        Assert.Equal("track:youtube:t2", Assert.Single(shelf.Items).Id);
    }

    [Fact]
    public async Task Album_folder_lists_tracks_with_metadata()
    {
        var fake = new FakeMusicaar().On("/api/albums/MPRE1", $$"""{"album":{"type":"album","id":"MPRE1","title":"Al","artists":[{"name":"A"}],"year":"2020","thumbnails":[]},"tracks":[{{Track1}},{{Track2}}]}""");
        var result = await Items(fake, "album:MPRE1");

        Assert.Equal(2, result.TotalRecordCount);
        var t = result.Items[0];
        Assert.Equal("track:youtube:t1", t.Id);
        Assert.Equal("One", t.Name);
        Assert.Equal(ChannelItemType.Media, t.Type);
        Assert.Equal(ChannelMediaType.Audio, t.MediaType);
        Assert.Equal(ChannelMediaContentType.Song, t.ContentType);
        Assert.Equal(["A", "B"], t.Artists);
        Assert.Equal(["A"], t.AlbumArtists);
        Assert.Equal(1, t.IndexNumber);
        Assert.Equal(2, result.Items[1].IndexNumber);
        Assert.Equal(TimeSpan.FromSeconds(200).Ticks, t.RunTimeTicks);
        Assert.Equal("http://i/1.jpg", t.ImageUrl);
        Assert.Equal("youtube:t1", t.ProviderIds[MusicaarIds.ProviderKey]);
        Assert.Empty(t.MediaSources); // built at play time by the media info callback
    }

    [Fact]
    public async Task Cards_map_to_typed_folders()
    {
        var fake = new FakeMusicaar().On("/api/artists/UC1", $$"""
            {"artist":{"type":"artist","id":"UC1","name":"A","thumbnails":[]},"shelves":[
              {"id":"songs","title":"Songs","items":[{{Track1}}]},
              {"id":"albums","title":"Albums","items":[
                {"type":"album","id":"MPRE1","title":"Al","artists":[{"name":"A"}],"year":"2020","thumbnails":[]},
                {"type":"playlist","id":"PL1","title":"Mix","author":"B","thumbnails":[]},
                {"type":"artist","id":"UC2","name":"Other","thumbnails":[]},
                {"type":"podcast","id":"X","title":"?","thumbnails":[]}]}]}
            """);

        var shelves = await Items(fake, "artist:UC1");
        Assert.Equal(["artistshelf:UC1:songs", "artistshelf:UC1:albums"], shelves.Items.Select(i => i.Id));

        var cards = (await Items(fake, "artistshelf:UC1:albums")).Items;
        Assert.Equal(["album:MPRE1", "playlist:PL1", "artist:UC2"], cards.Select(i => i.Id));
        Assert.Equal([ChannelFolderType.MusicAlbum, ChannelFolderType.Container, ChannelFolderType.MusicArtist], cards.Select(i => i.FolderType));
        Assert.Equal(2020, cards[0].ProductionYear);
        Assert.Equal(["A"], cards[0].AlbumArtists);
    }

    [Fact]
    public async Task Saved_searches_have_one_folder_per_filter()
    {
        var fake = new FakeMusicaar().On("/api/search", $$"""{"items":[{{Track1}}]}""");
        fake.Config.SavedSearches = ["daft punk"];

        Assert.Equal("daft punk", Assert.Single((await Items(fake, "searches")).Items).Name);
        var filters = await Items(fake, "search:0");
        Assert.Equal(["search:0:songs", "search:0:videos", "search:0:albums", "search:0:artists", "search:0:playlists"], filters.Items.Select(i => i.Id));

        Assert.Single((await Items(fake, "search:0:songs")).Items);
        Assert.Contains("/api/search?q=daft%20punk&limit=50&filter=songs", fake.Requests);
        Assert.Empty((await Items(fake, "search:1:songs")).Items);
        Assert.Empty((await Items(fake, "search:0:bogus")).Items);
    }

    [Fact]
    public async Task Synced_collections_are_album_and_playlist_folders()
    {
        var fake = new FakeMusicaar()
            .On("/api/albums/MPREb_x", """{"album":{"id":"MPREb_x","title":"Record","artists":[{"name":"A"}],"thumbnails":[{"url":"http://i/a.jpg"}]},"tracks":[]}""")
            .On("/api/playlists/PLabc", """{"playlist":{"type":"playlist","id":"PLabc","title":"My list","thumbnails":[]},"tracks":[]}""");
        fake.Config.SyncedCollections = ["MPREb_x", "https://music.youtube.com/playlist?list=PLabc", "PLmissing", "not an id!"];

        var items = (await Items(fake, "synced")).Items;
        Assert.Equal(["album:MPREb_x", "playlist:PLabc", "playlist:PLmissing"], items.Select(i => i.Id));
        Assert.Equal(["Record", "My list", "PLmissing"], items.Select(i => i.Name));
        Assert.Equal(ChannelFolderType.MusicAlbum, items[0].FolderType);
        Assert.Equal("http://i/a.jpg", items[0].ImageUrl);
    }

    [Fact]
    public async Task Unknown_folders_are_empty()
    {
        var fake = new FakeMusicaar();
        Assert.Empty((await Items(fake, "nope")).Items);
        Assert.Empty((await Items(fake, "shelf:nope")).Items);
        Assert.Empty((await Items(fake, "artistshelf:UC1")).Items);
    }

    [Fact]
    public async Task Media_info_callback_builds_a_fresh_source()
    {
        var fake = new FakeMusicaar().On("/api/stream/youtube/t9/details", """{"ext":"webm","mimeType":"audio/webm","codec":"opus","bitrate":130.5,"sampleRate":48000,"channels":2}""");
        var source = Assert.Single(await Channel(fake).GetChannelItemMediaInfo("track:youtube:t9", CancellationToken.None));
        Assert.Equal(string.Empty, source.Id); // ChannelManager gives it the item id
        Assert.Equal(FakeMusicaar.BaseUrl + "/api/stream/youtube/t9?mode=audio&quality=high&codec=aac", source.Path);
        Assert.Equal("webm", source.Container);
        Assert.Empty(await Channel(fake).GetChannelItemMediaInfo("album:MPRE1", CancellationToken.None));
    }

    [Fact]
    public void Cache_key_follows_the_configuration()
    {
        var fake = new FakeMusicaar();
        var channel = Channel(fake);
        var before = channel.DataVersion;
        Assert.Equal(before, channel.GetCacheKey(null));
        fake.Config.SavedSearches = ["x"];
        Assert.NotEqual(before, channel.DataVersion);
        var searches = channel.DataVersion;
        fake.Config.Quality = "low";
        Assert.NotEqual(searches, channel.DataVersion);
    }

    [Fact]
    public async Task Channel_has_an_embedded_image()
    {
        var channel = Channel(new FakeMusicaar());
        Assert.Contains(ImageType.Primary, channel.GetSupportedChannelImages());
        var image = await channel.GetChannelImage(ImageType.Primary, CancellationToken.None);
        Assert.True(image.HasImage);
        using var stream = image.Stream;
        var header = new byte[8];
        await stream.ReadExactlyAsync(header);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header);
    }
}
