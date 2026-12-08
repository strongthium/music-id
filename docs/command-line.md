<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › The command line

# The command line

```
music-id [serve] [settings]
music-id status [settings]
music-id settings [settings] | refresh [settings]
music-id service install [settings] | service uninstall [--data <folder>] [--yes]
music-id about | update [--yes] | help
```

The command comes first; the [settings](settings.md) can follow any of them, in any order. `music-id help` lists them all.

## The commands

| | |
|---|---|
| `serve` | answers until it's stopped: Ctrl+C, or its service manager. The default, so `music-id` alone is `music-id serve`. It builds the data when there's something to build from, and keeps it up to date while it runs. See [The data](the-data.md) |
| `status` | asks the copy that's running for its status, and says it in words. See below |
| `settings` | the settings in use, from the data folder's `music-id.json`. With settings given, it saves them there first, without starting anything |
| `refresh` | refreshes the data now, whatever the day: asks the copy that's running to, or, with none running, downloads and builds whatever is newer itself, then stops |
| `service install` | sets music-id up as a service that starts with the machine, with the settings given saved in its `music-id.json`: systemd on Linux (as root), a Windows service (as an administrator). See [Installing and updating](installing.md) |
| `service uninstall` | stops the service and takes it and the program away, then asks before it deletes the data folder |
| `about` | who makes music-id, the data's licenses, and whether there's a newer version |
| `update` | installs the newer version, when there is one, after checking it against the release's checksums. It asks first, unless `--yes` is given |
| `help` | the commands and settings |

| Option | |
|---|---|
| `--yes`, `-y` | answers yes for `update`, and keeps the data for `service uninstall`, without asking |

## status

`status` reads where music-id listens and its key from the data folder's `music-id.json`, or from `--listen` and `--key`
when they're given, and asks `GET /v1/status`:

```
music-id 1.0.0.0 on http://127.0.0.1:7845
Ready: answering lookups and searches.
MusicBrainz: export 20261205-002220, 41,250,494 recordings, 5,986,825 releases
AcoustID: through 2026-12-05, 95,222,388 fingerprints
Built: 2026-12-07 03:12
Last refresh: 2026-12-07 09:40, worked: Replayed AcoustID through 2026-12-05 and patched the index in 9 seconds.

The data's licenses, which go with it:
  MusicBrainz                    CC0-1.0
  MusicBrainz tags and genres    CC-BY-NC-SA-3.0
  AcoustID                       CC-BY-SA-3.0
  AcoustID MusicBrainz mapping   CC0-1.0
```

(Made-up times.) While the first build runs it says **Not ready yet**, what it's doing and how far it has got, such as
`musicbrainz, 41.5% done`. **Refreshing now.** means a newer build is being made while the one in use answers, and
**Version 1.0.0.3 is out: music-id update installs it.** that there's a newer music-id.

The times are this computer's. A service's `music-id.json` can only be read as root or as an administrator: run
`status` that way, or give `--key`, when there's a key.

## settings

```
music-id settings
```

```
Data folder    C:\ProgramData\music-id
Settings file  C:\ProgramData\music-id\music-id.json
Downloads      D:\music-id-data
Listen         127.0.0.1:7845
API key        none
Refresh days   wed,sat (MusicBrainz; AcoustID daily)
Auto-update    off
```

With settings given, they're checked and saved first (`Saved in …`). A copy that's running takes them when it starts
again. The key is only ever shown as **set** or **none**.

## refresh

With a copy running on the same data folder, `refresh` asks it (`POST /v1/refresh`) and returns at once:

```
Asked the music-id running on http://127.0.0.1:7845 to refresh now. music-id status shows how it goes.
```

With none running, it does the refresh itself, with its log on the console, and stops when it's finished. It downloads a
newer MusicBrainz export only into the data folder's own downloads, never into a folder given with `--downloads`. When
nothing was newer it says what the data is (`The data is up to date: MusicBrainz export …, AcoustID through …`).

## publish

```
music-id publish <folder> [--base] [settings]
```

Writes the AcoustID data in music-id's own form into `<folder>/acoustid/`, for other copies to start from with
`--acoustid-from`: a base the first time, or with `--base`, then each day replayed since the last time. music-id has to
be stopped on that data folder, so the data stays still, and AcoustID's daily files for those days have to be in the
downloads. On the same drive as the data folder, the fingerprint archive isn't copied: each of its files is a hard link
to the data folder's, so it takes no room and no time. See [Publishing the AcoustID data](the-data.md#publishing-the-acoustid-data).

```
Published into D:\published: the base through 2026-12-05 (191.2 GB), and 3 days after it.
```

## What it returns

| Code | |
|---|---|
| `0` | it did what it was asked |
| `1` | it couldn't: the message says why |
| `2` | an option or a setting it couldn't take |
| `3` | `serve` under a service manager, stopping so that it's started again on the version it has just installed |
| `130` | `refresh`, stopped with Ctrl+C |

## As a service on Windows

The Windows service runs `music-id.exe serve --service --data "<folder>"`. `--service` is for Windows' service manager
only: it's how the program knows to answer it and write its log to the event log. Under systemd, `music-id serve` runs
as it is.

← [Installing and updating](installing.md) · [Contents](README.md) · [music-id.json](settings.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
