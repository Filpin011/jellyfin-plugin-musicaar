using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.MediaSources;

/// <summary>
/// Gives the Musicaar tracks of the music library (.strm files written by the library sync) a media source that
/// streams through the CURRENT server URL and quality, whatever URL the .strm was written with.
/// Jellyfin discovers it by type scan (ApplicationHost.GetExports&lt;IMediaSourceProvider&gt;): no DI registration needed.
/// </summary>
/// <remarks>
/// In Jellyfin 12.4 (MediaSourceManager.GetPlaybackMediaSources) provider sources are appended after the item's static
/// sources, and the static source carrying the item id sorts first. For an audio .strm that static source is the .strm
/// FILE itself (BaseItem.GetVersionInfo only swaps in ShortcutPath for Video), which cannot play: jellyfin/jellyfin#8201.
/// This provider's source therefore carries the item id too, and <see cref="MusicaarMediaSourceManager"/> drops the
/// broken .strm source so ours is the default. Channel items are left to the channel's media info callback.
/// </remarks>
public class MusicaarMediaSourceProvider : IMediaSourceProvider
{
    private readonly MusicaarClient _client;
    private readonly ILogger<MusicaarMediaSourceProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarMediaSourceProvider"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarMediaSourceProvider(MusicaarClient client, ILogger<MusicaarMediaSourceProvider> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        if (!TryGetLibraryTrack(item, out var source, out var id))
        {
            return [];
        }

        var info = await MusicaarMediaSource.CreateAsync(
            _client,
            source,
            id,
            item.RunTimeTicks,
            item.Id.ToString("N", CultureInfo.InvariantCulture),
            _logger,
            cancellationToken).ConfigureAwait(false);
        return info is null ? [] : [info];
    }

    /// <inheritdoc />
    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
        => throw new NotSupportedException("Musicaar media sources do not require opening.");

    /// <summary>
    /// Finds the Musicaar track behind a music library item: an audio .strm whose content (or ShortcutPath) is a
    /// Musicaar stream URL, or that carries the Musicaar provider id. Channel items and real audio files are not.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>Whether the item is a synced Musicaar track.</returns>
    internal static bool TryGetLibraryTrack(BaseItem? item, [NotNullWhen(true)] out string? source, [NotNullWhen(true)] out string? id)
    {
        source = id = null;
        if (item is not MediaBrowser.Controller.Entities.Audio.Audio || item.SourceType != SourceType.Library
            || string.IsNullOrEmpty(item.Path) || !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (MusicaarIds.TryParseStreamUrl(item.ShortcutPath, out source, out id))
        {
            return true;
        }

        if (item.ProviderIds is not null && item.ProviderIds.TryGetValue(MusicaarIds.ProviderKey, out var value)
            && MusicaarIds.TryParseTrack(value, out source, out id))
        {
            return true;
        }

        return MusicaarIds.TryParseStreamUrl(ReadStrm(item.Path), out source, out id);
    }

    /// <summary>Reads the URL of a .strm file: its first line that is not empty nor a comment.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>The URL, or null.</returns>
    internal static string? ReadStrm(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 16 * 1024)
            {
                return null;
            }

            return File.ReadLines(path).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
