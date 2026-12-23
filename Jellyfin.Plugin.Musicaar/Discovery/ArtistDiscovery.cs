using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>
/// Brings an artist's music into the library when an app opens the artist: their top songs, albums and singles from
/// Musicaar, written and indexed like search discovery. One job per artist, shared by concurrent requests and kept for
/// <see cref="CacheTtl"/>; a request waits for it at most <see cref="Budget"/>, the rest arrives in the background.
/// </summary>
public class ArtistDiscovery : IDisposable
{
    /// <summary>The most artist jobs running at once (apps may open several artists in a row).</summary>
    public const int MaxConcurrentJobs = 2;

    /// <summary>How long a request waits for the artist's music.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    /// <summary>How long a finished artist job counts (the next opening after it looks again).</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(12);

    /// <summary>How long a failed artist job counts.</summary>
    public static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(1);

    /// <summary>How long one artist job may run.</summary>
    public static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(5);

    private readonly MusicaarClient _client;
    private readonly LibrarySync _sync;
    private readonly IDiscoveryIndexer _indexer;
    private readonly ILogger<ArtistDiscovery> _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _budget;
    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _running = new(MaxConcurrentJobs, MaxConcurrentJobs);

    /// <summary>
    /// Initializes a new instance of the <see cref="ArtistDiscovery"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="sync">The library sync (writes the files).</param>
    /// <param name="indexer">The Jellyfin indexer.</param>
    /// <param name="logger">The logger.</param>
    public ArtistDiscovery(MusicaarClient client, LibrarySync sync, IDiscoveryIndexer indexer, ILogger<ArtistDiscovery> logger)
        : this(client, sync, indexer, logger, TimeProvider.System, Budget)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ArtistDiscovery"/> class (tests).
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="sync">The library sync.</param>
    /// <param name="indexer">The Jellyfin indexer.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The time provider.</param>
    /// <param name="budget">The longest a request waits.</param>
    internal ArtistDiscovery(MusicaarClient client, LibrarySync sync, IDiscoveryIndexer indexer, ILogger<ArtistDiscovery> logger, TimeProvider time, TimeSpan budget)
    {
        _client = client;
        _sync = sync;
        _indexer = indexer;
        _logger = logger;
        _time = time;
        _budget = budget;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Tells whether opening an artist brings their music in: the option is on and the library folder is set, in a library.</summary>
    /// <returns>Whether to run.</returns>
    public bool IsEnabled()
    {
        try
        {
            var config = _client.Config;
            return config.ArtistDiscoveryEnabled
                && config.GetServerUri() is not null
                && _sync.LibraryRoot() is { } root
                && _indexer.IsInLibrary(root);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Musicaar artist discovery check failed");
            return false;
        }
    }

    /// <summary>Brings the artist's music in (or joins the job already running for them), waiting within the budget.</summary>
    /// <param name="artistName">The artist's name in Jellyfin.</param>
    /// <param name="ct">The request's cancellation token.</param>
    /// <returns>The number of tracks indexed, or 0 when the budget ran out, nothing matched or anything failed.</returns>
    public async Task<int> BringInAsync(string artistName, CancellationToken ct)
    {
        var key = DiscoveryPlanner.Normalize(artistName);
        if (key is null)
        {
            return 0;
        }

        var watch = Stopwatch.StartNew();
        try
        {
            var job = FindOrStart(key, artistName.Trim());
            var left = _budget - watch.Elapsed;
            return left <= TimeSpan.Zero ? 0 : await job.Task.WaitAsync(left, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Musicaar artist discovery for {Artist} goes on in the background", artistName);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Musicaar artist discovery for {Artist} failed", artistName);
            return 0;
        }
    }

    /// <summary>Runs one artist job: find the artist on Musicaar, read their releases, write and index the tracks.</summary>
    /// <param name="artistName">The artist's name.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of tracks indexed.</returns>
    internal async Task<int> RunAsync(string artistName, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var wanted = DiscoveryPlanner.Normalize(artistName);
        var found = (await _client.SearchAsync(artistName, "artists", DiscoveryPlanner.ArtistMatches, ct).ConfigureAwait(false))
            .FirstOrDefault(a => a.Type == "artist" && a.Id.Length > 0 && DiscoveryPlanner.Normalize(a.DisplayName) == wanted);
        if (found is null)
        {
            _logger.LogDebug("No Musicaar artist named {Artist}", artistName);
            return 0;
        }

        if (await _client.ArtistAsync(found.Id, ct).ConfigureAwait(false) is not { } page)
        {
            return 0;
        }

        var albums = new ConcurrentBag<(int Order, AlbumResponse Album)>();
        var releases = DiscoveryPlanner.ArtistReleases(page);
        await Parallel.ForEachAsync(
            releases.Select((id, order) => (id, order)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (r, token) =>
            {
                if (await _client.AlbumAsync(r.id, token).ConfigureAwait(false) is { } album)
                {
                    albums.Add((r.order, album));
                }
            }).ConfigureAwait(false);

        var candidates = DiscoveryPlanner.PlanArtist(page, albums.OrderBy(a => a.Order).Select(a => a.Album).ToList());
        if (candidates.Count == 0)
        {
            return 0;
        }

        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        if (page.Artist.Id.Length > 0 && page.Artist.BestImage is { } image)
        {
            images[page.Artist.Id] = image;
        }

        var write = await _sync.WriteDiscoveredAsync(candidates.Select(c => c.Track).ToList(), images, _time.GetUtcNow(), ct).ConfigureAwait(false);
        var requests = new List<IndexRequest>();
        foreach (var c in candidates)
        {
            if (write.Tracks.TryGetValue(MusicaarIds.ProviderValue(c.Track.Track.Source!, c.Track.Track.Id), out var path))
            {
                var names = c.Track.AlbumArtists.Concat(c.Track.Track.ArtistNames).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                requests.Add(new IndexRequest(path, c.TrackScore, c.AlbumScore, c.ArtistScore, names));
            }
        }

        var hits = await _indexer.IndexAsync(write.ChangedDirs, requests, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Musicaar artist discovery for {Artist}: {Releases} releases, {Found} tracks, {Written} new, {Ms} ms",
            artistName,
            releases.Count,
            requests.Count,
            write.Written,
            watch.ElapsedMilliseconds);
        return hits.Count(h => h.Kind == Jellyfin.Data.Enums.BaseItemKind.Audio);
    }

    /// <summary>Releases the job limiter.</summary>
    /// <param name="disposing">Whether called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _running.Dispose();
        }
    }

