// Game server detection for NetOverlay.
//
// TrafficMonitor listens to Windows' own network event log (the ETW provider
// Microsoft-Windows-Kernel-Network, the same source Resource Monitor uses) to see
// which remote addresses each process is exchanging packets with. It never opens,
// reads or modifies the game process. Starting the event session needs admin.
//
// ServerTracker picks the game (a Steam game, or a full-screen foreground app),
// picks the address it talks to most (UDP first), and pings it once a second.
// If the server ignores pings, it traces the route and pings the last hop that
// answers instead, which is usually within a few ms of the server.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Elevation
{
    public static bool IsAdmin()
    {
        try
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // Starts this exe again as admin (shows the Windows UAC prompt).
    // The new copy waits for this one to exit. Returns false if the user said no.
    public static bool RelaunchAsAdmin(IEnumerable<string> args)
    {
        var keep = new List<string>();
        var a = args.ToArray();
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == "--after") { i++; continue; }
            keep.Add("\"" + a[i] + "\"");
        }
        keep.Add("--after");
        keep.Add(Process.GetCurrentProcess().Id.ToString());
        try
        {
            Process.Start(new ProcessStartInfo(Application.ExecutablePath, string.Join(" ", keep))
                          { Verb = "runas", UseShellExecute = true });
            return true;
        }
        catch (Win32Exception) { return false; } // UAC prompt cancelled
    }
}

sealed class TrafficMonitor : IDisposable
{
    static readonly Guid KernelNetwork = new Guid("7DD42A49-5329-4832-8DFD-43D979153A88");
    readonly string SessionName;

