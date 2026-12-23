using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// Materializes the chosen Musicaar music as a folder of .strm files a Jellyfin Music library scans:
/// "{Album artist}/{Album}/{NN - }{Title}.strm" (content: the Musicaar stream URL), a "{name}.musicaar.json"
/// metadata sidecar per track, a "{name}.lrc" (or ".txt") lyric file when Musicaar has lyrics, and "folder.jpg" album
/// covers. Playlists are not files: they become private Jellyfin playlists (<see cref="LibraryPlaylists"/>).
/// Only files listed in "{LibraryPath}/.musicaar-sync.json" are ever rewritten or deleted. A track already on disk keeps
/// its path (a new path would be a new Jellyfin item, without its playlists, favorites and plays), and a track no longer
/// synced that is in use in Jellyfin is handed over to search discovery instead of being deleted.
/// Inspired by the .strm sync of FaserF/youtube-jellyfin (MIT); no code copied.
/// </summary>
public partial class LibrarySync : IDisposable
{
    /// <summary>The most tracks the library holds.</summary>
    public const int MaxTracks = 5000;

    /// <summary>The manifest of the files the sync wrote (a dot file: Jellyfin ignores it).</summary>
    public const string ManifestName = ".musicaar-sync.json";

    private const string StatusName = "last-sync.json";
    private const string CoverName = "folder.jpg";
    private const string ArtistCoverPrefix = "artist:";
    private const int Concurrency = 4;
    private const long MaxImageBytes = 10 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly MusicaarClient _client;
    private readonly BackupStore _backup;
    private readonly ILogger<LibrarySync> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _filesLock = new(1, 1); // the manifest and the files: sync, discovery and cleanup take turns
    private SyncResult? _last;
    private bool _lastLoaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibrarySync"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="backup">The imported backup.</param>
    /// <param name="logger">The logger.</param>
    public LibrarySync(MusicaarClient client, BackupStore backup, ILogger<LibrarySync> logger)
    {
        _client = client;
        _backup = backup;
        _logger = logger;
        Playlists = new LibraryPlaylists(() => _backup.DataFolder, logger);
    }

    /// <summary>Gets the library sync's playlists, made private Jellyfin playlists of one user after the scan.</summary>
    public LibraryPlaylists Playlists { get; }

    /// <summary>Gets the outcome of the last sync (kept across restarts), or null.</summary>
    public SyncResult? LastResult
    {
        get
        {
            if (!_lastLoaded)
            {
                try
                {
                    var path = Path.Combine(_backup.DataFolder, StatusName);
                    _last = File.Exists(path) ? JsonSerializer.Deserialize<SyncResult>(File.ReadAllText(path), Json) : null;
                }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
                {
                    _last = null;
                }

                _lastLoaded = true;
            }

            return _last;
        }
    }

