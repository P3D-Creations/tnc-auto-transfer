<#
================================================================================
  Builds the TNCWatcher installer.

    build\                         intermediate output (EXEs, payload, zip)
    releases\TNCWatcher-Setup-<version>.exe    versioned setup
    releases\TNCWatcher-Setup.exe              same file, stable name for
                                               manual installs on other PCs
    releases\latest.json           what installed tray apps compare against
                                   (version, file, sha256)

  The version comes from the VERSION file at the project root. Installed
  copies only offer an update when that number goes UP - bump VERSION to
  publish a change.

  Needs only the C# compiler that ships with Windows (.NET Framework 4.x).
================================================================================
#>
$ErrorActionPreference = 'Stop'

$Repo     = Split-Path -Parent $PSScriptRoot
$Build    = Join-Path $Repo 'build'
$Payload  = Join-Path $Build 'payload'
$Releases = Join-Path $Repo 'releases'

$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
if (-not (Test-Path $csc)) { throw "C# compiler not found (.NET Framework 4.x is required)." }

$Version = (Get-Content (Join-Path $Repo 'VERSION') -Raw).Trim()
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "VERSION must look like 1.12.0 (got '$Version')." }

$Commit = 'nogit'
try {
    $c = (& git -C $Repo rev-parse --short HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $c) {
        $Commit = $c.Trim()
        if (& git -C $Repo status --porcelain 2>$null) { $Commit += '-dirty' }
    }
} catch {}

function Invoke-Csc([string[]]$CscArgs) {
    & $csc @CscArgs
    if ($LASTEXITCODE -ne 0) { throw "Compile failed: $($CscArgs[-1])" }
}

Write-Host "Building TNCWatcher $Version ($Commit)" -ForegroundColor Cyan

if (Test-Path $Build) { Remove-Item $Build -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $Payload 'docs') | Out-Null

# --- compile --------------------------------------------------------------------

Invoke-Csc @('/nologo', '/optimize+', '/target:exe', "/out:$Build\TNCWatcher-StlPrep.exe",
             "$Repo\service\TNCWatcher-StlPrep.cs")
Invoke-Csc @('/nologo', '/optimize+', '/target:winexe', "/out:$Build\TNCWatcher-Tray.exe",
             '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.ServiceProcess.dll',
             '/r:System.Security.dll', '/r:System.Web.Extensions.dll',
             "$Repo\service\TNCWatcher-Tray.cs")

# --- payload (installed flat into Program Files\TNCWatcher) -------------------------

$files = @(
    'TNCcmd-FolderWatcher.ps1',
    'TNCWatcher-Console.ps1',
    'TNCWatcher-Console.cmd',
    'README.md',
    'service\Apply-TrayConfig.ps1',
    'service\Set-NASCredential.ps1',
    'service\Set-NASCredential.cmd',
    'service\Set-TNCWatcherAccount.ps1',
    'service\Set-TNCWatcherAccount.cmd',
    'service\TNCWatcher-3h-Restart.xml',
    'installer\third-party\nssm.exe'
)
foreach ($f in $files) {
    $src = Join-Path $Repo $f
    if (-not (Test-Path $src)) { throw "Missing payload file: $f" }
    Copy-Item $src $Payload
}
Copy-Item (Join-Path $Repo 'docs\*.md') (Join-Path $Payload 'docs')
Copy-Item "$Build\TNCWatcher-StlPrep.exe", "$Build\TNCWatcher-Tray.exe" $Payload

$built = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
$versionJson = [ordered]@{ version = $Version; commit = $Commit; built = $built } | ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $Payload 'version.json'), $versionJson, (New-Object Text.UTF8Encoding $false))

# Zip by hand: .NET Framework's ZipFile.CreateFromDirectory writes backslash
# entry names on some versions. Forward slashes are the zip standard.
Add-Type -AssemblyName System.IO.Compression
$zipPath = Join-Path $Build 'payload.zip'
$fs = [IO.File]::Open($zipPath, 'Create')
$zip = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem $Payload -Recurse -File) {
        $rel = $file.FullName.Substring($Payload.Length + 1).Replace('\', '/')
        $entry = $zip.CreateEntry($rel, [IO.Compression.CompressionLevel]::Optimal)
        $es = $entry.Open()
        try { $bytes = [IO.File]::ReadAllBytes($file.FullName); $es.Write($bytes, 0, $bytes.Length) } finally { $es.Dispose() }
    }
} finally { $zip.Dispose(); $fs.Dispose() }

# --- setup --------------------------------------------------------------------------

Invoke-Csc @('/nologo', '/optimize+', '/target:winexe', '/platform:anycpu',
             "/win32manifest:$PSScriptRoot\setup.manifest",
             "/resource:$zipPath,payload.zip",
             "/out:$Build\TNCWatcher-Setup.exe",
             '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.ServiceProcess.dll',
             '/r:System.Web.Extensions.dll', '/r:System.IO.Compression.dll', '/r:System.Management.dll',
             "$PSScriptRoot\TNCWatcher-Setup.cs")

# --- publish to releases\ ---------------------------------------------------------

New-Item -ItemType Directory -Force -Path $Releases | Out-Null
$name = "TNCWatcher-Setup-$Version.exe"
$dest = Join-Path $Releases $name
$hash = (Get-FileHash "$Build\TNCWatcher-Setup.exe" -Algorithm SHA256).Hash.ToLower()
if ((Test-Path $dest) -and ((Get-FileHash $dest -Algorithm SHA256).Hash.ToLower() -ne $hash)) {
    Write-Host "NOTE: replacing an existing $name with a different build. Installed copies" -ForegroundColor Yellow
    Write-Host "      will NOT see this as an update - bump VERSION to publish a change." -ForegroundColor Yellow
}
Copy-Item "$Build\TNCWatcher-Setup.exe" $dest -Force
Copy-Item "$Build\TNCWatcher-Setup.exe" (Join-Path $Releases 'TNCWatcher-Setup.exe') -Force

# Written last, so a reader never sees a manifest for a setup file that is
# not there yet.
$manifest = [ordered]@{ version = $Version; commit = $Commit; built = $built; file = $name; sha256 = $hash } | ConvertTo-Json
$tmp = Join-Path $Releases 'latest.json.tmp'
[IO.File]::WriteAllText($tmp, $manifest, (New-Object Text.UTF8Encoding $false))
Move-Item $tmp (Join-Path $Releases 'latest.json') -Force

Write-Host ""
Write-Host "Built:   $dest" -ForegroundColor Green
Write-Host "SHA-256: $hash"
Write-Host "Payload: $((Get-ChildItem $Payload -Recurse -File).Count) files"
