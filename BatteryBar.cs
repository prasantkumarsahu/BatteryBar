// BatteryBar: a small animated battery, internet speed and CPU / RAM / GPU widget that sits on the Windows taskbar.
// Compiles with the csc.exe that ships with Windows (C# 5, .NET Framework 4).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Reflection;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("BatteryBar")]
[assembly: AssemblyProduct("BatteryBar")]
[assembly: AssemblyVersion("1.1.0.0")]

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int W, H; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc,
        ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);
    [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    public const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10;
}

// A line of text that slides to its new value whenever it changes.
sealed class SlidingText
{
    const float Duration = 0.38f;
    string current = "", previous = null;
    float t = 1f;

    public string Value { get { return current; } }
    public bool Moving { get { return t < 1f; } }

    public void Set(string text)
    {
        if (text == current) return;
        previous = current;
        current = text;
        t = 0f;
    }

    public void Advance(float dt) { if (t < 1f) t = Math.Min(1f, t + dt / Duration); }

    // x, y, w, h are logical units; font is sized in device pixels (see TextPainter).
    public void Draw(Graphics g, Font font, Color color, Color shadow, float x, float y, float w, float h, float scale)
    {
        float inv = 1f - t;
        float e = 1f - inv * inv * inv; // ease-out cubic
        GraphicsState saved = g.Save();
        g.ResetTransform();
        g.SetClip(new RectangleF(x * scale, y * scale, w * scale, h * scale), CombineMode.Intersect);
        if (t < 1f && !string.IsNullOrEmpty(previous))
            TextPainter.Draw(g, previous, font, color, shadow, x, y - e * h, 1f - e, scale);
        TextPainter.Draw(g, current, font, color, shadow, x, y + (1f - e) * h, t < 1f ? e : 1f, scale);
        g.Restore(saved);
    }
}

// GPU load as Task Manager shows it: the busiest engine (3D, copy, video...) of any GPU, with every
// process's share of that engine added up. Read on a background thread because the "GPU Engine"
// counter category has an instance per process per engine and takes a few milliseconds to read.
sealed class GpuMonitor
{
    volatile float value = -1f; // -1 not sampled yet, -2 not available on this PC
    volatile bool enabled;
    Dictionary<string, CounterSample> last = new Dictionary<string, CounterSample>();

    public float Value { get { return value; } }
    public bool Enabled { get { return enabled; } set { enabled = value; } }

    public void Start()
    {
        Thread t = new Thread(Loop);
        t.IsBackground = true;
        t.Priority = ThreadPriority.BelowNormal;
        t.Start();
    }

    void Loop()
    {
        while (true)
        {
            int wait = 1000;
            if (enabled)
            {
                try { Sample(); }
                catch (Exception) { value = -2f; last.Clear(); wait = 30000; } // no counters; retry later
            }
            else if (last.Count > 0) { last.Clear(); value = -1f; }
            Thread.Sleep(wait);
        }
    }

    void Sample()
    {
        InstanceDataCollection util = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
        if (util == null) throw new InvalidOperationException();
        Dictionary<string, CounterSample> now = new Dictionary<string, CounterSample>();
        Dictionary<string, float> perEngine = new Dictionary<string, float>();
        foreach (InstanceData d in util.Values)
        {
            CounterSample s = d.Sample, prev;
            now[d.InstanceName] = s;
            if (!last.TryGetValue(d.InstanceName, out prev)) continue;
            // "pid_1234_luid_0x0_0x1_phys_0_eng_3_engtype_3D": everything from "luid" names the engine.
            int i = d.InstanceName.IndexOf("luid_", StringComparison.Ordinal);
            string engine = i >= 0 ? d.InstanceName.Substring(i) : d.InstanceName;
            float sum;
            perEngine.TryGetValue(engine, out sum);
            perEngine[engine] = sum + CounterSample.Calculate(prev, s);
        }
        bool first = last.Count == 0;
        last = now;
        if (first) return; // utilization needs two samples
        float max = 0f;
        foreach (float v in perEngine.Values) max = Math.Max(max, v);
        value = Math.Min(100f, max);
    }
}

// Where the taskbar has room: the free stretch between the weather widget and the first centered
// button (Start), and between the last app button and the system tray. Windows 11 draws these
// buttons itself without child windows, so they are found through UI Automation, on a background
// thread because each look takes a few milliseconds of cross-process calls.
sealed class TaskbarGaps
{
    public int LeftStart, LeftEnd, RightStart; // device pixels; the right gap ends at the tray
}

sealed class TaskbarScanner
{
    volatile TaskbarGaps gaps;
    System.Windows.Automation.AutomationElement frame;

    public TaskbarGaps Gaps { get { return gaps; } } // null until known

    public void Start()
    {
        Thread t = new Thread(Loop);
        t.IsBackground = true;
        t.Priority = ThreadPriority.BelowNormal;
        t.Start();
    }

    void Loop()
    {
        while (true)
        {
            try { gaps = Scan(); }
            catch (Exception) { frame = null; gaps = null; } // explorer restarted, or no Windows 11 taskbar
            Thread.Sleep(1500);
        }
    }

