<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Messages

# Messages

What music-id says when something is wrong, and what to do about it. The API's own errors, each with its reason, are
in [Requests and answers](api.md#errors).

## Starting

| Message | What to do |
|---|---|
| **This needs OpenSSL 3 (libssl.so.3), which .NET uses for HTTPS, and it isn't installed.** | on Fedora 45 and later, `sudo dnf install openssl3-libs`; elsewhere, install OpenSSL 3 |
| **Another music-id is using … already, and only one can at a time.** | a music-id, perhaps the service, is running on that data folder. Stop it, or give this one another `--data` |
| **music-id can't answer on 127.0.0.1:7845: … Another program may have that port: give another with --listen.** | another program, or another music-id, has the port. Give another one with `--listen` |
| **music-id answers other computers only with an API key, and … isn't this computer alone.** | set a key with `--key`, 16 characters or more, or listen on `127.0.0.1:7845` |
| **--listen takes an address and a port, like 127.0.0.1:7845, [::1]:7845, localhost:7845 or *:7845, not "…".** | give it in one of those forms |
| **The API key is too short to be safe: it needs 16 characters or more.** | give a longer one |
| **…music-id.json couldn't be read: …** | the file isn't JSON, or has a name it doesn't know, which the message names. Correct the file, or delete it to start from the defaults |
| **The data folder, …, can't be used: …** | it couldn't be made or read here: run as the account that owns it, or give another `--data` |
| **Unknown option: …. music-id help lists them.** | the command or a switch is misspelt, or the command isn't first |

## Building the data

These are in the log, and the last one in `last_refresh` in the [status](status.md).

| Message | What to do |
|---|---|
| **There's no MusicBrainz export in … yet to build from.** | download one with [music-id-fetch](music-id-fetch.md), and give its folder with `--downloads`; or leave the downloads to music-id, which fetches the latest export on its next refresh |
| **There's nothing yet to build the AcoustID data from: the AcoustID days in ….** | download AcoustID's days with music-id-fetch into that folder |
| **Building the MusicBrainz data from export … failed, and the data in use is as it was: …** | usually a full disk, or too little memory: see [How big and how long](the-data.md#how-big-and-how-long). It's tried again on the next refresh |
| **Replaying AcoustID failed, and the data in use is as it was: …** | the same. The replay continues from the last batch it saved |
| **Rolling in the AcoustID patch failed, and the index and patch in use are as they were: …** | usually a full disk: rolling in needs room for a second copy of the index's tables, about 6.5 GB. It's tried again after the next refresh |
| **The AcoustID index in … can't be used, so it's built again: …** | the index in use couldn't be read, so it's built again from the replay. Nothing to do |
| **The AcoustID patch in … can't be used, so the index is opened without it and patched again: …** | lookups answer from the index alone, without the last days, until the next refresh makes the patch again. Nothing to do |
| **Asking MusicBrainz for its latest export failed, …; it's tried again in 3 hours** | MusicBrainz couldn't be reached. Nothing to do: it tries again |
| **Downloading MusicBrainz export … failed, …** | a file couldn't be downloaded or didn't match its checksum. What was downloaded is kept, and the next try continues from there |
| **The MusicBrainz data in … can't be used, so it's built again: …** | the build in use couldn't be read, so it's built again from the downloads. Nothing to do |

## Updating

| Message | What to do |
|---|---|
| **Couldn't look for a newer music-id: … It's tried again tomorrow.** | GitHub couldn't be reached. Nothing to do |
| **Couldn't install music-id …, so this one goes on: …** | usually the account can't replace the program: run `music-id update` as root or as an administrator |
| **update asks before it changes anything; pass --yes when nobody is there to answer.** | add `--yes` |

## status and refresh

| Message | What to do |
|---|---|
| **Nothing answered on http://127.0.0.1:7845 (…). Is music-id running?** | start it, or give the `--listen` it uses |
| **music-id on … needs its API key: give it with --key, or run this where music-id.json can be read (as root, or an administrator).** | do either |
| **A music-id is using …, but nothing answered on ….** | a music-id holds the data folder but doesn't answer where its settings say: it may be starting, or listening elsewhere |

## Installing

| Message | What to do |
|---|---|
| **service install … has to be run as root: sudo music-id service install** | use `sudo` |
| **service install changes Windows' services, so it has to be run from an administrator's prompt.** | open the prompt with **Run as administrator** |
| **… sets music-id up as a systemd service, and this machine isn't running systemd.** | set it up with whatever starts services there, with `deploy/music-id.service` as the guide |
| **service install copies the program that's running, so it has to be run from the downloaded program, not through dotnet.** | run `music-id` itself |
| **The service can't see …: home folders are hidden from it.** | put the data or the downloads outside `/home`, `/root` and `/run/user` |
| **… has spaces, quotes, dollar or percent signs in it, which a systemd unit can't take.** | use a path without them |
| **.NET is in …, where the service can't reach it.** | install the ASP.NET Core Runtime for the whole machine, not in a home folder |
| **Give the data a folder of its own, not ….** | give `--data` a folder, not the top of a drive |
| **It's installed, but it isn't answering.** | what it said follows (Linux), or is in Event Viewer (Windows). Run it by hand, as the message shows, to see the problem |

← [Your data, and what's sent where](your-data.md) · [Contents](README.md) · [Data notes](data-notes.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
