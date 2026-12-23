<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

# music-id

[![Build and release](https://github.com/strongthium/music-id/actions/workflows/release.yml/badge.svg?branch=deploy)](https://github.com/strongthium/music-id/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/strongthium/music-id?label=release)](https://github.com/strongthium/music-id/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

`music-id` is a song identification server of your own, for Linux and Windows: a self-hosted AcoustID and MusicBrainz
lookup. Music library servers and taggers send it a song's acoustic fingerprint, made by Chromaprint (`fpcalc`), or its
artist, title and album, and it answers with the MusicBrainz recordings it is and the releases each is on: the tags a
tagger writes. It answers from MusicBrainz's and AcoustID's own data, downloaded and built into files on your machine,
and keeps them up to date by itself, so nothing about your music leaves it.

It's one small program that sets itself up as a service with `service install`, and a downloader, `music-id-fetch`,
which fetches the data sets and checks every file.

**In short:** self-hosted AcoustID server and MusicBrainz lookup, Chromaprint fingerprint matching scored as AcoustID
scores it, every one of AcoustID's 95 million fingerprints, text search by artist, title and album, recordings and
releases by MBID with ISRCs, genres, labels, track and disc numbers, JSON over HTTP, an optional API key, refreshed
twice a week from MusicBrainz's exports, runs as a systemd or Windows service.

```
curl -d '{"fingerprint":"AQADtEmUaEkSRZEGAAAAAA…","duration":215}' http://127.0.0.1:7845/v1/lookup
```

```json
{
  "results": [
    {
      "score": 0.9731, "by": "fingerprint", "acoustid": "aaaaaaaa-0000-4000-8000-000000000001",
      "recording": { "mbid": "11111111-0000-4000-8000-000000005000", "title": "Song One", "length": 215000, "artists": [ { "name": "Ada Band", … } ], … },
      "releases": [ { "mbid": "22222222-0000-4000-8000-000000000100", "title": "First Album", "date": "1997-05-21", "track": { "position": 1, … }, … } ]
    }
  ],
  "licenses": { "musicbrainz": "CC0-1.0", "genres": "CC-BY-NC-SA-3.0", "acoustid": "CC-BY-SA-3.0" }
}
```

**[The manual](docs/README.md)** goes through every command, with what each part does and how to use it.

The examples are of made-up data.

## music-id, the server

An HTTP API, JSON in and out, and nothing else: no web pages, no window. It answers on `127.0.0.1:7845`, this computer
only, unless it's told otherwise.

```
music-id [serve]               answers until it's stopped (Ctrl+C, or its service). The default.
music-id status                the running copy's status, in words
music-id settings              the settings in use; given settings, it saves them
music-id refresh               refreshes the data now: asks the copy that's running, or does it and stops
music-id service install       a service that starts with the machine (systemd on Linux, a Windows service)
music-id service uninstall     takes it away again, and asks before deleting the data
music-id about | update        who makes it, the data's licenses, and its newer version, if there is one
music-id version               the version of this copy
```

`--update` and `--version` are the same as `update` and `version`. `update --yes` installs the newer version without
asking, for a script or a schedule.

It builds its data from the downloaded MusicBrainz and AcoustID files: from music-id-fetch's folder, given with
`--downloads`, or from the data folder's own. AcoustID's almost two decades of days it takes, unless told otherwise, as
one base already in music-id's own form, from Strongthium's published copy (about 198 GB, once), and each day after it
from AcoustID itself. A newer MusicBrainz export in that folder is built as soon as it's there, beside the data in use,
which it replaces once it's finished; a build that fails or is stopped leaves the data in use as it was. Until the
whole first build has finished, `GET /v1/status` answers with `"ready": false` and how far the build has got, and
fingerprint lookups answer `503` with the reason.

```json
{
  "version": "1.0.0.0",
  "ready": false,
  "data": { "refreshing": false, "build": { "stage": "waiting", "message": "The data hasn't been built yet, so there's nothing to answer from." } },
  "sources": [
    { "name": "MusicBrainz", "license": "CC0-1.0", "credit": "Music data from MusicBrainz (https://musicbrainz.org), made available by the MetaBrainz Foundation under CC0 1.0.", "url": "https://musicbrainz.org", "license_url": "https://creativecommons.org/publicdomain/zero/1.0/" },
    …
  ],
  "update": {}
}
```

Once the MusicBrainz data is built, a recording or a release can be asked for by its MBID, or by an MBID MusicBrainz has
merged into it: `GET /v1/recording/{mbid}` gives the recording and the releases it's on (10 by default, most likely
first: official, not a compilation, earliest; `?releases=n` for more or fewer), and `GET /v1/release/{mbid}` the release
with its whole track list (`media`, each with its `track_list`). `?genres=false` leaves genres out, and `?covers=false` the front-cover flags. Each answer's
`licenses` names the license of each part it holds.

Answers carry what a tagger writes: the recording's ISRCs; each artist's sort name; the release's language (ISO 639-3)
and script (ISO 15924); a disc's own title, when it has one; and the track's own MBID and artists, which can differ from
the recording's.

```json
{
  "recording": {
    "mbid": "11111111-0000-4000-8000-000000005000", "title": "Song One", "length": 215000,
    "artists": [ { "mbid": "aaaaaaaa-0000-4000-8000-000000000001", "name": "Ada Band", "join": "", "sort_name": "Ada Band" } ],
    "genres": [ { "name": "pop", "count": 5 }, { "name": "rock", "count": 3 } ],
    "isrcs": [ "GBAAA9700001", "USAAA0500001" ]
  },
  "releases": [
    {
      "mbid": "22222222-0000-4000-8000-000000000100", "title": "First Album",
      "artists": [ { "mbid": "aaaaaaaa-0000-4000-8000-000000000001", "name": "Ada Band", "join": "", "sort_name": "Ada Band" } ],
      "date": "1997-05-21", "country": "GB", "status": "official", "language": "eng", "script": "Latn",
      "group": { "mbid": "33333333-0000-4000-8000-000000000010", "type": "album", "first": "1997" },
      "label": "Made-Up Records", "catalog": "MU-001", "barcode": "0123456789012",
      "medium": { "position": 1, "count": 2, "format": "CD", "tracks": 2 },
      "track": {
        "position": 1, "number": "1", "title": "Song One", "length": 214000, "mbid": "77777777-0000-4000-8000-000000009001",
        "artists": [ { "mbid": "aaaaaaaa-0000-4000-8000-000000000001", "name": "Ada Band", "join": "", "sort_name": "Ada Band" } ]
      },
      "cover": {
        "front": true, "url": "https://coverartarchive.org/release/22222222-0000-4000-8000-000000000100/front",
        "thumbnails": {
          "250": "https://coverartarchive.org/release/22222222-0000-4000-8000-000000000100/front-250",
          "500": "https://coverartarchive.org/release/22222222-0000-4000-8000-000000000100/front-500",
          "1200": "https://coverartarchive.org/release/22222222-0000-4000-8000-000000000100/front-1200"
        }
      },
      "genres": [ { "name": "rock", "count": 12 } ]
    }
  ],
  "licenses": { "musicbrainz": "CC0-1.0", "genres": "CC-BY-NC-SA-3.0", "cover": "CC-BY-NC-SA-3.0" }
}
```

(Made-up data.) An MBID it doesn't have is `404`.

### Lookups and searches

`POST /v1/lookup` finds a song by its fingerprint, and `POST /v1/search` by its names. Both answer with the same
recording and release objects:

```json
{ "fingerprint": "AQADtEmUaEkSRZEGAAAAAA…", "duration": 215, "limit": 5 }
```

```json
{ "artist": "Ada Band", "title": "Song One", "album": "First Album", "duration": 215 }
```

```json
{
  "results": [
    {
      "score": 0.9731,
      "by": "fingerprint",
      "acoustid": "aaaaaaaa-0000-4000-8000-000000000001",
      "recording": { "mbid": "11111111-0000-4000-8000-000000005000", "title": "Song One", "length": 215000, "artists": [ … ], "genres": [ … ], "isrcs": [ … ] },
      "releases": [ { "mbid": "22222222-0000-4000-8000-000000000100", "title": "First Album", "medium": { … }, "track": { … }, … } ]
    }
  ],
  "licenses": { "musicbrainz": "CC0-1.0", "genres": "CC-BY-NC-SA-3.0", "acoustid": "CC-BY-SA-3.0" }
}
```

(Made-up data.)

| Field | In | |
|---|---|---|
| `fingerprint` | lookup | Chromaprint's compressed fingerprint, exactly as `fpcalc` prints it (its default algorithm, as AcoustID uses) |
| `fingerprint_raw` | lookup | instead of `fingerprint`: the fingerprint's values, as 32-bit integers |
| `artist`, `title`, `album` | search | any of them, but a title or an album |
| `duration` | both | the song's length in seconds; left out when it isn't known |
| `limit` | both | how many results, 1 to 25; 5 by default |
| `releases` | both | how many releases each recording lists, 0 to 100; 10 by default |
| `genres` | both | `false` leaves genres out (and their license) |
| `covers` | both | `false` leaves out whether each release has a front cover (and its license): only the cover's address is given |

- **A lookup** matches the fingerprint the way AcoustID does: the stored fingerprints sharing the most of its index
  terms, those whose song is within 7 seconds of `duration`, each scored from 0 to 1 and kept when it scores above 0.4.
  Each AcoustID found, best first, gives the MusicBrainz recordings it links to, the most often submitted first; every
  result names its AcoustID. A recording comes once, from its best AcoustID. An AcoustID with no recording in
  MusicBrainz (no link yet, or only disabled ones) still answers: its `acoustid` and score, with no `recording`, and
  the tags people sent with its fingerprints most often, unchecked, in `submitted`.
- **A search** compares names as a person would: case, accents, punctuation and "the" don't count, and what's in
  brackets or after a dash ("(Remastered 2011)", "- Radio Edit") may be there or not. Each recording found is scored
  on its title, artist, album and length, over what was asked; results score 0.6 or more, best first, then the most
  released. Recordings of the same title by the same artist (a song and its live versions, say) can score the same. The
  release that matches the album asked for comes first among a recording's releases. A search by album without a
  title answers with releases, each with its whole track list and no recording.
- `by` says which it was: `fingerprint` or `text`.
- A request that can't be answered is `400`, saying why. Searches answer as soon as the MusicBrainz data is built;
  lookups once AcoustID's is too, and `503` until then.

### Discs

A CD ripper can find a disc from the disc alone. `GET /v1/disc/{discid}` takes its MusicBrainz disc ID, and
`POST /v1/disc` its table of contents (the first and last track, the lead-out, and where each track starts, in
sectors), from which music-id makes the disc ID:

```json
{ "toc": [1, 2, 31200, 150, 16200] }
```

Both answer with the releases MusicBrainz ties the disc ID to, the most likely first, each with its whole track list
and, in `medium`, which of its discs this is. When MusicBrainz doesn't have the disc ID, a table of contents finds the
CD discs whose tracks are the same lengths, within 3 seconds each, as `by: "toc"` results. They answer once the
MusicBrainz data is built. See [Discs](docs/discs.md).

### Settings

They're in `music-id.json` in the data folder, under the same names as the switches; a switch wins over the file for
the run it's given to, and the first start writes the file.

| Switch | | Default |
|---|---|---|
| `--data <folder>` | the data folder, with `music-id.json` | `%ProgramData%\music-id` on Windows; on Linux `/var/lib/music-id` as root, `~/.local/share/music-id` otherwise |
| `--downloads <folder>` | the downloaded data sets, laid out as music-id-fetch lays them out, so its folder can be used; `default` goes back to the data folder's own | `downloads` in the data folder |
| `--acoustid-from <from>` | where the AcoustID data published with `music-id publish` comes from: an address or a folder; `none` replays AcoustID's own daily files from the downloads instead, and `default` goes back to Strongthium's | Strongthium's, `https://strongthium-music-id.s3.bhs.io.cloud.ovh.net/` |
| `--listen <address>` | where it answers: `127.0.0.1:7845`, `[::1]:7845`, `localhost:7845`, or `*:7845` for every address | `127.0.0.1:7845` |
| `--key <key>` | an API key, 16 characters or more; every request then sends it in the `X-Api-Key` header | none |
| `--refresh-days <days>` | when to look for MusicBrainz's new export: `wed,sat`, other days, `daily` or `never` (AcoustID: every day) | `wed,sat` |
| `--auto-update [on\|off]` | installs a new version by itself, rather than only reporting it in the status | off |

It won't answer other computers without a key: anything but a loopback address needs `--key`.
`music-id settings --downloads D:\music-id-data` saves a setting without starting the server.

### Refreshing and updates

The data is kept up to date while the server runs; every half hour it looks for something newer:

- **MusicBrainz:** a full export is made on Wednesdays and Saturdays. Once one of the refresh days (`--refresh-days`) has
  come, MusicBrainz is asked for its latest export, and a newer one is downloaded, checked against its `SHA256SUMS` and
  built. When it isn't out yet, it's asked again three hours later. It downloads only into the data folder's own
  downloads: a folder given with `--downloads` is music-id-fetch's to keep up to date, and is only read.
- **AcoustID:** the first time, it takes a base in music-id's own form, published by Strongthium with `music-id publish`
  (or by another copy, given with `--acoustid-from`), so that almost two decades of AcoustID's days don't have to be
  downloaded and replayed (see [Publishing the AcoustID data](docs/the-data.md#publishing-the-acoustid-data)). Each day
  after it is downloaded from AcoustID itself once AcoustID puts it out, the day after, and replayed as it arrives, and
  the index is patched with it: only what that day changed is looked at, so a day takes seconds, not the hour a whole
  index takes, and lookups answer exactly as from a whole index. Every two weeks or so the patch is rolled into the
  index, in about half a minute, in the background. A newer base published later isn't downloaded again: the days
  already bring the data further. With `--acoustid-from none`, it replays AcoustID's own daily files from the downloads
  folder instead, the same way.
- Each new build is made beside the data in use and switched to once it's finished. A download or build that fails
  leaves the data in use as it was, and `last_refresh` in `GET /v1/status` says what happened.

`music-id refresh`, or `POST /v1/refresh`, refreshes now, whatever the day. With a copy running, `music-id refresh`
asks it; with none, it refreshes itself and stops.

A minute after it starts, and then once a day, it looks for a newer music-id on GitHub and reports it in
`GET /v1/status` (`"update": { "available": "1.0.0.3" }`). With `--auto-update` it installs it too, after checking it
against the release's `SHA256SUMS`. As a service, it then stops, and the service manager starts the new version; run
by hand, it uses the new version from its next start.

### As a service

`sudo music-id service install` on Linux, or `music-id service install` from an administrator's prompt on Windows,
with any of the settings above, which it keeps in `music-id.json`:

- **Linux:** a systemd unit, [deploy/music-id.service](deploy/music-id.service), running as an account of its own,
  `music-id`, that can touch nothing but its data (`/var/lib/music-id`) and its program (`/opt/music-id`, linked from
  `/usr/local/bin/music-id`). `journalctl -u music-id` has its log.
- **Windows:** a service, "Strongthium music-id", running as its own virtual account (`NT SERVICE\music-id`), which can
  change nothing but its data (`%ProgramData%\music-id`, which other users can't read, since it can hold the key) and
  its program (`%ProgramFiles%\Strongthium\music-id`). Its log is in Event Viewer, under Windows Logs, Application.

A downloads folder of its own (`--downloads`) is one the service's account can read: install gives that account read
access to it on Windows; on Linux it can't be in a home folder, which systemd hides from services.

Its account can change its program so that it can update itself, which it does only with `--auto-update`, or when
`music-id update` is run. `service uninstall` takes the service and the program away, and keeps the data unless you
type `delete` when it asks.

## music-id-fetch

Downloads the MusicBrainz and AcoustID data sets into a folder, checks every file, and continues where it stopped.

- **What it downloads.** By default, what music-id uses: MusicBrainz's newest full export (`mbdump`, `mbdump-derived`
  and `mbdump-cover-art-archive`, about 8.5 GB) and AcoustID's daily files for the `fingerprint`, `track`,
  `track_fingerprint`, `track_mbid`, `meta` and `track_meta` tables, from 2011-08-19 to the latest day published
  (about 423 GB). About 431 GB and 33,500 files in all, in December 2026. Other MusicBrainz files and AcoustID tables
  can be chosen too. music-id needs AcoustID's own files only with `--acoustid-from none`, or to publish: otherwise
  `--acoustid none` leaves them out: music-id takes a base from Strongthium's published copy, and the days after it
  from AcoustID itself.
- **Checked file by file.** MusicBrainz files are checked against the export's `SHA256SUMS`. AcoustID files are checked
  against the size in AcoustID's own list, and by reading the whole gzip, whose CRC-32 and length have to match. A file
  is written as `name.part` and gets its own name only once it has passed, so a file under its own name has been
  checked. A file that fails is downloaded again.
- **Resumes.** A dropped connection continues from where it stopped (an HTTP `Range` request), and so does a stopped
  run, the next time it starts.
- **Catches up.** Run again later, it fetches only what's new: AcoustID's new days, and MusicBrainz's newest export,
  which replaces the older one once all its files are here and checked.
- **Polite.** Two downloads at a time from each server by default (one to four can be chosen), and it says plainly what
  it is: `music-id-fetch/<version> (+https://github.com/strongthium/music-id)`. Nothing about you is sent.
- **Checks the space first.** It works out what's left to download and won't start when the drive hasn't room for it.

On **Windows** it has a window: how many files are verified and how many are left, the size done, the speed and the time
left, the files being downloaded now, and every file checked, with any problem on the way. It downloads into
`D:\music-id-data` by default (or a folder in your own when there's no D: drive), and keeps Windows awake while it runs.

On **Linux** it writes a line for each file checked, with the running total:

```
$ music-id-fetch --data /srv/music-id-data
music-id-fetch 1.0.0.0, downloading into /srv/music-id-data
MusicBrainz export 20261205-002220: 3 files, 8.52 GB
AcoustID, 6 tables through 2026-12-05: 33,528 files, 423 GB
2026-12-06 18:02:11       1 of 33,531  33,530 left  9.00 KB of 431 GB  verified  acoustid/2011/2011-08/2011-08-19-track-update.jsonl.gz  (9.00 KB)
2026-12-06 18:02:11       2 of 33,531  33,529 left  12.5 KB of 431 GB  verified  acoustid/2011/2011-08/2011-08-19-track_mbid-update.jsonl.gz  (3.50 KB)
```

(Made-up sizes.) `music-id-fetch help` lists the options: `--data`, `--musicbrainz`, `--acoustid`, `--connections`,
`--recheck` to check every file again, `--list` to see what's left without downloading anything, and `--parts` for
what can be chosen. Ctrl+C, or stopping its service, keeps what it has.

### The folder

```
music-id-data/
  musicbrainz/20261205-002220/mbdump.tar.bz2, mbdump-derived.tar.bz2, mbdump-cover-art-archive.tar.bz2
  acoustid/2026/2026-12/2026-12-05-fingerprint-update.jsonl.gz, …, index.json
```

The files are kept exactly as published. Each AcoustID month keeps its `index.json`, AcoustID's list of that month's
files, so a later run reads only the newest months' lists from the server.

## The data and its licenses

music-id's MIT license covers its code only. The data it downloads comes from two open projects, under their own
licenses, which go with the data:

| Data | From | License |
|---|---|---|
| MusicBrainz core data (`mbdump`): artists, releases, recordings, labels | [MusicBrainz](https://musicbrainz.org), the MetaBrainz Foundation | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) |
| MusicBrainz tags and genres (`mbdump-derived`), the Cover Art Archive index (`mbdump-cover-art-archive`) and the other export files | [MusicBrainz](https://musicbrainz.org), the MetaBrainz Foundation | [CC BY-NC-SA 3.0 US](https://creativecommons.org/licenses/by-nc-sa/3.0/us/) |
| AcoustID fingerprints, AcoustIDs, and the other tables | [AcoustID](https://acoustid.org), by its contributors | [CC BY-SA 3.0 Unported](https://creativecommons.org/licenses/by-sa/3.0/) |
| AcoustID's MusicBrainz–AcoustID mapping (`track_mbid`) | [AcoustID](https://acoustid.org), by its contributors | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) |

The licenses are the ones each project gives: the `COPYING` file inside each MusicBrainz export file, MusicBrainz's
[data licenses](https://musicbrainz.org/doc/About/Data_License), and AcoustID's [license page](https://acoustid.org/license).
music-id-fetch keeps every file exactly as published, and shows these licenses in its window and in
`music-id-fetch about`.

CC BY-NC-SA data is for non-commercial use (MetaBrainz licenses it for commercial use), and CC BY-SA asks for credit
and that what's made from the data is shared under the same license. Using the data within its licenses is up to you.
music-id isn't made by, or connected with, the MetaBrainz Foundation or AcoustID.

AcoustID's days are replayed as they're downloaded, in order, into music-id's own tables: every fingerprint, track and
link AcoustID has published, with merges and disabled links, kept in about 14 bits a value instead of 32 and checked as
it's written. Every fingerprint is indexed for lookups, under its AcoustID, matched and scored as AcoustID does, whether
or not its AcoustID links to MusicBrainz yet. A replay that's stopped continues where it stopped. New days patch the
index rather than build it again.

What's in the files, and how they're laid out, is written down in [docs/data-notes.md](docs/data-notes.md).

## What's sent where

The songs and names music-id is asked about stay on your machine: it sends them nowhere, and keeps no record of them.
Its only requests are for the data, to MusicBrainz (`data.metabrainz.org`) on the refresh days, unless music-id-fetch
keeps its downloads, for its own newer version, to GitHub, once a day, and for the AcoustID base published at
`--acoustid-from` (Strongthium's bucket at OVHcloud, `strongthium-music-id.s3.bhs.io.cloud.ovh.net`, unless another
address, a folder or `none` is given), the first time, and to AcoustID (`data.acoustid.org`) for each new day.
music-id-fetch asks MusicBrainz and AcoustID for their files. Each says what it is in its `User-Agent`, and nothing
about you is sent. See [Your data, and what's sent where](docs/your-data.md).

## Needs

- music-id: x64 Linux or Windows, with the [ASP.NET Core Runtime 10](https://dotnet.microsoft.com/download/dotnet/10.0)
  or a later one, and on Linux OpenSSL 3. It needs the ASP.NET Core Runtime rather than the plain .NET one because its
  web server, Kestrel, comes with it: that way the program brings no packages of its own, and is 0.6 MB.
  Measured on an 8-core, 16-thread PC with 64 GB of memory, onto a hard disk: building the MusicBrainz data took
  3.0 minutes and 14.6 GB of memory at its peak, for 9 GB of data (twice that while a new export is built beside the one
  in use). Replaying all of AcoustID (5,588 days, 408 GB of files) took 2 hours 40 minutes, and indexing it 54 minutes
  and 38.5 GB of memory at its peak, for 198 GB of data. After that, a new AcoustID day patches the index in about 15
  seconds, and every two weeks or so the patch is rolled into it in about half a minute, with 6.5 GB written beside the
  index in use. All of that is besides the downloads,
  431 GB. Lookups take about 10 ms once the index they read is in memory;
  from a hard disk, the first ones wait for the disk. See [The data](docs/the-data.md#how-big-and-how-long).
- music-id-fetch.exe: Windows 10 or 11 on an x64 PC, with the
  [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) or a later one.
- music-id-fetch for Linux: x64 Linux with the [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) or a
  later one, and OpenSSL 3.

## Not tried on a real machine yet

These are tested only as far as can be done without changing the computer they run on, and with made-up servers in
place of MusicBrainz's and GitHub's:

- installing and taking away the service, on Linux and on Windows (the release workflow does start the Linux program on
  Fedora and read its status);
- updating from a release, and `--auto-update` restarting an installed service: there's no release yet;
- the server downloading MusicBrainz's next export by itself. The same code downloaded the real export in
  music-id-fetch.

Fingerprint lookups were checked against the whole of AcoustID's data: 54 songs fingerprinted with `fpcalc` from a music
library were all found, and every fingerprint they matched decodes to exactly the values in AcoustID's own files, and
scores the same.

## Building

With the .NET 10 SDK or a later one, `build.ps1` (or `build.cmd`) runs the tests and puts the programs in `public\`:
music-id and music-id-fetch, for Windows and for Linux. `dotnet test` runs the tests alone. They need no network: the
downloads in them come from a made-up server, and the server's tests talk to it on 127.0.0.1.

## Strongthium open-source tools

The other free, MIT-licensed tools from Strongthium Labs, each built by GitHub Actions from its source at [github.com/strongthium](https://github.com/strongthium):

<table>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/cd-keeper"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/cd.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/cd.svg" width="48" height="48" alt="Strongthium CD Keeper icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/cd-keeper"><b>Strongthium CD Keeper</b></a><br>
      <sub><b>CD ripper for Windows.</b> Audio CDs backed up to FLAC one after another, checked against CTDB and tagged from your own Music ID.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/emudhra-security-patch"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/certificate.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/certificate.svg" width="48" height="48" alt="Strongthium eMudhra Security Patch icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/emudhra-security-patch"><b>Strongthium eMudhra Security Patch</b></a><br>
      <sub><b>Certificate trust-store patch for Windows and Linux.</b> Finds eMudhra's G3B and G3C intermediate CAs, and the roots above them, and distrusts them.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/folder-size"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/treemap.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/treemap.svg" width="48" height="48" alt="Strongthium Folder Size icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/folder-size"><b>Strongthium Folder Size</b></a><br>
      <sub><b>Fast disk space analyzer for Windows.</b> Every folder added up, largest first, as a tree, a treemap, the largest files and the space by type.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/health-reminder"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/pill.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/pill.svg" width="48" height="48" alt="Strongthium Health Reminder icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/health-reminder"><b>Strongthium Health Reminder</b></a><br>
      <sub><b>Medication reminder, pill identifier and meal planner for Windows.</b> Insistent reminders of pills, meals and water, with a picture of the very pill to take.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/host-dossier"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/dossier.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/dossier.svg" width="48" height="48" alt="Strongthium Host Dossier icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/host-dossier"><b>Strongthium Host Dossier</b></a><br>
      <sub><b>Domain and IP lookup tool for Windows and Linux.</b> WHOIS, DNS, TLS, open ports and every mail record of a domain or an address, in one report.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/outbound-watch"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/outbound.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/outbound.svg" width="48" height="48" alt="Strongthium Outbound Watch icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/outbound-watch"><b>Strongthium Outbound Watch</b></a><br>
      <sub><b>Outbound connection monitor for Windows.</b> Where every program on your PC connects to, live and as history, and a warning when one goes somewhere new.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/paste-file"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/clipboard.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/clipboard.svg" width="48" height="48" alt="Strongthium Paste File icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/paste-file"><b>Strongthium Paste File</b></a><br>
      <sub><b>Paste clipboard content as files, for Windows.</b> A copied picture, Excel cells or text, pasted or dragged into a folder as a new file, ready to be named.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/raw-convert"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/camera.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/camera.svg" width="48" height="48" alt="Strongthium RAW Convert icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/raw-convert"><b>Strongthium RAW Convert</b></a><br>
      <sub><b>Batch CR2 to PNG and TIFF converter for Windows.</b> Folders of Canon RAW photos made lossless PNG or TIFF at full size, with the date, camera and GPS kept.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/video-dispatch"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/video.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/video.svg" width="48" height="48" alt="Strongthium Video Dispatch icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/video-dispatch"><b>Strongthium Video Dispatch</b></a><br>
      <sub><b>TikTok and YouTube uploader and video editor for Windows.</b> One video queued to TikTok, YouTube and Shorts, cut and trimmed with Windows' own tools.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/webdav-server"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/webdav.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/webdav.svg" width="48" height="48" alt="Strongthium WebDAV Server icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/webdav-server"><b>Strongthium WebDAV Server</b></a><br>
      <sub><b>Self-hosted WebDAV server for Linux and Windows.</b> Files by user or by path, Nextcloud-compatible, with bans and IP, ASN and country whitelists.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/which-windows"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/usb.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/usb.svg" width="48" height="48" alt="Strongthium Which Windows icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/which-windows"><b>Strongthium Which Windows</b></a><br>
      <sub><b>Windows installer USB and ISO version checker, for Windows.</b> Which Windows a setup USB drive or ISO installs: every edition, with its version, build and date.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://github.com/strongthium/word-link"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/link.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/link.svg" width="48" height="48" alt="Strongthium Word Link icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://github.com/strongthium/word-link"><b>Strongthium Word Link</b></a><br>
      <sub><b>Clue finder for word-association party games, for Windows.</b> The board by colour in, a one-word clue out: the word that links the most of yours and keeps clear of the rest.</sub>
    </td>
  </tr>
</table>

## More from Strongthium

Strongthium Labs also makes software for running your own servers and Windows PCs, for talking to your customers, for billing your hours, and for playing the music you own, at [strongthium.com](https://strongthium.com):

<table>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/linux-server-firewall"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/guard.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/guard.svg" width="48" height="48" alt="Strongthium Guard icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/linux-server-firewall"><b>Strongthium Guard</b></a><br>
      <sub><b>Linux server firewall.</b> Locks down your Linux servers, reads their logs and shuts out whoever attacks them, within seconds.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/self-hosted-mail-server"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/mail.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/mail.svg" width="48" height="48" alt="Strongthium Mail icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/self-hosted-mail-server"><b>Strongthium Mail</b></a><br>
      <sub><b>Self-hosted mail server for Linux and Windows.</b> Receives, checks and sends your mail, and tells you exactly why it refused what it refused.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/self-hosted-live-chat"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/chat.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/chat.svg" width="48" height="48" alt="Strongthium Chat icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/self-hosted-live-chat"><b>Strongthium Chat</b></a><br>
      <sub><b>Self-hosted live chat for Linux and Windows.</b> A chat on your websites and text messages in one inbox, answered from Windows or a browser.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/windows-ssh-client"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/remote.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/remote.svg" width="48" height="48" alt="Strongthium Remote icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/windows-ssh-client"><b>Strongthium Remote</b></a><br>
      <sub><b>Windows SSH client.</b> SSH terminal, file manager, editor, server task manager, database client and remote desktop in tabs, in one program.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/twilio-sms-desktop-app"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/sms.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/sms.svg" width="48" height="48" alt="Strongthium SMS icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/twilio-sms-desktop-app"><b>Strongthium SMS</b></a><br>
      <sub><b>Twilio text messages for Windows.</b> Sends and receives your own Twilio account's texts from Windows, and blocks senders by number or by country.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/time-tracking-invoicing-software"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/work.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/work.svg" width="48" height="48" alt="Strongthium Work icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/time-tracking-invoicing-software"><b>Strongthium Work</b></a><br>
      <sub><b>Time tracking and invoicing for Windows.</b> Logs the hours you work for each client, and turns them into invoices e-mailed as PDF, alone or with a team.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/windows-registry-editor"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/registry.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/registry.svg" width="48" height="48" alt="Strongthium Registry icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/windows-registry-editor"><b>Strongthium Registry</b></a><br>
      <sub><b>Windows registry editor.</b> Shows what each key and value means, finds any key in seconds, and backs up every change before it's made.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/cfml-server"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/dotcf.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/dotcf.svg" width="48" height="48" alt="Strongthium DotCF icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/cfml-server"><b>Strongthium DotCF</b></a><br>
      <sub><b>CFML server for Windows and Linux.</b> Runs applications written for Adobe ColdFusion and Lucee on .NET, web server and all, in one program.</sub>
    </td>
  </tr>
  <tr>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/self-hosted-music-server"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/music-server.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/music-server.svg" width="48" height="48" alt="Strongthium Music icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/self-hosted-music-server"><b>Strongthium Music</b></a><br>
      <sub><b>Self-hosted music server for Windows and Linux.</b> Streams the songs you own to any browser, with karaoke, radios, podcasts and a studio to make your own.</sub>
    </td>
    <td width="64" align="center" valign="top">
      <a href="https://strongthium.com/video-conferencing-dial-up-modem"><picture><source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/dark/convey.svg"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/icons/light/convey.svg" width="48" height="48" alt="Strongthium Convey icon"></picture></a>
    </td>
    <td valign="top">
      <a href="https://strongthium.com/video-conferencing-dial-up-modem"><b>Strongthium Convey</b></a><br>
      <sub><b>Video conferencing for Windows.</b> Video, sound and text chat between Windows PCs, over the Internet, a dial-up modem or a cable.</sub>
    </td>
  </tr>
</table>

## License

MIT, see [LICENSE](LICENSE). It uses nothing but .NET and ASP.NET Core (MIT); the tests use [xUnit.net](https://xunit.net) (Apache
2.0). The data it downloads has its own licenses: see [The data and its licenses](#the-data-and-its-licenses).
