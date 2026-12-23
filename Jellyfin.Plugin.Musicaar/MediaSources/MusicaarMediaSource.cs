using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.MediaSources;

/// <summary>
/// Builds the Jellyfin media source of a Musicaar track: an HTTP stream that Jellyfin itself reads from Musicaar.
/// </summary>
/// <remarks>
/// How Jellyfin 12.4 serves such a source (Jellyfin.Api/Helpers/AudioHelper.cs, FileStreamResponseHelpers.cs,
/// MediaInfoHelper.cs, UniversalAudioController.cs, MediaBrowser.Model/Dlna/StreamBuilder.cs):
/// <list type="bullet">
/// <item>A static request (/Audio/{id}/stream?static=true, or the universal endpoint when it picks direct play) of an
/// Http source is proxied by GetStaticRemoteStreamResult, which forwards Range and the upstream status (200/206).</item>
/// <item>MediaInfoHelper forces EnableDirectStream=false and rewrites SupportsDirectStream to "PlayMethod == DirectPlay":
/// with SupportsDirectPlay=false every play would be an ffmpeg transcode. So SupportsDirectPlay is true when the format
/// is known; when it is not (details failed), it is false and ffmpeg (which detects the input itself) transcodes.</item>
/// <item>Clients must never need to reach Musicaar: jellyfin-web only plays mediaSource.Path itself when
/// RequiredHttpHeaders is empty, and the universal endpoint only redirects to Path when IsRemote is true. Hence a
/// User-Agent in RequiredHttpHeaders (also sent upstream by the proxy and by ffmpeg) and IsRemote=false.</item>
/// </list>
/// </remarks>
public static class MusicaarMediaSource
{
    /// <summary>How long a track's stream details are kept.</summary>
    internal static readonly TimeSpan DetailsTtl = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan _failureTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _detailsTimeout = TimeSpan.FromSeconds(8);
    private static readonly ConcurrentDictionary<string, (StreamDetails? Details, DateTime Expires)> _details = new(StringComparer.Ordinal);
    private static readonly string _userAgent = "Jellyfin-Musicaar/" + (typeof(MusicaarMediaSource).Assembly.GetName().Version?.ToString(3) ?? "0");

    /// <summary>Gets the User-Agent Jellyfin sends to Musicaar for streams.</summary>
    public static string UserAgent => _userAgent;

    /// <summary>
    /// Gets a stable media source id (a Guid in "N" format, as Jellyfin's stream endpoints parse it) per track and quality.
    /// </summary>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="quality">The stream quality key.</param>
    /// <returns>The id.</returns>
    public static string StableId(string source, string id, string? quality)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"musicaar:{source}:{id}:{quality?.Trim()}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("N", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Builds the media source of a track, asking Musicaar for its format (cached, short timeout; playback never fails
    /// because of it: unknown formats are transcoded).
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="runTimeTicks">The duration, if known.</param>
    /// <param name="mediaSourceId">The id to give the source (null: <see cref="StableId"/>; empty: let Jellyfin assign the item id).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The source, or null when the server URL is not configured.</returns>
    public static async Task<MediaSourceInfo?> CreateAsync(
        MusicaarClient client,
        string source,
        string id,
        long? runTimeTicks,
        string? mediaSourceId,
        ILogger logger,
        CancellationToken ct)
    {
        var details = await GetDetailsAsync(client, source, id, logger, ct).ConfigureAwait(false);
        return Create(client, source, id, details, runTimeTicks, mediaSourceId);
    }

