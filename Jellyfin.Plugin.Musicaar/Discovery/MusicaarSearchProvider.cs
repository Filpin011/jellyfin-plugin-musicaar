using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>
/// Hooks search discovery into Jellyfin 12.4's search: ISearchManager asks every search provider for GET /Items?searchTerm
/// (ItemsController.GetItems) and GET /Search/Hints, and merges the internal providers' results (best score per item)
/// with the database's own (SqlSearchProvider). Found automatically (ApplicationHost.GetExports&lt;ISearchProvider&gt;):
/// it must not be registered in the container.
/// </summary>
public class MusicaarSearchProvider : IInternalSearchProvider
{
    private readonly SearchDiscovery _discovery;
    private readonly ILogger<MusicaarSearchProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarSearchProvider"/> class.
    /// </summary>
    /// <param name="discovery">The search discovery.</param>
    /// <param name="logger">The logger.</param>
    public MusicaarSearchProvider(SearchDiscovery discovery, ILogger<MusicaarSearchProvider> logger)
    {
        _discovery = discovery;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Musicaar";

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    /// <inheritdoc />
    public int Priority => 50;

    /// <inheritdoc />
    public bool CanSearch(SearchProviderQuery query)
        => _discovery.ShouldRun(query.SearchTerm, query.ParentId, query.IncludeItemTypes, query.ExcludeItemTypes, query.MediaTypes);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
    {
        try
        {
            var hits = await _discovery.SearchAsync(query.SearchTerm, query.UserId, cancellationToken).ConfigureAwait(false);
            return hits
                .Where(h => (query.IncludeItemTypes.Length == 0 || query.IncludeItemTypes.Contains(h.Kind)) && !query.ExcludeItemTypes.Contains(h.Kind))
                .Take(query.Limit ?? int.MaxValue)
                .Select(h => new SearchResult(h.ItemId, h.Score))
                .ToList();
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Musicaar search provider failed");
            return [];
        }
    }
}
