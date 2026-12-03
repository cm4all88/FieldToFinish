#Requires -Version 5.1
<#
.SYNOPSIS
  One command to stand up FTFCOMPARE for TDLE on your Windows workstation.

  It fetches the correct branch, checks Civil 3D 2024, builds + tests, backs up
  your existing FieldToFinish install, and installs the comparison build ONLY if
  validation passed -- rolling back automatically if anything fails.

.DESCRIPTION
  Run with Civil 3D 2024 CLOSED. Requires: git, the .NET 8 SDK (compiler only),
  Civil 3D 2024, PowerShell 5.1+ (Windows has it).

    (default)   validate + install the comparison build (auto-rollback on failure)
    -Update     pull the latest fixes, rebuild + reinstall in place (no new backup)
    -Restore    put your production FieldToFinish install back

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\Install-FTFCompare.ps1
  powershell -ExecutionPolicy Bypass -File .\Install-FTFCompare.ps1 -Restore
#>
[CmdletBinding()]
param(
    [string]$RepoDir = (Join-Path $env:USERPROFILE 'FieldToFinish-compare'),
    [string]$Branch  = 'claude/tdle-compare-prod',
    [string]$C3D2024 = 'C:\Program Files\Autodesk\AutoCAD 2024',
    [switch]$SkipTests,
    [switch]$Restore,
    [switch]$Update
)

$ErrorActionPreference = 'Stop'
$RepoUrl = 'https://github.com/cm4all88/FieldToFinish.git'
$plugins = Join-Path $env:APPDATA 'Autodesk\ApplicationPlugins'
$bundle  = Join-Path $plugins 'FieldToFinish.bundle'

function Info($m) { Write-Host ''; Write-Host "==  $m" -ForegroundColor Cyan }
function Good($m) { Write-Host "OK  $m" -ForegroundColor Green }
function Die($m)  { Write-Host ''; Write-Host "FAILED: $m" -ForegroundColor Red; exit 1 }

function Assert-C3DClosed {
    if (Get-Process -Name acad -ErrorAction SilentlyContinue) {
        Die 'Civil 3D is running. Close it completely and run this again -- it locks the plugin assembly.'
    }
}

# git writes progress to stderr; under PS 5.1 + Stop that would terminate. Run native
# git with Continue and report the real exit code instead.
function Invoke-Git([string[]]$gitArgs) {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & git @gitArgs 2>&1 | ForEach-Object { Write-Host "   $_" }
    $code = $LASTEXITCODE; $ErrorActionPreference = $old
    return $code
}

# ----------------------------------------------------------------- restore mode
if ($Restore) {
    Assert-C3DClosed
    Info 'Restoring your production FieldToFinish install'
    if (Test-Path -LiteralPath $bundle) {
        Remove-Item -LiteralPath $bundle -Recurse -Force
        Write-Host '   removed the comparison build'
    }
    $backup = Get-ChildItem -LiteralPath $plugins -Directory -Filter 'FieldToFinish.bundle.backup-*' -ErrorAction SilentlyContinue |
              Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($backup) {
        Copy-Item -LiteralPath $backup.FullName -Destination $bundle -Recurse -Force
        Good "Restored your production install from $($backup.Name)"
    } else {
        Write-Host '   No backup found. Reinstall your production FTF from your production branch.' -ForegroundColor Yellow
    }
    return
}

# ----------------------------------------------------------------- 2. prerequisites + Civil 3D 2024
Info 'Checking prerequisites'
if (-not (Get-Command git -ErrorAction SilentlyContinue))    { Die 'git is not on PATH. Install Git for Windows, then retry.' }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { Die 'The .NET 8 SDK is not on PATH. Install it from https://dotnet.microsoft.com/download, then retry.' }
Assert-C3DClosed

