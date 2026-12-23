using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Musicaar.Accounts;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// The library sync's playlists (charts, home mixes, the synced playlists) as private Jellyfin playlists of one user:
/// a playlist file in a library would be public to every user of it (Jellyfin's PlaylistResolver sets OpenAccess).
/// Made after the scan from the tracks' .strm files, updated on every sync; the ones it made are remembered in
/// "library-playlists.json" (plugin data), so nothing else is ever touched, and the account playlist sync and the
/// track usage leave them out.
/// </summary>
public sealed class LibraryPlaylists : IDisposable
{
    private const string StateName = "library-playlists.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Func<string> _dataFolder;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private State? _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryPlaylists"/> class.
    /// </summary>
    /// <param name="dataFolder">The plugin data folder.</param>
    /// <param name="logger">The logger.</param>
    public LibraryPlaylists(Func<string> dataFolder, ILogger logger)
    {
        _dataFolder = dataFolder;
        _logger = logger;
    }

    /// <summary>Tells whether a Jellyfin playlist is one of the library sync's.</summary>
    /// <param name="playlistId">The playlist id.</param>
    /// <returns>Whether it is.</returns>
    public bool IsManaged(Guid playlistId)
    {
        lock (_stateLock)
        {
            return Load().Playlists.ContainsValue(playlistId);
        }
    }

    /// <summary>
    /// Makes the playlists Jellyfin playlists of their owner: creates the new ones (once Jellyfin knows some of their
    /// tracks), updates the changed ones, deletes the ones no longer synced (only when <paramref name="complete"/>).
    /// When the owner changes, the old owner's are deleted and made again for the new one.
    /// </summary>
    /// <param name="jellyfin">Jellyfin's playlists and items.</param>
    /// <param name="ownerId">The configured owner (id, "N" format), or empty for the first administrator.</param>
    /// <param name="playlists">The playlists, by their tracks' .strm files (full paths).</param>
    /// <param name="complete">Whether every collection was read (else no playlist is deleted).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of playlists the owner has.</returns>
    public async Task<int> ApplyAsync(IJellyfinPlaylists jellyfin, string? ownerId, IReadOnlyList<PlaylistFiles> playlists, bool complete, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var owner = Guid.TryParse(ownerId, out var configured) && configured != Guid.Empty && jellyfin.UserExists(configured)
                ? configured
                : jellyfin.DefaultOwner();
            if (owner is not { } user)
            {
                _logger.LogWarning("Musicaar playlists: no Jellyfin user to own them");
                return 0;
            }

            State state;
            lock (_stateLock)
            {
                state = Load();
            }

            var made = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            var done = false;
            try
            {
                if (state.Owner != user)
                {
                    foreach (var id in state.Playlists.Values)
                    {
                        await jellyfin.DeleteAsync(id, ct).ConfigureAwait(false);
                    }

                    state.Playlists.Clear();
                }

                var current = jellyfin.GetPlaylists(user).ToDictionary(p => p.Id);
                foreach (var p in playlists)
                {
                    var items = p.Tracks.Select(jellyfin.FindItem).OfType<Guid>().ToList();
                    if (state.Playlists.TryGetValue(p.Name, out var id) && current.TryGetValue(id, out var existing))
                    {
                        made[p.Name] = id;
                        var sameName = string.Equals(existing.Name, p.Name, StringComparison.Ordinal);
                        var sameItems = items.Count == 0 || existing.Entries.Select(e => e.ItemId).SequenceEqual(items);
                        if (!sameName || !sameItems)
                        {
                            await jellyfin.UpdateAsync(user, id, sameName ? null : p.Name, sameItems ? null : items, ct).ConfigureAwait(false);
                        }
                    }
                    else if (items.Count > 0)
                    {
                        made[p.Name] = await jellyfin.CreateAsync(user, p.Name, items, ct).ConfigureAwait(false);
                    }
                }

                foreach (var (name, id) in state.Playlists.Where(s => !made.ContainsKey(s.Key)))
                {
                    if (!complete)
                    {
                        made[name] = id; // a collection could not be read: it may come back
                    }
                    else if (current.ContainsKey(id))
                    {
                        await jellyfin.DeleteAsync(id, ct).ConfigureAwait(false);
                    }
                }

                done = true;
            }
            finally
            {
                // after an error part way, the playlists not reached yet are still there: keep them listed
                if (!done)
                {
                    foreach (var (name, id) in state.Playlists)
                    {
                        made.TryAdd(name, id);
                    }
                }

                lock (_stateLock)
                {
                    _state = new State { Owner = user, Playlists = made };
                    Save(_state);
                }
            }

            return made.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    private State Load()
    {
        if (_state is not null)
        {
            return _state;
        }

        try
        {
            var path = Path.Combine(_dataFolder(), StateName);
            _state = File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(e, "Ignoring the unreadable Musicaar playlist state");
        }

        _state ??= new State();
        _state.Playlists = new Dictionary<string, Guid>(_state.Playlists ?? [], StringComparer.OrdinalIgnoreCase);
        return _state;
    }

    private void Save(State state)
    {
        try
        {
            var folder = _dataFolder();
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, StateName), JsonSerializer.Serialize(state, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(e, "Could not save the Musicaar playlist state");
        }
    }

    /// <summary>The playlists made, and for whom.</summary>
    private sealed class State
    {
        /// <summary>Gets or sets the owner.</summary>
        public Guid Owner { get; set; }

        /// <summary>Gets or sets the playlists: name → Jellyfin playlist id.</summary>
        public Dictionary<string, Guid> Playlists { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
