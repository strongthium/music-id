<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Status and refresh

# Status and refresh

## GET /v1/status

What the server is running, what it answers from, and whether it's ready. It answers as soon as the server is running,
before there's any data, and `music-id status` says the same in words.

```json
{
  "version": "1.0.0.0",
  "ready": true,
  "data": {
    "musicbrainz": { "export": "20261205-002220", "recordings": 41250494, "releases": 5986825 },
    "acoustid": { "through": "2026-12-05", "fingerprints": 95222388 },
    "built": "2026-12-07T03:12:00Z",
    "refreshing": false,
    "last_refresh": { "at": "2026-12-07T09:40:00Z", "ok": true, "message": "Replayed AcoustID through 2026-12-05 and patched the index in 9 seconds." }
  },
  "sources": [
    { "name": "MusicBrainz", "license": "CC0-1.0", "credit": "Music data from MusicBrainz (https://musicbrainz.org), made available by the MetaBrainz Foundation under CC0 1.0.", "url": "https://musicbrainz.org", "license_url": "https://creativecommons.org/publicdomain/zero/1.0/" },
    …
  ],
  "update": { "available": "1.0.0.3" }
}
```

(Made-up times.)

| Field | |
|---|---|
| `version` | the version of music-id answering |
| `ready` | `true` once both the MusicBrainz and the AcoustID data are built, so that every request answers. It stays `true` while newer data is built |
| `data.musicbrainz` | the MusicBrainz build in use: its export's name (the time MusicBrainz made it, UTC), how many recordings and releases it has, and in `disc_ids` how many links from disc IDs to discs it has for [disc lookups](discs.md). Left out until it's built |
| `data.acoustid` | the AcoustID index in use, with its patch: the last day of AcoustID's they have, and how many fingerprints they search. Left out until it's built |
| `data.built` | when the MusicBrainz build in use was made |
| `data.refreshing` | `true` while newer data is downloaded or built, beside the data in use, which goes on answering |
| `data.last_refresh` | how the last refresh went, once there has been one: when, whether it worked, and what it did or why it failed. A failure leaves the data in use as it was |
| `data.build` | while there's something to say about building: what's happening now. See below |
| `sources` | where the data comes from, its license (as an SPDX name), the credit its license asks for, and the addresses of the project and the license. See [The data and its licenses](licenses.md) |
| `update.available` | a newer music-id, once the daily check has found one. Left out when there isn't one |

`data.build` has three fields:

| Field | |
|---|---|
| `stage` | what it's doing, for a program to test: `waiting` (nothing to build from yet, or about to start), `downloading` (a MusicBrainz export), `musicbrainz` (building MusicBrainz's data), `acoustid` (replaying AcoustID's days, and patching or building the index; or rolling the patch into a new index) |
| `message` | the same in a sentence, for people |
| `percent` | how far along it is, from 0 to 100, when that's known |

```json
"build": { "stage": "waiting", "message": "The MusicBrainz data is built, so recordings and releases can be looked up by MBID. Fingerprint lookups need the AcoustID data: there's nothing yet to build it from: the AcoustID days in D:\\music-id-data." }
```

A client waiting for the server to be ready can ask for the status every few minutes until `ready` is `true`. A `503`
answer to any other request carries the same `build`.

## POST /v1/refresh

Refreshes the data now, whatever the day: the same as `music-id refresh` with the server running. It answers at once,
with `202`, and the refresh goes on in the background:

```json
{ "refreshing": true, "message": "Refreshing now: MusicBrainz is asked for its latest export, and whatever is newer is built. GET /v1/status shows how it goes." }
```

A refresh asked for while one is running is done once that one has finished. It takes no body. With a `--downloads`
folder, MusicBrainz isn't asked: whatever newer export music-id-fetch has downloaded there is built. See
[The data](the-data.md#keeping-it-up-to-date).

← [Requests and answers](api.md) · [Contents](README.md) · [Lookup](lookup.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
