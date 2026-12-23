using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Api;

/// <summary>
/// HTTP client of the Musicaar server. Reads need no credentials; every URL is built from the configured server URL.
/// </summary>
public partial class MusicaarClient
{
    /// <summary>The named HttpClient registered for this plugin.</summary>
    public const string HttpClientName = "Musicaar";

    /// <summary>How long the disabled features of Musicaar are kept.</summary>
    internal static readonly TimeSpan FeaturesTtl = TimeSpan.FromMinutes(3);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Func<PluginConfiguration> _config;
    private readonly ILogger<MusicaarClient> _logger;
    private FeatureCache? _features;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarClient(IHttpClientFactory httpClientFactory, ILogger<MusicaarClient> logger)
        : this(httpClientFactory, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarClient"/> class with an explicit configuration source (tests).
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="config">Returns the current configuration.</param>
    internal MusicaarClient(IHttpClientFactory httpClientFactory, ILogger<MusicaarClient> logger, Func<PluginConfiguration> config)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _config = config;
    }

    /// <summary>Gets the current configuration.</summary>
    public PluginConfiguration Config => _config();

    /// <summary>
    /// Gets the URL Jellyfin streams a track from (audio only, the configured quality).
    /// </summary>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>The absolute URL, or null when the server URL is not configured.</returns>
    public Uri? StreamUri(string source, string id)
    {
        var quality = (Config.Quality ?? string.Empty).Trim();
        var query = "mode=audio" + (quality.Length > 0 ? "&quality=" + Uri.EscapeDataString(quality) : string.Empty);
        return Build($"/api/stream/{Uri.EscapeDataString(source)}/{Uri.EscapeDataString(id)}?{query}");
    }

    /// <summary>
    /// Gets the URL Jellyfin actually plays a track from: <see cref="StreamUri"/> plus <c>codec=aac</c> when
    /// <see cref="PluginConfiguration.PreferAac"/> is on. The .strm files keep <see cref="StreamUri"/>, so toggling the
    /// option never rewrites them (a rewrite would reset "Recently added" where the file system has no creation time).
    /// </summary>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>The absolute URL, or null when the server URL is not configured.</returns>
    public Uri? PlaybackUri(string source, string id)
    {
        var uri = StreamUri(source, id);
        return uri is null || !Config.PreferAac ? uri : new Uri(uri.AbsoluteUri + "&codec=aac");
    }