    /// <summary>Builds the media source of a track from already known details.</summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="details">The stream details, or null when unknown.</param>
    /// <param name="runTimeTicks">The duration, if known.</param>
    /// <param name="mediaSourceId">The id to give the source (null: <see cref="StableId"/>; empty: let Jellyfin assign the item id).</param>
    /// <returns>The source, or null when the server URL is not configured.</returns>
    public static MediaSourceInfo? Create(MusicaarClient client, string source, string id, StreamDetails? details, long? runTimeTicks, string? mediaSourceId = null)
    {
        var uri = client.PlaybackUri(source, id);
        if (uri is null)
        {
            return null;
        }

        var container = MapContainer(details?.Ext, details?.MimeType);
        var codec = MapCodec(details?.Codec, container);
        int? bitrate = details?.Bitrate is > 0 ? (int)Math.Round(details.Bitrate.Value * 1000) : null;
        runTimeTicks ??= EstimateRunTimeTicks(details);
        var known = container is not null && codec is not null;

        return new MediaSourceInfo
        {
            Id = mediaSourceId ?? StableId(source, id, client.Config.Quality),
            Name = "Musicaar",
            Path = uri.AbsoluteUri,
            Protocol = MediaProtocol.Http,
            Type = MediaSourceType.Default,
            IsRemote = false,
            RequiredHttpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["User-Agent"] = UserAgent },
            SupportsDirectPlay = known,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = false,
            RequiresOpening = false,
            RequiresClosing = false,
            IsInfiniteStream = false,
            Container = container,
            Size = details?.Filesize is > 0 ? details.Filesize : null,
            RunTimeTicks = runTimeTicks,
            Bitrate = bitrate,
            MediaStreams =
            [
                new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Index = 0,
                    IsDefault = true,
                    Codec = codec,
                    Channels = details?.Channels ?? (known ? 2 : null),
                    SampleRate = details?.SampleRate,
                    BitRate = bitrate,
                }
            ],
            DefaultAudioStreamIndex = 0,
        };
    }

    /// <summary>
    /// Estimates the duration from the file size and bitrate, for tracks whose duration is unknown: HLS (Finamp's
    /// main.m3u8, Jellify's transcodes) lists no segment at all when RunTimeTicks is null (DynamicHlsController).
    /// </summary>
    /// <param name="details">The stream details.</param>
    /// <returns>The duration in ticks, or null.</returns>
    internal static long? EstimateRunTimeTicks(StreamDetails? details)
    {
        if (details?.Filesize is not > 0 || details.Bitrate is not > 0)
        {
            return null;
        }

        var seconds = details.Filesize.Value * 8d / (details.Bitrate.Value * 1000d);
        return seconds is > 0 and < 86400 ? TimeSpan.FromSeconds(seconds).Ticks : null;
    }

    /// <summary>
    /// Fills in the container and codec a Musicaar stream usually has (AAC in m4a when AAC is preferred, else Opus in
    /// webm) when they are not known yet. For item lists only: some apps (Manet) cannot read a media source without a
    /// Container. Direct play stays off until the real format is known (playback asks Musicaar).
    /// </summary>
    /// <param name="source">The media source.</param>
    /// <param name="preferAac">Whether AAC is preferred (the plugin setting).</param>
    internal static void AssumeUsualFormat(MediaSourceInfo source, bool preferAac)
    {
        source.Container ??= preferAac ? "m4a" : "webm";
        foreach (var stream in source.MediaStreams ?? [])
        {
            if (stream.Type == MediaStreamType.Audio)
            {
                stream.Codec ??= preferAac ? "aac" : "opus";
            }
        }
    }

    /// <summary>Maps the content type of a Musicaar stream response to a file extension.</summary>
    /// <param name="contentType">The response content type, e.g. audio/mp4.</param>
    /// <returns>The file extension without the dot (m4a, webm, mp3, ogg, flac, aac, wav), or null.</returns>
    internal static string? ExtensionForContentType(string? contentType)
        => MapContainer(null, contentType);

    /// <summary>Maps Musicaar's container extension (or mime type) to a Jellyfin container.</summary>
    /// <param name="ext">The extension, e.g. webm or m4a.</param>
    /// <param name="mimeType">The mime type, e.g. audio/webm.</param>
    /// <returns>The container, or null when unknown.</returns>
    internal static string? MapContainer(string? ext, string? mimeType)
    {
        var e = (ext ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        if (e.Length == 0)
        {
            var mime = (mimeType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();
            e = mime switch
            {
                "audio/webm" or "video/webm" => "webm",
                "audio/mp4" or "audio/m4a" or "audio/x-m4a" or "video/mp4" => "m4a",
                "audio/mpeg" or "audio/mp3" => "mp3",
                "audio/ogg" or "audio/opus" => "ogg",
                "audio/flac" or "audio/x-flac" => "flac",
                "audio/aac" or "audio/aacp" => "aac",
                _ => string.Empty,
            };
        }

        return e switch
        {
            "webm" or "weba" or "webma" => "webm",
            "m4a" or "mp4" or "m4b" => "m4a",
            "mp3" => "mp3",
            "ogg" or "oga" or "opus" => "ogg",
            "flac" => "flac",
            "aac" => "aac",
            "wav" => "wav",
            "" => null,
            _ => e,
        };
    }

    /// <summary>Maps Musicaar's codec name (e.g. opus, mp4a.40.2) to a Jellyfin (ffmpeg) codec name.</summary>
    /// <param name="codec">The codec.</param>
    /// <param name="container">The mapped container, used when the codec is unknown.</param>
    /// <returns>The codec, or null when unknown.</returns>
    internal static string? MapCodec(string? codec, string? container)
    {
        var c = (codec ?? string.Empty).Trim().ToLowerInvariant();
        if (c.StartsWith("mp4a", StringComparison.Ordinal) || c is "aac" or "aac_lc" or "he-aac")
        {
            return "aac";
        }

        if (c.Length > 0 && c != "none" && c != "unknown")
        {
            return c switch
            {
                "mp3" or "mpeg" or "mp4a.6b" => "mp3",
                "vorbis" => "vorbis",
                "flac" => "flac",
                _ => c,
            };
        }

        // what YouTube serves in each container when the codec was not reported
        return container switch
        {
            "webm" => "opus",
            "m4a" or "aac" => "aac",
            "mp3" => "mp3",
            "flac" => "flac",
            _ => null,
        };
    }

    /// <summary>Gets cached stream details, if any (no network).</summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>The details, or null.</returns>
    internal static StreamDetails? CachedDetails(MusicaarClient client, string source, string id)
        => _details.TryGetValue(CacheKey(client, source, id), out var hit) && hit.Expires > DateTime.UtcNow ? hit.Details : null;

    private static async Task<StreamDetails?> GetDetailsAsync(MusicaarClient client, string source, string id, ILogger logger, CancellationToken ct)
    {
        var key = CacheKey(client, source, id);
        if (_details.TryGetValue(key, out var hit) && hit.Expires > DateTime.UtcNow)
        {
            return hit.Details;
        }

        StreamDetails? details = null;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(_detailsTimeout);
            try
            {
                details = await client.StreamDetailsAsync(source, id, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug("Musicaar stream details of {Source}:{Id} timed out", source, id);
            }
        }

        if (_details.Count > 4096)
        {
            _details.Clear();
        }

        _details[key] = (details, DateTime.UtcNow + (details is null ? _failureTtl : DetailsTtl));
        return details;
    }

    /// <summary>Forgets every cached stream details (tests).</summary>
    internal static void ClearCache() => _details.Clear();

    private static string CacheKey(MusicaarClient client, string source, string id)
        => $"{client.Config.GetServerUri()?.AbsoluteUri}|{client.Config.Quality?.Trim()}|{client.Config.PreferAac}|{source}:{id}";
}
