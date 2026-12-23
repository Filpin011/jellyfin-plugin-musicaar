using System;
using System.Collections.Generic;
using System.Net;

#pragma warning disable SA1402, SA1649 // the wire models stay together, one file per API

namespace Jellyfin.Plugin.Musicaar.Api;

// Wire models of Musicaar's accounts API (docs/accounts.md). Times are epoch milliseconds.

/// <summary>A Musicaar account.</summary>
public sealed class AccountUser
{
    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the username (lower-case).</summary>
    public string Username { get; set; } = string.Empty;
}

/// <summary>POST /api/auth/register and /api/auth/login.</summary>
public sealed class AuthResponse
{
    /// <summary>Gets or sets the account.</summary>
    public AccountUser User { get; set; } = new();

    /// <summary>Gets or sets the token (a secret: never logged, never returned by the plugin).</summary>
    public string Token { get; set; } = string.Empty;
}

/// <summary>A playlist of a Musicaar account.</summary>
public sealed class AccountPlaylist
{
    /// <summary>Gets or sets the id, chosen by the client that created it.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the description.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the cover URL.</summary>
    public string? Cover { get; set; }

    /// <summary>Gets or sets the tracks, in order (full Track objects).</summary>
    public List<Item> Tracks { get; set; } = [];

    /// <summary>Gets or sets when it was created.</summary>
    public long CreatedAt { get; set; }

    /// <summary>Gets or sets when a user last changed it (last writer wins).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Gets or sets the server's revision of the change.</summary>
    public long Revision { get; set; }
}

/// <summary>A deleted playlist.</summary>
public sealed class PlaylistTombstone
{
    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was deleted.</summary>
    public long DeletedAt { get; set; }

    /// <summary>Gets or sets the server's revision of the deletion.</summary>
    public long Revision { get; set; }
}

/// <summary>GET /api/me/playlists?since=.</summary>
public sealed class PlaylistChanges
{
    /// <summary>Gets or sets the playlists changed after the cursor.</summary>
    public List<AccountPlaylist> Playlists { get; set; } = [];

    /// <summary>Gets or sets the playlists deleted after the cursor.</summary>
    public List<PlaylistTombstone> Deleted { get; set; } = [];

    /// <summary>Gets or sets the account's current cursor.</summary>
    public long Revision { get; set; }
}

/// <summary>The body of PUT /api/me/playlists/{id}.</summary>
public sealed class PlaylistWrite
{
    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the description.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the cover URL.</summary>
    public string? Cover { get; set; }

    /// <summary>Gets or sets the tracks.</summary>
    public List<Item> Tracks { get; set; } = [];

    /// <summary>Gets or sets when it was created.</summary>
    public long CreatedAt { get; set; }

    /// <summary>Gets or sets when it was changed.</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>The answer of a PUT or a DELETE of a playlist, 200/204 or 409.</summary>
public sealed class PlaylistWriteResult
{
    /// <summary>Gets or sets the stored playlist: ours (200), or the server's newer one (409).</summary>
    public AccountPlaylist? Playlist { get; set; }

    /// <summary>Gets or sets the tombstone that won over a PUT (409 with no playlist).</summary>
    public PlaylistTombstone? Deleted { get; set; }

    /// <summary>Gets or sets a value indicating whether the server kept a newer state (409 stale_write).</summary>
    public bool Conflict { get; set; }
}

/// <summary>
/// A failed call to the accounts API: <see cref="Code"/> is Musicaar's error code (invalid_credentials, username_taken,
/// registration_closed, unauthorized, validation_error, too_many_tracks...) or "unreachable".
/// </summary>
public sealed class MusicaarApiException : Exception
{
    /// <summary>The code of a transport failure (or an unset server URL).</summary>
    public const string Unreachable = "unreachable";

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarApiException"/> class.
    /// </summary>
    public MusicaarApiException()
        : this(Unreachable, "Musicaar could not be reached.")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarApiException"/> class.
    /// </summary>
    /// <param name="message">The message.</param>
    public MusicaarApiException(string message)
        : this(Unreachable, message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarApiException"/> class.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public MusicaarApiException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = Unreachable;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarApiException"/> class.
    /// </summary>
    /// <param name="code">The error code.</param>
    /// <param name="message">The message.</param>
    /// <param name="status">The HTTP status, if Musicaar answered.</param>
    public MusicaarApiException(string code, string message, HttpStatusCode? status = null)
        : base(message)
    {
        Code = code;
        Status = status;
    }

    /// <summary>Gets the error code.</summary>
    public string Code { get; } = Unreachable;

    /// <summary>Gets the HTTP status, if Musicaar answered.</summary>
    public HttpStatusCode? Status { get; }
}
