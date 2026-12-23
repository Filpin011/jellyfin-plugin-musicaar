using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Accounts;

/// <summary>
/// The Jellyfin side of the playlist sync (Jellyfin 12.4): <see cref="IPlaylistManager"/> for the playlists (as the
/// Playlists API does), <see cref="ILibraryManager"/> for the items.
/// </summary>
public class JellyfinPlaylists : IJellyfinPlaylists
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IPlaylistManager _playlistManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<JellyfinPlaylists> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyfinPlaylists"/> class.
    /// </summary>
    /// <param name="playlistManager">The playlist manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="logger">The logger.</param>
    public JellyfinPlaylists(IPlaylistManager playlistManager, ILibraryManager libraryManager, IUserManager userManager, ILogger<JellyfinPlaylists> logger)
    {
        _playlistManager = playlistManager;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool UserExists(Guid userId) => _userManager.GetUserById(userId) is not null;

    /// <inheritdoc />
    public Guid? DefaultOwner()
        => _userManager.GetUsers().FirstOrDefault(u => u.HasPermission(PermissionKind.IsAdministrator))?.Id;

    /// <inheritdoc />
    public IReadOnlyList<JellyfinPlaylist> GetPlaylists(Guid userId)
    {
        if (!UserExists(userId))
        {
            return [];
        }

        return _playlistManager.GetPlaylists(userId)
            .Where(p => p.OwnerUserId.Equals(userId) && p.MediaType != MediaType.Video)
            .Select(p => new JellyfinPlaylist(
                p.Id,
                p.Name ?? string.Empty,
                p.GetManageableItems().Select(t => new JellyfinPlaylistEntry(t.Item2.Id, KeyOf(t.Item2))).ToList(),
                p.DateLastSaved))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<Guid> CreateAsync(Guid userId, string name, IReadOnlyList<Guid> items, CancellationToken ct)
    {
        var result = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = name,
            ItemIdList = items,
            MediaType = MediaType.Audio,
            UserId = userId,
        }).ConfigureAwait(false);
        return Guid.Parse(result.Id, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public Task UpdateAsync(Guid userId, Guid playlistId, string? name, IReadOnlyList<Guid>? items, CancellationToken ct)
        => _playlistManager.UpdatePlaylist(new PlaylistUpdateRequest { Id = playlistId, UserId = userId, Name = name, Ids = items });

    /// <inheritdoc />
    public Task DeleteAsync(Guid playlistId, CancellationToken ct)
    {
        if (_libraryManager.GetItemById(playlistId) is Playlist playlist)
        {
            // as DELETE /Items/{id} does
            _libraryManager.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = true }, true);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Guid? FindItem(string path) => _libraryManager.FindByPath(path, false)?.Id;

    /// <inheritdoc />
    public Item? DescribeTrack(Guid itemId)
    {
        if (_libraryManager.GetItemById(itemId) is not BaseItem item || !MusicaarIds.TryParseTrack(KeyOf(item), out var source, out var id))
        {
            return null;
        }

        IReadOnlyList<string> artists = item is IHasArtist a ? a.Artists : [];
        var track = new Item
        {
            Type = "track",
            Source = source,
            Id = id,
            Title = item.Name,
            Artists = artists.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => new Ref { Name = n }).ToList(),
            Album = string.IsNullOrWhiteSpace(item.Album) ? null : new Ref { Name = item.Album },
            DurationSec = item.RunTimeTicks is { } ticks and > 0 ? (int)TimeSpan.FromTicks(ticks).TotalSeconds : null,
        };

        // the kind is only in the sidecar
        if (item is Audio && item.Path is { } path && path.EndsWith(LibraryPaths.StrmExt, StringComparison.OrdinalIgnoreCase))
        {
            var sidecar = path[..^LibraryPaths.StrmExt.Length] + LibraryPaths.SidecarExt;
            try
            {
                if (File.Exists(sidecar))
                {
                    track.Kind = JsonSerializer.Deserialize<TrackSidecar>(File.ReadAllBytes(sidecar), Json)?.Kind;
                }
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogDebug(e, "Could not read {Sidecar}", sidecar);
            }
        }

        return track;
    }

    private static string? KeyOf(BaseItem item)
        => item.ProviderIds is not null && item.ProviderIds.TryGetValue(MusicaarIds.ProviderKey, out var value) && MusicaarIds.TryParseTrack(value, out _, out _)
            ? value
            : null;
}
