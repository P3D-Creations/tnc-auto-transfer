@echo off
REM Builds releases\TNCWatcher-Setup-<version>.exe and releases\latest.json.
REM Uses the C# compiler that ships with Windows - no SDK needed.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-Installer.ps1"
echo.
pause
