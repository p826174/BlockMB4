// BlockMB4 - PC Control Panel (v1.1)
//
// A small, modular quality-of-life panel. Each tweak is its own section ("module") below,
// so new tweaks can be added as new sections without touching the others.
//
//   Module 1 - Mouse Button 4 ("Back") Blocker
//     A standard Windows low-level mouse hook (WH_MOUSE_LL) swallows only MB4 press/release
//     messages. Apps that read the mouse through Raw Input (Discord, most games and voice
//     apps) still receive MB4, so Push-to-Talk keeps working.
//
//   Module 2 - WASD <-> Arrow Keys Swap
//     A low-level keyboard hook (WH_KEYBOARD_LL) swaps W/A/S/D with Up/Left/Down/Right in
//     both directions. The hook is only installed while the swap is ON, so it costs nothing
//     when OFF. Ctrl/Alt/Win shortcuts are never swapped. Keys are injected with SendInput
//     and marked, and marked/injected keys are ignored, so it can never loop. Every physical
//     key that was remapped on press releases exactly the key it pressed, so keys never stick.
//     Ctrl+Alt+W flips the swap on/off from anywhere (optional).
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
    public const string Version = "1.1";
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
            // Already running (possibly hidden with no tray icon): ask it to show its panel, then leave.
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

// Small helper window that receives RegisterHotKey messages.
internal class HotkeyWindow : NativeWindow
{
    public const int WM_HOTKEY = 0x0312;
    public Action<int> HotkeyPressed;

    public HotkeyWindow()
    {
        CreateHandle(new CreateParams());
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && HotkeyPressed != null)
        {
            try { HotkeyPressed(m.WParam.ToInt32()); } catch (Exception ex) { Log.Write("ERROR in hotkey handler: " + ex.Message); }
        }
        base.WndProc(ref m);
    }
}

