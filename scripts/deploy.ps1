<#
.SYNOPSIS
    Builds, unpacks, registers, and restarts the Display Brightness WidBar widget.
.DESCRIPTION
    Stops WidBar before updating the AppX layout so files aren't locked and WidBar's
    crash protection doesn't disable the plugin during deployment. Relaunches WidBar
    and verifies MonitorBrightness.ExtensionApp starts from the expected layout.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',
    [switch]$SkipBuild,
    [switch]$RestartOnly,
    [int]$VerifyTimeoutSeconds = 20
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$wapproj = Join-Path $repoRoot 'MonitorBrightness (Package)\MonitorBrightness (Package).wapproj'
$layout = Join-Path $repoRoot "MonitorBrightness (Package)\bin\$Platform\$Configuration\AppX"
$manifest = Join-Path $layout 'AppxManifest.xml'
$expectedExe = Join-Path $layout 'MonitorBrightness.ExtensionApp\MonitorBrightness.ExtensionApp.exe'
$widbarFamily = '30113AndreaDelBello.WidBar-WidgetTaskbarsystem_2mj5svk4jk01m'
$widbarAumid = "$widbarFamily!App"
$widbarLog = Join-Path $env:LOCALAPPDATA "Packages\$widbarFamily\LocalState\Logs\widbar.log"

function Find-MSBuild {
    $cmd = Get-Command msbuild -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $found = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
        if ($found -and (Test-Path $found)) { return $found }
    }

    throw 'MSBuild.exe not found. Install Visual Studio 2022 with WinUI application development and MSIX Packaging Tools.'
}

function Find-MakeAppx {
    $cmd = Get-Command makeappx.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $archDir = if ($Platform -eq 'ARM64') { 'arm64' } else { 'x64' }
    $found = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Filter 'makeappx.exe' -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "\\$archDir\\" } |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName

    if ($found) { return $found }

    throw 'makeappx.exe not found. Install the Windows 10/11 SDK.'
}

function Stop-WidBarAndWidget {
    $procs = Get-Process -Name 'WidBar', 'MonitorBrightness.ExtensionApp' -ErrorAction SilentlyContinue
    if ($procs) {
        Write-Output "Stopping running processes: $(($procs | ForEach-Object { "$($_.ProcessName)($($_.Id))" }) -join ', ')"
        $procs | Stop-Process -Force -ErrorAction SilentlyContinue
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-Date) -lt $deadline) {
            if (-not (Get-Process -Name 'WidBar', 'MonitorBrightness.ExtensionApp' -ErrorAction SilentlyContinue)) {
                break
            }
            Start-Sleep -Milliseconds 250
        }
    }
}

function Start-WidBarAndVerify {
    Write-Output "Launching WidBar ($widbarAumid)..."
    Start-Process explorer.exe "shell:AppsFolder\$widbarAumid"

    $deadline = (Get-Date).AddSeconds($VerifyTimeoutSeconds)
    $widbarProc = $null
    $widgetProc = $null
    while ((Get-Date) -lt $deadline) {
        $widbarProc = Get-Process -Name 'WidBar' -ErrorAction SilentlyContinue | Select-Object -First 1
        $widgetProc = Get-Process -Name 'MonitorBrightness.ExtensionApp' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($widbarProc -and $widgetProc) {
            break
        }
        Start-Sleep -Milliseconds 500
    }

    if (-not $widbarProc) {
        if (Test-Path $widbarLog) {
            Write-Output '--- widbar.log (tail) ---'
            Get-Content $widbarLog -Tail 20
        }
        throw "WidBar did not start within ${VerifyTimeoutSeconds}s."
    }

    if (-not $widgetProc) {
        if (Test-Path $widbarLog) {
            Write-Output '--- widbar.log (tail) ---'
            Get-Content $widbarLog -Tail 25
        }
        throw "MonitorBrightness.ExtensionApp did not start within ${VerifyTimeoutSeconds}s."
    }

    $actualPath = $null
    try { $actualPath = $widgetProc.Path } catch {}
    if ($actualPath -and ($actualPath.TrimEnd('\') -ine $expectedExe.TrimEnd('\'))) {
        throw "Widget started from unexpected path:`n  Expected: $expectedExe`n  Actual:   $actualPath"
    }

    Write-Output "Verified: WidBar (pid $($widbarProc.Id)) and MonitorBrightness.ExtensionApp (pid $($widgetProc.Id)) are running."
    if ($actualPath) {
        Write-Output "Path: $actualPath"
    }
}

if (-not $RestartOnly) {
    if (-not $SkipBuild) {
        $msbuild = Find-MSBuild
        Write-Output "Using MSBuild: $msbuild"

        Write-Output "Restoring $wapproj ($Configuration|$Platform)..."
        & $msbuild $wapproj -t:Restore "-p:Configuration=$Configuration" "-p:Platform=$Platform" -v:minimal -nologo
        if ($LASTEXITCODE -ne 0) { throw "Restore failed with exit code $LASTEXITCODE." }

        Write-Output "Building $wapproj ($Configuration|$Platform)..."
        & $msbuild $wapproj -t:Build "-p:Configuration=$Configuration" "-p:Platform=$Platform" -p:AppxBundle=Never -v:minimal -nologo
        if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
    }

    $msix = Get-ChildItem (Join-Path $repoRoot 'MonitorBrightness (Package)\AppPackages') -Filter "*_${Platform}.msix" -Recurse -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1 -ExpandProperty FullName

    if (-not $msix) {
        throw "No *_${Platform}.msix found under MonitorBrightness (Package)\AppPackages. Run without -SkipBuild first."
    }

    $makeappx = Find-MakeAppx
    Write-Output "Using MakeAppx: $makeappx"
    Write-Output "MSIX: $msix"

    Stop-WidBarAndWidget

    Write-Output "Unpacking MSIX into $layout..."
    & $makeappx unpack /p $msix /d $layout /o
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx unpack failed with exit code $LASTEXITCODE." }

    $existing = Get-AppxPackage -Name 'MonitorBrightness.Widget' -ErrorAction SilentlyContinue
    $existingLocation = if ($existing -and $existing.InstallLocation) { $existing.InstallLocation.TrimEnd('\') } else { '' }
    if ($existing -and ($existingLocation -ine $layout.TrimEnd('\'))) {
        $displayLocation = if ($existingLocation) { $existingLocation } else { '(missing)' }
        Write-Output "InstallLocation changed ($displayLocation -> $layout); removing old registration with -PreserveApplicationData..."
        Remove-AppxPackage -Package $existing.PackageFullName -PreserveApplicationData -ErrorAction Stop
    }

    Write-Output "Registering $manifest..."
    Add-AppxPackage -Register $manifest -ForceApplicationShutdown -ErrorAction Stop
} else {
    Stop-WidBarAndWidget
}

Start-WidBarAndVerify
