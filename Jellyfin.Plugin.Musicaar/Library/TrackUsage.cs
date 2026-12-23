using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// Tells whether a Musicaar track is in use in Jellyfin: in a playlist (not one of the library sync's own), a favorite
/// of any user, or played. Such a track is never removed, neither by the discovery cleanup nor by the library sync.
/// </summary>
public class TrackUsage
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILinkedChildrenService _linkedChildren;
    private readonly LibrarySync _sync;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackUsage"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="linkedChildren">The linked children (playlist entries).</param>
    /// <param name="sync">The library sync (its own playlists, charts and mixes, do not keep a track).</param>
    public TrackUsage(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager, ILinkedChildrenService linkedChildren, LibrarySync sync)
    {
        _sync = sync;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _linkedChildren = linkedChildren;
    }

    /// <summary>Tells whether the track at a path is in use: played or a favorite of any user, or in any playlist.</summary>
    /// <param name="path">The .strm path (full).</param>
    /// <returns>Whether it is kept.</returns>
    public bool IsInUse(string path)
    {
        var item = _libraryManager.FindByPath(path, false);
        if (item is null)
        {
            return false;
        }

        if (_linkedChildren.GetManualLinkedParentIds(item.Id, BaseItemKind.Playlist).Any(id => !_sync.Playlists.IsManaged(id)))
        {
            return true;
        }

        foreach (var user in _userManager.GetUsers())
        {
            if (_userDataManager.GetUserData(user, item) is { } data && (data.IsFavorite || data.Played || data.PlayCount > 0))
            {
                return true;
            }
        }

        return false;
    }
}
