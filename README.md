# BatteryBar

A small Windows 11 widget that sits on the taskbar and shows:

- an animated battery (the liquid edge moves; the highlight drains while on battery and fills while charging)
- battery percentage
- time remaining, alternating with the time it will run out ("until 11:42 PM")
- internet upload and download speed
- CPU, memory and GPU usage (GPU is the busiest engine, as in Task Manager); turns amber at 75% and red at 90%

Right-click it to show or hide each part, put it on the left or right side of the taskbar,
reset its position, or turn "Start with Windows" on or off. Drag it to move it along the taskbar.
It hides itself while a fullscreen app is running or the taskbar is auto-hidden.

## Build

Needs only the C# compiler that ships with Windows (.NET Framework 4); no SDK required.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

## Install

Installs for the current user (no admin rights), adds a Start Menu shortcut, creates a sign-in task
so it starts with Windows, and lists it in Settings > Apps > Installed apps.

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Uninstall from Settings > Apps > Installed apps, or run `uninstall.ps1` from the install folder
(`%LOCALAPPDATA%\Programs\BatteryBar`).

## Notes

- Startup uses a Task Scheduler logon task instead of the registry Run key, because Windows delays
  Run-key apps for a minute or more after sign-in. The task is set to run on battery and has no time limit.
- Internet speed is the total of the real network adapters; virtual adapters (Hyper-V, WSL, VMs)
  are skipped so traffic isn't counted twice.
- While plugged in it shows "Charging" rather than a time to full, because Windows only reports
  a time estimate on battery.
