using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Musicaar.Tests;

/// <summary>
/// A fake Musicaar server: canned JSON per path (path + query, as requested), and a log of requests.
/// </summary>
public sealed class FakeMusicaar : HttpMessageHandler, IHttpClientFactory
{
    public const string BaseUrl = "http://musicaar.test:8010";

    private readonly ConcurrentDictionary<string, (HttpStatusCode Status, string Body)> _routes = new(StringComparer.Ordinal);

    public PluginConfiguration Config { get; } = new() { ServerUrl = BaseUrl };

    public List<string> Requests { get; } = [];

    /// <summary>Answers <paramref name="pathAndQuery"/> (exact, or the path alone to match any query) with JSON.</summary>
    public FakeMusicaar On(string pathAndQuery, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        _routes[pathAndQuery] = (status, json);
        return this;
    }

    /// <summary>Gets or sets a handler asked first (stateful routes); null answers fall back to the canned routes.</summary>
    public Func<HttpRequestMessage, string?, HttpResponseMessage?>? Handler { get; set; }

    public MusicaarClient Client() => new(this, NullLogger<MusicaarClient>.Instance, () => Config);

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        lock (Requests)
        {
            Requests.Add(uri.PathAndQuery);
        }

        if (Handler is { } handler)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (handler(request, body) is { } answer)
            {
                return answer;
            }
        }

        if (_routes.TryGetValue(uri.PathAndQuery, out var hit) || _routes.TryGetValue(uri.AbsolutePath, out hit))
        {
            return new HttpResponseMessage(hit.Status) { Content = new StringContent(hit.Body, Encoding.UTF8, "application/json") };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"error\":{\"code\":\"not_found\",\"message\":\"\"}}") };
    }
}
