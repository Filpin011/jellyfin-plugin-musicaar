using System.Collections.Generic;
using Jellyfin.Plugin.Musicaar.Api;

#pragma warning disable SA1402, SA1649 // the backup file's models stay together

namespace Jellyfin.Plugin.Musicaar.Library;

// Models of a Musicaar backup file (*.musicaar.json, format "musicaar/v1"): frontend/src/lib/db/backup.ts and db.ts.
// Unknown fields are ignored; tracks reuse the API's Item (same JSON shape).

/// <summary>A reference to a track ("source:id").</summary>
public sealed class TrackRef
{
    /// <summary>Gets or sets the source key.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the track id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets the key "source:id".</summary>
    /// <returns>The key.</returns>
    public string Key() => MusicaarIds.ProviderValue(Source, Id);
}

/// <summary>A playlist of the backup.</summary>
public sealed class BackupPlaylist
{
    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the description.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the tracks, in order.</summary>
    public List<TrackRef> Items { get; set; } = [];

    /// <summary>Gets or sets the creation time (ms since epoch).</summary>
    public double? CreatedAt { get; set; }

    /// <summary>Gets or sets the last change time (ms since epoch).</summary>
    public double? UpdatedAt { get; set; }
}

/// <summary>A song saved in the backup's library.</summary>
public sealed class BackupLibraryItem
{
    /// <summary>Gets or sets the key ("source:id").</summary>
    public string? Key { get; set; }

    /// <summary>Gets or sets the reference.</summary>
    public TrackRef? Ref { get; set; }

    /// <summary>Gets or sets the track metadata.</summary>
    public Item? Track { get; set; }

    /// <summary>Gets or sets when it was saved (ms since epoch).</summary>
    public double? AddedAt { get; set; }

    /// <summary>Gets or sets the title the user gave the song.</summary>
    public string? CustomTitle { get; set; }

    /// <summary>Gets or sets the artist the user gave the song.</summary>
    public string? CustomArtist { get; set; }
}

/// <summary>A Musicaar backup file.</summary>
public sealed class BackupFile
{
    /// <summary>Gets or sets the format ("musicaar/v1").</summary>
    public string? Format { get; set; }

    /// <summary>Gets or sets when it was exported (ISO 8601).</summary>
    public string? ExportedAt { get; set; }

    /// <summary>Gets or sets the playlists.</summary>
    public List<BackupPlaylist>? Playlists { get; set; }

    /// <summary>Gets or sets the saved songs.</summary>
    public List<BackupLibraryItem>? Library { get; set; }

    /// <summary>Gets or sets the metadata of playlist tracks that are not in the library.</summary>
    public List<Item>? Tracks { get; set; }
}
