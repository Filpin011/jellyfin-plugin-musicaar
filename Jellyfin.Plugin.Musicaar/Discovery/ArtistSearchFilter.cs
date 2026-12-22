using System;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>
/// Runs search discovery before GET /Artists?searchTerm and GET /Artists/AlbumArtists?searchTerm (Finamp's artist search):
/// in Jellyfin 12.4 ArtistsController queries the database directly, not through ISearchManager, so the search provider
/// never sees these. The discovery job is shared with <see cref="MusicaarSearchProvider"/> (same normalized search),
/// so a client searching several endpoints brings music in once. The response is Jellyfin's own, run afterwards.
/// </summary>
public class ArtistSearchFilter : IAsyncActionFilter
{
    private readonly SearchDiscovery _discovery;
    private readonly ILogger<ArtistSearchFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArtistSearchFilter"/> class.
    /// </summary>
    /// <param name="discovery">The search discovery.</param>
    /// <param name="logger">The logger.</param>
    public ArtistSearchFilter(SearchDiscovery discovery, ILogger<ArtistSearchFilter> logger)
    {
        _discovery = discovery;
        _logger = logger;
    }

    /// <summary>Tells whether an action is one of the artist listings (by name: Jellyfin.Api is not referenced).</summary>
    /// <param name="controller">The controller name.</param>
    /// <param name="action">The action name.</param>
    /// <returns>Whether discovery applies.</returns>
    public static bool IsArtistSearch(string? controller, string? action)
        => string.Equals(controller, "Artists", StringComparison.Ordinal)
            && (string.Equals(action, "GetArtists", StringComparison.Ordinal) || string.Equals(action, "GetAlbumArtists", StringComparison.Ordinal));

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        try
        {
            if (context.ActionDescriptor is ControllerActionDescriptor d && IsArtistSearch(d.ControllerName, d.ActionName))
            {
                var term = context.ActionArguments.TryGetValue("searchTerm", out var t) ? t as string : null;
                var parentId = context.ActionArguments.TryGetValue("parentId", out var p) ? p as Guid? : null;
                var userId = context.ActionArguments.TryGetValue("userId", out var u) ? u as Guid? : null;
                if (_discovery.ShouldRun(term, parentId, [BaseItemKind.MusicArtist], [], []))
                {
                    await _discovery.SearchAsync(term!, userId, context.HttpContext.RequestAborted).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Musicaar artist search discovery failed");
        }

        await next().ConfigureAwait(false);
    }
}
