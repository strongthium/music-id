<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Search

# Search

`POST /v1/search` finds a song by its names, as a tagger has them from a file's tags or its name: the MusicBrainz
recordings it may be, and the releases each is on. It answers once the MusicBrainz data is built, before the AcoustID
data is.

```json
{ "artist": "Ada Band", "title": "Song One", "album": "First Album", "duration": 215 }
```

## The request

| Field | |
|---|---|
| `artist`, `title`, `album` | any of them, but a title or an album: an artist alone is too little to go on. Each at most 1,000 characters |
| `duration` | the song's length in seconds, which counts towards the score. Leave it out when it isn't known |
| `limit` | how many results, 1 to 25; 5 by default |
| `releases` | how many releases each recording lists, 0 to 100; 10 by default |
| `genres` | `false` leaves genres out, and their license |
| `covers` | `false` leaves out whether each release has a front cover, and its license |

## The answer

```json
{
  "results": [
    {
      "score": 0.985,
      "by": "text",
      "recording": { "mbid": "11111111-0000-4000-8000-000000005000", "title": "Song One", "length": 215000, "artists": [ … ] },
      "releases": [ { "mbid": "22222222-0000-4000-8000-000000000100", "title": "First Album", "medium": { … }, "track": { … }, … } ]
    }
  ],
  "licenses": { "musicbrainz": "CC0-1.0", "genres": "CC-BY-NC-SA-3.0", "cover": "CC-BY-NC-SA-3.0" }
}
```

(Made-up data.) The recording and release objects are the same as everywhere else: see
[Recordings and releases](recordings-and-releases.md). `by` is `text`, and there's no `acoustid`. No result is a `200`
with `"results": []`.

## How it compares names

As a person would:

- case, accents, punctuation and the word "the" don't count, and "&" is "and": `The Ada Band` is `ada band`, and
  `Café Song!` is `cafe song`;
- what's in brackets, or after a dash, may be there or not: `Song One (Remastered 2011)` and `Song One - Radio Edit`
  both find `Song One`, though the whole name scores a little better;
- names that are nearly the same, a letter or two apart, score a little less than names that are the same.

Each recording found is scored on its title, its artist, its album and its length, over only what was asked: the title
counts most, then the artist, then the album and the length. Results score 0.6 or more, best first, and among those that
score the same, the most released first. Recordings of the same title by the same artist, such as a song and its live
versions, can score the same.

The release that matches the album asked for comes first among a recording's releases, with the track the recording is
on.

## A search by album

With an album and no title, the results are releases rather than recordings: each result has no `recording`, and one
release, with its whole track list (`media`, each with its `track_list`), as in [`GET /v1/release`](recordings-and-releases.md#get-v1releasembid).

```json
{ "artist": "Ada Band", "album": "First Album" }
```

## Errors

A request without a title or an album, with a name that isn't a string, or a number out of its range, is `400`, saying
what's wrong:

```json
{ "error": "give a title or an album (an artist alone is too little to go on)" }
```

← [Lookup](lookup.md) · [Contents](README.md) · [Discs](discs.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
