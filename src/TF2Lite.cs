// TF2Lite v2 - lightweight controller for Jonsbo TF2-360SC LCD (Android-over-adb screen)
// Reverse-engineered protocol (AA F5 packets over adb-forwarded TCP):
//   Set_BackgroundImage : AA F5 29 00 00 22 [type] [showData LE16] [unit x3] [name x32] [sum]
//   Set_ThemeImage      : AA F5 29 00 00 35 01 [theme] [type] [showData LE16] [unit x3] [name x32] [sum]
//   Set_FanData         : AA F5 26 00 00 15 then 29 sensor fields (see BuildFanData), checksum
//   DisplayDataByProject: AA F5 68 00 01 35 04 1E + 4 data items + Theme4.gif/colors/angle/checksum
// (length-field values replicate the official app byte-for-byte; dd/fan packets are actually shorter)
// C#5 syntax only - compiled with .NET Framework csc.exe
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Linq;
using System.Threading;
using LibreHardwareMonitor.Hardware;

class TF2Lite
{
    const int ScreenW = 480;
    const int ScreenH = 480;
    const int LocalPort = 23535;
    const string PlayerPkg = "com.hr.cpuinfoshow";

    static string adbPath;
    static Socket sock;
    static string serial;
    static volatile bool closingScreen;
    static Computer computer;
    static UpdateVisitor visitor = new UpdateVisitor();
    static Dictionary<string, double> s = new Dictionary<string, double>();
    static string appDir = AppDomain.CurrentDomain.BaseDirectory;
    static PrivateFontCollection bigPfc;
    static PrivateFontCollection textPfc;
    static PrivateFontCollection degPfc;
    static Font cachedBigFont;
    static Font cachedSmallFont;
    static Font cachedDegFont;
    static readonly object SockSync = new object();
    static ConsoleCtrlDelegate consoleHandler;
    static Image cachedBaseImage;
    static string cachedBaseImagePath;
    static DateTime cachedBaseImageWriteUtc;

    delegate bool ConsoleCtrlDelegate(int ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);

    static void InstallConsoleShutdownHandler()
    {
        if (consoleHandler != null) return;
        consoleHandler = new ConsoleCtrlDelegate(OnConsoleCtrl);
        SetConsoleCtrlHandler(consoleHandler, true);
    }

    static bool OnConsoleCtrl(int ctrlType)
    {
        // CTRL_CLOSE_EVENT=2. Logoff/shutdown console events are not delivered to processes that
        // load user32/gdi32, so those are handled by SessionWindow below.
        if (ctrlType == 2 || ctrlType == 5 || ctrlType == 6) CloseScreenFor("console event " + ctrlType);
        return false;
    }

    static readonly object CloseSync = new object();
    static volatile bool resumePending;

    // Mirrors J-Center: stop the data stream, send Set_ImageVideoOrDelete(0, "CloseDefault.mp4").
    static void CloseScreenFor(string reason)
    {
        lock (CloseSync)
        {
            if (closingScreen) return;
            closingScreen = true;
            LogShutdownEvent(reason);
            try { LogShutdownEvent("close ack " + TrySendVendorClosePacket()); }
            catch (Exception ex) { LogShutdownEvent("close error " + ex.Message); }
        }
    }

    // Mirrors J-Center resume: re-enable the stream and broadcast mmi.turn.on.screen.
    static void ReopenScreenFor(string reason)
    {
        lock (CloseSync)
        {
            LogShutdownEvent(reason);
            if (!closingScreen) return;
            closingScreen = false;
            resumePending = true;
        }
    }

    // Hidden top-level window (not message-only) so it receives WM_QUERYENDSESSION,
    // WM_ENDSESSION and WM_POWERBROADCAST.
    class SessionWindow : System.Windows.Forms.NativeWindow
    {
        const int WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, WM_POWERBROADCAST = 0x0218;
        const int PBT_APMSUSPEND = 0x0004, PBT_APMRESUMESUSPEND = 0x0007, PBT_APMRESUMEAUTOMATIC = 0x0012;

        public SessionWindow()
        {
            System.Windows.Forms.CreateParams cp = new System.Windows.Forms.CreateParams();
            cp.Caption = "TF2LiteSession";
            CreateHandle(cp);
        }

        protected override void WndProc(ref System.Windows.Forms.Message m)
        {
            switch (m.Msg)
            {
                case WM_QUERYENDSESSION:
                    CloseScreenFor("WM_QUERYENDSESSION");
                    m.Result = (IntPtr)1;
                    return;
                case WM_ENDSESSION:
                    if (m.WParam == IntPtr.Zero) ReopenScreenFor("WM_ENDSESSION cancelled");
                    m.Result = IntPtr.Zero;
                    return;
                case WM_POWERBROADCAST:
                    int ev = m.WParam.ToInt32();
                    if (ev == PBT_APMSUSPEND) CloseScreenFor("PBT_APMSUSPEND");
                    else if (ev == PBT_APMRESUMEAUTOMATIC || ev == PBT_APMRESUMESUSPEND) ReopenScreenFor("resume " + ev);
                    m.Result = (IntPtr)1;
                    return;
            }
            base.WndProc(ref m);
        }
    }

