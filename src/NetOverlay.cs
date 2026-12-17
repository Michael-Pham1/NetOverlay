// NetOverlay - an always-on-top, click-through network stats overlay for games.
// Shows ping / jitter / packet loss to an internet host, ping to your router,
// and current download / upload throughput.
//
// Tray icon: left-click = show / hide; right-click = menu (what to show,
//            position, start with Windows, quit). Choices are remembered.
// Hotkeys:  Ctrl+Alt+N  show / hide
//           Ctrl+Alt+M  cycle bar position
//           Ctrl+Alt+Q  quit
// Options:  --target <host-or-ip>          (default 1.1.1.1)
//           --corner tl|tc|tr|bl|bc|br     (overrides the saved position)
//           --opacity 0.1-1.0              (default 0.75)

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Reflection;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

[assembly: AssemblyTitle("NetOverlay")]
[assembly: AssemblyProduct("NetOverlay")]
[assembly: AssemblyDescription("Always-on-top network stats overlay for games")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]

class PingStats
{
    readonly object gate = new object();
    readonly Queue<long> samples = new Queue<long>(); // -1 = lost
    const int Window = 30;

    public void Clear()
    {
        lock (gate) samples.Clear();
    }

    public void Add(long ms)
    {
        lock (gate)
        {
            samples.Enqueue(ms);
            while (samples.Count > Window) samples.Dequeue();
        }
    }

    public void Snapshot(out long last, out double avg, out double jitter, out double loss, out int count)
    {
        lock (gate)
        {
            var arr = samples.ToArray();
            count = arr.Length;
            last = count > 0 ? arr[count - 1] : -1;
            var ok = arr.Where(x => x >= 0).ToArray();
            avg = ok.Length > 0 ? ok.Average() : -1;
            loss = count > 0 ? 100.0 * (count - ok.Length) / count : 0;
            jitter = 0;
            if (ok.Length > 1)
            {
                double sum = 0;
                for (int i = 1; i < ok.Length; i++) sum += Math.Abs(ok[i] - ok[i - 1]);
                jitter = sum / (ok.Length - 1);
            }
        }
    }
}

