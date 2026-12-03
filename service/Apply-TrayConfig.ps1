<#
================================================================================
  Applies configuration saved by the tray app's Settings dialog.
  Launched elevated (UAC) by TNCWatcher-Tray.exe from "Save & Restart Service"
  or "Save Only". Can also be run standalone as admin.

  The tray runs as a normal user and cannot write the protected data folder
  (%ProgramData%\TNCWatcher on an installed copy), so it stages its files in
  the user's temp folder and passes their paths here:

    -StagedConfig      new TNCWatcher-Config.json -> copied into the data folder
    -StagedCredential  DPAPI-encrypted NAS credential -> nas-credential.bin,
                       ACL locked to SYSTEM + Administrators
    -NoRestart         save only; the service picks changes up on its next start

  Also re-creates the 3-hour restart task if missing, then restarts the
  TNCWatcher service. Shows a message box with the result.
================================================================================
#>
param(
    [string]$StagedConfig = "",
    [string]$StagedCredential = "",
    [switch]$NoRestart
)

$ServiceName     = "TNCWatcher"
$RestartTaskName = "TNCWatcher-3h-Restart"
$InstallDir      = $PSScriptRoot
$IsInstalled     = Test-Path (Join-Path $InstallDir "version.json")
# Installed: everything sits flat in the program folder and data lives in
# ProgramData. Project folder (development): this script is in service\.
$DataDir  = if ($IsInstalled) { Join-Path $env:ProgramData "TNCWatcher" } else { Split-Path -Parent $InstallDir }
$CredFile = if ($IsInstalled) { Join-Path $DataDir "nas-credential.bin" } else { Join-Path $InstallDir "nas-credential.bin" }
$Nssm     = Join-Path $InstallDir "nssm.exe"
$TaskXml  = Join-Path $InstallDir "TNCWatcher-3h-Restart.xml"

Add-Type -AssemblyName System.Windows.Forms

function Show-Result([string]$Message, [bool]$IsError) {
    $icon = if ($IsError) { [System.Windows.Forms.MessageBoxIcon]::Warning } else { [System.Windows.Forms.MessageBoxIcon]::Information }
    [System.Windows.Forms.MessageBox]::Show($Message, "TNCWatcher configuration", [System.Windows.Forms.MessageBoxButtons]::OK, $icon) | Out-Null
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Show-Result "This helper must run elevated. Right-click and run as administrator." $true
    exit 1
}

$problems = @()
if (-not (Test-Path $DataDir)) { New-Item -ItemType Directory -Path $DataDir -Force | Out-Null }

# --- 1. Install the staged config ---------------------------------------------

if ($StagedConfig -and (Test-Path -LiteralPath $StagedConfig)) {
    try {
        $null = Get-Content -LiteralPath $StagedConfig -Raw | ConvertFrom-Json   # refuse to install a broken file
        Copy-Item -LiteralPath $StagedConfig (Join-Path $DataDir "TNCWatcher-Config.json") -Force -ErrorAction Stop
        Remove-Item -LiteralPath $StagedConfig -Force -ErrorAction SilentlyContinue
    }
    catch {
        $problems += "Could not install the settings file: $_"
    }
}

# --- 2. Install the staged NAS credential ---------------------------------------

if ($StagedCredential -and (Test-Path -LiteralPath $StagedCredential)) {
    try {
        Copy-Item -LiteralPath $StagedCredential $CredFile -Force -ErrorAction Stop
        Remove-Item -LiteralPath $StagedCredential -Force -ErrorAction SilentlyContinue

        $acl = New-Object System.Security.AccessControl.FileSecurity
        $acl.SetAccessRuleProtection($true, $false)
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier "S-1-5-18"), "FullControl", "Allow")))
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier "S-1-5-32-544"), "FullControl", "Allow")))
        Set-Acl -Path $CredFile -AclObject $acl
    }
    catch {
        $problems += "Could not install the NAS credential: $_"
    }
}

if ($NoRestart) {
    if ($problems.Count -eq 0) {
        Show-Result "Settings saved. The service picks them up on its next restart`n(3-hour auto-restart, reboot, or ""Restart Service"" in the tray menu)." $false
    } else {
        Show-Result ($problems -join "`n") $true
    }
    exit 0
}

# --- 3. Ensure the 3-hour restart task ----------------------------------------

$task = Get-ScheduledTask -TaskName $RestartTaskName -ErrorAction SilentlyContinue
if (-not $task -and (Test-Path $TaskXml)) {
    # Import from XML (UTF-16) - the PowerShell scheduled-task cmdlets proved
    # unreliable for a SYSTEM task here; schtasks /XML is battle-tested.
    schtasks /Create /F /TN $RestartTaskName /XML $TaskXml 2>&1 | Out-Null
    if (-not (Get-ScheduledTask -TaskName $RestartTaskName -ErrorAction SilentlyContinue)) {
        $problems += "Could not create the 3-hour restart task from $TaskXml"
    }
}

# --- 4. Restart the service ----------------------------------------------------

try {
    if (Test-Path $Nssm) {
        & $Nssm stop $ServiceName 2>&1 | Out-Null
        Start-Sleep -Seconds 3
        & $Nssm start $ServiceName 2>&1 | Out-Null
    } else {
        Restart-Service $ServiceName -Force -ErrorAction Stop
    }
    Start-Sleep -Seconds 8
}
catch {
    $problems += "Could not restart the service: $_"
}

$svc = Get-Service $ServiceName -ErrorAction SilentlyContinue
$status = if ($svc) { $svc.Status } else { "not installed" }

if ($problems.Count -eq 0 -and "$status" -eq "Running") {
    Show-Result "Configuration applied. Service is running.`n`nCheck the tray icon / live log to confirm the watcher connected to the watch folder." $false
}
else {
    $msg = "Service status: $status"
    if ($problems.Count -gt 0) { $msg += "`n`n" + ($problems -join "`n") }
    $msg += "`n`nSee the live log (tray icon) for details."
    Show-Result $msg $true
}
