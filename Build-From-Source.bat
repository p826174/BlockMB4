@echo off
rem Builds BlockMB4.exe from BlockMB4.cs using the C# compiler that ships with Windows (.NET Framework 4).
rem Nothing is downloaded. Output: BlockMB4.exe in this folder.
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo Could not find the Windows C# compiler ^(csc.exe^). .NET Framework 4 is required.
  pause
  exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /win32manifest:app.manifest /out:BlockMB4.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll BlockMB4.cs
if errorlevel 1 (
  echo Build FAILED.
) else (
  echo Build OK: %~dp0BlockMB4.exe
)
pause
