// BlockMB4 - stops Mouse Button 4 (XBUTTON1, the "Back" side button) from navigating Back,
// so it can be used for Push-to-Talk without pages jumping backwards.
//
// How it works: a standard Windows low-level mouse hook (WH_MOUSE_LL) swallows only
// MB4 press/release messages. Apps that read the mouse through Raw Input (Discord,
// most games and voice apps) still receive MB4, so Push-to-Talk keeps working.
//
// No network access, no telemetry, no admin rights, no external dependencies.
// Settings: %LOCALAPPDATA%\BlockMB4\settings.ini
// Log:      %LOCALAPPDATA%\BlockMB4\logs\blockmb4.log

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Program
{
    const string MutexName = @"Local\BlockMB4Tray";
    const string ShowEventName = @"Local\BlockMB4ShowWindow";

    [STAThread]
    static void Main(string[] args)
    {
        bool background = false;
        foreach (string a in args)
            if (string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase)) background = true;

        // Create the "show window" signal first so a second instance can always find it.
        EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        bool created;
        Mutex mutex = new Mutex(true, MutexName, out created);
        if (!created)
        {
            // Already running (possibly hidden with no tray icon): ask it to show its menu, then leave.
            showEvent.Set();
            return;
        }
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new App(background, showEvent));
        }
        catch (Exception ex) { Log.Write("FATAL " + ex); }
        finally { GC.KeepAlive(mutex); GC.KeepAlive(showEvent); }
    }
}

// Simple timestamped, thread-safe log that rolls over at about 1 MB.
internal static class Log
{
    static readonly object gate = new object();
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlockMB4", "logs");
    public static readonly string FilePath = Path.Combine(Dir, "blockmb4.log");

    public static void Write(string msg)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1024 * 1024)
                {
                    string old = Path.Combine(Dir, "blockmb4.old.log");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(FilePath, old);
                }
                File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + msg + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch { }
    }
}

internal class App : ApplicationContext
{
    const int WH_MOUSE_LL = 14;
    const int WM_XBUTTONDOWN = 0x020B;
    const int WM_XBUTTONUP = 0x020C;
    const int XBUTTON1 = 1;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "BlockMB4";

    delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public UIntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] static extern IntPtr GetModuleHandle(string lpModuleName);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    // Used only by the "Browsers & Steam only" mode (process names without .exe).
    static readonly HashSet<string> BrowsersAndSteam = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "opera", "opera_gx", "msedge", "chrome", "firefox", "brave", "vivaldi", "arc", "waterfox", "librewolf",
        "zen", "floorp", "thorium", "chromium", "iexplore", "steam", "steamwebhelper"
    };

    readonly string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlockMB4", "settings.ini");
    readonly LowLevelMouseProc proc;          // kept as a field so the garbage collector never frees it
    IntPtr hook = IntPtr.Zero;
    readonly EventWaitHandle showEvent;
    readonly Control uiThread;                // invisible control used to run code on the UI thread

    volatile bool enabled = true;
    volatile bool globalMode = true;          // true = whole PC, false = browsers & Steam only
    bool hideTray = false;
    bool quitting = false;
    bool loadingUi = false;

    IntPtr cachedHwnd = IntPtr.Zero;
    bool cachedMatch = false;
    long blockedDown = 0, blockedUp = 0;
    DateTime lastBlockLog = DateTime.MinValue;
    int suppressedLogs = 0;

    // UI
    readonly Form form;
    readonly Label status;
    readonly Button toggle;
    readonly RadioButton rbGlobal, rbLimited;
    readonly CheckBox cbStartup, cbHideTray;
    readonly NotifyIcon tray;
    readonly ToolStripMenuItem trayEnabled;

    public App(bool background, EventWaitHandle showEventHandle)
    {
        showEvent = showEventHandle;
        LoadSettings();
        proc = HookCallback;

        uiThread = new Control();
        IntPtr forceHandle = uiThread.Handle;   // creates the handle on the UI thread
        GC.KeepAlive(forceHandle);

        // ---- Settings window ----
        form = new Form();
        form.Text = "BlockMB4";
        form.Font = new Font("Segoe UI", 9f);
        form.FormBorderStyle = FormBorderStyle.FixedSingle;
        form.MaximizeBox = false;
        form.StartPosition = FormStartPosition.CenterScreen;
        form.AutoScaleDimensions = new SizeF(96f, 96f);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.ClientSize = new Size(380, 330);
        form.Icon = MakeIcon();

        status = new Label();
        status.SetBounds(12, 10, 356, 30);
        status.TextAlign = ContentAlignment.MiddleCenter;
        status.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        form.Controls.Add(status);

        toggle = new Button();
        toggle.SetBounds(12, 46, 356, 44);
        toggle.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        toggle.Click += delegate { SetEnabled(!enabled, "menu button"); };
        form.Controls.Add(toggle);

        GroupBox modeBox = new GroupBox();
        modeBox.Text = "Block MB4 in";
        modeBox.SetBounds(12, 98, 356, 72);
        rbGlobal = new RadioButton();
        rbGlobal.Text = "Whole PC (browsers, Steam Overlay, Explorer)";
        rbGlobal.SetBounds(12, 20, 336, 22);
        rbLimited = new RadioButton();
        rbLimited.Text = "Browsers && Steam only";
        rbLimited.SetBounds(12, 44, 336, 22);
        rbGlobal.CheckedChanged += OnModeChanged;
        modeBox.Controls.Add(rbGlobal);
        modeBox.Controls.Add(rbLimited);
        form.Controls.Add(modeBox);

        cbStartup = new CheckBox();
        cbStartup.Text = "Start with Windows";
        cbStartup.SetBounds(16, 178, 352, 22);
        cbStartup.CheckedChanged += OnStartupChanged;
        form.Controls.Add(cbStartup);

        cbHideTray = new CheckBox();
        cbHideTray.Text = "Hide system tray icon (run silently in background)";
        cbHideTray.SetBounds(16, 202, 352, 22);
        cbHideTray.CheckedChanged += OnHideTrayChanged;
        form.Controls.Add(cbHideTray);

        Label note = new Label();
        note.Text = "To reopen this menu later, just run BlockMB4.exe again.";
        note.ForeColor = SystemColors.GrayText;
        note.SetBounds(34, 224, 334, 20);
        form.Controls.Add(note);

        Button minimize = new Button();
        minimize.Text = "Minimize";
        minimize.SetBounds(12, 282, 112, 34);
        minimize.Click += delegate { HideWindow("Minimize"); };
        form.Controls.Add(minimize);

        Button openLog = new Button();
        openLog.Text = "Open Log";
        openLog.SetBounds(134, 282, 112, 34);
        openLog.Click += delegate { OpenLog(); };
        form.Controls.Add(openLog);

        Button quit = new Button();
        quit.Text = "Quit";
        quit.SetBounds(256, 282, 112, 34);
        quit.Click += delegate { Quit("menu Quit button"); };
        form.Controls.Add(quit);

        // X button hides the window instead of stopping the blocker.
        form.FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideWindow("window X"); }
        };

        // ---- Tray icon ----
        ContextMenuStrip trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add(new ToolStripMenuItem("Open Menu", null, delegate { ShowWindow("tray menu"); }));
        trayEnabled = new ToolStripMenuItem("Enabled", null, delegate { SetEnabled(!enabled, "tray menu"); });
        trayMenu.Items.Add(trayEnabled);
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add(new ToolStripMenuItem("Quit", null, delegate { Quit("tray menu"); }));
        tray = new NotifyIcon();
        tray.Icon = form.Icon;
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += delegate { ShowWindow("tray double-click"); };

        RefreshUi();

        Log.Write("START BlockMB4 pid=" + Process.GetCurrentProcess().Id + " background=" + background +
                  " enabled=" + enabled + " mode=" + (globalMode ? "global" : "browsers+steam") + " hideTray=" + hideTray);

        // ---- Install the mouse hook ----
        using (Process self = Process.GetCurrentProcess())
        using (ProcessModule mod = self.MainModule)
            hook = SetWindowsHookEx(WH_MOUSE_LL, proc, GetModuleHandle(mod.ModuleName), 0);
        if (hook == IntPtr.Zero) Log.Write("ERROR hook install failed, Win32 error " + Marshal.GetLastWin32Error());
        else Log.Write("HOOK installed (WH_MOUSE_LL)");

        // ---- Listen for a second launch asking us to show the menu ----
        Thread waiter = new Thread(WaitForShowRequests);
        waiter.IsBackground = true;
        waiter.Start();

        if (background) Log.Write("Started with --background: menu not shown, tray visible=" + !hideTray);
        else ShowWindow("normal launch");
    }

    // ---------- Mouse hook ----------
    IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        int msg = wParam.ToInt32();
        // Everything except MB4/MB5 press and release passes straight through, immediately.
        if (msg != WM_XBUTTONDOWN && msg != WM_XBUTTONUP) return CallNextHookEx(hook, nCode, wParam, lParam);
        try
        {
            if (nCode >= 0 && enabled)
            {
                MSLLHOOKSTRUCT s = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                uint button = (s.mouseData >> 16) & 0xFFFF;
                if (button == XBUTTON1 && (globalMode || ForegroundIsBrowserOrSteam()))
                {
                    if (msg == WM_XBUTTONDOWN) blockedDown++; else blockedUp++;
                    LogBlock(msg == WM_XBUTTONDOWN ? "DOWN" : "UP");
                    return (IntPtr)1;   // swallow it: no app sees this MB4 message
                }
            }
        }
        catch (Exception ex) { Log.Write("ERROR in hook: " + ex.Message); }
        return CallNextHookEx(hook, nCode, wParam, lParam);
    }

    bool ForegroundIsBrowserOrSteam()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd != cachedHwnd)   // cache by window so the process is not looked up on every event
        {
            cachedHwnd = hwnd;
            cachedMatch = false;
            try
            {
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid != 0)
                    using (Process p = Process.GetProcessById((int)pid))
                        cachedMatch = BrowsersAndSteam.Contains(p.ProcessName);
            }
            catch { }
        }
        return cachedMatch;
    }

    void LogBlock(string dir)
    {
        DateTime now = DateTime.UtcNow;
        if ((now - lastBlockLog).TotalSeconds < 2) { suppressedLogs++; return; }
        lastBlockLog = now;
        Log.Write("BLOCKED MB4 " + dir + " scope=" + (globalMode ? "global" : "browsers+steam") +
                  " totalDown=" + blockedDown + " totalUp=" + blockedUp +
                  (suppressedLogs > 0 ? " (suppressed " + suppressedLogs + " log lines since last)" : ""));
        suppressedLogs = 0;
    }

    // ---------- Second-instance reopen ----------
    void WaitForShowRequests()
    {
        while (true)
        {
            showEvent.WaitOne();
            if (quitting) return;
            try { uiThread.BeginInvoke((MethodInvoker)delegate { ShowWindow("BlockMB4.exe launched again"); }); }
            catch { }
        }
    }

    void ShowWindow(string reason)
    {
        RefreshUi();
        form.Show();
        form.WindowState = FormWindowState.Normal;
        form.ShowInTaskbar = true;
        form.Activate();
        form.TopMost = true;     // short pulse so the window comes to the front
        form.TopMost = false;
        SetForegroundWindow(form.Handle);
        Log.Write("MENU shown (" + reason + ")");
    }

    void HideWindow(string reason)
    {
        form.Hide();
        Log.Write("MENU hidden (" + reason + "), blocking continues. tray visible=" + !hideTray);
    }

    // ---------- Settings actions ----------
    void SetEnabled(bool value, string source)
    {
        enabled = value;
        SaveSettings();
        RefreshUi();
        Log.Write("TOGGLE Enabled=" + enabled + " (" + source + ")");
    }

    void OnModeChanged(object s, EventArgs e)
    {
        if (loadingUi) return;
        globalMode = rbGlobal.Checked;
        cachedHwnd = IntPtr.Zero;
        SaveSettings();
        Log.Write("MODE " + (globalMode ? "global (whole PC)" : "browsers+steam only"));
    }

    void OnStartupChanged(object s, EventArgs e)
    {
        if (loadingUi) return;
        try
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (cbStartup.Checked) key.SetValue(RunValue, "\"" + Application.ExecutablePath + "\" --background");
                else key.DeleteValue(RunValue, false);
            }
            Log.Write("STARTUP Start with Windows=" + cbStartup.Checked);
        }
        catch (Exception ex) { Log.Write("ERROR changing startup: " + ex.Message); }
    }

    void OnHideTrayChanged(object s, EventArgs e)
    {
        if (loadingUi) return;
        hideTray = cbHideTray.Checked;
        SaveSettings();
        RefreshUi();
        Log.Write("TRAY hideTray=" + hideTray);
    }

    void RefreshUi()
    {
        loadingUi = true;
        status.Text = enabled ? "Blocking MB4: ON" : "Blocking MB4: OFF";
        status.ForeColor = enabled ? Color.FromArgb(0, 128, 0) : Color.Firebrick;
        toggle.Text = enabled ? "Turn OFF" : "Turn ON";
        rbGlobal.Checked = globalMode;
        rbLimited.Checked = !globalMode;
        cbStartup.Checked = IsStartupEnabled();
        cbHideTray.Checked = hideTray;
        trayEnabled.Checked = enabled;
        tray.Text = enabled ? "BlockMB4 - blocking MB4" : "BlockMB4 - OFF";
        tray.Visible = !hideTray;
        loadingUi = false;
    }

    static bool IsStartupEnabled()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(RunValue) != null;
        }
        catch { return false; }
    }

    void OpenLog()
    {
        try { if (!File.Exists(Log.FilePath)) Log.Write("log created"); Process.Start("notepad.exe", "\"" + Log.FilePath + "\""); }
        catch (Exception ex) { Log.Write("ERROR opening log: " + ex.Message); }
    }

    void Quit(string source)
    {
        quitting = true;
        if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; Log.Write("HOOK removed"); }
        tray.Visible = false;
        Log.Write("EXIT clean (" + source + "). totalBlockedDown=" + blockedDown + " totalBlockedUp=" + blockedUp);
        showEvent.Set();   // release the waiter thread
        form.Dispose();
        ExitThread();
    }

    // ---------- Persistence ----------
    void LoadSettings()
    {
        try
        {
            if (!File.Exists(settingsPath)) return;
            foreach (string line in File.ReadAllLines(settingsPath))
            {
                string t = line.Trim().ToLowerInvariant();
                if (t == "enabled=0") enabled = false;
                if (t == "mode=limited") globalMode = false;
                if (t == "hidetray=1") hideTray = true;
            }
        }
        catch (Exception ex) { Log.Write("ERROR loading settings: " + ex.Message); }
    }

    void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            File.WriteAllText(settingsPath,
                "enabled=" + (enabled ? "1" : "0") + Environment.NewLine +
                "mode=" + (globalMode ? "global" : "limited") + Environment.NewLine +
                "hidetray=" + (hideTray ? "1" : "0") + Environment.NewLine);
        }
        catch (Exception ex) { Log.Write("ERROR saving settings: " + ex.Message); }
    }

    // Draws a small "mouse with a 4" icon at runtime; no icon file needed.
    static Icon MakeIcon()
    {
        using (Bitmap bmp = new Bitmap(32, 32))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (Brush b = new SolidBrush(Color.FromArgb(255, 32, 36, 44))) g.FillEllipse(b, 3, 1, 26, 30);
            using (Pen p = new Pen(Color.FromArgb(255, 90, 170, 255), 2f)) g.DrawEllipse(p, 3, 1, 26, 30);
            using (Font f = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Brush w = new SolidBrush(Color.White))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                g.DrawString("4", f, w, new RectangleF(3, 1, 26, 30), sf);
            }
            using (Pen slash = new Pen(Color.FromArgb(255, 230, 60, 60), 3f)) g.DrawLine(slash, 5, 27, 27, 4);
            IntPtr h = bmp.GetHicon();
            using (Icon tmp = Icon.FromHandle(h)) return (Icon)tmp.Clone();
        }
    }
}
