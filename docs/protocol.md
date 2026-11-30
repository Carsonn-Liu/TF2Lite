# Jonsbo TF2-360SC screen protocol (as used by TF2Lite)

Notes from observing the vendor app (J-Center) and testing on the device. Facts only. No vendor
code is included.

## Transport

- The cooler's screen is an Android device (MediaTek), USB `VID_0E8D&PID_201C`, reached with **adb**.
- A player app (`com.hr.cpuinfoshow`) listens on device TCP port **22222**. TF2Lite forwards it
  with `adb forward tcp:23535 tcp:22222`.
- The player accepts **one client at a time**. A stale connection blocks new ones. To recover,
  restart the player: `adb shell am force-stop com.hr.cpuinfoshow`, then
  `adb shell monkey -p com.hr.cpuinfoshow 1`.
- Image files are pushed with `adb push` to `/storage/emulated/0/<name>`. Names are case-sensitive.

## Packet format

`AA F5` + length (u16 LE) + payload + checksum (sum of all previous bytes, mod 256).

The device replies with one or a few bytes. `30` ("0") means OK. The close command replies `31`.
The length field written by the official app often differs from the real size. The player does
not depend on it, and TF2Lite copies the official values.

| Command | Bytes | Meaning |
|---|---|---|
| Sensor data `0x15` | `AA F5 26 00 00 15` + ~36 u16 sensor fields + sum | Live values. Sent every ~3 s; without it the player dims the screen. CPU temp field = °C×10. |
| Data theme `0x35` | `AA F5 [80+6n] 01 35 [n] [project]` + n items + file name (32) + bg (6) + fg (6) + angle (u16) + sum | Selects a background file and the **number layout** (`project`). |
| Static background `0x22` | `AA F5 29 00 00 22 01 [u16] [unit 3] [name 32] sum` | Shows a still image (no live numbers). |
| Close screen `0x1F` | `AA F5 23 00 00 1F "CloseDefault.mp4" (32) sum` | What J-Center sends on shutdown/logoff/sleep. Screen goes black. |
| Screen on | `adb shell am broadcast -a mmi.turn.on.screen` | What J-Center sends on resume. |

### Data-theme items

Each item is `type (u8)`, `value (u16 LE)`, `text (3 bytes, UTF-8, NUL padded)`. The exception
is type 18 (CPU model): value `1`, then a 25-byte name (22 characters + `...` when longer).

| Type | Value | Text |
|---|---|---|
| 2 CPU temp | °C × 10 | `°` |
| 3 CPU voltage, 4 CPU power, 17 CPU fan | — | — |
| 5 CPU load | % × 10 | `%` |
| 7 CPU clock | MHz | `MHz` |
| 13 GPU temp | °C | `°` |
| 14 GPU load | % | `%` |
| 15 GPU clock, 20 GPU voltage, 21 GPU power | — | — |
| 18 CPU model | 1 | name, 25 bytes |

### Official layouts (project index and items, in order)

| Theme | Background | Project | Items |
|---|---|---|---|
| 1 | `logo230313.gif` | 24 | CPU temp |
| 2 | `theme2.png` | 25 | CPU temp, GPU temp, CPU clock |
| 3 | `theme3.png` | 32 | CPU temp, GPU temp |
| 4 | `Theme4.gif` | 30 | CPU temp, CPU load, GPU load, GPU temp |
| 5 | `theme5.gif` | 31 | CPU temp |
| 6 | `theme6.png` | 29 | CPU model, GPU temp, CPU temp, CPU load |
| 7 | `theme7.png` | 33 | CPU temp, CPU model |
| 8 | `theme8.png` | 34 | CPU temp |

Any 480×480 PNG/JPG, or a 480×480 GIF (animated), works as the background with any of these
layouts. The player draws the numbers itself.

## Shutdown

Windows does not deliver `CTRL_SHUTDOWN_EVENT` to console programs that load user32/gdi32, so
TF2Lite uses a hidden top-level window:

- `WM_QUERYENDSESSION` sends the close packet.
- `WM_ENDSESSION(FALSE)` (shutdown cancelled) re-sends the theme.
- `PBT_APMSUSPEND` sends the close packet.
- On resume it sends `mmi.turn.on.screen` and re-sends the theme.