    /// <summary>Opens the audio bytes of a track (headers read, body not yet), forwarding a Range header.</summary>
    /// <param name="uri">The stream URL (<see cref="PlaybackUri"/>).</param>
    /// <param name="range">The client's Range header, if any.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The response; the caller disposes it. Body reads are not bound by the client timeout.</returns>
    public async Task<HttpResponseMessage> OpenStreamAsync(Uri uri, string? range, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", MediaSources.MusicaarMediaSource.UserAgent);
        if (!string.IsNullOrWhiteSpace(range))
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    /// <summary>Gets the lyrics of a track.</summary>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lyrics, or null when there are none or the player.lyrics feature is off (403).</returns>
    public Task<LyricsResponse?> LyricsAsync(string source, string id, CancellationToken ct)
        => GetAsync<LyricsResponse>(LyricsPath(source, id), ct);

    /// <summary>Gets the lyrics of a track, telling a track without lyrics from a server that did not answer.</summary>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether Musicaar answered (a 4xx is an answer: no lyrics, or the feature is off), and the lyrics.</returns>
    public async Task<(bool Answered, LyricsResponse? Lyrics)> LyricsLookupAsync(string source, string id, CancellationToken ct)
    {
        var (answered, lyrics) = await TryGetAsync<LyricsResponse>(LyricsPath(source, id), ct).ConfigureAwait(false);
        return (answered, lyrics);
    }

    /// <summary>Checks that the server answers.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The health response, or null when unreachable.</returns>
    public Task<HealthResponse?> HealthAsync(CancellationToken ct) => GetAsync<HealthResponse>("/api/health", ct);

    /// <summary>Searches.</summary>
    /// <param name="query">The text.</param>
    /// <param name="filter">songs, videos, albums, artists, playlists, or null for everything.</param>
    /// <param name="limit">The maximum number of items (1-50).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The items (empty when the server fails).</returns>
    public async Task<IReadOnlyList<Item>> SearchAsync(string query, string? filter, int limit, CancellationToken ct)
    {
        var path = $"/api/search?q={Uri.EscapeDataString(query)}&limit={Math.Clamp(limit, 1, 50).ToString(CultureInfo.InvariantCulture)}"
            + (string.IsNullOrEmpty(filter) ? string.Empty : "&filter=" + Uri.EscapeDataString(filter));
        return (await GetAsync<ItemsResponse>(path, ct).ConfigureAwait(false))?.Items ?? [];
    }

    /// <summary>Gets the home shelves.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The shelves (empty when the server fails).</returns>
    public async Task<IReadOnlyList<Shelf>> HomeAsync(CancellationToken ct)
        => (await GetAsync<ShelvesResponse>("/api/home?limit=12", ct).ConfigureAwait(false))?.Shelves ?? [];

    /// <summary>Gets the chart shelves of the configured country.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The shelves (empty when the server fails or a plugin turned charts off).</returns>
    public async Task<IReadOnlyList<Shelf>> ChartsAsync(CancellationToken ct)
    {
        var country = string.IsNullOrWhiteSpace(Config.ChartsCountry) ? "ZZ" : Config.ChartsCountry.Trim().ToUpperInvariant();
        return (await GetAsync<ShelvesResponse>("/api/charts?country=" + Uri.EscapeDataString(country), ct).ConfigureAwait(false))?.Shelves ?? [];
    }

    /// <summary>Gets an album and its tracks.</summary>
    /// <param name="id">The album browse id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The album, or null.</returns>
    public Task<AlbumResponse?> AlbumAsync(string id, CancellationToken ct) => GetAsync<AlbumResponse>("/api/albums/" + Uri.EscapeDataString(id), ct);

    /// <summary>Gets a playlist and its tracks.</summary>
    /// <param name="id">The playlist id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The playlist, or null.</returns>
    public Task<PlaylistResponse?> PlaylistAsync(string id, CancellationToken ct) => GetAsync<PlaylistResponse>("/api/playlists/" + Uri.EscapeDataString(id), ct);

    /// <summary>Gets an artist page.</summary>
    /// <param name="id">The artist browse id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The artist, or null.</returns>
    public Task<ArtistResponse?> ArtistAsync(string id, CancellationToken ct) => GetAsync<ArtistResponse>("/api/artists/" + Uri.EscapeDataString(id), ct);

    /// <summary>Gets a track.</summary>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The track, or null.</returns>
    public Task<Item?> TrackAsync(string source, string id, CancellationToken ct)
        => GetAsync<Item>($"/api/tracks/{Uri.EscapeDataString(source)}/{Uri.EscapeDataString(id)}", ct);

    /// <summary>Gets the format Musicaar will serve for a track at the configured quality.</summary>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The details, or null.</returns>
    public Task<StreamDetails?> StreamDetailsAsync(string source, string id, CancellationToken ct)
    {
        var quality = (Config.Quality ?? string.Empty).Trim();
        var query = new List<string>(2);
        if (quality.Length > 0)
        {
            query.Add("quality=" + Uri.EscapeDataString(quality));
        }

        if (Config.PreferAac)
        {
            query.Add("codec=aac");
        }

        return GetAsync<StreamDetails>(
            $"/api/stream/{Uri.EscapeDataString(source)}/{Uri.EscapeDataString(id)}/details" + (query.Count > 0 ? "?" + string.Join('&', query) : string.Empty),
            ct);
    }

    /// <summary>Gets the ids of the features Musicaar's plugins turned off.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The disabled feature ids.</returns>
    public async Task<ISet<string>> DisabledFeaturesAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var res = await GetAsync<FeaturesResponse>("/api/features", ct).ConfigureAwait(false);
        foreach (var f in res?.Features ?? [])
        {
            if (!f.Enabled)
            {
                set.Add(f.Id);
            }
        }

        return set;
    }

