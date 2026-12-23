# Musicaar for Jellyfin

A Jellyfin plugin that brings the music of a Musicaar server into Jellyfin, natively: search it, play it and download it from any Jellyfin music app (Jellify, Finamp, Symfonium, the web client) as if it were your own library.

## Features

- **Search finds Musicaar music**: searching your music library also brings in matching songs, albums and artists from Musicaar. They become regular library items: play them, favorite them, add them to playlists, download them.
- **Artist pages fill themselves**: opening an artist in any app brings in their albums, singles and top songs.
- **Charts and recommendations everywhere**: the Musicaar home and the charts of your country arrive as playlists (and new releases as albums), refreshed with every sync.
- **Music-library sync**: the albums and playlists you choose (and your Musicaar playlists and saved songs, from a backup) are kept in a regular Jellyfin Music library, with artists, albums, track numbers and covers.
- **Plays and downloads everywhere**: Jellyfin relays the audio from Musicaar (with seeking), as AAC that phones play and keep without transcoding. Your apps never reach Musicaar directly.
- **Per-user Musicaar accounts**: link each Jellyfin user to their Musicaar account and their playlists sync both ways (create, rename, edit, delete in either app).
- **Synced lyrics** from Musicaar, saved with each song: every app shows them right away.
- **Musicaar channel**: home, charts and saved searches, for clients that show channels (the web client).
- **Respects Musicaar's plugins**: features they turn off (charts, lyrics, downloads) stay off in Jellyfin.

## Install on your Jellyfin server

**From a repository (recommended, gets updates)**

1. Dashboard → Plugins → Repositories → **+**, name `Musicaar`, URL `https://raw.githubusercontent.com/Filpin011/jellyfin-plugin-musicaar/main/manifest.json`.
2. Dashboard → Plugins → Catalog → **Musicaar** → Install.
3. Restart Jellyfin.

**Manually**

1. Download `musicaar_<version>.zip` and unzip it into a `Musicaar_<version>` folder inside Jellyfin's plugins folder:
   - Linux: `/var/lib/jellyfin/plugins/`
   - Docker: `/config/plugins/`
   - Windows: `%ProgramData%\Jellyfin\Server\plugins\`
2. Restart Jellyfin.

## Configure

Dashboard → Plugins → **Musicaar**:

| Setting | |
|---|---|
| Musicaar server URL | How the Jellyfin server reaches Musicaar, e.g. `http://192.168.1.10:8010`. **Test connection** checks it. |
| Stream quality | A Musicaar quality key: `low`, `high`, `max` (Musicaar plugins may add more). Empty = Musicaar's default. |
| Prefer AAC | Ask Musicaar for AAC (m4a): Jellify and Finamp play and download it as is. On by default. |
| Charts country | Two-letter code, or `ZZ` for global charts. |
| Saved searches | One per line; each becomes a folder in the channel. |
| Music library | Turn the sync on, pick a folder used only for Musicaar, list albums/playlists (Musicaar ids or YouTube Music URLs). |
| Find Musicaar music when searching | Searches also bring in Musicaar music (into the library folder). Music found this way and never played, favorited or added to a playlist is removed after the days you set. |
| Bring in an artist's music when the artist is opened | Albums, singles and top songs of an opened artist (same folder and retention as search). |
| Bring in charts and recommendations | Each library sync adds the Musicaar home and the charts as playlists and albums. |
| Playlists belong to | The Jellyfin user who owns the sync's playlists (charts, mixes, synced playlists). They are private to that user; songs and albums stay in the library for everyone. Default: the first administrator. |
| Save lyrics with the songs | Writes each song's lyrics (`.lrc`, or `.txt` when not synced) next to it. |
| Musicaar backup | Import a backup, tick the playlists (and saved songs) to keep, or remove it. |
| Musicaar accounts | Link a Jellyfin user to a Musicaar account (sign in, or create one), unlink it, **Sync playlists now**, and see each user's last sync. |

**Save and sync now** runs the library sync right away; otherwise it runs as a scheduled task.

## How playback works

Jellyfin asks Musicaar for the stream and relays it to the client, forwarding `Range` requests so seeking works. Clients only talk to Jellyfin: Musicaar can stay on your LAN, unexposed.

## Music apps (Jellify, Finamp, Symfonium)

Music apps show Jellyfin **Music** libraries, not channels. So the plugin writes one `.strm` file per song (sorted by artist and album, with covers) into the library folder: **add that folder to the Music library you use in your app**. Search, playback, favorites, playlists and downloads then work as with local music.

Downloads: Jellify and Finamp download through Jellyfin like any song; Jellyfin serves the audio from Musicaar, not the `.strm` file.

Lyrics are saved next to each song when Musicaar has them, so they show at once in every app (songs without lyrics are asked again after a few days). They are fetched one song at a time with a short pause, so the first sync of a large library takes a while (about 15-20 minutes for 1000 songs) but never floods the network; if Musicaar stops answering, the next sync goes on with the songs left.

Playlists are not written as files (a playlist file in a library is visible to all its users): after each sync they become private Jellyfin playlists of the user chosen in the settings.

## Musicaar backup

In Musicaar, Settings → Backup → export. In the plugin page, **Import backup** and choose the file: its playlists appear as checkboxes, plus **Saved songs** for your Musicaar library. Re-import to update.

## Accounts and playlists

Each Jellyfin user can be linked to their own Musicaar account (the plugin keeps only a sign-in token, on the server). The *Sync Musicaar playlists* task (every 15 minutes, or **Sync playlists now**) then keeps that user's Jellyfin playlists and their Musicaar playlists the same: a playlist made, renamed, edited or deleted in one app follows in the other. When both changed, the latest change wins.

- Songs a Musicaar playlist needs are brought into the library folder (which must be set and in a Music library), and stay while a playlist uses them.
- Local files in a Jellyfin playlist stay in Jellyfin only, after the Musicaar song they followed.
- Unlinking keeps the playlists on both sides; they just stop syncing. Users who are not linked are never touched.

## Requirements

- Jellyfin **12.0** or newer.
- A running Musicaar server that the **Jellyfin server** can reach at the configured URL.

## Build from source

Requires the .NET 10 SDK.

```sh
dotnet build Jellyfin.Plugin.Musicaar.slnx
dotnet test Jellyfin.Plugin.Musicaar.slnx
```

Package a release (zip + repository `manifest.json` in `artifacts/`):

```powershell
./scripts/package.ps1 -SourceBaseUrl <where the zip will be downloadable from>
```

Upload the zip there and serve `artifacts/manifest.json` at the repository manifest URL.

## Credits

Inspired by [FaserF/youtube-jellyfin](https://github.com/FaserF/youtube-jellyfin) (MIT). Built from [jellyfin-plugin-template](https://github.com/jellyfin/jellyfin-plugin-template).

## License

[MIT](LICENSE)