    // ---- ETW interop ----
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern uint StartTrace(out ulong handle, string name, IntPtr properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern uint ControlTrace(ulong handle, string name, IntPtr properties, uint code);
    [DllImport("advapi32.dll")]
    static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint control, byte level,
                                      ulong matchAny, ulong matchAll, uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern ulong OpenTrace(ref EVENT_TRACE_LOGFILE logfile);
    [DllImport("advapi32.dll")]
    static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")]
    static extern uint CloseTrace(ulong handle);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void EventRecordCallback(IntPtr eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    struct EVENT_TRACE_HEADER
    {
        public ushort Size; public ushort FieldTypeFlags; public uint Version;
        public uint ThreadId; public uint ProcessId; public long TimeStamp;
        public Guid Guid; public uint KernelTime; public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header; public uint InstanceId; public uint ParentInstanceId;
        public Guid ParentGuid; public IntPtr MofData; public uint MofLength; public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize; public uint Version; public uint ProviderVersion; public uint NumberOfProcessors;
        public long EndTime; public uint TimerResolution; public uint MaximumFileSize; public uint LogFileMode;
        public uint BuffersWritten; public Guid LogInstanceGuid; public IntPtr LoggerName; public IntPtr LogFileName;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 172)] public byte[] TimeZone;
        public long BootTime; public long PerfFreq; public long StartTime; public uint ReservedFlags; public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct EVENT_TRACE_LOGFILE
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)] public string LoggerName;
        public long CurrentTime; public uint BuffersRead; public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent; public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback; public uint BufferSize; public uint Filled; public uint EventsLost;
        [MarshalAs(UnmanagedType.FunctionPtr)] public EventRecordCallback EventRecordCallback;
        public uint IsKernelTrace; public IntPtr Context;
    }

    // EVENT_TRACE_PROPERTIES followed by room for the session name.
    static IntPtr NewProperties()
    {
        const int structSize = 120, size = structSize + 1024;
        IntPtr p = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, p, size);
        Marshal.WriteInt32(p, 0, size);           // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);             // Wnode.ClientContext: QPC timestamps
        Marshal.WriteInt32(p, 44, 0x00020000);    // Wnode.Flags: WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);            // BufferSize (KB)
        Marshal.WriteInt32(p, 64, 0x00000100);    // LogFileMode: EVENT_TRACE_REAL_TIME_MODE
        Marshal.WriteInt32(p, 68, 1);             // FlushTimer (s)
        int nameOffsets = 104 + IntPtr.Size;      // after LoggerThreadId (a HANDLE)
        Marshal.WriteInt32(p, nameOffsets, 0);            // LogFileNameOffset
        Marshal.WriteInt32(p, nameOffsets + 4, structSize); // LoggerNameOffset
        return p;
    }

    void StopSession()
    {
        IntPtr p = NewProperties();
        try { ControlTrace(0, SessionName, p, 1 /*EVENT_TRACE_CONTROL_STOP*/); }
        finally { Marshal.FreeHGlobal(p); }
    }

    // ---- traffic bookkeeping ----
    public sealed class Usage
    {
        public readonly Dictionary<IPAddress, long> Udp = new Dictionary<IPAddress, long>();
        public readonly Dictionary<IPAddress, long> Tcp = new Dictionary<IPAddress, long>();
    }

    readonly object gate = new object();
    Dictionary<int, Usage> window = new Dictionary<int, Usage>();
    HashSet<IPAddress> localAddresses = new HashSet<IPAddress>();
    DateTime localsAt = DateTime.MinValue;

    ulong session, consumer;
    Thread pump;
    readonly EventRecordCallback callback;
    volatile bool disposed;

    public TrafficMonitor(string sessionName = "NetOverlay-Traffic")
    {
        SessionName = sessionName;
        callback = OnEvent;
        RefreshLocals();

        IntPtr props = NewProperties();
        try
        {
            uint rc = StartTrace(out session, SessionName, props);
            if (rc == 183) // ERROR_ALREADY_EXISTS: left over from a crash
            {
                StopSession();
                Marshal.FreeHGlobal(props);
                props = NewProperties();
                rc = StartTrace(out session, SessionName, props);
            }
            if (rc != 0) throw new Win32Exception((int)rc);
        }
        finally { Marshal.FreeHGlobal(props); }

        var provider = KernelNetwork;
        uint en = EnableTraceEx2(session, ref provider, 1 /*ENABLE*/, 5 /*verbose*/,
                                 0x30 /*IPv4 | IPv6*/, 0, 0, IntPtr.Zero);
        if (en != 0) { StopSession(); throw new Win32Exception((int)en); }

        var log = new EVENT_TRACE_LOGFILE
        {
            LoggerName = SessionName,
            ProcessTraceMode = 0x00000100 /*REAL_TIME*/ | 0x10000000 /*EVENT_RECORD*/,
            EventRecordCallback = callback,
        };
        consumer = OpenTrace(ref log);
        if (consumer == ulong.MaxValue || consumer == 0xFFFFFFFFUL)
        {
            StopSession();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        pump = new Thread(() => { try { ProcessTrace(new[] { consumer }, 1, IntPtr.Zero, IntPtr.Zero); } catch { } })
               { IsBackground = true, Name = "ETW pump" };
        pump.Start();
    }

    void RefreshLocals()
    {
        var set = new HashSet<IPAddress>();
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var u in n.GetIPProperties().UnicastAddresses)
                    set.Add(u.Address);
        }
        catch { }
        lock (gate) { localAddresses = set; localsAt = DateTime.UtcNow; }
    }

    // EVENT_RECORD: EventHeader.EventDescriptor.Id at 40, UserDataLength at 86, UserData at 88 + pointer.
    void OnEvent(IntPtr rec)
    {
        if (disposed) return;
        try
        {
            int id = (ushort)Marshal.ReadInt16(rec, 40);
            bool udp, v6;
            switch (id)
            {
                case 10: case 11: udp = false; v6 = false; break; // TCP IPv4 send / receive
                case 26: case 27: udp = false; v6 = true; break;  // TCP IPv6 send / receive
                case 42: case 43: udp = true; v6 = false; break;  // UDP IPv4 send / receive
                case 58: case 59: udp = true; v6 = true; break;   // UDP IPv6 send / receive
                default: return;
            }
            int len = (ushort)Marshal.ReadInt16(rec, 86);
            IntPtr data = Marshal.ReadIntPtr(rec, 88 + IntPtr.Size);
            if (data == IntPtr.Zero || len < (v6 ? 44 : 20)) return;

            int pid = Marshal.ReadInt32(data, 0);
            int size = Marshal.ReadInt32(data, 4);
            IPAddress a, b;
            if (!v6)
            {
                a = new IPAddress((long)(uint)Marshal.ReadInt32(data, 8));
                b = new IPAddress((long)(uint)Marshal.ReadInt32(data, 12));
            }
            else
            {
                var buf = new byte[16];
                Marshal.Copy(data + 8, buf, 0, 16); a = new IPAddress(buf);
                Marshal.Copy(data + 24, buf, 0, 16); b = new IPAddress(buf);
            }

            lock (gate)
            {
                IPAddress remote = localAddresses.Contains(a) ? b : a;
                Usage u;
                if (!window.TryGetValue(pid, out u)) window[pid] = u = new Usage();
                var d = udp ? u.Udp : u.Tcp;
                long have;
                d.TryGetValue(remote, out have);
                d[remote] = have + Math.Max(size, 1);
            }
        }
        catch { }
    }

    // Returns traffic since the last call, per process id.
    public Dictionary<int, Usage> TakeWindow()
    {
        if ((DateTime.UtcNow - localsAt).TotalSeconds > 30) RefreshLocals();
        lock (gate)
        {
            var w = window;
            window = new Dictionary<int, Usage>();
            return w;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { CloseTrace(consumer); } catch { }
        try { StopSession(); } catch { }
    }
}

