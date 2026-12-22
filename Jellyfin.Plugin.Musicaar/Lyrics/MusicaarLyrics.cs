using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.Musicaar.Api;
using MediaBrowser.Model.Lyrics;

namespace Jellyfin.Plugin.Musicaar.Lyrics;

/// <summary>
/// Turns Musicaar lyrics into what Jellyfin stores (an LRC or TXT file, parsed by its LrcLyricParser/TxtLyricParser)
/// and serves (a <see cref="LyricDto"/>, whose line starts are in ticks). Synced lines win over plain text.
/// </summary>
public static class MusicaarLyrics
{
    /// <summary>Formats lyrics as a lyric file.</summary>
    /// <param name="lyrics">The lyrics.</param>
    /// <returns>The format (lrc or txt) and the text, or null when there are none.</returns>
    public static (string Format, string Text)? ToFile(LyricsResponse? lyrics)
    {
        var synced = Synced(lyrics);
        if (synced.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var line in synced)
            {
                var t = TimeSpan.FromMilliseconds(Math.Max(0, line.TimeMs));
                sb.Append('[')
                    .Append(((int)t.TotalMinutes).ToString("00", CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(t.Seconds.ToString("00", CultureInfo.InvariantCulture))
                    .Append('.')
                    .Append((t.Milliseconds / 10).ToString("00", CultureInfo.InvariantCulture))
                    .Append(']')
                    .Append(OneLine(line.Text))
                    .Append('\n');
            }

            return ("lrc", sb.ToString());
        }

        var plain = lyrics?.Plain?.Trim();
        return string.IsNullOrEmpty(plain) ? null : ("txt", plain.ReplaceLineEndings("\n"));
    }

    /// <summary>Builds the lyrics Jellyfin answers GET /Audio/{id}/Lyrics with.</summary>
    /// <param name="lyrics">The lyrics.</param>
    /// <param name="metadata">The track's metadata (IsSynced is set here).</param>
    /// <returns>The lyrics, or null when there are none.</returns>
    public static LyricDto? ToDto(LyricsResponse? lyrics, LyricMetadata metadata)
    {
        var synced = Synced(lyrics);
        if (synced.Count > 0)
        {
            metadata.IsSynced = true;
            return new LyricDto
            {
                Metadata = metadata,
                Lyrics = synced.Select(l => new LyricLine(OneLine(l.Text), TimeSpan.FromMilliseconds(Math.Max(0, l.TimeMs)).Ticks)).ToList(),
            };
        }

        var plain = lyrics?.Plain?.Trim();
        if (string.IsNullOrEmpty(plain))
        {
            return null;
        }

        metadata.IsSynced = false;
        return new LyricDto
        {
            Metadata = metadata,
            Lyrics = plain.ReplaceLineEndings("\n").Split('\n').Select(l => new LyricLine(l.TrimEnd())).ToList(),
        };
    }

    private static List<LyricLineInfo> Synced(LyricsResponse? lyrics)
        => lyrics?.Synced?.Where(l => l is not null).OrderBy(l => l.TimeMs).ToList() ?? [];

    private static string OneLine(string? text) => (text ?? string.Empty).ReplaceLineEndings(" ").Trim();
}