    TaskbarGaps Scan()
    {
        if (frame == null)
        {
            IntPtr bar = Native.FindWindow("Shell_TrayWnd", null);
            if (bar == IntPtr.Zero) return null;
            frame = System.Windows.Automation.AutomationElement.FromHandle(bar).FindFirst(
                System.Windows.Automation.TreeScope.Descendants,
                new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.AutomationIdProperty, "TaskbarFrame"));
            if (frame == null) return null;
        }

        System.Windows.Automation.AutomationElementCollection buttons = frame.FindAll(
            System.Windows.Automation.TreeScope.Children,
            new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ControlTypeProperty,
                System.Windows.Automation.ControlType.Button));

        System.Windows.Rect bounds = frame.Current.BoundingRectangle;
        double widgetsRight = bounds.Left, widgetsLeft = double.MaxValue;
        double appsLeft = double.MaxValue, appsRight = double.MinValue;
        foreach (System.Windows.Automation.AutomationElement b in buttons)
        {
            System.Windows.Rect r = b.Current.BoundingRectangle;
            if (r.IsEmpty || r.Width <= 0) continue;
            if (b.Current.AutomationId == "WidgetsButton") { widgetsLeft = r.Left; widgetsRight = r.Right; continue; }
            appsLeft = Math.Min(appsLeft, r.Left);
            appsRight = Math.Max(appsRight, r.Right);
        }
        if (appsLeft == double.MaxValue) return null;

        TaskbarGaps g = new TaskbarGaps();
        // The weather widget sits at the far left only when the app buttons are centered.
        g.LeftStart = (int)(widgetsLeft < appsLeft ? widgetsRight : bounds.Left);
        g.LeftEnd = (int)appsLeft;
        g.RightStart = (int)appsRight;
        return g;
    }
}

static class TextPainter
{
    // Text is drawn without the world scale transform, at whole device pixels, so GDI+ can hint
    // the glyphs to the pixel grid (sharper than scaled text). A 1px shadow keeps it readable over
    // the translucent taskbar. The caller must have reset the transform.
    public static void Draw(Graphics g, string s, Font font, Color c, Color shadow, float x, float y, float alpha, float scale)
    {
        if (string.IsNullOrEmpty(s) || alpha <= 0.01f) return;
        float px = (float)Math.Round(x * scale), py = (float)Math.Round(y * scale);
        float off = Math.Max(1f, (float)Math.Round(scale));
        using (SolidBrush sb = new SolidBrush(Color.FromArgb((int)(shadow.A * alpha), shadow)))
            g.DrawString(s, font, sb, px, py + off, StringFormat.GenericTypographic);
        using (SolidBrush b = new SolidBrush(Color.FromArgb((int)(c.A * alpha), c)))
            g.DrawString(s, font, b, px, py, StringFormat.GenericTypographic);
    }
}

sealed class BatteryForm : Form
{
    const int LogicalW = 340, LogicalH = 40;
    const float NetW = 70; // width of the internet speed block
    const float SysColW = 38; // width of each CPU / RAM / GPU column
    const float SysCompactW = 48; // the same three readings stacked in one narrow column
    const float EdgeGap = 4; // space kept free on each side of the widget
    const string SettingsKey = @"Software\BatteryBar";

    readonly float scale;
    readonly int h, maxW;
    int w;
    float logicalW, batteryW, netX, sysX;
    readonly IntPtr memDc;
    readonly Bitmap bmp;
    readonly Graphics g;
    readonly Font percentFont, timeFont, netFont, labelFont;
    readonly System.Windows.Forms.Timer frameTimer = new System.Windows.Forms.Timer();
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem statusItem, startupItem, iconItem, percentItem, remainingItem, endTimeItem, netItem, leftItem, rightItem;
    readonly ToolStripMenuItem cpuItem, ramItem, gpuItem;
    readonly SlidingText percentText = new SlidingText(), timeText = new SlidingText();

    double lastFrame, nextPlace, nextPoll, nextTheme, nextFlip;
    bool showIcon = true, showPercent = true, showRemaining = true, showEndTime = true, showNet = true;
    bool placeLeft;

    // Internet speed, sampled once a second from the network adapters' byte counters.
    long lastRx = -1, lastTx = -1;
    double lastNetSample, nextNet;
    double downBps, upBps;

    // CPU, memory and GPU load in percent (-1 until the first reading).
    bool showCpu = true, showRam = true, showGpu = true;
    readonly GpuMonitor gpu = new GpuMonitor();
    readonly TaskbarScanner taskbar = new TaskbarScanner();

    // Narrower layouts used automatically when the free stretch of taskbar is too short:
    // first the CPU / RAM / GPU readings stack into one column, then the time line goes.
    bool compactSys, dropTime;
    readonly Font smallFont, smallBoldFont;
    long lastIdle = -1, lastBusyTotal;
    float cpuLoad = -1f, ramLoad = -1f;
    double ramUsedGb, ramTotalGb, nextSys;
    bool showUntil, hover, dragging, onScreen = true, lightTheme;
    int offsetX, dragStartMouse, dragStartOffset;

    float targetLevel, level = -1f;
    bool charging, pluggedIn;
    int percent, secondsLeft;

