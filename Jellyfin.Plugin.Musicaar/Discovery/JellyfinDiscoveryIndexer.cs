using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Discovery;

/// <summary>
/// Indexes discovered tracks without a library scan (Jellyfin 12.4): missing folders are resolved and added one by one
/// (<see cref="ILibraryManager.ResolvePath"/> + <see cref="Folder.AddChild"/>, the ids a scan would give them), new
/// .strm files likewise, then each new item is refreshed with validation-only options. That runs the local image
/// provider (folder.jpg) and <see cref="Library.MusicaarAudioMetadataProvider"/> (its change monitor reports never-applied
/// sidecars) but no remote provider: Folder.ValidateChildren on an album would refresh it with FullRefresh
/// (MusicAlbum.RefreshAllMetadata), i.e. rate-limited MusicBrainz lookups. Expected cost: tens of ms per track.
/// </summary>
public class JellyfinDiscoveryIndexer : IDiscoveryIndexer, IDisposable
{
    private static readonly TimeSpan LibrariesTtl = TimeSpan.FromMinutes(1);

    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<JellyfinDiscoveryIndexer> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly HashSet<Guid> _repaired = [];
    private (DateTime At, List<(Guid Id, string Location)> Items) _libraries = (DateTime.MinValue, []);

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyfinDiscoveryIndexer"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="logger">The logger.</param>
    public JellyfinDiscoveryIndexer(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        ILogger<JellyfinDiscoveryIndexer> logger)
    {
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsInLibrary(string path) => LibraryOf(path) is not null;

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public bool IsInScope(Guid? parentId, string path)
    {
        var library = LibraryOf(path);
        if (library is null)
        {
            return false;
        }

        if (parentId is null || parentId.Value == Guid.Empty || parentId.Value == library.Value.Id)
        {
            return true;
        }

        // a folder inside the library (or the user's root): in scope when it holds, or is inside, the library folder
        return _libraryManager.GetItemById(parentId.Value) switch
        {
            UserRootFolder => true,
            Folder { Path: { Length: > 0 } p } => IsInside(path, p) || IsInside(p, path),
            _ => false,
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchHit>> IndexAsync(IReadOnlyCollection<string> changedDirs, IReadOnlyList<IndexRequest> tracks, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var directoryService = new DirectoryService(_fileSystem);
            var options = new MetadataRefreshOptions(directoryService)
            {
                MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
            };

            foreach (var library in changedDirs.Select(LibraryOf).OfType<(Guid Id, string Location)>().Distinct())
            {
                await RepairAsync(library, ct).ConfigureAwait(false);
            }

            // parents first: an artist folder's picture before its albums
            foreach (var dir in changedDirs.OrderBy(d => d.Length))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await IndexFolderAsync(dir, directoryService, options, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _logger.LogWarning(e, "Could not index {Dir}", dir);
                }
            }

            return await LookupAsync(tracks, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task RefreshAsync(IReadOnlyCollection<string> dirs, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
            {
                MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
            };
            var done = new HashSet<Guid>();
            foreach (var dir in dirs.OrderByDescending(d => d.Length))
            {
                // the folder itself, or the nearest one left (it drops the removed subfolders)
                var folder = default(Folder);
                for (var d = dir; d is not null && folder is null && LibraryOf(d) is { } library; d = Path.GetDirectoryName(d))
                {
                    folder = Directory.Exists(d) ? FolderAt(d, library) : null;
                }

                if (folder is not null && done.Add(folder.Id))
                {
                    await folder.ValidateChildren(new Progress<double>(), options, recursive: false, cancellationToken: ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Releases the indexing lock.</summary>
    /// <param name="disposing">Whether called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lock.Dispose();
        }
    }

    private static bool IsInside(string path, string folder)
    {
        var f = Path.TrimEndingDirectorySeparator(folder);
        return path.Equals(f, StringComparison.OrdinalIgnoreCase) || path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The artist item, created like the artists scan task would. A new one gets its PresentationUniqueKey now (GET
    /// /Artists groups by it: without it every new artist falls into one group); DateLastRefreshed stays unset, so the
    /// next library scan still refreshes it fully (images, MusicBrainz).
    /// </summary>
    private async Task<MusicArtist?> EnsureArtistAsync(string name, CancellationToken ct)
    {
        var artist = _libraryManager.GetArtist(name);
        if (artist is not null && string.IsNullOrEmpty(artist.PresentationUniqueKey))
        {
            artist.PresentationUniqueKey = artist.CreatePresentationUniqueKey();
            await artist.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }

        return artist;
    }

    private (Guid Id, string Location)? LibraryOf(string path)
    {
        var (at, items) = _libraries;
        if (DateTime.UtcNow - at > LibrariesTtl)
        {
            items = [];
            foreach (var f in _libraryManager.GetVirtualFolders())
            {
                if ((f.CollectionType is null || f.CollectionType == CollectionTypeOptions.music) && Guid.TryParse(f.ItemId, out var id))
                {
                    foreach (var l in f.Locations ?? [])
                    {
                        items.Add((id, Path.TrimEndingDirectorySeparator(Path.GetFullPath(l))));
                    }
                }
            }

            _libraries = (DateTime.UtcNow, items);
        }

        foreach (var l in items)
        {
            if (IsInside(path, l.Location))
            {
                return l;
            }
        }

        return null;
    }

    /// <summary>
    /// The library item of a folder. At a library location that is the library's physical folder (a child of the root
    /// folder, as a scan files it), not the CollectionFolder: items get their TopParentId from it, and user queries
    /// (artist pages, GET /Artists) only see items whose TopParentId is one of the library's physical folders.
    /// </summary>
    private Folder? FolderAt(string dir, (Guid Id, string Location) library)
        => dir.Equals(library.Location, StringComparison.OrdinalIgnoreCase)
            ? PhysicalFolder(library)
            : _libraryManager.FindByPath(dir, true) as Folder;

    private Folder? PhysicalFolder((Guid Id, string Location) library)
    {
        bool At(Folder f) => f.Path is { Length: > 0 } p && Path.TrimEndingDirectorySeparator(p).Equals(library.Location, StringComparison.OrdinalIgnoreCase);
        return (_libraryManager.GetItemById(library.Id) as CollectionFolder)?.GetPhysicalFolders().FirstOrDefault(At)
            ?? _libraryManager.RootFolder.Children.OfType<Folder>().FirstOrDefault(At);
    }

    /// <summary>
    /// Plugin 0.2.0 and earlier filed new top folders under the CollectionFolder: they and everything in them had no
    /// valid TopParentId (found by search, missing from artist pages until a library scan). Moves them under the
    /// physical folder and saves them again, once per library.
    /// </summary>
    private async Task RepairAsync((Guid Id, string Location) library, CancellationToken ct)
    {
        if (!_repaired.Add(library.Id)
            || _libraryManager.GetItemById(library.Id) is not CollectionFolder collection
            || PhysicalFolder(library) is not { } physical)
        {
            return;
        }

        var misfiled = _libraryManager.GetItemList(new InternalItemsQuery { ParentId = collection.Id })
            .Where(i => i.Path is { Length: > 0 } p && IsInside(p, library.Location) && !p.Equals(library.Location, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var item in misfiled)
        {
            item.SetParent(physical);
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            if (item is Folder folder)
            {
                foreach (var child in folder.GetRecursiveChildren())
                {
                    await child.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                }
            }
        }

        if (misfiled.Count > 0)
        {
            _logger.LogInformation("Musicaar: moved {Count} folders under the library folder of {Location}", misfiled.Count, library.Location);
        }
    }

    /// <summary>Finds a folder's item, adding it (and its missing parents) to the library when new.</summary>
    private async Task<Folder?> EnsureFolderAsync(string dir, IDirectoryService directoryService, MetadataRefreshOptions options, CancellationToken ct)
    {
        if (LibraryOf(dir) is not { } library)
        {
            return null;
        }

        if (FolderAt(dir, library) is { } existing)
        {
            return existing;
        }

        var parentDir = Path.GetDirectoryName(dir);
        var parent = parentDir is null ? null : await EnsureFolderAsync(parentDir, directoryService, options, ct).ConfigureAwait(false);
        var info = _fileSystem.GetDirectoryInfo(dir);
        if (parent is null || !info.Exists || _libraryManager.ResolvePath(info, parent, directoryService, CollectionType.music) is not Folder folder)
        {
            return null;
        }

        parent.AddChild(folder);
        await folder.RefreshMetadata(options, ct).ConfigureAwait(false);
        _logger.LogDebug("Added folder {Dir}", dir);
        return folder;
    }

    private async Task IndexFolderAsync(string dir, IDirectoryService directoryService, MetadataRefreshOptions options, CancellationToken ct)
    {
        var folder = await EnsureFolderAsync(dir, directoryService, options, ct).ConfigureAwait(false);
        if (folder is null)
        {
            _logger.LogDebug("{Dir} is in no library", dir);
            return;
        }

        var added = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*" + Library.LibraryPaths.StrmExt))
        {
            if (_libraryManager.FindByPath(file, false) is { } known)
            {
                // its sidecar changed (it got its number in the album): the Musicaar metadata provider applies it
                if (known is Audio audio && Library.MusicaarAudioMetadataProvider.SidecarPath(file) is { } sidecar
                    && File.GetLastWriteTimeUtc(sidecar) > audio.DateLastSaved)
                {
                    await audio.RefreshMetadata(options, ct).ConfigureAwait(false);
                }

                continue;
            }

            if (_libraryManager.ResolvePath(_fileSystem.GetFileInfo(file), folder, directoryService, CollectionType.music) is not Audio track)
            {
                continue;
            }

            folder.AddChild(track);
            await track.RefreshMetadata(options, ct).ConfigureAwait(false);
            added++;
        }

        // the album takes its name, artists and year from its tracks (and folder.jpg as its image)
        var refresh = new MetadataRefreshOptions(options) { ForceSave = added > 0 };
        await folder.RefreshMetadata(refresh, ct).ConfigureAwait(false);
    }

    private async Task<List<SearchHit>> LookupAsync(IReadOnlyList<IndexRequest> tracks, CancellationToken ct)
    {
        var best = new Dictionary<Guid, SearchHit>();
        void Add(Guid id, BaseItemKind kind, float score)
        {
            if (!best.TryGetValue(id, out var hit) || hit.Score < score)
            {
                best[id] = new SearchHit(id, kind, score);
            }
        }

        var artists = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in tracks.GroupBy(t => Path.GetDirectoryName(t.Path) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            if (LibraryOf(group.Key) is not { } library || FolderAt(group.Key, library) is not { } folder)
            {
                continue;
            }

            var children = _libraryManager.GetItemList(new InternalItemsQuery { ParentId = folder.Id, IncludeItemTypes = [BaseItemKind.Audio] })
                .Where(i => i.Path is not null)
                .GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var t in group)
            {
                if (!children.TryGetValue(t.Path, out var item))
                {
                    continue;
                }

                Add(item.Id, BaseItemKind.Audio, t.TrackScore);
                if (folder is MusicAlbum)
                {
                    Add(folder.Id, BaseItemKind.MusicAlbum, t.AlbumScore);
                }

                foreach (var name in t.Artists)
                {
                    if (!artists.TryGetValue(name, out var artistId))
                    {
                        try
                        {
                            artistId = (await EnsureArtistAsync(name, ct).ConfigureAwait(false))?.Id;
                        }
                        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException)
                        {
                            _logger.LogDebug(e, "No artist item for {Name}", name);
                            artistId = null;
                        }

                        artists[name] = artistId;
                    }

                    if (artistId is { } a)
                    {
                        Add(a, BaseItemKind.MusicArtist, t.ArtistScore);
                    }
                }
            }
        }

        return best.Values.OrderByDescending(h => h.Score).ToList();
    }
}
