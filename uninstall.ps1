# Removes NetOverlay: the app, its shortcuts, its saved settings,
# the "Start with Windows" entry and the Settings > Apps entry.
$ErrorActionPreference = 'SilentlyContinue'

Get-Process NetOverlay | Stop-Process -Force
Start-Sleep -Milliseconds 500

Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'NetOverlay.lnk')
Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) 'NetOverlay.lnk')
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name NetOverlay
Remove-Item 'HKCU:\Software\NetOverlay' -Recurse
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NetOverlay' -Recurse

$dir = Join-Path $env:LOCALAPPDATA 'Programs\NetOverlay'
# This script may be running from inside $dir, so delete the folder after it exits.
Start-Process cmd.exe -WindowStyle Hidden -ArgumentList "/c timeout /t 2 >nul & rmdir /s /q `"$dir`""

Write-Host 'NetOverlay has been uninstalled.'
