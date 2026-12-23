using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Accounts;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Discovery;
using Xunit;

#pragma warning disable SA1402, SA1649 // the account fakes stay together

namespace Jellyfin.Plugin.Musicaar.Tests;

/// <summary>
/// An in-memory Musicaar accounts API (docs/accounts.md): register/login/logout and the account's playlists with
/// last-writer-wins, tombstones and the revision cursor. Plug it in with <c>fake.Handler = accounts.Handle</c>.
/// </summary>
public sealed class FakeAccounts
{
    private readonly Dictionary<string, string> _users = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tokens = new(StringComparer.Ordinal);

    public Dictionary<string, JsonObject> Playlists { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, (long DeletedAt, long Revision)> Tombstones { get; } = new(StringComparer.Ordinal);

    public long Revision { get; private set; }

    public bool Down { get; set; }

    /// <summary>Gets the calls ("PUT /api/me/playlists/x").</summary>
    public List<string> Calls { get; } = [];

    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static JsonObject Track(string id, string? title = null) => new()
    {
        ["source"] = "youtube",
        ["id"] = id,
        ["type"] = "track",
        ["title"] = title ?? "Song " + id,
        ["artists"] = new JsonArray(new JsonObject { ["id"] = "UC1", ["name"] = "Artist " + id }),
        ["thumbnails"] = new JsonArray(new JsonObject { ["url"] = "https://img.test/" + id + ".jpg", ["width"] = 120, ["height"] = 120 }),
        ["kind"] = "song",
        ["webpageUrl"] = "https://www.youtube.com/watch?v=" + id,
    };

    /// <summary>Creates a user and returns a token of theirs.</summary>
    public string AddUser(string username, string password)
    {
        _users[username] = password;
        var token = "tok-" + Guid.NewGuid().ToString("N");
        _tokens.Add(token);
        return token;
    }

    public bool IsValid(string token) => _tokens.Contains(token);

    /// <summary>A change made by another Musicaar client.</summary>
    public void Edit(string id, string name, IEnumerable<string> trackIds, long? updatedAt = null)
    {
        var now = updatedAt ?? Now;
        var created = Playlists.TryGetValue(id, out var old) ? (long)old["createdAt"]! : now;
        Store(id, new JsonObject
        {
            ["name"] = name,
            ["tracks"] = new JsonArray(trackIds.Select(t => (JsonNode)Track(t)).ToArray()),
            ["createdAt"] = created,
            ["updatedAt"] = now,
        });
    }

    /// <summary>A deletion made by another Musicaar client.</summary>
    public void Delete(string id, long? deletedAt = null)
    {
        Playlists.Remove(id);
        Tombstones[id] = (deletedAt ?? Now, ++Revision);
    }

    public string Name(string id) => (string)Playlists[id]["name"]!;

    public List<string> TrackIds(string id) => Playlists[id]["tracks"]!.AsArray().Select(t => (string)t!["id"]!).ToList();

    public HttpResponseMessage? Handle(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (!path.StartsWith("/api/auth/", StringComparison.Ordinal) && !path.StartsWith("/api/me/", StringComparison.Ordinal))
        {
            return null;
        }

        if (Down)
        {
            throw new HttpRequestException("connection refused");
        }

        lock (Calls)
        {
            Calls.Add(request.Method.Method + " " + path);
        }

        var json = body is null ? null : JsonNode.Parse(body)!.AsObject();
        var token = request.Headers.Authorization?.Parameter;
        switch (path)
        {
            case "/api/auth/register":
                {
                    var user = (string)json!["username"]!;
                    if (_users.ContainsKey(user))
                    {
                        return Error(HttpStatusCode.Conflict, "username_taken");
                    }

                    return Answer(HttpStatusCode.Created, Auth(user, AddUser(user, (string)json["password"]!)));
                }

            case "/api/auth/login":
                {
                    var user = (string)json!["username"]!;
                    if (!_users.TryGetValue(user, out var pw) || pw != (string)json["password"]!)
                    {
                        return Error(HttpStatusCode.Unauthorized, "invalid_credentials");
                    }

                    var t = "tok-" + Guid.NewGuid().ToString("N");
                    _tokens.Add(t);
                    return Answer(HttpStatusCode.OK, Auth(user, t));
                }
        }

        if (token is null || !_tokens.Contains(token))
        {
            return Error(HttpStatusCode.Unauthorized, "unauthorized");
        }

        if (path == "/api/auth/logout")
        {
            _tokens.Remove(token);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (path == "/api/me/playlists" && request.Method == HttpMethod.Get)
        {
            var query = request.RequestUri.Query;
            var since = query.StartsWith("?since=", StringComparison.Ordinal) ? long.Parse(query[7..], System.Globalization.CultureInfo.InvariantCulture) : 0;
            return Answer(HttpStatusCode.OK, new JsonObject
            {
                ["playlists"] = new JsonArray(Playlists.Values.Where(p => (long)p["revision"]! > since).Select(p => p.DeepClone()).ToArray()),
                ["deleted"] = new JsonArray(Tombstones.Where(t => t.Value.Revision > since)
                    .Select(t => (JsonNode)new JsonObject { ["id"] = t.Key, ["deletedAt"] = t.Value.DeletedAt, ["revision"] = t.Value.Revision }).ToArray()),
                ["revision"] = Revision,
            });
        }

        var id = Uri.UnescapeDataString(path["/api/me/playlists/".Length..]);
        if (request.Method == HttpMethod.Put)
        {
            var updatedAt = (long)json!["updatedAt"]!;
            if (Tombstones.TryGetValue(id, out var tomb) && updatedAt <= tomb.DeletedAt)
            {
                return Answer(HttpStatusCode.Conflict, new JsonObject
                {
                    ["error"] = new JsonObject { ["code"] = "stale_write", ["message"] = "deleted" },
                    ["playlist"] = null,
                    ["deleted"] = new JsonObject { ["id"] = id, ["deletedAt"] = tomb.DeletedAt, ["revision"] = tomb.Revision },
                });
            }

            if (Playlists.TryGetValue(id, out var stored) && updatedAt < (long)stored["updatedAt"]!)
            {
                return Conflict(stored);
            }

            foreach (var t in json["tracks"]!.AsArray())
            {
                // what the real server validates (Track)
                foreach (var field in new[] { "source", "id", "title", "webpageUrl" })
                {
                    if (string.IsNullOrEmpty((string?)t![field]))
                    {
                        return Error(HttpStatusCode.UnprocessableEntity, "validation_error");
                    }
                }

                if ((string?)t!["type"] != "track" || t["artists"] is not JsonArray || t["thumbnails"] is not JsonArray)
                {
                    return Error(HttpStatusCode.UnprocessableEntity, "validation_error");
                }
            }

            Store(id, json);
            return Answer(HttpStatusCode.OK, new JsonObject { ["playlist"] = Playlists[id].DeepClone() });
        }

        if (request.Method == HttpMethod.Delete)
        {
            var query = request.RequestUri.Query;
            var deletedAt = long.Parse(query[(query.IndexOf('=', StringComparison.Ordinal) + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            if (Playlists.TryGetValue(id, out var stored) && deletedAt < (long)stored["updatedAt"]!)
            {
                return Conflict(stored);
            }

            Delete(id, deletedAt);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return null;
    }

    private static JsonObject Auth(string user, string token) => new()
    {
        ["user"] = new JsonObject { ["id"] = "u-" + user, ["username"] = user, ["createdAt"] = 1 },
        ["token"] = token,
    };

    private static HttpResponseMessage Conflict(JsonObject stored) => Answer(HttpStatusCode.Conflict, new JsonObject
    {
        ["error"] = new JsonObject { ["code"] = "stale_write", ["message"] = "newer" },
        ["playlist"] = stored.DeepClone(),
    });

    private static HttpResponseMessage Error(HttpStatusCode status, string code)
        => Answer(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = code.Replace('_', ' ') } });

    private static HttpResponseMessage Answer(HttpStatusCode status, JsonObject body)
        => new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private void Store(string id, JsonObject body)
    {
        var p = body.DeepClone().AsObject();
        p["id"] = id;
        p["revision"] = ++Revision;
        Playlists[id] = p;
        Tombstones.Remove(id);
    }
}

/// <summary>Jellyfin's playlists and library items, in memory.</summary>
public sealed class FakeJellyfin : IJellyfinPlaylists
{
    public HashSet<Guid> Users { get; } = [];

    public Dictionary<Guid, FakePlaylist> Playlists { get; } = [];

    /// <summary>Gets the library items: id → Musicaar key (null: a local file).</summary>
    public Dictionary<Guid, string?> Items { get; } = [];

    public Dictionary<string, Guid> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Guid AddItem(string? key)
    {
        var id = Guid.NewGuid();
        Items[id] = key;
        return id;
    }

    public Guid AddPlaylist(Guid owner, string name, params Guid[] items)
    {
        var id = Guid.NewGuid();
        Playlists[id] = new FakePlaylist { Owner = owner, Name = name, Items = items.ToList(), LastSaved = DateTime.UtcNow };
        return id;
    }

    public FakePlaylist Named(string name) => Playlists.Values.Single(p => p.Name == name);

    public List<string?> Keys(FakePlaylist p) => p.Items.Select(i => Items[i]).ToList();

    /// <summary>A user's edit: the playlist is saved now.</summary>
    public void Change(FakePlaylist p, string? name = null, List<Guid>? items = null)
    {
        p.Name = name ?? p.Name;
        p.Items = items ?? p.Items;
        p.LastSaved = DateTime.UtcNow;
    }

    /// <summary>Adds a .strm file to the library (what the indexer does).</summary>
    public void Index(string path)
    {
        if (!Paths.ContainsKey(path) && MusicaarIds.TryParseStreamUrl(File.ReadAllText(path), out var source, out var id))
        {
            Paths[path] = AddItem(MusicaarIds.ProviderValue(source, id));
        }
    }

    public bool UserExists(Guid userId) => Users.Contains(userId);

    public Guid? DefaultOwner() => Users.Count > 0 ? Users.First() : null;

    public IReadOnlyList<JellyfinPlaylist> GetPlaylists(Guid userId)
        => Playlists.Where(p => p.Value.Owner == userId)
            .Select(p => new JellyfinPlaylist(p.Key, p.Value.Name, p.Value.Items.Select(i => new JellyfinPlaylistEntry(i, Items[i])).ToList(), p.Value.LastSaved))
            .ToList();

    public Task<Guid> CreateAsync(Guid userId, string name, IReadOnlyList<Guid> items, CancellationToken ct)
        => Task.FromResult(AddPlaylist(userId, name, items.ToArray()));

    public Task UpdateAsync(Guid userId, Guid playlistId, string? name, IReadOnlyList<Guid>? items, CancellationToken ct)
    {
        var p = Playlists[playlistId];
        Assert.Equal(userId, p.Owner);
        Change(p, name, items?.ToList());
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid playlistId, CancellationToken ct)
    {
        Playlists.Remove(playlistId);
        return Task.CompletedTask;
    }

    public Guid? FindItem(string path) => Paths.TryGetValue(path, out var id) ? id : null;

    public Item? DescribeTrack(Guid itemId)
        => Items.TryGetValue(itemId, out var key) && MusicaarIds.TryParseTrack(key, out var source, out var id)
            ? new Item { Type = "track", Source = source, Id = id, Title = "Jellyfin " + id, Artists = [new Ref { Name = "JF Artist" }], DurationSec = 200 }
            : null;

    public sealed class FakePlaylist
    {
        public Guid Owner { get; set; }

        public string Name { get; set; } = string.Empty;

        public List<Guid> Items { get; set; } = [];

        public DateTime LastSaved { get; set; }
    }
}

/// <summary>Indexes the .strm files of the changed folders into a <see cref="FakeJellyfin"/>.</summary>
public sealed class FakeAccountIndexer(FakeJellyfin jellyfin) : IDiscoveryIndexer
{
    /// <summary>Gets or sets which files Jellyfin accepts (the others stay out of the library).</summary>
    public Func<string, bool> Accept { get; set; } = _ => true;

    public int Calls { get; private set; }

    public bool IsInLibrary(string path) => true;

    public bool IsInScope(Guid? parentId, string path) => true;

    public Task RefreshAsync(IReadOnlyCollection<string> dirs, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<SearchHit>> IndexAsync(IReadOnlyCollection<string> changedDirs, IReadOnlyList<IndexRequest> tracks, CancellationToken ct)
    {
        Calls++;
        foreach (var dir in changedDirs)
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.strm"))
            {
                if (Accept(file))
                {
                    jellyfin.Index(file);
                }
            }
        }

        return Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }
}
