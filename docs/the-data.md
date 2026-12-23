<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › The data

# The data

music-id answers from two open data sets, built into files of its own on your computer:

| | |
|---|---|
| **MusicBrainz** | recordings, releases, tracks, artists, labels, ISRCs, genres: what a tagger writes. From MusicBrainz's full export, made twice a week, about 8.5 GB downloaded |
| **AcoustID** | about 95 million acoustic fingerprints, the AcoustIDs they belong to, and which MusicBrainz recordings each AcoustID is. From AcoustID's daily files since 2011-08-19, about 423 GB downloaded |

Their licenses go with the data: see [The data and its licenses](licenses.md).

## Where it builds from

The data is built from the downloads folder: the data folder's own `downloads`, or a folder given with
[`--downloads`](settings.md), laid out as [music-id-fetch](music-id-fetch.md) lays it out:

```
musicbrainz/20261205-002220/mbdump.tar.bz2, mbdump-derived.tar.bz2, …
acoustid/2026/2026-12/2026-12-05-fingerprint-update.jsonl.gz, …
```

- **MusicBrainz:** the newest export there with `mbdump.tar.bz2`. With `mbdump-derived.tar.bz2` too, the answers have
  genres; with `mbdump-cover-art-archive.tar.bz2`, each release says whether it has a front cover. Without them, they
  don't.