    public BatteryForm()
    {
        using (Graphics sg = Graphics.FromHwnd(IntPtr.Zero)) scale = sg.DpiX / 96f;
        maxW = (int)Math.Ceiling(LogicalW * scale);
        h = (int)Math.Ceiling(LogicalH * scale);
        LoadSettings();
        UpdateWidth();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Text = "BatteryBar";
        Size = new Size(w, h);

        // Top-down premultiplied DIB shared by GDI+ (drawing) and GDI (window update).
        Native.BITMAPINFOHEADER bi = new Native.BITMAPINFOHEADER();
        bi.Size = 40; bi.Width = maxW; bi.Height = -h; bi.Planes = 1; bi.BitCount = 32;
        IntPtr bits;
        memDc = Native.CreateCompatibleDC(IntPtr.Zero);
        Native.SelectObject(memDc, Native.CreateDIBSection(memDc, ref bi, 0, out bits, IntPtr.Zero, 0));
        bmp = new Bitmap(maxW, h, maxW * 4, PixelFormat.Format32bppPArgb, bits);
        g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform(scale, scale);

        // Fonts are sized in device pixels because text is drawn unscaled (see TextPainter).
        percentFont = new Font("Segoe UI Semibold", 14f * scale, GraphicsUnit.Pixel);
        timeFont = new Font("Segoe UI Semibold", 12f * scale, GraphicsUnit.Pixel);
        netFont = new Font("Segoe UI Semibold", 12f * scale, GraphicsUnit.Pixel);
        labelFont = new Font("Segoe UI", 10f * scale, GraphicsUnit.Pixel);
        smallFont = new Font("Segoe UI", 10f * scale, GraphicsUnit.Pixel);
        smallBoldFont = new Font("Segoe UI Semibold", 10.5f * scale, GraphicsUnit.Pixel);

        statusItem = new ToolStripMenuItem { Enabled = false };
        startupItem = new ToolStripMenuItem("Start with Windows");
        startupItem.Click += delegate { ToggleStartup(); };
        menu.Items.Add(statusItem);
        menu.Items.Add(new ToolStripSeparator());
        iconItem = AddToggle("Show battery icon", delegate { showIcon = !showIcon; });
        percentItem = AddToggle("Show percentage", delegate { showPercent = !showPercent; });
        remainingItem = AddToggle("Show time remaining", delegate { showRemaining = !showRemaining; });
        endTimeItem = AddToggle("Show end time", delegate { showEndTime = !showEndTime; });
        netItem = AddToggle("Show internet speed", delegate { showNet = !showNet; lastRx = -1; });
        cpuItem = AddToggle("Show CPU usage", delegate { showCpu = !showCpu; });
        ramItem = AddToggle("Show memory usage", delegate { showRam = !showRam; });
        gpuItem = AddToggle("Show GPU usage", delegate { showGpu = !showGpu; gpu.Enabled = showGpu; });
        menu.Items.Add(new ToolStripSeparator());
        leftItem = new ToolStripMenuItem("Place on left side");
        rightItem = new ToolStripMenuItem("Place on right side");
        leftItem.Click += delegate { SetSide(true); };
        rightItem.Click += delegate { SetSide(false); };
        menu.Items.Add(leftItem);
        menu.Items.Add(rightItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(startupItem);
        menu.Items.Add("Reset position", null, delegate { offsetX = 0; SaveOffset(); Place(); });
        menu.Items.Add("Exit", null, delegate { Close(); });
        menu.Opening += delegate
        {
            statusItem.Text = percent + "% · " + DescribeRemaining() +
                (showNet ? "  ·  ↓ " + FormatSpeed(downBps) + "  ↑ " + FormatSpeed(upBps) : "") +
                (showCpu ? "  ·  CPU " + FormatLoad(cpuLoad) : "") +
                (showRam && ramTotalGb > 0 ? "  ·  RAM " + ramUsedGb.ToString("0.0") + " / " + ramTotalGb.ToString("0") + " GB" : "") +
                (showGpu ? "  ·  GPU " + FormatLoad(gpu.Value) : "");
            startupItem.Checked = StartupEnabled();
            leftItem.Checked = placeLeft;
            rightItem.Checked = !placeLeft;
            iconItem.Checked = showIcon;
            percentItem.Checked = showPercent;
            remainingItem.Checked = showRemaining;
            endTimeItem.Checked = showEndTime;
            netItem.Checked = showNet;
            cpuItem.Checked = showCpu;
            ramItem.Checked = showRam;
            gpuItem.Checked = showGpu;
            // At least one element must stay visible, or there is nothing left to right-click.
            bool lastOne = (showIcon ? 1 : 0) + (showPercent ? 1 : 0) + (showRemaining ? 1 : 0) +
                           (showEndTime ? 1 : 0) + (showNet ? 1 : 0) +
                           (showCpu ? 1 : 0) + (showRam ? 1 : 0) + (showGpu ? 1 : 0) == 1;
            iconItem.Enabled = !(lastOne && showIcon);
            percentItem.Enabled = !(lastOne && showPercent);
            remainingItem.Enabled = !(lastOne && showRemaining);
            endTimeItem.Enabled = !(lastOne && showEndTime);
            netItem.Enabled = !(lastOne && showNet);
            cpuItem.Enabled = !(lastOne && showCpu);
            ramItem.Enabled = !(lastOne && showRam);
            gpuItem.Enabled = !(lastOne && showGpu);
        };

        ReadTheme();
        Poll();
        gpu.Enabled = showGpu;
        gpu.Start();
        taskbar.Start();
        frameTimer.Interval = 50;
        frameTimer.Tick += delegate { Frame(); };
    }

    ToolStripMenuItem AddToggle(string label, Action flip)
    {
        ToolStripMenuItem item = new ToolStripMenuItem(label);
        item.Click += delegate
        {
            flip();
            SaveSettings();
            UpdateWidth();
            Size = new Size(w, h);
            timeText.Set(TimeLine());
            Place();
            Frame();
        };
        menu.Items.Add(item);
        return item;
    }

    void SetSide(bool left)
    {
        placeLeft = left;
        offsetX = 0; // a drag offset from the old side means nothing on the new one
        SaveOffset();
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SettingsKey))
            k.SetValue("PlaceLeft", placeLeft ? 1 : 0, RegistryValueKind.DWord);
        Place();
    }

    // The Windows weather widget, when enabled, occupies the far left of the taskbar.
    static bool WeatherWidgetEnabled()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"))
            return k == null || Convert.ToInt32(k.GetValue("TaskbarDa", 1)) != 0;
    }

    // The widget shrinks to fit whatever is currently shown.
    void UpdateWidth()
    {
        logicalW = LayoutWidth(compactSys, dropTime);
        w = Math.Min(maxW, (int)Math.Ceiling(logicalW * scale));
    }

    // Logical width for a layout; also sets where each block starts.
    float LayoutWidth(bool compact, bool noTime)
    {
        bool time = (showRemaining || showEndTime) && !noTime;
        float text = !time ? (showPercent ? 40 : 0) : showEndTime ? 88 : 80;
        batteryW = showIcon || text > 0 ? (showIcon ? 46 : 8) + text : 0;
        netX = batteryW > 0 ? batteryW + 6 : 8;
        float end = showNet ? netX + NetW : batteryW;
        sysX = end > 0 ? end + 6 : 8;
        int cols = SysColumns();
        return cols == 0 ? end : sysX + (compact ? SysCompactW : cols * SysColW);
    }

    // Picks the widest layout that fits in the given device pixels; true if the layout changed.
    bool FitTo(int available)
    {
        bool c = false, d = false;
        if (LayoutWidth(false, false) * scale > available)
        {
            c = SysColumns() > 1;
            if (LayoutWidth(c, false) * scale > available) d = true;
        }
        bool changed = c != compactSys || d != dropTime;
        compactSys = c;
        dropTime = d;
        UpdateWidth();
        return changed;
    }

    bool ShowTimeLine { get { return (showRemaining || showEndTime) && !dropTime; } }

    int SysColumns() { return (showCpu ? 1 : 0) + (showRam ? 1 : 0) + (showGpu ? 1 : 0); }

    void LoadSettings()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SettingsKey))
        {
            if (k == null) return;
            offsetX = Convert.ToInt32(k.GetValue("OffsetX", 0));
            placeLeft = Convert.ToInt32(k.GetValue("PlaceLeft", 0)) != 0;
            showIcon = Convert.ToInt32(k.GetValue("ShowIcon", 1)) != 0;
            showPercent = Convert.ToInt32(k.GetValue("ShowPercent", 1)) != 0;
            showRemaining = Convert.ToInt32(k.GetValue("ShowRemaining", 1)) != 0;
            showEndTime = Convert.ToInt32(k.GetValue("ShowEndTime", 1)) != 0;
            showNet = Convert.ToInt32(k.GetValue("ShowNet", 1)) != 0;
            showCpu = Convert.ToInt32(k.GetValue("ShowCpu", 1)) != 0;
            showRam = Convert.ToInt32(k.GetValue("ShowRam", 1)) != 0;
            showGpu = Convert.ToInt32(k.GetValue("ShowGpu", 1)) != 0;
        }
    }

    void SaveSettings()
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SettingsKey))
        {
            k.SetValue("ShowIcon", showIcon ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("ShowPercent", showPercent ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("ShowRemaining", showRemaining ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("ShowEndTime", showEndTime ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("ShowNet", showNet ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("ShowCpu", showCpu ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("ShowRam", showRam ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("ShowGpu", showGpu ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 /*LAYERED*/ | 0x00000080 /*TOOLWINDOW*/ | 0x08000000 /*NOACTIVATE*/ | 0x00000008 /*TOPMOST*/;
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e) { }
    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Place();
        Frame();
        frameTimer.Start();
    }

    // ---- Battery state ------------------------------------------------------------------------

    void Poll()
    {
        PowerStatus p = SystemInformation.PowerStatus;
        percent = Math.Max(0, Math.Min(100, (int)Math.Round(p.BatteryLifePercent * 100f)));
        targetLevel = percent / 100f;
        if (level < 0f) level = targetLevel;
        pluggedIn = p.PowerLineStatus == PowerLineStatus.Online;
        charging = (p.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0;
        secondsLeft = p.BatteryLifeRemaining;

        percentText.Set(percent + "%");
        timeText.Set(TimeLine());
    }

    string DescribeRemaining()
    {
        if (charging) return "Charging";
        if (pluggedIn) return percent >= 100 ? "Fully charged" : "Plugged in";
        if (secondsLeft <= 0) return "Estimating…";
        TimeSpan left = TimeSpan.FromSeconds(secondsLeft);
        int hours = (int)left.TotalHours;
        return hours > 0 ? hours + "h " + left.Minutes.ToString("00") + "m left" : Math.Max(1, left.Minutes) + " min left";
    }

    // While on battery the second line alternates between "3h 28m left" and "until 11:42 PM"
    // when both are enabled, or sticks to whichever one is.
    string TimeLine()
    {
        if (!pluggedIn && secondsLeft > 0 && showEndTime && (showUntil || !showRemaining))
            return "until " + DateTime.Now.AddSeconds(secondsLeft).ToShortTimeString();
        return DescribeRemaining();
    }

    // ---- Internet speed -----------------------------------------------------------------------

    // Virtual adapters (Hyper-V, WSL, VMs) carry copies of the real traffic; counting them
    // would double the numbers.
    static bool CountsTowardSpeed(NetworkInterface ni)
    {
        if (ni.OperationalStatus != OperationalStatus.Up) return false;
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            return false;
        string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
        foreach (string skip in new[] { "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "loopback", "pseudo", "wan miniport" })
            if (d.Contains(skip)) return false;
        return true;
    }

    void PollNet(double now)
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!CountsTowardSpeed(ni)) continue;
                IPInterfaceStatistics s = ni.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
        }
        catch (NetworkInformationException) { return; }

        double dt = now - lastNetSample;
        if (lastRx >= 0 && dt > 0.2)
        {
            // Adapters coming and going can make the totals drop; never show a negative speed.
            downBps = Math.Max(0, (rx - lastRx) / dt);
            upBps = Math.Max(0, (tx - lastTx) / dt);
        }
        lastRx = rx;
        lastTx = tx;
        lastNetSample = now;
    }

    static string FormatSpeed(double bytesPerSecond)
    {
        double kb = bytesPerSecond / 1024;
        if (kb < 10) return kb.ToString("0.0") + " KB/s";
        if (kb < 1000) return kb.ToString("0") + " KB/s";
        double mb = kb / 1024;
        if (mb < 10) return mb.ToString("0.0") + " MB/s";
        if (mb < 1000) return mb.ToString("0") + " MB/s";
        return (mb / 1024).ToString("0.0") + " GB/s";
    }

    // ---- CPU and memory -----------------------------------------------------------------------

    void PollSys()
    {
        long idle, kernel, user;
        if (Native.GetSystemTimes(out idle, out kernel, out user))
        {
            long total = kernel + user; // kernel time includes idle time
            if (lastIdle >= 0 && total > lastBusyTotal)
                cpuLoad = Math.Max(0f, Math.Min(100f, 100f * (1f - (float)(idle - lastIdle) / (total - lastBusyTotal))));
            lastIdle = idle;
            lastBusyTotal = total;
        }

        Native.MEMORYSTATUSEX m = new Native.MEMORYSTATUSEX();
        m.Length = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
        if (Native.GlobalMemoryStatusEx(ref m) && m.TotalPhys > 0)
        {
            ramTotalGb = m.TotalPhys / 1073741824.0;
            ramUsedGb = (m.TotalPhys - m.AvailPhys) / 1073741824.0;
            ramLoad = (float)(100.0 * (m.TotalPhys - m.AvailPhys) / m.TotalPhys);
        }
    }

    static string FormatLoad(float v)
    {
        if (v == -2f) return "n/a";
        return v < 0 ? "–" : (int)Math.Round(v) + "%";
    }

    void ReadTheme()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            lightTheme = k != null && Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) != 0;
    }

    // ---- Position on the taskbar --------------------------------------------------------------

    static bool FullscreenAppRunning()
    {
        int state;
        return Native.SHQueryUserNotificationState(out state) == 0 && (state == 2 || state == 3 || state == 4);
    }

    void Place()
    {
        Rectangle screen = Screen.PrimaryScreen.Bounds;
        IntPtr bar = Native.FindWindow("Shell_TrayWnd", null);
        Native.RECT barRect;
        bool haveBar = bar != IntPtr.Zero && Native.GetWindowRect(bar, out barRect);
        if (!haveBar) barRect = new Native.RECT { Top = screen.Bottom - h, Bottom = screen.Bottom, Right = screen.Right };
        else Native.GetWindowRect(bar, out barRect);

        bool barHidden = barRect.Top >= screen.Bottom - 4; // auto-hidden taskbar
        bool show = haveBar && !barHidden && !FullscreenAppRunning();
        if (show != onScreen)
        {
            onScreen = show;
            Native.ShowWindow(Handle, show ? 4 /*SHOWNOACTIVATE*/ : 0 /*HIDE*/);
        }
        if (!show) return;

        // Default spot: just left of the system tray.
        int anchor = barRect.Right - (int)(300 * scale);
        IntPtr tray = Native.FindWindowEx(bar, IntPtr.Zero, "TrayNotifyWnd", null);
        Native.RECT trayRect;
        if (tray != IntPtr.Zero && Native.GetWindowRect(tray, out trayRect) && trayRect.Right > trayRect.Left)
            anchor = trayRect.Left;

        // Stay inside the free stretch of taskbar on the chosen side, shrinking to fit it.
        // Until the taskbar buttons are known, fall back to fixed guesses.
        int margin = (int)(EdgeGap * scale);
        TaskbarGaps gaps = taskbar.Gaps;
        int lo, hi;
        if (gaps != null)
        {
            lo = (placeLeft ? gaps.LeftStart : gaps.RightStart) + margin;
            hi = (placeLeft ? gaps.LeftEnd : anchor) - margin;
            if (FitTo(hi - lo)) { Size = new Size(w, h); timeText.Set(TimeLine()); }
        }
        else
        {
            lo = placeLeft ? barRect.Left + (int)((WeatherWidgetEnabled() ? 150 : 8) * scale) : screen.Left;
            hi = placeLeft ? screen.Right : anchor - margin;
        }

        int home = placeLeft ? lo : hi - w;
        int x = home + offsetX;
        if (hi - lo >= w)
        {
            x = Math.Max(lo, Math.Min(hi - w, x));
            if (gaps != null) offsetX = x - home; // a drag can't push it over the taskbar buttons
        }
        else x = home; // not even the narrowest layout fits; keep to the side it was put on
        x = Math.Max(screen.Left, Math.Min(screen.Right - w, x));
        int y = barRect.Top + (barRect.Bottom - barRect.Top - h) / 2;
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    // ---- Drawing ------------------------------------------------------------------------------

    void Frame()
    {
        double now = clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Min(0.25, now - lastFrame);
        lastFrame = now;

        if (now >= nextPlace && !dragging) { nextPlace = now + 0.5; Place(); }
        if (now >= nextTheme) { nextTheme = now + 15; ReadTheme(); }
        if (now >= nextFlip) { nextFlip = now + 6; showUntil = !showUntil; nextPoll = 0; }
        if (now >= nextPoll) { nextPoll = now + 3; Poll(); }
        if (showNet && now >= nextNet) { nextNet = now + 1; PollNet(now); }
        if (now >= nextSys) { nextSys = now + 1; PollSys(); }
        if (!onScreen) return; // nothing to animate while hidden

        percentText.Advance(dt);
        timeText.Advance(dt);
        level += (targetLevel - level) * Math.Min(1f, dt * 3f);

        Render((float)now);
        Present();
    }

    Color FillColor()
    {
        if (charging || pluggedIn) return Color.FromArgb(76, 194, 255);
        if (percent <= 15) return Color.FromArgb(240, 80, 70);
        if (percent <= 30) return Color.FromArgb(245, 170, 50);
        return Color.FromArgb(70, 205, 130);
    }

    void Render(float time)
    {
        // Alpha 1 everywhere keeps the whole widget clickable while looking fully transparent.
        g.Clear(Color.FromArgb(1, 0, 0, 0));

        Color ink = lightTheme ? Color.FromArgb(255, 12, 12, 12) : Color.FromArgb(255, 255, 255, 255);
        Color shadow = lightTheme ? Color.FromArgb(110, 255, 255, 255) : Color.FromArgb(150, 0, 0, 0);
        if (hover)
            using (GraphicsPath hp = Rounded(1, 2, logicalW - 2, LogicalH - 4, 5))
            using (SolidBrush hb = new SolidBrush(Color.FromArgb(lightTheme ? 22 : 30, ink)))
                g.FillPath(hb, hp);

        if (showIcon) DrawBattery(time, ink);

        float tx = showIcon ? 46 : 8, tw = batteryW - tx;
        bool timeLine = ShowTimeLine;
        if (showPercent) percentText.Draw(g, percentFont, ink, shadow, tx, timeLine ? 2 : 10, tw, 19, scale);
        if (timeLine)
            timeText.Draw(g, timeFont, Color.FromArgb(230, ink), shadow, tx, showPercent ? 20 : 11, tw, 18, scale);

        if (showNet) DrawNet(ink, shadow);
        if (SysColumns() > 0) DrawSys(ink, shadow);
    }

    // CPU / RAM / GPU columns: a small label over the load, tinted amber and red when it runs high.
    void DrawSys(Color ink, Color shadow)
    {
        if (batteryW > 0 || showNet)
            using (Pen divider = new Pen(Color.FromArgb(50, ink), 1f))
                g.DrawLine(divider, sysX - 3, 11, sysX - 3, 29);

        GraphicsState saved = g.Save();
        g.ResetTransform();
        float x = sysX + 2;
        if (compactSys)
        {
            // One row per reading, centered vertically.
            int rows = SysColumns();
            float step = rows == 3 ? 12.5f : 15f;
            float y = (LogicalH - (rows - 1) * step - 13) / 2;
            if (showCpu) { DrawLoadRow("CPU", cpuLoad, x, y, ink, shadow); y += step; }
            if (showRam) { DrawLoadRow("RAM", ramLoad, x, y, ink, shadow); y += step; }
            if (showGpu) DrawLoadRow("GPU", gpu.Value, x, y, ink, shadow);
        }
        else
        {
            if (showCpu) { DrawLoad("CPU", cpuLoad, x, ink, shadow); x += SysColW; }
            if (showRam) { DrawLoad("RAM", ramLoad, x, ink, shadow); x += SysColW; }
            if (showGpu) DrawLoad("GPU", gpu.Value, x, ink, shadow);
        }
        g.Restore(saved);
    }

    static Color LoadColor(float load, Color ink)
    {
        return load >= 90 ? Color.FromArgb(240, 80, 70) : load >= 75 ? Color.FromArgb(245, 170, 50) : Color.FromArgb(230, ink);
    }

    void DrawLoad(string label, float load, float x, Color ink, Color shadow)
    {
        TextPainter.Draw(g, label, labelFont, Color.FromArgb(165, ink), shadow, x, 5, 1f, scale);
        TextPainter.Draw(g, FormatLoad(load), netFont, LoadColor(load, ink), shadow, x, 20, 1f, scale);
    }

    void DrawLoadRow(string label, float load, float x, float y, Color ink, Color shadow)
    {
        TextPainter.Draw(g, label, smallFont, Color.FromArgb(165, ink), shadow, x, y + 0.5f, 1f, scale);
        TextPainter.Draw(g, FormatLoad(load), smallBoldFont, LoadColor(load, ink), shadow, x + 23, y, 1f, scale);
    }

    void DrawNet(Color ink, Color shadow)
    {
        if (batteryW > 0)
            using (Pen divider = new Pen(Color.FromArgb(50, ink), 1f))
                g.DrawLine(divider, netX - 3, 11, netX - 3, 29);

        DrawArrow(netX + 1, 11, true, upBps, Color.FromArgb(255, 170, 80));
        DrawArrow(netX + 1, 28, false, downBps, Color.FromArgb(90, 200, 255));

        GraphicsState saved = g.Save();
        g.ResetTransform();
        TextPainter.Draw(g, FormatSpeed(upBps), netFont, Color.FromArgb(230, ink), shadow, netX + 12, 3, 1f, scale);
        TextPainter.Draw(g, FormatSpeed(downBps), netFont, Color.FromArgb(230, ink), shadow, netX + 12, 20, 1f, scale);
        g.Restore(saved);
    }

    // A small solid arrow; bright while data is moving in that direction, dim when idle.
    void DrawArrow(float x, float cy, bool up, double bps, Color color)
    {
        int alpha = bps >= 1024 ? 255 : 110;
        float d = up ? -1 : 1;
        PointF[] pts =
        {
            new PointF(x + 4, cy + 4.5f * d),  // tip
            new PointF(x + 8, cy + 0.5f * d),
            new PointF(x + 5.3f, cy + 0.5f * d),
            new PointF(x + 5.3f, cy - 4.5f * d),
            new PointF(x + 2.7f, cy - 4.5f * d),
            new PointF(x + 2.7f, cy + 0.5f * d),
            new PointF(x, cy + 0.5f * d)
        };
        using (SolidBrush b = new SolidBrush(Color.FromArgb(alpha, color)))
            g.FillPolygon(b, pts);
    }

    void DrawBattery(float time, Color ink)
    {
        const float bx = 8, by = 12, bw = 30, bh = 16;
        Color fill = FillColor();

        // Outline and terminal; the outline breathes when the battery is nearly empty.
        Color outline = Color.FromArgb(170, ink);
        if (!pluggedIn && percent <= 15)
            outline = Color.FromArgb((int)(150 + 105 * Math.Sin(time * 4)), fill);
        using (Pen pen = new Pen(outline, 1.3f))
        using (GraphicsPath body = Rounded(bx, by, bw, bh, 4))
            g.DrawPath(pen, body);
        using (SolidBrush nub = new SolidBrush(outline))
        using (GraphicsPath np = Rounded(bx + bw + 1.2f, by + 5, 2.4f, 6, 1))
            g.FillPath(nub, np);

        // Liquid: a wavy edge that moves, with a highlight flowing in or out of the cell.
        const float ix = bx + 2, iy = by + 2, iw = bw - 4, ih = bh - 4;
        GraphicsState saved = g.Save();
        using (GraphicsPath inner = Rounded(ix, iy, iw, ih, 2.4f))
            g.SetClip(inner, CombineMode.Intersect);

        float edge = ix + Math.Max(0.02f, Math.Min(1f, level)) * iw;
        if (level >= 0.995f) edge += 3f; // full: push the wave out of view
        using (SolidBrush back = new SolidBrush(Color.FromArgb(110, fill)))
            g.FillPolygon(back, WavePoints(ix, iy, ih, edge + 0.9f, time * 2.6f + 1.7f));
        using (SolidBrush front = new SolidBrush(fill))
            g.FillPolygon(front, WavePoints(ix, iy, ih, edge, time * 3.4f));

        // Charging flows right, discharging drains left.
        float cycle = (time / 2.2f) % 1f;
        if (!charging) cycle = 1f - cycle;
        float bandW = 9f, bandX = ix - bandW + cycle * (edge - ix + bandW);
        if (edge > ix + 1f)
        {
            GraphicsState inBand = g.Save();
            g.SetClip(new RectangleF(ix, iy, edge - ix, ih), CombineMode.Intersect);
            using (LinearGradientBrush glow = new LinearGradientBrush(new RectangleF(bandX, iy, bandW, ih),
                Color.Transparent, Color.Transparent, LinearGradientMode.Horizontal))
            {
                ColorBlend blend = new ColorBlend(3);
                blend.Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(110, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) };
                blend.Positions = new[] { 0f, 0.5f, 1f };
                glow.InterpolationColors = blend;
                g.FillRectangle(glow, bandX + 0.1f, iy, bandW - 0.2f, ih);
            }
            g.Restore(inBand);
        }
        g.Restore(saved);

        if (charging || pluggedIn)
        {
            float cx = bx + bw / 2, cy = by + bh / 2;
            PointF[] bolt =
            {
                new PointF(cx + 1.2f, cy - 6.5f), new PointF(cx - 4f, cy + 1f), new PointF(cx - 0.6f, cy + 1f),
                new PointF(cx - 1.2f, cy + 6.5f), new PointF(cx + 4f, cy - 1f), new PointF(cx + 0.6f, cy - 1f)
            };
            using (Pen rim = new Pen(Color.FromArgb(200, 10, 40, 60), 1f))
                g.DrawPolygon(rim, bolt);
            using (SolidBrush b = new SolidBrush(Color.White))
                g.FillPolygon(b, bolt);
        }
    }

    static PointF[] WavePoints(float left, float top, float height, float edge, float phase)
    {
        const int steps = 10;
        PointF[] pts = new PointF[steps + 3];
        pts[0] = new PointF(left - 1, top - 1);
        for (int i = 0; i <= steps; i++)
        {
            float y = top + height * i / steps;
            pts[i + 1] = new PointF(edge + (float)Math.Sin(i * 0.8 + phase) * 1.1f, y);
        }
        pts[steps + 2] = new PointF(left - 1, top + height + 1);
        return pts;
    }

    static GraphicsPath Rounded(float x, float y, float width, float height, float r)
    {
        GraphicsPath p = new GraphicsPath();
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + width - d, y, d, d, 270, 90);
        p.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        p.AddArc(x, y + height - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void Present()
    {
        g.Flush(FlushIntention.Sync);
        Native.POINT dst = new Native.POINT { X = Left, Y = Top };
        Native.POINT src = new Native.POINT();
        Native.SIZE size = new Native.SIZE { W = w, H = h };
        Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
        Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
    }

    // ---- Mouse: drag along the taskbar, right-click for the menu -------------------------------

    protected override void OnMouseEnter(EventArgs e) { hover = true; base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        dragStartMouse = Cursor.Position.X;
        dragStartOffset = offsetX;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging) return;
        offsetX = dragStartOffset + Cursor.Position.X - dragStartMouse;
        Place();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && dragging)
        {
            dragging = false;
            SaveOffset();
        }
        else if (e.Button == MouseButtons.Right)
        {
            Native.SetForegroundWindow(Handle); // lets the menu close when clicking elsewhere
            menu.Show(Cursor.Position);
        }
    }

    void SaveOffset()
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SettingsKey))
            k.SetValue("OffsetX", offsetX, RegistryValueKind.DWord);
    }

    static bool StartupEnabled() { return Startup.IsEnabled(); }

    static void ToggleStartup()
    {
        bool ok = Startup.IsEnabled() ? Startup.Disable() : Startup.Enable();
        if (!ok) MessageBox.Show("Could not change the startup task.", "BatteryBar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}

// Starts BatteryBar at sign-in through a Task Scheduler task. Apps in the registry Run key are held
// back by Windows for a minute or more after sign-in; a logon task starts right away.
static class Startup
{
    const string TaskName = "BatteryBar";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled() { return Schtasks("/Query /TN " + TaskName) == 0; }

    public static bool Enable()
    {
        string user = SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);
        string exe = SecurityElement.Escape(Application.ExecutablePath);
        string dir = SecurityElement.Escape(Path.GetDirectoryName(Application.ExecutablePath));
        // A battery app must run on battery: the Task Scheduler defaults would block or stop it.
        string xml =
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
            "  <RegistrationInfo><Description>Starts BatteryBar when you sign in.</Description></RegistrationInfo>\n" +
            "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + "</UserId></LogonTrigger></Triggers>\n" +
            "  <Principals><Principal id=\"Author\"><UserId>" + user + "</UserId>" +
            "<LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\n" +
            "  <Settings>\n" +
            "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n" +
            "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n" +
            "    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\n" +
            "    <AllowStartOnDemand>true</AllowStartOnDemand>\n" +
            "    <Enabled>true</Enabled>\n" +
            "    <Priority>5</Priority>\n" +
            "  </Settings>\n" +
            "  <Actions Context=\"Author\"><Exec><Command>" + exe + "</Command>" +
            "<WorkingDirectory>" + dir + "</WorkingDirectory></Exec></Actions>\n" +
            "</Task>\n";
        string file = Path.Combine(Path.GetTempPath(), "BatteryBar-task.xml");
        File.WriteAllText(file, xml, Encoding.Unicode);
        try
        {
            if (Schtasks("/Create /F /TN " + TaskName + " /XML \"" + file + "\"") != 0) return false;
        }
        finally { File.Delete(file); }
        RemoveRunEntry();
        return true;
    }

    public static bool Disable()
    {
        RemoveRunEntry();
        return !IsEnabled() || Schtasks("/Delete /F /TN " + TaskName) == 0;
    }

    // Earlier versions used the Run key; move those installs over to the task.
    public static void MigrateFromRunKey()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            if (k == null || k.GetValue("BatteryBar") == null) return;
        Enable();
    }

    static void RemoveRunEntry()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            if (k != null && k.GetValue("BatteryBar") != null) k.DeleteValue("BatteryBar");
    }

    static int Schtasks(string args)
    {
        ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using (Process p = Process.Start(psi))
        {
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode;
        }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Used by install.ps1 / uninstall.ps1: BatteryBar.exe --startup on|off
        if (args.Length == 2 && args[0] == "--startup")
            return (args[1] == "on" ? Startup.Enable() : Startup.Disable()) ? 0 : 1;

        bool first;
        using (Mutex single = new Mutex(true, "BatteryBar.SingleInstance", out first))
        {
            if (!first) return 0;
            Startup.MigrateFromRunKey();
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new BatteryForm());
        }
        return 0;
    }
}
