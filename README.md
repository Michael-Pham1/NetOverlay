# NetOverlay

A tiny, always-on-top network stats bar for Windows that works over **any game**,
whether or not the game has its own network display.

```
PING   23ms  JIT  2ms  LOSS  0.0%  LAN  1ms  ↓  1.2 ↑  0.3 Mbps
```

- **Click-through**: it never steals focus or blocks your mouse.
- **Color-coded**: green / yellow / red for good / so-so / bad.
- **Lightweight**: one ~20 KB exe, no dependencies beyond Windows itself.

## What the numbers mean

| Stat | Meaning |
|---|---|
| **PING** | Round-trip time to an internet host (default `1.1.1.1`). Your overall connection delay. |
| **JIT** (jitter) | How much ping jumps around between samples. High jitter = rubber-banding and stutter even if average ping is fine. |
| **LOSS** | Percent of pings that never came back over the last 30 seconds. |
| **LAN** | Ping to your own router. High PING + low LAN = problem is past your house; both high = your Wi-Fi / home network. |
| **↓ / ↑** | Current whole-PC download / upload in Mbps. |

PING measures to a general internet host, not your specific game server. Windows can't
see which server a game is using over UDP. If you know a server's IP, launch with
`--target <ip>`.

## Install

1. Double-click **`Install.bat`**.
2. That's it: it builds the app (using the C# compiler built into Windows), installs it to
   `%LOCALAPPDATA%\Programs\NetOverlay`, adds Start Menu and desktop shortcuts, and starts it.

No admin rights needed. Uninstall from **Settings → Apps → NetOverlay**.

## Using it

Look for the **signal-bars icon** in the system tray (it may be under the **^** arrow;
drag it onto the taskbar to keep it visible).

- **Left-click** the icon: turn the bar on / off (green = on, grey = off)
- **Right-click** the icon:
  - **What to show**: pick any of Ping, Jitter, Loss, LAN, Download, Upload
  - **Position**: top or bottom, left / center / right
  - **Start with Windows**
  - **Quit**

Your choices are remembered.

| Hotkey | Action |
|---|---|
| `Ctrl+Alt+N` | Show / hide |
| `Ctrl+Alt+M` | Cycle position |
| `Ctrl+Alt+Q` | Quit |

Opening NetOverlay again from the Start Menu while it's already running brings the bar back.

**Games:** use **borderless windowed** (a.k.a. windowed fullscreen) mode. Windows doesn't
allow other windows to draw over true *exclusive* fullscreen.

### Command-line options

| Option | Default | |
|---|---|---|
| `--target <host>` | `1.1.1.1` | Host to ping |
| `--opacity <0.1–1.0>` | `0.75` | Bar opacity |
| `--corner tl\|tc\|tr\|bl\|bc\|br` | saved choice | Override the position |

## Building

```powershell
.\build.ps1
```

Outputs `bin\NetOverlay.exe`. Uses the .NET Framework 4 `csc.exe` that ships with Windows.
Source is a single file: [`src/NetOverlay.cs`](src/NetOverlay.cs).
