# BlockMB4

Stop Mouse Button 4 from acting as "Back".

## Download

- **Download the ready-to-run program:** [BlockMB4 v1.0 release](https://github.com/p826174/BlockMB4/releases/tag/v1.0) - get `BlockMB4-Share.zip` (program + source + build script) or `BlockMB4.exe` on its own.
- **Build it yourself from source:** see [Build it yourself from source](#build-it-yourself-from-source) below. Everything is one readable C# file, compiled with the C# compiler that ships with Windows.

## WHAT IT DOES
Mouse Button 4 (the side "Back" button, also called XBUTTON1) makes browsers,
the Steam overlay browser, File Explorer and many other apps go Back.
If you use that button for Push-to-Talk, every press also jumps a page back.
BlockMB4 quietly swallows Mouse Button 4 presses so nothing navigates Back.
Mouse Button 5 (Forward) and every other button are left alone.

## WHY PUSH-TO-TALK STILL WORKS
BlockMB4 uses a standard Windows low-level mouse hook (SetWindowsHookEx with
WH_MOUSE_LL). That hook only stops the button from being delivered as a normal
window message, which is what makes apps go "Back". Discord, in-game voice and
most Push-to-Talk tools read the mouse through Raw Input, a separate path that
the hook does not affect, so they still hear the button.
If your Push-to-Talk does NOT use Raw Input and stops hearing MB4, open the
menu and switch the mode to "Browsers & Steam only", or turn blocking OFF.

## WHAT IT DOES NOT DO
- No internet access, no telemetry, no updates, no data collection.
- No admin rights needed. No drivers, no extra files, no installer.
- It only uses Windows' own .NET Framework and user32.dll.

## THE MENU
Double-click BlockMB4.exe to open the small menu.
- ON / OFF button: turns blocking on or off.
- Mode: "Whole PC" (default) blocks MB4 everywhere, including the Steam
  overlay in games. "Browsers & Steam only" blocks it only while a browser
  or Steam window is in front.
- Start with Windows: adds (or removes) a startup entry for your user account
  at HKCU\Software\Microsoft\Windows\CurrentVersion\Run, value "BlockMB4".
  It starts silently with "--background".
- Hide system tray icon: runs completely in the background with no icon.
  To reopen the menu later, just run BlockMB4.exe again.
- Minimize, or the window's X button: hides the menu. Blocking keeps running.
- Open Log: opens the log file.
- Quit: removes the hook and exits completely.

While the tray icon is shown: double-click it to open the menu, or right-click
for Open Menu / Enabled / Quit.

## FILES IT WRITES
- Settings: %LOCALAPPDATA%\BlockMB4\settings.ini
- Log:      %LOCALAPPDATA%\BlockMB4\logs\blockmb4.log
The log is plain text with timestamps: start, hook installed, blocked presses,
setting changes, errors and exit. It rolls over at about 1 MB.

## BUILD IT YOURSELF FROM SOURCE
1. Read BlockMB4.cs. It is one plain, commented C# file.
2. Double-click Build-From-Source.bat. It calls the C# compiler included with
   Windows (C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe) and
   produces BlockMB4.exe in the same folder in a couple of seconds.
Or run this yourself in a command prompt in this folder:
```bat
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /target:winexe /win32manifest:app.manifest /out:BlockMB4.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll BlockMB4.cs
```

## REMOVE IT COMPLETELY
1. Open the menu (run BlockMB4.exe) and uncheck "Start with Windows".
2. Click Quit.
3. Delete BlockMB4.exe and the folder %LOCALAPPDATA%\BlockMB4.
