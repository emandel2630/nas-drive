# NasDrive

A small, ad-free Windows tray app that shows a NAS as a drive letter.

| Type | How it is mounted |
| --- | --- |
| Windows share (SMB) | Windows' built-in SMB client. Nothing extra to install; fastest on a local network. |
| WebDAV, SFTP, FTP/FTPS | [rclone](https://rclone.org) with a local read/write cache, through the [WinFsp](https://winfsp.dev) driver. NasDrive offers to fetch both the first time such a drive is connected (WinFsp needs administrator permission once). |

## Build and install

Double-click `build.cmd`, or run `build.cmd install` to also copy the app to
`%LOCALAPPDATA%\NasDrive` and add a Start Menu shortcut. It uses the C# compiler that ships with
Windows, so no SDK is needed.

## Use

- **Add...** a drive, pick the type, enter the address and login, **Test connection**, **Save**.
- Closing the window keeps drives connected; the app lives in the tray. **Exit** is in the tray menu.
- **Start with Windows** starts it hidden and reconnects drives marked "Connect automatically".
- **Refresh** (WebDAV/SFTP/FTP) drops cached folder listings; otherwise changes made from other
  devices appear within 5 minutes.

Settings live in `%LOCALAPPDATA%\NasDrive\drives.json`. Passwords are encrypted with Windows DPAPI
for the current user and are never written to a command line. Logs are in `logs\`, the file cache
in `cache\` (limit configurable per drive, default 10 GB).

## Folder sync

The **Folder sync** tab shows this whole PC on the left: your folders, disks and WSL. Tick a folder to keep it on the NAS;
untick something inside it to leave that out. **Compare** lists what differs, side by side, with an arrow for each file
(click it to skip that file). Nothing changes until you press **Synchronize**. Each ticked folder has its own
**Settings...**: where it goes, how, when, and what to leave out.

| How | What happens |
| --- | --- |
| Copy | New and changed files go to the NAS. Nothing is ever removed from it. |
| Mirror | The NAS folder is kept identical, so files removed here are removed there. |
| Two-way | Changes and removals travel both ways. If both sides changed, both versions are kept. |

- A schedule starts only after you have synchronized once by hand with the same settings. A scheduled run stops and asks if it would remove more than 20 files and over a quarter of the folder.
- **Removed files** are moved to `_Removed by NasDrive` on the NAS (or `%LOCALAPPDATA%\NasDrive\removed` on the PC)
  and deleted after 30 days. An ordinary update of a file replaces the older version without keeping it.
- **Left out by default:** `node_modules`, caches, build output, Python environments, system and temporary files.
  Add your own rules, or tick folders and file types from a list.
- **Git:** history, branches and worktrees are never copied. A project is copied only while its main branch is
  checked out; on any other branch its NAS copy stays as it was.
- These rules apply to what NasDrive copies. Files you or another program put on the drive directly are not filtered;
  **Tidy NAS > Find clutter** finds them afterwards.

**Suggestions** rates folders on this PC and in running WSL distributions as worth copying or not. **Ask Claude** adds a
second opinion if [Claude Code](https://claude.com/claude-code) is installed in Windows or WSL: it sends folder names and
locations, sizes, file types, file counts and dates, never file names or contents. **Free up space** compares both copies
byte for byte and removes only identical ones from the PC. It refuses mirrored, two-way and cloud-synced folders and
code projects, where that would lose something.

**Tidy NAS** sorts the top of the drive into a few folders (with undo) and finds clutter that is already there.

### Changing settings from a script or an assistant

With NasDrive running, `NasDrive.exe --ctl -` reads one JSON command from standard input and prints a JSON answer:

```
{"do":"list"}
{"do":"add", "local":"C:\\Users\\me\\Pictures", "nas":"Photos\\Me", "mode":"copy", "everyMinutes":1440, "leaveOut":["*.iso","\\Raw\\"]}
{"do":"set", "name":"Pictures", "mode":"mirror"}
{"do":"compare", "name":"Pictures"}     {"do":"sync", "name":"Pictures"}     {"do":"remove", "name":"Pictures"}
{"do":"folders", "folders":["Work","Personal","Archive"]}
```

`add` and `set` also take `code` (`main`, `skip`, `any`), `skipDev`, `skipSystem`, `maxFileMb` and `newName`. `remove` only
forgets the sync, never files. `sync` is refused until you have pressed **Synchronize** once with the same settings, and
whenever the removal warning applies. Only your own Windows account can use this.

### WSL

Tick folders under **Linux (WSL)**. Linux links and special files are skipped, and permissions are
not kept. Connected drives also appear inside running distributions, `Z:` as `/mnt/z`; turn that off in the drive's settings.

## Test

`tests\sync.cmd [NAS folder] [PC folder]` tests the sync, suggestion and tidy rules in temporary folders.


`tests\smoke.cmd [\\server\share]` serves a temp folder over WebDAV/SFTP/FTP with rclone and runs
the engine against it. With WinFsp installed it also does a real mount, write and unmount.
