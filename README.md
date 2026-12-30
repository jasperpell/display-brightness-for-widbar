# Display Control

A WidBar widget for reading and adjusting brightness on connected displays.

## Features

- Lists displays using the names Windows reports, sorted primary first and left-to-right.
- Uses WMI brightness methods for compatible built-in displays and DDC/CI for compatible external monitors.
- Marks detected displays unsupported when neither control path can read and change brightness.
- Supports separate sliders and a linked shared level. Turning link mode on leaves current levels alone; the next slider movement sets all supported displays to that value.
- Applies changes as the slider moves, refreshes on display/power changes, and polls every two minutes.
- Shows each supported display's percentage in the taskbar preview with mouse-wheel brightness adjustment.
- Provides a settings window for taskbar preview layout (display count, icons, percent sign) and per-display DDC/CI controls (such as contrast, volume, color preset, input source, and power mode).
- Asks for confirmation before switching input source or putting a display into standby/suspend/off.

## Build & Deploy

The project uses the WidBar SDK, WinUI 3, and targets `net9.0-windows10.0.19041.0` so it builds cleanly with Visual Studio 2022 (`17.14`+). Install the **WinUI application development** workload and the **MSIX Packaging Tools** component.

To restore, build, unpack, register, and cleanly restart WidBar + the widget (verifying `DisplayControl.ExtensionApp` starts from the new layout):

```powershell
powershell -ExecutionPolicy Bypass -File scripts/deploy.ps1
```

Manual steps (stop WidBar first so updating `AppX` doesn't trip WidBar's crash protection):

```powershell
$wapproj = "DisplayControl (Package)\DisplayControl (Package).wapproj"
msbuild $wapproj -t:Restore -p:Configuration=Release -p:Platform=x64
msbuild $wapproj -t:Build -p:Configuration=Release -p:Platform=x64 -p:AppxBundle=Never

$msix = "DisplayControl (Package)\AppPackages\DisplayControl (Package)_1.0.0.0_x64_Test\DisplayControl (Package)_1.0.0.0_x64.msix"
$layout = "DisplayControl (Package)\bin\x64\Release\AppX"
MakeAppx.exe unpack /p $msix /d $layout /o
Add-AppxPackage -Register "$layout\AppxManifest.xml" -ForceApplicationShutdown
```

After registering for the first time, open WidBar's **Layout** page and drag **Display Control** onto the taskbar. On subsequent updates, `scripts/deploy.ps1` restarts WidBar automatically (`-RestartOnly` restarts without rebuilding).

The widget requires Windows 11 version 22H2 (build 22621) or later. Brightness and DDC/CI controls vary by monitor and connection; unsupported displays stay visible in the flyout.
