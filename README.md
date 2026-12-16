# Remind Me

A personal-use Windows app for Apple Reminders, with a native WinUI 3 interface,
local SQLite cache, Windows notifications, and an optional always-on-top mode.

**Unofficial preview:** Apple does not provide a public Windows Reminders API.
This app uses PyiCloud and Apple's private web services, which can change without
notice. It is not affiliated with Apple. Keep a backup of important reminders.

## Download and run

Download a ZIP from [Releases](https://github.com/burkeholland/remind-me/releases):

| Your Windows PC | Download |
|---|---|
| Intel or AMD | `RemindMe-<version>-win-x64.zip` |
| Snapdragon / ARM64 | `RemindMe-<version>-win-arm64.zip` |

1. Use Windows 11 24H2 or newer. This is the supported version. The project
   technically targets Windows 10 version 1809 (build 17763) and later, but
   older versions aren't supported. The ARM64 download needs Windows 11, because
   Windows 10 on ARM can't run the x64 worker.
2. Extract **the entire ZIP** into a folder you want to keep.
3. Open `RemindMe\Reminders.App.exe`.
4. Sign in to your Apple account in the app, then enter Apple's verification code.

The download includes .NET, Windows App SDK, Visual C++ runtime DLLs, and an x64
Python worker. You do not need to install Python or .NET. On ARM64, the interface
runs natively and Windows runs the x64 worker through emulation.

These portable preview builds are **unsigned**, not Store-certified installers.
Windows SmartScreen or your organization's policies may warn about or block
them. No certificate needs to be installed; do not disable device protection.
SHA-256 checksum files are included with each release.

Closing the window keeps the app syncing in the system tray. Use the tray's
**Exit** command to stop it. To update, exit the app and extract the new download
to a new folder. Your local settings and cache are stored separately and remain
available. Sign in separately on each PC; passwords and sessions are not bundled
in the download or transferred between machines.

## Features

- Existing private Apple Reminders lists
- Create, edit, complete, reopen, and delete ordinary reminders
- Search titles and notes in the local cache
- Due dates and times, exact-date calendar, quick date presets, priority, and flags
- Offline queued edits and explicit pending, failed, and conflict states
- Background refresh while the app or tray process is running
- Notifications for timed reminders that become due during the current app run
- Collapsible sidebar and responsive layout, down to 400 by 560 logical pixels
- Pin the window on top to switch to a compact Today list with quick add;
  unpin to return to the full view

Shared lists, list management, attachments, subtasks, location triggers,
recurrence editing, and unreadable CRDT text are not supported for editing.
Unsupported structures remain read-only rather than being flattened or lost.
The app does not show a backlog of notifications when launched.

## Account data and sync

- Remembered passwords use the current user's Windows Credential Manager.
- Authentication sessions and cookies are encrypted using user-bound Windows DPAPI.
- Cached reminders are stored in account-scoped SQLite files.
- Worker communication uses redirected stdin/stdout, not a local HTTP server.
- Logs exclude passwords, verification codes, and raw Apple authentication responses.
- Sign-out refuses pending work, then removes this app's remembered password,
  encrypted session, and account cache. It does not sign out Apple's other devices.

Local data lives under `%LOCALAPPDATA%\iCloudRemindersWindows`.

The native app owns the cache and mutation outbox. Writes include Apple's record
change tag; an ambiguous create is not blindly repeated. Conflicts offer
**Keep Apple version** or **Reapply local** after reading the current Apple record.
Network failures use bounded backoff, and required reauthentication pauses sync.

PyiCloud is pinned to `2026.11.2`. The worker verifies source fingerprints and
applies a process-local persistence patch before authentication so upstream
plaintext session and cookie writes cannot reach disk. Updating PyiCloud requires
reviewing that patch again; bypassing the version check is not supported.

## Build from source

Build requirements:

- Windows 11, .NET SDK 10.0.404, and x64 Python 3.12
- Visual Studio 2022 C++ Build Tools, including the x64 and ARM64 redistributables
  when building downloads for both architectures
- Windows App SDK 2.7 / Visual C++ runtime for framework-dependent developer builds

Create the worker environment from the repository root, using an **x64** Python
installation even on ARM64:

```powershell
py -3.12 -m venv .venv-x64
.\.venv-x64\Scripts\python.exe -m pip install -r worker\requirements-lock.txt
dotnet build src\Reminders.App\Reminders.App.csproj -p:Platform=ARM64
dotnet run --project src\Reminders.App\Reminders.App.csproj -a arm64
```

For x64 builds, use `-p:Platform=x64` and `-a x64`.
On a managed development machine, use your approved package proxy. Internal
package-feed addresses must not be committed.

Build portable downloads:

```powershell
.\scripts\Build-Release.ps1 -Version 0.1.0
```

The script builds both architectures, bundles the worker and runtimes, checks
the worker offline without accessing credentials, preserves third-party
notices, and creates ZIPs and SHA-256 files under `artifacts\release\0.1.0`.
Use `-Architecture x64` or `-Architecture arm64` to build one download.
Existing staging folders are rejected rather than overwritten.
Publishing a GitHub release (for example, tag `v0.1.2`) runs CI, which builds
both ZIPs with that version and attaches them to the release automatically.
Official downloads use standalone CPython 3.12.16; CI installs that same runtime
with uv rather than relying on an older python.org Windows installer.

Run tests:

```powershell
.\.venv-x64\Scripts\python.exe -E -s -B -m unittest discover -s tests -v
dotnet test tests-dotnet\Reminders.Tests\Reminders.Tests.csproj
```

The GitHub Actions build checks tests and builds both portable downloads.
Do not run upstream examples or live-write probes against real reminders
without explicitly choosing and approving a disposable test item.

See [third-party notices](THIRD-PARTY-NOTICES.md) for bundled component licenses.