    /// <summary>
    /// Syncs the library folder with the configuration and the imported backup.
    /// </summary>
    /// <param name="progress">Reports 0-100.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="warning">A problem the caller found (e.g. the folder is in no Jellyfin library), kept in the result.</param>
    /// <param name="isKept">
    /// Tells whether the track at a .strm path (full) is in use in Jellyfin (in a playlist, a favorite, played): such a
    /// track is not deleted when it leaves the sync but becomes a discovered one. Null: nothing is kept.
    /// </param>
    /// <returns>The outcome (also kept as <see cref="LastResult"/>).</returns>
    public async Task<SyncResult> RunAsync(IProgress<double>? progress, CancellationToken ct, string? warning = null, Func<string, bool>? isKept = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var result = new SyncResult();
        var problems = new List<string>();
        try
        {
            await RunInternalAsync(result, problems, isKept, progress, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogError(e, "Musicaar library sync failed");
            problems.Add(e.Message);
        }
        finally
        {
            _gate.Release();
        }

        if (!string.IsNullOrEmpty(warning))
        {
            problems.Add(warning);
        }

        result.Error = problems.Count > 0 ? string.Join(" ", problems) : null;
        result.Time = DateTimeOffset.UtcNow;
        SaveStatus(result);
        progress?.Report(100);
        return result;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Lays the tracks and playlists out as files (no I/O): relative path → text content, and album covers.
    /// </summary>
    /// <param name="tracks">The tracks (deduplicated).</param>
    /// <param name="playlists">The playlists (track keys "source:id").</param>
    /// <param name="streamUri">Builds a track's stream URL.</param>
    /// <param name="existing">
    /// The .strm files already on disk ("source:id" → relative path): those tracks stay where they are, whatever their
    /// planned name (a stable path keeps the Jellyfin item, with its playlists, favorites and plays).
    /// </param>
    /// <returns>The plan.</returns>
    internal static LibraryPlan BuildPlan(
        IReadOnlyList<PlannedTrack> tracks,
        IReadOnlyList<PlannedPlaylist> playlists,
        Func<string, string, Uri?> streamUri,
        IReadOnlyDictionary<string, string>? existing = null)
    {
        var plan = new LibraryPlan();
        var artistDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var albumDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trackPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        existing ??= new Dictionary<string, string>(StringComparer.Ordinal);

        // the files already there come first: their names are taken, and their folders' spelling is reused
        foreach (var t in tracks)
        {
            if (existing.TryGetValue(MusicaarIds.ProviderValue(t.Track.Source!, t.Track.Id), out var kept))
            {
                names.Add(kept[..^LibraryPaths.StrmExt.Length]);
                var parts = kept.Split('/');
                if (parts.Length >= 3)
                {
                    artistDirs.TryAdd(parts[0], parts[0]);
                    albumDirs.TryAdd(parts[0] + "/" + parts[1], parts[0] + "/" + parts[1]);
                }
            }
        }

        foreach (var t in tracks)
        {
            var source = t.Track.Source!;
            var url = streamUri(source, t.Track.Id);
            if (url is null)
            {
                continue;
            }

            var artistName = t.AlbumArtists.FirstOrDefault() ?? t.Track.ArtistNames.FirstOrDefault();
            string artist;
            string albumDir;
            string rel;
            if (existing.TryGetValue(MusicaarIds.ProviderValue(source, t.Track.Id), out var kept))
            {
                rel = kept[..^LibraryPaths.StrmExt.Length];
                albumDir = rel.Contains('/', StringComparison.Ordinal) ? rel[..rel.LastIndexOf('/')] : string.Empty;
                artist = albumDir.Contains('/', StringComparison.Ordinal) ? albumDir[..albumDir.LastIndexOf('/')] : string.Empty;
            }
            else
            {
                artist = LibraryPaths.Sanitize(artistName, LibraryPaths.MaxDirName, "Unknown Artist");
                if (string.Equals(artist, LibraryPaths.PlaylistsDir, StringComparison.OrdinalIgnoreCase))
                {
                    artist += " _";
                }

                // one spelling per folder: "ABBA" and "Abba" are the same folder on Windows
                artist = artistDirs.TryAdd(artist, artist) ? artist : artistDirs[artist];
                var albumSegment = t.Album is null ? LibraryPaths.SinglesDir : LibraryPaths.Sanitize(t.Album, LibraryPaths.MaxDirName);
                var albumKey = LibraryPaths.Join(artist, albumSegment);
                albumDir = albumDirs.TryAdd(albumKey, albumKey) ? albumKey : albumDirs[albumKey];

                var baseName = LibraryPaths.TrackFileName(t.Track.Title ?? t.Track.Id, t.TrackNumber, t.AlbumSize);
                rel = LibraryPaths.Join(albumDir, baseName);
                if (!names.Add(rel))
                {
                    rel = LibraryPaths.Join(albumDir, LibraryPaths.Sanitize(baseName + " [" + t.Track.Id + "]", LibraryPaths.MaxFileName + 20));
                    names.Add(rel);
                }
            }

            plan.Files[rel + LibraryPaths.StrmExt] = url.AbsoluteUri;
            plan.Files[rel + LibraryPaths.SidecarExt] = JsonSerializer.Serialize(ToSidecar(t), Json);
            trackPaths[MusicaarIds.ProviderValue(source, t.Track.Id)] = rel + LibraryPaths.StrmExt;
            plan.TrackPaths[MusicaarIds.ProviderValue(source, t.Track.Id)] = rel + LibraryPaths.StrmExt;
            plan.Tracks++;

            if (t.Album is not null && !string.IsNullOrEmpty(t.Cover) && albumDir.Length > 0)
            {
                plan.Covers.TryAdd(LibraryPaths.Join(albumDir, CoverName), t.Cover);
            }

            // the artist's picture, looked up by browse id when the folder has none
            var artistId = t.Track.Artists.FirstOrDefault(a => string.Equals(a.Name, artistName, StringComparison.OrdinalIgnoreCase))?.Id;
            if (!string.IsNullOrEmpty(artistId) && artist.Length > 0)
            {
                plan.Covers.TryAdd(LibraryPaths.Join(artist, CoverName), ArtistCoverPrefix + artistId);
            }
        }

        // playlists are not files: a playlist file in a library is public to every user of it (PlaylistResolver sets
        // OpenAccess), so they become private Jellyfin playlists of one user after the scan (LibraryPlaylists)
        var playlistNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in playlists)
        {
            var baseName = string.IsNullOrWhiteSpace(p.Name) ? "Playlist" : p.Name.Trim();
            var name = baseName;
            for (var n = 2; !playlistNames.Add(name); n++)
            {
                name = baseName + " (" + n.ToString(CultureInfo.InvariantCulture) + ")";
            }

            plan.Playlists.Add(new PlaylistFiles(name, p.Keys.Where(trackPaths.ContainsKey).Select(k => trackPaths[k]).ToList()));
        }

        return plan;
    }

    /// <summary>Resolves a manifest path inside the library folder.</summary>
    /// <param name="root">The library folder (full path).</param>
    /// <param name="rel">The relative path ('/' separators).</param>
    /// <returns>The full path, or null when it would leave the folder.</returns>
    internal static string? Resolve(string root, string rel)
    {
        if (string.IsNullOrWhiteSpace(rel))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.Ordinal) ? full : null;
    }

