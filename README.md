# Display Brightness

A WidBar widget for reading and adjusting brightness on connected displays.

## Features

- Lists displays using the names Windows reports.
- Uses WMI brightness methods for compatible built-in displays and DDC/CI for compatible external monitors.
- Marks detected displays unsupported when neither control path can read and change brightness.
- Supports separate sliders and a linked shared level. Turning link mode on leaves current levels alone; the next slider movement sets all supported displays to that value.
- Applies changes as the slider moves and refreshes monitor state every two minutes.
- Shows each supported display's percentage in the taskbar preview.

## Build & Deploy

The project uses the WidBar SDK, WinUI 3, and targets `net9.0-windows10.0.19041.0` so it builds cleanly with Visual Studio 2022 (`17.14`+). Install the **WinUI application development** workload and the **MSIX Packaging Tools** component.

To restore, build, unpack, register, and cleanly restart WidBar + the widget (verifying `MonitorBrightness.ExtensionApp` starts from the new layout):

```powershell
powershell -ExecutionPolicy Bypass -File scripts/deploy.ps1
```

Manual steps (stop WidBar first so updating `AppX` doesn't trip WidBar's crash protection):

```powershell
$wapproj = "MonitorBrightness (Package)\MonitorBrightness (Package).wapproj"
msbuild $wapproj -t:Restore -p:Configuration=Release -p:Platform=x64
msbuild $wapproj -t:Build -p:Configuration=Release -p:Platform=x64 -p:AppxBundle=Never

$msix = "MonitorBrightness (Package)\AppPackages\MonitorBrightness (Package)_1.0.0.0_x64_Test\MonitorBrightness (Package)_1.0.0.0_x64.msix"
$layout = "MonitorBrightness (Package)\bin\x64\Release\AppX"
MakeAppx.exe unpack /p $msix /d $layout /o
Add-AppxPackage -Register "$layout\AppxManifest.xml" -ForceApplicationShutdown
```

After registering for the first time, open WidBar's **Layout** page and drag **Display Brightness** onto the taskbar. On subsequent updates, `scripts/deploy.ps1` restarts WidBar automatically (`-RestartOnly` restarts without rebuilding).

The widget requires Windows 10 version 1809 or later. Brightness APIs vary by monitor and connection; unsupported displays stay visible in the flyout.
