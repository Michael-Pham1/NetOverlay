@echo off
rem Double-click to build (if needed) and install NetOverlay for this user.
rem Add -Desktop after the .ps1 path below to also get a desktop shortcut.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Desktop
pause
