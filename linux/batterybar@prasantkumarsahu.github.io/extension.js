// BatteryBar for GNOME Shell: an animated battery, internet speed and CPU / RAM / GPU usage in the top bar.
// The Linux counterpart of BatteryBar.cs; reads UPower, /proc and /sys instead of Win32.
import Cairo from 'cairo';
import Clutter from 'gi://Clutter';
import Gio from 'gi://Gio';
import GLib from 'gi://GLib';
import GObject from 'gi://GObject';
import St from 'gi://St';

import * as Main from 'resource:///org/gnome/shell/ui/main.js';
import * as PanelMenu from 'resource:///org/gnome/shell/ui/panelMenu.js';
import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

const UPowerDeviceIface = `
<node>
  <interface name="org.freedesktop.UPower.Device">
    <property name="State" type="u" access="read"/>
    <property name="Percentage" type="d" access="read"/>
    <property name="TimeToEmpty" type="x" access="read"/>
    <property name="TimeToFull" type="x" access="read"/>
    <property name="IsPresent" type="b" access="read"/>
  </interface>
</node>`;
const UPowerDeviceProxy = Gio.DBusProxy.makeProxyWrapper(UPowerDeviceIface);

// UPower device states.
const CHARGING = 1, FULLY_CHARGED = 4, PENDING_CHARGE = 5;

const decoder = new TextDecoder();

function readText(path) {
    try {
        const [ok, bytes] = GLib.file_get_contents(path);
        return ok ? decoder.decode(bytes) : null;
    } catch {
        return null;
    }
}

function readNumber(path) {
    const t = readText(path);
    if (t === null) return NaN;
    return Number(t.trim());
}

function exists(path) {
    return GLib.file_test(path, GLib.FileTest.EXISTS);
}

function listDir(path) {
    const names = [];
    try {
        const e = Gio.File.new_for_path(path).enumerate_children('standard::name', Gio.FileQueryInfoFlags.NONE, null);
        let info;
        while ((info = e.next_file(null)) !== null) names.push(info.get_name());
        e.close(null);
    } catch {}
    return names;
}

function formatSpeed(bps) {
    const kb = bps / 1024;
    if (kb < 10) return `${kb.toFixed(1)} KB/s`;
    if (kb < 1000) return `${kb.toFixed(0)} KB/s`;
    const mb = kb / 1024;
    if (mb < 10) return `${mb.toFixed(1)} MB/s`;
    if (mb < 1000) return `${mb.toFixed(0)} MB/s`;
    return `${(mb / 1024).toFixed(1)} GB/s`;
}

function formatLoad(v) {
    if (v === -2) return 'n/a';
    return v < 0 ? '–' : `${Math.round(v)}%`;
}

function formatDuration(seconds) {
    const hours = Math.floor(seconds / 3600);
    const minutes = Math.floor((seconds % 3600) / 60);
    return hours > 0 ? `${hours}h ${String(minutes).padStart(2, '0')}m` : `${Math.max(1, minutes)} min`;
}

// ---- GPU ------------------------------------------------------------------------------------------
// Busiest GPU, from whatever the drivers expose without root:
//   AMD (amdgpu): device/gpu_busy_percent
//   Intel (i915): gt/gt*/rc6_residency_ms, the time the GPU spent asleep; busy = 1 - asleep / elapsed
//   Intel (xe):   device/tile*/gt*/gtidle/idle_residency_ms, the same idea
//   NVIDIA:       nvidia-smi, if it is installed
class GpuMonitor {
    constructor() {
        this.value = -1;
        this._amd = [];
        this._idle = []; // {path, last, lastTime}
        for (const card of listDir('/sys/class/drm').filter(n => /^card\d+$/.test(n))) {
            const base = `/sys/class/drm/${card}`;
            if (exists(`${base}/device/gpu_busy_percent`)) this._amd.push(`${base}/device/gpu_busy_percent`);
            for (const gt of listDir(`${base}/gt`)) {
                if (exists(`${base}/gt/${gt}/rc6_residency_ms`)) this._idle.push({path: `${base}/gt/${gt}/rc6_residency_ms`});
            }
            for (const tile of listDir(`${base}/device`).filter(n => /^tile\d+$/.test(n))) {
                for (const gt of listDir(`${base}/device/${tile}`).filter(n => /^gt\d+$/.test(n))) {
                    const p = `${base}/device/${tile}/${gt}/gtidle/idle_residency_ms`;
                    if (exists(p)) this._idle.push({path: p});
                }
            }
        }
        this._nvidiaSmi = GLib.find_program_in_path('nvidia-smi');
        this._nvidia = -1;
        this._nvidiaBusy = false;
        if (!this._amd.length && !this._idle.length && !this._nvidiaSmi) this.value = -2;
    }

