@echo off
rem Builds NetOverlay from source and opens its installer.
rem (Most people should just download NetOverlay-Setup.exe from the Releases page instead.)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" || (pause & exit /b 1)
start "" "%~dp0bin\NetOverlay.exe"
