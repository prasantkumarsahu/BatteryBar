#!/usr/bin/env bash
# Installs BatteryBar as a GNOME Shell extension for the current user (no root needed).
set -euo pipefail
UUID="batterybar@prasantkumarsahu.github.io"
SRC="$(cd "$(dirname "$0")" && pwd)/$UUID"
DEST="${XDG_DATA_HOME:-$HOME/.local/share}/gnome-shell/extensions/$UUID"

command -v gnome-extensions >/dev/null || { echo "BatteryBar needs GNOME Shell 45 or newer." >&2; exit 1; }

rm -rf "$DEST"
mkdir -p "$DEST"
cp -r "$SRC"/. "$DEST"/
glib-compile-schemas "$DEST/schemas"

if gnome-extensions enable "$UUID" 2>/dev/null; then
    echo "BatteryBar installed and turned on."
else
    echo "BatteryBar installed to $DEST."
    if [ "${XDG_SESSION_TYPE:-}" = "wayland" ]; then
        echo "Log out and back in so GNOME Shell finds it, then run:"
    else
        echo "Press Alt+F2, type r and press Enter to reload GNOME Shell, then run:"
    fi
    echo "  gnome-extensions enable $UUID"
fi
