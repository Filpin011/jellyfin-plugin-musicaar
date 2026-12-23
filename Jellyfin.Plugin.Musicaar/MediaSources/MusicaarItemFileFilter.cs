using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Lyrics;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Lyrics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.MediaSources;

/// <summary>
/// Global MVC action filter for the endpoints of Jellyfin 12.4 that read an item's FILE instead of its media sources,
/// and so would hand out the .strm text of a synced Musicaar track:
/// <list type="bullet">
/// <item>GET /Items/{id}/File (LibraryController.GetFile): Finamp's direct playback and original-quality downloads.
/// Streamed from Musicaar inline. Never blocked by Musicaar features: it is playback.</item>
/// <item>GET /Items/{id}/Download (LibraryController.GetDownload, policy "Download" = EnableContentDownloading):
/// jellyfin-web and others. Streamed as an attachment "Artist - Title.ext"; 403 when Musicaar's track.download
/// feature is off.</item>
/// <item>GET /Audio/{id}/Lyrics (LyricsController.GetLyrics): Jellyfin only serves saved lyric files; when it has
/// none (404) for a Musicaar track, the lyrics are fetched from Musicaar live (Jellify asks without checking HasLyrics).</item>
/// </list>
/// Authorization (the [Authorize] policies) runs before MVC filters, and the action itself still runs (the user's
/// access to the item, CanDownload and the download activity log): only its file result is replaced.
/// Every other action, and every item that is not a synced Musicaar track, is untouched.
/// </summary>
public sealed class MusicaarItemFileFilter : IAsyncActionFilter
{
    /// <summary>The Musicaar feature that gates downloads.</summary>
    internal const string DownloadFeature = "track.download";

    /// <summary>The claim Jellyfin stores the user id in (Jellyfin.Api/Constants/InternalClaimTypes.cs).</summary>
    private const string UserIdClaim = "Jellyfin-UserId";

    /// <summary>The claim Jellyfin stores the client (app) name in.</summary>
    private const string ClientClaim = "Jellyfin-Client";

    private readonly ILibraryManager _libraryManager;
    private readonly MusicaarClient _client;
    private readonly ILogger<MusicaarItemFileFilter> _logger;
    private readonly Func<string?> _ffmpeg;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarItemFileFilter"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="encoder">Jellyfin's media encoder (its ffmpeg rewraps streams for some apps).</param>
    /// <param name="logger">The logger.</param>
    public MusicaarItemFileFilter(ILibraryManager libraryManager, MusicaarClient client, IMediaEncoder encoder, ILogger<MusicaarItemFileFilter> logger)
        : this(libraryManager, client, logger, () => encoder.EncoderPath)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarItemFileFilter"/> class (tests).
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="ffmpeg">The ffmpeg path, or null when there is none.</param>
    internal MusicaarItemFileFilter(ILibraryManager libraryManager, MusicaarClient client, ILogger<MusicaarItemFileFilter> logger, Func<string?>? ffmpeg = null)
    {
        _libraryManager = libraryManager;
        _client = client;
        _logger = logger;
        _ffmpeg = ffmpeg ?? (() => null);
    }

    /// <summary>The endpoints this filter handles.</summary>
    internal enum Route
    {
        /// <summary>Not handled.</summary>
        None,

        /// <summary>GET /Items/{id}/File.</summary>
        File,

        /// <summary>GET /Items/{id}/Download.</summary>
        Download,

        /// <summary>GET /Audio/{id}/Lyrics.</summary>
        Lyrics,
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var route = Classify(context.ActionDescriptor, context.HttpContext.Request.Method);
        if (route == Route.None
            || !context.ActionArguments.TryGetValue("itemId", out var raw) || raw is not Guid itemId
            || !MusicaarMediaSourceProvider.TryGetLibraryTrack(_libraryManager.GetItemById(itemId), out var source, out var id))
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (route == Route.Download && await _client.IsFeatureDisabledAsync(DownloadFeature, context.HttpContext.RequestAborted).ConfigureAwait(false))
        {
            context.Result = new ObjectResult("Downloads are turned off on the Musicaar server.") { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }

        var executed = await next().ConfigureAwait(false);
        if (executed.Exception is not null && !executed.ExceptionHandled)
        {
            return;
        }

        // the same lookup as the action (user access rules): GetLyrics answers 404 for both "no access" and "no lyrics"
        var item = _libraryManager.GetItemById<BaseItem>(itemId, UserId(context.HttpContext.User));
        if (item is null)
        {
            return;
        }

        if (route == Route.File && executed.Result is FileResult
            && MusicaarAdtsResult.IsFor(context.HttpContext.User.FindFirst(ClientClaim)?.Value) && _ffmpeg() is { Length: > 0 } ffmpeg)
        {
            // apps that play a fragmented MP4 only once it is whole (Manet): plain AAC, playable as it arrives
            executed.Result = new MusicaarAdtsResult(_client, ffmpeg, source, id, _logger);
        }
        else if (route is Route.File or Route.Download && executed.Result is FileResult)
        {
            var name = route == Route.Download ? DownloadName(item) : null;
            executed.Result = new MusicaarStreamResult(_client, source, id, name, _logger);
        }
        else if (route == Route.Lyrics && executed.Result is NotFoundResult)
        {
            var lyrics = await _client.LyricsAsync(source, id, context.HttpContext.RequestAborted).ConfigureAwait(false);
            var dto = MusicaarLyrics.ToDto(lyrics, Metadata(item));
            if (dto is not null)
            {
                executed.Result = new OkObjectResult(dto);
            }
        }
    }

    /// <summary>Tells which handled endpoint an action is (by controller and action name: Jellyfin.Api is not referenced).</summary>
    /// <param name="action">The action.</param>
    /// <param name="method">The HTTP method.</param>
    /// <returns>The route, or <see cref="Route.None"/>.</returns>
    internal static Route Classify(ActionDescriptor action, string method)
    {
        if (action is not ControllerActionDescriptor c || !HttpMethods.IsGet(method))
        {
            return Route.None;
        }

        return (c.ControllerName, c.ActionName) switch
        {
            ("Library", "GetFile") => Route.File,
            ("Library", "GetDownload") => Route.Download,
            ("Lyrics", "GetLyrics") => Route.Lyrics,
            _ => Route.None,
        };
    }

    /// <summary>Gets the attachment name of a track: "Artist - Title".</summary>
    /// <param name="item">The item.</param>
    /// <returns>The file name without extension.</returns>
    internal static string DownloadName(BaseItem item)
    {
        var artist = item is IHasArtist a ? a.Artists?.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) : null;
        if (artist is null && item is IHasAlbumArtist aa)
        {
            artist = aa.AlbumArtists?.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        }

        return MusicaarStreamResult.SafeFileName(artist, item.Name);
    }

    /// <summary>Reads the Jellyfin user id claim (Jellyfin.Api InternalClaimTypes.UserId), or empty.</summary>
    /// <param name="principal">The request user.</param>
    /// <returns>The user id, or <see cref="Guid.Empty"/>.</returns>
    internal static Guid UserId(ClaimsPrincipal principal)
        => Guid.TryParse(principal.FindFirst(UserIdClaim)?.Value, out var id) ? id : Guid.Empty;

    private static LyricMetadata Metadata(BaseItem item) => new()
    {
        Title = item.Name,
        Artist = (item as IHasArtist)?.Artists?.FirstOrDefault(),
        Album = (item as Audio)?.Album,
        Length = item.RunTimeTicks,
    };
}
