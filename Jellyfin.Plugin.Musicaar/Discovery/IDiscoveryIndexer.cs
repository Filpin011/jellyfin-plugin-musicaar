using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;

#pragma warning disable SA1201, SA1402, SA1649 // the indexer contract and its small records stay together

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>A library item a search found, with its score.</summary>
/// <param name="ItemId">The item id.</param>
/// <param name="Kind">The item type.</param>
/// <param name="Score">The score (Jellyfin's scale: exact name 100, contains 50).</param>
public sealed record SearchHit(Guid ItemId, BaseItemKind Kind, float Score);

/// <summary>A track file to find in Jellyfin after discovery.</summary>
/// <param name="Path">The .strm path (full).</param>
/// <param name="TrackScore">The score of the track.</param>
/// <param name="AlbumScore">The score of its album.</param>
/// <param name="ArtistScore">The score of its artists.</param>
/// <param name="Artists">Its artists and album artists.</param>
public sealed record IndexRequest(string Path, float TrackScore, float AlbumScore, float ArtistScore, IReadOnlyList<string> Artists);

/// <summary>
/// The Jellyfin side of search discovery, kept behind an interface so the rest is testable without a server.
/// </summary>
public interface IDiscoveryIndexer
{
    /// <summary>Tells whether a folder is inside a Jellyfin music (or mixed) library.</summary>
    /// <param name="path">The folder (full path).</param>
    /// <returns>Whether Jellyfin scans it.</returns>
    bool IsInLibrary(string path);

    /// <summary>Tells whether a search under <paramref name="parentId"/> covers the folder (no parent: every library).</summary>
    /// <param name="parentId">The parent the search is limited to.</param>
    /// <param name="path">The folder (full path).</param>
    /// <returns>Whether results from the folder belong in the search.</returns>
    bool IsInScope(Guid? parentId, string path);

    /// <summary>Adds the new files of the changed folders to the library now, then finds the items of the tracks.</summary>
    /// <param name="changedDirs">The folders where files were written.</param>
    /// <param name="tracks">The tracks to find.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The items (tracks, their albums and artists), best score per item.</returns>
    Task<IReadOnlyList<SearchHit>> IndexAsync(IReadOnlyCollection<string> changedDirs, IReadOnlyList<IndexRequest> tracks, CancellationToken ct);

    /// <summary>Makes Jellyfin see the changes (removed files, maybe removed folders) of some folders.</summary>
    /// <param name="dirs">The folders (full paths, maybe gone).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task RefreshAsync(IReadOnlyCollection<string> dirs, CancellationToken ct);

    /// <summary>Tells whether the track at a path is in use: played or a favorite of any user, or in any playlist.</summary>
    /// <param name="path">The .strm path (full).</param>
    /// <returns>Whether it is kept.</returns>
    bool IsInUse(string path);
}
