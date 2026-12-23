<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Recordings and releases

# Recordings and releases

A recording or a release can be asked for by its MusicBrainz ID (MBID), once the MusicBrainz data is built. The
recording and release objects in these answers are the ones every answer uses, lookups and searches too.

## GET /v1/recording/{mbid}

```
curl http://127.0.0.1:7845/v1/recording/11111111-0000-4000-8000-000000005000
```

The recording, and the releases it's on, most likely first: official releases, then those that aren't compilations,
then the earliest, then albums. Each release has the medium and the track the recording is on (its first, when it's on
the release more than once).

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

(Made-up data.)

| Option | |
|---|---|
| `?releases=n` | how many releases, 0 to 100; 10 by default |
| `?genres=false` | leaves genres out, and their license |
| `?covers=false` | leaves out whether each release has a front cover, and its license |

## GET /v1/release/{mbid}

```
curl http://127.0.0.1:7845/v1/release/22222222-0000-4000-8000-000000000100
```

The release, with its whole track list: `media`, each with its `track_list`, and each track with its recording. It has
no `medium` or `track`, since it isn't about one track.

```json
{
  "release": {
    "mbid": "22222222-0000-4000-8000-000000000100", "title": "First Album", …,
    "media": [
      {
        "position": 1, "count": 2, "format": "CD", "tracks": 2,
        "track_list": [
          { "position": 1, "number": "1", "title": "Song One", "length": 214000, "mbid": "77777777-0000-4000-8000-000000009001", "artists": [ … ],
            "recording": { "mbid": "11111111-0000-4000-8000-000000005000", "title": "Song One", "length": 215000, "artists": [ … ], "isrcs": [ … ] } },
          …
        ]
      },
      …
    ]
  },
  "licenses": { "musicbrainz": "CC0-1.0", "genres": "CC-BY-NC-SA-3.0", "cover": "CC-BY-NC-SA-3.0" }
}
```

`?genres=false` leaves genres out, and `?covers=false` the front-cover flags. The recordings in a track list have no genres.

## MBIDs

An MBID is a UUID: `11111111-0000-4000-8000-000000005000`. An MBID that MusicBrainz has merged into another answers as
that one, with its own MBID, so the `mbid` in the answer can differ from the one asked for. Anything that isn't a UUID is
`400`, and an MBID the export in use doesn't have is `404`.

## The recording

| Field | |
|---|---|
| `mbid` | the recording's MBID |
| `title` | its title |
| `length` | its length in milliseconds |
| `artists` | who it's credited to: see below |
| `genres` | its genres, each with how many MusicBrainz users gave it |
| `isrcs` | its ISRCs |

## The release

| Field | |
|---|---|
| `mbid`, `title` | the release's MBID and title |
| `artists` | who it's credited to |
| `date` | when it was released, as precise as MusicBrainz has it: `1997`, `1997-05` or `1997-05-21` |
| `country` | where it was released: its country code, such as `GB` |
| `status` | its status in MusicBrainz, such as `official`, `promotion` or `bootleg` |
| `language` | the language of its titles, as an ISO 639-3 code, such as `eng` |
| `script` | the script of its titles, as an ISO 15924 code, such as `Latn` |
| `group` | its release group: the `mbid`, the `type` (such as `album`, `single` or `ep`), the `secondary` types (such as `compilation` or `live`), and the year of the group's `first` release |
| `label`, `catalog`, `barcode` | its label, catalog number and barcode |
| `medium` | the medium the track is on: its `position`, how many media the release has (`count`), its `format` (such as `CD` or `Digital Media`), how many `tracks` it has, and its own `title`, when it has one (a disc's subtitle) |
| `track` | the track: its `position` on the medium, its `number` as printed (such as `A1`), its `title` and `length`, its own `mbid`, and its `artists`, which can differ from the recording's |
| `cover` | the release's front cover in the Cover Art Archive. `front` says whether the release has one, from the Archive's index (left out with `covers: false`, or when the MusicBrainz data was built without `mbdump-cover-art-archive`); `url` is its address, which answers `404` when there's none; `thumbnails`, when there is one, are its smaller sizes by width in pixels (`250`, `500`, `1200`); `group_url`, when the release has none but another release of its group does, is the release group's front cover. The images stay at the Archive: music-id gives their addresses |
| `genres` | the genres of its release group |
| `media` | in a release's own answer, and a search by album: every medium, with its `track_list` |

## Artists

| Field | |
|---|---|
| `mbid` | the artist's MBID |
| `name` | the name as credited, which can differ from the artist's own |
| `join` | what joins it to the next name, such as `" feat. "` or `" & "`; empty after the last |
| `sort_name` | the artist's name for sorting, such as `Singer, Bea` |

The credit as it's written is each `name` followed by its `join`: `Ada Band feat. Bea Singer`.

← [Discs](discs.md) · [Contents](README.md) · [music-id-fetch](music-id-fetch.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
