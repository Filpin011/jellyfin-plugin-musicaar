using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>
/// Runs <see cref="ArtistDiscovery"/> before an artist's items are listed: GET /Items (and the legacy
/// /Users/{userId}/Items) with artistIds, albumArtistIds or contributingArtistIds is how the web client, Jellify and
/// Finamp fill an artist page. The response is Jellyfin's own, run afterwards; what arrives later shows on the next load.
/// </summary>
public class ArtistPageFilter : IAsyncActionFilter
{
    /// <summary>Artist lists naming more artists than this are not artist pages (e.g. a home screen), and are left alone.</summary>
    public const int MaxArtists = 2;

    private static readonly string[] ArtistArguments = ["artistIds", "albumArtistIds", "contributingArtistIds"];

    private readonly ArtistDiscovery _discovery;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ArtistPageFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArtistPageFilter"/> class.
    /// </summary>
    /// <param name="discovery">The artist discovery.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="logger">The logger.</param>
    public ArtistPageFilter(ArtistDiscovery discovery, ILibraryManager libraryManager, ILogger<ArtistPageFilter> logger)
    {
        _discovery = discovery;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>Tells whether an action lists items (by name: Jellyfin.Api is not referenced).</summary>
    /// <param name="controller">The controller name.</param>
    /// <param name="action">The action name.</param>
    /// <returns>Whether it is an item listing.</returns>
    public static bool IsItemListing(string? controller, string? action)
        => string.Equals(controller, "Items", StringComparison.Ordinal)
            && (string.Equals(action, "GetItems", StringComparison.Ordinal) || string.Equals(action, "GetItemsByUserIdLegacy", StringComparison.Ordinal));

    /// <summary>The artist ids an item listing is filtered by (none when it names too many to be an artist page).</summary>
    /// <param name="arguments">The action arguments.</param>
    /// <returns>The artist ids.</returns>
    public static IReadOnlyList<Guid> ArtistIds(IDictionary<string, object?> arguments)
    {
        var ids = ArtistArguments
            .SelectMany(name => arguments.TryGetValue(name, out var v) && v is Guid[] g ? g : [])
            .Where(g => g != Guid.Empty)
            .Distinct()
            .ToList();
        return ids.Count <= MaxArtists ? ids : [];
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        try
        {
            if (context.ActionDescriptor is ControllerActionDescriptor d
                && IsItemListing(d.ControllerName, d.ActionName)
                && ArtistIds(context.ActionArguments) is { Count: > 0 } ids
                && _discovery.IsEnabled())
            {
                var names = ids.Select(id => _libraryManager.GetItemById(id))
                    .OfType<MusicArtist>()
                    .Select(a => a.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();
                await Task.WhenAll(names.Select(n => _discovery.BringInAsync(n, context.HttpContext.RequestAborted))).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Musicaar artist page discovery failed");
        }

        await next().ConfigureAwait(false);
    }
}
