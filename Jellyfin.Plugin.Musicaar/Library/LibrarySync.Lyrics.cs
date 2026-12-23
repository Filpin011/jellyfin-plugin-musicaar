using System;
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
    /// <summary>
    /// After this many lookups in a row that Musicaar did not answer, the lyrics stop until the next sync (the tracks
    /// left are asked then: nothing is marked as without lyrics).
    /// </summary>
    internal const int MaxLyricFailures = 5;

    /// <summary>How long before Musicaar is asked again for a track it had no lyrics for.</summary>
    internal static readonly TimeSpan LyricRetry = TimeSpan.FromDays(3);

    private readonly CancellationTokenSource _lyricsCts = new();
    private readonly object _lyricsQueueLock = new();
    private Task _lyrics = Task.CompletedTask;

    /// <summary>
    /// Gets or sets the pause between two lyric lookups. Every track is looked up, one at a time: each lookup is a few
    /// requests from Musicaar to the internet, and a whole library asked at once is a burst that some network cards do
    /// not survive (Intel e1000e "Hardware Unit Hang").
    /// </summary>
    internal TimeSpan LyricPause { get; set; } = TimeSpan.FromMilliseconds(200);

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
    /// Writes the lyric file of every track that has none, asking Musicaar one track at a time with a
    /// <see cref="LyricPause"/> in between, and writing each file as soon as it comes (so Jellyfin picks the files up as
    /// they come, not all albums at once). A track Musicaar had no lyrics for is asked again after
    /// <see cref="LyricRetry"/>; after <see cref="MaxLyricFailures"/> lookups in a row without an answer it stops, and
    /// the next sync goes on with the tracks left. Holds no lock: the caller holds the files lock and saves the manifest.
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

        var written = 0;
        var failures = 0;
        var first = true;
        foreach (var (key, strm) in todo)
        {
            if (!MusicaarIds.TryParseTrack(key, out var source, out var id))
            {
                continue;
            }

            if (!first && LyricPause > TimeSpan.Zero)
            {
                await Task.Delay(LyricPause, ct).ConfigureAwait(false);
            }

            first = false;
            var (answered, lyrics) = await _client.LyricsLookupAsync(source, id, ct).ConfigureAwait(false);
            if (!answered)
            {
                if (++failures >= MaxLyricFailures)
                {
                    _logger.LogWarning("Musicaar lyrics: Musicaar did not answer {Failures} times in a row, the next sync goes on", failures);
                    break;
                }

                continue;
            }

            failures = 0;
            if (MusicaarLyrics.ToFile(lyrics) is not { } file)
            {
                manifest.NoLyrics[key] = now;
                continue;
            }

            if (!File.Exists(strm))
            {
                continue;
            }

            var path = strm[..^LibraryPaths.StrmExt.Length] + "." + file.Format;
            await File.WriteAllBytesAsync(path, Utf8.GetBytes(file.Text), ct).ConfigureAwait(false);
            manifest.NoLyrics.Remove(key);
            written++;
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