    /// <summary>
    /// Tells whether a Musicaar plugin turned a feature off (e.g. track.download), from <see cref="DisabledFeaturesAsync"/>
    /// cached for <see cref="FeaturesTtl"/>. When Musicaar cannot be reached, nothing counts as disabled.
    /// </summary>
    /// <param name="featureId">The feature id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the feature is off.</returns>
    public async Task<bool> IsFeatureDisabledAsync(string featureId, CancellationToken ct)
    {
        var key = Config.GetServerUri()?.AbsoluteUri ?? string.Empty;
        var cached = _features;
        if (cached is null || cached.Key != key || cached.Expires <= DateTime.UtcNow)
        {
            var set = await DisabledFeaturesAsync(ct).ConfigureAwait(false);
            cached = new FeatureCache(key, set, DateTime.UtcNow + FeaturesTtl);
            _features = cached;
        }

        return cached.Disabled.Contains(featureId);
    }

    /// <summary>Downloads a small file (an image), resolving a relative URL against the server URL.</summary>
    /// <param name="url">The absolute URL, or a path on the Musicaar server.</param>
    /// <param name="maxBytes">The largest accepted size.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bytes, or null when the download fails or is too large.</returns>
    public async Task<byte[]?> GetBytesAsync(string url, long maxBytes, CancellationToken ct)
    {
        var uri = Uri.TryCreate(url, UriKind.Absolute, out var abs) && (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps)
            ? abs
            : url.StartsWith('/') ? Build(url) : null;
        if (uri is null)
        {
            return null;
        }

        try
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            using var res = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode || res.Content.Headers.ContentLength > maxBytes)
            {
                _logger.LogDebug("Download of {Url} answered {Status}", uri, (int)res.StatusCode);
                return null;
            }

            var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return bytes.Length <= maxBytes ? bytes : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(e, "Download of {Url} failed", uri);
            return null;
        }
    }

    private Uri? Build(string pathAndQuery)
    {
        var root = Config.GetServerUri();
        return root is null ? null : new Uri(root.AbsoluteUri.TrimEnd('/') + pathAndQuery);
    }

    private static string LyricsPath(string source, string id)
        => $"/api/tracks/{Uri.EscapeDataString(source)}/{Uri.EscapeDataString(id)}/lyrics";

    private async Task<T?> GetAsync<T>(string pathAndQuery, CancellationToken ct)
        where T : class
        => (await TryGetAsync<T>(pathAndQuery, ct).ConfigureAwait(false)).Value;

    /// <summary>Gets a JSON resource; Answered is false when the server could not be reached or failed (5xx).</summary>
    private async Task<(bool Answered, T? Value)> TryGetAsync<T>(string pathAndQuery, CancellationToken ct)
        where T : class
    {
        var uri = Build(pathAndQuery);
        if (uri is null)
        {
            _logger.LogWarning("Musicaar server URL is not configured");
            return (false, null);
        }

        try
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            using var res = await client.GetAsync(uri, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                // 403 feature_disabled (a Musicaar plugin turned the feature off) and 404 are expected: no noise
                var level = res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound ? LogLevel.Debug : LogLevel.Warning;
                _logger.Log(level, "Musicaar {Path} answered {Status}", uri.AbsolutePath, (int)res.StatusCode);
                return ((int)res.StatusCode < 500, null);
            }

            return (true, await res.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false));
        }
        catch (JsonException e)
        {
            _logger.LogWarning(e, "Musicaar {Path} failed", uri.AbsolutePath);
            return (true, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(e, "Musicaar {Path} failed", uri.AbsolutePath);
            return (false, null);
        }
    }

    private sealed record FeatureCache(string Key, ISet<string> Disabled, DateTime Expires);
}