- **AcoustID:** a base in music-id's own form, published by Strongthium with `music-id publish` (or by another copy,
  given with `--acoustid-from`), then each day after it from AcoustID itself, never kept in the downloads: see
  [Publishing the AcoustID data](#publishing-the-acoustid-data). With `--acoustid-from none`, the days in the downloads
  instead, in order, from the first: AcoustID's own daily files, which is why those downloads are so big.

The quickest way to fill the folder is music-id-fetch. A folder given with `--downloads` is only ever read: keeping it up
to date is music-id-fetch's job.

## The first build

`serve` starts answering at once, and builds in the background:

1. **MusicBrainz** is built from its export. From then on, recordings and releases can be asked for by their MBID, and
   searches answer.
2. **AcoustID's** days are replayed into music-id's own tables, then every fingerprint is indexed. From then on, the
   server is **ready**, and fingerprint lookups answer.

Until then, `GET /v1/status` says `"ready": false`, with the stage it's at and how far along it is, and what can't be
answered yet answers `503`, with the same. A build that's stopped is started again from the beginning, except the
AcoustID replay, which saves its progress after each batch of about 4 GB of files, and continues from there.

## Keeping it up to date

While it runs, every half hour, and when asked (`music-id refresh`, or `POST /v1/refresh`):

1. **MusicBrainz:** once one of the refresh days (Wednesday and Saturday by default, as MusicBrainz makes them) has come
   since the export in use, MusicBrainz is asked for its latest export. A newer one is downloaded into the data folder's
   own downloads, with each file checked against the export's `SHA256SUMS`, and continues where it stopped after a
   dropped connection. When there's nothing newer yet, it asks again three hours later. With a `--downloads` folder, it
   downloads nothing: it builds whatever newer export music-id-fetch has put there.
2. **The newest export** in the downloads folder is built, when it's newer than the one in use.
3. **AcoustID's** new days are replayed, and the index is **patched**: only the fingerprints, AcoustIDs and links those
   days touched are looked at, and only the new fingerprints are read, so a day takes seconds rather than the hour a
   whole index takes. See [The AcoustID patch](#the-acoustid-patch).

Each new build is made beside the data in use, which goes on answering, and is switched to once it's finished; the old
one is deleted once the requests still reading it have finished. A download or build that fails, or is stopped, leaves
the data in use as it was, and `last_refresh` in the status says what happened. A build in a format an older music-id
made is built again when a newer music-id starts.

`music-id refresh` and `POST /v1/refresh` do all of this now, whatever the day: MusicBrainz is asked for its latest
export at once, unless the downloads are a `--downloads` folder.

### The AcoustID patch

The patch holds every day since the index was built, and is searched with it: lookups answer exactly as they would
from an index built in full, and take about as long (3.2 ms against 3.1 ms, warm, with a day's patch). Each refresh
makes the patch again, beside the one in use, and switches to it.

Once the patch has grown to 0.25% of the index (about two weeks of AcoustID's days), it's rolled into a new index, in
the background, in about half a minute. The new index keeps the term lists of the old one and the patch where they
are, and reads them as segments, one after another: only its tables are written again (about 6.5 GB), from the old
ones with the patch applied. Lookups go on meanwhile, from the index and patch in use, and take as long afterwards
(2.9 ms, warm). When the newer segments pile up (more than four in all, or the newest as big as half the one before),
they're merged into one, which costs only the time of those segments. The lists of the index built in full are only
ever written again by a full build.

An index built by music-id 1.0.0.0 gets the small tables a patch needs the first time new days come (about 1.6 GB, in
42 seconds with the tables on an SSD). A patch can't follow AcoustID undoing a merge; then the index is built in
full, as before.

### Publishing the AcoustID data

A copy that replays AcoustID's own days can publish a base for other copies to start from, so they don't download
almost two decades of AcoustID's daily files (423 GB) or replay them, and AcoustID's server isn't asked for them:

```
music-id publish D:\published
```

It writes `acoustid/` into the folder: a base (the replay's tables, every fingerprint, the submitted tags, and the
index, rolled in so it's as of the same day), as of the last day replayed. `manifest.json` lists every file with its
size and SHA-256, and `NOTICE.txt` the credit AcoustID's license asks for. Run again later, every couple of months or
so, it writes a newer base in place of the older one, unless the one there is already as of the same day. Days aren't
published: copies take them from AcoustID. It needs music-id stopped on that data folder. The folder is files and
nothing else, so it can be put anywhere to download from. `music-id upload` sends it to an S3-compatible bucket, only
what's new each time, and once anyone can read all of it there, deletes the older base, so the bucket holds just what
the manifest names. `music-id publish D:\published --upload` does both, for a schedule. The bucket's address and keys go
in `upload.json`, a file of their own. See [upload](command-line.md#upload).

Strongthium publishes it to `https://strongthium-music-id.s3.bhs.io.cloud.ovh.net/`, which is where every copy takes it
from unless told otherwise. Another copy, given `--acoustid-from https://example.org/music-id/` (where the folder is), or
the folder itself, downloads the base the first time, checks every file against its SHA-256, and puts it in place. Each
day after the base it downloads from AcoustID itself, once AcoustID has put it out (the day after, UTC) with every
table, replays it as a copy that replayed every day would, and patches its index the same way. It answers exactly as a
copy that replayed every day. A newer base published later isn't downloaded by a copy that has started: its days
already bring it as far. A copy still downloading the older base when the newer one replaces it takes the newer one.

The data stays under AcoustID's license, CC BY-SA 3.0 (the links to MusicBrainz under CC0): it can be shared, also
commercially, with the credit, under the same license, and without anything that stops people from downloading it.

## How big and how long

Measured on an 8-core, 16-thread PC with 64 GB of memory, the data on a hard disk, with MusicBrainz's export of
2026-12-05 and AcoustID through that day:

| | MusicBrainz | AcoustID |
|---|---|---|
| **Downloaded** | 8.5 GB | 423 GB |
| **Built** | 9.0 GB | 199.1 GB: the fingerprints 154.1 GB, the tables 7.3 GB, the index 36.1 GB, and 1.6 GB of tables for patching it |
| **While rebuilding** | twice that, for a moment: the new export beside the one in use | a second copy of the index's tables (about 6.5 GB), while a patch is rolled in |
| **First build** | 3.0 minutes | 2 hours 40 minutes replaying, then 54 minutes indexing |
| **Memory at the peak** | 14.6 GB | 38.5 GB, while indexing |
| **Each update** | the whole export again, twice a week: 3.0 minutes | each day, about 15 seconds: 8 opening the tables, a second or two replaying, 2.5 patching (2026-12-05, 15,236 new fingerprints). The patch: 184 MB after one day, most of it every term's list length; about 0.3 GB by the time it's rolled in (estimated) |
| **Rolling the patch in** | | 35 seconds and 1.4 GB of memory, onto an SSD, every two weeks or so |
| **Holds** | 41.3 million recordings, 6.0 million releases, 59.4 million tracks | 95.2 million fingerprints on 76.2 million AcoustIDs, 27.0 million links to recordings |

Answers are read from the built files as they're needed, so the server itself uses little memory, and the operating
system keeps what's read often in memory. With the AcoustID index on a hard disk, a fingerprint lookup took about a
second before its part of the index had been read, and up to 55 seconds; once read, 10 ms. An SSD
avoids most of the wait.

## In the data folder

```
music-id.json                      the settings
music-id.lock                      held by the music-id using the folder
downloads/                         the downloads, unless --downloads says otherwise
musicbrainz/current                which build is in use
musicbrainz/20261205-002220/       a build, named after its export
musicbrainz/next/                  a build being made
acoustid/state/                    every AcoustID, fingerprint and link, as replayed so far
acoustid/state/changes/            what each batch of days touched, until an index holds it
acoustid/archive/                  every fingerprint, condensed to about 14 bits a value
acoustid/tags/                     the tags people sent with fingerprints, compressed
acoustid/index/current             which index is in use
acoustid/index/2026-12-19/         an index, named after its last day
acoustid/index/2026-12-19/patch    which patch of it is in use
acoustid/index/2026-12-19/patch-2026-12-21/
                                   a patch: the days since, searched with the index
acoustid/index/2026-12-05/         an older index a patch was rolled out of: only its term
                                   lists are left, which the index in use reads
acoustid/index/next/               an index being made
```

What's in each file is in the [data notes](data-notes.md).

← [music-id.json](settings.md) · [Contents](README.md) · [Requests and answers](api.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
