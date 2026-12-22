using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Musicaar.MediaSources;

/// <summary>
/// Streams a Musicaar track through Jellyfin, as Jellyfin's own static remote proxy does
/// (FileStreamResponseHelpers.GetStaticRemoteStreamResult): Range in, status (200/206), Content-Type, Content-Length,
/// Content-Range and Accept-Ranges out. Used where Jellyfin would otherwise send the .strm file's text.
/// </summary>
public sealed class MusicaarStreamResult : IActionResult
{
    private readonly MusicaarClient _client;
    private readonly string _source;
    private readonly string _id;
    private readonly string? _downloadName;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarStreamResult"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="downloadName">The file name without extension for an attachment, or null to play inline.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarStreamResult(MusicaarClient client, string source, string id, string? downloadName, ILogger logger)
    {
        _client = client;
        _source = source;
        _id = id;
        _downloadName = downloadName;
        _logger = logger;
    }

    /// <summary>Gets the file name (without extension) of the attachment, or null when played inline.</summary>
    public string? DownloadName => _downloadName;

    /// <inheritdoc />
    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        var ct = http.RequestAborted;
        var uri = _client.PlaybackUri(_source, _id);
        if (uri is null)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        HttpResponseMessage upstream;
        try
        {
            upstream = await _client.OpenStreamAsync(uri, http.Request.Headers.Range.ToString(), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(e, "Musicaar stream of {Source}:{Id} failed", _source, _id);
            http.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using (upstream)
        {
            var status = (int)upstream.StatusCode;
            if (!upstream.IsSuccessStatusCode)
            {
                _logger.LogDebug("Musicaar stream of {Source}:{Id} answered {Status}", _source, _id, status);
                http.Response.StatusCode = MapErrorStatus(upstream.StatusCode);
                if (upstream.Content.Headers.ContentRange is { } badRange)
                {
                    http.Response.Headers.ContentRange = badRange.ToString();
                }

                return;
            }

            http.Response.StatusCode = status;
            var contentType = upstream.Content.Headers.ContentType?.ToString();
            http.Response.ContentType = string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType;
            if (upstream.Content.Headers.ContentLength is { } length)
            {
                http.Response.ContentLength = length;
            }

            if (upstream.Content.Headers.ContentRange is { } range)
            {
                http.Response.Headers.ContentRange = range.ToString();
            }

            var acceptRanges = upstream.Headers.AcceptRanges.Count > 0 ? string.Join(", ", upstream.Headers.AcceptRanges) : null;
            http.Response.Headers.AcceptRanges = acceptRanges ?? (upstream.StatusCode == HttpStatusCode.PartialContent ? "bytes" : "none");
            if (upstream.Content.Headers.LastModified is { } modified)
            {
                http.Response.Headers.LastModified = modified.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            }

            if (_downloadName is not null)
            {
                var ext = MusicaarMediaSource.ExtensionForContentType(contentType) ?? "m4a";
                var disposition = new ContentDispositionHeaderValue("attachment");
                disposition.SetHttpFileName(_downloadName + "." + ext);
                http.Response.Headers.ContentDisposition = disposition.ToString();
            }

            try
            {
                var body = await upstream.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (body.ConfigureAwait(false))
                {
                    await body.CopyToAsync(http.Response.Body, ct).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException && ct.IsCancellationRequested)
            {
                // the client went away (seek, skip): nothing to report
            }
        }
    }

    /// <summary>Maps a failed Musicaar status to the one Jellyfin answers with.</summary>
    /// <param name="status">Musicaar's status.</param>
    /// <returns>The status for the client.</returns>
    internal static int MapErrorStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.RequestedRangeNotSatisfiable => StatusCodes.Status416RangeNotSatisfiable,
        HttpStatusCode.Forbidden => StatusCodes.Status403Forbidden, // a Musicaar plugin turned streaming off
        HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
        _ => StatusCodes.Status502BadGateway,
    };

    /// <summary>
    /// Builds a portable file name "Artist - Title" (no extension): characters that Windows, macOS, Android or
    /// Linux refuse are dropped, whitespace is collapsed and the length is capped.
    /// </summary>
    /// <param name="artist">The artist, if any.</param>
    /// <param name="title">The title.</param>
    /// <returns>The file name.</returns>
    internal static string SafeFileName(string? artist, string? title)
    {
        var raw = string.IsNullOrWhiteSpace(artist) ? title ?? string.Empty
            : string.IsNullOrWhiteSpace(title) ? artist
            : artist.Trim() + " - " + title.Trim();
        var invalid = Path.GetInvalidFileNameChars().Concat("\\/:*?\"<>|").ToHashSet();
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (char.IsWhiteSpace(c) || c is '/' or '\\' or ':' or '|')
            {
                // separators become spaces so "AC/DC" stays readable
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }
            }
            else if (!char.IsControl(c) && !invalid.Contains(c))
            {
                sb.Append(c);
            }
        }

        var name = sb.ToString().Trim().Trim('.').Trim();
        if (name.Length > 150)
        {
            name = name[..150].TrimEnd(' ', '.');
        }

        return name.Length == 0 ? "track" : name;
    }
}
