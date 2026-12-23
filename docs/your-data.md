<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Your data, and what's sent where

# Your data, and what's sent where

music-id answers from data kept on your own computer. The songs and names it's asked about stay there: it sends them
nowhere, and it keeps no record of them.

## What's kept where

| | |
|---|---|
| **The data folder** | `music-id.json`, the data built from MusicBrainz and AcoustID, and the downloads, unless `--downloads` says otherwise. See [The data](the-data.md#in-the-data-folder). As a service on Windows it's readable only by Local System, administrators and the service; on Linux, by the `music-id` account alone |
| **The API key** | in `music-id.json`, as it was given, since the server has to compare it. That's why the file is kept from other users |
| **Upload keys** | only when you publish to a bucket: in `upload.json`, a file of their own, or the one `--upload-settings` names. music-id signs its requests to that bucket with them: the access key goes with each request, as S3 asks, and the secret key never leaves the computer. See [upload](command-line.md#upload) |
| **The log** | the console, systemd's journal (`journalctl -u music-id`), or the Windows event log (Application, source **music-id**). It says what the server is doing with its data, and the errors it meets; it doesn't log the requests it answers, except one that fails, by its path |
| **The program** | `/opt/music-id` or `C:\Program Files\Strongthium\music-id` when it's installed as a service |
| **music-id-fetch** | its downloads in its data folder, and on Windows its settings in `%LocalAppData%\Strongthium\music-id-fetch\settings.json` |

## What's sent where

These are the only requests music-id and music-id-fetch make. Each says what it is in its `User-Agent`, such as
`music-id/1.0.0.0 (+https://github.com/strongthium/music-id)`, and nothing about you is sent.

| To | When | What for |
|---|---|---|
| `data.metabrainz.org` | music-id: on the refresh days, when it keeps its own downloads. music-id-fetch: each time it's started | MusicBrainz's latest export: its name, its `SHA256SUMS`, and its files |
| `strongthium-music-id.s3.bhs.io.cloud.ovh.net`, Strongthium's bucket at OVHcloud, or the address given with `--acoustid-from` | music-id, unless `--acoustid-from` is `none` or a folder: until the AcoustID data has been started, on each refresh | the published `manifest.json`, and the base it names, once |
| `data.acoustid.org` | music-id-fetch, each time it's started. music-id, unless `--acoustid-from` is `none`: on each refresh until yesterday's day has come, so at least once a day | AcoustID's lists of files, and the files: for music-id, only the month's list and the new days' files |
| `api.github.com`, `github.com` | music-id: a minute after it starts, then once a day. Both programs: `about`, `update`, and the window's **About** | the latest release, and with `update` or `--auto-update`, its zip and `SHA256SUMS` |

The server's answers go only to whoever asks it, which is this computer alone unless [`--listen`](settings.md) says
otherwise.

← [The data and its licenses](licenses.md) · [Contents](README.md) · [Messages](messages.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
