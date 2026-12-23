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

## Test

`tests\smoke.cmd [\\server\share]` serves a temp folder over WebDAV/SFTP/FTP with rclone and runs
the engine against it. With WinFsp installed it also does a real mount, write and unmount.
