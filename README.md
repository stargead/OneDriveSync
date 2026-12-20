# OneDriveSynch2

Version 2.0.0 — keeps a local folder in OneDrive using the Microsoft Graph API, in one of two modes:

| Mode | Selected with | What it does |
|---|---|---|
| **file** (default) | nothing, or `--mode file` | Bidirectional, real-time sync, file by file. |
| **zip** | `--mode zip` | Every 2 hours, zips the whole local folder with a password and uploads the zip. Keeps the newest 30 zips. |

The mode is chosen on the command line only; there is no `appsettings.json` key for it.

## How it works: file mode

Two watchers run concurrently. A shared lock ensures they never process changes at the same time, preventing race conditions.

### Local Watcher

Uses `FileSystemWatcher` to detect changes inside the local folder (including all subdirectories) in real time.

| Event | Behavior |
|---|---|
| **Created / Changed** | Fetch the OneDrive item's `lastModifiedDateTime`. Upload if local is newer. Log a `CONFLICT` warning if OneDrive is newer. Skip if timestamps are equal (within 2 s). |
| **Renamed / Moved** | PATCH the OneDrive item to its new name/location. If the destination is outside the watched folder, delete the OneDrive item instead. |
| **Deleted** | Delete the corresponding OneDrive item immediately. No timestamp check. |
| **Locked file** | Retry up to 5 times with a 2-second interval. Skip with a warning if the file is still locked after all retries. |

Changed/Created events are debounced by 500 ms so a file being written incrementally is only uploaded once.

After an upload, the local file's modification time is set to the OneDrive item's `lastModifiedDateTime` (the upload time), just as a download sets it to OneDrive's. A synced file therefore has the same timestamp on both sides, and the poller does not download a file that was just uploaded. If the file was written again during the upload, its timestamp is left alone so that change is uploaded too.

#### Startup scan

`FileSystemWatcher` only sees changes made while the app runs, so on startup the local watcher compares the local folder with the snapshot of the last sync (see below) to catch up on what happened while it was stopped:

| Local state at startup | Behavior |
|---|---|
| **New file**, or timestamp differs from the last sync | Queued like a Created/Changed event: upload if local is newer, `CONFLICT` if OneDrive is newer. |
| **Unchanged** since the last sync | Skipped (no Graph call). OneDrive-side changes are left to the poller. |
| **Missing**, but it existed locally at the last sync | Delete the OneDrive item, but only if it is unchanged on OneDrive since the last sync. If it was edited there, it is kept and the poller downloads it again. |

Safeguards: files that were never synced down (e.g. in a folder that used to be excluded) are never deleted from OneDrive; folders the scan cannot read are skipped; and if the local folder is completely empty, no OneDrive deletions are made (an unmounted drive looks the same as a deliberate "delete everything").

### OneDrive Poller

Periodically enumerates the remote OneDrive folder and reconciles it with the local folder. Change detection is driven by a persisted snapshot (stored in `~/.local/share/OneDriveSync/snapshot-{hash}.json`) that tracks each item by its OneDrive item ID.

| Change detected | Behavior |
|---|---|
| **Deleted** | Item ID no longer present in the remote scan → delete the local file. |
| **Moved** | Same item ID, different path → move the local file. If the destination already exists, keep the newer copy and log a conflict. |
| **Updated** | Same ID and path, `lastModifiedDateTime` changed → download if OneDrive copy is newer than the local file. |
| **Created** | Item ID not seen in the previous snapshot → download if OneDrive copy is newer than the local file (or if the local file does not exist). |

## How it works: zip mode

One-way backup: nothing is downloaded, and local files are never changed.

1. Every `Zip:IntervalMinutes` (default 120), all files under `Sync:LocalPath` (minus `Sync:ExcludePath`) are packed into one zip, encrypted with **AES-256** using `Zip:Password`. Folder structure, hidden files and file timestamps are kept. The zip is built in a temporary file under `~/.local/share/OneDriveSync/zip-tmp/`, which is deleted afterwards.
2. The zip is uploaded to `Zip:OneDrivePath` (or `Sync:OneDrivePath` when that is empty) as `{Zip:FilePrefix}_yyyyMMdd_HHmmss.zip` (local time), e.g. `backup_20261220_140000.zip`.
3. If the folder then holds more than `Zip:MaxFiles` (default 30) backups, the oldest are deleted.