    static void StartSessionWatcher()
    {
        Thread t = new Thread(delegate ()
        {
            SessionWindow w = new SessionWindow();
            System.Windows.Forms.Application.Run();
            GC.KeepAlive(w);
        });
        t.IsBackground = true;
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    // Returns true when the caller must re-send its theme/background after a resume.
    static bool TakeResume()
    {
        if (!resumePending) return false;
        resumePending = false;
        RunAdb("-s " + serial + " shell am broadcast -a mmi.turn.on.screen");
        return true;
    }

    static void LogShutdownEvent(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(appDir, "tf2lite_shutdown.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine);
        }
        catch { }
    }

    static int Main(string[] args)
    {
        try
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            adbPath = Path.Combine(exeDir, "adb.exe");
            if (!File.Exists(adbPath))
            {
                Console.Error.WriteLine("ERROR: adb.exe not found next to TF2Lite.exe");
                return 2;
            }

            InstallConsoleShutdownHandler();

            string cmd = args.Length > 0 ? args[0] : "";
            if (cmd == "close" || cmd == "shutdown") return DoClose();
            if (cmd == "set" && args.Length >= 2) return DoSet(args[1], false);
            if (cmd == "fix") return DoSet(Path.Combine(exeDir, "screen.jpg"), true);
            if (cmd == "theme" && args.Length >= 2)
            {
                int n;
                if (!int.TryParse(args[1], out n) || n < 1 || n > 8)
                {
                    Console.Error.WriteLine("theme index must be 1-8");
                    return 1;
                }
                return DoTheme(n, false);
            }
            if (cmd == "monitor")
            {
                bool once = false;
                string imgArg = null;
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "once") once = true;
                    else imgArg = args[i];
                }
                return DoMonitor(once, imgArg);
            }
            if (cmd == "watch")
            {
                int theme = 0;
                bool once = false;
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "once") once = true;
                    else
                    {
                        int n;
                        if (int.TryParse(args[i], out n) && n >= 1 && n <= 8) theme = n;
                    }
                }
                return DoWatch(theme, once);
            }

            Console.WriteLine("TF2Lite v2 - Jonsbo TF2-360SC screen controller (lightweight)");
            Console.WriteLine("Usage:");
            Console.WriteLine("  TF2Lite.exe set <image>        show a custom 480x480 image, then exit");
            Console.WriteLine("  TF2Lite.exe fix                restart screen player + re-apply screen.jpg");
            Console.WriteLine("  TF2Lite.exe close              send the official shutdown/close-screen packet");
            Console.WriteLine("  TF2Lite.exe theme <1-8>        switch to official template N");
            Console.WriteLine("  TF2Lite.exe watch [1-8] [once] keep-alive stream with template N background");
            Console.WriteLine("  TF2Lite.exe monitor [once]     Theme4.gif + live CPU/GPU temperatures");
            Console.WriteLine("                                 and GPU load (admin needed for CPU temp)");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return 9;
        }
    }

    // ---------- adb plumbing ----------

    static string WaitForDevice(int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            string outp = RunAdb("devices");
            foreach (string raw in outp.Split('\n'))
            {
                string line = raw.Trim();
                if (line.EndsWith("\tdevice"))
                    return line.Substring(0, line.Length - "\tdevice".Length).Trim();
            }
            Thread.Sleep(1000);
        }
        return null;
    }

    static string RunAdb(string adbArgs)
    {
        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = adbPath;
        psi.Arguments = adbArgs;
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        using (Process proc = Process.Start(psi))
        {
            string o = proc.StandardOutput.ReadToEnd();
            proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            return o == null ? "" : o;
        }
    }

    static void PushFile(string localPath, string remoteName)
    {
        RunAdb("-s " + serial + " push \"" + localPath + "\" \"/storage/emulated/0/" + remoteName + "\"");
    }

    // ---------- packet plumbing ----------

    static byte Sum(List<byte> l)
    {
        byte x = 0;
        foreach (byte b in l) x = (byte)((x + b) & 0xFF);
        return x;
    }

    static byte[] StrField(string val, int size)
    {
        byte[] b = System.Text.Encoding.ASCII.GetBytes(val);
        if (b.Length > size) throw new Exception("field too long: " + val);
        byte[] r = new byte[size];
        Array.Copy(b, r, b.Length);
        return r;
    }

    static byte[] UnitField(string unit)
    {
        byte[] b = System.Text.Encoding.ASCII.GetBytes(unit);
        byte[] r = new byte[3];
        Array.Copy(b, r, Math.Min(b.Length, 3));
        return r;
    }

    static bool IsVendorClosePacket(byte[] p)
    {
        return p != null && p.Length == 39 && p[0] == 0xAA && p[1] == 0xF5 && p[5] == 0x1F;
    }

    static string SendPacket(byte[] p, int holdMs)
    {
        if (closingScreen && !IsVendorClosePacket(p)) return "STOPPED";
        lock (SockSync) return SendPacketLocked(p, holdMs);
    }

    static string SendPacketLocked(byte[] p, int holdMs)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (sock == null || !sock.Connected)
                {
                    // Only (re)create the adb port forward when reconnecting: spawning adb for every packet
                    // costs a process every 3 s and can stall long enough at shutdown to lose the close packet.
                    RunAdb("-s " + serial + " forward tcp:" + LocalPort + " tcp:22222");
                    if (sock != null) { try { sock.Close(); } catch { } }
                    sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    sock.Connect("127.0.0.1", LocalPort);
                }
                sock.Send(p);
                Thread.Sleep(400);
                string ack = "";
                if (sock.Available > 0)
                {
                    byte[] buf = new byte[8];
                    int n = sock.Receive(buf);
                    for (int i = 0; i < n; i++) ack += buf[i].ToString("X2");
                }
                if (holdMs > 400) Thread.Sleep(holdMs - 400);
                return ack;
            }
            catch
            {
                try { sock.Close(); } catch { }
                sock = null;
                Thread.Sleep(500);
            }
        }
        return "ERR";
    }

    // Official J-Center shutdown packet: Set_ImageVideoOrDelete("CloseDefault.mp4").
    // The length field is decimal 35 even though the wire packet is 39 bytes; this mirrors the vendor app exactly.
    static byte[] BuildVendorClosePacket()
    {
        List<byte> p = new List<byte>();
        p.Add(0xAA); p.Add(0xF5);
        p.AddRange(BitConverter.GetBytes((ushort)35));
        p.Add(0x00); p.Add(0x1F);
        p.AddRange(StrField("CloseDefault.mp4", 32));
        p.Add(Sum(p));
        return p.ToArray();
    }

    static string SendVendorClosePacket(int holdMs)
    {
        return SendPacket(BuildVendorClosePacket(), holdMs);
    }

    static string TrySendVendorClosePacket()
    {
        if (string.IsNullOrEmpty(serial))
        {
            serial = WaitForDevice(2);
            if (serial == null) return "NO_DEVICE";
        }
        return SendVendorClosePacket(600);
    }

    static int DoClose()
    {
        serial = WaitForDevice(15);
        if (serial == null) { Console.Error.WriteLine("ERROR: screen not found"); return 3; }
        string ack = SendVendorClosePacket(1500);
        bool ok = ack == "30" || ack == "31";
        Console.WriteLine("[*] sent official close packet (CloseDefault.mp4), ack: " + ack + (ok ? " (success)" : ""));
        return ok ? 0 : 4;
    }

    // ---------- commands ----------

    static int DoSet(string imgPath, bool fixFirst)
    {
        serial = WaitForDevice(30);
        if (serial == null) { Console.Error.WriteLine("ERROR: screen not found"); return 3; }
        Console.WriteLine("[1/4] screen found: " + serial);
        if (fixFirst) RestartPlayer();

        string tmp = Path.Combine(Path.GetTempPath(), "tf2lite_480.jpg");
        ResizeImage(Path.GetFullPath(imgPath), tmp);
        Console.WriteLine("[2/4] resized to 480x480");
        PushFile(tmp, "tf2lite.jpg");
        Console.WriteLine("[3/4] image pushed");

        List<byte> p = new List<byte>();
        p.Add(0xAA); p.Add(0xF5);
        p.AddRange(BitConverter.GetBytes((ushort)41));
        p.Add(0x00); p.Add(0x22); p.Add(0x01);
        p.AddRange(BitConverter.GetBytes((ushort)0));
        p.AddRange(UnitField("C"));
        p.AddRange(StrField("tf2lite.jpg", 32));
        p.Add(Sum(p));
        string ack = SendPacket(p.ToArray(), 3000);
        Console.WriteLine("[4/4] ack: " + ack + (ack == "30" ? " (success)" : ""));
        return ack == "30" ? 0 : 4;
    }

    static void RestartPlayer()
    {
        Console.WriteLine("[*] restarting screen player app...");
        RunAdb("shell am force-stop " + PlayerPkg);
        Thread.Sleep(3000);
        RunAdb("shell monkey -p " + PlayerPkg + " 1");
        Thread.Sleep(6000);
    }

    // backgrounds bundled under <exe>\themes\: theme1 = logo230313.gif, themeN = themeN.(png|gif)
    static int DoTheme(int n, bool restartFirst)
    {
        serial = WaitForDevice(30);
        if (serial == null) { Console.Error.WriteLine("ERROR: screen not found"); return 3; }
        string themesDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "themes");
        string bg = null;
        foreach (string cand in new string[] {
            Path.Combine(themesDir, "theme" + n + ".png"),
            Path.Combine(themesDir, "theme" + n + ".gif"),
            Path.Combine(themesDir, "theme" + n + ".jpg"),
            n == 1 ? Path.Combine(themesDir, "logo230313.gif") : null })
        {
            if (cand != null && File.Exists(cand)) { bg = cand; break; }
        }
        if (bg == null) { Console.Error.WriteLine("ERROR: no background for theme " + n + " in " + themesDir); return 1; }
        string remoteName = Path.GetFileName(bg);

        if (restartFirst) RestartPlayer();
        PushFile(bg, remoteName);
        Console.WriteLine("[*] pushed " + remoteName);

        // official default-theme pattern: plain background command, player infers layout from the file
        List<byte> p = new List<byte>();
        p.Add(0xAA); p.Add(0xF5);
        p.AddRange(BitConverter.GetBytes((ushort)41));
        p.Add(0x00); p.Add(0x22); p.Add(0x01);
        p.AddRange(BitConverter.GetBytes((ushort)0));
        p.AddRange(UnitField("C"));
        p.AddRange(StrField(remoteName, 32));
        p.Add(Sum(p));
        string ack = SendPacket(p.ToArray(), 3000);
        Console.WriteLine("[*] theme " + n + " ack: " + ack + (ack == "30" ? " (success)" : "") + " (static preview; use watch to keep it alive)");
        return ack == "30" ? 0 : 4;
    }

    // ---------- monitor: native animated data theme ----------
    // The player itself animates Theme4.gif and draws the text. We send the project=0x1E
    // layout/background packet once, then keep a continuous 0x15 sensor stream alive.

    static int DoMonitor(bool once, string imgArg)
    {
        serial = WaitForDevice(30);
        if (serial == null) { Console.Error.WriteLine("ERROR: screen not found"); return 3; }
        Console.WriteLine("[*] screen found: " + serial);
        if (!once) StartSessionWatcher();
        RunAdb("shell am broadcast -a mmi.turn.on.screen");

        bool fixedBg = !string.IsNullOrEmpty(imgArg) && File.Exists(imgArg);
        string localBg = fixedBg ? imgArg : ResolveBackground();
        if (localBg == null) { Console.Error.WriteLine("ERROR: themes\\theme4.gif not found"); return 1; }
        string remoteName = RemoteNameFor(localBg);
        PushFile(localBg, remoteName);
        Console.WriteLine("[*] native background pushed as " + remoteName);
        DateTime bgStamp = BackgroundStamp(localBg);
        int layout = fixedBg ? DefaultLayout : ResolveLayout(localBg);

        try
        {
            computer = new Computer();
            computer.IsCpuEnabled = true;
            computer.IsGpuEnabled = true;
            computer.IsMemoryEnabled = true;
            computer.IsStorageEnabled = true;
            computer.Open();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[!] sensor init failed: " + ex.Message);
            computer = null;
        }
        if (computer == null || !HasCpuTemp())
            Console.Error.WriteLine("[!] note: run as ADMIN for CPU temperature (GPU temp shown instead)");

        Console.WriteLine("[*] data-theme stream every 3s" + (once ? " (single)" : " - Ctrl+C to stop"));
        int tick = 0;
        int sendErrors = 0;
        while (true)
        {
            try
            {
                if (TakeResume()) { tick = 0; LogShutdownEvent("monitor resumed"); }
                if (closingScreen) { Thread.Sleep(1000); continue; }
                if (!fixedBg)
                {
                    // TF2Background.exe writes tf2lite.ini; pick up a new background without a restart.
                    string wanted = ResolveBackground();
                    int wantedLayout = wanted == null ? layout : ResolveLayout(wanted);
                    bool sameFile = wanted != null && string.Equals(wanted, localBg, StringComparison.OrdinalIgnoreCase) &&
                                    BackgroundStamp(wanted) == bgStamp;
                    if (sameFile && wantedLayout != layout)
                    {
                        layout = wantedLayout;
                        tick = 0;  // same background, new layout: just re-send the data theme
                        Console.WriteLine("[*] layout changed to theme " + layout);
                    }
                    else if (wanted != null && !sameFile)
                    {
                        layout = wantedLayout;
                        string newRemote = RemoteNameFor(wanted);
                        PushFile(wanted, newRemote);
                        if (newRemote != remoteName && remoteName.StartsWith("bg_"))
                            RunAdb("-s " + serial + " shell rm -f \"/storage/emulated/0/" + remoteName + "\"");
                        localBg = wanted;
                        remoteName = newRemote;
                        bgStamp = BackgroundStamp(wanted);
                        tick = 0;  // re-send the data theme so the player switches background
                        Console.WriteLine("[*] background changed to " + Path.GetFileName(wanted) + " (" + remoteName + ")");
                    }
                }
                if (computer != null) computer.Accept(visitor);
                Collect();

                if (tick == 0)
                {
                    string ackTheme = SendPacket(BuildDisplayDataPacket(remoteName, layout), 900);
                    Console.WriteLine("[*] data theme ack: " + ackTheme);
                    // The first fan packet can arrive while the player is still resuming/replaying the theme;
                    // send one warm-up update immediately and normal updates afterwards.
                    SendPacket(BuildFanData(), 500);
                }

                string ack = SendPacket(BuildFanData(), 500);
                tick++;
                sendErrors = ack == "ERR" ? sendErrors + 1 : 0;
                if (sendErrors >= 3)
                {
                    Console.Error.WriteLine("[!] repeated send errors; re-sending data theme");
                    SendPacket(BuildDisplayDataPacket(remoteName, layout), 700);
                    sendErrors = 0;
                }
                if (once)
                {
                    Console.WriteLine("[*] done, ack " + ack + " | cpu " + G("cpuT") + " gpu " + G("gpuT") + " load " + G("gpuLoad") + "%");
                    return 0;
                }
                if (tick % 20 == 0)
                    Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] cpu " + G("cpuT") + "C  gpu " + G("gpuT") + "C  gpuLoad " + G("gpuLoad") + "%  ack " + ack);
                Thread.Sleep(2500);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[!] " + ex.Message);
                Thread.Sleep(1000);
                if (once) return 8;
            }
            if (once) return 0;
        }
    }

    // ---------- background selection (shared with TF2Background.exe via tf2lite.ini) ----------

    static string IniPath() { return Path.Combine(appDir, "tf2lite.ini"); }

    static string ReadIni(string key)
    {
        try
        {
            if (!File.Exists(IniPath())) return null;
            foreach (string raw in File.ReadAllLines(IniPath()))
            {
                string line = raw.Trim();
                if (line.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                    return line.Substring(key.Length + 1).Trim();
            }
        }
        catch { }
        return null;
    }

    static string ReadIniBackground() { return ReadIni("background"); }

    // Official theme number whose layout matches a bundled background (themes\themeN.*, logo = 1).
    static int BundledLayout(string path)
    {
        string n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (n == "logo230313") return 1;
        int k;
        if (n.StartsWith("theme") && int.TryParse(n.Substring(5), out k) && k >= 1 && k <= 8) return k;
        return 0;
    }

    // ini `layout=1..8` wins; otherwise a bundled theme uses its own layout, anything else theme 4's.
    static int ResolveLayout(string background)
    {
        int k;
        string v = ReadIni("layout");
        if (v != null && int.TryParse(v, out k) && k >= 1 && k <= 8) return k;
        int b = background == null ? 0 : BundledLayout(background);
        return b > 0 ? b : DefaultLayout;
    }

    // tf2lite.ini background if it exists, otherwise the official Theme4 animation.
    static string ResolveBackground()
    {
        string fromIni = ReadIniBackground();
        if (!string.IsNullOrEmpty(fromIni) && File.Exists(fromIni)) return fromIni;
        string def = Path.Combine(appDir, "themes", "theme4.gif");
        return File.Exists(def) ? def : null;
    }

    static DateTime BackgroundStamp(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); } catch { return DateTime.MinValue; }
    }

    // Name on the device. Bundled themes keep their official names (Theme4.gif is case-sensitive on
    // the device); user images get a short ASCII name that changes whenever the file changes.
    static string RemoteNameFor(string localPath)
    {
        string name = Path.GetFileName(localPath);
        string themesDir = Path.GetFullPath(Path.Combine(appDir, "themes"));
        bool bundled = Path.GetFullPath(localPath).StartsWith(themesDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (bundled) return name.Equals("theme4.gif", StringComparison.OrdinalIgnoreCase) ? "Theme4.gif" : name;
        uint h = 2166136261;
        string key = Path.GetFullPath(localPath).ToLowerInvariant() + "|" + BackgroundStamp(localPath).Ticks + "|" + new FileInfo(localPath).Length;
        foreach (char c in key) { h ^= c; h *= 16777619; }
        return "bg_" + h.ToString("x8") + Path.GetExtension(name).ToLowerInvariant();
    }

    // Official J-Center default themes (MainModel.InitDefaultThemeList_org + UCThemeN.xaml.cs):
    // the player draws a different layout per project index and expects these data items, in order.
    const int ItemCpuTemp = 2, ItemCpuLoad = 5, ItemCpuMhz = 7, ItemGpuTemp = 13, ItemGpuLoad = 14, ItemCpuModel = 18;
    static readonly int[] LayoutProject = { 0, 24, 25, 32, 30, 31, 29, 33, 34 };  // index = theme 1..8
    static readonly int[][] LayoutItems = {
        null,
        new int[] { ItemCpuTemp },
        new int[] { ItemCpuTemp, ItemGpuTemp, ItemCpuMhz },
        new int[] { ItemCpuTemp, ItemGpuTemp },
        new int[] { ItemCpuTemp, ItemCpuLoad, ItemGpuLoad, ItemGpuTemp },
        new int[] { ItemCpuTemp },
        new int[] { ItemCpuModel, ItemGpuTemp, ItemCpuTemp, ItemCpuLoad },
        new int[] { ItemCpuTemp, ItemCpuModel },
        new int[] { ItemCpuTemp },
    };
    const int DefaultLayout = 4;

    static byte[] BuildDisplayDataPacket(string fileName, int layout)
    {
        if (layout < 1 || layout > 8) layout = DefaultLayout;
        int[] items = LayoutItems[layout];
        double cpuTemp = G("cpuT") > 0 ? G("cpuT") : G("gpuT");

        List<byte> p = new List<byte>();
        p.Add(0xAA); p.Add(0xF5);
        p.AddRange(BitConverter.GetBytes((ushort)(80 + 6 * items.Length))); // official length field, even with a CPU model item
        p.Add(0x01); p.Add(0x35);
        p.Add((byte)items.Length); p.Add((byte)LayoutProject[layout]);
        foreach (int item in items)
        {
            p.Add((byte)item);
            switch (item)
            {
                case ItemCpuTemp:  // official scale x10
                    p.AddRange(BitConverter.GetBytes((ushort)((int)Math.Round(cpuTemp) * 10))); p.AddRange(DegreeUnitField()); break;
                case ItemCpuLoad:  // official scale x10
                    p.AddRange(BitConverter.GetBytes((ushort)((int)Math.Round(G("cpuLoad")) * 10))); p.AddRange(UnitField("%")); break;
                case ItemCpuMhz:
                    p.AddRange(BitConverter.GetBytes((ushort)Math.Round(G("cpuMhz")))); p.AddRange(UnitField("MHz")); break;
                case ItemGpuTemp:
                    p.AddRange(BitConverter.GetBytes((ushort)Math.Round(G("gpuT")))); p.AddRange(DegreeUnitField()); break;
                case ItemGpuLoad:
                    p.AddRange(BitConverter.GetBytes((ushort)Math.Round(G("gpuLoad")))); p.AddRange(UnitField("%")); break;
                case ItemCpuModel:  // value 1 + CPU name, 25 bytes (official: 22 chars + "..." when longer)
                    p.AddRange(BitConverter.GetBytes((ushort)1)); p.AddRange(CpuModelField()); break;
            }
        }

        p.AddRange(StrField(fileName, 32));
        p.AddRange(StrField("#", 6));
        p.AddRange(StrField("#", 6));
        p.AddRange(BitConverter.GetBytes((ushort)0)); // rotation angle
        p.Add(Sum(p));
        return p.ToArray();
    }

    static string cpuName = "";

    static byte[] CpuModelField()
    {
        string name = string.IsNullOrEmpty(cpuName) ? "CPU" : cpuName.Trim();
        byte[] b = System.Text.Encoding.UTF8.GetBytes(name);
        if (b.Length > 25) b = System.Text.Encoding.UTF8.GetBytes(name.Substring(0, Math.Min(22, name.Length)) + "...");
        byte[] r = new byte[25];
        Array.Copy(b, r, Math.Min(b.Length, 25));
        return r;
    }
    static byte[] DegreeUnitField()
    {
        return new byte[] { 0xC2, 0xB0, 0x00 }; // UTF-8 degree sign, NUL padded
    }

    // draw base image + official-style data overlay onto a 480x480 frame
    // layout replicates the official data-theme rendering (big digits + CPU/GPU labels)
    static void RenderDisplay(string baseImg, int cpuT, int gpuT, int gpuLoad, string dst)
    {
        Image bg = LoadBaseImage(baseImg);
        using (Bitmap bmp = new Bitmap(ScreenW, ScreenH))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(26, 27, 32));
            double scale = Math.Max((double)ScreenW / bg.Width, (double)ScreenH / bg.Height);
            int w = (int)Math.Round(bg.Width * scale);
            int h = (int)Math.Round(bg.Height * scale);
            g.DrawImage(bg, (ScreenW - w) / 2, (ScreenH - h) / 2, w, h);

            Font big = GetCachedFont(ref bigPfc, ref cachedBigFont, "Oswald-Stencil.ttf", "Oswald Stencil", 104, FontStyle.Regular);
            Font small = GetCachedFont(ref textPfc, ref cachedSmallFont, "Lato-Regular.ttf", "Lato", 27, FontStyle.Bold);
            Font deg = GetCachedFont(ref degPfc, ref cachedDegFont, "BEBAS.ttf", "Bebas", 48, FontStyle.Regular);
            using (StringFormat fmt = (StringFormat)StringFormat.GenericTypographic.Clone())
            using (SolidBrush white = new SolidBrush(Color.White))
            using (SolidBrush teal = new SolidBrush(Color.FromArgb(12, 201, 199)))
            {
                DrawCenteredGdiText(g, cpuT.ToString(), big, white, 110, 130, 98, fmt);
                DrawCenteredGdiText(g, gpuT.ToString(), big, teal, 200, 130, 271, fmt);
                g.DrawString("\u00B0", deg, teal, 249, 103, fmt);
                g.DrawString("\u00B0", deg, white, 330, 270, fmt);
                g.DrawString("CPU", small, white, 246, 157, fmt);
                g.DrawString(cpuT + "\u00B0", small, white, 246, 195, fmt);
                DrawGdiTextRight(g, "GPU", small, white, 194, 294, fmt);
                DrawGdiTextRight(g, gpuLoad + "%", small, white, 194, 332, fmt);
            }
            bmp.Save(dst, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    static Image LoadBaseImage(string path)
    {
        string fullPath = Path.GetFullPath(path);
        DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);
        if (cachedBaseImage != null && cachedBaseImagePath == fullPath && cachedBaseImageWriteUtc == writeUtc) return cachedBaseImage;
        Image next;
        using (Image diskImage = Image.FromFile(fullPath)) next = new Bitmap(diskImage);
        if (cachedBaseImage != null) cachedBaseImage.Dispose();
        cachedBaseImage = next;
        cachedBaseImagePath = fullPath;
        cachedBaseImageWriteUtc = writeUtc;
        return next;
    }

    static Font GetCachedFont(ref PrivateFontCollection pfc, ref Font cached, string fileName, string familyName, float size, FontStyle style)
    {
        if (cached == null)
        {
            pfc = new PrivateFontCollection();
            cached = LoadScreenFont(pfc, fileName, familyName, size, style);
        }
        return cached;
    }

    static Font LoadScreenFont(PrivateFontCollection pfc, string fileName, string familyName, float size, FontStyle style)
    {
        string path = Path.Combine(appDir, "fonts", fileName);
        if (File.Exists(path))
        {
            pfc.AddFontFile(path);
            if (pfc.Families.Length > 0) return new Font(pfc.Families[0], size, style, GraphicsUnit.Pixel);
        }
        return TryFont(familyName, size, style);
    }

    static void DrawCenteredGdiText(Graphics g, string text, Font baseFont, Brush brush,
        float slotLeft, float slotWidth, float y, StringFormat fmt)
    {
        Font font = baseFont;
        bool disposeFont = false;
        SizeF size = g.MeasureString(text, font, PointF.Empty, fmt);
        if (size.Width > slotWidth)
        {
            float newSize = font.Size * slotWidth / size.Width;
            font = new Font(baseFont.FontFamily, newSize, baseFont.Style, GraphicsUnit.Pixel);
            disposeFont = true;
            size = g.MeasureString(text, font, PointF.Empty, fmt);
        }
        g.DrawString(text, font, brush, slotLeft + (slotWidth - size.Width) / 2, y, fmt);
        if (disposeFont) font.Dispose();
    }

    static void DrawGdiTextRight(Graphics g, string text, Font font, Brush brush, float right, float y, StringFormat fmt)
    {
        SizeF size = g.MeasureString(text, font, PointF.Empty, fmt);
        g.DrawString(text, font, brush, right - size.Width, y, fmt);
    }

    static Font TryFont(string name, float size, FontStyle style)
    {
        try { return new Font(name, size, style, GraphicsUnit.Pixel); }
        catch { return new Font(FontFamily.GenericSansSerif, size, style, GraphicsUnit.Pixel); }
    }

    // ---------- watch (live sensors) ----------

    static int DoWatch(int theme, bool once)
    {
        serial = WaitForDevice(30);
        if (serial == null) { Console.Error.WriteLine("ERROR: screen not found"); return 3; }
        Console.WriteLine("[*] screen found: " + serial);
        if (!once) StartSessionWatcher();

        // decide background file
        string bgRemote;
        if (theme >= 1)
        {
            string themesDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "themes");
            string bg = null;
            foreach (string cand in new string[] {
                Path.Combine(themesDir, "theme" + theme + ".png"),
                Path.Combine(themesDir, "theme" + theme + ".gif"),
                Path.Combine(themesDir, "theme" + theme + ".jpg"),
                theme == 1 ? Path.Combine(themesDir, "logo230313.gif") : null })
            {
                if (cand != null && File.Exists(cand)) { bg = cand; break; }
            }
            if (bg == null) { Console.Error.WriteLine("ERROR: no background for theme " + theme + " in " + themesDir); return 1; }
            bgRemote = Path.GetFileName(bg);
            PushFile(bg, bgRemote);
            Console.WriteLine("[*] theme background: " + bgRemote);
        }
        else
        {
            string img = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screen.jpg");
            if (!File.Exists(img)) { Console.Error.WriteLine("ERROR: screen.jpg not found"); return 1; }
            string tmp = Path.Combine(Path.GetTempPath(), "tf2lite_480.jpg");
            ResizeImage(img, tmp);
            PushFile(tmp, "tf2lite.jpg");
            bgRemote = "tf2lite.jpg";
            Console.WriteLine("[*] custom background: tf2lite.jpg");
        }

        // wake the panel (player may have slept / turned backlight off)
        RunAdb("shell am broadcast -a mmi.turn.on.screen");

        try
        {
            computer = new Computer();
            computer.IsCpuEnabled = true;
            computer.IsGpuEnabled = true;
            computer.IsMemoryEnabled = true;
            computer.IsStorageEnabled = true;
            computer.IsMotherboardEnabled = true;
            computer.IsNetworkEnabled = true;
            computer.Open();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[!] sensor init failed: " + ex.Message);
            computer = null;
        }
        if (computer == null || !HasCpuTemp())
            Console.Error.WriteLine("[!] note: run as ADMIN for CPU temperature (GPU temp used as fallback)");

        string testTemp = Environment.GetEnvironmentVariable("TF2_TEST_TEMP");
        Console.WriteLine("[*] streaming background+temp every 3s" + (once ? " (single packet)" : " - Ctrl+C to stop"));
        int tick = 0;
        while (true)
        {
            try
            {
                if (TakeResume()) LogShutdownEvent("watch resumed");
                if (closingScreen) { Thread.Sleep(1000); continue; }
                if (computer != null) computer.Accept(visitor);
                Collect();
                int temp = (int)Math.Round(G("cpuT") > 0 ? G("cpuT") : G("gpuT"));
                if (!string.IsNullOrEmpty(testTemp)) temp = int.Parse(testTemp);

                List<byte> p = new List<byte>();
                p.Add(0xAA); p.Add(0xF5);
                p.AddRange(BitConverter.GetBytes((ushort)41));
                p.Add(0x00); p.Add(0x22); p.Add(0x01);
                p.AddRange(BitConverter.GetBytes((ushort)temp));
                p.AddRange(UnitField("C"));
                p.AddRange(StrField(bgRemote, 32));
                p.Add(Sum(p));
                string ack = SendPacket(p.ToArray(), 1000);
                tick++;
                if (once)
                {
                    Console.WriteLine("[*] sent 1 packet (showData=" + temp + "), ack " + ack);
                    return 0;
                }
                if (tick % 20 == 0)
                    Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] temp " + temp + "C  cpu " + G("cpuT") + "  gpu " + G("gpuT") + "  load " + G("cpuLoad") + "%  ack " + ack);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[!] " + ex.Message);
                Thread.Sleep(1000);
                if (once) return 8;
            }
            if (once) return 0;
        }
    }

    static double G(string k) { double v; return s.TryGetValue(k, out v) ? v : 0; }

    static bool HasCpuTemp()
    {
        foreach (IHardware hw in computer.Hardware)
        {
            if (hw.HardwareType == HardwareType.Cpu)
            {
                hw.Update();
                foreach (ISensor sen in hw.Sensors)
                    if (sen.SensorType == SensorType.Temperature && sen.Value.HasValue) return true;
            }
        }
        return false;
    }

    static void Collect()
    {
        s.Clear();
        if (computer != null) foreach (IHardware hw in computer.Hardware) CollectHw(hw);
        double memTotal = G("memUsed") + G("memFree");
        s["ramTotalGB"] = memTotal;
        s["memPct"] = memTotal > 0 ? 100.0 * G("memUsed") / memTotal : 0;
        s["hddPct"] = G("hddTotalGB") > 0 ? 100.0 * G("hddUsedGB") / G("hddTotalGB") : 0;
    }

    static void CollectHw(IHardware hw)
    {
        foreach (IHardware sub in hw.SubHardware) CollectHw(sub);
        bool isGpu = hw.HardwareType == HardwareType.GpuNvidia || hw.HardwareType == HardwareType.GpuAmd || hw.HardwareType == HardwareType.GpuIntel;
        foreach (ISensor sen in hw.Sensors)
        {
            if (hw.HardwareType == HardwareType.Cpu && string.IsNullOrEmpty(cpuName)) cpuName = hw.Name;
            if (!sen.Value.HasValue) continue;
            float v = sen.Value.Value;
            switch (sen.SensorType)
            {
                case SensorType.Temperature:
                    if (hw.HardwareType == HardwareType.Cpu &&
                        (sen.Name.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         sen.Name.IndexOf("Tctl", StringComparison.OrdinalIgnoreCase) >= 0))
                        s["cpuT"] = v;
                    else if (hw.HardwareType == HardwareType.Cpu && !s.ContainsKey("cpuT") &&
                             sen.Name.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0)
                        s["cpuT"] = v;
                    else if (isGpu && !s.ContainsKey("gpuT")) s["gpuT"] = v;
                    else if (hw.HardwareType == HardwareType.Storage && !s.ContainsKey("hddT")) s["hddT"] = v;
                    break;
                case SensorType.Power:
                    if (hw.HardwareType == HardwareType.Cpu && sen.Name.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0) s["cpuPowerW"] = v;
                    else if (isGpu && !s.ContainsKey("gpuPowerW")) s["gpuPowerW"] = v;
                    break;
                case SensorType.Load:
                    if (hw.HardwareType == HardwareType.Cpu && sen.Name == "CPU Total") s["cpuLoad"] = v;
                    else if (isGpu && sen.Name.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0) s["gpuLoad"] = v;
                    break;
                case SensorType.Clock:
                    if (hw.HardwareType == HardwareType.Cpu && !s.ContainsKey("cpuMhz") && sen.Name.IndexOf("Core #1", StringComparison.OrdinalIgnoreCase) >= 0) s["cpuMhz"] = v;
                    else if (isGpu && sen.Name.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0) s["gpuMhz"] = v;
                    break;
                case SensorType.Fan:
                    if (!s.ContainsKey("fanRpm") && v > 0) s["fanRpm"] = v;
                    break;
                case SensorType.Data:
                    if (hw.HardwareType == HardwareType.Memory && sen.Name.IndexOf("Used", StringComparison.OrdinalIgnoreCase) >= 0) s["memUsed"] = v;
                    else if (hw.HardwareType == HardwareType.Memory && sen.Name.IndexOf("Available", StringComparison.OrdinalIgnoreCase) >= 0) s["memFree"] = v;
                    else if (hw.HardwareType == HardwareType.Storage)
                    {
                        if (sen.Name.IndexOf("Used Space", StringComparison.OrdinalIgnoreCase) >= 0 && !s.ContainsKey("hddUsedGB")) s["hddUsedGB"] = v;
                        else if (sen.Name.IndexOf("Free Space", StringComparison.OrdinalIgnoreCase) >= 0 && !s.ContainsKey("hddFreeGB")) s["hddFreeGB"] = v;
                        else if (sen.Name.IndexOf("Total Space", StringComparison.OrdinalIgnoreCase) >= 0 && !s.ContainsKey("hddTotalGB")) s["hddTotalGB"] = v;
                    }
                    break;
                case SensorType.SmallData:
                    if (hw.HardwareType == HardwareType.Memory && sen.Name.IndexOf("Used", StringComparison.OrdinalIgnoreCase) >= 0 && !s.ContainsKey("memUsed")) s["memUsed"] = v / 1024.0;
                    else if (hw.HardwareType == HardwareType.Memory && sen.Name.IndexOf("Available", StringComparison.OrdinalIgnoreCase) >= 0 && !s.ContainsKey("memFree")) s["memFree"] = v / 1024.0;
                    break;
                case SensorType.Throughput:
                    if (sen.Name.IndexOf("Upload", StringComparison.OrdinalIgnoreCase) >= 0 && !s.ContainsKey("lanUpKB")) s["lanUpKB"] = v / 1024.0;
                    else if (sen.Name.IndexOf("Download", StringComparison.OrdinalIgnoreCase) >= 0 && !s.ContainsKey("lanDownKB")) s["lanDownKB"] = v / 1024.0;
                    break;
            }
        }
    }

    static byte[] BuildFanData()
    {
        double cpuTRaw = G("cpuT") > 0 ? G("cpuT") : G("gpuT");
        int cpuT = (int)Math.Round(cpuTRaw);
        int cpuT10 = (int)Math.Round(cpuTRaw) * 10;
        int gpuT = (int)Math.Round(G("gpuT"));
        int cpuLoad10 = (int)Math.Round(G("cpuLoad")) * 10;
        int gpuLoad = (int)Math.Round(G("gpuLoad"));
        int cpuMhz = (int)Math.Round(G("cpuMhz"));
        int gpuMhz = (int)Math.Round(G("gpuMhz"));
        int cpuW = (int)Math.Round(G("cpuPowerW"));
        int gpuW = (int)Math.Round(G("gpuPowerW"));
        int fan = (int)Math.Round(G("fanRpm"));
        int memUsedGB = (int)Math.Round(G("memUsed"));
        int ramSizeGB = (int)Math.Round(G("ramTotalGB"));
        int memPct = (int)Math.Round(G("memPct"));
        int hddT = (int)Math.Round(G("hddT"));
        int hddTotal = (int)Math.Round(G("hddTotalGB"));
        int hddUsed = (int)Math.Round(G("hddUsedGB"));
        int hddFree = (int)Math.Round(G("hddFreeGB"));
        int hddPct = (int)Math.Round(G("hddPct"));
        int lanUp = (int)Math.Round(G("lanUpKB"));
        int lanDown = (int)Math.Round(G("lanDownKB"));
        List<byte> p = new List<byte>();
        p.Add(0xAA); p.Add(0xF5);
        p.AddRange(BitConverter.GetBytes((ushort)38)); // same value the official app writes
        p.Add(0x00); p.Add(0x15);
        p.AddRange(BitConverter.GetBytes((ushort)cpuT10));
        p.AddRange(BitConverter.GetBytes((ushort)cpuT10));
        p.AddRange(BitConverter.GetBytes((ushort)cpuT10));
        p.Add(0x00); p.Add(0x00); p.Add(0x00);          // voltage (mV) - placeholder
        p.AddRange(BitConverter.GetBytes((ushort)(cpuW * 10)));
        p.AddRange(BitConverter.GetBytes((ushort)cpuLoad10));
        p.AddRange(BitConverter.GetBytes((ushort)memPct));
        p.AddRange(BitConverter.GetBytes((ushort)cpuMhz));
        p.AddRange(BitConverter.GetBytes((uint)0));
        p.AddRange(BitConverter.GetBytes((ushort)0));
        p.AddRange(BitConverter.GetBytes((ushort)0));
        p.AddRange(BitConverter.GetBytes((ushort)0));
        p.AddRange(BitConverter.GetBytes((ushort)ramSizeGB));
        p.AddRange(BitConverter.GetBytes((ushort)gpuT));
        p.AddRange(BitConverter.GetBytes((ushort)gpuLoad));
        p.AddRange(BitConverter.GetBytes((ushort)gpuMhz));
        p.AddRange(BitConverter.GetBytes((ushort)0));
        p.AddRange(BitConverter.GetBytes((ushort)fan));
        p.AddRange(BitConverter.GetBytes((ushort)0));   // vram used MB
        p.AddRange(BitConverter.GetBytes((ushort)0));   // vram bandwidth
        p.AddRange(BitConverter.GetBytes((ushort)gpuLoad));
        p.AddRange(BitConverter.GetBytes((ushort)0));   // gpu voltage
        p.AddRange(BitConverter.GetBytes((ushort)gpuW));
        p.AddRange(BitConverter.GetBytes((ushort)0));   // gpu fan rpm
        p.AddRange(BitConverter.GetBytes((ushort)memUsedGB));
        p.AddRange(BitConverter.GetBytes((ushort)1));   // cpu device count
        p.AddRange(BitConverter.GetBytes((ushort)(hddT > 0 ? hddT : cpuT)));
        p.AddRange(BitConverter.GetBytes((ushort)hddTotal));
        p.AddRange(BitConverter.GetBytes((ushort)hddUsed));
        p.AddRange(BitConverter.GetBytes((ushort)hddFree));
        p.AddRange(BitConverter.GetBytes((ushort)hddPct));
        p.AddRange(BitConverter.GetBytes((ushort)lanUp));
        p.AddRange(BitConverter.GetBytes((ushort)lanDown));
        p.AddRange(BitConverter.GetBytes((ushort)Math.Max(0, ramSizeGB - memUsedGB)));
        p.Add(Sum(p));
        return p.ToArray();
    }

    static void ResizeImage(string src, string dst)
    {
        using (Image orig = Image.FromFile(src))
        using (Bitmap bmp = new Bitmap(ScreenW, ScreenH))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Black);
                double scale = Math.Max((double)ScreenW / orig.Width, (double)ScreenH / orig.Height);
                int w = (int)Math.Round(orig.Width * scale);
                int h = (int)Math.Round(orig.Height * scale);
                g.DrawImage(orig, (ScreenW - w) / 2, (ScreenH - h) / 2, w, h);
            }
            bmp.Save(dst, System.Drawing.Imaging.ImageFormat.Jpeg);
        }
    }
}

public class UpdateVisitor : IVisitor
{
    public void VisitComputer(IComputer computer) { computer.Traverse(this); }
    public void VisitHardware(IHardware hardware) { hardware.Update(); foreach (IHardware sub in hardware.SubHardware) sub.Accept(this); }
    public void VisitSensor(ISensor sensor) { }
    public void VisitParameter(IParameter parameter) { }
}