    sample() {
        if (this.value === -2) return;
        let best = -1;
        for (const p of this._amd) {
            const v = readNumber(p);
            if (!isNaN(v)) best = Math.max(best, v);
        }
        const now = GLib.get_monotonic_time() / 1000;
        for (const c of this._idle) {
            const idle = readNumber(c.path);
            if (isNaN(idle)) continue;
            if (c.last !== undefined && now > c.lastTime) {
                const busy = 100 * (1 - (idle - c.last) / (now - c.lastTime));
                best = Math.max(best, Math.min(100, Math.max(0, busy)));
            }
            c.last = idle;
            c.lastTime = now;
        }
        if (this._nvidiaSmi) {
            this._pollNvidia();
            best = Math.max(best, this._nvidia);
        }
        this.value = best;
    }

    _pollNvidia() {
        if (this._nvidiaBusy) return;
        this._nvidiaBusy = true;
        try {
            const proc = Gio.Subprocess.new(
                [this._nvidiaSmi, '--query-gpu=utilization.gpu', '--format=csv,noheader,nounits'],
                Gio.SubprocessFlags.STDOUT_PIPE | Gio.SubprocessFlags.STDERR_SILENCE);
            proc.communicate_utf8_async(null, null, (p, res) => {
                this._nvidiaBusy = false;
                try {
                    const [, out] = p.communicate_utf8_finish(res);
                    const loads = out.split('\n').map(l => l.trim()).filter(l => l !== '').map(Number).filter(n => !isNaN(n));
                    this._nvidia = loads.length ? Math.max(...loads) : -1;
                } catch {
                    this._nvidia = -1;
                }
            });
        } catch {
            this._nvidiaBusy = false;
            this._nvidiaSmi = null;
        }
    }
}

// ---- Text that slides up when it changes ----------------------------------------------------------
function slideTo(label, text) {
    if (label.text === text) return;
    const first = label.text === '';
    label.text = text;
    if (first || !label.mapped) return;
    label.remove_all_transitions();
    label.translation_y = label.height * 0.6;
    label.opacity = 0;
    label.ease({translation_y: 0, opacity: 255, duration: 380, mode: Clutter.AnimationMode.EASE_OUT_CUBIC});
}

function column(...children) {
    const box = new St.BoxLayout({
        style_class: 'batterybar-col',
        y_align: Clutter.ActorAlign.CENTER,
        clip_to_allocation: true,
    });
    // GNOME 48 replaced `vertical` with `orientation`; set whichever this shell has.
    if ('orientation' in box) box.orientation = Clutter.Orientation.VERTICAL;
    else box.vertical = true;
    for (const c of children) box.add_child(c);
    return box;
}

function label(styleClass, text = '') {
    return new St.Label({style_class: styleClass, text, y_align: Clutter.ActorAlign.CENTER});
}

