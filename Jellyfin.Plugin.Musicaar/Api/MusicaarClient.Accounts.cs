using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Api;

/// <summary>
/// The accounts API (docs/accounts.md): sign-in and the account's playlists. Tokens go in the Authorization header
/// only; they are never logged (logs carry the path alone).
/// </summary>
public partial class MusicaarClient
{
    /// <summary>The device label of the tokens this plugin asks for.</summary>
    public const string DeviceName = "Jellyfin";

    private static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Signs in to Musicaar, or creates the account.</summary>
    /// <param name="username">The username.</param>
    /// <param name="password">The password.</param>
    /// <param name="create">Whether to create the account (register) instead of signing in.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The account and its new token.</returns>
    /// <exception cref="MusicaarApiException">Musicaar refused (invalid_credentials, username_taken...) or is unreachable.</exception>
    public async Task<AuthResponse> SignInAsync(string username, string password, bool create, CancellationToken ct)
    {
        using var res = await SendAsync(
            HttpMethod.Post,
            create ? "/api/auth/register" : "/api/auth/login",
            null,
            new { username, password, device = DeviceName },
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(res, ct).ConfigureAwait(false);
        var auth = await ReadAsync<AuthResponse>(res, ct).ConfigureAwait(false);
        return auth is { Token.Length: > 0 } ? auth : throw new MusicaarApiException("bad_response", "Musicaar answered without a token.", res.StatusCode);
    }

    /// <summary>Revokes a token (best effort: failures are ignored).</summary>
    /// <param name="token">The token.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SignOutAsync(string token, CancellationToken ct)
    {
        try
        {
            using var res = await SendAsync(HttpMethod.Post, "/api/auth/logout", token, null, ct).ConfigureAwait(false);
        }
        catch (MusicaarApiException e)
        {
            _logger.LogDebug("Musicaar sign-out failed: {Code}", e.Code);
        }
    }

    /// <summary>Gets the changes of the account's playlists after a cursor.</summary>
    /// <param name="token">The token.</param>
    /// <param name="since">The cursor (0: everything).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The changes.</returns>
    /// <exception cref="MusicaarApiException">Musicaar refused (unauthorized...) or is unreachable.</exception>
    public async Task<PlaylistChanges> PlaylistChangesAsync(string token, long since, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Get, "/api/me/playlists?since=" + Math.Max(0, since).ToString(CultureInfo.InvariantCulture), token, null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(res, ct).ConfigureAwait(false);
        return await ReadAsync<PlaylistChanges>(res, ct).ConfigureAwait(false) ?? throw new MusicaarApiException("bad_response", "Empty answer.", res.StatusCode);
    }

    /// <summary>Stores a playlist (last writer wins by updatedAt).</summary>
    /// <param name="token">The token.</param>
    /// <param name="id">The playlist id.</param>
    /// <param name="playlist">The playlist.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The stored playlist, or the server's newer state (409).</returns>
    /// <exception cref="MusicaarApiException">Musicaar refused (too_many_tracks, validation_error...) or is unreachable.</exception>
    public async Task<PlaylistWriteResult> PutPlaylistAsync(string token, string id, PlaylistWrite playlist, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Put, "/api/me/playlists/" + Uri.EscapeDataString(id), token, playlist, ct).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.Conflict)
        {
            var conflict = await ReadAsync<PlaylistWriteResult>(res, ct).ConfigureAwait(false) ?? new PlaylistWriteResult();
            conflict.Conflict = true;
            return conflict;
        }

        await EnsureSuccessAsync(res, ct).ConfigureAwait(false);
        return await ReadAsync<PlaylistWriteResult>(res, ct).ConfigureAwait(false) ?? throw new MusicaarApiException("bad_response", "Empty answer.", res.StatusCode);
    }

    /// <summary>Deletes a playlist (a tombstone that wins when not older than the stored playlist).</summary>
    /// <param name="token">The token.</param>
    /// <param name="id">The playlist id.</param>
    /// <param name="deletedAt">When it was deleted.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Nothing when deleted, or the server's newer playlist (409).</returns>
    /// <exception cref="MusicaarApiException">Musicaar refused or is unreachable.</exception>
    public async Task<PlaylistWriteResult> DeletePlaylistAsync(string token, string id, long deletedAt, CancellationToken ct)
    {
        var path = "/api/me/playlists/" + Uri.EscapeDataString(id) + "?deletedAt=" + Math.Max(0, deletedAt).ToString(CultureInfo.InvariantCulture);
        using var res = await SendAsync(HttpMethod.Delete, path, token, null, ct).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.Conflict)
        {
            var conflict = await ReadAsync<PlaylistWriteResult>(res, ct).ConfigureAwait(false) ?? new PlaylistWriteResult();
            conflict.Conflict = true;
            return conflict;
        }

        await EnsureSuccessAsync(res, ct).ConfigureAwait(false);
        return new PlaylistWriteResult();
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage res, CancellationToken ct)
        where T : class
    {
        try
        {
            return await res.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false);
        }
        catch (JsonException e)
        {
            throw new MusicaarApiException("bad_response", "Musicaar answered with invalid JSON: " + e.Message, res.StatusCode);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode)
        {
            return;
        }

        string code = "http_" + ((int)res.StatusCode).ToString(CultureInfo.InvariantCulture);
        string message = "Musicaar answered " + ((int)res.StatusCode).ToString(CultureInfo.InvariantCulture) + ".";
        try
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } s)
                {
                    code = s;
                }

                if (error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } text)
                {
                    message = text;
                }
            }
        }
        catch (JsonException)
        {
            // not the contract's error shape: keep the status
        }

        throw new MusicaarApiException(code, message, res.StatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, string? token, object? body, CancellationToken ct)
    {
        var uri = Build(pathAndQuery) ?? throw new MusicaarApiException(MusicaarApiException.Unreachable, "The Musicaar server URL is not configured.");
        using var request = new HttpRequestMessage(method, uri);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: WriteJson);
        }

        try
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            var res = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogDebug("Musicaar {Method} {Path} answered {Status}", method.Method, uri.AbsolutePath, (int)res.StatusCode);
            }

            return res;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Musicaar {Method} {Path} failed: {Message}", method.Method, uri.AbsolutePath, e.Message);
            throw new MusicaarApiException("Musicaar could not be reached: " + e.Message, e);
        }
    }
}
