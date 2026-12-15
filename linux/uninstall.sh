#!/usr/bin/env bash
# Removes BatteryBar for the current user.
set -euo pipefail
UUID="batterybar@prasantkumarsahu.github.io"
gnome-extensions disable "$UUID" 2>/dev/null || true
rm -rf "${XDG_DATA_HOME:-$HOME/.local/share}/gnome-shell/extensions/$UUID"
dconf reset -f /org/gnome/shell/extensions/batterybar/ 2>/dev/null || true
echo "BatteryBar removed."