class Overlay : Form
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
    const int HK_TOGGLE = 1, HK_MOVE = 2, HK_QUIT = 3;

    readonly string target;
    string corner;
    readonly PingStats net = new PingStats();
    readonly PingStats lan = new PingStats();
    volatile string gateway;

    long lastRx = -1, lastTx = -1;
    DateTime lastBytesAt;
    double downMbps, upMbps;

    readonly Font font = new Font("Consolas", 9f, FontStyle.Bold);
    readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
    readonly NotifyIcon tray = new NotifyIcon();
    volatile bool running = true;

    static readonly Color Good = Color.FromArgb(80, 230, 120);
    static readonly Color Warn = Color.FromArgb(255, 200, 60);
    static readonly Color Bad = Color.FromArgb(255, 80, 80);
    static readonly Color Label = Color.FromArgb(170, 170, 170);

    public Overlay(string target, string corner, double opacity)
    {
        this.target = target;
        this.corner = corner ?? LoadPosition(); // --corner wins, else last saved choice
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(12, 12, 12);
        Opacity = opacity;
        DoubleBuffered = true;
        ClientSize = new Size(400, 18); // resized to fit the text in OnLoad

        // Tray icon: left-click toggles the overlay, right-click opens the menu.
        var menu = new ContextMenuStrip();
        showItem = new ToolStripMenuItem("Show overlay  (Ctrl+Alt+N)", null, delegate { ToggleVisible(); });
        startupItem = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
        startupItem.Checked = IsInStartup();
        LoadShown();
        serverItem = new ToolStripMenuItem("Game server ping (asks for admin)", null, delegate { ToggleServerMode(); });
        menu.Items.Add(showItem);
        menu.Items.Add(BuildShowMenu());
        menu.Items.Add(serverItem);
        menu.Items.Add(BuildPositionMenu());
        menu.Items.Add(startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit  (Ctrl+Alt+Q)", null, delegate { Close(); });
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleVisible(); };
        UpdateTray(true);
        tray.Visible = true;
        ShowWelcomeOnce();

        // Launching NetOverlay again while it's running just brings the bar back.
        var showSignal = new Thread(() =>
        {
            while (running)
            {
                if (ShowSignal == null) { Thread.Sleep(1000); continue; }
                if (ShowSignal.WaitOne(1000) && running && IsHandleCreated)
                    try { BeginInvoke((MethodInvoker)delegate { if (!Visible) ToggleVisible(); }); } catch { }
            }
        }) { IsBackground = true };
        showSignal.Start();

        var t = new Thread(PingLoop) { IsBackground = true };
        t.Start();

        if (ServerModeSaved() && Elevation.IsAdmin()) StartTracker(false);
        serverItem.Checked = tracker != null;

        uiTimer.Interval = 1000;
        uiTimer.Tick += delegate { SampleBandwidth(); UpdateTooltip(); Invalidate(); };
        uiTimer.Start();
    }

    // ---------- game server mode ----------

    readonly ToolStripMenuItem serverItem;
    ServerTracker tracker;

    public static bool ServerModeSaved()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
                return k != null && (k.GetValue("ServerMode") as int? ?? 0) == 1;
        }
        catch { return false; }
    }

    public static void SaveServerMode(bool on)
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                k.SetValue("ServerMode", on ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch { }
    }

    bool StartTracker(bool tellUser)
    {
        try { tracker = new ServerTracker(); return true; }
        catch (Exception ex)
        {
            tracker = null;
            if (tellUser)
                MessageBox.Show("Couldn't start game server detection:\n\n" + ex.Message, "NetOverlay",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    void ToggleServerMode()
    {
        if (tracker != null)
        {
            tracker.Dispose();
            tracker = null;
            SaveServerMode(false);
        }
        else if (Elevation.IsAdmin())
        {
            SaveServerMode(StartTracker(true));
        }
        else
        {
            // Needs admin: restart this app as admin (Windows asks first).
            SaveServerMode(true);
            if (Elevation.RelaunchAsAdmin(Environment.GetCommandLineArgs().Skip(1))) { Close(); return; }
            SaveServerMode(false);
        }
        serverItem.Checked = tracker != null;
        FitSize();
        Invalidate();
    }

    void UpdateTooltip()
    {
        string tip = "NetOverlay: " + (Visible ? "ON" : "OFF") + " (click to toggle)\n" +
                     (tracker != null ? "Server: " + tracker.Describe() : "Pinging " + target);
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
    }

    // Click-through, never steals focus, no alt-tab entry, always on top.
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80000 /*LAYERED*/ | 0x20 /*TRANSPARENT*/ | 0x80 /*TOOLWINDOW*/
                        | 0x8 /*TOPMOST*/ | 0x08000000 /*NOACTIVATE*/;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        uint m = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
        RegisterHotKey(Handle, HK_TOGGLE, m, (uint)Keys.N);
        RegisterHotKey(Handle, HK_MOVE, m, (uint)Keys.M);
        RegisterHotKey(Handle, HK_QUIT, m, (uint)Keys.Q);
    }

    protected override void WndProc(ref Message msg)
    {
        if (msg.Msg == WM_HOTKEY)
        {
            int id = msg.WParam.ToInt32();
            if (id == HK_TOGGLE) ToggleVisible();
            else if (id == HK_MOVE) NextCorner();
            else if (id == HK_QUIT) Close();
        }
        base.WndProc(ref msg);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        running = false;
        if (tracker != null) tracker.Dispose();
        UnregisterHotKey(Handle, HK_TOGGLE);
        UnregisterHotKey(Handle, HK_MOVE);
        UnregisterHotKey(Handle, HK_QUIT);
        tray.Visible = false;
        tray.Dispose();
        base.OnFormClosed(e);
    }

    void ToggleVisible()
    {
        if (Visible) Hide(); else { Show(); TopMost = true; }
        UpdateTray(Visible);
    }

    // ---------- tray icon ----------

    readonly ToolStripMenuItem showItem, startupItem;
    Icon trayIcon;

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    void UpdateTray(bool on)
    {
        showItem.Checked = on;
        UpdateTooltip();

        // Four little signal bars: green when on, grey when off.
        var old = trayIcon;
        using (var bmp = new Bitmap(16, 16))
        using (var g = Graphics.FromImage(bmp))
        using (var b = new SolidBrush(on ? Color.FromArgb(80, 230, 120) : Color.FromArgb(140, 140, 140)))
        {
            for (int i = 0; i < 4; i++)
            {
                int h = 4 + i * 4;
                g.FillRectangle(b, 1 + i * 4, 16 - h, 3, h);
            }
            IntPtr hIcon = bmp.GetHicon();
            trayIcon = (Icon)Icon.FromHandle(hIcon).Clone();
            DestroyIcon(hIcon);
        }
        tray.Icon = trayIcon;
        if (old != null) old.Dispose();
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static bool IsInStartup()
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue("NetOverlay") != null;
    }

    void ToggleStartup()
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (IsInStartup()) k.DeleteValue("NetOverlay", false);
            else
            {
                // Re-launch with the same options this copy was started with.
                var all = Environment.GetCommandLineArgs().Skip(1).ToList();
                int after = all.IndexOf("--after");
                if (after >= 0) all.RemoveRange(after, Math.Min(2, all.Count - after));
                var args = all.Select(a => "\"" + a + "\"");
                k.SetValue("NetOverlay", "\"" + Application.ExecutablePath + "\" " + string.Join(" ", args));
            }
        }
        startupItem.Checked = IsInStartup();
    }

    // ---------- bar position ----------

    public static readonly string[][] Positions = {
        new[] { "tl", "Top left" },    new[] { "tc", "Top center" },    new[] { "tr", "Top right" },
        new[] { "bl", "Bottom left" }, new[] { "bc", "Bottom center" }, new[] { "br", "Bottom right" },
    };
    readonly List<ToolStripMenuItem> positionItems = new List<ToolStripMenuItem>();

    void NextCorner()
    {
        string[] order = { "tr", "br", "bc", "bl", "tl", "tc" };
        int i = Array.IndexOf(order, corner);
        SetPosition(order[(i + 1) % order.Length]);
    }

    void SetPosition(string pos)
    {
        corner = pos;
        foreach (var it in positionItems) it.Checked = (string)it.Tag == pos;
        PlaceInCorner();
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                k.SetValue("Position", pos);
        }
        catch { }
    }

    static string LoadPosition()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
            {
                var v = k == null ? null : k.GetValue("Position") as string;
                if (v != null && Positions.Any(p => p[0] == v)) return v;
            }
        }
        catch { }
        return "tr";
    }

    ToolStripMenuItem BuildPositionMenu()
    {
        var parent = new ToolStripMenuItem("Position");
        foreach (var p in Positions)
        {
            string id = p[0];
            var item = new ToolStripMenuItem(p[1]) { Tag = id, Checked = id == corner };
            item.Click += delegate { SetPosition(id); };
            positionItems.Add(item);
            parent.DropDownItems.Add(item);
            if (id == "tr") parent.DropDownItems.Add(new ToolStripSeparator());
        }
        parent.DropDownItems.Add(new ToolStripSeparator());
        parent.DropDownItems.Add(new ToolStripMenuItem("Cycle  (Ctrl+Alt+M)", null, delegate { NextCorner(); }));
        return parent;
    }

    void PlaceInCorner()
    {
        var b = Screen.PrimaryScreen.Bounds;
        const int margin = 4;
        int x = corner.EndsWith("l") ? b.Left + margin
              : corner.EndsWith("c") ? b.Left + (b.Width - Width) / 2
              : b.Right - Width - margin;
        int y = corner.StartsWith("t") ? b.Top + margin : b.Bottom - Height - margin;
        Location = new Point(x, y);
    }

    // ---------- measurement ----------

    void PingLoop()
    {
        using (var p = new Ping())
        {
            while (running)
            {
                var started = DateTime.UtcNow;
                if (gateway == null || DateTime.UtcNow.Second % 15 == 0) gateway = FindGateway();

                net.Add(DoPing(p, target));
                if (gateway != null) lan.Add(DoPing(p, gateway));

                var wait = 1000 - (int)(DateTime.UtcNow - started).TotalMilliseconds;
                if (wait > 0) Thread.Sleep(wait);
            }
        }
    }

    static long DoPing(Ping p, string host)
    {
        try
        {
            var r = p.Send(host, 900);
            return r.Status == IPStatus.Success ? r.RoundtripTime : -1;
        }
        catch { return -1; }
    }

    static IEnumerable<NetworkInterface> ActiveInterfaces()
    {
        return NetworkInterface.GetAllNetworkInterfaces().Where(n =>
            n.OperationalStatus == OperationalStatus.Up &&
            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel &&
            n.GetIPProperties().GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !g.Address.Equals(IPAddress.Any)));
    }

    static string FindGateway()
    {
        try
        {
            foreach (var n in ActiveInterfaces())
                foreach (var g in n.GetIPProperties().GatewayAddresses)
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                        return g.Address.ToString();
        }
        catch { }
        return null;
    }

    void SampleBandwidth()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var n in ActiveInterfaces())
            {
                var s = n.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
        }
        catch { return; }

        var now = DateTime.UtcNow;
        if (lastRx >= 0 && rx >= lastRx && tx >= lastTx)
        {
            double secs = Math.Max(0.1, (now - lastBytesAt).TotalSeconds);
            downMbps = (rx - lastRx) * 8 / secs / 1e6;
            upMbps = (tx - lastTx) * 8 / secs / 1e6;
        }
        lastRx = rx; lastTx = tx; lastBytesAt = now;
    }

    // ---------- drawing ----------

    static Color Grade(double v, double warn, double bad)
    {
        if (v < 0) return Bad;
        return v < warn ? Good : v < bad ? Warn : Bad;
    }

    static string Ms(double v) { return v < 0 ? "---" : Math.Round(v).ToString() + " ms"; }

    static string Num(double v, int width, string fmt)
    {
        return (v < 0 ? "--" : v.ToString(fmt)).PadLeft(width);
    }

    // One fixed-width line, e.g.
    // PING   23ms  JIT  2ms  LOSS  0.0%  LAN  1ms  (down)  1.2  (up)  0.3 Mbps
    List<KeyValuePair<string, Color>> Segments()
    {
        // Ping / jitter / loss come from the game server when one is detected,
        // otherwise from the general internet target. The label says which.
        string pingLabel = "PING ";
        var source = net;
        if (tracker != null)
        {
            if (tracker.HasServer) { source = tracker.Stats; pingLabel = tracker.Approximate ? "SRV~ " : "SRV  "; }
            else pingLabel = "NET  ";
        }
        long last; double avg, jit, loss; int count;
        source.Snapshot(out last, out avg, out jit, out loss, out count);
        long lLast; double lAvg, lJit, lLoss; int lCount;
        lan.Snapshot(out lLast, out lAvg, out lJit, out lLoss, out lCount);
        if (count < 2) jit = -1;
        if (gateway == null) lLast = -1;

        var s = new List<KeyValuePair<string, Color>>();
        Action<string, Color> add = (t, c) => s.Add(new KeyValuePair<string, Color>(t, c));
        // Separator before every group except the first one shown.
        Func<string, string> lbl = t => (s.Count == 0 ? "" : "  ") + t;
        string down = ((char)0x2193).ToString(), up = ((char)0x2191).ToString();

        if (IsShown("ping")) { add(lbl(pingLabel), Label); add(Num(last, 4, "0") + "ms", Grade(last, 60, 120)); }
        if (IsShown("jit"))  { add(lbl("JIT "), Label);  add(Num(jit, 3, "0") + "ms", Grade(jit, 10, 30)); }
        if (IsShown("loss")) { add(lbl("LOSS "), Label); add(Num(loss, 4, "0.0") + "%", Grade(loss, 0.01, 2)); }
        if (IsShown("lan"))  { add(lbl("LAN "), Label);  add(Num(lLast, 3, "0") + "ms", Grade(lLast, 15, 40)); }
        if (IsShown("down")) { add(lbl(down), Label);    add(Num(downMbps, 5, "0.0"), Color.White); }
        if (IsShown("up"))   { add(lbl(up), Label);      add(Num(upMbps, 5, "0.0"), Color.White); }
        if (IsShown("down") || IsShown("up")) add(" Mbps", Label);
        return s;
    }

    // ---------- which stats to show (saved in HKCU\Software\NetOverlay) ----------

    static readonly string[][] StatChoices = {
        new[] { "ping", "Ping" },
        new[] { "jit",  "Jitter" },
        new[] { "loss", "Packet loss" },
        new[] { "lan",  "Router ping (LAN)" },
        new[] { "down", "Download speed" },
        new[] { "up",   "Upload speed" },
    };
    const string SettingsKey = @"Software\NetOverlay";
    HashSet<string> shown;

    bool IsShown(string id) { return shown.Contains(id); }

    void LoadShown()
    {
        string saved = null;
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
                if (k != null) saved = k.GetValue("Show") as string;
        }
        catch { }
        shown = new HashSet<string>(saved != null
            ? saved.Split(',').Where(x => StatChoices.Any(c => c[0] == x))
            : StatChoices.Select(c => c[0]));
        if (shown.Count == 0) shown.Add("ping");
    }

    void SaveShown()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                k.SetValue("Show", string.Join(",", shown));
        }
        catch { }
    }

    ToolStripMenuItem BuildShowMenu()
    {
        var parent = new ToolStripMenuItem("Info toggle");
        foreach (var c in StatChoices)
        {
            string id = c[0];
            var item = new ToolStripMenuItem(c[1]) { Checked = IsShown(id) };
            item.Click += delegate
            {
                if (IsShown(id))
                {
                    if (shown.Count == 1) return; // always keep at least one stat
                    shown.Remove(id);
                }
                else shown.Add(id);
                item.Checked = IsShown(id);
                SaveShown();
                FitSize();
                Invalidate();
            };
            parent.DropDownItems.Add(item);
        }
        // Keep the submenu open so several stats can be ticked in one go.
        parent.DropDown.Closing += (s, e) =>
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
        };
        return parent;
    }

    float charW;

    void FitSize()
    {
        int chars = Segments().Sum(p => p.Key.Length);
        ClientSize = new Size((int)Math.Ceiling(chars * charW) + 12, font.Height + 4);
        PlaceInCorner();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        using (var g = CreateGraphics())
            charW = g.MeasureString(new string('0', 20), font, PointF.Empty, StringFormat.GenericTypographic).Width / 20f;
        FitSize();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        float x = 6, y = 2;
        foreach (var seg in Segments())
        {
            using (var b = new SolidBrush(seg.Value))
                g.DrawString(seg.Key, font, b, x, y, StringFormat.GenericTypographic);
            x += seg.Key.Length * charW;
        }
    }

    // Set by a second launch to bring the bar back. May be null if it can't be opened
    // (e.g. the running copy is admin and this one isn't).
    static EventWaitHandle ShowSignal;

    static EventWaitHandle OpenShowSignal()
    {
        try { return new EventWaitHandle(false, EventResetMode.AutoReset, "NetOverlay_Show"); }
        catch { return null; }
    }

    void ShowWelcomeOnce()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                if (k.GetValue("Welcomed") != null) return;
                k.SetValue("Welcomed", 1);
            }
            tray.ShowBalloonTip(8000, "NetOverlay is running",
                "Click the signal-bars icon in the system tray to turn the bar on or off. " +
                "Right-click it to choose stats, position, or start with Windows.", ToolTipIcon.Info);
        }
        catch { }
    }

    // ---------- entry ----------

    [STAThread]
    static void Main(string[] args)
    {
        string target = "1.1.1.1", corner = null;
        double opacity = 0.75;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--target") target = args[i + 1];
            else if (args[i] == "--corner") corner = args[i + 1].ToLowerInvariant();
            else if (args[i] == "--opacity") double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float,
                                                             System.Globalization.CultureInfo.InvariantCulture, out opacity);
        }
        if (corner != null && !Positions.Any(p => p[0] == corner)) corner = null;
        opacity = Math.Max(0.1, Math.Min(1.0, opacity));

        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();

        // The same exe is the installer: run from anywhere but the install folder,
        // it offers to install itself. "--portable" skips that.
        if (args.Contains("--uninstall")) { Installer.Uninstall(); return; }
        int diag = Array.IndexOf(args, "--diagnose");
        if (diag >= 0 && diag + 1 < args.Length) { ServerTracker.Diagnose(args[diag + 1]); return; }
        if (!args.Contains("--portable") && !Installer.IsRunningInstalled())
        {
            if (Installer.Offer(args)) return; // installed (and launched) or cancelled
        }

        // Restarted as admin for game server ping: wait for the old copy to close.
        int afterIdx = Array.IndexOf(args, "--after");
        int oldPid;
        if (afterIdx >= 0 && afterIdx + 1 < args.Length && int.TryParse(args[afterIdx + 1], out oldPid))
        {
            try { Process.GetProcessById(oldPid).WaitForExit(10000); } catch { }
        }
        // Game server ping was left on: restart as admin (Windows asks). If declined, turn it off.
        else if (ServerModeSaved() && !Elevation.IsAdmin())
        {
            if (Elevation.RelaunchAsAdmin(args)) return;
            SaveServerMode(false);
        }

        ShowSignal = OpenShowSignal();
        bool fresh;
        Mutex mutex;
        try { mutex = new Mutex(true, "NetOverlay_SingleInstance", out fresh); }
        catch (UnauthorizedAccessException) { return; } // an admin copy is already running
        using (mutex)
        {
            if (!fresh) { if (ShowSignal != null) ShowSignal.Set(); return; } // already running: tell it to show itself
            Application.Run(new Overlay(target, corner, opacity));
        }
    }
}

