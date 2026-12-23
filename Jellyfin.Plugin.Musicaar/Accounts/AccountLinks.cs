using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.Musicaar.Api;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable SA1402, SA1649 // the store and its small models stay together

namespace Jellyfin.Plugin.Musicaar.Accounts;

/// <summary>How the last playlist sync of a linked user went.</summary>
public sealed class AccountSyncStatus
{
    /// <summary>Gets or sets when it ended.</summary>
    public DateTimeOffset Time { get; set; }

    /// <summary>Gets or sets the number of playlists sent to Musicaar (written or deleted).</summary>
    public int Pushed { get; set; }

    /// <summary>Gets or sets the number of playlists applied to Jellyfin (created, changed or deleted).</summary>
    public int Pulled { get; set; }

    /// <summary>Gets or sets why it failed or was incomplete, if it did.</summary>
    public string? Error { get; set; }
}

/// <summary>A Jellyfin playlist synced with a Musicaar playlist, as both were at the last sync.</summary>
public sealed class PlaylistLink
{
    /// <summary>Gets or sets the Jellyfin playlist id.</summary>
    public Guid JellyfinId { get; set; }

    /// <summary>Gets or sets the name at the last sync.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the Musicaar tracks ("source:id") the Jellyfin playlist had after the last sync, in order.</summary>
    public List<string> Keys { get; set; } = [];

    /// <summary>
    /// Gets or sets the tracks of the Musicaar playlist at the last sync, in order: the ones missing from <see cref="Keys"/>
    /// could not be brought into Jellyfin, and are kept in Musicaar when Jellyfin pushes a change.
    /// </summary>
    public List<string> RemoteKeys { get; set; } = [];

    /// <summary>Gets or sets the creation time of the Musicaar playlist (epoch ms).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Gets or sets the updatedAt of the Musicaar playlist at the last sync (epoch ms).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Gets or sets when the pair was last synced (epoch ms).</summary>
    public long SyncedAt { get; set; }
}

/// <summary>A Jellyfin user linked to a Musicaar account.</summary>
public sealed class AccountLink
{
    /// <summary>Gets or sets the Jellyfin user id.</summary>
    public Guid JellyfinUserId { get; set; }

    /// <summary>Gets or sets the Musicaar username.</summary>
    public string MusicaarUsername { get; set; } = string.Empty;

    /// <summary>Gets or sets the token of the account (a secret: never returned, never logged).</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>Gets or sets the account's playlist cursor seen at the last sync.</summary>
    public long LastRevision { get; set; }

    /// <summary>Gets or sets the synced playlists: Musicaar playlist id → link.</summary>
    public Dictionary<string, PlaylistLink> Playlists { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the full Musicaar tracks of the synced playlists ("source:id" → track), to push them back as they came.</summary>
    public Dictionary<string, Item> Tracks { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets how the last sync went.</summary>
    public AccountSyncStatus? LastSync { get; set; }
}

/// <summary>
/// The links between Jellyfin users and Musicaar accounts, kept in "accounts.json" in the plugin's data folder
/// (with the tokens: the file is the plugin's own, never served).
/// </summary>
public class AccountLinks
{
    private const string FileName = "accounts.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private readonly Func<string> _dataFolder;
    private readonly ILogger<AccountLinks> _logger;
    private readonly object _lock = new();
    private Dictionary<Guid, AccountLink>? _links;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccountLinks"/> class in the plugin's data folder.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public AccountLinks(ILogger<AccountLinks> logger)
        : this(() => Plugin.Instance?.DataFolderPath ?? throw new InvalidOperationException("The Musicaar plugin is not loaded"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AccountLinks"/> class in a given folder (tests).
    /// </summary>
    /// <param name="dataFolder">Returns the folder the links are kept in.</param>
    /// <param name="logger">The logger, if any.</param>
    internal AccountLinks(Func<string> dataFolder, ILogger<AccountLinks>? logger = null)
    {
        _dataFolder = dataFolder;
        _logger = logger ?? NullLogger<AccountLinks>.Instance;
    }

    /// <summary>Gets a copy of every link.</summary>
    /// <returns>The links (copies: changing them changes nothing).</returns>
    public IReadOnlyList<AccountLink> All()
    {
        lock (_lock)
        {
            return Load().Values.Select(Clone).ToList();
        }
    }

    /// <summary>Gets a copy of the link of a user.</summary>
    /// <param name="jellyfinUserId">The Jellyfin user id.</param>
    /// <returns>The link, or null.</returns>
    public AccountLink? Get(Guid jellyfinUserId)
    {
        lock (_lock)
        {
            return Load().TryGetValue(jellyfinUserId, out var link) ? Clone(link) : null;
        }
    }

    /// <summary>Stores a link (replacing the user's previous one).</summary>
    /// <param name="link">The link.</param>
    public void Set(AccountLink link)
    {
        lock (_lock)
        {
            Load()[link.JellyfinUserId] = Clone(link);
            Save();
        }
    }

    /// <summary>
    /// Stores the outcome of a sync, unless the link was removed or replaced (another token) in the meantime.
    /// </summary>
    /// <param name="link">The link as the sync left it.</param>
    /// <returns>Whether it was stored.</returns>
    public bool Commit(AccountLink link)
    {
        lock (_lock)
        {
            var links = Load();
            if (!links.TryGetValue(link.JellyfinUserId, out var current) || !string.Equals(current.Token, link.Token, StringComparison.Ordinal))
            {
                return false;
            }

            links[link.JellyfinUserId] = Clone(link);
            Save();
            return true;
        }
    }

    /// <summary>Forgets the link of a user.</summary>
    /// <param name="jellyfinUserId">The Jellyfin user id.</param>
    /// <returns>The removed link, or null.</returns>
    public AccountLink? Remove(Guid jellyfinUserId)
    {
        lock (_lock)
        {
            var links = Load();
            if (!links.Remove(jellyfinUserId, out var link))
            {
                return null;
            }

            Save();
            return link;
        }
    }

    private static AccountLink Clone(AccountLink link)
        => JsonSerializer.Deserialize<AccountLink>(JsonSerializer.SerializeToUtf8Bytes(link, Json), Json)!;

    private string FilePath()
    {
        var dir = _dataFolder();
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, FileName);
    }

    private Dictionary<Guid, AccountLink> Load()
    {
        if (_links is not null)
        {
            return _links;
        }

        var path = FilePath();
        var links = new Dictionary<Guid, AccountLink>();
        if (File.Exists(path))
        {
            try
            {
                var file = JsonSerializer.Deserialize<LinksFile>(File.ReadAllBytes(path), Json);
                foreach (var link in file?.Links ?? [])
                {
                    if (link.JellyfinUserId != Guid.Empty && link.Token.Length > 0)
                    {
                        link.Playlists = new Dictionary<string, PlaylistLink>(link.Playlists ?? [], StringComparer.Ordinal);
                        link.Tracks = new Dictionary<string, Item>(link.Tracks ?? [], StringComparer.Ordinal);
                        links[link.JellyfinUserId] = link;
                    }
                }
            }
            catch (Exception e) when (e is JsonException or IOException)
            {
                _logger.LogError(e, "Could not read the Musicaar account links");
            }
        }

        _links = links;
        return links;
    }

    private void Save()
    {
        var path = FilePath();
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new LinksFile { Links = _links!.Values.ToList() }, Json));
        File.Move(tmp, path, overwrite: true);
    }

    private sealed class LinksFile
    {
        public List<AccountLink> Links { get; set; } = [];
    }
}
