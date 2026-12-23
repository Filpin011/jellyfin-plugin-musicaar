using System;
using System.Linq;
using System.Net.Mime;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Api;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

#pragma warning disable SA1402, SA1649 // the controller and its request body stay together

namespace Jellyfin.Plugin.Musicaar.Accounts;

/// <summary>The body of POST /Musicaar/Accounts/{jellyfinUserId}/Link.</summary>
public sealed class LinkRequest
{
    /// <summary>Gets or sets the Musicaar username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the Musicaar password (used once, never stored).</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether to create the account instead of signing in.</summary>
    public bool Create { get; set; }
}

/// <summary>
/// Admin API of the plugin page's "Musicaar accounts" section: links Jellyfin users to Musicaar accounts. Tokens never
/// leave the server: no answer carries them. Answers are camelCase JSON.
/// </summary>
[ApiController]
[Route("Musicaar/Accounts")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public class MusicaarAccountsController : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AccountLinks _links;
    private readonly MusicaarClient _client;
    private readonly IJellyfinPlaylists _jellyfin;
    private readonly ITaskManager? _taskManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MusicaarAccountsController"/> class.
    /// </summary>
    /// <param name="links">The account links.</param>
    /// <param name="client">The Musicaar client.</param>
    /// <param name="jellyfin">The Jellyfin side (users).</param>
    /// <param name="taskManager">The task manager (null in tests).</param>
    public MusicaarAccountsController(AccountLinks links, MusicaarClient client, IJellyfinPlaylists jellyfin, ITaskManager taskManager)
    {
        _links = links;
        _client = client;
        _jellyfin = jellyfin;
        _taskManager = taskManager;
    }

    /// <summary>Lists the linked users (never their tokens).</summary>
    /// <returns>[{jellyfinUserId, musicaarUsername, playlists, lastSync}].</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult List()
        => Camel(_links.All().Select(l => new
        {
            jellyfinUserId = l.JellyfinUserId.ToString("N"),
            musicaarUsername = l.MusicaarUsername,
            playlists = l.Playlists.Count,
            lastSync = l.LastSync,
        }).ToList());

    /// <summary>Links a Jellyfin user to a Musicaar account: signs in (or creates the account) and keeps the token.</summary>
    /// <param name="jellyfinUserId">The Jellyfin user id.</param>
    /// <param name="request">The credentials.</param>
    /// <returns>{jellyfinUserId, musicaarUsername}, 400 {error:{code, message}}, 404 or 502.</returns>
    [HttpPost("{jellyfinUserId}/Link")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult> Link([FromRoute] Guid jellyfinUserId, [FromBody] LinkRequest request)
    {
        if (jellyfinUserId == Guid.Empty || !_jellyfin.UserExists(jellyfinUserId))
        {
            return Error("unknown_user", "No such Jellyfin user.", StatusCodes.Status404NotFound);
        }

        var username = (request?.Username ?? string.Empty).Trim();
        if (username.Length == 0 || string.IsNullOrEmpty(request?.Password))
        {
            return Error("validation_error", "Enter a username and a password.", StatusCodes.Status400BadRequest);
        }

        AuthResponse auth;
        try
        {
            auth = await _client.SignInAsync(username, request.Password, request.Create, HttpContext?.RequestAborted ?? default).ConfigureAwait(false);
        }
        catch (MusicaarApiException e) when (e.Code == MusicaarApiException.Unreachable || e.Status is null)
        {
            return Error(e.Code, "Musicaar could not be reached: check the server URL.", StatusCodes.Status502BadGateway);
        }
        catch (MusicaarApiException e)
        {
            var message = e.Code switch
            {
                "invalid_credentials" => "Wrong Musicaar username or password.",
                "username_taken" => "This Musicaar username is taken.",
                "registration_closed" => "Musicaar does not accept new accounts: ask its administrator for one.",
                _ => e.Message,
            };
            return Error(e.Code, message, StatusCodes.Status400BadRequest);
        }

        var previous = _links.Get(jellyfinUserId);
        var name = string.IsNullOrEmpty(auth.User.Username) ? username.ToLowerInvariant() : auth.User.Username;
        var link = previous is not null && string.Equals(previous.MusicaarUsername, name, StringComparison.OrdinalIgnoreCase)
            ? previous // the same account again: keep what was synced
            : new AccountLink { JellyfinUserId = jellyfinUserId };
        var oldToken = previous?.Token;
        link.MusicaarUsername = name;
        link.Token = auth.Token;
        _links.Set(link);
        if (!string.IsNullOrEmpty(oldToken))
        {
            await _client.SignOutAsync(oldToken, default).ConfigureAwait(false);
        }

        _taskManager?.QueueIfNotRunning<PlaylistSyncTask>();
        return Camel(new { jellyfinUserId = jellyfinUserId.ToString("N"), musicaarUsername = name });
    }

    /// <summary>Unlinks a Jellyfin user: signs the token out and forgets it (the Jellyfin playlists stay).</summary>
    /// <param name="jellyfinUserId">The Jellyfin user id.</param>
    /// <returns>204, or 404.</returns>
    [HttpDelete("{jellyfinUserId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Unlink([FromRoute] Guid jellyfinUserId)
    {
        var link = _links.Remove(jellyfinUserId);
        if (link is null)
        {
            return Error("not_linked", "This user is not linked.", StatusCodes.Status404NotFound);
        }

        await _client.SignOutAsync(link.Token, default).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Queues the "Sync Musicaar playlists" task now.</summary>
    /// <returns>204.</returns>
    [HttpPost("Sync")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Sync()
    {
        _taskManager?.QueueIfNotRunning<PlaylistSyncTask>();
        return NoContent();
    }

    private static JsonResult Camel(object value, int status = StatusCodes.Status200OK)
        => new(value, Json) { StatusCode = status, ContentType = MediaTypeNames.Application.Json };

    private static JsonResult Error(string code, string message, int status) => Camel(new { error = new { code, message } }, status);
}
