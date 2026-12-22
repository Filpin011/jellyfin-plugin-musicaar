using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.MediaSources;
using MediaBrowser.Controller.Lyrics;
using MediaBrowser.Model.Lyrics;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Lyrics;

/// <summary>
/// Lyrics of the synced Musicaar tracks, from GET /api/tracks/{source}/{id}/lyrics (synced when known).
/// </summary>
/// <remarks>
/// In Jellyfin 12.4 a lyric provider is found by type scan (CoreAppHost registers every ILyricProvider) and used by
/// the "Download missing lyrics" scheduled task (LyricScheduledTask) and by the lyric search of the web client:
/// LyricManager saves what it returns as an .lrc/.txt file, which becomes the item's Lyric stream (so HasLyrics is
/// true, which Finamp checks) and what GET /Audio/{id}/Lyrics serves. Until then <see cref="MusicaarItemFileFilter"/>
/// answers that endpoint live. Remote ids are "{source}:{id}" (LyricManager prefixes "{providerHash}_").
/// </remarks>
public class MusicaarLyricProvider : ILyricProvider
{
    private readonly MusicaarClient _client;
    private readonly ILogger<MusicaarLyricProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarLyricProvider"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarLyricProvider(MusicaarClient client, ILogger<MusicaarLyricProvider> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Musicaar";

    /// <inheritdoc />
    public async Task<IEnumerable<RemoteLyricInfo>> SearchAsync(LyricSearchRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetTrack(request, out var source, out var id))
        {
            return [];
        }

        var lyrics = await _client.LyricsAsync(source, id, cancellationToken).ConfigureAwait(false);
        var file = MusicaarLyrics.ToFile(lyrics);
        if (file is null)
        {
            _logger.LogDebug("No Musicaar lyrics for {Source}:{Id}", source, id);
            return [];
        }

        return
        [
            new RemoteLyricInfo
            {
                Id = MusicaarIds.ProviderValue(source, id),
                ProviderName = Name,
                Metadata = new LyricMetadata
                {
                    Title = request.SongName,
                    Artist = request.ArtistNames?.FirstOrDefault() ?? request.AlbumArtistsNames?.FirstOrDefault(),
                    Album = request.AlbumName,
                    Length = request.Duration,
                    IsSynced = file.Value.Format == "lrc",
                },
                Lyrics = ToResponse(file.Value),
            }
        ];
    }

    /// <inheritdoc />
    public async Task<LyricResponse?> GetLyricsAsync(string id, CancellationToken cancellationToken)
    {
        if (!MusicaarIds.TryParseTrack(id, out var source, out var trackId))
        {
            return null;
        }

        var file = MusicaarLyrics.ToFile(await _client.LyricsAsync(source, trackId, cancellationToken).ConfigureAwait(false));
        return file is null ? null : ToResponse(file.Value);
    }

    /// <summary>Finds the Musicaar track of a lyric search: its provider id, or the URL in its .strm file.</summary>
    /// <param name="request">The search.</param>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>Whether the search is about a Musicaar track.</returns>
    internal static bool TryGetTrack(LyricSearchRequest request, [NotNullWhen(true)] out string? source, [NotNullWhen(true)] out string? id)
    {
        source = id = null;
        if (request.ProviderIds.TryGetValue(MusicaarIds.ProviderKey, out var value) && MusicaarIds.TryParseTrack(value, out source, out id))
        {
            return true;
        }

        var path = request.MediaPath;
        return !string.IsNullOrEmpty(path) && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
            && MusicaarIds.TryParseStreamUrl(MusicaarMediaSourceProvider.ReadStrm(path), out source, out id);
    }

    private static LyricResponse ToResponse((string Format, string Text) file)
        => new() { Format = file.Format, Stream = new MemoryStream(Encoding.UTF8.GetBytes(file.Text)) };
}