// ---------- self-installer ----------
// Installs per-user (no admin): %LOCALAPPDATA%\Programs\NetOverlay, Start Menu
// shortcut, optional desktop shortcut / start with Windows, and an entry in
// Settings > Apps whose Uninstall runs "NetOverlay.exe --uninstall".
static class Installer
{
    public const string Version = "1.2.0";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NetOverlay";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\NetOverlay"); } }
    static string Exe { get { return Path.Combine(Dir, "NetOverlay.exe"); } }
    static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NetOverlay.lnk"); } }
    static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NetOverlay.lnk"); } }

    public static bool IsRunningInstalled()
    {
        return string.Equals(Path.GetFullPath(Application.ExecutablePath), Path.GetFullPath(Exe),
                             StringComparison.OrdinalIgnoreCase);
    }

    // Returns true if this process should exit (installed and launched, or cancelled);
    // false to just run from where it is.
    public static bool Offer(string[] args)
    {
        bool upgrading = File.Exists(Exe);
        using (var f = new Form())
        {
            f.Text = "NetOverlay " + Version + " Setup";
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = f.MinimizeBox = false;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.Font = new Font("Segoe UI", 9.5f);
            f.AutoScaleMode = AutoScaleMode.Font;
            f.ClientSize = new Size(420, 230);
            try { f.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label { Text = upgrading ? "Update NetOverlay" : "Install NetOverlay",
                                    Font = new Font("Segoe UI", 13f, FontStyle.Bold), AutoSize = true, Location = new Point(18, 14) };
            var info = new Label { Text = "An always-on-top bar showing ping, jitter, packet loss and bandwidth over any game.\n" +
                                          "Installs just for you; no admin needed. Uninstall any time from Settings > Apps.",
                                   Location = new Point(20, 48), Size = new Size(385, 52) };
            var desktop = new CheckBox { Text = "Create a desktop shortcut", Checked = !upgrading || File.Exists(DesktopLink),
                                         AutoSize = true, Location = new Point(22, 108) };
            var startup = new CheckBox { Text = "Start NetOverlay when Windows starts", Checked = !upgrading || HasRunEntry(),
                                         AutoSize = true, Location = new Point(22, 134) };
            var install = new Button { Text = upgrading ? "Update" : "Install", DialogResult = DialogResult.Yes,
                                       Size = new Size(100, 30), Location = new Point(300, 184) };
            var portable = new Button { Text = "Just run it", DialogResult = DialogResult.No,
                                        Size = new Size(100, 30), Location = new Point(192, 184) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel,
                                      Size = new Size(84, 30), Location = new Point(20, 184) };
            f.Controls.AddRange(new Control[] { title, info, desktop, startup, install, portable, cancel });
            f.AcceptButton = install;
            f.CancelButton = cancel;

            var choice = f.ShowDialog();
            if (choice == DialogResult.Cancel) return true;
            if (choice == DialogResult.No) return false;

            try
            {
                Install(desktop.Checked, startup.Checked);
            }
            catch (Exception ex)
            {
                string hint = ex is IOException || ex is UnauthorizedAccessException
                    ? "\n\nIf NetOverlay is running, quit it from its tray icon and run setup again." : "";
                MessageBox.Show("Install failed:\n\n" + ex.Message + hint, "NetOverlay", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return true;
            }
            Process.Start(new ProcessStartInfo(Exe) { WorkingDirectory = Dir });
            return true;
        }
    }

    static void StopOtherCopies()
    {
        int me = Process.GetCurrentProcess().Id;
        foreach (var p in Process.GetProcessesByName("NetOverlay"))
        {
            if (p.Id == me) continue;
            try { p.Kill(); p.WaitForExit(3000); } catch { }
        }
    }

    static void Install(bool desktopShortcut, bool startWithWindows)
    {
        StopOtherCopies();
        Directory.CreateDirectory(Dir);
        File.Copy(Application.ExecutablePath, Exe, true);

        CreateShortcut(StartMenuLink);
        if (desktopShortcut) CreateShortcut(DesktopLink);
        else if (File.Exists(DesktopLink)) File.Delete(DesktopLink);

        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (startWithWindows) run.SetValue("NetOverlay", "\"" + Exe + "\"");
            else run.DeleteValue("NetOverlay", false);
        }

        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", "NetOverlay");
            k.SetValue("DisplayVersion", Version);
            k.SetValue("Publisher", "NetOverlay");
            k.SetValue("DisplayIcon", "\"" + Exe + "\",0");
            k.SetValue("InstallLocation", Dir);
            k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
            k.SetValue("URLInfoAbout", "https://github.com/Michael-Pham1/NetOverlay");
            k.SetValue("EstimatedSize", (int)Math.Max(1, new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        // Remove leftovers from the old script-based installer.
        try { File.Delete(Path.Combine(Dir, "uninstall.ps1")); } catch { }
    }

    public static void Uninstall()
    {
        if (MessageBox.Show("Remove NetOverlay and its settings from this PC?", "Uninstall NetOverlay",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        StopOtherCopies();
        try { File.Delete(StartMenuLink); } catch { }
        try { File.Delete(DesktopLink); } catch { }
        try { using (var r = Registry.CurrentUser.CreateSubKey(RunKey)) r.DeleteValue("NetOverlay", false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\NetOverlay", false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }

        // This exe may be the one in the install folder, so delete the folder after we exit.
        if (Directory.Exists(Dir))
            Process.Start(new ProcessStartInfo("cmd.exe", "/c timeout /t 2 /nobreak >nul & rmdir /s /q \"" + Dir + "\"")
                          { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });

        MessageBox.Show("NetOverlay has been uninstalled.", "NetOverlay", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    static bool HasRunEntry()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue("NetOverlay") != null;
    }

    static void CreateShortcut(string path)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(shellType);
        object link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
        var t = link.GetType();
        t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { Exe });
        t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { Dir });
        t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { Exe + ",0" });
        t.InvokeMember("Description", BindingFlags.SetProperty, null, link, new object[] { "Network stats overlay for games" });
        t.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        Marshal.FinalReleaseComObject(link);
        Marshal.FinalReleaseComObject(shell);
    }
}
