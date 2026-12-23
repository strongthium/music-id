<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › The data and its licenses

# The data and its licenses

music-id's MIT license covers its code only. The data it downloads and answers with comes from two open projects, under
their own licenses, which go with the data:

| Data | From | License |
|---|---|---|
| MusicBrainz core data (`mbdump`): artists, releases, recordings, labels | [MusicBrainz](https://musicbrainz.org), the MetaBrainz Foundation | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) |
| MusicBrainz tags and genres (`mbdump-derived`), the Cover Art Archive index (`mbdump-cover-art-archive`) and the other export files | [MusicBrainz](https://musicbrainz.org), the MetaBrainz Foundation | [CC BY-NC-SA 3.0 US](https://creativecommons.org/licenses/by-nc-sa/3.0/us/) |
| AcoustID fingerprints, AcoustIDs, and the other tables | [AcoustID](https://acoustid.org), by its contributors | [CC BY-SA 3.0 Unported](https://creativecommons.org/licenses/by-sa/3.0/) |
| AcoustID's MusicBrainz–AcoustID mapping (`track_mbid`) | [AcoustID](https://acoustid.org), by its contributors | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) |

The licenses are the ones each project gives: the `COPYING` file inside each MusicBrainz export file, MusicBrainz's
[data licenses](https://musicbrainz.org/doc/About/Data_License), and AcoustID's [license page](https://acoustid.org/license).

CC BY-NC-SA data is for non-commercial use (MetaBrainz licenses it for commercial use), and CC BY-SA asks for credit
and that what's made from the data is shared under the same license. Using the data within its licenses is up to you.
music-id isn't made by, or connected with, the MetaBrainz Foundation or AcoustID.

## What the answers say

Every answer with data in it names, in `licenses`, the license of each part it holds, as an SPDX name:

| | |
|---|---|
| `musicbrainz` | `CC0-1.0`, in every answer |
| `genres` | `CC-BY-NC-SA-3.0`, when the answer can hold genres: left out with `genres: false`, or when the MusicBrainz data was built without `mbdump-derived` |
| `acoustid` | `CC-BY-SA-3.0`, in the answers to lookups |
| `cover` | `CC-BY-NC-SA-3.0`, when the answer can say whether releases have a front cover (`front`, `thumbnails`, `group_url`), which comes from the Cover Art Archive's index: left out with `covers: false`, or when the MusicBrainz data was built without `mbdump-cover-art-archive`. The images themselves belong to their owners, and are never in the answers: only their addresses |

`GET /v1/status` lists the sources in `sources`, each with its license, the address of its license, and the credit the
license asks for, word for word:

| Name | License | Credit |
|---|---|---|
| MusicBrainz | `CC0-1.0` | Music data from MusicBrainz (https://musicbrainz.org), made available by the MetaBrainz Foundation under CC0 1.0. |
| MusicBrainz tags and genres | `CC-BY-NC-SA-3.0` | Tags and genres from MusicBrainz (https://musicbrainz.org), by the MetaBrainz Foundation, licensed under CC BY-NC-SA 3.0 US. |
| AcoustID | `CC-BY-SA-3.0` | Fingerprints and AcoustIDs from AcoustID (https://acoustid.org), by its contributors, licensed under CC BY-SA 3.0. |
| AcoustID MusicBrainz mapping | `CC0-1.0` | Links from AcoustIDs to MusicBrainz recordings from AcoustID (https://acoustid.org), by its contributors, under CC0 1.0. |

`music-id about`, `music-id status` and music-id-fetch's window and `about` list them too.

← [music-id-fetch](music-id-fetch.md) · [Contents](README.md) · [Your data, and what's sent where](your-data.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
