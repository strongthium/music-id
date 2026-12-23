<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Installing and updating

# Installing and updating

music-id is one program, for Linux and for Windows, that answers until it's stopped, or sets itself up as a service
with `service install`. music-id-fetch, which downloads the data it builds from, is a second program: see
[music-id-fetch](music-id-fetch.md).

## What it needs

| | |
|---|---|
| **The server** | the [ASP.NET Core Runtime 10](https://dotnet.microsoft.com/download/dotnet/10.0) or a later one, on x64 Linux or Windows. It needs the ASP.NET Core Runtime rather than the plain .NET one because its web server, Kestrel, comes with it: that way the program brings no packages of its own |
| **On Linux** | OpenSSL 3 (`libssl.so.3`), which .NET uses for HTTPS. Fedora 45 and later come with OpenSSL 4, which .NET can't use yet: `sudo dnf install openssl3-libs` puts OpenSSL 3 beside it, and Fedora's own .NET brings it with it. Without it, music-id says so and stops |
| **Disk** | about 9 GB for the MusicBrainz data and 198 GB for the AcoustID data, besides the downloads (431 GB), and room for a second copy of what's being rebuilt. See [The data](the-data.md#how-big-and-how-long) |
| **Memory** | building the MusicBrainz data took 14.6 GB at its peak, and indexing the AcoustID data 38.5 GB, on a PC with 64 GB. After that, a day's AcoustID patch took about 5.5 GB, and rolling the patch into the index, every two weeks or so, 1.4 GB. Answering takes much less: the data is read from its files as it's needed |
| **`service install` on Linux** | systemd, and root |
| **`service install` on Windows** | an administrator's prompt |

Download a zip from [Releases](https://github.com/strongthium/music-id/releases/latest), or a file straight from
[`public/`](../public):

| File | What it is |
|---|---|
| `music-id` | the server, for Linux |
| `music-id.exe` | the server, for Windows |
| `music-id-fetch` | the downloader, for Linux |
| `music-id-fetch.exe` | the downloader with a window, for Windows 10 and 11 |

The release has one zip for each system, `music-id-<version>-linux-x64-needs-dotnet.zip` and
`music-id-<version>-win-x64-needs-dotnet.zip`, each with both programs, and `SHA256SUMS` with their checksums.

## Trying it without installing

Run it, and it answers until Ctrl+C:

```
music-id --data D:\music-id-test --downloads D:\music-id-data
```

```
2026-12-07 09:14:02  music-id 1.0.0.0 answering on http://127.0.0.1:7845, with its data in D:\music-id-test and its downloads in D:\music-id-data
2026-12-07 09:14:02  Not ready: The data hasn't been built yet: its first build is about to start.
2026-12-07 09:14:02  Building the MusicBrainz data from export 20261205-002220...
```

The first time, it writes `music-id.json` in the data folder with the settings it was given. Without `--data`, the data
goes in `%ProgramData%\music-id` on Windows; on Linux, in `/var/lib/music-id` when it's run as root, and otherwise in
`~/.local/share/music-id`. Only one music-id can use a data folder at a time.

It starts building as soon as there's something to build from: see [The data](the-data.md). Until the whole first build
has finished, `music-id status` says how far it has got, and lookups answer `503`.

## On Linux

```
chmod +x music-id
sudo ./music-id service install --downloads /srv/music-id-data
```

Any of the [settings](settings.md) can be given; they're saved in the data folder's `music-id.json`. Then it:

- stops the music-id that's installed already, if there is one;
- makes an account of its own, `music-id`, which the service runs as, with no shell, and which can touch nothing but its
  data and its program;
- copies the program to `/opt/music-id/music-id`, gives that folder to the account so that music-id can update itself,
  and links `/usr/local/bin/music-id` to it (a file of that name that isn't the link is left as it is);
- writes `music-id.json` in the data folder, `/var/lib/music-id`, and makes the folder the account's alone;
- writes [`deploy/music-id.service`](../deploy/music-id.service) to `/etc/systemd/system/music-id.service`, with the
  data folder, and with where .NET is when systemd wouldn't find it by itself;
- enables and starts the service, and waits for it to answer. If it doesn't, it shows the last 20 lines of
  `journalctl -u music-id`.

```
Made the account music-id, which music-id runs as. It can touch nothing but its data and its program.
Put the program in /opt/music-id/music-id.

music-id is installed, and answering on http://127.0.0.1:7845.
Its data and its settings (music-id.json) are in /var/lib/music-id.
music-id status says how it's doing.
systemctl stop music-id, start and restart manage it, and journalctl -u music-id shows its log.
```

The unit runs music-id with most of the system out of reach: `ProtectSystem=strict`, `ProtectHome=yes`,
`PrivateTmp=yes`, `NoNewPrivileges=yes` and the rest are in the file. Because of that:

- home folders (`/home`, `/root`, `/run/user`) are hidden from the service, so the data folder and the downloads folder
  can't be in one, and install refuses them;
- a path with spaces, quotes, dollar or percent signs can't go in a systemd unit, so install refuses those too;
- a downloads folder of its own (`--downloads`) has to be one the `music-id` account can read.

The steps for setting it up by hand, without `service install`, are at the top of the unit file. On a machine without
systemd, install says so, and the unit is the guide to setting it up some other way.

## On Windows

From an administrator's prompt:

```
music-id.exe service install --downloads D:\music-id-data
```

| | |
|---|---|
| **The program** | goes in `C:\Program Files\Strongthium\music-id\music-id.exe` |
| **The data** | goes in `%ProgramData%\music-id`, readable only by Local System, administrators and the service, since `music-id.json` can hold the API key. A data folder given with `--data` is left as it is, and the service is let change it |
| **The service** | `music-id`, shown as **Strongthium music-id**. It starts with Windows, a little after the rest (delayed start), and runs as its own virtual account, `NT SERVICE\music-id`, which can change nothing but its data and its program. When it stops with an error, it's started again: after 5 seconds, 5 seconds, then a minute |
| **The downloads** | a downloads folder of its own (`--downloads`), such as music-id-fetch's, is one the service is let read |
| **Its log** | Event Viewer, under Windows Logs, Application, source **music-id** |

When it's done it says the same as on Linux, with `sc.exe stop music-id` and `sc.exe start music-id` (or Services,
`services.msc`) to manage it. If the service doesn't answer, it says how to run it by hand to see what's wrong.

## Installing again

Installing again stops the service that's there, keeps the data folder and its `music-id.json`, with the settings given
put in it, and puts the program and the service back. Give the same `--data` as the first time, if it was given then.

## Other computers

It answers this computer alone unless it's told otherwise, and it answers other computers only with an API key:

```
sudo music-id service install --listen '*:7845' --key 8d2f6c0e9a4b17f3
```

It then reminds you to open port 7845 in the firewall for the computers that use it. Every request sends the key in the
`X-Api-Key` header. See [Requests and answers](api.md#the-api-key).

## Updating

| | |
|---|---|
| **The running server** | a minute after it starts, and then once a day, it asks GitHub for the latest release, and reports a newer one in `GET /v1/status` and its log. With [`--auto-update`](settings.md) it installs it too, after checking it against the release's `SHA256SUMS`: as a service, it then stops, and systemd or Windows starts the new version; run by hand, it uses the new version from its next start |
| `music-id about` | says who makes it, the data's licenses, and whether there's a newer version |
| `music-id update` | downloads the newer version, checks it against the release's `SHA256SUMS`, and puts it in place of the program. It asks first, unless `--yes` is given |
| `music-id-fetch update` | the same for music-id-fetch on Linux. The window does it from its **About** page |

For the installed server, run `update` as root or as an administrator, since it replaces the program where it's
installed, then restart the service, which goes on running the old version until then:

```
sudo music-id update && sudo systemctl restart music-id
```

On Windows, from an administrator's prompt, `"C:\Program Files\Strongthium\music-id\music-id.exe" update`, then
`sc.exe stop music-id` and `sc.exe start music-id`.

## Taking it away

```
sudo music-id service uninstall          # Linux
music-id.exe service uninstall           # Windows, as administrator
```

It stops music-id, and takes away the service and the program (on Windows, a few seconds after it has finished, when
it's run from the installed program itself). Then it asks about the data folder, with the settings and the data built
from MusicBrainz and AcoustID: type `delete` to delete it as well, which can't be undone, or press Enter to keep it.
With `--yes`, or with nobody there to answer, it's kept, since the data takes hours to build again. A downloads folder
given with `--downloads` is never touched. On Linux, the `music-id` account goes with the data folder, or stays with it,
since it owns it; installing again picks both up as they are.

## Not tried on a real machine yet

These are tested only as far as can be done without changing the computer they run on:

- installing and taking away either service: the steps are checked in the tests, and the release workflow starts the
  Linux program on Fedora and reads its status, but `service install` itself hasn't been run;
- updating from a release, and `--auto-update` restarting an installed service: there's no release yet, so the tests
  use a made-up one;
- the server downloading MusicBrainz's next export itself: the tests serve it from a made-up server. The same code
  downloaded the real export in music-id-fetch.

[Contents](README.md) · [The command line](command-line.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
