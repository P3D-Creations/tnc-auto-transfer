@echo off
REM Compiles TNCWatcher-Tray.cs into TNCWatcher-Tray.exe in build\ (development; the installer build does this too).
REM Uses the C# compiler that ships with Windows (.NET Framework) - no SDK needed.
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%~dp0..\build" mkdir "%~dp0..\build"
"%CSC%" /nologo /target:winexe /out:"%~dp0..\build\TNCWatcher-Tray.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll /r:System.Security.dll /r:System.Web.Extensions.dll "%~dp0TNCWatcher-Tray.cs"
if %errorlevel% equ 0 (
    echo Built: %~dp0..\build\TNCWatcher-Tray.exe
) else (
    echo BUILD FAILED
)
pause
