using System;
using System.Diagnostics.CodeAnalysis;

namespace Jellyfin.Plugin.Musicaar.Api;

/// <summary>
/// The ids this plugin gives Musicaar things inside Jellyfin, and the way back from a stream URL to a track.
/// Channel item ids: "track:{source}:{id}", "album:{id}", "playlist:{id}", "artist:{id}", "shelf:{page}:{shelfId}", ...
/// Synced library items keep the stream URL (in their .strm file) and the provider id <see cref="ProviderKey"/> = "{source}:{id}".
/// </summary>
public static class MusicaarIds
{
    /// <summary>The provider id key Musicaar tracks carry in Jellyfin (value "{source}:{id}").</summary>
    public const string ProviderKey = "Musicaar";

    /// <summary>Builds a track's channel item id.</summary>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>The channel id.</returns>
    public static string Track(string source, string id) => $"track:{source}:{id}";

    /// <summary>Builds the provider id value of a track.</summary>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>"{source}:{id}".</returns>
    public static string ProviderValue(string source, string id) => $"{source}:{id}";

    /// <summary>Reads a track channel id ("track:{source}:{id}") or a provider value ("{source}:{id}").</summary>
    /// <param name="value">The id.</param>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>Whether it named a track.</returns>
    public static bool TryParseTrack(string? value, [NotNullWhen(true)] out string? source, [NotNullWhen(true)] out string? id)
    {
        source = id = null;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var rest = value.StartsWith("track:", StringComparison.Ordinal) ? value[6..] : value;
        var colon = rest.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == rest.Length - 1)
        {
            return false;
        }

        source = rest[..colon];
        id = rest[(colon + 1)..];
        return true;
    }

    /// <summary>
    /// Reads a Musicaar stream URL (…/api/stream/{source}/{id}?…) back to its track, whatever the server host:
    /// .strm files written before a server URL change still resolve.
    /// </summary>
    /// <param name="url">The URL (or a .strm file's content).</param>
    /// <param name="source">The source key.</param>
    /// <param name="id">The track id.</param>
    /// <returns>Whether it was a Musicaar stream URL.</returns>
    public static bool TryParseStreamUrl(string? url, [NotNullWhen(true)] out string? source, [NotNullWhen(true)] out string? id)
    {
        source = id = null;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // …/api/stream/{source}/{id}: the last four segments (a reverse proxy may add a prefix before them)
        var n = parts.Length;
        if (n < 4 || parts[n - 4] != "api" || parts[n - 3] != "stream")
        {
            return false;
        }

        source = Uri.UnescapeDataString(parts[n - 2]);
        id = Uri.UnescapeDataString(parts[n - 1]);
        return source.Length > 0 && id.Length > 0;
    }
}