// ---- The indicator --------------------------------------------------------------------------------
const BatteryBarIndicator = GObject.registerClass(
class BatteryBarIndicator extends PanelMenu.Button {
    _init(settings) {
        super._init(0.5, 'BatteryBar');
        this._settings = settings;

        // Battery state
        this._present = false;
        this._percent = 0;
        this._level = -1;
        this._targetLevel = 0;
        this._charging = false;
        this._pluggedIn = false;
        this._secondsLeft = 0;
        this._secondsToFull = 0;
        this._showUntil = false;

        // Network and system state
        this._lastRx = -1;
        this._lastTx = -1;
        this._lastNet = 0;
        this._upBps = 0;
        this._downBps = 0;
        this._lastIdle = -1;
        this._lastTotal = -1;
        this._cpu = -1;
        this._ram = -1;
        this._ramUsedGb = 0;
        this._ramTotalGb = 0;
        this._gpu = new GpuMonitor();
        this._disk = -1;
        this._diskUsedGb = 0;
        this._diskTotalGb = 0;
        this._nextDisk = 0;

        this._settingIds = [];
        this._buildPanel();
        this._buildMenu();

        this._settingIds.push(settings.connect('changed', () => this._applyVisibility()));
        this._interfaceSettings = new Gio.Settings({schema_id: 'org.gnome.desktop.interface'});

        this._proxy = new UPowerDeviceProxy(Gio.DBus.system, 'org.freedesktop.UPower',
            '/org/freedesktop/UPower/devices/DisplayDevice', (proxy, error) => {
                if (error) {
                    console.error(`BatteryBar: UPower unavailable: ${error.message}`);
                    return;
                }
                this._proxyId = proxy.connect('g-properties-changed', () => this._pollBattery());
                this._pollBattery();
            });

        this._applyVisibility();
        this._tick();

        this._start = GLib.get_monotonic_time();
        this._lastFrame = this._start;
        this._tickId = GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, 1, () => this._tick());
        this._flipId = GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, 6, () => {
            this._showUntil = !this._showUntil;
            this._updateBatteryText();
            return GLib.SOURCE_CONTINUE;
        });
        // ~30 fps for the liquid; skipped while the icon is hidden or off screen.
        this._frameId = GLib.timeout_add(GLib.PRIORITY_DEFAULT_IDLE, 33, () => {
            if (this._battery.visible && this._battery.mapped) {
                const now = GLib.get_monotonic_time();
                const dt = Math.min(0.25, (now - this._lastFrame) / 1e6);
                this._lastFrame = now;
                this._level += (this._targetLevel - this._level) * Math.min(1, dt * 3);
                this._battery.queue_repaint();
            }
            return GLib.SOURCE_CONTINUE;
        });
    }

    _buildPanel() {
        const box = new St.BoxLayout({style_class: 'batterybar'});

        this._battery = new St.DrawingArea({width: 40, height: 22, y_align: Clutter.ActorAlign.CENTER});
        this._battery.connect('repaint', area => this._drawBattery(area));
        box.add_child(this._battery);

        this._percentLabel = label('batterybar-big');
        this._timeLabel = label('batterybar-small');
        this._batteryText = column(this._percentLabel, this._timeLabel);
        box.add_child(this._batteryText);

        this._netDivider = new St.Widget({style_class: 'batterybar-divider'});
        box.add_child(this._netDivider);
        this._upArrow = label('batterybar-up', '▲');
        this._downArrow = label('batterybar-down', '▼');
        this._upLabel = label('batterybar-speed');
        this._downLabel = label('batterybar-speed');
        const upRow = new St.BoxLayout({style: 'spacing: 3px;'});
        upRow.add_child(this._upArrow);
        upRow.add_child(this._upLabel);
        const downRow = new St.BoxLayout({style: 'spacing: 3px;'});
        downRow.add_child(this._downArrow);
        downRow.add_child(this._downLabel);
        this._net = column(upRow, downRow);
        box.add_child(this._net);

        this._sysDivider = new St.Widget({style_class: 'batterybar-divider'});
        box.add_child(this._sysDivider);
        this._sys = {};
        for (const key of ['cpu', 'ram', 'gpu', 'disk']) {
            const value = label('batterybar-value', '–');
            const col = column(label('batterybar-label', key.toUpperCase()), value);
            box.add_child(col);
            this._sys[key] = {col, value};
        }

        this.add_child(box);
    }

    _buildMenu() {
        this._statusItem = new PopupMenu.PopupMenuItem('', {reactive: false});
        this.menu.addMenuItem(this._statusItem);
        this._sysItem = new PopupMenu.PopupMenuItem('', {reactive: false});
        this.menu.addMenuItem(this._sysItem);
        this._diskItem = new PopupMenu.PopupMenuItem('', {reactive: false});
        this.menu.addMenuItem(this._diskItem);
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());

        const toggles = [
            ['show-icon', 'Show battery icon'],
            ['show-percent', 'Show percentage'],
            ['show-remaining', 'Show time remaining'],
            ['show-end-time', 'Show end time'],
            ['show-net', 'Show internet speed'],
            ['show-cpu', 'Show CPU usage'],
            ['show-ram', 'Show memory usage'],
            ['show-gpu', 'Show GPU usage'],
            ['show-disk', 'Show disk usage'],
        ];
        for (const [key, text] of toggles) {
            const item = new PopupMenu.PopupSwitchMenuItem(text, this._settings.get_boolean(key));
            item.connect('toggled', (_i, state) => this._settings.set_boolean(key, state));
            this._settingIds.push(this._settings.connect(`changed::${key}`,
                () => item.setToggleState(this._settings.get_boolean(key))));
            this.menu.addMenuItem(item);
        }

        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        const place = new PopupMenu.PopupSubMenuMenuItem('Position in top bar');
        for (const [value, text] of [['left', 'Left'], ['center', 'Center'], ['right', 'Right']]) {
            const item = new PopupMenu.PopupMenuItem(text);
            item.setOrnament(this._settings.get_string('position') === value
                ? PopupMenu.Ornament.CHECK : PopupMenu.Ornament.NONE);
            item.connect('activate', () => this._settings.set_string('position', value));
            place.menu.addMenuItem(item);
        }
        this.menu.addMenuItem(place);
        this.menu.addAction('Power Settings', () => {
            try {
                Gio.AppInfo.create_from_commandline('gnome-control-center power', null,
                    Gio.AppInfoCreateFlags.NONE).launch([], null);
            } catch (e) {
                console.error(`BatteryBar: ${e.message}`);
            }
        });

        this.menu.connect('open-state-changed', (_m, open) => {
            if (open) this._updateMenuStatus();
        });
    }

    _applyVisibility() {
        const s = this._settings;
        const hasBattery = this._present;
        const timeLine = hasBattery && (s.get_boolean('show-remaining') || s.get_boolean('show-end-time'));
        this._battery.visible = hasBattery && s.get_boolean('show-icon');
        this._percentLabel.visible = hasBattery && s.get_boolean('show-percent');
        this._timeLabel.visible = timeLine;
        this._batteryText.visible = this._percentLabel.visible || timeLine;
        const batteryShown = this._battery.visible || this._batteryText.visible;

        const net = s.get_boolean('show-net');
        this._net.visible = net;
        this._netDivider.visible = net && batteryShown;

        let anySys = false;
        for (const key of ['cpu', 'ram', 'gpu', 'disk']) {
            const on = s.get_boolean(`show-${key}`);
            this._sys[key].col.visible = on;
            anySys ||= on;
        }
        this._sysDivider.visible = anySys && (batteryShown || net);

        // With everything off, keep the battery icon so there is still something to click.
        if (!batteryShown && !net && !anySys) this._battery.visible = true;
        this._lastRx = -1;
        this._updateBatteryText();
    }

    // ---- Battery ----------------------------------------------------------------------------------

    _pollBattery() {
        const p = this._proxy;
        if (!p) return;
        const wasPresent = this._present;
        this._present = !!p.IsPresent;
        this._percent = Math.max(0, Math.min(100, Math.round(p.Percentage ?? 0)));
        this._targetLevel = this._percent / 100;
        if (this._level < 0) this._level = this._targetLevel;
        const state = p.State;
        this._charging = state === CHARGING;
        this._pluggedIn = state === CHARGING || state === FULLY_CHARGED || state === PENDING_CHARGE;
        this._secondsLeft = Number(p.TimeToEmpty ?? 0);
        this._secondsToFull = Number(p.TimeToFull ?? 0);
        if (wasPresent !== this._present) this._applyVisibility();
        this._updateBatteryText();
    }

    _clockTime(seconds) {
        const t = GLib.DateTime.new_now_local().add_seconds(seconds);
        const h24 = this._interfaceSettings.get_string('clock-format') === '24h';
        return t.format(h24 ? '%H:%M' : '%l:%M %p').trim();
    }

    _describeRemaining() {
        if (this._charging) return this._secondsToFull > 0 ? `${formatDuration(this._secondsToFull)} to full` : 'Charging';
        if (this._pluggedIn) return this._percent >= 100 ? 'Fully charged' : 'Plugged in';
        if (this._secondsLeft <= 0) return 'Estimating…';
        return `${formatDuration(this._secondsLeft)} left`;
    }

    // Alternates between "3h 28m left" and "until 11:42 PM" when both are on, or sticks to the one that is.
    // Unlike Windows, UPower also estimates time to full, so charging gets "full at 11:42 PM".
    _timeLine() {
        const showRemaining = this._settings.get_boolean('show-remaining');
        const showEnd = this._settings.get_boolean('show-end-time');
        const wantEnd = showEnd && (this._showUntil || !showRemaining);
        if (wantEnd && !this._pluggedIn && this._secondsLeft > 0) return `until ${this._clockTime(this._secondsLeft)}`;
        if (wantEnd && this._charging && this._secondsToFull > 0) return `full at ${this._clockTime(this._secondsToFull)}`;
        return this._describeRemaining();
    }

    _updateBatteryText() {
        if (!this._present) return;
        slideTo(this._percentLabel, `${this._percent}%`);
        slideTo(this._timeLabel, this._timeLine());
    }

    _fillColor() {
        if (this._charging || this._pluggedIn) return [76, 194, 255];
        if (this._percent <= 15) return [240, 80, 70];
        if (this._percent <= 30) return [245, 170, 50];
        return [70, 205, 130];
    }

    _drawBattery(area) {
        const cr = area.get_context();
        const [w] = area.get_surface_size();
        const s = w / 40; // logical layout is 40 x 22
        cr.scale(s, s);

        const time = (GLib.get_monotonic_time() - this._start) / 1e6;
        const fg = area.get_theme_node().get_foreground_color();
        const ink = [fg.red / 255, fg.green / 255, fg.blue / 255];
        const fill = this._fillColor().map(c => c / 255);
        const level = Math.max(0, this._level);

        const bx = 3, by = 3, bw = 30, bh = 16;
        let outline = [...ink, 0.67];
        if (!this._pluggedIn && this._percent <= 15)
            outline = [...fill, (150 + 105 * Math.sin(time * 4)) / 255];

        // Outline and terminal; the outline breathes when the battery is nearly empty.
        cr.setSourceRGBA(...outline);
        cr.setLineWidth(1.3);
        rounded(cr, bx, by, bw, bh, 4);
        cr.stroke();
        rounded(cr, bx + bw + 1.2, by + 5, 2.4, 6, 1);
        cr.fill();

        // Liquid: a wavy edge that moves, with a highlight flowing in or out of the cell.
        const ix = bx + 2, iy = by + 2, iw = bw - 4, ih = bh - 4;
        cr.save();
        rounded(cr, ix, iy, iw, ih, 2.4);
        cr.clip();

        let edge = ix + Math.max(0.02, Math.min(1, level)) * iw;
        if (level >= 0.995) edge += 3; // full: push the wave out of view
        cr.setSourceRGBA(...fill, 110 / 255);
        wave(cr, ix, iy, ih, edge + 0.9, time * 2.6 + 1.7);
        cr.fill();
        cr.setSourceRGBA(...fill, 1);
        wave(cr, ix, iy, ih, edge, time * 3.4);
        cr.fill();

        // Charging flows right, discharging drains left.
        let cycle = (time / 2.2) % 1;
        if (!this._charging) cycle = 1 - cycle;
        const bandW = 9, bandX = ix - bandW + cycle * (edge - ix + bandW);
        if (edge > ix + 1) {
            cr.rectangle(ix, iy, edge - ix, ih);
            cr.clip();
            const glow = new Cairo.LinearGradient(bandX, 0, bandX + bandW, 0);
            glow.addColorStopRGBA(0, 1, 1, 1, 0);
            glow.addColorStopRGBA(0.5, 1, 1, 1, 110 / 255);
            glow.addColorStopRGBA(1, 1, 1, 1, 0);
            cr.setSource(glow);
            cr.rectangle(bandX, iy, bandW, ih);
            cr.fill();
        }
        cr.restore();

        if (this._charging || this._pluggedIn) {
            const cx = bx + bw / 2, cy = by + bh / 2;
            const bolt = [[cx + 1.2, cy - 6.5], [cx - 4, cy + 1], [cx - 0.6, cy + 1],
                [cx - 1.2, cy + 6.5], [cx + 4, cy - 1], [cx + 0.6, cy - 1]];
            cr.moveTo(...bolt[0]);
            for (const pt of bolt.slice(1)) cr.lineTo(...pt);
            cr.closePath();
            cr.setSourceRGBA(1, 1, 1, 1);
            cr.fillPreserve();
            cr.setSourceRGBA(10 / 255, 40 / 255, 60 / 255, 200 / 255);
            cr.setLineWidth(1);
            cr.stroke();
        }
        cr.$dispose();
    }

    // ---- Network, CPU, memory, GPU ------------------------------------------------------------------

    _tick() {
        if (this._settings.get_boolean('show-net')) this._pollNet();
        this._pollSys();
        if (this._settings.get_boolean('show-gpu')) this._gpu.sample();
        // Disk fills slowly; every 30 seconds is plenty.
        const now = GLib.get_monotonic_time();
        if (now >= this._nextDisk) {
            this._nextDisk = now + 30e6;
            this._pollDisk();
        }

        const sys = {cpu: this._cpu, ram: this._ram, gpu: this._gpu.value, disk: this._disk};
        for (const key of ['cpu', 'ram', 'gpu', 'disk']) {
            const v = sys[key];
            const l = this._sys[key].value;
            l.text = formatLoad(v);
            l.remove_style_class_name('batterybar-warn');
            l.remove_style_class_name('batterybar-crit');
            if (v >= 90) l.add_style_class_name('batterybar-crit');
            else if (v >= 75) l.add_style_class_name('batterybar-warn');
        }
        if (this.menu.isOpen) this._updateMenuStatus();
        return GLib.SOURCE_CONTINUE;
    }

    // Only interfaces backed by real hardware count: virtual ones (docker, bridges, VMs, VPN tunnels)
    // carry copies of the real traffic and would double the numbers. Those have no `device` link in sysfs.
    _pollNet() {
        const text = readText('/proc/net/dev');
        if (text === null) return;
        let rx = 0, tx = 0;
        for (const line of text.split('\n').slice(2)) {
            const m = line.match(/^\s*([^:]+):\s*(.*)$/);
            if (!m) continue;
            const name = m[1];
            if (name === 'lo' || !exists(`/sys/class/net/${name}/device`)) continue;
            const f = m[2].trim().split(/\s+/).map(Number);
            rx += f[0];
            tx += f[8];
        }
        const now = GLib.get_monotonic_time() / 1e6;
        const dt = now - this._lastNet;
        if (this._lastRx >= 0 && dt > 0.2) {
            // Interfaces coming and going can make the totals drop; never show a negative speed.
            this._downBps = Math.max(0, (rx - this._lastRx) / dt);
            this._upBps = Math.max(0, (tx - this._lastTx) / dt);
        }
        this._lastRx = rx;
        this._lastTx = tx;
        this._lastNet = now;

        this._upLabel.text = formatSpeed(this._upBps);
        this._downLabel.text = formatSpeed(this._downBps);
        this._upArrow.opacity = this._upBps >= 1024 ? 255 : 110;
        this._downArrow.opacity = this._downBps >= 1024 ? 255 : 110;
    }

    _pollSys() {
        const stat = readText('/proc/stat');
        if (stat !== null) {
            const f = stat.split('\n')[0].trim().split(/\s+/).slice(1).map(Number);
            // user nice system idle iowait irq softirq steal (guest time is already in user)
            const idle = f[3] + (f[4] || 0);
            const total = f.slice(0, 8).reduce((a, b) => a + (b || 0), 0);
            if (this._lastIdle >= 0 && total > this._lastTotal)
                this._cpu = Math.max(0, Math.min(100, 100 * (1 - (idle - this._lastIdle) / (total - this._lastTotal))));
            this._lastIdle = idle;
            this._lastTotal = total;
        }

        const mem = readText('/proc/meminfo');
        if (mem !== null) {
            const total = Number(mem.match(/^MemTotal:\s+(\d+)/m)?.[1] ?? 0);
            const avail = Number(mem.match(/^MemAvailable:\s+(\d+)/m)?.[1] ?? 0);
            if (total > 0) {
                this._ram = 100 * (total - avail) / total;
                this._ramUsedGb = (total - avail) / 1048576;
                this._ramTotalGb = total / 1048576;
            }
        }
    }

    // How full the drive holding / is, as df reports it: used / (used + available to users).
    // The blocks reserved for root count as neither, so the numbers match df and the Disks app.
    _pollDisk() {
        try {
            const info = Gio.File.new_for_path('/').query_filesystem_info('filesystem::size,filesystem::free,filesystem::used', null);
            const size = info.get_attribute_uint64('filesystem::size');
            const free = info.get_attribute_uint64('filesystem::free');
            const used = info.has_attribute('filesystem::used') ? info.get_attribute_uint64('filesystem::used') : size - free;
            if (used + free > 0) {
                this._disk = 100 * used / (used + free);
                this._diskUsedGb = used / 1e9;
                this._diskTotalGb = size / 1e9;
            }
        } catch (e) {
            this._disk = -2;
        }
    }

    _updateMenuStatus() {
        if (this._present) {
            let status = `Battery ${this._percent}% · ${this._describeRemaining()}`;
            if (!this._pluggedIn && this._secondsLeft > 0) status += ` (until ${this._clockTime(this._secondsLeft)})`;
            else if (this._charging && this._secondsToFull > 0) status += ` (full at ${this._clockTime(this._secondsToFull)})`;
            this._statusItem.label.text = status;
        } else {
            this._statusItem.label.text = 'No battery';
        }
        this._sysItem.label.text = `CPU ${formatLoad(this._cpu)} · RAM ${this._ramUsedGb.toFixed(1)} / ` +
            `${this._ramTotalGb.toFixed(1)} GB · GPU ${formatLoad(this._gpu.value)}`;
        this._diskItem.label.text = this._disk >= 0
            ? `Disk ${this._diskUsedGb.toFixed(0)} / ${this._diskTotalGb.toFixed(0)} GB used (${formatLoad(this._disk)}) · ` +
              `${(this._diskTotalGb - this._diskUsedGb).toFixed(0)} GB free`
            : 'Disk n/a';
    }

    destroy() {
        for (const id of ['_tickId', '_flipId', '_frameId']) {
            if (this[id]) GLib.source_remove(this[id]);
            this[id] = 0;
        }
        if (this._proxy && this._proxyId) this._proxy.disconnect(this._proxyId);
        this._proxy = null;
        for (const id of this._settingIds) this._settings.disconnect(id);
        this._settingIds = [];
        super.destroy();
    }
});