    /// <summary>Releases the sync lock.</summary>
    /// <param name="disposing">Whether called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lyricsCts.Cancel();
            _lyricsCts.Dispose();
            Playlists.Dispose();
            _gate.Dispose();
            _filesLock.Dispose();
        }
    }

    private static TrackSidecar ToSidecar(PlannedTrack t) => new()
    {
        Source = t.Track.Source!,
        Id = t.Track.Id,
        Title = t.Track.Title ?? t.Track.Id,
        Artists = t.Track.ArtistNames.ToList(),
        Album = t.Album,
        AlbumArtists = t.AlbumArtists.ToList(),
        TrackNumber = t.TrackNumber,
        Year = t.Year,
        DurationSec = t.Track.DurationSec,
        Kind = t.Track.Kind,
    };

    /// <summary>The tracks of an album, numbered and filed under it.</summary>
    /// <param name="album">The album.</param>
    /// <param name="fallbackTitle">The title used when the album has none.</param>
    /// <returns>The planned tracks.</returns>
    internal static List<PlannedTrack> AlbumTracks(AlbumResponse album, string fallbackTitle)
    {
        var tracks = album.Tracks.Where(IsTrack).ToList();
        var albumArtists = album.Album.ArtistNames;
        return tracks.Select((t, i) => new PlannedTrack(
            t,
            album.Album.Title ?? t.Album?.Name ?? fallbackTitle,
            albumArtists.Count > 0 ? albumArtists : t.ArtistNames.Take(1).ToList(),
            i + 1,
            tracks.Count,
            ParseYear(album.Album.Year),
            album.Album.BestImage ?? t.BestImage)).ToList();
    }

    /// <summary>A loose track (search result, playlist entry), filed under its own album when it names one.</summary>
    /// <param name="t">The track.</param>
    /// <returns>The planned track.</returns>
    internal static PlannedTrack FromTrack(Item t)
    {
        var album = string.IsNullOrWhiteSpace(t.Album?.Name) ? null : t.Album.Name.Trim();
        var first = t.ArtistNames.FirstOrDefault();
        return new PlannedTrack(t, album, first is null ? [] : [first], null, 0, null, t.BestImage);
    }

    private static int? ParseYear(string? year)
        => year is { Length: >= 4 } && int.TryParse(year.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y > 1000 ? y : null;

    private static bool IsTrack(Item t) => !string.IsNullOrEmpty(t.Source) && !string.IsNullOrEmpty(t.Id);

    private async Task RunInternalAsync(SyncResult result, List<string> problems, Func<string, bool>? isKept, IProgress<double>? progress, CancellationToken ct)
    {
        var config = _client.Config;
        if (!config.LibrarySyncEnabled || string.IsNullOrWhiteSpace(config.LibraryPath))
        {
            problems.Add("The library sync is off, or its folder is not set.");
            return;
        }

        if (!Path.IsPathFullyQualified(config.LibraryPath.Trim()))
        {
            problems.Add("The library folder must be an absolute path.");
            return;
        }

        if (await _client.HealthAsync(ct).ConfigureAwait(false) is null)
        {
            // never empty the library because the server is down
            problems.Add("Musicaar is not reachable: nothing changed.");
            return;
        }

        progress?.Report(5);
        var (tracks, playlists, failures) = await CollectAsync(config, problems, ct).ConfigureAwait(false);
        progress?.Report(50);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.LibraryPath.Trim()));
        Directory.CreateDirectory(root);
        await ApplyAsync(root, tracks, playlists, allowRemove: failures == 0, isKept, result, progress, ct).ConfigureAwait(false);
        if (failures > 0)
        {
            problems.Add(failures.ToString(CultureInfo.InvariantCulture) + " collection(s) could not be read: no file was removed.");
        }

        _logger.LogInformation(
            "Musicaar library sync: {Tracks} tracks, {Playlists} playlists, {Written} written, {Removed} removed, {Skipped} not ours",
            result.Tracks,
            result.Playlists,
            result.Written,
            result.Removed,
            result.Skipped);
    }

    private async Task<(List<PlannedTrack> Tracks, List<PlannedPlaylist> Playlists, int Failures)> CollectAsync(
        PluginConfiguration config,
        List<string> problems,
        CancellationToken ct)
    {
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct };
        var ordered = new List<PlannedTrack>();
        var playlists = new List<PlannedPlaylist>();
        var failures = 0;

        // (a) albums and playlists named in the configuration
        var refs = (config.SyncedCollections ?? []).Select(v => (Value: v, Ref: CollectionRef.Parse(v))).ToList();
        foreach (var bad in refs.Where(r => r.Ref is null && !string.IsNullOrWhiteSpace(r.Value)))
        {
            problems.Add("Not an album or playlist: " + bad.Value.Trim() + ".");
        }

        var valid = refs.Where(r => r.Ref is not null).Select(r => r.Ref!).Distinct().ToList();
        var fetched = new (List<PlannedTrack>? Tracks, PlannedPlaylist? Playlist)[valid.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, valid.Count), parallel, async (i, token) =>
        {
            fetched[i] = await FetchCollectionAsync(valid[i], token).ConfigureAwait(false);
        }).ConfigureAwait(false);

        for (var i = 0; i < valid.Count; i++)
        {
            if (fetched[i].Tracks is null)
            {
                failures++;
                _logger.LogWarning("Musicaar {Kind} {Id} could not be read", valid[i].Kind, valid[i].Id);
                continue;
            }

            ordered.AddRange(fetched[i].Tracks!);
            if (fetched[i].Playlist is not null)
            {
                playlists.Add(fetched[i].Playlist!);
            }
        }

        // (d) the Musicaar home and charts, as playlists and albums every app shows
        if (config.HomePlaylistsEnabled)
        {
            var homeTask = _client.HomeAsync(ct);
            var chartsTask = _client.ChartsAsync(ct);
            var home = HomeCollections.From(await homeTask.ConfigureAwait(false), await chartsTask.ConfigureAwait(false));
            if (home.SongShelves.Count == 0 && home.Collections.Count == 0)
            {
                failures++;
                _logger.LogWarning("Musicaar home and charts could not be read");
            }

            var names = new HashSet<string>(playlists.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var (name, songs) in home.SongShelves)
            {
                var items = songs.Select(FromTrack).ToList();
                ordered.AddRange(items);
                if (names.Add(name))
                {
                    playlists.Add(new PlannedPlaylist(name, items.Select(t => MusicaarIds.ProviderValue(t.Track.Source!, t.Track.Id)).ToList()));
                }
            }

            var homeFetched = new (List<PlannedTrack>? Tracks, PlannedPlaylist? Playlist)[home.Collections.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, home.Collections.Count), parallel, async (i, token) =>
            {
                homeFetched[i] = await FetchCollectionAsync(home.Collections[i], token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            foreach (var (tracks, playlist) in homeFetched)
            {
                if (tracks is null)
                {
                    continue; // one chart or release missing: the others still come, nothing else is held back
                }

                ordered.AddRange(tracks);
                if (playlist is not null && names.Add(playlist.Name))
                {
                    playlists.Add(playlist);
                }
            }
        }

        // (b, c) the imported backup's saved songs and chosen playlists
        var backup = _backup.Load();
        if (backup is not null)
        {
            var index = BackupStore.TrackIndex(backup);
            if (config.SyncBackupLibrary)
            {
                ordered.AddRange(BackupStore.LibraryTracks(backup).Where(IsTrack).Select(FromTrack));
            }

            var wanted = new HashSet<string>(config.SyncedBackupPlaylists ?? [], StringComparer.Ordinal);
            var chosen = backup.Playlists!.Where(p => wanted.Contains(p.Id)).ToList();
            var missing = chosen.SelectMany(p => p.Items).Select(r => r.Key()).Where(k => !index.ContainsKey(k)).Distinct().Take(MaxTracks).ToList();
            var found = new ConcurrentDictionary<string, Item>(StringComparer.Ordinal);
            await Parallel.ForEachAsync(missing, parallel, async (key, token) =>
            {
                if (MusicaarIds.TryParseTrack(key, out var source, out var id)
                    && await _client.TrackAsync(source, id, token).ConfigureAwait(false) is { } t)
                {
                    t.Source ??= source;
                    found[key] = t;
                }
            }).ConfigureAwait(false);

            foreach (var p in chosen)
            {
                var keys = new List<string>();
                foreach (var key in p.Items.Select(r => r.Key()))
                {
                    if (index.TryGetValue(key, out var t) || found.TryGetValue(key, out t))
                    {
                        ordered.Add(FromTrack(t));
                        keys.Add(key);
                    }
                }

                playlists.Add(new PlannedPlaylist(p.Name, keys));
            }
        }

        // one file per track: album entries (with track numbers) win over playlist/library ones
        var unique = new List<PlannedTrack>();
        var at = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in ordered)
        {
            var key = MusicaarIds.ProviderValue(t.Track.Source!, t.Track.Id);
            if (at.TryGetValue(key, out var i))
            {
                if (unique[i].TrackNumber is null && t.TrackNumber is not null)
                {
                    unique[i] = t;
                }

                continue;
            }

            if (unique.Count >= MaxTracks)
            {
                problems.Add("Only the first " + MaxTracks.ToString(CultureInfo.InvariantCulture) + " tracks are synced.");
                break;
            }

            at[key] = unique.Count;
            unique.Add(t);
        }

        return (unique, playlists, failures);
    }

    private async Task<(List<PlannedTrack>? Tracks, PlannedPlaylist? Playlist)> FetchCollectionAsync(CollectionRef r, CancellationToken ct)
    {
        if (r.Kind == CollectionKind.Album)
        {
            var album = await _client.AlbumAsync(r.Id, ct).ConfigureAwait(false);
            if (album is null)
            {
                return (null, null);
            }

            return (AlbumTracks(album, r.Id), null);
        }

        var playlist = await _client.PlaylistAsync(r.Id, ct).ConfigureAwait(false);
        if (playlist is null)
        {
            return (null, null);
        }

        var items = playlist.Tracks.Where(IsTrack).Select(FromTrack).ToList();
        var keys = items.Select(t => MusicaarIds.ProviderValue(t.Track.Source!, t.Track.Id)).ToList();
        return (items, new PlannedPlaylist(playlist.Playlist.Title ?? r.Id, keys));
    }

    private async Task ApplyAsync(
        string root,
        List<PlannedTrack> tracks,
        List<PlannedPlaylist> playlists,
        bool allowRemove,
        Func<string, bool>? isKept,
        SyncResult result,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        await _filesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var manifestPath = Path.Combine(root, ManifestName);
            var manifest = LoadManifest(manifestPath);
            var plan = BuildPlan(tracks, playlists, _client.StreamUri, ExistingTracks(root, manifest, tracks));
            result.Tracks = plan.Tracks;
            result.Playlists = plan.Playlists.Count;
            await ApplyLockedAsync(root, manifestPath, manifest, plan, allowRemove, isKept, result, progress, ct).ConfigureAwait(false);
            result.PlaylistFiles = plan.Playlists
                .Select(p => new PlaylistFiles(p.Name, p.Tracks.Select(rel => Resolve(root, rel)).OfType<string>().ToList()))
                .ToList();
            result.Complete = allowRemove;
        }
        finally
        {
            _filesLock.Release();
        }
    }

    /// <summary>The tracks of the plan whose .strm is already on disk (synced or discovered): "source:id" → relative path.</summary>
    private static Dictionary<string, string> ExistingTracks(string root, SyncManifest manifest, List<PlannedTrack> tracks)
    {
        var existing = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in tracks)
        {
            var key = MusicaarIds.ProviderValue(t.Track.Source!, t.Track.Id);
            if (manifest.Tracks.TryGetValue(key, out var s) && IsStrmOnDisk(root, s))
            {
                existing[key] = s;
            }
            else if (manifest.Discovered.TryGetValue(key, out var d) && IsStrmOnDisk(root, d.Path))
            {
                existing[key] = d.Path;
            }
        }

        return existing;
    }

    private static bool IsStrmOnDisk(string root, string rel)
        => rel.EndsWith(LibraryPaths.StrmExt, StringComparison.OrdinalIgnoreCase) && Resolve(root, rel) is { } full && File.Exists(full);

    private async Task ApplyLockedAsync(
        string root,
        string manifestPath,
        SyncManifest manifest,
        LibraryPlan plan,
        bool allowRemove,
        Func<string, bool>? isKept,
        SyncResult result,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        // discovered files may be overwritten (adopted) by the sync, never removed by it
        var owned = new HashSet<string>(manifest.Files.Concat(DiscoveredPaths(manifest)), StringComparer.OrdinalIgnoreCase);
        var dirs = new HashSet<string>(manifest.Dirs, StringComparer.OrdinalIgnoreCase);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var released = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // synced files handed over to discovery

        try
        {
            var done = 0;
            foreach (var (rel, content) in plan.Files)
            {
                ct.ThrowIfCancellationRequested();
                var full = Resolve(root, rel);
                if (full is null)
                {
                    continue;
                }

                var bytes = Utf8.GetBytes(content);
                if (File.Exists(full))
                {
                    var same = (await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false)).AsSpan().SequenceEqual(bytes);
                    if (!same && !owned.Contains(rel))
                    {
                        result.Skipped++; // someone else's file: never touch it
                        continue;
                    }

                    keep.Add(rel);
                    if (same)
                    {
                        continue;
                    }
                }
                else
                {
                    CreateDirs(root, rel, dirs);
                }

                await File.WriteAllBytesAsync(full, bytes, ct).ConfigureAwait(false);
                keep.Add(rel);
                result.Written++;
                if (++done % 200 == 0)
                {
                    progress?.Report(50 + (35.0 * done / plan.Files.Count));
                }
            }

            progress?.Report(85);
            await WriteCoversAsync(root, plan, owned, keep, result, ct).ConfigureAwait(false);
            progress?.Report(90);
            var lyricTracks = plan.TrackPaths.Where(t => keep.Contains(t.Value))
                .Concat(manifest.Discovered.Select(d => new KeyValuePair<string, string>(d.Key, d.Value.Path)));
            result.Lyrics = await WriteLyricsAsync(root, manifest, lyricTracks, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            progress?.Report(95);
            result.Removed += AdoptDiscovered(root, manifest, plan, keep);
            if (allowRemove && isKept is not null)
            {
                ReleaseKeptTracks(root, manifest, plan, keep, released, isKept);
            }

            foreach (var rel in manifest.Files.Where(f => !keep.Contains(f) && !released.Contains(f)))
            {
                var full = Resolve(root, rel);
                if (full is null)
                {
                    continue;
                }

                if (!allowRemove)
                {
                    keep.Add(rel);
                    continue;
                }

                if (File.Exists(full))
                {
                    File.Delete(full);
                    result.Removed++;
                }

                result.Removed += DeleteLyrics(full);
            }

            // the folders the sync created, deepest first, once nothing is left in them
            foreach (var rel in dirs.OrderByDescending(d => d.Count(c => c == '/')).ToList())
            {
                var full = Resolve(root, rel);
                if (full is null || !Directory.Exists(full))
                {
                    dirs.Remove(rel);
                }
                else if (!Directory.EnumerateFileSystemEntries(full).Any())
                {
                    Directory.Delete(full);
                    dirs.Remove(rel);
                }
            }
        }
        finally
        {
            // also after a cancellation or an error: what was written is ours
            var files = keep.Concat(manifest.Files.Where(f => !keep.Contains(f) && !released.Contains(f) && Resolve(root, f) is { } p && File.Exists(p)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tracks = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, rel) in manifest.Tracks.Concat(plan.TrackPaths))
            {
                if (files.Contains(rel))
                {
                    tracks[key] = rel;
                }
            }

            manifest.Files = files.Order(StringComparer.Ordinal).ToList();
            manifest.Dirs = dirs.Order(StringComparer.Ordinal).ToList();
            manifest.Tracks = tracks;
            manifest.DiscoveredFiles = manifest.DiscoveredFiles.Where(f => !files.Contains(f)).ToList();
            // a file is either the sync's or discovery's, never both: synced wins
            manifest.Discovered = manifest.Discovered.Where(d => !files.Contains(d.Value.Path))
                .ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);
            manifest.NoLyrics = manifest.NoLyrics.Where(n => tracks.ContainsKey(n.Key) || manifest.Discovered.ContainsKey(n.Key))
                .ToDictionary(n => n.Key, n => n.Value, StringComparer.Ordinal);
            await SaveManifestAsync(manifestPath, manifest).ConfigureAwait(false);
        }
    }

    private async Task WriteCoversAsync(string root, LibraryPlan plan, HashSet<string> owned, HashSet<string> keep, SyncResult result, CancellationToken ct)
    {
        var toDownload = new List<(string Rel, string Full, string Url)>();
        foreach (var (rel, url) in plan.Covers)
        {
            var full = Resolve(root, rel);
            if (full is null)
            {
                continue;
            }

            if (File.Exists(full))
            {
                if (owned.Contains(rel))
                {
                    keep.Add(rel); // ours already: no download again
                }

                continue;
            }

            toDownload.Add((rel, full, url));
        }

        var written = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(
            toDownload,
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (c, token) =>
            {
                var url = c.Url;
                if (url.StartsWith(ArtistCoverPrefix, StringComparison.Ordinal))
                {
                    var artist = await _client.ArtistAsync(url[ArtistCoverPrefix.Length..], token).ConfigureAwait(false);
                    url = artist?.Artist.BestImage;
                }

                var bytes = url is null ? null : await _client.GetBytesAsync(url, MaxImageBytes, token).ConfigureAwait(false);
                if (bytes is { Length: > 0 } && Directory.Exists(Path.GetDirectoryName(c.Full)))
                {
                    await File.WriteAllBytesAsync(c.Full, bytes, token).ConfigureAwait(false);
                    written.Add(c.Rel);
                }
            }).ConfigureAwait(false);

        foreach (var rel in written)
        {
            keep.Add(rel);
            result.Written++;
        }
    }

    private static void CreateDirs(string root, string rel, HashSet<string> dirs)
    {
        var parts = rel.Split('/');
        var current = string.Empty;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            current = current.Length == 0 ? parts[i] : current + "/" + parts[i];
            var full = Resolve(root, current);
            if (full is not null && !Directory.Exists(full))
            {
                Directory.CreateDirectory(full);
                dirs.Add(current);
            }
        }
    }

    /// <summary>The files of the discovered tracks (.strm and sidecar) and the covers discovery downloaded.</summary>
    private static IEnumerable<string> DiscoveredPaths(SyncManifest manifest)
        => manifest.Discovered.Values.SelectMany(d => new[] { d.Path, SidecarOf(d.Path) }).Concat(manifest.DiscoveredFiles);

    private static string SidecarOf(string strmRel) => strmRel[..^LibraryPaths.StrmExt.Length] + LibraryPaths.SidecarExt;

    /// <summary>
    /// The tracks the sync no longer writes that are in use in Jellyfin (in a playlist, a favorite, played) are not
    /// deleted: they become discovered tracks (used now), so the discovery cleanup keeps them while they are in use.
    /// The album and artist covers of their folders go along (removed with the last discovered track of the folder).
    /// </summary>
    private void ReleaseKeptTracks(string root, SyncManifest manifest, LibraryPlan plan, HashSet<string> keep, HashSet<string> released, Func<string, bool> isKept)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, rel) in manifest.Tracks)
        {
            if (keep.Contains(rel) || plan.TrackPaths.ContainsKey(key) || Resolve(root, rel) is not { } full || !File.Exists(full))
            {
                continue;
            }

            bool inUse;
            try
            {
                inUse = isKept(full);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Could not tell whether {Path} is in use: kept", full);
                inUse = true; // when in doubt, never delete
            }

            if (inUse)
            {
                manifest.Discovered[key] = new DiscoveredTrack { Path = rel, Added = now, LastUsed = now };
                released.Add(rel);
                released.Add(SidecarOf(rel));
            }
        }

        if (released.Count == 0)
        {
            return;
        }

        foreach (var rel in manifest.Files.Where(f => !keep.Contains(f) && f.EndsWith("/" + CoverName, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var dir = rel[..^CoverName.Length]; // with its trailing '/'
            if (released.Any(r => r.StartsWith(dir, StringComparison.OrdinalIgnoreCase)))
            {
                released.Add(rel);
                manifest.DiscoveredFiles.Add(rel);
            }
        }
    }

    /// <summary>
    /// Synced entries win over discovered ones: a discovered track the sync now writes stops being discovered. The sync
    /// writes it at its discovered path (see <see cref="BuildPlan"/>); a leftover is removed only when that file is gone.
    /// </summary>
    /// <returns>The number of files removed.</returns>
    private static int AdoptDiscovered(string root, SyncManifest manifest, LibraryPlan plan, HashSet<string> keep)
    {
        var removed = 0;
        foreach (var (key, d) in manifest.Discovered.ToList())
        {
            if (keep.Contains(d.Path))
            {
                manifest.Discovered.Remove(key); // the sync wrote (or kept) the very same file: it is the sync's now
                continue;
            }

            if (plan.TrackPaths.TryGetValue(key, out var syncedRel) && keep.Contains(syncedRel))
            {
                foreach (var rel in new[] { d.Path, SidecarOf(d.Path) })
                {
                    if (!keep.Contains(rel) && Resolve(root, rel) is { } full && File.Exists(full))
                    {
                        File.Delete(full);
                        removed++;
                    }
                }

                if (!keep.Contains(d.Path) && Resolve(root, d.Path) is { } strm)
                {
                    removed += DeleteLyrics(strm);
                }

                manifest.Discovered.Remove(key);
            }
        }

        return removed;
    }

    private SyncManifest LoadManifest(string path)
    {
        try
        {
            var m = File.Exists(path) ? JsonSerializer.Deserialize<SyncManifest>(File.ReadAllText(path), Json) ?? new SyncManifest() : new SyncManifest();
            // older manifests lack the newer fields
            m.Files ??= [];
            m.Dirs ??= [];
            m.Tracks ??= new(StringComparer.Ordinal);
            m.Discovered ??= new(StringComparer.Ordinal);
            m.DiscoveredFiles ??= [];
            m.NoLyrics ??= new(StringComparer.Ordinal);
            return m;
        }
        catch (JsonException e)
        {
            // an unreadable manifest only means nothing is removed this time
            _logger.LogWarning(e, "Ignoring the unreadable {Manifest}", path);
            return new SyncManifest();
        }
    }

    private static Task SaveManifestAsync(string path, SyncManifest manifest)
        => File.WriteAllTextAsync(path, JsonSerializer.Serialize(manifest, Json), Utf8, CancellationToken.None);

    private void SaveStatus(SyncResult result)
    {
        _last = result;
        _lastLoaded = true;
        try
        {
            File.WriteAllText(Path.Combine(_backup.DataFolder, StatusName), JsonSerializer.Serialize(result, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(e, "Could not save the Musicaar sync status");
        }
    }
}
