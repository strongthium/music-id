<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › music-id-fetch

# music-id-fetch

music-id-fetch downloads the MusicBrainz and AcoustID data sets music-id builds from, checks every file, and continues
where it stopped. Point music-id at its folder with [`--downloads`](settings.md). It's a window on Windows, and a
command that writes a line for each file on Linux.

![music-id-fetch, ready to download](music-id-fetch.png)

## What it downloads

By default, what music-id uses:

| | |
|---|---|
| **MusicBrainz** | the newest full export: `mbdump` (the core data), `mbdump-derived` (tags and genres) and `mbdump-cover-art-archive` (which releases have cover art), about 8.5 GB |
| **AcoustID** | one file a day for each of the `fingerprint`, `track`, `track_fingerprint`, `track_mbid`, `meta` and `track_meta` tables, from 2011-08-19 to the latest day AcoustID has published, about 423 GB |

About 431 GB and 33,500 files in all, in December 2026, growing by about 2 GB a month. Other MusicBrainz files and
AcoustID tables can be chosen too; music-id doesn't use them.

- **Checked file by file.** MusicBrainz files are checked against the export's `SHA256SUMS`. AcoustID files are checked
  against the size in AcoustID's own list, and by reading the whole gzip, whose CRC-32 and length have to match. A file
  is written as `name.part` and gets its own name only once it has passed, so a file under its own name has been
  checked. A file that fails is downloaded again.
- **Resumes.** A dropped connection continues from where it stopped, and so does a stopped run, the next time it starts.
- **Catches up.** Run again later, it fetches only what's new: AcoustID's new days, and MusicBrainz's newest export, which
  replaces the older one once all its files are here and checked.
- **Polite.** Two downloads at a time from each server by default, one to four if you choose, and it says plainly what
  it is: `music-id-fetch/<version> (+https://github.com/strongthium/music-id)`.

## The window

It needs the .NET 10 Desktop Runtime or a later one, on Windows 10 or 11.

| | |
|---|---|
| **Start** | reads the lists of files from MusicBrainz and AcoustID, then downloads what isn't here yet. While it runs it's **Stop**, which keeps what's half downloaded |
| The heading | where it's at: **Ready to download**, **Reading the lists of files…**, **Downloading: 1,204 of 33,531 files verified**, **All 33,531 files are here and verified**, or why it stopped |
| **files verified**, **files left** | how many files are here and checked, and how many are still to come |
| **verified** | the size of the files here and checked, out of the whole |
| **speed** | how fast it's downloading, and, once it can tell, about how long is left |
| **Now** | the files being downloaded now, each with how far along it is |
| **Verified** | each file checked in this run, the latest first, with how many are done; a problem on the way is listed here too, with a warning sign |

Under **Where and what**:

| | |
|---|---|
| **Data folder** | where it downloads: `D:\music-id-data` when there's a D: drive, or a folder in your own otherwise. **Change…** picks another, **Open** opens it. Below it, the free space on that drive |
| **MusicBrainz files**, **AcoustID tables** | what to download, each with what it is, its size and its license. The ones checked at first are what music-id uses |
| **downloads at once from each server** | 1 to 4. Two is polite: these are free services run on donations |
| **Check every file downloaded before again** | at the next Start, reads every file that's here and checks it again, which takes a while |
| **The data and its licenses** | the licenses the files come with. See [The data and its licenses](licenses.md) |

Windows doesn't go to sleep while it downloads. Its settings, the folder and what to download, are kept in
`%LocalAppData%\Strongthium\music-id-fetch\settings.json`.

**About**, at the bottom left, has its version, checks for a newer one and installs it, and lists what else
Strongthium makes.

## On Linux

It needs the .NET 10 Runtime or a later one, and OpenSSL 3.

```
$ music-id-fetch --data /srv/music-id-data
music-id-fetch 1.0.0.0, data folder /srv/music-id-data
MusicBrainz export 20261205-002220: 3 files, 8.52 GB
AcoustID, 6 tables through 2026-12-05: 33,528 files, 423 GB
2026-12-06 18:02:11       1 of 33,531  33,530 left  9.00 KB of 431 GB  verified  acoustid/2011/2011-08/2011-08-19-track-update.jsonl.gz  (9.00 KB)
2026-12-06 18:02:11       2 of 33,531  33,529 left  12.5 KB of 431 GB  verified  acoustid/2011/2011-08/2011-08-19-track_mbid-update.jsonl.gz  (3.50 KB)
```

(Made-up sizes.) Ctrl+C, or stopping its service, keeps what it has: run it again to continue.

| Option | |
|---|---|
| `--data <folder>` | where to download; `~/music-id-data` by default |
| `--musicbrainz <list>` | the MusicBrainz files, separated by commas, or `none` |
| `--acoustid <list>` | the AcoustID tables, separated by commas, or `none` |
| `--connections <n>` | downloads at once from each server, 1 to 4; 2 by default |
| `--recheck` | checks every file downloaded before again (it reads all of them) |
| `--list` | says what there is to download, how much, and the free space there, and downloads nothing |
| `--parts` | the MusicBrainz files and AcoustID tables there are to choose from, with what music-id uses marked |
| `about`, `update [--yes]` | who makes it, the data's licenses, and its newer version, as for [music-id](command-line.md) |

It returns `0` when every file is here and checked, `1` when some couldn't be downloaded (run it again later), `2` for
an option it couldn't take, and `130` when it was stopped.

## The folder

```
music-id-data/
  musicbrainz/20261205-002220/mbdump.tar.bz2, mbdump-derived.tar.bz2, mbdump-cover-art-archive.tar.bz2
  acoustid/2026/2026-12/2026-12-05-fingerprint-update.jsonl.gz, …, index.json
```

The files are kept exactly as published. Each AcoustID month keeps its `index.json`, AcoustID's list of that month's
files, so a later run reads only the newest months' lists from the server.

← [Recordings and releases](recordings-and-releases.md) · [Contents](README.md) · [The data and its licenses](licenses.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
