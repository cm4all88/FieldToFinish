<#
.SYNOPSIS
  Test the integration-branch FTFCOMPARE build in Civil 3D 2024 WITHOUT losing
  your existing (production) FieldToFinish install.

.DESCRIPTION
  Your production FTF and this integration build are both FieldCodes.Cad with the
  same command names, so they cannot cleanly load at the same time. This helper
  parks your production bundle aside while you test, and restores it afterward.
  Nothing is deleted: parking is a rename, fully reversible.

    -Build   Compile the plugin + run the unit tests. No install, no smoke, no
             disruption. This is the compile-against-Civil-3D-2024 check.
             Prints the DLL path for NETLOAD.
    -Off     Park your production FieldToFinish bundle (rename aside).
    -On      Restore the parked bundle (removing whatever test bundle is installed).

  Typical sequence to test FTFCOMPARE on a real drawing:

    .\deploy\compare-prod.ps1 -Build          # compiles + unit tests (safe, no install)
    .\deploy\compare-prod.ps1 -Off            # park production
    .\deploy\build-install-test.ps1 -SkipSmoke   # install the integration build
    #   ... start Civil 3D 2024, open a COPY of your drawing, run FTFCOMPARE ...
    .\deploy\install-dev.ps1 -Uninstall       # remove the test build
    .\deploy\compare-prod.ps1 -On             # restore production

  Lighter alternative (no install at all): after -Build and -Off, start Civil 3D
  and NETLOAD the DLL path that -Build printed.
#>
param(
    [switch]$Build,
    [switch]$Off,
    [switch]$On
)

$ErrorActionPreference = 'Stop'

$plugins = Join-Path $env:APPDATA 'Autodesk\ApplicationPlugins'
$bundle  = Join-Path $plugins 'FieldToFinish.bundle'
$parked  = Join-Path $plugins 'FieldToFinish.bundle.PARKED'

if ($Build) {
    & (Join-Path $PSScriptRoot 'build-install-test.ps1') -SkipInstall -SkipSmoke
    $dll = Get-ChildItem -Path (Join-Path $PSScriptRoot '..\src\FieldCodes.Cad\bin') `
                         -Recurse -Filter 'FieldCodes.Cad.dll' -ErrorAction SilentlyContinue |
           Where-Object { $_.FullName -match '\\net48\\' } |
           Select-Object -First 1
    if ($dll) {
        Write-Host ''
        Write-Host 'Built plugin DLL for NETLOAD:' -ForegroundColor Green
        Write-Host ('  ' + $dll.FullName)
    } else {
        Write-Host 'Build finished but the net48 FieldCodes.Cad.dll was not found; check the build output above.' -ForegroundColor Yellow
    }
    return
}

if ($Off) {
    if (Test-Path -LiteralPath $parked) {
        Write-Host "Production bundle is already parked at:`n  $parked" -ForegroundColor Yellow
        return
    }
    if (Test-Path -LiteralPath $bundle) {
        Rename-Item -LiteralPath $bundle -NewName 'FieldToFinish.bundle.PARKED'
        Write-Host 'Parked your production FieldToFinish bundle.' -ForegroundColor Green
        Write-Host 'Civil 3D will not load it until you run:  .\deploy\compare-prod.ps1 -On'
    } else {
        Write-Host 'No FieldToFinish.bundle is installed, so there is nothing to park.' -ForegroundColor Yellow
    }
    return
}

if ($On) {
    if (Test-Path -LiteralPath $bundle) {
        Remove-Item -LiteralPath $bundle -Recurse -Force
        Write-Host 'Removed the test bundle.'
    }
    if (Test-Path -LiteralPath $parked) {
        Rename-Item -LiteralPath $parked -NewName 'FieldToFinish.bundle'
        Write-Host 'Restored your production FieldToFinish bundle.' -ForegroundColor Green
    } else {
        Write-Host 'No parked bundle found.' -ForegroundColor Yellow
        Write-Host 'If your production FTF is missing, reinstall it from your production branch.'
    }
    return
}

Write-Host 'Specify one of -Build, -Off, or -On. See the comment header for the full sequence.'