function rounded(cr, x, y, w, h, r) {
    cr.newSubPath();
    cr.arc(x + w - r, y + r, r, -Math.PI / 2, 0);
    cr.arc(x + w - r, y + h - r, r, 0, Math.PI / 2);
    cr.arc(x + r, y + h - r, r, Math.PI / 2, Math.PI);
    cr.arc(x + r, y + r, r, Math.PI, 3 * Math.PI / 2);
    cr.closePath();
}

function wave(cr, left, top, height, edge, phase) {
    const steps = 10;
    cr.moveTo(left - 1, top - 1);
    for (let i = 0; i <= steps; i++)
        cr.lineTo(edge + Math.sin(i * 0.8 + phase) * 1.1, top + height * i / steps);
    cr.lineTo(left - 1, top + height + 1);
    cr.closePath();
}

export default class BatteryBarExtension extends Extension {
    enable() {
        this._settings = this.getSettings();
        this._positionId = this._settings.connect('changed::position', () => {
            this._removeIndicator();
            this._addIndicator();
        });
        this._addIndicator();
    }

    _addIndicator() {
        this._indicator = new BatteryBarIndicator(this._settings);
        const box = this._settings.get_string('position');
        // Left: after Activities. Center: beside the clock. Right: before the system menu.
        Main.panel.addToStatusArea(this.uuid, this._indicator, box === 'right' ? 0 : 1, box);
    }

    _removeIndicator() {
        this._indicator?.destroy();
        this._indicator = null;
    }

    disable() {
        if (this._positionId) this._settings.disconnect(this._positionId);
        this._positionId = 0;
        this._removeIndicator();
        this._settings = null;
    }
}
