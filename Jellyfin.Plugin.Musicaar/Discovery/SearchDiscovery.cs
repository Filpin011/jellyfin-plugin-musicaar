using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Configuration;
using Jellyfin.Plugin.Musicaar.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>
/// Search discovery: a library search also searches Musicaar, writes the music found that the library lacks as
/// discovered .strm tracks and indexes them at once, so the same search already lists them.
/// One job per normalized search, shared by every request for it (clients repeat a search on several endpoints and
/// keystrokes), cached for <see cref="CacheTtl"/>. A request waits for the job at most <see cref="Budget"/>; the job
/// then goes on in the background and later searches see its items. Failures never reach the request.
/// </summary>
public class SearchDiscovery
{
    /// <summary>The longest a search request waits for discovery.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(6);

    /// <summary>How long the outcome of a search is reused.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    /// <summary>How long a failed search is not retried.</summary>
    public static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(1);

    /// <summary>How long a new search waits for the same user to type on before it starts (only the last one starts).</summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(350);

    /// <summary>The longest a discovery job runs in the background.</summary>
    public static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(3);

    private readonly MusicaarClient _client;
    private readonly LibrarySync _sync;
    private readonly IDiscoveryIndexer _indexer;
    private readonly ILogger<SearchDiscovery> _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _budget;
    private readonly TimeSpan _settle;
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, string> _latest = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchDiscovery"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="sync">The library sync (writes the files).</param>
    /// <param name="indexer">The Jellyfin side.</param>
    /// <param name="logger">The logger.</param>
    public SearchDiscovery(MusicaarClient client, LibrarySync sync, IDiscoveryIndexer indexer, ILogger<SearchDiscovery> logger)
        : this(client, sync, indexer, logger, TimeProvider.System, Budget, SettleDelay)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchDiscovery"/> class with explicit timings (tests).
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="sync">The library sync (writes the files).</param>
    /// <param name="indexer">The Jellyfin side.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    /// <param name="budget">The longest a request waits.</param>
    /// <param name="settle">The wait before a new search starts.</param>
    internal SearchDiscovery(MusicaarClient client, LibrarySync sync, IDiscoveryIndexer indexer, ILogger<SearchDiscovery> logger, TimeProvider time, TimeSpan budget, TimeSpan settle)
    {
        _client = client;
        _sync = sync;
        _indexer = indexer;
        _logger = logger;
        _time = time;
        _budget = budget;
        _settle = settle;
    }

    /// <summary>
    /// Tells whether a search triggers discovery: it is on, the library folder is set and in a Jellyfin library the
    /// search covers, the text is long enough and the search asks for tracks, albums or artists.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="term">The search text.</param>
    /// <param name="hasLibraryFolder">Whether the library folder is set (absolute).</param>
    /// <param name="inScope">Whether the folder is in a Jellyfin library the search covers.</param>
    /// <param name="include">The item types asked for.</param>
    /// <param name="exclude">The item types excluded.</param>
    /// <param name="mediaTypes">The media types asked for.</param>
    /// <returns>Whether to run discovery.</returns>
    internal static bool ShouldRun(
        PluginConfiguration config,
        string? term,
        bool hasLibraryFolder,
        Func<bool> inScope,
        IReadOnlyCollection<BaseItemKind> include,
        IReadOnlyCollection<BaseItemKind> exclude,
        IReadOnlyCollection<MediaType> mediaTypes)
        => config.SearchDiscoveryEnabled
            && hasLibraryFolder
            && config.GetServerUri() is not null
            && DiscoveryPlanner.Normalize(term) is not null
            && DiscoveryPlanner.WantsMusic(include, exclude, mediaTypes)
            && inScope(); // last: it asks Jellyfin

    /// <summary>Tells whether a search triggers discovery (see the static overload).</summary>
    /// <param name="term">The search text.</param>
    /// <param name="parentId">The parent the search is limited to.</param>
    /// <param name="include">The item types asked for.</param>
    /// <param name="exclude">The item types excluded.</param>
    /// <param name="mediaTypes">The media types asked for.</param>
    /// <returns>Whether to run discovery.</returns>
    public bool ShouldRun(string? term, Guid? parentId, IReadOnlyCollection<BaseItemKind> include, IReadOnlyCollection<BaseItemKind> exclude, IReadOnlyCollection<MediaType> mediaTypes)
    {
        try
        {
            var root = _sync.LibraryRoot();
            return ShouldRun(_client.Config, term, root is not null, () => _indexer.IsInScope(parentId, root!), include, exclude, mediaTypes);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Musicaar search discovery check failed");
            return false;
        }
    }

