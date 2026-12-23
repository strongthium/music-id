<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Requests and answers

# Requests and answers

music-id is an HTTP API, JSON in and out, and nothing else: no web pages. It answers on `http://127.0.0.1:7845` unless
[`--listen`](settings.md) says otherwise.

| Request | | Answers once |
|---|---|---|
| [`GET /v1/status`](status.md) | its version, its data, whether it's ready, the data's credits, and a newer version | it's running |
| [`POST /v1/refresh`](status.md#post-v1refresh) | refreshes the data now | it's running |
| [`POST /v1/lookup`](lookup.md) | finds a song by its acoustic fingerprint | both data sets are built: it's ready |
| [`POST /v1/search`](search.md) | finds a song by its artist, title and album | the MusicBrainz data is built |
| [`GET /v1/disc/{discid}`](discs.md) | finds a CD's releases by its disc ID | the MusicBrainz data is built |
| [`POST /v1/disc`](discs.md#post-v1disc) | finds a CD's releases by its table of contents | the MusicBrainz data is built |
| [`GET /v1/recording/{mbid}`](recordings-and-releases.md) | a recording, and the releases it's on | the MusicBrainz data is built |
| [`GET /v1/release/{mbid}`](recordings-and-releases.md#get-v1releasembid) | a release, with its whole track list | the MusicBrainz data is built |

```
curl http://127.0.0.1:7845/v1/status
curl -d '{"artist":"Ada Band","title":"Song One"}' http://127.0.0.1:7845/v1/search
```

## The rules every answer keeps

- **JSON, UTF-8**, with names in `snake_case`. A value that isn't known is left out, rather than sent empty or `null`.
- **Fields are added, never renamed or taken away.** A client should ignore names it doesn't know, since later versions
  add more.
- **Lengths** in answers are in milliseconds (`"length": 215000`); the `duration` asked with is in seconds.
- **Times** are UTC, to the second: `2026-12-07T03:12:00Z`. Dates from MusicBrainz are as precise as MusicBrainz has
  them: `1997`, `1997-05` or `1997-05-21`.
- **Licenses:** every answer with data from MusicBrainz or AcoustID says, in `licenses`, the license of each part it
  holds. See [The data and its licenses](licenses.md).
- **Nothing is cached:** every answer says `Cache-Control: no-store`.
- A request can be at most 64 KB, which is far more than a fingerprint or a few names need. `GET` requests can be
  `HEAD` requests too.
- It sends no CORS headers, so a web page on another site can't call it from a browser: it's for programs.

## The API key

With a [key](settings.md) set, every request has to send it:

```
curl -H "X-Api-Key: 8d2f6c0e9a4b17f3" http://127.0.0.1:7845/v1/status
```

Without it, or with the wrong one, the answer is `401`. The key is compared in a way that takes the same time whatever
was sent, so the time it takes gives nothing away. The API is plain HTTP: across a network that isn't yours, put it
behind a web server that adds HTTPS.

## Errors

Every error is JSON too, with a short reason:

```json
{ "error": "duration is the song's length in seconds, a number above 0 and at most 86,400; leave it out when it isn't known" }
```

| Status | When |
|---|---|
| `400` | the request can't be answered as it is: the reason says what's wrong with it |
| `401` | the API key is missing or wrong |
| `404` | there's no such MBID in the data, or no such request (`not found: the API is under /v1/`) |
| `405` | the wrong method, such as `GET /v1/lookup`. The `Allow` header says which one |
| `413` | the request is over 64 KB |
| `500` | something went wrong in music-id; its log says what |
| `503` | the data that would answer isn't built yet. `Retry-After` says to try again in 300 seconds, and `build` says how far the build has got, as in the [status](status.md) |

```json
{
  "error": "not ready: replaying AcoustID's days",
  "build": { "stage": "acoustid", "message": "Replaying AcoustID's days.", "percent": 12.4 }
}
```

← [The data](the-data.md) · [Contents](README.md) · [Status and refresh](status.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
