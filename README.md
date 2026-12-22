# BatteryBar

[![Build](https://github.com/prasantkumarsahu/BatteryBar/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/prasantkumarsahu/BatteryBar/actions/workflows/release.yml?query=branch%3Amain)

A small widget that sits on the Windows 11 taskbar or the GNOME top bar on Linux and shows:

- an animated battery (the liquid edge moves; the highlight drains while on battery and fills while charging)
- battery percentage
- time remaining, alternating with the time it will run out ("until 11:42 PM")
- internet upload and download speed
- CPU, memory and GPU usage (GPU is the busiest engine, as in Task Manager); turns amber at 75% and red at 90%

Right-click it to show or hide each part, put it on the left or right side of the taskbar,
reset its position, or turn "Start with Windows" on or off. Drag it to move it along the taskbar.
It hides itself while a fullscreen app is running or the taskbar is auto-hidden.

## Windows

### Build

Needs only the C# compiler that ships with Windows (.NET Framework 4); no SDK required.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

### Install

Installs for the current user (no admin rights), adds a Start Menu shortcut, creates a sign-in task
so it starts with Windows, and lists it in Settings > Apps > Installed apps.

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Uninstall from Settings > Apps > Installed apps, or run `uninstall.ps1` from the install folder
(`%LOCALAPPDATA%\Programs\BatteryBar`).

## Linux (GNOME)

On Linux BatteryBar is a GNOME Shell extension (GNOME 45 or newer, Wayland or X11) in
[`linux/`](linux). It shows the same things in the top bar, with the same animated battery, plus disk usage.

![BatteryBar in the GNOME top bar](docs/images/linux-widget.png)

<img src="docs/images/linux-menu.png" alt="BatteryBar menu" width="290">

Full guide: [docs/linux.md](docs/linux.md) (install, menu, where each number comes from, troubleshooting).

```bash
./linux/install.sh
```

On Wayland, log out and back in once so GNOME Shell finds the new extension, then turn it on with
`gnome-extensions enable batterybar@prasantkumarsahu.github.io` (or in the Extensions app).
Remove it with `./linux/uninstall.sh`.

Click it to show or hide each part, or to put it on the left, in the center or on the right of the top bar.
Extensions start with GNOME by themselves, so there is no startup option.

- Battery comes from UPower. Unlike Windows, UPower estimates time to full, so while charging it shows
  "1h 05m to full" alternating with "full at 11:42 PM".
- Internet speed counts only interfaces backed by real hardware; Docker, bridges, VMs and VPN tunnels are skipped.
- GPU usage: AMD from `gpu_busy_percent`, Intel from the GPU's idle-time counter (i915 and xe drivers),
  NVIDIA from `nvidia-smi` when it is installed; otherwise "n/a".

## Notes (Windows)

- Startup uses a Task Scheduler logon task instead of the registry Run key, because Windows delays
  Run-key apps for a minute or more after sign-in. The task is set to run on battery and has no time limit.
- Internet speed is the total of the real network adapters; virtual adapters (Hyper-V, WSL, VMs)
  are skipped so traffic isn't counted twice.
- While plugged in it shows "Charging" rather than a time to full, because Windows only reports
  a time estimate on battery.
