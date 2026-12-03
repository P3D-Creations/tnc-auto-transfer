# Heidenhain TNCcmd Automatic File Transfer

> **Version:** 1.12.0 | **Date:** 2026-12-03 | **Author:** [Xander Luciano](https://notes.xanderluciano.com/heidenhain-tnccmd-auto-transfer)
>
> **Installing on a shop PC?** Run `releases\TNCWatcher-Setup.exe` — see [Installing](#installing-windows-service--tray-monitor). Nothing needs to stay in the project folder afterwards.

Scripts for automatically sending files to Heidenhain CNC controllers over the network.

Drop an NC program into a watched folder and it is uploaded to the machine automatically. Version 1.6.0 adds unattended **Windows service** operation, a **system-tray monitor** with desktop notifications, and a set of reliability fixes so it can run 24/7 on a shop-floor PC.

---

## Changelog

| Version | Date | Changes |
|---------|------|---------|
| 1.12.0 | 2026-12-03 | **Standalone Windows installer** (`TNCWatcher-Setup.exe`): program files in `C:\Program Files\TNCWatcher`, this PC's settings/NAS credential/logs in `C:\ProgramData\TNCWatcher`, so an install no longer depends on the project folder; imports settings and log history from an older project-folder install; **update detection** — the tray checks a configurable project folder for a newer build and installs it; Start Menu shortcuts and an Apps & Features uninstall entry. The watcher ships with **no site-specific defaults** (blank machine IP / watch folder) and idles with a "not configured" message until they are set. Tray settings saves now keep config keys the dialog does not show. |
| 1.7–1.11 | 2026-08 – 10 | STOCK/PART/FIXTURE **STL transfer** with decimation to the control's 20k-triangle limit, fixture clearance shrink and plane cut, watertight/fold repair; size-stability settle gate for the post's transient program copies; standalone programs no longer stall on leftover program folders. See `docs/`. |
| 1.6.1 | 2026-07-02 | **Fixed the tool-table destination path** (`TNC:\\table\\` → `TNC:\table\`), which was silently breaking the pre-transfer **backup**; added a dedicated **`ToolTables` folder** inside the watch folder (any file dropped there is sent as a tool table, never to the NC-program location) with **backups kept in its `Backups` subfolder**, both excluded from normal watching; added tool-table controls to the tray **Settings** dialog (Merge/Overwrite, open folder, browse-and-send) |
| 1.6.0 | 2026-07-02 | Runs as a **Windows service** at boot (no login required); **system-tray monitor** with desktop toast notifications, settings GUI, live-log viewer, and "last sent file" status; fixed a transfer **hang** when the machine was unreachable (async I/O with a hard timeout); watcher **auto-recovery** from NAS/network drops plus a fallback rescan and heartbeat; distinct handling for **machine-unreachable vs. file-locked** retries; **DPAPI-encrypted NAS authentication** so the service can run as LocalSystem and still reach a network share; **JSON config overrides** editable from the tray; 3-hour service auto-restart safety net; log rotation |
| 1.5.0 | 2026-03-23 | Tool-table routing to `TNC:\table\` with Merge or Overwrite modes and automatic timestamped backups |
| 1.2.0 | 2026-03-21 | Added support for subdirectories, UNC paths, and overwriting existing programs on the machine |
| 1.1.0 | 2026-03-16 | Added dual watcher modes (Synchronous/Asynchronous), fixed event handling reliability, improved code structure |
| 1.0.0 | 2026-03-12 | Initial release with folder watcher and batch file scripts |

> **Upgrading from 1.1.0?** The folder watcher still runs standalone exactly as before — just double-click or run the `.ps1`. Everything in 1.6.0 (service, tray, notifications) is optional and layered on top. See [Running as a Windows Service](#installing-windows-service--tray-monitor) and [System Tray Monitor](#system-tray-monitor).

---

## What is TNCcmd?

**TNCcmd** is a command-line tool included with Heidenhain's free **TNCremo** software package. It allows automated file transfers between a PC and Heidenhain CNC controllers over the network.

### Supported Controllers
- TNC 320, TNC 620, TNC 640
- iTNC 530
- TNC 426, TNC 430
- Other Heidenhain controls with network capability

### Protocol
- **LSV2** (over TCP/IP, default port 19000)
- Binary and ASCII transfer modes supported

---

## Prerequisites

### 1. Install TNCremo (Free)

Download from Heidenhain:
- **Official download**: https://www.heidenhain.com/products/cnc-controls/software/tncremo
- Create a free account if required
- During installation, TNCcmd.exe is included automatically
- Default install location: `C:\Program Files (x86)\HEIDENHAIN\TNCremo\`

### 2. Network Connectivity

- CNC machine must be on the same network as your PC
- Machine needs a configured IP address
- Firewall must allow TCP port 19000 (LSV2 protocol)

### 3. CNC Controller Requirements

- Controller must have network option enabled
- DNC (Remote Data Transfer) must be activated
- Check with your machine manufacturer if unsure

---

## Quick Start

1. Download both scripts below
2. Edit the configuration variables at the top (machine IP, folders)
3. Create a `WatchFolder` subfolder next to the script
4. Run the PowerShell script — it watches for new files and auto-uploads them

---

## Script 1: PowerShell Folder Watcher (Recommended)

**Best for**: Continuous automated monitoring

### Features

- **Two watcher modes** — choose the best approach for your environment:
  - **Asynchronous (default)**: Non-blocking, handles rapid file creation, uses event queue
  - **Synchronous**: Simple and reliable, blocks during file transfer
- Watches a folder in real-time for new files
- Automatically transfers files as soon as they appear
- **Subdirectory mirroring** — watch subfolders and recreate the same folder tree on the controller (creates remote directories as needed)
- **UNC / network-share watch folders** (e.g. a NAS path) supported
- **Overwrite existing programs** on the control (`$DeleteBeforeTransfer`)
- **Tool-table routing** — files named `tool.t` (or anything dropped in the **`ToolTables`** folder) are sent to `TNC:\table\` with Merge or Overwrite handling. A timestamped backup of the current remote table is downloaded first (into `ToolTables\Backups`). See [Tool Tables](#tool-tables)
- **Retry logic** — if the file is locked on the controller, retries up to 150 times (30s intervals)
- **Machine-unreachable handling** — if the machine is off/unreachable, the file stays queued and transfers automatically once it returns (instead of failing), with a hard per-operation timeout so the script can never hang
- Handles file locking (waits for files to finish copying)
- Optional: Delete source files or move to "Processed" folder
- Failed transfers moved to "Failed" folder after max retries
- Handles duplicate filenames (adds timestamp)
- Detailed logging with automatic rotation at 10 MB
- Processes existing files on startup

### New in 1.6.0 — Unattended operation

- **Runs as a Windows service** at boot, before any user logs in — see [Running as a Windows Service](#installing-windows-service--tray-monitor)
- **System-tray monitor** with desktop toast notifications (transfer complete / machine unreachable / file locked), a settings GUI, a live-log viewer, and a "last sent file" readout — see [System Tray Monitor](#system-tray-monitor)
- **Authenticated NAS access** via a Windows DPAPI-encrypted credential, so the service can reach a login-protected network share while running as LocalSystem — see [NAS / Network-Share Authentication](#nas--network-share-authentication)
- **Self-healing** — recreates the folder watcher if the NAS connection drops, rescans every 5 minutes as a safety net, logs a periodic heartbeat, and is auto-restarted every 3 hours as a belt-and-suspenders guard against hangs

### Watcher Mode Selection

At the top of the script, set the `$WatcherMode` variable:

```powershell
$WatcherMode = "Asynchronous"  # Options: "Synchronous" or "Asynchronous"
```

| Mode | Pros | Cons | Best For |
|------|------|------|----------|
| **Asynchronous** | Non-blocking, handles rapid file drops, won't miss files during transfers | Slightly more complex | Production environments, frequent file drops |
| **Synchronous** | Simple, reliable, no scope issues | Blocks during transfer (can't detect new files while transferring) | Infrequent file drops, simple setups |

### Configuration

Edit these variables at the top of the script:

```powershell
$WatcherMode = "Asynchronous"          # "Synchronous" or "Asynchronous"
$MachineIP = "192.168.1.100"           # Your machine's IP address
$WatchFolder = ".\WatchFolder"         # Folder to watch (relative, absolute, or a UNC \\NAS\share path)
$DestinationFolder = "TNC:\"           # Destination on CNC machine. Watched subdirectories are mirrored here.
$FileFilter = "*.*"                    # File types to watch
$IncludeSubdirectories = $true         # Watch subfolders and mirror their structure on the controller
$DeleteBeforeTransfer = $true          # DEL existing file on the control before PUT (clean overwrite)
$MoveToProcessedFolder = $true         # Move files after successful transfer
$MoveToFailedFolder = $true            # Move files to Failed after max retries

# Timeouts
$ConnectionTimeout = 30                # Seconds for quick ops (DEL, MKDIR, connection test)
$TransferTimeoutSeconds = 600          # Seconds for a PUT/GET before TNCcmd is killed and retried

# Retry settings (locked files on controller, or machine temporarily unreachable)
$MaxRetries = 150                      # Maximum retry attempts
$RetryDelaySeconds = 30                # Seconds between retries

# Tool-table routing (optional)
$ToolTableFiles = @("tool.t")          # Filenames always treated as tool tables (any location)
$ToolTableFolder = "ToolTables"        # Subfolder (in the watch folder) for tool tables; backups go in its \Backups
$ToolTableDestination = "TNC:\table\"  # Where tool tables are sent on the CNC
$ToolTableTransferMode = "Merge"       # "Merge" (needs TNCcmdPlus + Option 18) or "Overwrite"

# NAS credential (optional) — see "NAS / Network-Share Authentication"
$NASCredentialFile = ".\service\nas-credential.bin"
```

> **Tip:** When running as a service, you don't have to edit the script for the common settings — machine IP, folders, filter, retries, and timeouts can be changed from the tray **Settings** dialog, which writes a `TNCWatcher-Config.json` file that overrides the values above.

### Folder Structure

```
WatchFolder/
├── (incoming files)      # Drop files here
├── Processed/            # Successful transfers go here
└── Failed/               # Failed after max retries
```

### Usage

```powershell
# Option 1: Right-click > Run with PowerShell

# Option 2: From PowerShell command line
.\TNCcmd-FolderWatcher.ps1

# Option 3: If execution policy blocks it
powershell -ExecutionPolicy Bypass -File "C:\path\to\TNCcmd-FolderWatcher.ps1"
```

### The Script: TNCcmd-FolderWatcher.ps1

The full script is [`TNCcmd-FolderWatcher.ps1`](TNCcmd-FolderWatcher.ps1) in this repository — open it directly to read or edit. All settings are in the `CONFIGURATION` block at the top; see the [Configuration](#configuration) reference above for the commonly-changed values.

---

## Script 2: Simple Batch File Alternative

**Best for**: Manual transfers or scheduled tasks (runs once and exits)

### The Script: TNCcmd-SendFile.bat

See [`TNCcmd-SendFile.bat`](TNCcmd-SendFile.bat) in this repository. Edit the `CONFIGURATION` block at the top (machine IP, source folder, destination), then double-click to run or schedule it with Task Scheduler.

---

## TNCcmd Command Reference

### Basic Commands

```bash
# Connect to machine
TNCcmd.exe CONNECT -I 192.168.1.100

# Upload file to machine
TNCcmd.exe PUT "C:\file.h" "TNC:\file.h" -I 192.168.1.100

# Upload with binary mode (recommended)
TNCcmd.exe PUT "C:\file.h" "TNC:\file.h" /b -I 192.168.1.100

# Download file from machine
TNCcmd.exe GET "TNC:\file.h" "C:\file.h" -I 192.168.1.100

# Create directory on machine
TNCcmd.exe MKDIR "TNC:\MyFolder" -I 192.168.1.100

# List files on machine
TNCcmd.exe DIR "TNC:\*.*" -I 192.168.1.100
```

### Command-Line Options

| Option | Description |
|--------|-------------|
| `-I <IP>` | Machine IP address |
| `-P <port>` | Port number (default 19000) |
| `/b` | Binary transfer mode (recommended) |
| `/c` | Convert NC programs (.H, .I) during transfer |
| `-C <name>` | Connection name from TNCremo |

### Machine Paths

The CNC machine uses paths starting with `TNC:\`:
- `TNC:\` - Root directory
- `TNC:\nc_prog\` - Common program folder
- `TNC:\table\` - Tables folder
- `TNC:\Programs\` - Another common location

**Note**: Path structure varies by controller model and configuration.

---

## Common File Types

| Extension | Description |
|-----------|-------------|
| `.H` | Heidenhain conversational NC program |
| `.I` | ISO/DIN NC program |
| `.T` | Tool table |
| `.D` | Datum/fixture table |
| `.TCH` | TNCguide technology data |

---

## Troubleshooting

### "TNCcmd.exe not found"
- Install TNCremo from the Heidenhain website
- Check the installation path in the script configuration

### "Connection timeout" or "Cannot connect"
1. Verify machine IP address is correct
2. Ping the machine: `ping 192.168.1.100`
3. Check firewall allows port 19000
4. Verify machine's network settings
5. Ensure DNC option is enabled on controller

### "Access denied" or "File locked" errors
- The PowerShell script will automatically retry for up to 75 minutes (150 attempts × 30 seconds)
- Machine may require DNC to be enabled manually
- Check machine's security/access settings
- Some operations require the machine to be in specific mode

### Files not transferring
- Check file extensions match the filter
- Verify source files aren't locked by another program
- Check the log file for error details

### PowerShell script won't run
```powershell
# Allow script execution (run as Administrator)
Set-ExecutionPolicy -ExecutionPolicy RemoteSigned -Scope CurrentUser

# Or run with bypass
powershell -ExecutionPolicy Bypass -File ".\TNCcmd-FolderWatcher.ps1"
```

### File watcher doesn't detect pasted files (v1.0.0 issue)
**Fixed in v1.1.0** — The original async event handler had scope issues that could cause it to miss events. Solutions:
1. **Upgrade to v1.1.0** (recommended)
2. Set `$WatcherMode = "Synchronous"` for simpler event handling
3. Use the new async queue mode (default in v1.1.0) which properly decouples detection from processing

### Tray toast notifications don't appear
- These are self-drawn windows, so they work even when Windows notifications are turned off. Confirm the tray app is running (status dot in the notification area) and preview with `TNCWatcher-Tray.exe --toasttest`.
- Toasts appear on the **primary** monitor, bottom-right. On a multi-monitor setup, check the monitor that has the clock/notification area.

### Service (TNCWatcher) won't start
- **Watch folder is on a NAS:** the service can't reach the share. Store a NAS credential with `service/Set-NASCredential.cmd`, or run the service as your own user with `service/Set-TNCWatcherAccount.cmd`.
- **Used the "run as my user" option and later changed your Windows password:** re-run `service/Set-TNCWatcherAccount.cmd` with the new password. (Not needed if you used the DPAPI NAS-credential method — that's unaffected by Windows password changes.)
- **Log says "NOT CONFIGURED":** open the tray icon → *Settings* and set the machine IP and watch folder.
- Check the log via Start Menu → *TNCWatcher Live Log*, or `C:\ProgramData\TNCWatcher\logs\service-console.log` for fatal startup errors.
- **Service shows "Paused":** NSSM pauses a service whose script keeps exiting immediately (e.g. the script file was moved or deleted). Re-run `TNCWatcher-Setup.exe` to repair it.

### A file is stuck "Waiting to retry"
- If the toast/log says **locked on controller**, the program is open or the machine is in **Running** mode — set it to **Manual** or close the program on the control to free it. The file transfers automatically once it's free.
- If it says **machine unreachable**, the control is off or off the network; the file will send itself when the machine returns. No action needed.

### Tool-table merge fails, or no backup appears
- **Merge mode** requires **TNCcmdPlus** (USB dongle) + **Option 18 HEIDENHAIN DNC**. Without it, `PUT /m` isn't supported and the transfer fails safely (the remote table is left untouched). Switch `$ToolTableTransferMode` to **Overwrite** if you don't have TNCcmdPlus.
- Backups are saved to `ToolTables\Backups` before each send. If none appear, confirm the machine is reachable (the backup is a download from the control) and that `TNC:\table\` is the correct destination for your controller. (In v1.6.1 a path-formatting bug that silently broke the backup download was fixed.)

---

## Installing (Windows service + tray monitor)

For unattended shop-floor use the watcher runs as a Windows **service**: it starts at boot, runs with no user logged in, and stays available to everyone as long as the PC is on. One installer sets everything up.

### Install

1. Copy **`releases\TNCWatcher-Setup.exe`** to the PC (or run it from the project folder) and double-click it. It asks for admin rights once.
2. Review the window and click **Install**. Setup:
   - Copies the program to **`C:\Program Files\TNCWatcher`** and keeps this PC's own data — settings (`TNCWatcher-Config.json`), the NAS credential and the logs — in **`C:\ProgramData\TNCWatcher`**. Updates replace the program files and never touch the data.
   - Registers the **TNCWatcher** service with a bundled copy of [NSSM](https://nssm.cc/): **starts at boot** (delayed, so the network/NAS is up first), **auto-restarts** if the script ever exits, plus a scheduled task **`TNCWatcher-3h-Restart`** as a safety net against hangs.
   - Adds Start Menu shortcuts (*TNCWatcher Monitor*, *Settings*, *Live Log*, *Uninstall*) and an **Apps & Features** entry, and starts the tray monitor.
   - Starts the service and checks the log for the new version's startup banner.
3. On a fresh PC the tray opens **Settings** by itself: enter the machine IP, watch folder and (if needed) the NAS credential. Until then the service idles and logs *NOT CONFIGURED*.

Nothing in the installed copy refers back to the project folder, so the project can be moved, renamed, edited or deleted without affecting a running installation. The installer itself contains nothing specific to any PC.

**Upgrading from an older project-folder install** (service running scripts straight out of the project folder): just run the setup. It finds the old service's folder and imports its settings, NAS credential and log history (older logs go to `logs\legacy`), then points the service at the installed copy. Use **Add folder…** (or `/import "<folder>"`) to import from another location. Existing data in ProgramData is never overwritten.

Restarts are safe: any file that hasn't transferred yet stays in the watch folder and is picked up again on startup.

### Updates

In tray **Settings → Update source folder**, choose a folder that holds this project (a clone or a synced copy). Every 30 minutes, and whenever the setting changes, the tray reads `releases\latest.json` there; when it lists a higher version than the installed one, a toast appears and the tray menu offers **Install update vX**. Clicking it copies the setup into a temp folder, checks its SHA-256, and runs it with `/update` (one admin prompt) — the service is stopped, replaced, restarted, and the tray comes back. If the source folder is moved or unreachable, the menu just says so; the installation keeps working.

### Building the installer

Run **`installer\Build-Installer.cmd`** (C# compiler that ships with Windows — no SDK). It compiles the tray app, the STL converter and the setup, and writes:

- `releases\TNCWatcher-Setup-<version>.exe` and `releases\TNCWatcher-Setup.exe` (same file, stable name)
- `releases\latest.json` — version, file name and SHA-256 that installed trays compare against

The version comes from the **`VERSION`** file. Installed copies only offer an update when that number goes **up**, so bump it to publish a change. `build\` and `releases\` are not committed to git.

### Setup command line

| Command | Effect |
|---------|--------|
| `TNCWatcher-Setup.exe` | Interactive install / upgrade |
| `TNCWatcher-Setup.exe /update` | Unattended upgrade with a progress window (what the tray uses) |
| `TNCWatcher-Setup.exe /silent` | No UI; exit code 0 = success |
| `TNCWatcher-Setup.exe /import "<folder>"` | Also import settings/credential/logs from an older install (repeatable) |
| `TNCWatcher-Setup.exe /uninstall` | Remove service, task, shortcuts and program files; **keeps** `C:\ProgramData\TNCWatcher` |
| `TNCWatcher-Setup.exe /uninstall /purge` | Also delete settings, credential and logs |
| `TNCWatcher-Setup.exe /testroot "<folder>"` | Test install into a folder without admin rights (no service/registry) |

Setup writes its own log to `C:\ProgramData\TNCWatcher\logs\setup.log`.

### If the watch folder is on a NAS

A service running as **LocalSystem** authenticates to the network as the *computer* account, which many NAS boxes reject. Two options:

- **Recommended:** leave the service as LocalSystem and store a NAS login for it in tray **Settings** (or run `Set-NASCredential.cmd` from `C:\Program Files\TNCWatcher`) — see [NAS / Network-Share Authentication](#nas--network-share-authentication). This is unaffected by Windows password changes.
- **Alternative:** run the service as your own Windows user — run **`Set-TNCWatcherAccount.cmd`** in `C:\Program Files\TNCWatcher`. You must re-run it whenever your Windows password changes, or the service will fail to start. (Upgrades keep the service account.)

### Helper scripts (installed in `C:\Program Files\TNCWatcher`)

| Script | Purpose |
|--------|---------|
| `Set-NASCredential.cmd` | Store/replace the DPAPI-encrypted NAS credential and restart the service |
| `Set-TNCWatcherAccount.cmd` | Run the service as a specific Windows user instead of LocalSystem |
| `Apply-TrayConfig.ps1` | Used by the tray to install settings into the protected data folder |
| `TNCWatcher-Console.cmd` | Live log viewer (also in the Start Menu) |

All of these self-elevate (UAC) and are safe to re-run. In the project folder they live in `service/`; `service/Build-TrayApp.cmd` and `service/Build-StlPrep.cmd` compile single EXEs into `build\` for development.

---

## System Tray Monitor

**`TNCWatcher-Tray.exe`** is a lightweight system-tray app so you can see what the service is doing without opening a terminal. The installer starts it and sets it to start at login; other users get it the first time they open *TNCWatcher Monitor* from the Start Menu (toggle via its menu). It is a single self-contained EXE — no runtime to install.

- **Status dot** — the tray icon shows service state at a glance: **green** = running, **orange** = starting/paused, **red** = stopped or not installed. Hover for the latest log line.
- **Desktop toast notifications** pop up in the bottom-right corner on:
  - **Transfer complete** — names the file that was sent.
  - **Machine unreachable** — once per file; the file will send itself automatically when the machine comes back online.
  - **Waiting to retry** — the file is *locked* on a reachable control (e.g. the NC program is still in **Running** mode); a reminder repeats every few minutes until it clears.

  > These are self-drawn windows, **not** Windows notifications, so they appear even if Settings → System → Notifications is turned off. Preview them any time with `TNCWatcher-Tray.exe --toasttest`.
- **Settings dialog** (left-click the icon, right-click → *Settings…*, or Start Menu → *TNCWatcher Settings*) — edit the watch folder (with a Browse button), machine IP, destination, file filter, retry counts, timeouts, the NAS credential, the tool-table options (see [Tool Tables](#tool-tables)) and the [update source](#updates). Both *Save & Restart Service* and *Save Only* apply with a single UAC prompt, because the settings live in the protected `C:\ProgramData\TNCWatcher\TNCWatcher-Config.json` (it overrides the values in the script). Settings the dialog doesn't show (e.g. `NcStableSeconds`) are kept when you save.
- **Last sent file** — the right-click menu shows the most recently transferred file and its timestamp.
- **Version and updates** — the menu shows the installed version, whether an update is available, and *Check for updates now*.
- **Quick actions** — open the live log window, open the watch folder, restart the service, or toggle start-with-Windows.

The installer builds and ships the EXE; see [Building the installer](#building-the-installer).

---

## Tool Tables

Tool tables (e.g. `tool.t`) are handled specially: they go to `TNC:\table\` on the control rather than the NC-program location, and the current remote table is always **backed up first**.

**Two ways to send one:**

- Drop it in the **`ToolTables`** folder inside your watch folder (created automatically). Anything placed there is treated as a tool table — never sent to the NC-program location.
- Or use the tray **Settings → Tool tables → Browse && Send Tool Table…** button to pick a `.t` file; it's copied into the `ToolTables` folder for you. **Open Tool Table Folder** opens it in Explorer.

**Backups.** Before every send, the current remote table is downloaded to `ToolTables\Backups` as `tool_YYYYMMDD_HHMMSS.t`. The most recent `$ToolTableBackupCount` (default 20) are kept; older ones are pruned. The `Backups` subfolder is excluded from watching, so a downloaded backup is never sent back to the machine.

**Transfer mode** (`$ToolTableTransferMode`, or the tray dropdown):

| Mode | What it does | Notes |
|------|--------------|-------|
| **Merge** (default) | `PUT /m` — merges the incoming rows into the existing table | Requires **TNCcmdPlus** (USB dongle) + **Option 18 HEIDENHAIN DNC**. If unsupported it fails safely; the remote table is left untouched. |
| **Overwrite** | Deletes the remote table, then uploads the new one | Full replacement. A backup is still taken first. |

On any failure the remote table is left unmodified and the incoming file is moved to the `Failed` folder.

---

## Live Log Console

Start Menu → **TNCWatcher Live Log** (or double-click the tray icon) opens a colorized, read-only, live-tailing view of the log (`C:\ProgramData\TNCWatcher\logs\TNCcmd-Watcher.log`) — handy for watching a transfer or seeing why a file is waiting. Open as many as you like on any account; closing the window never affects the service.

> Don't tail the log with a Unix `tail -f` (e.g. from Git Bash) — it can lock the file and cause the watcher's log writes to be silently dropped. The console viewer and tray app open the log in shared mode and are safe. NSSM also mirrors all output to `logs\service-console.log` as a fallback.

---

## NAS / Network-Share Authentication

If the watch folder lives on a login-protected network share, store the share's credential once so the service can authenticate itself:

1. Enter it in tray **Settings → NAS credential**, or run **`Set-NASCredential.cmd`** from `C:\Program Files\TNCWatcher` (self-elevates).
2. Use the **NAS account** username/password — the account defined *on the NAS* that can access the share (not necessarily your Windows login).

The credential is encrypted with Windows **DPAPI**, bound to this machine, and saved to `C:\ProgramData\TNCWatcher\nas-credential.bin` with an ACL that only SYSTEM and Administrators can read. Because it is machine-bound, it cannot be copied to another PC — enter it again there. At startup the watcher decrypts it and authenticates to the share, so the service can run as LocalSystem and still reach the NAS. Re-run the script only if the **NAS** account's password changes — your Windows password is never involved.

---

## Using Task Scheduler

A lighter-weight alternative to the [Windows service](#installing-windows-service--tray-monitor) if you'd rather not install one. Note this runs only when a user is logged in and does not include the auto-restart/self-healing behavior of the service.

1. Open Task Scheduler
2. Create Basic Task
3. Set trigger (e.g., "At startup" for continuous monitoring)
4. Action: Start a program
5. Program: `powershell.exe`
6. Arguments: `-ExecutionPolicy Bypass -WindowStyle Hidden -File "C:\path\to\TNCcmd-FolderWatcher.ps1"`

---

## Resources

- **TNCremo Download**: https://www.heidenhain.com/products/cnc-controls/software/tncremo
- **Heidenhain Support**: https://www.heidenhain.com/service-support
- **LSV2 Protocol Info**: Included in TNCremo documentation
