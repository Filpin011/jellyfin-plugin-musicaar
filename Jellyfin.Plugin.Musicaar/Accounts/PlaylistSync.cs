using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Discovery;
using Jellyfin.Plugin.Musicaar.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Accounts;

/// <summary>
/// Two-way sync of the playlists of each linked Jellyfin user with their Musicaar account (docs/accounts.md).
/// <list type="number">
/// <item>Pull the account's changes since the last cursor (Musicaar down: nothing changes).</item>
/// <item>Push: every Jellyfin playlist whose name or Musicaar tracks differ from the last sync's snapshot (new ones get
/// the id "jf-{playlist id}"), and a DELETE for every synced playlist gone from Jellyfin. The server keeps the newest
/// (updatedAt, last writer wins): on 409 its copy is applied to Jellyfin.</item>
/// <item>Apply the pulled playlists newer than the snapshot, and the tombstones: missing tracks are brought into the
/// library like search results (kept while a playlist uses them), then the Jellyfin playlist is created or updated.</item>
/// </list>
/// Items that are not Musicaar tracks (local files) never go to Musicaar and are never removed by a pull: they keep their
/// place after the Musicaar track they followed. Tracks Jellyfin could not bring in stay in the Musicaar playlist.
/// </summary>
public class PlaylistSync
{
    /// <summary>The id prefix of the Musicaar playlists born in Jellyfin ("jf-" + the Jellyfin playlist id).</summary>
    public const string JellyfinIdPrefix = "jf-";

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "song", "video", "episode", "unknown" };

    private readonly MusicaarClient _client;
    private readonly LibrarySync _library;
    private readonly IDiscoveryIndexer _indexer;
    private readonly IJellyfinPlaylists _jellyfin;
    private readonly AccountLinks _links;
    private readonly ILogger<PlaylistSync> _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _running = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaylistSync"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="library">The library folder (writes missing tracks).</param>
    /// <param name="indexer">Adds written tracks to Jellyfin.</param>
    /// <param name="jellyfin">The Jellyfin playlists.</param>
    /// <param name="links">The account links.</param>
    /// <param name="logger">The logger.</param>
    public PlaylistSync(MusicaarClient client, LibrarySync library, IDiscoveryIndexer indexer, IJellyfinPlaylists jellyfin, AccountLinks links, ILogger<PlaylistSync> logger)
        : this(client, library, indexer, jellyfin, links, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaylistSync"/> class with a given clock (tests).
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="library">The library folder (writes missing tracks).</param>
    /// <param name="indexer">Adds written tracks to Jellyfin.</param>
    /// <param name="jellyfin">The Jellyfin playlists.</param>
    /// <param name="links">The account links.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    internal PlaylistSync(MusicaarClient client, LibrarySync library, IDiscoveryIndexer indexer, IJellyfinPlaylists jellyfin, AccountLinks links, ILogger<PlaylistSync> logger, TimeProvider time)
    {
        _client = client;
        _library = library;
        _indexer = indexer;
        _jellyfin = jellyfin;
        _links = links;
        _logger = logger;
        _time = time;
    }

    /// <summary>Syncs every linked user, one after the other.</summary>
    /// <param name="progress">The progress (0-100).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SyncAllAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var users = _links.All().Select(l => l.JellyfinUserId).ToList();
        for (var i = 0; i < users.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await SyncUserAsync(users[i], ct).ConfigureAwait(false);
            progress?.Report(100.0 * (i + 1) / users.Count);
        }
    }

    /// <summary>Syncs the playlists of one linked user (skipped when a sync of theirs is already running).</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How it went, or null when the user is not linked or already syncing.</returns>
    public async Task<AccountSyncStatus?> SyncUserAsync(Guid userId, CancellationToken ct)
    {
        var gate = _running.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var link = _links.Get(userId);
            if (link is null)
            {
                return null;
            }

            var status = new AccountSyncStatus();
            try
            {
                await RunAsync(link, status, ct).ConfigureAwait(false);
            }
            catch (MusicaarApiException e)
            {
                status.Error = e.Code switch
                {
                    "unauthorized" => "The Musicaar sign-in expired or was revoked: link the account again.",
                    MusicaarApiException.Unreachable => "Musicaar could not be reached; nothing changed.",
                    _ => "Musicaar refused the sync: " + e.Message,
                };
                _logger.LogWarning("Musicaar playlist sync of user {User} stopped: {Code}", userId, e.Code);
            }
            catch (SyncException e)
            {
                status.Error = e.Message;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                status.Error = "The sync failed: " + e.Message;
                _logger.LogError(e, "Musicaar playlist sync of user {User} failed", userId);
            }

            status.Time = _time.GetUtcNow();
            link.LastSync = status;
            if (!_links.Commit(link))
            {
                _logger.LogInformation("The Musicaar link of user {User} changed during the sync: its outcome is dropped", userId);
            }

            _logger.LogInformation(
                "Musicaar playlist sync of user {User}: {Pushed} pushed, {Pulled} pulled{Error}",
                userId,
                status.Pushed,
                status.Pulled,
                status.Error is null ? string.Empty : " (" + status.Error + ")");
            return status;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Orders a Jellyfin playlist after a pull: the Musicaar tracks in Musicaar's order, and every other item kept after
    /// the Musicaar track it followed (the nearest one before it that is still there; at the top when none).
    /// </summary>
    /// <param name="current">The current entries.</param>
    /// <param name="remote">The Musicaar tracks found in Jellyfin, in Musicaar's order.</param>
    /// <returns>The items in their new order.</returns>
    internal static List<Guid> Merge(IReadOnlyList<JellyfinPlaylistEntry> current, IReadOnlyList<(string Key, Guid ItemId)> remote)
    {
        var present = new HashSet<(string, int)>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, _) in remote)
        {
            present.Add(Occurrence(counts, key));
        }

        var head = new List<Guid>();
        var after = new Dictionary<(string, int), List<Guid>>();
        (string, int)? anchor = null;
        counts.Clear();
        foreach (var e in current)
        {
            if (e.Key is not null)
            {
                var occ = Occurrence(counts, e.Key);
                if (present.Contains(occ))
                {
                    anchor = occ;
                }

                continue;
            }

            if (anchor is { } a)
            {
                if (!after.TryGetValue(a, out var list))
                {
                    after[a] = list = [];
                }

                list.Add(e.ItemId);
            }
            else
            {
                head.Add(e.ItemId);
            }
        }

        var result = new List<Guid>(head);
        counts.Clear();
        foreach (var (key, itemId) in remote)
        {
            result.Add(itemId);
            if (after.TryGetValue(Occurrence(counts, key), out var locals))
            {
                result.AddRange(locals);
            }
        }

        return result;
    }

    /// <summary>
    /// The tracks to push for a Jellyfin playlist: its Musicaar tracks, plus the ones of the Musicaar playlist that never
    /// made it into Jellyfin (put back after the track they followed in Musicaar).
    /// </summary>
    /// <param name="localKeys">The Musicaar tracks of the Jellyfin playlist, in order.</param>
    /// <param name="link">The snapshot of the last sync, if any.</param>
    /// <returns>The tracks ("source:id"), in order.</returns>
    internal static List<string> WithUnavailable(IReadOnlyList<string> localKeys, PlaylistLink? link)
    {
        var result = localKeys.ToList();
        if (link is null)
        {
            return result;
        }

        var inJellyfin = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var k in link.Keys)
        {
            inJellyfin[k] = inJellyfin.GetValueOrDefault(k) + 1;
        }

        for (var i = 0; i < link.RemoteKeys.Count; i++)
        {
            var key = link.RemoteKeys[i];
            if (inJellyfin.GetValueOrDefault(key) > 0)
            {
                inJellyfin[key]--;
                continue;
            }

            var pos = 0;
            for (var j = i - 1; j >= 0; j--)
            {
                var idx = result.IndexOf(link.RemoteKeys[j]);
                if (idx >= 0)
                {
                    pos = idx + 1;
                    break;
                }
            }

            result.Insert(pos, key);
        }

        return result;
    }

    /// <summary>Reads the Jellyfin playlist id back from a "jf-{guid}" Musicaar id.</summary>
    /// <param name="id">The Musicaar playlist id.</param>
    /// <param name="playlistId">The Jellyfin playlist id.</param>
    /// <returns>Whether it was one.</returns>
    internal static bool TryParseJellyfinId(string id, out Guid playlistId)
    {
        playlistId = Guid.Empty;
        return id.StartsWith(JellyfinIdPrefix, StringComparison.Ordinal) && Guid.TryParseExact(id[JellyfinIdPrefix.Length..], "N", out playlistId);
    }

    /// <summary>Fills what Musicaar requires of a track and Jellyfin may not know (page URL, images, kind).</summary>
    /// <param name="track">The track (source and id set).</param>
    /// <returns>The same track.</returns>
    internal static Item Complete(Item track)
    {
        track.Type = "track";
        if (string.IsNullOrWhiteSpace(track.Title))
        {
            track.Title = track.Id;
        }

        if (track.Kind is null || !Kinds.Contains(track.Kind))
        {
            track.Kind = "unknown";
        }

        var youtube = string.Equals(track.Source, "youtube", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(track.WebpageUrl))
        {
            track.WebpageUrl = youtube
                ? "https://music.youtube.com/watch?v=" + Uri.EscapeDataString(track.Id)
                : "musicaar:" + track.Source + ":" + track.Id;
        }

        if (track.Thumbnails.Count == 0 && youtube)
        {
            track.Thumbnails = [new Thumbnail { Url = "https://i.ytimg.com/vi/" + Uri.EscapeDataString(track.Id) + "/hqdefault.jpg", Width = 480, Height = 360 }];
        }

        return track;
    }

    private static (string Key, int N) Occurrence(Dictionary<string, int> counts, string key)
    {
        var n = counts.GetValueOrDefault(key);
        counts[key] = n + 1;
        return (key, n);
    }

    private static List<string> KeysOf(JellyfinPlaylist p) => p.Entries.Where(e => e.Key is not null).Select(e => e.Key!).ToList();

    private static bool IsTrack(Item t) => !string.IsNullOrEmpty(t.Source) && !string.IsNullOrEmpty(t.Id) && (t.Type.Length == 0 || t.Type == "track");

    private static string KeyOf(Item t) => MusicaarIds.ProviderValue(t.Source!, t.Id);

    // the user's playlists, without the library sync's (charts and mixes are not the user's to push to Musicaar)
    private IEnumerable<JellyfinPlaylist> OwnPlaylists(Guid userId)
        => _jellyfin.GetPlaylists(userId).Where(p => !_library.Playlists.IsManaged(p.Id));

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>When a Jellyfin playlist was changed: when Jellyfin last saved it, after the last sync and not in the future.</summary>
    private long EditTime(JellyfinPlaylist p, PlaylistLink? link)
    {
        var now = NowMs();
        var saved = p.LastSaved == DateTime.MinValue ? 0 : new DateTimeOffset(DateTime.SpecifyKind(p.LastSaved, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var floor = link is null ? 0 : Math.Max(link.SyncedAt, link.UpdatedAt) + 1;
        var t = saved > 0 && saved <= now ? saved : now;
        return Math.Max(t, floor);
    }

    private async Task RunAsync(AccountLink link, AccountSyncStatus status, CancellationToken ct)
    {
        var userId = link.JellyfinUserId;
        if (_library.LibraryRoot() is null)
        {
            throw new SyncException("Set the library folder (Music library section): synced playlists bring their Musicaar songs into it.");
        }

        if (!_jellyfin.UserExists(userId))
        {
            throw new SyncException("This Jellyfin user no longer exists.");
        }

        // 1. what changed in Musicaar (throws when Musicaar is down: nothing changes then)
        var changes = await _client.PlaylistChangesAsync(link.Token, link.LastRevision, ct).ConfigureAwait(false);
        var local = OwnPlaylists(userId).ToDictionary(p => p.Id);
        Adopt(link, changes, local);

        var problems = new List<string>();
        var refused = new HashSet<string>(StringComparer.Ordinal); // pushes Musicaar refused: their Jellyfin copy wins this time
        var applied = new HashSet<string>(StringComparer.Ordinal);
        var gone = new HashSet<string>(StringComparer.Ordinal); // deleted from Jellyfin and now from Musicaar

        // 2. push: deletions, then changed and new playlists
        foreach (var (id, m) in link.Playlists.ToList())
        {
            if (local.ContainsKey(m.JellyfinId))
            {
                continue;
            }

            var r = await _client.DeletePlaylistAsync(link.Token, id, NowMs(), ct).ConfigureAwait(false);
            link.Playlists.Remove(id);
            if (r.Conflict && r.Playlist is { } newer)
            {
                await ApplyAsync(link, newer, local, ct).ConfigureAwait(false); // edited in Musicaar after: it comes back
                applied.Add(id);
                status.Pulled++;
            }
            else
            {
                gone.Add(id);
                status.Pushed++;
            }
        }

        var byJellyfinId = link.Playlists.ToDictionary(kv => kv.Value.JellyfinId, kv => kv.Key);
        foreach (var p in local.Values.ToList())
        {
            if (applied.Contains(byJellyfinId.GetValueOrDefault(p.Id) ?? string.Empty))
            {
                continue;
            }

            var keys = KeysOf(p);
            PlaylistLink? m = null;
            if (byJellyfinId.TryGetValue(p.Id, out var id))
            {
                m = link.Playlists[id];
                if (string.Equals(m.Name, p.Name, StringComparison.Ordinal) && m.Keys.SequenceEqual(keys, StringComparer.Ordinal))
                {
                    continue;
                }
            }
            else
            {
                id = JellyfinIdPrefix + p.Id.ToString("N");
            }

            var pushed = WithUnavailable(keys, m);
            var updatedAt = EditTime(p, m);
            var body = new PlaylistWrite
            {
                Name = string.IsNullOrWhiteSpace(p.Name) ? "Playlist" : p.Name.Trim(),
                Tracks = await BuildTracksAsync(link, p, pushed, ct).ConfigureAwait(false),
                CreatedAt = m is { CreatedAt: > 0 } ? m.CreatedAt : updatedAt,
                UpdatedAt = updatedAt,
            };

            PlaylistWriteResult r;
            try
            {
                r = await _client.PutPlaylistAsync(link.Token, id, body, ct).ConfigureAwait(false);
            }
            catch (MusicaarApiException e) when (e.Status is not null && e.Code != "unauthorized")
            {
                problems.Add("\"" + p.Name + "\": " + e.Message);
                refused.Add(id);
                continue;
            }

            if (!r.Conflict && r.Playlist is { } stored)
            {
                foreach (var t in stored.Tracks.Where(IsTrack))
                {
                    link.Tracks[KeyOf(t)] = t;
                }

                link.Playlists[id] = new PlaylistLink
                {
                    JellyfinId = p.Id,
                    Name = p.Name,
                    Keys = keys,
                    RemoteKeys = stored.Tracks.Where(IsTrack).Select(KeyOf).ToList(),
                    CreatedAt = stored.CreatedAt,
                    UpdatedAt = stored.UpdatedAt,
                    SyncedAt = NowMs(),
                };
                status.Pushed++;
            }
            else if (r.Playlist is { } newer)
            {
                await ApplyAsync(link, newer, local, ct).ConfigureAwait(false); // changed in Musicaar after: Musicaar wins
                applied.Add(id);
                status.Pulled++;
            }
            else if (r.Deleted is not null)
            {
                await _jellyfin.DeleteAsync(p.Id, ct).ConfigureAwait(false); // deleted in Musicaar after
                local.Remove(p.Id);
                link.Playlists.Remove(id);
                status.Pulled++;
            }
        }

        // 3. pull: tombstones, then the playlists newer than what Jellyfin has
        foreach (var t in changes.Deleted)
        {
            if (refused.Contains(t.Id) || !link.Playlists.TryGetValue(t.Id, out var m) || t.DeletedAt < m.UpdatedAt)
            {
                continue;
            }

            if (local.Remove(m.JellyfinId))
            {
                await _jellyfin.DeleteAsync(m.JellyfinId, ct).ConfigureAwait(false);
                status.Pulled++;
            }

            link.Playlists.Remove(t.Id);
        }

        foreach (var r in changes.Playlists)
        {
            if (refused.Contains(r.Id) || applied.Contains(r.Id) || gone.Contains(r.Id)
                || (link.Playlists.TryGetValue(r.Id, out var m) && r.UpdatedAt <= m.UpdatedAt && local.ContainsKey(m.JellyfinId)))
            {
                continue;
            }

            await ApplyAsync(link, r, local, ct).ConfigureAwait(false);
            applied.Add(r.Id);
            status.Pulled++;
        }

        // the snapshot is what Jellyfin really holds (it may have refused an item)
        if (applied.Count > 0)
        {
            var after = OwnPlaylists(userId).ToDictionary(p => p.Id);
            foreach (var id in applied)
            {
                if (link.Playlists.TryGetValue(id, out var m) && after.TryGetValue(m.JellyfinId, out var p))
                {
                    m.Name = p.Name;
                    m.Keys = KeysOf(p);
                }
            }
        }

        link.LastRevision = Math.Max(link.LastRevision, changes.Revision);
        var used = link.Playlists.Values.SelectMany(m => m.RemoteKeys).ToHashSet(StringComparer.Ordinal);
        foreach (var key in link.Tracks.Keys.Where(k => !used.Contains(k)).ToList())
        {
            link.Tracks.Remove(key);
        }

        status.Error = problems.Count == 0 ? null : "Some playlists were refused by Musicaar: " + string.Join("; ", problems);
    }

    /// <summary>
    /// Pairs the unsynced Jellyfin playlists with the Musicaar playlists they already are: "jf-{id}" ids (a link made
    /// again), and on the first sync of a link the playlists of the same name. Musicaar's copy then wins.
    /// </summary>
    private void Adopt(AccountLink link, PlaylistChanges changes, Dictionary<Guid, JellyfinPlaylist> local)
    {
        var mapped = link.Playlists.Values.Select(m => m.JellyfinId).ToHashSet();
        foreach (var r in changes.Playlists)
        {
            if (link.Playlists.ContainsKey(r.Id))
            {
                continue;
            }

            JellyfinPlaylist? match = null;
            if (TryParseJellyfinId(r.Id, out var jf) && local.TryGetValue(jf, out var own) && !mapped.Contains(jf))
            {
                match = own;
            }
            else if (link.LastRevision == 0)
            {
                match = local.Values.FirstOrDefault(p => !mapped.Contains(p.Id) && string.Equals(p.Name, r.Name, StringComparison.Ordinal));
            }

            if (match is not null)
            {
                var keys = KeysOf(match);
                link.Playlists[r.Id] = new PlaylistLink { JellyfinId = match.Id, Name = match.Name, Keys = keys, RemoteKeys = keys, CreatedAt = r.CreatedAt };
                mapped.Add(match.Id);
            }
        }
    }

    /// <summary>The Musicaar tracks of a playlist to push: as Musicaar sent them, else from Jellyfin, else from Musicaar.</summary>
    private async Task<List<Item>> BuildTracksAsync(AccountLink link, JellyfinPlaylist p, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var items = p.Entries.Where(e => e.Key is not null).GroupBy(e => e.Key!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().ItemId, StringComparer.Ordinal);
        var tracks = new List<Item>(keys.Count);
        foreach (var key in keys)
        {
            if (!link.Tracks.TryGetValue(key, out var track))
            {
                if (!MusicaarIds.TryParseTrack(key, out var source, out var id))
                {
                    continue;
                }

                var described = items.TryGetValue(key, out var itemId) ? _jellyfin.DescribeTrack(itemId) : null;
                if (described is null || !string.Equals(source, "youtube", StringComparison.Ordinal))
                {
                    track = await _client.TrackAsync(source, id, ct).ConfigureAwait(false);
                }

                track ??= described;
                if (track is null)
                {
                    continue;
                }

                track.Source = source;
                track.Id = id;
                link.Tracks[key] = Complete(track);
            }

            tracks.Add(Complete(track));
        }

        return tracks;
    }

    /// <summary>Creates or updates the Jellyfin playlist of a Musicaar playlist, bringing its missing tracks in.</summary>
    private async Task ApplyAsync(AccountLink link, AccountPlaylist r, Dictionary<Guid, JellyfinPlaylist> local, CancellationToken ct)
    {
        var tracks = r.Tracks.Where(IsTrack).ToList();
        foreach (var t in tracks)
        {
            link.Tracks[KeyOf(t)] = t;
        }

        var remoteKeys = tracks.Select(KeyOf).ToList();
        var current = link.Playlists.TryGetValue(r.Id, out var m) && local.TryGetValue(m.JellyfinId, out var c) ? c : null;
        var entries = current?.Entries ?? [];
        var known = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var e in entries.Where(e => e.Key is not null))
        {
            known.TryAdd(e.Key!, e.ItemId);
        }

        var missing = tracks.Where(t => !known.ContainsKey(KeyOf(t))).GroupBy(KeyOf, StringComparer.Ordinal).Select(g => g.First()).ToList();
        foreach (var (key, itemId) in await MaterializeAsync(missing, ct).ConfigureAwait(false))
        {
            known[key] = itemId;
        }

        var wanted = remoteKeys.Where(known.ContainsKey).Select(k => (Key: k, ItemId: known[k])).ToList();
        var order = Merge(entries, wanted);
        var name = string.IsNullOrWhiteSpace(r.Name) ? r.Id : r.Name;
        Guid jellyfinId;
        if (current is null)
        {
            jellyfinId = await _jellyfin.CreateAsync(link.JellyfinUserId, name, order, ct).ConfigureAwait(false);
        }
        else
        {
            jellyfinId = current.Id;
            var sameName = string.Equals(current.Name, name, StringComparison.Ordinal);
            var sameItems = order.SequenceEqual(entries.Select(e => e.ItemId));
            if (!sameName || !sameItems)
            {
                await _jellyfin.UpdateAsync(link.JellyfinUserId, jellyfinId, sameName ? null : name, sameItems ? null : order, ct).ConfigureAwait(false);
            }
        }

        var keyOf = entries.Where(e => e.Key is not null).GroupBy(e => e.ItemId).ToDictionary(g => g.Key, g => g.First().Key);
        foreach (var (k, id) in wanted)
        {
            keyOf[id] = k;
        }

        local[jellyfinId] = new JellyfinPlaylist(jellyfinId, name, order.Select(i => new JellyfinPlaylistEntry(i, keyOf.GetValueOrDefault(i))).ToList(), _time.GetUtcNow().UtcDateTime);
        link.Playlists[r.Id] = new PlaylistLink
        {
            JellyfinId = jellyfinId,
            Name = name,
            Keys = wanted.Select(w => w.Key).ToList(),
            RemoteKeys = remoteKeys,
            CreatedAt = r.CreatedAt,
            UpdatedAt = r.UpdatedAt,
            SyncedAt = NowMs(),
        };
    }

    /// <summary>Brings tracks into the library (like search results: discovered .strm files) and finds their items.</summary>
    private async Task<Dictionary<string, Guid>> MaterializeAsync(IReadOnlyList<Item> tracks, CancellationToken ct)
    {
        var found = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (tracks.Count == 0)
        {
            return found;
        }

        var write = await _library.WriteDiscoveredAsync(tracks.Select(LibrarySync.FromTrack).ToList(), new Dictionary<string, string>(), _time.GetUtcNow(), ct).ConfigureAwait(false);
        var dirs = new HashSet<string>(write.ChangedDirs, StringComparer.OrdinalIgnoreCase);
        foreach (var path in write.Tracks.Values)
        {
            if (_jellyfin.FindItem(path) is null && Path.GetDirectoryName(path) is { } dir)
            {
                dirs.Add(dir); // on disk but not in Jellyfin yet (written by the library sync before a scan)
            }
        }

        if (dirs.Count > 0)
        {
            var requests = write.Tracks.Values.Select(p => new IndexRequest(p, 0, 0, 0, [])).ToList();
            await _indexer.IndexAsync(dirs, requests, ct).ConfigureAwait(false);
        }

        foreach (var (key, path) in write.Tracks)
        {
            if (_jellyfin.FindItem(path) is { } id)
            {
                found[key] = id;
            }
        }

        if (found.Count < tracks.Count)
        {
            _logger.LogInformation("{Missing} Musicaar playlist tracks could not be brought into Jellyfin (is the library folder in a Music library?)", tracks.Count - found.Count);
        }

        return found;
    }

    private sealed class SyncException(string message) : Exception(message);
}
