<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › music-id.json

# music-id.json

The settings are in `music-id.json` in the data folder, under the same names as the switches. A switch wins over the
file for the run it's given to; `music-id settings` with switches, or `service install`, saves them in the file. The
first start writes the file, so that there's one to change.

```json
{
  "listen": "127.0.0.1:7845",
  "key": "",
  "downloads": "D:\\music-id-data",
  "acoustid-from": "https://strongthium-music-id.s3.bhs.io.cloud.ovh.net/",
  "refresh-days": [
    "wednesday",
    "saturday"
  ],
  "auto-update": false
}
```

A running music-id reads the file when it starts: restart it after changing the file (`systemctl restart music-id`, or
`sc.exe stop music-id` and `sc.exe start music-id`). The file can have comments and trailing commas; a name it doesn't
know is refused, with the reason, so that a misspelt setting isn't quietly ignored. On Linux the file is readable by its
owner alone.

## The settings

| Switch | In the file | | Default |
|---|---|---|---|
| `--data <folder>` | | the data folder, which has `music-id.json`, the data built, and its own downloads. For a service, it can't be the top of a drive | `%ProgramData%\music-id` on Windows; on Linux `/var/lib/music-id` as root, `~/.local/share/music-id` otherwise |
| `--downloads <folder>` | `downloads` | where the downloaded data sets are, laid out as music-id-fetch lays them out, so a folder music-id-fetch downloads into can be used. Such a folder is only read: music-id-fetch keeps it up to date. `--downloads default` goes back to the data folder's own | `downloads` in the data folder |
| `--acoustid-from <from>` | `acoustid-from` | where the AcoustID base comes from, published in music-id's own form with `music-id publish`, to start from; each day after it comes from AcoustID itself. An address (`https://example.org/music-id/`, where the published folder is) or that folder on this computer. `--acoustid-from none` replays AcoustID's own daily files from the downloads instead, and `--acoustid-from default` goes back to Strongthium's. A file written before Strongthium's copy was the default, without it or with `""`, keeps replaying the daily files, as it did. See [Publishing the AcoustID data](the-data.md#publishing-the-acoustid-data) | Strongthium's, `https://strongthium-music-id.s3.bhs.io.cloud.ovh.net/` |
| `--listen <address>` | `listen` | where it answers: `127.0.0.1:7845`, `[::1]:7845`, `localhost:7845` (both of this computer's addresses), an address of this computer's, or `*:7845` for every address | `127.0.0.1:7845` |
| `--key <key>` | `key` | an API key, 16 characters or more, letters, digits and punctuation without spaces. Every request then has to send it in the `X-Api-Key` header. `--key none` takes it away; in the file, `""` is no key | none |
| `--refresh-days <days>` | `refresh-days` | when to look for MusicBrainz's new export: day names (`wed` or `wednesday`), separated by commas, `daily`, or `never`. AcoustID is looked at every day whatever these are | `wed,sat` |
| `--auto-update [on\|off]` | `auto-update` | installs a new version by itself, rather than only reporting it in the status. `--auto-update` alone is on | off |

It won't answer other computers without a key: anything but `127.0.0.1`, `[::1]` or `localhost` needs `--key`, and it
says so and stops rather than start without one.

## Examples

```
music-id settings --downloads D:\music-id-data
music-id settings --listen '*:7845' --key 8d2f6c0e9a4b17f3
music-id settings --refresh-days sat
music-id settings --auto-update on
```

On Linux, for the installed service, `sudo music-id settings …` changes `/var/lib/music-id/music-id.json`; give
`--data` for a data folder somewhere else. A service's file can only be changed as root or as an administrator; on
Linux the file stays its folder's owner's, the `music-id` account's, so that the service can still read it.

← [The command line](command-line.md) · [Contents](README.md) · [The data](the-data.md) →

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
