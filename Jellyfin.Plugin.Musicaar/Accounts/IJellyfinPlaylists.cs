using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;

#pragma warning disable SA1201, SA1402, SA1649 // the contract and its small records stay together

namespace Jellyfin.Plugin.Musicaar.Accounts;

/// <summary>An entry of a Jellyfin playlist.</summary>
/// <param name="ItemId">The item id.</param>
/// <param name="Key">The Musicaar track ("source:id", the item's Musicaar provider id), or null for any other item.</param>
public sealed record JellyfinPlaylistEntry(Guid ItemId, string? Key);

/// <summary>An audio playlist a Jellyfin user owns.</summary>
/// <param name="Id">The playlist id.</param>
/// <param name="Name">The name.</param>
/// <param name="Entries">The entries, in order.</param>
/// <param name="LastSaved">When Jellyfin last saved it (UTC).</param>
public sealed record JellyfinPlaylist(Guid Id, string Name, IReadOnlyList<JellyfinPlaylistEntry> Entries, DateTime LastSaved);

/// <summary>
/// The Jellyfin side of the playlist sync, kept behind an interface so the sync is testable without a server.
/// </summary>
public interface IJellyfinPlaylists
{
    /// <summary>Tells whether a Jellyfin user exists.</summary>
    /// <param name="userId">The user id.</param>
    /// <returns>Whether it exists.</returns>
    bool UserExists(Guid userId);

    /// <summary>Gets the user who owns the library sync's playlists when none is chosen: the first administrator.</summary>
    /// <returns>The user id, or null when there is none.</returns>
    Guid? DefaultOwner();

    /// <summary>Gets the audio playlists a user owns (not the ones only shared with them).</summary>
    /// <param name="userId">The user id.</param>
    /// <returns>The playlists.</returns>
    IReadOnlyList<JellyfinPlaylist> GetPlaylists(Guid userId);

    /// <summary>Creates an audio playlist owned by a user.</summary>
    /// <param name="userId">The owner.</param>
    /// <param name="name">The name.</param>
    /// <param name="items">The items, in order.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The playlist id.</returns>
    Task<Guid> CreateAsync(Guid userId, string name, IReadOnlyList<Guid> items, CancellationToken ct);

    /// <summary>Renames a playlist and/or replaces its items.</summary>
    /// <param name="userId">The owner.</param>
    /// <param name="playlistId">The playlist id.</param>
    /// <param name="name">The new name, or null to keep it.</param>
    /// <param name="items">The new items in order, or null to keep them.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task UpdateAsync(Guid userId, Guid playlistId, string? name, IReadOnlyList<Guid>? items, CancellationToken ct);

    /// <summary>Deletes a playlist (not its items).</summary>
    /// <param name="playlistId">The playlist id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task DeleteAsync(Guid playlistId, CancellationToken ct);

    /// <summary>Finds the library item of a file.</summary>
    /// <param name="path">The full path.</param>
    /// <returns>The item id, or null when Jellyfin does not know the file.</returns>
    Guid? FindItem(string path);

    /// <summary>Describes a Musicaar track item from what Jellyfin knows (title, artists, album, duration, kind).</summary>
    /// <param name="itemId">The item id.</param>
    /// <returns>The track (source and id set), or null.</returns>
    Item? DescribeTrack(Guid itemId);
}
