using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// File and folder names of the synced library: valid on Windows and Linux, short enough, and never a name
/// Jellyfin skips while scanning (hidden files, extras folders, "sample", "theme"...).
/// </summary>
public static class LibraryPaths
{
    /// <summary>The longest folder name (characters).</summary>
    public const int MaxDirName = 80;

    /// <summary>The longest file name without extension (characters).</summary>
    public const int MaxFileName = 100;

    /// <summary>The folder (inside the library path) the playlists are written to.</summary>
    public const string PlaylistsDir = "Playlists";

    /// <summary>The album folder of tracks without an album.</summary>
    public const string SinglesDir = "Singles";

    /// <summary>The extension of the stream files.</summary>
    public const string StrmExt = ".strm";

    /// <summary>The suffix of a track's metadata sidecar (next to its .strm).</summary>
    public const string SidecarExt = ".musicaar.json";

    /// <summary>
    /// The extensions of a track's lyric file (next to its .strm, same name): synced LRC, else plain text. Both are
    /// lyric files to Jellyfin (NamingOptions.LyricFileExtensions, LrcLyricParser / TxtLyricParser).
    /// </summary>
    public static readonly IReadOnlyList<string> LyricExts = [".lrc", ".txt"];

    // Windows device names, and names Jellyfin ignores or treats as extras / theme songs
    // (Emby.Server.Implementations/Library/IgnorePatterns.cs, CoreResolutionIgnoreRule.cs, Emby.Naming NamingOptions at v12.4).
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "sample", "minta", "metadata", "subs", "extrafanart", "extrathumbs", "ps3_update", "ps3_vprm", "lost+found",
        "TempRec", "TempSBE", "eaDir", "@eaDir", "#recycle", "@Recycle", "$RECYCLE.BIN", "System Volume Information", "theme",
        "trailers", "trailer", "backdrops", "theme-music", "behind the scenes", "deleted scenes", "interviews", "scenes", "samples",
        "shorts", "featurettes", "extras", "extra", "other", "clips", "specials", "thumbs.db",
    };

    /// <summary>
    /// Makes a name safe for a single path segment on Windows and Linux.
    /// </summary>
    /// <param name="name">The display name.</param>
    /// <param name="maxLength">The longest result.</param>
    /// <param name="fallback">The name used when nothing is left.</param>
    /// <returns>The segment.</returns>
    public static string Sanitize(string? name, int maxLength, string fallback = "Unknown")
    {
        var sb = new StringBuilder((name ?? string.Empty).Length);
        foreach (var c in (name ?? string.Empty).Normalize(NormalizationForm.FormC))
        {
            sb.Append(c switch
            {
                '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' => '_',
                _ when char.IsControl(c) => ' ',
                _ => c,
            });
        }

        var s = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (s.Length > maxLength)
        {
            // never cut a surrogate pair in half
            var cut = char.IsHighSurrogate(s[maxLength - 1]) ? maxLength - 1 : maxLength;
            s = s[..cut];
        }

        // Windows drops trailing dots/spaces; a leading dot hides the file (and Jellyfin ignores it)
        s = s.Trim().TrimEnd('.').TrimStart('.').Trim();
        if (s.Length == 0)
        {
            return fallback;
        }

        if (Reserved.Contains(s)
            || s.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".minta", StringComparison.OrdinalIgnoreCase))
        {
            s += " _";
        }

        return s;
    }

    /// <summary>
    /// The file name (without extension) of a track: "NN - Title" when its number in the album is known.
    /// </summary>
    /// <param name="title">The title.</param>
    /// <param name="trackNumber">The number in the album.</param>
    /// <param name="albumSize">The number of tracks of the album (for the padding).</param>
    /// <returns>The file name.</returns>
    public static string TrackFileName(string? title, int? trackNumber, int albumSize)
    {
        if (trackNumber is not > 0)
        {
            return Sanitize(title, MaxFileName);
        }

        var digits = Math.Max(2, Math.Max(albumSize, trackNumber.Value).ToString(CultureInfo.InvariantCulture).Length);
        return Sanitize(trackNumber.Value.ToString("D" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) + " - " + title, MaxFileName);
    }

    /// <summary>The lyric files a track may have: same name as its .strm, one per <see cref="LyricExts"/>.</summary>
    /// <param name="strmPath">The .strm path (relative or full).</param>
    /// <returns>The lyric file paths, in the order Jellyfin should prefer them.</returns>
    public static IEnumerable<string> LyricPaths(string strmPath)
    {
        var stem = strmPath.EndsWith(StrmExt, StringComparison.OrdinalIgnoreCase) ? strmPath[..^StrmExt.Length] : strmPath;
        return LyricExts.Select(e => stem + e);
    }

    /// <summary>Joins relative path segments with '/' (the manifest's and the playlists' separator).</summary>
    /// <param name="segments">The segments.</param>
    /// <returns>The relative path.</returns>
    public static string Join(params string[] segments) => string.Join('/', segments.Where(s => s.Length > 0));
}
