# Privacy Policy for Display Control for WidBar

**Effective date:** December 30, 2026

Display Control for WidBar is developed by Jasper Pell as a taskbar widget for WidBar on Windows 11.

## Data Collection

Display Control for WidBar does **not** collect, store externally, sell, or transmit any personal data, usage telemetry, analytics, or crash reports.

## Local Data & Permissions

To provide its core functionality, the app accesses only local Windows interfaces on your device:

- **Display settings and controls (WMI and DXVA2 / DDC/CI):** Used solely to detect connected monitor names and read or adjust supported display properties such as brightness, contrast, volume, color preset, input source, and power mode.
- **Local widget settings:** Preferences such as link mode, taskbar preview layout, and which display controls are enabled are stored locally on your device via WidBar's widget settings and local application data directory.
- **Full trust (`runFullTrust`):** Required to call Windows desktop display APIs (WMI and DXVA2) and host the WinUI 3 WidBar widget extension process.

## Network Access & Third Parties

The app does not make network requests, display advertisements, or integrate with third-party analytics or tracking services.

## Children's Privacy

Because the app does not collect any personal information, it does not knowingly collect data from children or anyone else.

## Changes to This Policy

If this policy changes in the future, the updated version will be published at this URL with a new effective date.

## Contact

If you have questions about this privacy policy, please open an issue at:
https://github.com/jasperpell/display-brightness-for-widbar/issues
