# Watcher behavior notes (TNCcmd-FolderWatcher.ps1)

## Transient program copies (the settle gate)

Fusion's post writes the program at the WATCH ROOT first and moves it into the
program subfolder in `onTerminate`. The root copy is transient and sometimes
partial — it must never reach the control.

Defense layers:

1. **Size stability**: `$NcStableSeconds` (8) of unchanged size before any NC
   file is processed; a growing file resets the clock.
2. **Sidecar grace**: `$NcSettleDelaySeconds` (15) after stability, extended
   while a subfolder named like the program stem exists AND its contents are
   still changing (file count + total size + newest write time signature).
   The first two extensions are granted without activity, covering the gap
   between the post creating the folder and the first slow mesh write. A
   folder that sits unchanged through a whole grace period is a leftover
   shell, not an export: the program ships as standalone (cap 12 extensions
   for active exports). Without the activity test, every NC file posted
   WITHOUT STLs stalled for the full 12 extensions whenever a same-named
   folder lingered.
   Emptied program subfolders are pruned: by `Move-ProcessedFile` after the
   last file moves out (never the watch root, Processed, Failed or the tool
   table tree), and at the standalone decision for a stale empty stem folder.
   Regression harness: `service/stl-standalone-test.ps1`.
3. **Structural checks**: `Test-TransientNcCopy` / `Test-NcAuthoritative` —
   a root-level program whose stem-named subfolder holds the authoritative
   copy is skipped (and later retired).
4. **Post-bundle cleanup**: after a successful bundle, the leftover root copy
   is retired to Processed AND `Remove-RemoteFile` deletes any stray copy on
   the control (`$CleanupRemoteStray`). Without this the 5-minute rescan
   re-found the stray after the sidecar was archived and re-uploaded it to the
   wrong place.

## Bundle layouts (sidecar `p3d.kern.fixture-stl-meta` v1)

- Layout A (subfolder): STLs → JSON → NC last.
- Layout B: NC → STLs → JSON last.
- The JSON sidecar (`FIXTURE.json`) arriving marks the bundle; STLs are sent
  AFTER the program, order STOCK/PART/FIXTURE. Missing meshes warn, never
  block (a program without its STLs won't run on the control, so withholding
  is worse than shipping).

## Toast rules

- Machine unreachable: one toast per newly detected file, no repeats.
- File locked but machine reachable: repeat every ~4 minutes.

## Junk and archive files

- `$IgnoreFilePatterns` (`.DS_Store@SynoResource` etc.): fully ignored — no
  transfer, no log, no toast.
- `$ArchiveOnlyExtensions` (`.failed`, `.log`): moved to Processed for review,
  never sent.

## Tool tables

- `ToolTables\` inside the watch folder is excluded from normal watching;
  holds `Backups\`. Merge-mode send via tray controls; remote backup is taken
  before merge.

## Service and install layout

- Installed by `TNCWatcher-Setup.exe` (built by `installer\Build-Installer`):
  program files in `%ProgramFiles%\TNCWatcher` (flat: script, EXEs, nssm.exe,
  helper scripts, `version.json`), per-PC data in `%ProgramData%\TNCWatcher`
  (`TNCWatcher-Config.json`, `nas-credential.bin`, `logs\`). `version.json`
  next to a script is what switches it to the installed layout; without it
  (run from the project folder) data stays next to the script, which is what
  the test harnesses rely on. `TNCWATCHER_DATA` overrides the data folder.
- Nothing installed refers back to the project folder. Moving the project
  out from under a service that ran straight from it is exactly what broke
  the 2026-12 folder move: the script vanished, PowerShell exited at once,
  and NSSM's throttle left the service **Paused** for two days.
- Factory defaults carry no site data (blank `MachineIP` / `WatchFolder`).
  Unconfigured, the watcher logs NOT CONFIGURED and polls the config file,
  exiting 0 when it changes so NSSM restarts it — it does NOT exit right
  away, which would trip the throttle into Paused.
- The tray stages settings/credential in `%TEMP%\TNCWatcher` and runs
  `Apply-TrayConfig.ps1 -StagedConfig ... -StagedCredential ... [-NoRestart]`
  elevated; users can read but not write the data folder. Saving merges into
  the existing JSON so keys the dialog doesn't show survive.
- Updates: tray reads `<UpdateSource>\releases\latest.json` (version, file,
  sha256), copies the setup to `%TEMP%\TNCWatcher-Update`, verifies SHA-256,
  runs it with `/update`, and exits; setup restarts the tray via explorer.exe
  so it is not elevated. Only a higher `VERSION` counts as an update.
- Upgrading re-points an existing service in place (ChangeServiceConfig) so a
  custom service account and password survive; paths go into NSSM's registry
  `Parameters` directly, never through a command line.
- NSSM wrapper, LocalSystem, delayed auto-start, AppExit restart, 3h restart
  task (`TNCWatcher-3h-Restart.xml`, must stay UTF-16).
- Config changes require a service restart (config is read at startup; the
  startup banner logs every effective setting — verify there).
- `Invoke-TNCcmd` and `Invoke-StlPrep` are async with kill timeouts —
  `ReadToEnd()` before `WaitForExit()` deadlocks (this was the original hang,
  and was reintroduced once in StlPrep before getting the same fix).