$C3D2024 = $C3D2024.TrimEnd('\')
$acad = Join-Path $C3D2024 'acad.exe'
$acdb = Join-Path $C3D2024 'AcDbMgd.dll'
if (-not (Test-Path -LiteralPath $acad) -or -not (Test-Path -LiteralPath $acdb)) {
    Die "Civil 3D 2024 was not found at '$C3D2024'. Re-run with -C3D2024 '<folder that holds acad.exe>'."
}
$major = [Diagnostics.FileVersionInfo]::GetVersionInfo($acdb).FileMajorPart
if ($major -ne 24) {
    Die "The AutoCAD at '$C3D2024' is release R$major, not R24. This build targets Civil 3D 2024 only (2025+ is R25+)."
}
Good "Civil 3D 2024 found (R$major) at $C3D2024"

# ----------------------------------------------------------------- 1. get the correct branch
Info "Getting branch $Branch"
if (Test-Path -LiteralPath (Join-Path $RepoDir '.git')) {
    if ((Invoke-Git @('-C', $RepoDir, 'remote', 'set-url', 'origin', $RepoUrl)) -ne 0) { Die "Could not set the remote URL in $RepoDir." }
    if ((Invoke-Git @('-C', $RepoDir, 'fetch', '--depth', '1', 'origin', $Branch)) -ne 0) { Die "git fetch failed in $RepoDir (check your network)." }
    if ((Invoke-Git @('-C', $RepoDir, 'checkout', '-B', $Branch, 'FETCH_HEAD')) -ne 0) { Die "git checkout failed in $RepoDir." }
    if ((Invoke-Git @('-C', $RepoDir, 'reset', '--hard', 'FETCH_HEAD')) -ne 0) { Die "git reset failed in $RepoDir." }
} elseif ((Test-Path -LiteralPath $RepoDir) -and (Get-ChildItem -LiteralPath $RepoDir -Force -ErrorAction SilentlyContinue)) {
    Die "'$RepoDir' exists but is not a git clone. Remove it or re-run with -RepoDir '<empty or new folder>'."
} else {
    if ((Invoke-Git @('clone', '--branch', $Branch, '--single-branch', '--depth', '1', $RepoUrl, $RepoDir)) -ne 0) {
        Die 'git clone failed. Check your network and that the branch exists.'
    }
}
Good "Source ready in $RepoDir"

$deploy   = Join-Path $RepoDir 'deploy'
$builtDll = Join-Path $RepoDir 'src\FieldCodes.Cad\bin\Debug\net48\FieldCodes.Cad.dll'

# ----------------------------------------------------------------- 3. build + tests (install untouched)
Info 'Building FTFCOMPARE against Civil 3D 2024 and running the tests'
try {
    # Named (hashtable) splat so each value binds to its parameter by NAME. An array
    # splat binds positionally, which sent the C3D path to [int]$SmokeTimeoutSeconds.
    $buildArgs = @{ C3D2024 = $C3D2024; SkipInstall = $true; SkipSmoke = $true }
    if ($SkipTests) { $buildArgs['SkipTests'] = $true }
    & (Join-Path $deploy 'build-install-test.ps1') @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "the build/test step returned exit code $LASTEXITCODE" }
} catch {
    Die ("Build or tests failed, so nothing was installed and your setup is untouched.`n" +
         "   $($_.Exception.Message)`n" +
         '   If this is a compile error, send me the file + line it printed and I will fix it.')
}
if (-not (Test-Path -LiteralPath $builtDll)) { Die "The build reported success but the plugin DLL is missing: $builtDll" }
Good 'Build and tests passed'

# ----------------------------------------------------------------- 4. back up the existing install
# -Update reinstalls the comparison build in place and does NOT take a new backup,
# so your real production backup from the first run is never overwritten.
$backupPath = $null
if ($Update) {
    Info 'Update mode: reinstalling the comparison build in place (production backup from the first run left as-is)'
} elseif (Test-Path -LiteralPath $bundle) {
    Info 'Backing up your current FieldToFinish install'
    $backupPath = "$bundle.backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Copy-Item -LiteralPath $bundle -Destination $backupPath -Recurse -Force
    Good "Backup saved: $backupPath"
} else {
    Info 'No existing FieldToFinish install found -- nothing to back up'
}

# ----------------------------------------------------------------- 5/6. install, with auto-rollback
Info 'Installing the comparison build'
try {
    if (Test-Path -LiteralPath $bundle) { Remove-Item -LiteralPath $bundle -Recurse -Force }
    & (Join-Path $deploy 'install-dev.ps1')
    if ($LASTEXITCODE -ne 0) { throw "the install step returned exit code $LASTEXITCODE" }
    if (-not (Test-Path -LiteralPath (Join-Path $bundle 'Contents\2024\FieldCodes.Cad.dll'))) {
        throw 'the installed bundle is missing FieldCodes.Cad.dll'
    }
} catch {
    Write-Host ''; Write-Host "FAILED to install: $($_.Exception.Message)" -ForegroundColor Red
    if (Test-Path -LiteralPath $bundle) { Remove-Item -LiteralPath $bundle -Recurse -Force }
    if ($backupPath -and (Test-Path -LiteralPath $backupPath)) {
        Copy-Item -LiteralPath $backupPath -Destination $bundle -Recurse -Force
        Write-Host 'Rolled back: your production FieldToFinish install has been restored.' -ForegroundColor Green
    } elseif ($Update) {
        Write-Host 'The comparison build is not installed now. Your production backup from the first run is intact --' -ForegroundColor Yellow
        Write-Host 'run with -Restore to put production back.' -ForegroundColor Yellow
    }
    exit 1
}
Good 'Comparison build installed'

if ($Update) {
    Write-Host ''
    Good 'Updated. Close and reopen Civil 3D 2024 to load the new build (a loaded assembly is never released).'
    Write-Host 'To return to production later:  powershell -ExecutionPolicy Bypass -File .\Install-FTFCompare.ps1 -Restore'
    return
}

# ----------------------------------------------------------------- done (first install)
Write-Host ''
Write-Host '============================================================' -ForegroundColor Green
Write-Host ' FTFCOMPARE is installed.' -ForegroundColor Green
Write-Host ' Start Civil 3D 2024, open a COPY of your survey drawing,' -ForegroundColor Green
Write-Host ' and find FTFCOMPARE on the Boundary ribbon (Record' -ForegroundColor Green
Write-Host ' Comparison panel).' -ForegroundColor Green
Write-Host '============================================================' -ForegroundColor Green
Write-Host ''
Write-Host 'When you are done and want your production FieldToFinish back, run:'
Write-Host "   powershell -ExecutionPolicy Bypass -File .\Install-FTFCompare.ps1 -Restore"
if ($backupPath) { Write-Host "   (it restores from $backupPath)" }
Write-Host ''
Write-Host "Operating steps (select drawings, layer equivalencies, run, apply, restore):"
Write-Host "   $(Join-Path $RepoDir 'INSTALL-OPERATE-COMPARE.md')" -ForegroundColor Gray
