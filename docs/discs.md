<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Discs

# Discs

`GET /v1/disc/{discid}` and `POST /v1/disc` find a CD from the disc alone: the releases it is, each with the disc it is
of that release and the release's whole track list, the tags a CD ripper needs. They answer once the MusicBrainz data is
built, before the AcoustID data is.

Every CD has a table of contents: how many tracks it has and where each one starts. MusicBrainz makes a **disc ID** from
it, and ties each disc ID people have sent it to the discs (mediums) of the releases it's on. One disc ID can be on
several releases: the same disc pressed in other countries, or reissued.

```
curl http://127.0.0.1:7845/v1/disc/aVnMw44UmSVZmGT.aPAXe.3uJAY-
curl -d '{"toc":[1,2,31200,150,16200]}' http://127.0.0.1:7845/v1/disc
```

## GET /v1/disc/{discid}

The releases MusicBrainz ties the disc ID to. A disc ID is 28 characters of letters, digits, `.` and `_`, ending in `-`,
as MusicBrainz and libdiscid make it.

| Query | |
|---|---|
| `limit` | how many results, 1 to 100; 25 by default |
| `genres=false` | leaves genres out, and their license |
| `covers=false` | leaves out whether each release has a front cover, and its license |

## POST /v1/disc

The same answer, from the table of contents itself, which a ripper reads from the disc:

```json
{ "toc": [1, 2, 31200, 150, 16200] }
```

| Field | |
|---|---|
| `toc` | the first audio track, the last, the lead-out, then where each track starts, in sectors (75 a second), counting the 150 of the lead-in, so the first track usually starts at 150. An array of numbers, or a string of them separated by spaces or `+`, as in MusicBrainz's own `toc` (`"1+2+31200+150+16200"`). A data track at the end of an Enhanced CD isn't in it, as it isn't in a disc ID: the lead-out is where the audio ends |
| `limit`, `genres`, `covers` | as for `GET` |

music-id makes the disc ID from the table of contents and answers as for `GET`. When MusicBrainz doesn't have that disc
ID, it looks for CD mediums whose audio tracks have the disc's lengths instead: the same number of tracks, each within 3
seconds of the disc's. That finds a pressing nobody has sent MusicBrainz the disc ID of, and a release whose track
lengths were typed in. Those results are `by: "toc"`, scored on how close the lengths are.

## The answer

```json
{
  "discid": "aVnMw44UmSVZmGT.aPAXe.3uJAY-",
  "results": [
    {
      "score": 1,
      "by": "discid",
      "release": {
        "mbid": "22222222-0000-4000-8000-000000000100",
        "title": "First Album",
        "barcode": "0123456789012",
        "medium": { "position": 1, "count": 2, "format": "CD", "tracks": 2 },
        "media": [ { "position": 1, "count": 2, "format": "CD", "tracks": 2, "track_list": [ … ] }, … ],
        …
      }
    }
  ],
  "licenses": { "musicbrainz": "CC0-1.0", "genres": "CC-BY-NC-SA-3.0", "cover": "CC-BY-NC-SA-3.0" }
}
```

(Made-up data.)

| Field | |
|---|---|
| `discid` | the disc ID asked for, or made from the table of contents |
| `results` | the releases, best first. None is a `200` with `"results": []` |
| `score` | `1` for a disc ID MusicBrainz has; below 1 for a match by track lengths: 1 less the average difference over the 3 seconds allowed |
| `by` | `discid`, or `toc` for a match by track lengths |
| `release` | the release, as in [`GET /v1/release`](recordings-and-releases.md#get-v1releasembid): every field, its whole track list in `media`, and, in `medium`, the disc of it that this is. A disc ID on two discs of the same release (the same disc twice) gives a result for each |

Results with a disc ID come most likely first: official releases, then those that aren't compilations, then the
earliest, then albums. To choose between pressings, compare the disc's own barcode (its MCN) with each release's
`barcode`, and its tracks' ISRCs with the recordings' `isrcs`.

Matches by track lengths come only when the disc ID isn't in MusicBrainz. They're a guess: several releases can have
tracks of the same lengths, so check the titles before using one.

[`GET /v1/status`](status.md) says, in `data.musicbrainz.disc_ids`, how many links from disc IDs to discs the data
has. A music-id without disc lookups leaves it out, and answers `404` to them.

## Errors

A disc ID that isn't one, a table of contents that isn't one, or a number out of its range, is `400`, saying what's
wrong:

```json
{ "error": "toc has tracks 1 to 2, so it needs 5 numbers: first, last, lead-out and 2 starts" }
```

← [Search](search.md) · [Contents](README.md) · [Recordings and releases](recordings-and-releases.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
