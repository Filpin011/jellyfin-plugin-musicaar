using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.MediaSources;

/// <summary>
/// A Musicaar track as a plain AAC stream (ADTS), for the apps that play a file only once it is whole when it is a
/// fragmented MP4 (what YouTube streams are): Manet parses fMP4 at the end of the download, so a song started minutes
/// late. ADTS plays as it arrives. Jellyfin's ffmpeg rewraps the audio without re-encoding (AAC is asked of Musicaar
/// when the plugin prefers AAC, else it encodes AAC). No ranges: the whole stream from the start.
/// </summary>
public sealed class MusicaarAdtsResult : IActionResult
{
    /// <summary>The apps (Jellyfin client names, matched case-insensitively) that get ADTS from GET /Items/{id}/File.</summary>
    internal static readonly IReadOnlyList<string> Clients = ["Manet"];

    private readonly MusicaarClient _client;
    private readonly string _ffmpeg;
    private readonly string _source;
    private readonly string _id;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarAdtsResult"/> class.
    /// </summary>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="ffmpeg">Jellyfin's ffmpeg.</param>
    /// <param name="source">The track's source key.</param>
    /// <param name="id">The track id.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarAdtsResult(MusicaarClient client, string ffmpeg, string source, string id, ILogger logger)
    {
        _client = client;
        _ffmpeg = ffmpeg;
        _source = source;
        _id = id;
        _logger = logger;
    }

    /// <summary>Tells whether an app gets ADTS.</summary>
    /// <param name="clientName">The Jellyfin client name of the request.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsFor(string? clientName)
        => !string.IsNullOrWhiteSpace(clientName) && Clients.Any(c => clientName.Contains(c, StringComparison.OrdinalIgnoreCase));

    /// <summary>The ffmpeg arguments: read the Musicaar stream, write ADTS to stdout.</summary>
    /// <param name="input">The Musicaar stream URL.</param>
    /// <param name="copy">Whether the stream is AAC already (rewrapped, not re-encoded).</param>
    /// <returns>The arguments.</returns>
    internal static IReadOnlyList<string> Arguments(Uri input, bool copy)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-user_agent", MusicaarMediaSource.UserAgent,
            "-i", input.AbsoluteUri,
            "-map", "0:a:0", "-vn",
        };
        args.AddRange(copy ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", "256k"]);
        args.AddRange(["-f", "adts", "pipe:1"]);
        return args;
    }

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

        var start = new ProcessStartInfo(_ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in Arguments(uri, _client.Config.PreferAac))
        {
            start.ArgumentList.Add(arg);
        }

        using var ffmpeg = new Process { StartInfo = start };
        try
        {
            ffmpeg.Start();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(e, "Could not start ffmpeg for {Source}:{Id}", _source, _id);
            http.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        var errors = ffmpeg.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            var output = ffmpeg.StandardOutput.BaseStream;
            var buffer = new byte[64 * 1024];
            var read = await output.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                await ffmpeg.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                _logger.LogWarning("ffmpeg gave no audio for {Source}:{Id}: {Error}", _source, _id, (await errors.ConfigureAwait(false)).Trim());
                http.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "audio/aac";
            http.Response.Headers.AcceptRanges = "none";
            do
            {
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                read = await output.ReadAsync(buffer, ct).ConfigureAwait(false);
            }
            while (read > 0);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException && ct.IsCancellationRequested)
        {
            // the app went away (skip, seek): stop ffmpeg below
        }
        finally
        {
            if (!ffmpeg.HasExited)
            {
                try
                {
                    ffmpeg.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // it just ended
                }
            }

            await ffmpeg.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            _ = await errors.ConfigureAwait(false);
        }
    }
}
