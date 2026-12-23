using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// Search discovery's side of the library folder: the tracks a search found are written like synced ones, but listed
/// in the manifest as "discovered" (with the last time they were used) so an unused one can go again later.
/// Synced files always win: discovery never rewrites or deletes a file of the sync, and the sync adopts a discovered
/// track it writes itself.
/// </summary>
public partial class LibrarySync
{
    /// <summary>Gets the full path of the library folder, or null when it is not set (or not absolute).</summary>
    /// <returns>The path without a trailing separator.</returns>
    internal string? LibraryRoot()
    {
        var path = _client.Config.LibraryPath?.Trim();
        return string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    /// <summary>
    /// Writes the tracks a search found that are not in the library yet (.strm, sidecar and album cover) and marks them
    /// discovered. Tracks already there (synced or discovered) are only reported, and a discovered one counts as used now.
    /// </summary>
    /// <param name="tracks">The tracks, best first.</param>
    /// <param name="artistImages">Artist browse id → picture URL, for the artist folders' pictures (others get none).</param>
    /// <param name="now">The current time.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Where each track is, and the folders that changed.</returns>
    internal async Task<DiscoveryWrite> WriteDiscoveredAsync(
        IReadOnlyList<PlannedTrack> tracks,
        IReadOnlyDictionary<string, string> artistImages,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var outcome = new DiscoveryWrite();
        var root = LibraryRoot();
        if (root is null || tracks.Count == 0)
        {
            return outcome;
        }

        await _filesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(root);
            var manifestPath = Path.Combine(root, ManifestName);
            var manifest = LoadManifest(manifestPath);
            var plan = BuildPlan(tracks, [], _client.StreamUri);
            var synced = new HashSet<string>(manifest.Files, StringComparer.OrdinalIgnoreCase);
            var dirs = new HashSet<string>(manifest.Dirs, StringComparer.OrdinalIgnoreCase);
            var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // album folders that got a track
            var written = new List<string>(); // the discovered tracks found or written: their lyrics come in the background

            try
            {
                foreach (var t in tracks)
                {
                    ct.ThrowIfCancellationRequested();
                    var key = MusicaarIds.ProviderValue(t.Track.Source!, t.Track.Id);
                    if (outcome.Tracks.ContainsKey(key) || !plan.TrackPaths.TryGetValue(key, out var planned))
                    {
                        continue;
                    }

                    if (manifest.Tracks.TryGetValue(key, out var s) && Resolve(root, s) is { } sf && File.Exists(sf))
                    {
                        outcome.Tracks[key] = sf;
                        continue;
                    }

                    if (manifest.Discovered.TryGetValue(key, out var d) && Resolve(root, d.Path) is { } df && File.Exists(df))
                    {
                        d.LastUsed = now;
                        outcome.Tracks[key] = df;
                        if (await NumberInAlbumAsync(root, d.Path, plan.Files[SidecarOf(planned)], ct).ConfigureAwait(false))
                        {
                            newDirs.Add(Path.GetDirectoryName(df)!);
                        }

                        continue;
                    }

                    var strm = plan.Files[planned];
                    var sidecar = plan.Files[SidecarOf(planned)];
                    var rel = FreeTrackPath(root, MatchSpelling(root, planned, spelling), t.Track.Id, strm, synced, out var existing);
                    if (rel is null)
                    {
                        continue; // only other people's files there
                    }

                    var full = Resolve(root, rel)!;
                    if (existing)
                    {
                        outcome.Tracks[key] = full; // the sync's own file for this very track
                        continue;
                    }

                    CreateDirs(root, rel, dirs);
                    await File.WriteAllBytesAsync(full, Utf8.GetBytes(strm), ct).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(Resolve(root, SidecarOf(rel))!, Utf8.GetBytes(sidecar), ct).ConfigureAwait(false);
                    manifest.Discovered[key] = new DiscoveredTrack { Path = rel, Added = now, LastUsed = now };
                    outcome.Tracks[key] = full;
                    outcome.Written++;
                    newDirs.Add(Path.GetDirectoryName(full)!);
                }

                await WriteDiscoveredCoversAsync(root, plan, artistImages, spelling, newDirs, manifest, outcome, ct).ConfigureAwait(false);
                written.AddRange(manifest.Discovered.Where(d => outcome.Tracks.ContainsKey(d.Key)).Select(d => d.Key));
            }
            finally
            {
                manifest.Dirs = dirs.Order(StringComparer.Ordinal).ToList();
                await SaveManifestAsync(manifestPath, manifest).ConfigureAwait(false);
            }

            foreach (var dir in newDirs)
            {
                outcome.ChangedDirs.Add(dir);
            }

            QueueLyrics(written);
        }
        finally
        {
            _filesLock.Release();
        }

        return outcome;
    }

