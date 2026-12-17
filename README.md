# NetOverlay

A tiny, always-on-top network stats bar for Windows that works over **any game**,
whether or not the game has its own network display.

```
PING   23ms  JIT  2ms  LOSS  0.0%  LAN  1ms  ↓  1.2 ↑  0.3 Mbps
```

- **Click-through**: it never steals focus or blocks your mouse.
- **Color-coded**: green / yellow / red for good / so-so / bad.
- **Lightweight**: one small exe, nothing else to install.

## Install

1. Download **`NetOverlay-Setup.exe`** from the
   [latest release](https://github.com/Michael-Pham1/NetOverlay/releases/latest).
2. Run it and click **Install**.

If Windows says **"Windows protected your PC"**, click **More info → Run anyway**.

## Using it

Look for the **signal-bars icon** in the system tray (it may be under the **^** arrow).

- **Left-click**: turn the bar on / off
- **Right-click**: settings

| Hotkey | Action |
|---|---|
| `Ctrl+Alt+N` | Show / hide |
| `Ctrl+Alt+M` | Move the bar |
| `Ctrl+Alt+Q` | Quit |

## What the numbers mean

| Stat | Meaning |
|---|---|
| **PING** | How long data takes to reach the internet and come back. Lower is better. |
| **JIT** (jitter) | How much your ping jumps around. High jitter = rubber-banding and stutter. |
| **LOSS** | Percent of data that never arrived. Anything above 0% can cause teleporting. |
| **LAN** | Ping to your own router. If PING is high but LAN is low, the problem is outside your house; if both are high, it's your Wi-Fi. |
| **↓ / ↑** | How much your PC is downloading / uploading right now. |

### Game server ping

Turn on **Game server ping** in the settings to measure ping to the server your game is actually
connected to, instead of a general internet address. It asks for admin permission. The bar then shows:

- **SRV**: ping to your game's server
- **SRV~**: the server doesn't answer pings, so this is a point right next to it (within a few ms)
- **NET**: general internet ping, shown when no game is detected or the game's server can't be measured

Some games' servers can't be measured from outside the game (they ignore pings and their network
hides the route), so those stay on **NET**. Hover over the tray icon to see which server was found.

It only reads network info Windows already provides. It never touches the game itself.

## Building from source

```powershell
.\build.ps1
```

Outputs `bin\NetOverlay.exe` using the C# compiler built into Windows.