    /// <summary>
    /// Runs discovery for a search (or joins the job already running for it) and waits for it within the budget.
    /// </summary>
    /// <param name="term">The search text.</param>
    /// <param name="userId">The user searching, if known (a newer search of theirs supersedes this one before it starts).</param>
    /// <param name="ct">The request's cancellation token.</param>
    /// <returns>The library items found, or nothing when the budget ran out or anything failed.</returns>
    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string term, Guid? userId, CancellationToken ct)
    {
        var key = DiscoveryPlanner.Normalize(term);
        if (key is null)
        {
            return [];
        }

        var watch = Stopwatch.StartNew();
        try
        {
            var job = Find(key);
            if (job is null)
            {
                if (userId is { } user && user != Guid.Empty && _settle > TimeSpan.Zero)
                {
                    _latest[user] = key;
                    await Task.Delay(_settle, _time, ct).ConfigureAwait(false);
                    if (_latest.TryGetValue(user, out var latest) && !string.Equals(latest, key, StringComparison.Ordinal))
                    {
                        return []; // they typed on: only their latest search brings music in
                    }
                }

                job = FindOrStart(key);
            }

            var left = _budget - watch.Elapsed;
            return left <= TimeSpan.Zero ? [] : await job.Task.WaitAsync(left, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Musicaar search discovery for {Term} goes on in the background", key);
            return [];
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Musicaar search discovery for {Term} failed", key);
            return [];
        }
    }

    /// <summary>Runs one discovery job (Musicaar search, files, indexing).</summary>
    /// <param name="term">The normalized search text.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The library items found.</returns>
    internal async Task<IReadOnlyList<SearchHit>> RunAsync(string term, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var songsTask = _client.SearchAsync(term, "songs", DiscoveryPlanner.Songs, ct);
        var albumsTask = _client.SearchAsync(term, "albums", DiscoveryPlanner.Albums, ct);
        var artistsTask = _client.SearchAsync(term, "artists", DiscoveryPlanner.Artists, ct);
        await Task.WhenAll(songsTask, albumsTask, artistsTask).ConfigureAwait(false);

        var albumIds = (await albumsTask.ConfigureAwait(false)).Where(a => a.Type == "album" && a.Id.Length > 0).Take(DiscoveryPlanner.Albums);
        var artistIds = (await artistsTask.ConfigureAwait(false)).Where(a => a.Type == "artist" && a.Id.Length > 0).Take(DiscoveryPlanner.Artists);
        var albums = Task.WhenAll(albumIds.Select(a => _client.AlbumAsync(a.Id, ct)));
        var artists = Task.WhenAll(artistIds.Select(a => _client.ArtistAsync(a.Id, ct)));
        await Task.WhenAll(albums, artists).ConfigureAwait(false);

        var artistPages = (await artists.ConfigureAwait(false)).OfType<ArtistResponse>().ToList();
        var candidates = DiscoveryPlanner.Plan(
            await songsTask.ConfigureAwait(false),
            (await albums.ConfigureAwait(false)).OfType<AlbumResponse>().ToList(),
            artistPages);
        if (candidates.Count == 0)
        {
            return [];
        }

        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in artistPages)
        {
            if (a.Artist.Id.Length > 0 && a.Artist.BestImage is { } image)
            {
                images[a.Artist.Id] = image;
            }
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
            "Musicaar search discovery for {Term}: {Found} tracks found, {Written} new, {Hits} library items, {Ms} ms",
            term,
            requests.Count,
            write.Written,
            hits.Count,
            watch.ElapsedMilliseconds);
        return hits;
    }

    private Job? Find(string key)
    {
        lock (_jobs)
        {
            return _jobs.TryGetValue(key, out var job) && !IsStale(job) ? job : null;
        }
    }

    private Job FindOrStart(string key)
    {
        lock (_jobs)
        {
            if (_jobs.TryGetValue(key, out var job) && !IsStale(job))
            {
                return job;
            }

            foreach (var stale in _jobs.Where(j => IsStale(j.Value)).Select(j => j.Key).ToList())
            {
                _jobs.Remove(stale);
            }

            job = new Job(_time.GetUtcNow(), RunInBackgroundAsync(key));
            _jobs[key] = job;
            return job;
        }
    }

    private bool IsStale(Job job)
    {
        if (!job.Task.IsCompleted)
        {
            return false;
        }

        var ttl = job.Task.IsCompletedSuccessfully && !job.Failed ? CacheTtl : FailureTtl;
        return _time.GetUtcNow() - job.Started > ttl;
    }

    private async Task<IReadOnlyList<SearchHit>> RunInBackgroundAsync(string key)
    {
        await Task.Yield(); // never run on the request's thread
        using var cts = new CancellationTokenSource(JobTimeout);
        try
        {
            return await RunAsync(key, cts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Musicaar search discovery for {Term} failed", key);
            lock (_jobs)
            {
                if (_jobs.TryGetValue(key, out var job))
                {
                    job.Failed = true;
                }
            }

            return [];
        }
    }

    private sealed class Job(DateTimeOffset started, Task<IReadOnlyList<SearchHit>> task)
    {
        public DateTimeOffset Started { get; } = started;

        public Task<IReadOnlyList<SearchHit>> Task { get; } = task;

        public bool Failed { get; set; }
    }
}