Details:

- **Schedule across restarts:** on startup the next backup is timed from the newest backup already on OneDrive, so restarting the app does not create an extra backup. With no backup yet (or the last one older than the interval), it backs up right away.
- **Only its own backups are counted and deleted:** files whose names do not match `{prefix}_yyyyMMdd_HHmmss.zip` are left alone.
- **Unreadable files or folders** are skipped with a warning; the rest is still backed up. A file still being written is captured as it was when zipping reached it.
- **Empty local folder:** no backup is made (an unmounted drive would otherwise upload empty zips until every real backup had been rotated out).
- **Failures** are logged and retried after 10 minutes instead of a full interval.
- **Opening a backup:** AES-encrypted zips open in 7-Zip, WinRAR, PeaZip, Keka (macOS) and similar tools. The zip support built into Windows Explorer and macOS Archive Utility may not handle AES; use one of those tools instead.
- **Backup folder vs. file-mode folder:** keep `Zip:OneDrivePath` outside `Sync:OneDrivePath` if file mode also runs. Otherwise file mode downloads every backup into the local folder, and each new backup then contains all the earlier ones. Zip mode prints a warning at startup when `Zip:OneDrivePath` is set to `Sync:OneDrivePath` or a folder inside it.

---

## Prerequisites

1. **.NET 10 SDK** — [download](https://dotnet.microsoft.com/download)
2. **Azure AD app registration** with the following delegated permissions:
   - `Files.ReadWrite`
   - `User.Read`
   - `offline_access`

   Register the app at [portal.azure.com](https://portal.azure.com) → Azure Active Directory → App registrations. Add a **Mobile and desktop application** redirect URI of `https://login.microsoftonline.com/common/oauth2/nativeclient`. Copy the **Application (client) ID**.

---

## Configuration

Configuration is merged from three sources in order (later sources override earlier ones):

1. `appsettings.json` (shipped alongside the binary)
2. `appsettings.Local.json` (optional, git-ignored, for local overrides)
3. Environment variables prefixed with `ONEDRIVESYNCH2_`
4. Command-line arguments (highest priority)

### appsettings.json

```json
{
  "AzureAd": {
    "ClientId": "<your-app-client-id>",
    "TenantId": "consumers"
  },
  "Sync": {
    "LocalPath": "/path/to/local/folder",
    "OneDrivePath": "/RemoteFolder",
    "OneDrivePollIntervalSeconds": 60,
    "ExcludePath": ""
  },
  "Zip": {
    "OneDrivePath": "/Backups/Zips",
    "IntervalMinutes": 120,
    "MaxFiles": 30,
    "FilePrefix": "backup",
    "Password": ""
  }
}
```

| Key | Description |
|---|---|
| `AzureAd:ClientId` | Azure AD application (client) ID. |
| `AzureAd:TenantId` | `consumers` for personal accounts, `common` for personal + work, or a specific tenant GUID/domain. |
| `Sync:LocalPath` | Absolute path to the local folder to sync (file mode) or back up (zip mode). |
| `Sync:OneDrivePath` | Destination folder in OneDrive, relative to the drive root (e.g. `/Documents/Backup`). |
| `Sync:OneDrivePollIntervalSeconds` | File mode: how often (in seconds) to poll OneDrive for remote changes. Default: `60`. |
| `Sync:ExcludePath` | Comma-separated local paths (absolute or relative to `LocalPath`) to leave out, in both modes. |
| `Zip:OneDrivePath` | Zip mode: OneDrive folder for the backups, relative to the drive root. Optional: when empty, `Sync:OneDrivePath` is used. Precedence: `--zip-remote`, then `Zip:OneDrivePath`, then `--remote` / `Sync:OneDrivePath`. |
| `Zip:IntervalMinutes` | Zip mode: minutes between backups. Default: `120`. |
| `Zip:MaxFiles` | Zip mode: backups to keep in the backup folder; older ones are deleted. Default: `30`. |
| `Zip:FilePrefix` | Zip mode: backup file name prefix. Default: `backup`. |
| `Zip:Password` | Zip mode: password for the zips. **Required** in zip mode. Prefer `appsettings.Local.json` or the `ONEDRIVESYNCH2_Zip__Password` environment variable over a file you might share. There is deliberately no command-line option for it, since arguments are visible to other users in the process list. |

### Command-line options

```
Usage: onedrivesynch2 [options]

Options:
  --mode <file|zip>    file: bidirectional file-by-file sync (default).
                       zip:  periodic password-protected zip backup of the
                             local folder (password: Zip:Password in appsettings).
  --local <path>       Local folder to sync / back up.
  --remote <path>      OneDrive folder (drive-root relative).
  --clientid <guid>    Azure AD application (client) ID.
  --tenant <id>        Azure AD tenant (default: consumers).
  --interval <sec>     File mode: OneDrive poll interval in seconds (default: 60).
  --exclude <paths>    Comma-separated local paths to exclude.
  --zip-remote <path>  Zip mode: OneDrive folder for the backups (default: --remote).
  --zip-interval <min> Zip mode: minutes between backups (default: 120).
  --zip-max <n>        Zip mode: backups to keep on OneDrive (default: 30).
  -h, --help           Show this help.
```

CLI arguments override `appsettings.json`. Examples:

```bash
# File mode (default)
onedrivesynch2 --local ~/Documents --remote /Backup --interval 30

# Zip mode: password from the environment, backups every hour, keep 48
ONEDRIVESYNCH2_Zip__Password='...' onedrivesynch2 --mode zip --zip-remote /Backup/Zips --zip-interval 60 --zip-max 48
```

---

## Authentication

On first run the tool prints a device code and a URL. Open the URL in any browser, enter the code, and sign in with your Microsoft account. The authentication record and token are cached in:

```
~/.local/share/OneDriveSync/auth-record.json   (shared with OneDriveSync v1)
```

Subsequent runs reuse the cached token silently.

---

## Running

```bash
cd OneDriveSynch2
dotnet run
```

Or build and run the binary directly:

```bash
dotnet publish -c Release -o out
./out/onedrivesynch2
```

Press **Ctrl+C** to stop both watchers gracefully.

---

## Console output

| Color | Meaning |
|---|---|
| Green | File uploaded / watcher started |
| Cyan | File downloaded / moved locally |
| Red | File deleted (local or remote) / error |
| Yellow | Conflict detected / locked file skipped |
| Grey | Status / informational |

---

## Conflict handling

A **conflict** occurs when a local file change is detected but the OneDrive copy has a newer `lastModifiedDateTime`. In this case the tool logs a warning and does **not** overwrite the remote copy:

```
CONFLICT subdir/report.docx — OneDrive copy is newer; not uploading.
```

Resolve the conflict manually (e.g. rename one copy, then save again to trigger a fresh upload).

---

## Persisted state

| File | Purpose |
|---|---|
| `~/.local/share/OneDriveSync/auth-record.json` | Cached OAuth2 authentication record (shared with v1). |
| `~/.local/share/OneDriveSync/snapshot-{hash}.json` | OneDrive folder snapshot used by the poller to detect changes between polls, and by the local watcher's startup scan. Each entry also records whether the file existed locally. One file per local+remote path pair. |

---

## Exit codes

| Code | Meaning |
|---|---|
| `0` | Clean exit. |
| `1` | Configuration error (missing or invalid options). |
| `2` | Authentication failed. |
| `3` | Permission denied on local filesystem. |
| `4` | Local folder not found. |
| `5` | Unexpected error. |
| `130` | Cancelled by Ctrl+C (SIGINT). |
