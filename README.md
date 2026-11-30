# TF2Lite

**Download:** the ready-to-run exe is on the [Releases page](https://github.com/Carsonn-Liu/TF2Lite/releases/latest).

A lightweight replacement for Jonsbo's J-Center for the **Jonsbo TF2-360SC** AIO, whose pump head
has a 480×480 screen. It shows live CPU/GPU temperatures in the official layouts, lets you pick any
background, and turns the screen off at shutdown, as J-Center does. It uses about 10 MB of RAM in Task Manager (J-Center: about 300 MB)
and has no installer, tray UI or telemetry.

- `TF2Lite.exe monitor`: the background service. It keeps the screen's data theme alive, streams
  sensor values every 3 s, applies background/layout changes live, and blacks the screen out on
  shutdown, logoff and sleep.
- `TF2Background.exe`: a small picker for the background and the number layout (8 official
  layouts), with a live screenshot of the cooler.

Protocol notes: [docs/protocol.md](docs/protocol.md).

## Setup

Download the [latest release](https://github.com/Carsonn-Liu/TF2Lite/releases/latest), or build it yourself (below). Then add **adb** next to the exes:

- Download [Android SDK Platform-Tools for Windows](https://dl.google.com/android/repository/platform-tools-latest-windows.zip)
  ([release page](https://developer.android.com/tools/releases/platform-tools)) and copy `adb.exe`, `AdbWinApi.dll` and
  `AdbWinUsbApi.dll` from its `platform-tools` folder.

Included in the repo and release:

| Path | What |
|---|---|
| `themes\` | The 8 official J-Center backgrounds (`logo230313.gif`, `theme2.png` … `theme8.png`, `theme4.gif`, `theme5.gif`). They are © Jonsbo / J-Center, included so the official themes work out of the box |
| `themes\preview\layout1.png` … `layout8.png` | Screenshots of each official layout on the device, shown by the picker |
| `LibreHardwareMonitorLib.dll` (release only) | [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) 0.9.x, MPL-2.0. Needed to build from source |
Build (uses the .NET Framework 4 compiler that ships with Windows):

```
build.bat        -> out\TF2Lite.exe, out\TF2Background.exe
```

Autostart. CPU temperature needs admin rights, so the task runs with highest privileges:

```
schtasks /create /tn TF2LiteMonitor /sc onlogon /delay 0000:15 /rl highest /tr ^
  "powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\path\to\start_monitor.ps1"
```

Close J-Center before using TF2Lite. The screen accepts only one client at a time.

## Commands

```
TF2Lite.exe monitor [image] [once]   data theme + live sensors (the normal mode)
TF2Lite.exe close                    official "close screen" packet (screen goes black)
TF2Lite.exe theme <1-8>              show an official background once (no live data)
TF2Lite.exe set <image>              show a still image once
TF2Lite.exe fix                      restart the screen's player app, then show screen.jpg
```

`tf2lite.ini`, next to the exe, is written by TF2Background and re-read by the monitor every few
seconds:

```
[screen]
background=C:\path\to\image.png
layout=6          ; 1-8, optional. Built-in themes use their own layout, other images default to 4
```

## Credits and disclaimer

Not affiliated with Jonsbo or the J-Center developers. The protocol was worked out by observing
the vendor app and testing on the device. No vendor code is included. The official theme images in `themes\` belong to Jonsbo. Use at your own
risk.

MIT licensed, see [LICENSE](LICENSE).
