# Repository Guidelines

## Deploy & Restart (Required After Changes)

Whenever you change code, XAML, manifest, or packaging files, **build, register, and restart WidBar + the widget yourself** before finishing—do not leave it to the user to refresh or restart WidBar.

```powershell
powershell -ExecutionPolicy Bypass -File scripts/deploy.ps1
```

Options:
- `-SkipBuild` — unpack, re-register, and restart using the latest built `.msix`.
- `-RestartOnly` — stop and relaunch WidBar, then verify the widget process restarts.

### Why stop WidBar first?
Never run `Remove-AppxPackage` or unpack over `MonitorBrightness (Package)\bin\x64\Release\AppX` while WidBar is running. WidBar hits `FileNotFoundException` / `Pipe disconnected` and can trip its 3-strike crash protection, disabling `com.codex.monitorbrightness` until re-enabled. `scripts/deploy.ps1` stops WidBar cleanly first, updates/registers the layout, relaunches WidBar via `shell:AppsFolder`, and verifies `MonitorBrightness.ExtensionApp` is running from the expected `AppX` path.

## Build & Toolchain Notes

- Target framework is `net9.0-windows10.0.19041.0` so VS 2022 (`17.14`+) builds cleanly without `NETSDK1045`.
- Always run MSBuild `-t:Restore` and `-t:Build -p:AppxBundle=Never` as **separate** invocations on `MonitorBrightness (Package)\MonitorBrightness (Package).wapproj`.
- Use `Release|x64` (matches already-installed `Microsoft.VCLibs.140.00` and `Microsoft.WindowsAppRuntime.2` frameworks).
- `MSBuild.exe` and `makeappx.exe` are usually not on default `PATH`; `scripts/deploy.ps1` locates them via `vswhere.exe` and `Windows Kits\10\bin\*\x64`.

## Product Scope & Conventions

- Keep scope strictly focused on Windows-detected monitor names, brightness sliders, linked mode (enabling link mode must **not** jump current levels), live dragging, 2-minute external-change polling, and taskbar summary percentages. No Twinkle Tray extras (hotkeys, schedules, calibration, contrast, volume, power).
- Monitor sort order: `IsPrimary` descending, then left-to-right (`BoundsLeft`, `BoundsTop`).
- Keep keyboard focus visuals intact while suppressing mouse/open focus boxes (`AllowFocusOnInteraction = false` on the `ToggleSwitch` and cancelling initial programmatic focus on flyout open).

## Runtime Logs

- WidBar host log: `%LOCALAPPDATA%\Packages\30113AndreaDelBello.WidBar-WidgetTaskbarsystem_2mj5svk4jk01m\LocalState\Logs\widbar.log`
- Widget SDK log: `%LOCALAPPDATA%\Packages\MonitorBrightness.Widget_1b7q5sa4bwdpa\LocalState\Logs\`