internal class App : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "BlockMB4";

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] static extern IntPtr GetModuleHandle(string lpModuleName);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    readonly string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlockMB4", "settings.ini");
    readonly EventWaitHandle showEvent;
    readonly Control uiThread;                // invisible control used to run code on the UI thread
    IntPtr moduleHandle = IntPtr.Zero;

    bool hideTray = false;
    bool quitting = false;
    bool loadingUi = false;

    // UI
    readonly Form form;
    readonly NotifyIcon tray;
    readonly ToolStripMenuItem trayMb4, trayWasd;
    // Module 1 UI
    readonly Button mb4Toggle;
    readonly RadioButton rbGlobal, rbLimited;
    // Module 2 UI
    readonly Button wasdToggle;
    readonly CheckBox cbWasdHotkey;
    // App options UI
    readonly CheckBox cbStartup, cbHideTray;

    public App(bool background, EventWaitHandle showEventHandle)
    {
        showEvent = showEventHandle;
        LoadSettings();

        uiThread = new Control();
        IntPtr forceHandle = uiThread.Handle;   // creates the handle on the UI thread
        GC.KeepAlive(forceHandle);

        using (Process self = Process.GetCurrentProcess())
        using (ProcessModule mod = self.MainModule)
            moduleHandle = GetModuleHandle(mod.ModuleName);

        // ================= Control panel window =================
        form = new Form();
        form.Text = "BlockMB4 \u2014 PC Control Panel (v" + Program.Version + ")";
        form.Font = new Font("Segoe UI", 9f);
        form.FormBorderStyle = FormBorderStyle.FixedSingle;
        form.MaximizeBox = false;
        form.StartPosition = FormStartPosition.CenterScreen;
        form.AutoScaleDimensions = new SizeF(96f, 96f);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.ClientSize = new Size(420, 528);
        form.Icon = MakeIcon();

        // ---- Group 1: Mouse Button 4 ("Back") Blocker ----
        GroupBox g1 = new GroupBox();
        g1.Text = "Mouse Button 4 (\"Back\") Blocker";
        g1.SetBounds(12, 10, 396, 196);
        form.Controls.Add(g1);

        mb4Toggle = new Button();
        mb4Toggle.SetBounds(12, 24, 372, 44);
        mb4Toggle.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        mb4Toggle.Click += delegate { SetMb4Enabled(!mb4Enabled, "panel button"); };
        g1.Controls.Add(mb4Toggle);

        GroupBox modeBox = new GroupBox();
        modeBox.Text = "Block MB4 in";
        modeBox.SetBounds(12, 76, 372, 74);
        rbGlobal = new RadioButton();
        rbGlobal.Text = "Whole PC (browsers, Steam Overlay, Explorer)";
        rbGlobal.SetBounds(12, 20, 350, 22);
        rbLimited = new RadioButton();
        rbLimited.Text = "Browsers && Steam only";
        rbLimited.SetBounds(12, 44, 350, 22);
        rbGlobal.CheckedChanged += OnModeChanged;
        modeBox.Controls.Add(rbGlobal);
        modeBox.Controls.Add(rbLimited);
        g1.Controls.Add(modeBox);

        Label mb4Note = new Label();
        mb4Note.Text = "Raw Input Push-to-Talk (Discord, most games) still hears MB4.";
        mb4Note.ForeColor = SystemColors.GrayText;
        mb4Note.SetBounds(14, 158, 372, 20);
        g1.Controls.Add(mb4Note);

        // ---- Group 2: WASD <-> Arrow Keys Swap ----
        GroupBox g2 = new GroupBox();
        g2.Text = "WASD \u2194 Arrow Keys Swap";
        g2.SetBounds(12, 214, 396, 150);
        form.Controls.Add(g2);

        wasdToggle = new Button();
        wasdToggle.SetBounds(12, 24, 372, 44);
        wasdToggle.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        wasdToggle.Click += delegate { SetWasdEnabled(!wasdEnabled, "panel button"); };
        g2.Controls.Add(wasdToggle);

        cbWasdHotkey = new CheckBox();
        cbWasdHotkey.Text = "Quick toggle hotkey (Ctrl+Alt+W)";
        cbWasdHotkey.SetBounds(14, 76, 372, 22);
        cbWasdHotkey.CheckedChanged += OnWasdHotkeyChanged;
        g2.Controls.Add(cbWasdHotkey);

        Label wasdNote1 = new Label();
        wasdNote1.Text = "Ctrl/Alt/Win shortcuts always pass through.";
        wasdNote1.ForeColor = SystemColors.GrayText;
        wasdNote1.SetBounds(14, 102, 372, 20);
        g2.Controls.Add(wasdNote1);

        Label wasdNote2 = new Label();
        wasdNote2.Text = "W\u2194\u2191   A\u2194\u2190   S\u2194\u2193   D\u2194\u2192";
        wasdNote2.ForeColor = SystemColors.GrayText;
        wasdNote2.SetBounds(14, 122, 372, 20);
        g2.Controls.Add(wasdNote2);

        // ---- Group 3: App Options ----
        GroupBox g3 = new GroupBox();
        g3.Text = "App Options";
        g3.SetBounds(12, 372, 396, 100);
        form.Controls.Add(g3);

        cbStartup = new CheckBox();
        cbStartup.Text = "Start with Windows";
        cbStartup.SetBounds(14, 22, 372, 22);
        cbStartup.CheckedChanged += OnStartupChanged;
        g3.Controls.Add(cbStartup);

        cbHideTray = new CheckBox();
        cbHideTray.Text = "Hide system tray icon (run silently in background)";
        cbHideTray.SetBounds(14, 46, 372, 22);
        cbHideTray.CheckedChanged += OnHideTrayChanged;
        g3.Controls.Add(cbHideTray);

        Label trayNote = new Label();
        trayNote.Text = "Reopen anytime by running BlockMB4.exe.";
        trayNote.ForeColor = SystemColors.GrayText;
        trayNote.SetBounds(32, 70, 354, 20);
        g3.Controls.Add(trayNote);

        // ---- Footer ----
        Button minimize = new Button();
        minimize.Text = "Minimize";
        minimize.SetBounds(12, 482, 124, 34);
        minimize.Click += delegate { HideWindow("Minimize"); };
        form.Controls.Add(minimize);

        Button openLog = new Button();
        openLog.Text = "Open Log";
        openLog.SetBounds(148, 482, 124, 34);
        openLog.Click += delegate { OpenLog(); };
        form.Controls.Add(openLog);

        Button quit = new Button();
        quit.Text = "Quit";
        quit.SetBounds(284, 482, 124, 34);
        quit.Click += delegate { Quit("panel Quit button"); };
        form.Controls.Add(quit);

        // X button hides the window instead of stopping the app.
        form.FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideWindow("window X"); }
        };

        // ---- Tray icon ----
        ContextMenuStrip trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add(new ToolStripMenuItem("Open Panel", null, delegate { ShowWindow("tray menu"); }));
        trayMb4 = new ToolStripMenuItem("Block MB4: ON", null, delegate { SetMb4Enabled(!mb4Enabled, "tray menu"); });
        trayMenu.Items.Add(trayMb4);
        trayWasd = new ToolStripMenuItem("WASD \u2194 Arrows: OFF", null, delegate { SetWasdEnabled(!wasdEnabled, "tray menu"); });
        trayMenu.Items.Add(trayWasd);
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add(new ToolStripMenuItem("Quit", null, delegate { Quit("tray menu"); }));
        tray = new NotifyIcon();
        tray.Icon = form.Icon;
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += delegate { ShowWindow("tray double-click"); };

        Log.Write("START BlockMB4 v" + Program.Version + " pid=" + Process.GetCurrentProcess().Id + " background=" + background +
                  " mb4=" + (mb4Enabled ? "on" : "off") + " mode=" + (globalMode ? "global" : "browsers+steam") +
                  " wasdSwap=" + (wasdEnabled ? "on" : "off") + " wasdHotkey=" + (wasdHotkeyEnabled ? "on" : "off") +
                  " hideTray=" + hideTray);

        // ================= Start modules =================
        InstallMouseHook();
        InitWasdModule();

        RefreshUi();

        // ---- Listen for a second launch asking us to show the panel ----
        Thread waiter = new Thread(WaitForShowRequests);
        waiter.IsBackground = true;
        waiter.Start();

        if (background) Log.Write("Started with --background: panel not shown, tray visible=" + !hideTray);
        else ShowWindow("normal launch");
    }

    // =====================================================================================
    //  MODULE 1 - Mouse Button 4 ("Back") Blocker
    // =====================================================================================
    const int WH_MOUSE_LL = 14;
    const int WM_XBUTTONDOWN = 0x020B;
    const int WM_XBUTTONUP = 0x020C;
    const int XBUTTON1 = 1;

    delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public UIntPtr dwExtraInfo; }
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowsHookEx")] static extern IntPtr SetWindowsHookExMouse(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    // Used only by the "Browsers & Steam only" mode (process names without .exe).
    static readonly HashSet<string> BrowsersAndSteam = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "opera", "opera_gx", "msedge", "chrome", "firefox", "brave", "vivaldi", "arc", "waterfox", "librewolf",
        "zen", "floorp", "thorium", "chromium", "iexplore", "steam", "steamwebhelper"
    };

    LowLevelMouseProc mouseProc;              // kept as a field so the garbage collector never frees it
    IntPtr mouseHook = IntPtr.Zero;
    volatile bool mb4Enabled = true;
    volatile bool globalMode = true;          // true = whole PC, false = browsers & Steam only

    IntPtr cachedHwnd = IntPtr.Zero;
    bool cachedMatch = false;
    long blockedDown = 0, blockedUp = 0;
    DateTime lastBlockLog = DateTime.MinValue;
    int suppressedLogs = 0;

    void InstallMouseHook()
    {
        mouseProc = MouseHookCallback;
        mouseHook = SetWindowsHookExMouse(WH_MOUSE_LL, mouseProc, moduleHandle, 0);
        if (mouseHook == IntPtr.Zero) Log.Write("ERROR MB4 hook install failed, Win32 error " + Marshal.GetLastWin32Error());
        else Log.Write("HOOK installed: MB4 blocker (WH_MOUSE_LL)");
    }

    IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        int msg = wParam.ToInt32();
        // Everything except MB4/MB5 press and release passes straight through, immediately.
        if (msg != WM_XBUTTONDOWN && msg != WM_XBUTTONUP) return CallNextHookEx(mouseHook, nCode, wParam, lParam);
        try
        {
            if (nCode >= 0 && mb4Enabled)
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
        catch (Exception ex) { Log.Write("ERROR in MB4 hook: " + ex.Message); }
        return CallNextHookEx(mouseHook, nCode, wParam, lParam);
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

    void SetMb4Enabled(bool value, string source)
    {
        mb4Enabled = value;
        SaveSettings();
        RefreshUi();
        Log.Write("TOGGLE Block MB4=" + (mb4Enabled ? "ON" : "OFF") + " (" + source + ")");
    }

    void OnModeChanged(object s, EventArgs e)
    {
        if (loadingUi) return;
        globalMode = rbGlobal.Checked;
        cachedHwnd = IntPtr.Zero;
        SaveSettings();
        Log.Write("MODE " + (globalMode ? "global (whole PC)" : "browsers+steam only"));
    }

    // =====================================================================================
    //  MODULE 2 - WASD <-> Arrow Keys Swap
    // =====================================================================================
    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x0100;
    const int WM_KEYUP = 0x0101;
    const int WM_SYSKEYDOWN = 0x0104;
    const int WM_SYSKEYUP = 0x0105;
    const uint LLKHF_INJECTED = 0x10;
    const uint INPUT_KEYBOARD = 1;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const uint MAPVK_VK_TO_VSC = 0;
    const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_NOREPEAT = 0x4000;
    const int HOTKEY_WASD = 0x4D34;
    // Marker written into dwExtraInfo of every key we inject, so we recognise our own keys.
    static readonly UIntPtr InjectMarker = new UIntPtr(0x424D4234);

    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public INPUTUNION u; }

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowsHookEx")] static extern IntPtr SetWindowsHookExKeyboard(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // W <-> Up, A <-> Left, S <-> Down, D <-> Right (both directions).
    static readonly Dictionary<uint, ushort> SwapMap = new Dictionary<uint, ushort> {
        { 0x57, 0x26 }, { 0x26, 0x57 },
        { 0x41, 0x25 }, { 0x25, 0x41 },
        { 0x53, 0x28 }, { 0x28, 0x53 },
        { 0x44, 0x27 }, { 0x27, 0x44 }
    };

    LowLevelKeyboardProc keyboardProc;        // kept as a field so the garbage collector never frees it
    IntPtr keyboardHook = IntPtr.Zero;
    volatile bool wasdEnabled = false;        // default OFF on a fresh install
    bool wasdHotkeyEnabled = true;            // default ON
    HotkeyWindow hotkeyWindow;
    bool hotkeyRegistered = false;

    // Physical key -> key it was remapped to when it was pressed. Used so the release always
    // releases exactly the key that was pressed, even if the swap was toggled meanwhile.
    readonly Dictionary<uint, ushort> activeRemaps = new Dictionary<uint, ushort>();
    // Physical keys that went down WITHOUT being remapped (swap off, or Ctrl/Alt/Win held) and
    // are still held. Their repeats and release must stay unmapped.
    readonly HashSet<uint> heldUnmapped = new HashSet<uint>();
    long swappedEvents = 0;

    void InitWasdModule()
    {
        keyboardProc = KeyboardHookCallback;
        hotkeyWindow = new HotkeyWindow();
        hotkeyWindow.HotkeyPressed = OnHotkey;
        if (wasdEnabled) InstallKeyboardHook();
        else Log.Write("WASD swap OFF: keyboard hook not installed");
        UpdateWasdHotkeyRegistration();
    }

    void InstallKeyboardHook()
    {
        if (keyboardHook != IntPtr.Zero) return;
        keyboardHook = SetWindowsHookExKeyboard(WH_KEYBOARD_LL, keyboardProc, moduleHandle, 0);
        if (keyboardHook == IntPtr.Zero) Log.Write("ERROR WASD keyboard hook install failed, Win32 error " + Marshal.GetLastWin32Error());
        else Log.Write("HOOK installed: WASD swap (WH_KEYBOARD_LL)");
    }

    void RemoveKeyboardHook()
    {
        if (keyboardHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(keyboardHook);
        keyboardHook = IntPtr.Zero;
        Log.Write("HOOK removed: WASD swap");
    }

    static bool IsDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    static bool IsArrow(ushort vk) { return vk >= 0x25 && vk <= 0x28; }

    void SendKey(ushort vk, bool up)
    {
        INPUT[] input = new INPUT[1];
        input[0].type = INPUT_KEYBOARD;
        input[0].u.ki.wVk = vk;
        input[0].u.ki.wScan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        uint flags = 0;
        if (IsArrow(vk)) flags |= KEYEVENTF_EXTENDEDKEY;   // arrow keys are extended keys
        if (up) flags |= KEYEVENTF_KEYUP;
        input[0].u.ki.dwFlags = flags;
        input[0].u.ki.dwExtraInfo = InjectMarker;
        if (SendInput(1, input, Marshal.SizeOf(typeof(INPUT))) != 1)
            Log.Write("ERROR SendInput failed for vk=0x" + vk.ToString("X2") + ", Win32 error " + Marshal.GetLastWin32Error());
    }

    IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                bool isDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                bool isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;
                if (isDown || isUp)
                {
                    KBDLLHOOKSTRUCT k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    // Never touch injected keys (including our own): this is what prevents loops.
                    if ((k.flags & LLKHF_INJECTED) == 0 && k.dwExtraInfo != InjectMarker)
                    {
                        ushort target;
                        if (SwapMap.TryGetValue(k.vkCode, out target))
                        {
                            uint phys = k.vkCode;
                            if (isDown)
                            {
                                ushort active;
                                if (activeRemaps.TryGetValue(phys, out active))
                                {
                                    SendKey(active, false);   // auto-repeat of a remapped key
                                    swappedEvents++;
                                    return (IntPtr)1;
                                }
                                if (heldUnmapped.Contains(phys))
                                    return CallNextHookEx(keyboardHook, nCode, wParam, lParam);   // repeat of an unmapped press

                                bool shortcutHeld = IsDown(VK_CONTROL) || IsDown(VK_MENU) || IsDown(VK_LWIN) || IsDown(VK_RWIN);
                                if (wasdEnabled && !shortcutHeld)
                                {
                                    activeRemaps[phys] = target;
                                    SendKey(target, false);
                                    swappedEvents++;
                                    return (IntPtr)1;         // swallow the physical key
                                }
                                heldUnmapped.Add(phys);
                            }
                            else // key up
                            {
                                ushort active;
                                if (activeRemaps.TryGetValue(phys, out active))
                                {
                                    activeRemaps.Remove(phys);
                                    SendKey(active, true);    // release exactly the key that was pressed
                                    swappedEvents++;
                                    return (IntPtr)1;
                                }
                                heldUnmapped.Remove(phys);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) { Log.Write("ERROR in WASD hook: " + ex.Message); }
        return CallNextHookEx(keyboardHook, nCode, wParam, lParam);
    }

    // Releases every remapped key that is still held, so nothing stays stuck after a toggle or exit.
    void ReleaseHeldRemaps(string reason)
    {
        if (activeRemaps.Count == 0) return;
        foreach (KeyValuePair<uint, ushort> kv in activeRemaps) SendKey(kv.Value, true);
        Log.Write("WASD released " + activeRemaps.Count + " held remapped key(s) (" + reason + ")");
        activeRemaps.Clear();
    }

    void SetWasdEnabled(bool value, string source)
    {
        if (wasdEnabled == value) { RefreshUi(); return; }
        if (!value)
        {
            ReleaseHeldRemaps("swap turned off");
            wasdEnabled = false;
            RemoveKeyboardHook();
        }
        else
        {
            heldUnmapped.Clear();
            wasdEnabled = true;
            InstallKeyboardHook();
            // Remember swap keys that are already held down right now, so they stay unmapped until released.
            foreach (uint vk in SwapMap.Keys) if (IsDown((int)vk)) heldUnmapped.Add(vk);
        }
        SaveSettings();
        RefreshUi();
        Log.Write("TOGGLE WASD<->Arrows=" + (wasdEnabled ? "ON" : "OFF") + " (" + source + ")");
    }

    void OnWasdHotkeyChanged(object s, EventArgs e)
    {
        if (loadingUi) return;
        wasdHotkeyEnabled = cbWasdHotkey.Checked;
        UpdateWasdHotkeyRegistration();
        SaveSettings();
        Log.Write("WASD hotkey Ctrl+Alt+W enabled=" + wasdHotkeyEnabled);
    }

    void UpdateWasdHotkeyRegistration()
    {
        if (hotkeyWindow == null) return;
        if (wasdHotkeyEnabled && !hotkeyRegistered)
        {
            hotkeyRegistered = RegisterHotKey(hotkeyWindow.Handle, HOTKEY_WASD, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x57);
            if (hotkeyRegistered) Log.Write("HOTKEY registered: Ctrl+Alt+W (toggle WASD<->Arrows)");
            else Log.Write("ERROR could not register hotkey Ctrl+Alt+W (maybe used by another app), Win32 error " + Marshal.GetLastWin32Error());
        }
        else if (!wasdHotkeyEnabled && hotkeyRegistered)
        {
            UnregisterHotKey(hotkeyWindow.Handle, HOTKEY_WASD);
            hotkeyRegistered = false;
            Log.Write("HOTKEY unregistered: Ctrl+Alt+W");
        }
    }

    void OnHotkey(int id)
    {
        if (id != HOTKEY_WASD) return;
        SetWasdEnabled(!wasdEnabled, "hotkey Ctrl+Alt+W");
        if (!hideTray && tray != null)
        {
            try
            {
                tray.ShowBalloonTip(1200, "BlockMB4", "WASD \u2194 Arrows: " + (wasdEnabled ? "ON" : "OFF"), ToolTipIcon.None);
            }
            catch { }
        }
    }

    // =====================================================================================
    //  APP: window, tray, startup, settings, exit
    // =====================================================================================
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
        Log.Write("PANEL shown (" + reason + ")");
    }

    void HideWindow(string reason)
    {
        form.Hide();
        Log.Write("PANEL hidden (" + reason + "), modules keep running. tray visible=" + !hideTray);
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
        mb4Toggle.Text = mb4Enabled ? "Blocking MB4: ON" : "Blocking MB4: OFF";
        mb4Toggle.ForeColor = mb4Enabled ? Color.FromArgb(0, 128, 0) : Color.Firebrick;
        rbGlobal.Checked = globalMode;
        rbLimited.Checked = !globalMode;

        wasdToggle.Text = wasdEnabled ? "WASD \u2194 Arrows: ON" : "WASD \u2194 Arrows: OFF";
        wasdToggle.ForeColor = wasdEnabled ? Color.FromArgb(0, 128, 0) : Color.Firebrick;
        cbWasdHotkey.Checked = wasdHotkeyEnabled;

        cbStartup.Checked = IsStartupEnabled();
        cbHideTray.Checked = hideTray;

        trayMb4.Text = "Block MB4: " + (mb4Enabled ? "ON" : "OFF");
        trayMb4.Checked = mb4Enabled;
        trayWasd.Text = "WASD \u2194 Arrows: " + (wasdEnabled ? "ON" : "OFF");
        trayWasd.Checked = wasdEnabled;
        string tip = "BlockMB4 - MB4 " + (mb4Enabled ? "ON" : "OFF") + " - WASD swap " + (wasdEnabled ? "ON" : "OFF");
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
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
        ReleaseHeldRemaps("exit");
        if (hotkeyRegistered && hotkeyWindow != null) { UnregisterHotKey(hotkeyWindow.Handle, HOTKEY_WASD); hotkeyRegistered = false; }
        RemoveKeyboardHook();
        if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; Log.Write("HOOK removed: MB4 blocker"); }
        tray.Visible = false;
        Log.Write("EXIT clean (" + source + "). totalBlockedDown=" + blockedDown + " totalBlockedUp=" + blockedUp + " swappedKeyEvents=" + swappedEvents);
        showEvent.Set();   // release the waiter thread
        if (hotkeyWindow != null) hotkeyWindow.DestroyHandle();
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
                if (t == "enabled=0") mb4Enabled = false;
                if (t == "mode=limited") globalMode = false;
                if (t == "hidetray=1") hideTray = true;
                if (t == "wasdswap=1") wasdEnabled = true;
                if (t == "wasdhotkey=0") wasdHotkeyEnabled = false;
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
                "enabled=" + (mb4Enabled ? "1" : "0") + Environment.NewLine +
                "mode=" + (globalMode ? "global" : "limited") + Environment.NewLine +
                "hidetray=" + (hideTray ? "1" : "0") + Environment.NewLine +
                "wasdswap=" + (wasdEnabled ? "1" : "0") + Environment.NewLine +
                "wasdhotkey=" + (wasdHotkeyEnabled ? "1" : "0") + Environment.NewLine);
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
