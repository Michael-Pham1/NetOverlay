# Installs NetOverlay for the current user (no admin needed):
#   - copies the app to %LOCALAPPDATA%\Programs\NetOverlay
#   - adds a Start Menu shortcut (and optionally a desktop one)
#   - lists it in Settings > Apps so it can be uninstalled from there
#   - starts it
param([switch]$Desktop, [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src  = Join-Path $root 'bin\NetOverlay.exe'

if (-not (Test-Path $src)) {
    Write-Host 'Building NetOverlay...'
    & (Join-Path $root 'build.ps1')
}

$dir = Join-Path $env:LOCALAPPDATA 'Programs\NetOverlay'
$exe = Join-Path $dir 'NetOverlay.exe'

# Close a running copy so the file can be replaced.
Get-Process NetOverlay -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item $src $exe -Force
Copy-Item (Join-Path $root 'uninstall.ps1') $dir -Force

$shell = New-Object -ComObject WScript.Shell
function New-Shortcut([string]$path) {
    $s = $shell.CreateShortcut($path)
    $s.TargetPath = $exe
    $s.WorkingDirectory = $dir
    $s.IconLocation = "$exe,0"
    $s.Description = 'Network stats overlay for games'
    $s.Save()
}
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'NetOverlay.lnk'
New-Shortcut $startMenu
if ($Desktop) { New-Shortcut (Join-Path ([Environment]::GetFolderPath('Desktop')) 'NetOverlay.lnk') }

# Settings > Apps entry
$un = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NetOverlay'
New-Item -Path $un -Force | Out-Null
$props = @{
    DisplayName     = 'NetOverlay'
    DisplayVersion  = '1.0.0'
    Publisher       = 'NetOverlay'
    DisplayIcon     = "$exe,0"
    InstallLocation = $dir
    UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$dir\uninstall.ps1`""
}
foreach ($k in $props.Keys) { Set-ItemProperty -Path $un -Name $k -Value $props[$k] }
Set-ItemProperty -Path $un -Name NoModify -Value 1 -Type DWord
Set-ItemProperty -Path $un -Name NoRepair -Value 1 -Type DWord

# If "Start with Windows" was on, point it at the installed copy.
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if ((Get-ItemProperty $run -ErrorAction SilentlyContinue).NetOverlay) {
    Set-ItemProperty $run -Name NetOverlay -Value "`"$exe`""
}

Write-Host "Installed to $dir"
Write-Host 'Find it in the Start Menu as "NetOverlay".'
if (-not $NoStart) { Start-Process $exe }
