<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › The command line

# The command line

```
music-id [serve] [settings]
music-id status [settings]
music-id settings [settings] | refresh [settings]
music-id publish <folder> [--upload] [--upload-settings <file>] [settings]
music-id upload <folder> [--upload-settings <file>] [settings] | upload --write-upload-settings [<file>]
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
| `publish` | writes the AcoustID data in music-id's own form, for other copies to start from. See below |
| `upload` | sends what `publish` wrote to an S3-compatible bucket. See below |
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
AcoustID from  https://strongthium-music-id.s3.bhs.io.cloud.ovh.net/ (Strongthium's, the default)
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
music-id publish <folder> [--upload] [--upload-settings <file>] [settings]
```

Writes a base of the AcoustID data in music-id's own form into `<folder>/acoustid/`, as of the last day replayed, for
other copies to start from with `--acoustid-from`; they take each day after it from AcoustID itself. When the base there
is already as of that day, nothing is written. A newer base replaces the older one: once the manifest names it, the
older base's folder is deleted. music-id has to be stopped on that data folder, so the data stays still. On the same
drive as the data folder, the fingerprint archive isn't copied: each of its files is a hard link to the data folder's,
so it takes no room and no time, and deleting an older base deletes only those links. See
[Publishing the AcoustID data](the-data.md#publishing-the-acoustid-data).

```
Published into D:\published: the base through 2026-12-05 (197.8 GB).
```

With `--upload`, it then does what `upload` does with the same folder, so a schedule needs only the one line.

## upload

```
music-id upload <folder> [--upload-settings <file>] [settings]
music-id upload --write-upload-settings [<file>]
```

Sends the files `publish` wrote in `<folder>` to an S3-compatible bucket, such as OVHcloud's Object Storage, where other
copies take them from with `--acoustid-from <the bucket's address>`. Each file goes up readable by anyone
(`public-read`), since that's how a file is made public where a bucket has no policies of its own. The manifest goes up
last, so it never names a file that isn't there yet. A file the bucket has already, the same size and SHA-256, isn't
sent again. Files over 64 MB go up in parts, four at a time; a part that fails is tried again, and an upload that can't
finish is called off, so no half-sent parts are left in the bucket.

A newer base is in a folder of its own, so it goes up whole, and then replaces the older one. Once everything is up,
each file is read back as anyone reads it, without the keys: the manifest whole, the rest by their size. Only when every
one is there for anyone are the other files below `acoustid/` deleted, so the bucket holds just what the manifest
names. If a file can't be read back, nothing is deleted, and the next `upload` checks again. A copy that was still
downloading the older base when it went takes the newer one instead.

The bucket's address and keys are never in `music-id.json` or given on the command line. They're in a file of their
own: `upload.json` in the data folder, or the file `--upload-settings` names. `--write-upload-settings` writes an empty
one to fill in (readable by its owner only, on Linux), and never writes over one that's there:

```json
{
  "to": "https://my-bucket.s3.bhs.io.cloud.ovh.net/",
  "region": "",
  "access-key": "",
  "secret-key": ""
}
```

| Name | |
|---|---|
| `to` | the bucket's `https://` address. Files go below it as `acoustid/…`, and it's the address copies are given with `--acoustid-from` |
| `region` | the region the requests are signed for. Left empty, it's the part of the address after `s3.`: `bhs` above |
| `access-key`, `secret-key` | the S3 keys of a user that can write to the bucket. On OVHcloud: Object Storage, Users, a user with the Object Storage Operator role |

Nothing has to be typed while it runs, so it can run on a schedule, such as every couple of months:
`music-id publish D:\published --upload`. Keep the file where only that account can read it.

```
Uploading acoustid/base-2027-02-01/state/tracks.bin.br (1.41 GB)…
1.4 of 201.3 GB sent, 28.6 MB/s
Uploaded 78 files (201.3 GB); 1 were there already.
Checking that anyone can read all 79 files…
Deleting 77 files the manifest no longer names, such as acoustid/base-2026-12-05/archive/fp-00001.dat…
Deleted 77 files.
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
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