sealed class ServerTracker : IDisposable
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    readonly TrafficMonitor monitor;
    readonly Thread decider, pinger;
    volatile bool running = true;
    readonly Dictionary<int, string> paths = new Dictionary<int, string>();
    readonly int self = Process.GetCurrentProcess().Id;

    public readonly PingStats Stats = new PingStats();

    // Read by the UI thread.
    volatile IPAddress server;      // what the game talks to
    volatile IPAddress pingHost;    // what we actually ping (server, or the last hop before it)
    volatile string gameName;
    volatile bool approximate, unreachable, confirmed; // confirmed: pingHost has replied
    int gamePid, quietWindows;

    public ServerTracker()
    {
        monitor = new TrafficMonitor();
        decider = new Thread(DecideLoop) { IsBackground = true, Name = "server picker" };
        pinger = new Thread(PingLoop) { IsBackground = true, Name = "server ping" };
        decider.Start();
        pinger.Start();
    }

    public bool HasServer { get { return server != null && pingHost != null && confirmed && !unreachable; } }
    public bool Approximate { get { return approximate; } }

    public string Describe()
    {
        var s = server;
        if (s == null) return "no game traffic seen";
        string text = s + (gameName != null ? " (" + gameName + ")" : "");
        if (unreachable) text += " - doesn't answer pings";
        else if (approximate) text += " ~hop";
        return text;
    }

    // ---- which game, which server ----

    void DecideLoop()
    {
        while (running)
        {
            Thread.Sleep(3000);
            if (!running) break;
            try { Decide(monitor.TakeWindow()); } catch { }
        }
    }

    static long PublicBytes(Dictionary<IPAddress, long> d)
    {
        return d.Where(kv => IsPublic(kv.Key)).Sum(kv => kv.Value);
    }

    void Decide(Dictionary<int, TrafficMonitor.Usage> w)
    {
        w.Remove(self); w.Remove(0); w.Remove(4);
        Func<int, long> traffic = pid =>
        {
            TrafficMonitor.Usage u;
            return w.TryGetValue(pid, out u) ? PublicBytes(u.Udp) + PublicBytes(u.Tcp) : 0;
        };

        // Stick with the current game while it's still talking.
        int pick = gamePid != 0 && traffic(gamePid) > 0 ? gamePid : 0;
        if (pick == 0)
        {
            // Otherwise: the busiest Steam game, else a full-screen foreground app.
            // Real-time game traffic is UDP, so rank by that first (keeps tools that
            // live in the Steam folder, like Wallpaper Engine, from winning).
            Func<int, long> udpTraffic = pid => PublicBytes(w[pid].Udp);
            pick = w.Keys.Where(p => IsSteamGame(p) && traffic(p) > 0)
                         .OrderByDescending(udpTraffic).ThenByDescending(traffic).FirstOrDefault();
            if (pick == 0)
            {
                int fg = FullScreenForegroundPid();
                if (fg != 0 && traffic(fg) > 0) pick = fg;
            }
        }

        IPAddress best = null;
        if (pick != 0)
        {
            var u = w[pick];
            var udp = u.Udp.Where(kv => IsPublic(kv.Key)).OrderByDescending(kv => kv.Value).ToList();
            var tcp = u.Tcp.Where(kv => IsPublic(kv.Key)).OrderByDescending(kv => kv.Value).ToList();
            if (udp.Count > 0 && udp.Sum(kv => kv.Value) >= 1000) best = udp[0].Key;
            else if (tcp.Count > 0) best = tcp[0].Key;
            else if (udp.Count > 0) best = udp[0].Key;
        }

        if (best == null)
        {
            // Allow a short gap (loading screens) before dropping the server.
            if (++quietWindows >= 3) { server = null; gamePid = 0; gameName = null; }
            return;
        }
        quietWindows = 0;
        if (pick != gamePid)
        {
            gamePid = pick;
            string path = PathOf(pick);
            gameName = path != null ? System.IO.Path.GetFileName(path) : null;
        }
        if (!best.Equals(server)) server = best;
    }

    string PathOf(int pid)
    {
        string p;
        if (paths.TryGetValue(pid, out p)) return p;
        p = null;
        IntPtr h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (h != IntPtr.Zero)
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(h, 0, sb, ref size)) p = sb.ToString();
            CloseHandle(h);
        }
        if (paths.Count > 500) paths.Clear();
        paths[pid] = p;
        return p;
    }

    bool IsSteamGame(int pid)
    {
        string p = PathOf(pid);
        return p != null && p.IndexOf(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static int FullScreenForegroundPid()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return 0;
        RECT r;
        if (!GetWindowRect(fg, out r)) return 0;
        var screen = Screen.FromHandle(fg).Bounds;
        if (r.Left > screen.Left || r.Top > screen.Top || r.Right < screen.Right || r.Bottom < screen.Bottom) return 0;
        int pid;
        GetWindowThreadProcessId(fg, out pid);
        return pid;
    }

    static bool IsPublic(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] >= 224) return false;            // this-net, private, multicast/reserved
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;            // private
            if (b[0] == 192 && b[1] == 168) return false;                         // private
            if (b[0] == 169 && b[1] == 254) return false;                         // link-local
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;           // carrier NAT
            return true;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return false;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false;                              // unique local
            return true;
        }
        return false;
    }

    // ---- pinging it ----

    void PingLoop()
    {
        IPAddress tracking = null;
        int failsInARow = 0;
        bool everAnswered = false, traced = false;
        using (var p = new Ping())
        {
            while (running)
            {
                var started = DateTime.UtcNow;
                var s = server;
                if (!Equals(s, tracking))
                {
                    tracking = s;
                    pingHost = s;
                    approximate = unreachable = false;
                    failsInARow = 0; everAnswered = traced = confirmed = false;
                    Stats.Clear();
                }

                var host = pingHost;
                if (host != null)
                {
                    long ms = Send(p, host, 900, 128);
                    Stats.Add(ms);
                    if (ms >= 0) { everAnswered = true; confirmed = true; failsInARow = 0; unreachable = false; }
                    else failsInARow++;

                    // Server never answers pings: find the closest hop that does.
                    if (!everAnswered && !traced && failsInARow >= 4)
                    {
                        traced = true;
                        var hop = LastHopBefore(p, s);
                        if (!Equals(server, s)) continue; // server changed while tracing
                        Stats.Clear();
                        if (hop != null) { pingHost = hop; approximate = true; confirmed = false; }
                        else unreachable = true;
                    }
                }

                var wait = 1000 - (int)(DateTime.UtcNow - started).TotalMilliseconds;
                if (wait > 0) Thread.Sleep(wait);
            }
        }
    }

    static long Send(Ping p, IPAddress host, int timeout, int ttl)
    {
        try
        {
            var r = p.Send(host, timeout, new byte[32], new PingOptions(ttl, true));
            return r.Status == IPStatus.Success ? r.RoundtripTime : -1;
        }
        catch { return -1; }
    }

    IPAddress LastHopBefore(Ping p, IPAddress dest)
    {
        IPAddress last = null;
        int silent = 0;
        for (int ttl = 1; ttl <= 30 && running && Equals(server, dest); ttl++)
        {
            PingReply r;
            try { r = p.Send(dest, 700, new byte[32], new PingOptions(ttl, true)); }
            catch { r = null; }
            if (r != null && r.Status == IPStatus.Success) return dest; // it answers after all
            if (r != null && r.Status == IPStatus.TtlExpired && r.Address != null)
            {
                if (IsPublic(r.Address)) last = r.Address;
                silent = 0;
            }
            else if (last != null && ++silent >= 5) break; // past the last responsive hop
        }
        // Only trust a hop that sits right next to the server. A hop still inside your
        // ISP (common with cloud hosts that hide their routes) would read too low.
        return last != null && SameNetwork(last, dest) ? last : null;
    }

    static bool SameNetwork(IPAddress a, IPAddress b)
    {
        if (a.AddressFamily != b.AddressFamily) return false;
        var x = a.GetAddressBytes(); var y = b.GetAddressBytes();
        int bytes = a.AddressFamily == AddressFamily.InterNetwork ? 2 : 6; // same /16 or /48
        for (int i = 0; i < bytes; i++) if (x[i] != y[i]) return false;
        return true;
    }

    public void Dispose()
    {
        running = false;
        monitor.Dispose();
    }

    // "NetOverlay.exe --diagnose <file>" (as admin): watch traffic for 15 s and write
    // what was seen, to check detection works on a given PC / game.
    public static void Diagnose(string file)
    {
        var sb = new StringBuilder();
        sb.AppendLine("NetOverlay diagnose " + DateTime.Now.ToString("s") + "  admin=" + Elevation.IsAdmin());
        try
        {
            using (var m = new TrafficMonitor("NetOverlay-Diagnose"))
            {
                var total = new Dictionary<int, TrafficMonitor.Usage>();
                for (int i = 0; i < 5; i++)
                {
                    Thread.Sleep(3000);
                    foreach (var kv in m.TakeWindow())
                    {
                        TrafficMonitor.Usage u;
                        if (!total.TryGetValue(kv.Key, out u)) total[kv.Key] = u = new TrafficMonitor.Usage();
                        foreach (var e in kv.Value.Udp) { long h; u.Udp.TryGetValue(e.Key, out h); u.Udp[e.Key] = h + e.Value; }
                        foreach (var e in kv.Value.Tcp) { long h; u.Tcp.TryGetValue(e.Key, out h); u.Tcp[e.Key] = h + e.Value; }
                    }
                }
                var helper = new ServerTrackerNames();
                foreach (var kv in total.OrderByDescending(kv => kv.Value.Udp.Values.Sum() + kv.Value.Tcp.Values.Sum()).Take(12))
                {
                    sb.AppendLine(string.Format("pid {0} {1}  udp={2}B tcp={3}B", kv.Key, helper.Name(kv.Key),
                                                kv.Value.Udp.Values.Sum(), kv.Value.Tcp.Values.Sum()));
                    foreach (var e in kv.Value.Udp.OrderByDescending(e => e.Value).Take(3))
                        sb.AppendLine("    udp " + e.Key + "  " + e.Value + "B" + (IsPublic(e.Key) ? "" : " (private)"));
                    foreach (var e in kv.Value.Tcp.OrderByDescending(e => e.Value).Take(3))
                        sb.AppendLine("    tcp " + e.Key + "  " + e.Value + "B" + (IsPublic(e.Key) ? "" : " (private)"));
                }
                if (total.Count == 0) sb.AppendLine("No traffic events received.");
            }
        }
        catch (Exception ex) { sb.AppendLine("ERROR: " + ex); }
        System.IO.File.WriteAllText(file, sb.ToString());
    }

    sealed class ServerTrackerNames
    {
        public string Name(int pid)
        {
            try { return Process.GetProcessById(pid).ProcessName; } catch { return "?"; }
        }
    }
}
