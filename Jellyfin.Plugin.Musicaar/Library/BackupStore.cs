using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.Musicaar.Api;

namespace Jellyfin.Plugin.Musicaar.Library;

/// <summary>
/// The imported Musicaar backup (*.musicaar.json): Musicaar keeps playlists and saved songs in the browser,
/// so the admin uploads an export and the library sync reads it from the plugin's data folder.
/// </summary>
public class BackupStore
{
    /// <summary>The only backup format this plugin reads.</summary>
    public const string Format = "musicaar/v1";

    private const string FileName = "backup.musicaar.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<string> _dataFolder;
    private readonly object _lock = new();
    private BackupFile? _cached;
    private bool _loaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupStore"/> class in the plugin's data folder.
    /// </summary>
    public BackupStore()
        : this(() => Plugin.Instance?.DataFolderPath ?? throw new InvalidOperationException("The Musicaar plugin is not loaded"))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupStore"/> class in a given folder (tests).
    /// </summary>
    /// <param name="dataFolder">Returns the folder the backup is kept in.</param>
    internal BackupStore(Func<string> dataFolder)
    {
        _dataFolder = dataFolder;
    }

    /// <summary>Gets the folder the plugin keeps its data in (created on demand).</summary>
    public string DataFolder
    {
        get
        {
            var dir = _dataFolder();
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// Parses a backup file, keeping only well-formed playlists, tracks and saved songs.
    /// </summary>
    /// <param name="json">The file's text.</param>
    /// <returns>The backup.</returns>
    /// <exception cref="FormatException">When it is not a Musicaar backup.</exception>
    public static BackupFile Parse(string json)
    {
        BackupFile? data;
        try
        {
            data = JsonSerializer.Deserialize<BackupFile>(json, Json);
        }
        catch (JsonException e)
        {
            throw new FormatException("The file is not valid JSON.", e);
        }

        if (data is null || !string.Equals(data.Format, Format, StringComparison.Ordinal))
        {
            throw new FormatException("This is not a Musicaar export file (format \"" + Format + "\").");
        }

        if (data.Playlists is null || data.Library is null)
        {
            throw new FormatException("The export file is malformed.");
        }

        var library = new List<BackupLibraryItem>();
        foreach (var l in data.Library)
        {
            var track = l?.Track;
            if (l is null || track is null)
            {
                continue;
            }

            track.Source = string.IsNullOrEmpty(track.Source) ? l.Ref?.Source : track.Source;
            track.Id = string.IsNullOrEmpty(track.Id) ? l.Ref?.Id ?? string.Empty : track.Id;
            if (string.IsNullOrEmpty(track.Source) || string.IsNullOrEmpty(track.Id))
            {
                continue;
            }

            l.Ref = new TrackRef { Source = track.Source, Id = track.Id };
            l.Key = l.Ref.Key();
            library.Add(l);
        }

        data.Library = library;
        data.Tracks = (data.Tracks ?? []).Where(t => t is not null && !string.IsNullOrEmpty(t.Source) && !string.IsNullOrEmpty(t.Id)).ToList();
        data.Playlists = data.Playlists
            .Where(p => p is not null && !string.IsNullOrEmpty(p.Id))
            .Select(p =>
            {
                p.Name = string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name.Trim();
                p.Items = (p.Items ?? []).Where(r => r is not null && !string.IsNullOrEmpty(r.Source) && !string.IsNullOrEmpty(r.Id)).ToList();
                return p;
            })
            .ToList();
        return data;
    }

    /// <summary>
    /// The metadata of every track the backup knows (saved songs win over the playlist-only cache), by "source:id".
    /// </summary>
    /// <param name="backup">The backup.</param>
    /// <returns>The tracks.</returns>
    public static Dictionary<string, Item> TrackIndex(BackupFile backup)
    {
        var index = new Dictionary<string, Item>(StringComparer.Ordinal);
        foreach (var t in backup.Tracks ?? [])
        {
            index[MusicaarIds.ProviderValue(t.Source!, t.Id)] = t;
        }

        foreach (var t in LibraryTracks(backup))
        {
            index[MusicaarIds.ProviderValue(t.Source!, t.Id)] = t;
        }

        return index;
    }

    /// <summary>The saved songs, with the title/artist the user edited applied.</summary>
    /// <param name="backup">The backup.</param>
    /// <returns>The tracks, in the backup's order.</returns>
    public static List<Item> LibraryTracks(BackupFile backup)
    {
        var list = new List<Item>();
        foreach (var l in backup.Library ?? [])
        {
            var t = l.Track!;
            if (!string.IsNullOrWhiteSpace(l.CustomTitle))
            {
                t.Title = l.CustomTitle.Trim();
            }

            if (!string.IsNullOrWhiteSpace(l.CustomArtist))
            {
                t.Artists = [new Ref { Name = l.CustomArtist.Trim() }];
            }

            list.Add(t);
        }

        return list;
    }

    /// <summary>Parses and stores a backup, replacing the previous one.</summary>
    /// <param name="json">The file's text.</param>
    /// <returns>The stored backup.</returns>
    /// <exception cref="FormatException">When it is not a Musicaar backup.</exception>
    public BackupFile Import(string json)
    {
        var data = Parse(json);
        lock (_lock)
        {
            var path = Path.Combine(DataFolder, FileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, Json));
            File.Move(tmp, path, overwrite: true);
            _cached = data;
            _loaded = true;
        }

        return data;
    }

    /// <summary>Gets the stored backup.</summary>
    /// <returns>The backup, or null when none was imported (or it no longer parses).</returns>
    public BackupFile? Load()
    {
        lock (_lock)
        {
            if (_loaded)
            {
                return _cached;
            }

            var path = Path.Combine(DataFolder, FileName);
            try
            {
                _cached = File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
            }
            catch (FormatException)
            {
                _cached = null;
            }

            _loaded = true;
            return _cached;
        }
    }

    /// <summary>Deletes the stored backup.</summary>
    /// <returns>Whether there was one.</returns>
    public bool Delete()
    {
        lock (_lock)
        {
            var path = Path.Combine(DataFolder, FileName);
            var existed = File.Exists(path);
            if (existed)
            {
                File.Delete(path);
            }

            _cached = null;
            _loaded = true;
            return existed;
        }
    }
}
