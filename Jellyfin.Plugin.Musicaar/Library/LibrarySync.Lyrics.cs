using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Lyrics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// The lyric files of the library: "{name}.lrc" (synced) or "{name}.txt" next to a track's .strm, written when the
/// track is, so every app shows the lyrics at once (Jellyfin reads the file; HasLyrics comes from
/// MusicaarMediaSourceManager, as Jellyfin does not probe .strm files). They go with their track.
/// </summary>
public partial class LibrarySync
{
    /// <summary>How long before Musicaar is asked again for a track it had no lyrics for.</summary>
    internal static readonly TimeSpan LyricRetry = TimeSpan.FromDays(3);

    private readonly CancellationTokenSource _lyricsCts = new();
    private readonly object _lyricsQueueLock = new();
    private Task _lyrics = Task.CompletedTask;

    /// <summary>Gets the lyric files being written in the background for discovered tracks (tests wait for it).</summary>
    internal Task PendingLyrics
    {
        get
        {
            lock (_lyricsQueueLock)
            {
                return _lyrics;
            }
        }
    }

    /// <summary>Tells whether a track has a lyric file.</summary>
    /// <param name="strmPath">The .strm path (full).</param>
    /// <returns>The lyric file, or null.</returns>
    public static string? LyricFileOf(string strmPath) => LibraryPaths.LyricPaths(strmPath).FirstOrDefault(File.Exists);

    /// <summary>Deletes a track's lyric files.</summary>
    /// <param name="strmPath">The .strm path (full).</param>
    /// <returns>The number of files deleted.</returns>
    internal static int DeleteLyrics(string strmPath)
    {
        var n = 0;
        foreach (var path in LibraryPaths.LyricPaths(strmPath).Where(File.Exists))
        {
            File.Delete(path);
            n++;
        }

        return n;
    }

    /// <summary>
    /// Writes the lyric file of the tracks that have none, asking Musicaar (a track it had no lyrics for is asked again
    /// after <see cref="LyricRetry"/>). Holds no lock: the caller holds the files lock and saves the manifest.
    /// </summary>
    /// <param name="root">The library folder.</param>
    /// <param name="manifest">The manifest (its <see cref="SyncManifest.NoLyrics"/> is updated).</param>
    /// <param name="tracks">The tracks: "source:id" → .strm path (relative).</param>
    /// <param name="now">The current time.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of lyric files written.</returns>
    private async Task<int> WriteLyricsAsync(string root, SyncManifest manifest, IEnumerable<KeyValuePair<string, string>> tracks, DateTimeOffset now, CancellationToken ct)
    {
        if (!_client.Config.LyricFilesEnabled)
        {
            return 0;
        }

        var todo = new List<(string Key, string Strm)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, rel) in tracks)
        {
            if (!seen.Add(key)
                || (manifest.NoLyrics.TryGetValue(key, out var asked) && now - asked < LyricRetry)
                || Resolve(root, rel) is not { } strm
                || !File.Exists(strm)
                || LyricFileOf(strm) is not null)
            {
                continue;
            }

            todo.Add((key, strm));
        }

        var found = new ConcurrentDictionary<string, (string Format, string Text)>(StringComparer.Ordinal);
        var missing = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct }, async (t, token) =>
        {
            if (!MusicaarIds.TryParseTrack(t.Key, out var source, out var id))
            {
                return;
            }

            if (MusicaarLyrics.ToFile(await _client.LyricsAsync(source, id, token).ConfigureAwait(false)) is { } file)
            {
                found[t.Key] = file;
            }
            else
            {
                missing.Add(t.Key);
            }
        }).ConfigureAwait(false);

        var written = 0;
        foreach (var (key, strm) in todo)
        {
            if (!found.TryGetValue(key, out var file) || !File.Exists(strm))
            {
                continue;
            }

            var path = strm[..^LibraryPaths.StrmExt.Length] + "." + file.Format;
            await File.WriteAllBytesAsync(path, Utf8.GetBytes(file.Text), ct).ConfigureAwait(false);
            manifest.NoLyrics.Remove(key);
            written++;
        }

        foreach (var key in missing)
        {
            manifest.NoLyrics[key] = now;
        }

        if (written > 0)
        {
            _logger.LogInformation("Musicaar lyrics: {Written} lyric files written", written);
        }

        return written;
    }

    /// <summary>Writes the lyric files of discovered tracks in the background, one batch after the other.</summary>
    /// <param name="keys">The tracks ("source:id").</param>
    private void QueueLyrics(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0 || !_client.Config.LyricFilesEnabled)
        {
            return;
        }

        lock (_lyricsQueueLock)
        {
            _lyrics = _lyrics.ContinueWith(_ => WriteDiscoveredLyricsAsync(keys, _lyricsCts.Token), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
    }

    private async Task WriteDiscoveredLyricsAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        try
        {
            var root = LibraryRoot();
            if (root is null)
            {
                return;
            }

            await _filesLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var manifestPath = Path.Combine(root, ManifestName);
                var manifest = LoadManifest(manifestPath);
                var tracks = keys.Select(k => manifest.Discovered.TryGetValue(k, out var d) ? new KeyValuePair<string, string>(k, d.Path) : default)
                    .Where(t => t.Key is not null)
                    .ToList();
                await WriteLyricsAsync(root, manifest, tracks, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                await SaveManifestAsync(manifestPath, manifest).ConfigureAwait(false);
            }
            finally
            {
                _filesLock.Release();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // shutting down
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not write the lyrics of discovered tracks");
        }
    }
}