    private Job FindOrStart(string key, string name)
    {
        while (true)
        {
            if (_jobs.TryGetValue(key, out var job) && !IsStale(job))
            {
                return job;
            }

            var fresh = new Job(_time.GetUtcNow());
            var stored = job is null ? _jobs.GetOrAdd(key, fresh) : (_jobs.TryUpdate(key, fresh, job) ? fresh : null);
            if (stored == fresh)
            {
                fresh.Start(RunInBackgroundAsync(key, name, fresh));
                return fresh;
            }

            if (stored is not null)
            {
                return stored;
            }
        }
    }

    private bool IsStale(Job job)
    {
        if (!job.Task.IsCompleted)
        {
            return false;
        }

        var ttl = job.Failed ? FailureTtl : CacheTtl;
        return _time.GetUtcNow() - job.Started > ttl;
    }

    private async Task<int> RunInBackgroundAsync(string key, string name, Job job)
    {
        await Task.Yield(); // never on the request's thread
        using var cts = new CancellationTokenSource(JobTimeout);
        try
        {
            await _running.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                return await RunAsync(name, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _running.Release();
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Musicaar artist discovery for {Artist} failed", key);
            job.Failed = true;
            return 0;
        }
    }

    private sealed class Job(DateTimeOffset started)
    {
        private readonly TaskCompletionSource<Task<int>> _start = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset Started { get; } = started;

        public Task<int> Task => _start.Task.Unwrap();

        public bool Failed { get; set; }

        public void Start(Task<int> run) => _start.TrySetResult(run);
    }
}
