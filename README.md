<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

# music-id

A free, open-source server that identifies songs from their acoustic fingerprint (Chromaprint, `fpcalc`) or their
artist, title and album, with MusicBrainz and AcoustID data kept on your own machine. It is being built: what works
today is **music-id-fetch**, which downloads the data the server will use.

## music-id-fetch

Downloads the MusicBrainz and AcoustID data sets into a folder, checks every file, and continues where it stopped.

- **What it downloads.** By default, what music-id uses: MusicBrainz's newest full export (`mbdump`, `mbdump-derived`
  and `mbdump-cover-art-archive`, about 8.5 GB) and AcoustID's daily files for the `fingerprint`, `track`,
  `track_fingerprint` and `track_mbid` tables, from 2011-08-19 to the latest day published (about 413 GB). About
  421 GB and 22,000 files in all, in December 2026. Other MusicBrainz files and AcoustID tables can be chosen too.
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
AcoustID, 4 tables through 2026-12-05: 22,352 files, 413 GB
2026-12-06 18:02:11       1 of 22,355  22,354 left  9.00 KB of 421 GB  verified  acoustid/2011/2011-08/2011-08-19-track-update.jsonl.gz  (9.00 KB)
2026-12-06 18:02:11       2 of 22,355  22,353 left  12.5 KB of 421 GB  verified  acoustid/2011/2011-08/2011-08-19-track_mbid-update.jsonl.gz  (3.50 KB)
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

What's in the files, and how they're laid out, is written down in [docs/data-notes.md](docs/data-notes.md).

## Needs

- music-id-fetch.exe: Windows 10 or 11 on an x64 PC, with the
  [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) or a later one.
- music-id-fetch for Linux: x64 Linux with the [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) or a
  later one, and OpenSSL 3.

## Building

With the .NET 10 SDK or a later one, `build.ps1` (or `build.cmd`) runs the tests and puts both programs in `public\`.
`dotnet test` runs the tests alone. They need no network: the downloads in them come from a made-up server.

## License

MIT, see [LICENSE](LICENSE). It uses nothing but .NET (MIT); the tests use [xUnit.net](https://xunit.net) (Apache
2.0). The data it downloads has its own licenses: see [The data and its licenses](#the-data-and-its-licenses).