    /// <summary>
    /// Removes the discovered tracks nobody used for <paramref name="retention"/>: not played, not a favorite, not in a
    /// playlist (<paramref name="isKept"/>), and not in a search since. Their covers and emptied folders go with them.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <param name="retention">How long an unused track stays.</param>
    /// <param name="isKept">Tells whether the track at a .strm path (full) is in use.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of tracks removed, and the folders that changed (full paths, some maybe gone).</returns>
    internal async Task<(int Removed, IReadOnlyCollection<string> ChangedDirs)> PruneDiscoveredAsync(
        DateTimeOffset now,
        TimeSpan retention,
        Func<string, bool> isKept,
        CancellationToken ct)
    {
        var root = LibraryRoot();
        var manifestPath = root is null ? null : Path.Combine(root, ManifestName);
        if (root is null || !File.Exists(manifestPath))
        {
            return (0, []);
        }

        await _filesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var manifest = LoadManifest(manifestPath);
            var expired = SelectExpired(manifest, now, retention, (_, d) => Resolve(root, d.Path) is { } p && isKept(p));
            var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in expired)
            {
                var d = manifest.Discovered[key];
                foreach (var rel in new[] { d.Path, SidecarOf(d.Path) })
                {
                    if (Resolve(root, rel) is { } full && File.Exists(full))
                    {
                        File.Delete(full);
                        changed.Add(Path.GetDirectoryName(full)!);
                    }
                }

                if (Resolve(root, d.Path) is { } strm)
                {
                    DeleteLyrics(strm);
                }

                manifest.Discovered.Remove(key);
                manifest.NoLyrics.Remove(key);
            }

            // covers of folders left without tracks, then the folders the plugin created once empty
            foreach (var rel in manifest.DiscoveredFiles.ToList())
            {
                var full = Resolve(root, rel);
                var dir = full is null ? null : Path.GetDirectoryName(full);
                if (full is null || !File.Exists(full))
                {
                    manifest.DiscoveredFiles.Remove(rel);
                }
                else if (dir is not null && !Directory.EnumerateFiles(dir, "*" + LibraryPaths.StrmExt, SearchOption.AllDirectories).Any())
                {
                    File.Delete(full);
                    manifest.DiscoveredFiles.Remove(rel);
                    changed.Add(dir);
                }
            }

            foreach (var rel in manifest.Dirs.OrderByDescending(d => d.Count(c => c == '/')).ToList())
            {
                var full = Resolve(root, rel);
                if (full is null || !Directory.Exists(full))
                {
                    manifest.Dirs.Remove(rel);
                }
                else if (!Directory.EnumerateFileSystemEntries(full).Any())
                {
                    Directory.Delete(full);
                    manifest.Dirs.Remove(rel);
                    changed.Add(full);
                }
            }

