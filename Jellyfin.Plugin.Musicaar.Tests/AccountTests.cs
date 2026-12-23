using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Accounts;
using Jellyfin.Plugin.Musicaar.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

#pragma warning disable CA1849 // synchronous file checks are fine in tests

namespace Jellyfin.Plugin.Musicaar.Tests;

public sealed class AccountTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "musicaar-acct-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _user = Guid.NewGuid();
    private readonly FakeMusicaar _fake = new();
    private readonly FakeAccounts _server = new();
    private readonly FakeJellyfin _jf = new();
    private readonly FakeAccountIndexer _indexer;
    private readonly LibrarySync _library;
    private readonly AccountLinks _links;
    private readonly PlaylistSync _sync;
    private readonly string _token;

    public AccountTests()
    {
        _fake.Handler = _server.Handle;
        _fake.Config.LibraryPath = Lib;
        _fake.Config.LyricFilesEnabled = false;
        _indexer = new FakeAccountIndexer(_jf);
        _library = new LibrarySync(_fake.Client(), new BackupStore(() => Path.Combine(_dir, "data")), NullLogger<LibrarySync>.Instance);
        _links = new AccountLinks(() => Path.Combine(_dir, "data"));
        _sync = new PlaylistSync(_fake.Client(), _library, _indexer, _jf, _links, NullLogger<PlaylistSync>.Instance);
        _jf.Users.Add(_user);
        _token = _server.AddUser("alice", "password1");
        _links.Set(new AccountLink { JellyfinUserId = _user, MusicaarUsername = "alice", Token = _token });
    }

    private string Lib => Path.Combine(_dir, "lib");

    public void Dispose()
    {
        _library.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public async Task First_sync_pushes_jellyfin_playlists_and_brings_musicaar_ones_in()
    {
        var a = _jf.AddItem("youtube:aaa");
        var local = _jf.AddItem(null);
        var road = _jf.AddPlaylist(_user, "Road", a, local);
        _server.Edit("pl1", "Gym", ["bbb", "ccc"]);

        var status = await Sync();
        Assert.Null(status.Error);
        Assert.Equal((1, 1), (status.Pushed, status.Pulled));

        // Jellyfin → Musicaar: only the Musicaar track, as a full Track
        var id = "jf-" + road.ToString("N");
        Assert.Equal("Road", _server.Name(id));
        Assert.Equal(["aaa"], _server.TrackIds(id));
        var track = _server.Playlists[id]["tracks"]![0]!;
        Assert.Equal("Jellyfin aaa", (string)track["title"]!);
        Assert.Equal("https://music.youtube.com/watch?v=aaa", (string)track["webpageUrl"]!);
        Assert.Equal("https://i.ytimg.com/vi/aaa/hqdefault.jpg", (string)track["thumbnails"]![0]!["url"]!);

        // Musicaar → Jellyfin: the missing tracks were written to the library and indexed
        var gym = _jf.Named("Gym");
        Assert.Equal(_user, gym.Owner);
        Assert.Equal(["youtube:bbb", "youtube:ccc"], _jf.Keys(gym));
        Assert.Equal(2, Directory.GetFiles(Lib, "*.strm", SearchOption.AllDirectories).Length);
        Assert.Equal(2, _jf.Paths.Count);

        // nothing changed since: nothing to do
        var calls = _server.Calls.Count;
        status = await Sync();
        Assert.Equal((0, 0, null), (status.Pushed, status.Pulled, status.Error));
        Assert.Equal(["GET /api/me/playlists"], _server.Calls.Skip(calls));
    }

    [Fact]
    public async Task Jellyfin_renames_reorders_adds_and_removes_are_pushed()
    {
        _server.Edit("pl1", "Gym", ["bbb", "ccc", "ddd"]);
        await Sync();
        var gym = _jf.Named("Gym");
        var items = gym.Items.ToList();
        var eee = _jf.AddItem("youtube:eee");

        _jf.Change(gym, "Gym 2", [items[2], items[0], eee]); // reorder, remove ccc, add eee
        var status = await Sync();
        Assert.Equal((1, 0, null), (status.Pushed, status.Pulled, status.Error));
        Assert.Equal("Gym 2", _server.Name("pl1"));
        Assert.Equal(["ddd", "bbb", "eee"], _server.TrackIds("pl1"));

        // the tracks Musicaar sent come back as they were (not rebuilt from Jellyfin)
        Assert.Equal("Song bbb", (string)_server.Playlists["pl1"]["tracks"]![1]!["title"]!);
        Assert.Equal("Jellyfin eee", (string)_server.Playlists["pl1"]["tracks"]![2]!["title"]!);
    }

    [Fact]
    public async Task Musicaar_edits_are_pulled_and_local_items_keep_their_place()
    {
        _server.Edit("pl1", "Gym", ["bbb", "ccc"]);
        await Sync();
        var gym = _jf.Named("Gym");
        var (b, c) = (gym.Items[0], gym.Items[1]);
        var song = _jf.AddItem(null); // a local file, after bbb
        var intro = _jf.AddItem(null); // a local file, at the top
        _jf.Change(gym, items: [intro, b, song, c]);
        await Sync(); // nothing to push: the Musicaar tracks did not change
        Assert.Equal(["bbb", "ccc"], _server.TrackIds("pl1"));

        _server.Edit("pl1", "Workout", ["ccc", "bbb", "eee"]);
        var status = await Sync();
        Assert.Equal((0, 1, null), (status.Pushed, status.Pulled, status.Error));
        Assert.Equal("Workout", gym.Name);
        var e = _jf.Paths.Values.Except([b, c]).Single();
        Assert.Equal([intro, c, b, song, e], gym.Items);
    }

    [Fact]
    public void Merge_keeps_local_items_after_the_track_they_followed()
    {
        Guid A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid(), L1 = Guid.NewGuid(), L2 = Guid.NewGuid(), L3 = Guid.NewGuid();
        var current = new List<JellyfinPlaylistEntry>
        {
            new(L1, null), new(A, "s:a"), new(L2, null), new(B, "s:b"), new(L3, null),
        };

        // b removed: L3 follows a (the nearest one before it still there); a moved after c
        Assert.Equal([L1, C, A, L2, L3], PlaylistSync.Merge(current, [("s:c", C), ("s:a", A)]));

        // everything gone: the local items stay, in their order
        Assert.Equal([L1, L2, L3], PlaylistSync.Merge(current, []));
    }

    [Fact]
    public void Tracks_jellyfin_could_not_hold_stay_in_the_pushed_playlist()
    {
        var link = new PlaylistLink { Keys = ["s:a", "s:c"], RemoteKeys = ["s:x", "s:a", "s:b", "s:c"] };
        Assert.Equal(["s:x", "s:c", "s:d", "s:a", "s:b"], PlaylistSync.WithUnavailable(["s:c", "s:d", "s:a"], link));
        Assert.Equal(["s:x", "s:b"], PlaylistSync.WithUnavailable([], link)); // a and c removed in Jellyfin
    }

    [Fact]
    public async Task A_track_jellyfin_cannot_index_is_not_lost_when_jellyfin_pushes()
    {
        _indexer.Accept = path => !File.ReadAllText(path).Contains("/bbb?", StringComparison.Ordinal);
        _server.Edit("pl1", "Gym", ["aaa", "bbb", "ccc"]);
        await Sync();
        var gym = _jf.Named("Gym");
        Assert.Equal(["youtube:aaa", "youtube:ccc"], _jf.Keys(gym));

        _jf.Change(gym, items: [gym.Items[1], gym.Items[0]]);
        await Sync();
        Assert.Equal(["ccc", "aaa", "bbb"], _server.TrackIds("pl1"));
    }

    [Fact]
    public async Task Deletions_go_both_ways_and_jellyfin_items_stay()
    {
        var a = _jf.AddItem("youtube:aaa");
        var road = _jf.AddPlaylist(_user, "Road", a);
        _server.Edit("pl1", "Gym", ["bbb"]);
        await Sync();

        _jf.Playlists.Remove(road);
        _server.Delete("pl1");
        var status = await Sync();
        Assert.Equal((1, 1, null), (status.Pushed, status.Pulled, status.Error));
        Assert.Empty(_jf.Playlists);
        Assert.Empty(_server.Playlists);
        Assert.Contains("jf-" + road.ToString("N"), _server.Tombstones.Keys);
        Assert.True(_jf.Items.ContainsKey(a));
        Assert.Empty(_links.Get(_user)!.Playlists);
    }

    [Fact]
    public async Task A_conflict_takes_the_newer_musicaar_copy()
    {
        _server.Edit("pl1", "Gym", ["bbb", "ccc"]);
        await Sync();
        var gym = _jf.Named("Gym");
        _jf.Change(gym, "Gym (Jellyfin)", [gym.Items[1]]);
        _server.Edit("pl1", "Gym (app)", ["ddd", "bbb"], FakeAccounts.Now + 3_600_000); // changed later in the app

        var status = await Sync();
        Assert.Null(status.Error);
        Assert.Contains("PUT /api/me/playlists/pl1", _server.Calls);
        Assert.Equal("Gym (app)", _server.Name("pl1"));
        Assert.Equal(["ddd", "bbb"], _server.TrackIds("pl1"));
        Assert.Equal("Gym (app)", gym.Name);
        Assert.Equal(["youtube:ddd", "youtube:bbb"], _jf.Keys(gym));

        // a playlist deleted in the app after a Jellyfin edit is deleted in Jellyfin too
        _jf.Change(gym, "Gym again");
        _server.Delete("pl1", FakeAccounts.Now + 7_200_000);
        await Sync();
        Assert.Empty(_jf.Playlists);
    }

    [Fact]
    public async Task Same_name_playlists_are_paired_on_the_first_sync()
    {
        var local = _jf.AddItem(null);
        _jf.AddPlaylist(_user, "Gym", local);
        _server.Edit("pl1", "Gym", ["bbb"]);
        await Sync();

        var gym = Assert.Single(_jf.Playlists.Values);
        Assert.Equal([local, _jf.Paths.Values.Single()], gym.Items);
        Assert.Single(_server.Playlists);
    }

    [Fact]
    public async Task The_library_syncs_playlists_are_not_pushed_to_musicaar()
    {
        var chart = _jf.AddItem("youtube:ccc");
        _jf.Paths[Path.Combine(Lib, "c.strm")] = chart;
        await _library.Playlists.ApplyAsync(_jf, _user.ToString("N"), [new PlaylistFiles("Top 100 Italy", [Path.Combine(Lib, "c.strm")])], true, CancellationToken.None);
        Assert.Equal(_user, _jf.Named("Top 100 Italy").Owner);

        var status = await Sync();
        Assert.Null(status.Error);
        Assert.Empty(_server.Playlists);
        Assert.Single(_jf.Playlists);
    }

    [Fact]
    public async Task Unlinked_users_and_other_owners_are_never_touched()
    {
        var other = Guid.NewGuid();
        _jf.Users.Add(other);
        var theirs = _jf.AddPlaylist(other, "Theirs", _jf.AddItem("youtube:zzz"));
        await Sync();

        Assert.Empty(_server.Playlists);
        Assert.Equal("Theirs", _jf.Playlists[theirs].Name);
        Assert.Null(await _sync.SyncUserAsync(other, CancellationToken.None));
    }

    [Fact]
    public async Task Musicaar_down_or_no_library_folder_changes_nothing()
    {
        _jf.AddPlaylist(_user, "Road", _jf.AddItem("youtube:aaa"));
        _server.Down = true;
        var status = await Sync();
        Assert.Contains("could not be reached", status.Error, StringComparison.Ordinal);
        Assert.Equal(0, _links.Get(_user)!.LastRevision);
        Assert.Empty(_links.Get(_user)!.Playlists);

        _server.Down = false;
        _fake.Config.LibraryPath = string.Empty;
        status = await Sync();
        Assert.Contains("library folder", status.Error, StringComparison.Ordinal);
        Assert.Empty(_server.Playlists);
        Assert.Equal(status.Error, _links.Get(_user)!.LastSync!.Error);
    }

    [Fact]
    public async Task Accounts_api_links_users_and_never_returns_tokens()
    {
        var controller = new MusicaarAccountsController(_links, _fake.Client(), _jf, null!);
        var bob = Guid.NewGuid();
        _jf.Users.Add(bob);

        var bad = (JsonResult)await controller.Link(bob, new LinkRequest { Username = "alice", Password = "wrong" });
        Assert.Equal(400, bad.StatusCode);
        Assert.Contains("invalid_credentials", JsonSerializer.Serialize(bad.Value, WebJson), StringComparison.Ordinal);

        var taken = (JsonResult)await controller.Link(bob, new LinkRequest { Username = "alice", Password = "password1", Create = true });
        Assert.Contains("username_taken", JsonSerializer.Serialize(taken.Value, WebJson), StringComparison.Ordinal);

        var ok = (JsonResult)await controller.Link(bob, new LinkRequest { Username = "bob", Password = "password1", Create = true });
        Assert.Equal(200, ok.StatusCode);
        var bobToken = _links.Get(bob)!.Token;
        Assert.True(_server.IsValid(bobToken));
        Assert.DoesNotContain(bobToken, JsonSerializer.Serialize(ok.Value, WebJson), StringComparison.Ordinal);

        await Sync();
        var list = JsonSerializer.Serialize(((JsonResult)controller.List()).Value, WebJson);
        Assert.Contains("\"musicaarUsername\":\"bob\"", list, StringComparison.Ordinal);
        Assert.Contains(_user.ToString("N"), list, StringComparison.Ordinal);
        Assert.DoesNotContain(bobToken, list, StringComparison.Ordinal);
        Assert.DoesNotContain(_token, list, StringComparison.Ordinal);
        Assert.DoesNotContain("token", list, StringComparison.OrdinalIgnoreCase);

        Assert.IsType<NoContentResult>(await controller.Unlink(bob));
        Assert.False(_server.IsValid(bobToken)); // signed out
        Assert.Null(_links.Get(bob));
        Assert.Equal(404, ((JsonResult)await controller.Unlink(bob)).StatusCode);
        Assert.Equal(404, ((JsonResult)await controller.Link(Guid.NewGuid(), new LinkRequest { Username = "x", Password = "y" })).StatusCode);
    }

    [Fact]
    public async Task A_revoked_token_is_reported()
    {
        _links.Set(new AccountLink { JellyfinUserId = _user, MusicaarUsername = "alice", Token = "revoked" });
        var status = await Sync();
        Assert.Contains("link the account again", status.Error, StringComparison.Ordinal);
    }

    private async Task<AccountSyncStatus> Sync()
    {
        var status = await _sync.SyncUserAsync(_user, CancellationToken.None);
        Assert.NotNull(status);
        Assert.Equal(status!.Error, _links.Get(_user)!.LastSync!.Error);
        return status;
    }
}
