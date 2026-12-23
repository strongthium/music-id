<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Lookup

# Lookup

`POST /v1/lookup` finds a song by its acoustic fingerprint: the MusicBrainz recordings it is, and the releases each is
on. It answers once the server is [ready](status.md), and `503` until then.

```json
{ "fingerprint": "AQADtEmUaEkSRZEGAAAAAA…", "duration": 215, "limit": 5 }
```

The fingerprint is Chromaprint's, as `fpcalc` prints it, and as music players and taggers that use AcoustID make it:

```
fpcalc -json "Song One.flac"
```

## The request

| Field | |
|---|---|
| `fingerprint` | Chromaprint's compressed fingerprint, exactly as `fpcalc` prints it, made with its default algorithm, which is the one AcoustID's data uses |
| `fingerprint_raw` | instead of `fingerprint`: the fingerprint's values, as an array of 32-bit integers, signed or unsigned (`fpcalc -raw`) |
| `duration` | the song's length in seconds. Leave it out when it isn't known, and every length is matched |
| `limit` | how many results, 1 to 25; 5 by default |
| `releases` | how many releases each recording lists, 0 to 100; 10 by default |
| `genres` | `false` leaves genres out, and their license |
| `covers` | `false` leaves out whether each release has a front cover, and its license |

## The answer

```json
{
  "results": [
    {
      "score": 0.9731,
      "by": "fingerprint",
      "acoustid": "aaaaaaaa-0000-4000-8000-000000000001",
      "recording": { "mbid": "11111111-0000-4000-8000-000000005000", "title": "Song One", "length": 215000, "artists": [ … ], "genres": [ … ], "isrcs": [ … ] },
      "releases": [ { "mbid": "22222222-0000-4000-8000-000000000100", "title": "First Album", "medium": { … }, "track": { … }, … } ]
    },
    {
      "score": 0.8125,
      "by": "fingerprint",
      "acoustid": "bbbbbbbb-0000-4000-8000-000000000002",
      "releases": []
    }
  ],
  "licenses": { "musicbrainz": "CC0-1.0", "genres": "CC-BY-NC-SA-3.0", "acoustid": "CC-BY-SA-3.0" }
}
```

(Made-up data.) The recording and release objects are the same as everywhere else: see
[Recordings and releases](recordings-and-releases.md).

| Field | |
|---|---|
| `score` | how alike the fingerprints are, from 0 to 1, to four places. Results score more than 0.4 |
| `by` | `fingerprint` |
| `acoustid` | the AcoustID found, which is the same for every fingerprint of the same song |
| `recording` | the MusicBrainz recording. Left out when the AcoustID has no recording in the MusicBrainz data: see below |
| `releases` | the releases the recording is on, most likely first. Empty when there's no recording |
| `licenses` | always `acoustid`; `musicbrainz`; `genres` when the answer can hold genres; and `cover` when it can hold front-cover flags |

No result is a `200` with `"results": []`: the song isn't in AcoustID, or not at that length.

## How it matches

As AcoustID itself does:

1. The 120 parts of the fingerprint that AcoustID indexes are looked up, and the stored fingerprints sharing the most of
   them are taken, up to 20, as long as each shares more than a tenth as many as the best.
2. Those whose song is more than 7 seconds longer or shorter than `duration` are dropped.
3. Each is compared with the fingerprint, value by value, at the best of the alignments within 80 values either way, and
   scored from 0 to 1. Those scoring more than 0.4 are kept, best first.
4. Each AcoustID found, best first, gives the MusicBrainz recordings it links to, the one most often submitted with it
   first. A recording comes once, from its best AcoustID. Links AcoustID has disabled, and recordings that aren't in the
   MusicBrainz export in use, are left out; a recording MusicBrainz has merged into another answers as that one.

**An AcoustID with no recording** in MusicBrainz, because nobody has linked it yet or only through links that were
disabled, still answers: its `acoustid` and `score`, with no `recording` and no releases. It's the same song as other
files with that AcoustID, and AcoustID may link it later. Every fingerprint AcoustID has published is searched, whether
or not its AcoustID has a recording.

Such a result also has `submitted`, when people sent tags with the AcoustID's fingerprints: the tags sent most often,
as their own files had them. Nobody checks them, so treat them as a hint, not as MusicBrainz's data:

```json
{ "score": 0.93, "by": "fingerprint", "acoustid": "aaaaaaaa-0000-4000-8000-000000000001", "releases": [],
  "submitted": { "title": "Song One", "artist": "Ada Band", "album": "First Album", "track": 3, "year": 1997, "submissions": 4 } }
```

(Made-up data.) `title`, `artist`, `album`, `album_artist`, `track`, `disc` and `year` are there when they were sent;
`submissions` is how many submissions sent these tags for the AcoustID (or the AcoustIDs merged into it). They're
AcoustID's data, under `licenses.acoustid`.

Because only the 20 best candidates are compared, as AcoustID does, a fingerprint shared by a great many AcoustIDs can
find fewer than a search through every one would; the best answer is the same.

## Errors

A fingerprint that can't be read, made with another of Chromaprint's algorithms, with no values, or given both ways, is
`400`, saying what's wrong:

```json
{ "error": "the fingerprint was made with Chromaprint's algorithm 2; AcoustID's data, and so music-id, uses its default, 1" }
```

← [Status and refresh](status.md) · [Contents](README.md) · [Search](search.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
