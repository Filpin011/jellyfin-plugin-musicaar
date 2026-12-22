using System;
using System.Linq;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>What a synced collection entry names.</summary>
public enum CollectionKind
{
    /// <summary>An album: GET /api/albums/{id} (MPRE… browse ids and OLAK5uy_… audio playlists).</summary>
    Album,

    /// <summary>A playlist: GET /api/playlists/{id} (PL…, VL…, RD…, …).</summary>
    Playlist,
}

/// <summary>
/// An album or playlist to keep in the library, from a Musicaar id or a YouTube Music / YouTube / Musicaar URL.
/// </summary>
/// <param name="Kind">The kind.</param>
/// <param name="Id">The id the Musicaar API takes.</param>
public sealed record CollectionRef(CollectionKind Kind, string Id)
{
    /// <summary>
    /// Reads a synced collection entry: an id (MPREb_…, OLAK5uy_…, PL…, VL…, RD…) or a URL with
    /// <c>list=</c>, <c>/browse/{id}</c>, <c>/album/{id}</c> or <c>/playlist/{id}</c>.
    /// </summary>
    /// <param name="value">The entry.</param>
    /// <returns>The collection, or null when the entry names none.</returns>
    public static CollectionRef? Parse(string? value)
    {
        var raw = value?.Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            return null;
        }

        if (!raw.Contains("://", StringComparison.Ordinal) && raw.Contains('.', StringComparison.Ordinal) && raw.Contains('/', StringComparison.Ordinal))
        {
            raw = "https://" + raw; // "music.youtube.com/playlist?list=…"
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return IsId(raw) ? FromId(raw, null) : null;
        }

        var list = QueryValue(uri.Query, "list");
        if (!string.IsNullOrEmpty(list))
        {
            return FromId(list, null);
        }

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var segment = parts[i].ToLowerInvariant();
            CollectionKind? hint = segment switch
            {
                "album" or "albums" => CollectionKind.Album,
                "playlist" or "playlists" => CollectionKind.Playlist,
                _ => null,
            };
            if ((hint is not null || segment == "browse") && IsId(parts[i + 1]))
            {
                var r = FromId(parts[i + 1], hint);
                if (r is not null)
                {
                    return r;
                }
            }
        }

        return null;
    }

    private static CollectionRef? FromId(string id, CollectionKind? hint)
    {
        if (id.StartsWith("MPRE", StringComparison.Ordinal) || id.StartsWith("OLAK5uy_", StringComparison.Ordinal))
        {
            return new CollectionRef(CollectionKind.Album, id);
        }

        if (id.StartsWith("UC", StringComparison.Ordinal) || id.StartsWith("MPLA", StringComparison.Ordinal))
        {
            return null; // artists and channels are not collections
        }

        return new CollectionRef(hint ?? CollectionKind.Playlist, id);
    }

    private static bool IsId(string s)
        => s.Length >= 2 && s.Length <= 200 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string? QueryValue(string query, string key)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && string.Equals(pair[..eq], key, StringComparison.Ordinal))
            {
                var v = Uri.UnescapeDataString(pair[(eq + 1)..]);
                return IsId(v) ? v : null;
            }
        }

        return null;
    }
}
