using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.MediaSources;

/// <summary>
/// Wraps Jellyfin's <see cref="IMediaSourceManager"/> so synced Musicaar .strm tracks play: Jellyfin 12.4 gives an
/// audio .strm a static source pointing at the .strm FILE (BaseItem.GetVersionInfo applies ShortcutPath to Video only,
/// jellyfin/jellyfin#8201), which sorts first and cannot play. For those items only, this decorator replaces that
/// source with the Musicaar stream (same id, so it stays the default) and skips the remote ffprobe Jellyfin forces on
/// every .strm playback. Every other item and call goes to the wrapped manager unchanged.
/// </summary>
/// <remarks>
/// Client paths verified against the Jellyfin 12.4 sources (Jellify, Finamp, jellyfin-web):
/// <code>
/// Path                                           | IMediaSourceManager call (12.4 source)                     | Result for a Musicaar track
/// -----------------------------------------------|------------------------------------------------------------|--------------------------------------------
/// POST/GET /Items/{id}/PlaybackInfo (Jellify)    | GetPlaybackMediaSources(item, user, true, true)            | our source only, no forced ffprobe; direct
///                                                |   MediaInfoHelper.ResolvePlaybackMediaSources              | play when the profile has the container
///                                                |                                                            | (m4a+aac: Jellify Android/iOS), else a
///                                                |                                                            | TranscodingUrl (HLS ts/aac on Android)
/// GET /Audio/{id}/stream?static=true (Jellify)   | GetPlaybackMediaSources(item, null, false, false), [0]     | AudioHelper → GetStaticRemoteStreamResult:
///   and /Audio/{id}/stream.{container}           |   StreamingHelpers.GetStreamingState ~129                  | proxied with User-Agent, Range, upstream
///                                                |                                                            | Content-Type (audio/mp4) and 200/206
/// GET /Audio/{id}/stream (not static)            | same as above                                              | ffmpeg progressive transcode reading the
///                                                |                                                            | Musicaar URL with -user_agent
/// GET /Audio/{id}/master.m3u8, main.m3u8,        | same as above (or the running job's source)                | ffmpeg HLS reading the Musicaar URL; needs
///   hls1/... (Jellify TranscodingUrl, Finamp)    |                                                            | RunTimeTicks (estimated when unknown)
/// GET /Audio/{id}/universal (Finamp transcoded   | PlaybackInfo path, then the stream/HLS path above          | IsRemote=false: never redirected to
///   downloads, jellyfin-web)                     |                                                            | Musicaar (UniversalAudioController ~175)
/// Jellify downloads                              | PlaybackInfo + stream path with its download profile       | m4a direct (static proxy), else ogg/opus
///                                                |                                                            | (Android) progressive transcode
/// GET /Items/{id}/File (Finamp playback and      | none: LibraryController.GetFile serves item.Path           | MusicaarItemFileFilter streams Musicaar
///   original downloads)                          |                                                            | instead of the .strm text
/// GET /Items/{id}/Download (web, others)         | none: LibraryController.GetDownload serves item.Path       | MusicaarItemFileFilter: attachment, 403
///                                                |                                                            | when Musicaar's track.download is off
/// Item DTOs (MediaSources, MediaStreams)         | GetStaticMediaSources (DtoService ~410, ~1490)             | rebuilt source with an Audio stream
/// Session reporting (/Sessions/Playing...)       | GetMediaSource (SessionManager ~382)                       | our source, by id
/// </code>
/// </remarks>
public sealed class MusicaarMediaSourceManager : IMediaSourceManager
{
    private readonly IMediaSourceManager _inner;
    private readonly MusicaarClient _client;
    private readonly ILogger<MusicaarMediaSourceManager> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarMediaSourceManager"/> class.
    /// </summary>
    /// <param name="inner">The wrapped manager.</param>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarMediaSourceManager(IMediaSourceManager inner, MusicaarClient client, ILogger<MusicaarMediaSourceManager> logger)
    {
        _inner = inner;
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// Replaces the registered <see cref="IMediaSourceManager"/> with this decorator around it.
    /// Call from IPluginServiceRegistrator.RegisterServices (plugins register after the core, see ApplicationHost.Init).
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static void Decorate(IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IMediaSourceManager) && !d.IsKeyedService);
        if (descriptor is null || services.Any(d => d.ServiceType == typeof(DecoratedMarker)))
        {
            return;
        }

