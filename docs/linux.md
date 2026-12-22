# BatteryBar on Linux (GNOME)

BatteryBar for Linux is a GNOME Shell extension. It sits in the top bar and shows the same
things as the Windows widget.

![BatteryBar in the GNOME top bar](images/linux-topbar.png)

## What it shows

Charging:

![BatteryBar while charging](images/linux-widget.png)

On battery, running low:

![BatteryBar on battery at 10%](images/linux-widget-battery.png)

From left to right:

| Part | What it shows |
| --- | --- |
| Battery icon | Animated liquid level. Green above 30%, amber at 30% and below, red at 15% and below, blue while plugged in. A highlight flows in while charging and out on battery; a bolt shows while plugged in; the outline pulses when the battery is nearly empty. |
| Percentage | Battery charge. |
| Time line | On battery: "3h 28m left" alternating with "until 11:42 PM". Charging: "1h 05m to full" alternating with "full at 11:42 PM". Otherwise "Fully charged" or "Plugged in". Changes slide in. |
| Internet speed | Upload (orange ▲) and download (blue ▼), updated every second. An arrow is bright while data is moving that way and dim when idle. |
| CPU / RAM / GPU | Usage, updated every second. Turns amber at 75% and red at 90%. |
| DISK | How full the drive holding `/` is, updated every 30 seconds. Turns amber at 75% and red at 90%. |

Times follow your clock setting (Settings > System > Date & Time > Time Format).

## Requirements

- GNOME Shell 45 to 50, on Wayland or X11 (Ubuntu 23.10 or newer, Fedora 39 or newer, and so on)
- No root access and no extra packages

## Install

```bash
git clone https://github.com/prasantkumarsahu/BatteryBar.git
cd BatteryBar
./linux/install.sh
```

The script copies the extension to `~/.local/share/gnome-shell/extensions/` and turns it on.

- **Wayland** (the default on most distributions): log out and back in once so GNOME Shell finds the new extension.
- **X11**: press Alt+F2, type `r` and press Enter instead.

If it doesn't appear after that, turn it on:

```bash
gnome-extensions enable batterybar@prasantkumarsahu.github.io
```

## Use it

Click BatteryBar in the top bar to open its menu:

![BatteryBar menu](images/linux-menu.png)

- The first lines show full battery, system and disk details, such as RAM used out of total and disk space free
- Switches to show or hide the battery icon, percentage, time remaining, end time, internet speed, CPU, memory, GPU and disk
- **Position in top bar**: left, center or right
- **Power Settings** opens GNOME's power settings

Settings are kept between sessions. On a computer without a battery, the battery parts hide themselves.

## Update

Pull the latest code, run `./linux/install.sh` again, and log out and back in (on Wayland).

## Uninstall

```bash
./linux/uninstall.sh
```

This turns the extension off, removes it and clears its settings.

## Where the numbers come from

| Reading | Source |
| --- | --- |
| Battery | UPower over D-Bus (the same source GNOME's own battery indicator uses) |
| Internet speed | `/proc/net/dev`, counting only interfaces backed by real hardware. Docker, bridges, VMs and VPN tunnels carry copies of the same traffic, so they are skipped. |
| CPU | `/proc/stat` |
| Memory | `/proc/meminfo` (used = total − available) |
| Disk | The filesystem holding `/`, calculated like `df`: used ÷ (used + available). Space reserved for root counts as neither, so it matches `df` and the Disks app. |
| GPU, AMD | `/sys/class/drm/card*/device/gpu_busy_percent` |
| GPU, Intel | The GPU's idle-time counter (`rc6_residency_ms` on i915, `idle_residency_ms` on xe); busy = 1 − idle time / elapsed time |
| GPU, NVIDIA | `nvidia-smi`, when it is installed |

With more than one GPU it shows the busiest. With none of these available it shows "n/a".

## Troubleshooting

**It doesn't show up.** Check its state:

```bash
gnome-extensions info batterybar@prasantkumarsahu.github.io
```

- "doesn't exist": GNOME Shell hasn't found it yet. Log out and back in.
- State `ERROR` or `OUT OF DATE`: look at the log below. Your GNOME version needs to be 45 to 50 (`gnome-shell --version`).
- State `INACTIVE`: run `gnome-extensions enable batterybar@prasantkumarsahu.github.io`. If all extensions are off, turn them on in the Extensions app.

**Something looks wrong.** The log shows errors from the extension:

```bash
journalctl --user -b | grep -iE 'batterybar|JS ERROR'
```

**GPU shows "n/a".** Your GPU driver doesn't expose a usage counter BatteryBar knows. For NVIDIA, install the proprietary driver so `nvidia-smi` is available.

**Time left says "Estimating…".** UPower needs a minute or two on battery before it has an estimate.