            await SaveManifestAsync(manifestPath, manifest).ConfigureAwait(false);
            return (expired.Count, changed);
        }
        finally
        {
            _filesLock.Release();
        }
    }

    /// <summary>
    /// Picks the discovered tracks to remove: unused for <paramref name="retention"/> and not kept. A kept track counts
    /// as used now. Tracks the sync also lists are never picked.
    /// </summary>
    /// <param name="manifest">The manifest (kept tracks get their last use updated).</param>
    /// <param name="now">The current time.</param>
    /// <param name="retention">How long an unused track stays.</param>
    /// <param name="isKept">Tells whether a track ("source:id", entry) is in use; asked only for stale tracks.</param>
    /// <returns>The keys to remove.</returns>
    internal static List<string> SelectExpired(SyncManifest manifest, DateTimeOffset now, TimeSpan retention, Func<string, DiscoveredTrack, bool> isKept)
    {
        var synced = new HashSet<string>(manifest.Files, StringComparer.OrdinalIgnoreCase);
        var expired = new List<string>();
        foreach (var (key, d) in manifest.Discovered)
        {
            if (manifest.Tracks.ContainsKey(key) || synced.Contains(d.Path) || now - d.LastUsed < retention)
            {
                continue;
            }

            if (isKept(key, d))
            {
                d.LastUsed = now;
                continue;
            }

            expired.Add(key);
        }

        return expired;
    }

    /// <summary>
    /// Finds where a track can be written: its planned path, or "{name} [{id}]" when someone else's file is there.
    /// </summary>
    /// <returns>The relative path, or null when both are taken.</returns>
    /// <summary>
    /// A track discovered on its own (a top song, a search hit) has no number in its album; when the album comes in
    /// later, its sidecar takes the album's metadata, so it sorts in place instead of first and unnumbered. Only when
    /// the album is the same (the folder it is in); the file stays where it is (same Jellyfin item).
    /// </summary>
    /// <param name="root">The library folder.</param>
    /// <param name="strmRel">The discovered track's .strm (relative).</param>
    /// <param name="planned">The sidecar the album gives it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the sidecar was rewritten.</returns>
    private static async Task<bool> NumberInAlbumAsync(string root, string strmRel, string planned, CancellationToken ct)
    {
        TrackSidecar? now;
        TrackSidecar? next;
        var path = Resolve(root, SidecarOf(strmRel));
        try
        {
            next = JsonSerializer.Deserialize<TrackSidecar>(planned, Json);
            now = path is not null && File.Exists(path) ? JsonSerializer.Deserialize<TrackSidecar>(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false), Json) : null;
        }
        catch (JsonException)
        {
            return false;
        }

        if (path is null || now is null || next?.TrackNumber is null || now.TrackNumber is not null
            || !string.Equals(now.Album, next.Album, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        await File.WriteAllBytesAsync(path, Utf8.GetBytes(planned), ct).ConfigureAwait(false);
        return true;
    }

    private static string? FreeTrackPath(string root, string rel, string trackId, string content, HashSet<string> synced, out bool existing)
    {
        existing = false;
        var full = Resolve(root, rel);
        if (full is null)
        {
            return null;
        }

        if (!File.Exists(full) && !File.Exists(Resolve(root, SidecarOf(rel))))
        {
            return rel;
        }

        if (synced.Contains(rel) && string.Equals(File.ReadAllText(full), content, StringComparison.Ordinal))
        {
            existing = true;
            return rel;
        }

        var dir = rel.Contains('/', StringComparison.Ordinal) ? rel[..rel.LastIndexOf('/')] : string.Empty;
        var name = Path.GetFileNameWithoutExtension(rel);
        var alt = LibraryPaths.Join(dir, LibraryPaths.Sanitize(name + " [" + trackId + "]", LibraryPaths.MaxFileName + 20) + LibraryPaths.StrmExt);
        return Resolve(root, alt) is { } altFull && !File.Exists(altFull) && !File.Exists(Resolve(root, SidecarOf(alt))) ? alt : null;
    }

    /// <summary>
    /// Reuses the spelling of folders already on disk ("ABBA" when the plan says "Abba"), so a case-sensitive file
    /// system does not get a second artist or album folder.
    /// </summary>
    private static string MatchSpelling(string root, string rel, Dictionary<string, string> cache)
    {
        var parts = rel.Split('/');
        var current = string.Empty;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var wanted = current.Length == 0 ? parts[i] : current + "/" + parts[i];
            if (!cache.TryGetValue(wanted, out var actual))
            {
                actual = wanted;
                var parentFull = current.Length == 0 ? root : Resolve(root, current);
                if (parentFull is not null && Directory.Exists(parentFull))
                {
                    var found = Directory.EnumerateDirectories(parentFull)
                        .Select(Path.GetFileName)
                        .FirstOrDefault(n => string.Equals(n, parts[i], StringComparison.OrdinalIgnoreCase));
                    if (found is not null)
                    {
                        actual = current.Length == 0 ? found : current + "/" + found;
                    }
                }

                cache[wanted] = actual;
            }

            current = actual;
        }

        return LibraryPaths.Join(current, parts[^1]);
    }

    private async Task WriteDiscoveredCoversAsync(
        string root,
        LibraryPlan plan,
        IReadOnlyDictionary<string, string> artistImages,
        Dictionary<string, string> spelling,
        HashSet<string> newDirs,
        SyncManifest manifest,
        DiscoveryWrite outcome,
        CancellationToken ct)
    {
        // only for the folders that just got a track (and their artist folder): never decorate other folders
        var wanted = new List<(string Rel, string Full, string Url)>();
        foreach (var (planRel, source) in plan.Covers)
        {
            var rel = MatchSpelling(root, planRel, spelling);
            var full = Resolve(root, rel);
            var dir = full is null ? null : Path.GetDirectoryName(full);
            if (full is null || dir is null || File.Exists(full) || !Directory.Exists(dir)
                || !newDirs.Any(d => string.Equals(d, dir, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetDirectoryName(d), dir, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var url = source.StartsWith(ArtistCoverPrefix, StringComparison.Ordinal)
                ? artistImages.GetValueOrDefault(source[ArtistCoverPrefix.Length..])
                : source;
            if (!string.IsNullOrEmpty(url))
            {
                wanted.Add((rel, full, url));
            }
        }

        var written = new ConcurrentBag<(string Rel, string Full)>();
        await Parallel.ForEachAsync(
            wanted,
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (c, token) =>
            {
                var bytes = await _client.GetBytesAsync(c.Url, MaxImageBytes, token).ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                {
                    await File.WriteAllBytesAsync(c.Full, bytes, token).ConfigureAwait(false);
                    written.Add((c.Rel, c.Full));
                }
            }).ConfigureAwait(false);

        foreach (var (rel, full) in written)
        {
            manifest.DiscoveredFiles.Add(rel);
            outcome.ChangedDirs.Add(Path.GetDirectoryName(full)!);
        }
    }
}