        services.AddSingleton<DecoratedMarker>();
        services.Remove(descriptor);
        services.AddSingleton<IMediaSourceManager>(sp => new MusicaarMediaSourceManager(
            (IMediaSourceManager)(descriptor.ImplementationInstance
                ?? descriptor.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!)),
            sp.GetRequiredService<MusicaarClient>(),
            sp.GetRequiredService<ILogger<MusicaarMediaSourceManager>>()));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(BaseItem item, User user, bool allowMediaProbe, bool enablePathSubstitution, CancellationToken cancellationToken)
    {
        if (!MusicaarMediaSourceProvider.TryGetLibraryTrack(item, out _, out _))
        {
            return await _inner.GetPlaybackMediaSources(item, user, allowMediaProbe, enablePathSubstitution, cancellationToken).ConfigureAwait(false);
        }

        // no forced remote probe: our source already describes the stream (MusicaarMediaSourceProvider adds it)
        var sources = await _inner.GetPlaybackMediaSources(item, user, false, enablePathSubstitution, cancellationToken).ConfigureAwait(false);
        return ReplaceStrmSources(item, sources);
    }

    /// <inheritdoc />
    public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enablePathSubstitution, User? user = null)
    {
        // item DTOs then show the stream, not the .strm file, always with a container (Manet needs one)
        var sources = RebuildStrmSources(item, _inner.GetStaticMediaSources(item, enablePathSubstitution, user));
        if (MusicaarMediaSourceProvider.TryGetLibraryTrack(item, out _, out _))
        {
            foreach (var s in sources.Where(IsMusicaarStream))
            {
                MusicaarMediaSource.AssumeUsualFormat(s, _client.Config.PreferAac);
            }
        }

        return sources;
    }

    /// <inheritdoc />
    public async Task<MediaSourceInfo> GetMediaSource(BaseItem item, string mediaSourceId, string liveStreamId, bool enablePathSubstitution, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(liveStreamId) || !MusicaarMediaSourceProvider.TryGetLibraryTrack(item, out _, out _))
        {
            return await _inner.GetMediaSource(item, mediaSourceId, liveStreamId, enablePathSubstitution, cancellationToken).ConfigureAwait(false);
        }

        // the wrapped manager would look the id up in its own (unfiltered) list and return the .strm source
        var sources = await GetPlaybackMediaSources(item, null!, false, enablePathSubstitution, cancellationToken).ConfigureAwait(false);
        return sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase))!;
    }

    /// <inheritdoc />
    public void AddParts(IEnumerable<IMediaSourceProvider> providers) => _inner.AddParts(providers);

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId)
        => WithLyricFile(itemId, null, _inner.GetMediaStreams(itemId));

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query)
        => WithLyricFile(query.ItemId, query, _inner.GetMediaStreams(query));

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId) => _inner.GetMediaAttachments(itemId);

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(MediaAttachmentQuery query) => _inner.GetMediaAttachments(query);

    /// <inheritdoc />
    public Task<LiveStreamResponse> OpenLiveStream(LiveStreamRequest request, CancellationToken cancellationToken) => _inner.OpenLiveStream(request, cancellationToken);

    /// <inheritdoc />
    public Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(LiveStreamRequest request, CancellationToken cancellationToken)
        => _inner.OpenLiveStreamInternal(request, cancellationToken);

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetLiveStream(string id, CancellationToken cancellationToken) => _inner.GetLiveStream(id, cancellationToken);

    /// <inheritdoc />
    public Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(string id, CancellationToken cancellationToken)
        => _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken);

    /// <inheritdoc />
    public ILiveStream GetLiveStreamInfo(string id) => _inner.GetLiveStreamInfo(id);

    /// <inheritdoc />
    public ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId) => _inner.GetLiveStreamInfoByUniqueId(uniqueId);

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(ActiveRecordingInfo info, CancellationToken cancellationToken)
        => _inner.GetRecordingStreamMediaSources(info, cancellationToken);

    /// <inheritdoc />
    public Task CloseLiveStream(string id) => _inner.CloseLiveStream(id);

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetLiveStreamMediaInfo(string id, CancellationToken cancellationToken) => _inner.GetLiveStreamMediaInfo(id, cancellationToken);

    /// <inheritdoc />
    public bool SupportsDirectStream(string path, MediaProtocol protocol) => _inner.SupportsDirectStream(path, protocol);

    /// <inheritdoc />
    public MediaProtocol GetPathProtocol(string path) => _inner.GetPathProtocol(path);

    /// <inheritdoc />
    public void SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user)
        => _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);

    /// <inheritdoc />
    public Task AddMediaInfoWithProbe(MediaSourceInfo mediaSource, bool isAudio, string cacheKey, bool addProbeDelay, bool isLiveStream, CancellationToken cancellationToken)
        => _inner.AddMediaInfoWithProbe(mediaSource, isAudio, cacheKey, addProbeDelay, isLiveStream, cancellationToken);

    /// <summary>
    /// Drops the .strm-file sources when a Musicaar stream source is present (ours carries the same id, so it becomes
    /// the default); otherwise rebuilds them as Musicaar sources from cached details.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="sources">The sources the wrapped manager returned.</param>
    /// <returns>The playable sources.</returns>
    internal IReadOnlyList<MediaSourceInfo> ReplaceStrmSources(BaseItem item, IReadOnlyList<MediaSourceInfo> sources)
    {
        if (!sources.Any(IsStrmFile))
        {
            return sources;
        }

        if (sources.Any(IsMusicaarStream))
        {
            return sources.Where(s => !IsStrmFile(s)).OrderByDescending(IsMusicaarStream).ToArray();
        }

        // the provider gave nothing (server URL not configured?): rebuild synchronously, or keep what Jellyfin had
        _logger.LogDebug("No Musicaar stream source for {Item}; rebuilding it from the .strm", item.Id);
        return RebuildStrmSources(item, sources);
    }

    /// <summary>
    /// Adds the lyric stream of a Musicaar track's lyric file (next to its .strm). Jellyfin lists a lyric file as a
    /// stream only when it probes the media, which it never does for a .strm without playing it; HasLyrics (DtoService)
    /// and GET /Audio/{id}/Lyrics (LyricManager reads the stream's file) both come from these streams.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="query">The query, or null for all streams.</param>
    /// <param name="streams">The streams Jellyfin has.</param>
    /// <returns>The streams, with the lyric file when there is one.</returns>
    internal static IReadOnlyList<MediaStream> WithLyricFile(BaseItem? item, MediaStreamQuery? query, IReadOnlyList<MediaStream> streams)
    {
        if ((query?.Type is { } type && type != MediaStreamType.Lyric)
            || query?.Index is not null
            || streams.Any(s => s.Type == MediaStreamType.Lyric)
            || !MusicaarMediaSourceProvider.TryGetLibraryTrack(item, out _, out _)
            || LibrarySync.LyricFileOf(item!.Path) is not { } file)
        {
            return streams;
        }

        return
        [
            .. streams,
            new MediaStream
            {
                Type = MediaStreamType.Lyric,
                Path = file,
                IsExternal = true,
                Codec = Path.GetExtension(file).TrimStart('.').ToLowerInvariant(),
                Index = streams.Count == 0 ? 0 : streams.Max(s => s.Index) + 1,
            },
        ];
    }

    private static IReadOnlyList<MediaStream> WithLyricFile(Guid itemId, MediaStreamQuery? query, IReadOnlyList<MediaStream> streams)
    {
        if (itemId == Guid.Empty || (query?.Type is { } type && type != MediaStreamType.Lyric) || streams.Any(s => s.Type == MediaStreamType.Lyric))
        {
            return streams;
        }

        return WithLyricFile(BaseItem.LibraryManager?.GetItemById(itemId), query, streams);
    }

    private static bool IsStrmFile(MediaSourceInfo s)
        => s.Protocol == MediaProtocol.File && s.Path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsMusicaarStream(MediaSourceInfo s)
        => s.Protocol == MediaProtocol.Http && MusicaarIds.TryParseStreamUrl(s.Path, out _, out _);

    /// <summary>
    /// Rebuilds the .strm-file sources of a Musicaar track as Musicaar streams, synchronously (no details call: cached
    /// details when known, else the audio streams Jellyfin probed earlier, if any). Keeps the ids.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="sources">The sources.</param>
    /// <returns>The sources, rebuilt.</returns>
    internal IReadOnlyList<MediaSourceInfo> RebuildStrmSources(BaseItem item, IReadOnlyList<MediaSourceInfo> sources)
    {
        if (!sources.Any(IsStrmFile) || !MusicaarMediaSourceProvider.TryGetLibraryTrack(item, out var source, out var id))
        {
            return sources;
        }

        var details = MusicaarMediaSource.CachedDetails(_client, source, id);
        return sources.Select(s =>
        {
            var musicaar = IsStrmFile(s) ? MusicaarMediaSource.Create(_client, source, id, details, s.RunTimeTicks ?? item.RunTimeTicks, s.Id) : null;
            if (musicaar is null)
            {
                return s;
            }

            if (details is null && s.MediaStreams?.Any(m => m.Type == MediaStreamType.Audio) == true)
            {
                musicaar.MediaStreams = s.MediaStreams;
            }

            return musicaar;
        }).ToArray();
    }

    /// <summary>Marks a service collection as already decorated.</summary>
    private sealed class DecoratedMarker
    {
    }
}
