# Rigol DS1054Z Control

Windows software for the **Rigol DS1000Z** oscilloscope family (DS1054Z, DS1074Z, DS1104Z and the S / Plus variants).
It controls the scope over **USB or LAN**, captures waveforms (up to the full 24 Mpts memory), reads the scope's measurements and saves screenshots.

![Main window](docs/screenshots/main-window.png)

> **Status: v0.1.1 pre-release (Stage 1).** Everything listed below has been tested on a real DS1054Z
> with the 100 MHz and option unlocks (reports as DS1104Z, firmware 00.04.04.SP3), over USB and LAN.
> Ripple tools (Stage 2) and serial decoding (Stage 3) are planned.

## Features

- **Connect over USB or LAN.** Scan finds scopes on USB and on your local network (VXI-11 or the raw socket on port 5555). The last address is remembered.
- **Front-panel controls.** Run, Stop, Single, Force, Auto and Clear. Per channel: on/off, volts/div, offset, coupling, probe ratio, 20 MHz limit and invert. Timebase and delay. Edge trigger: source, slope, level, sweep and coupling. Acquire mode, averages and memory depth.
- **Settings read back from the scope** after every change, plus an option to follow the scope's own knobs.
- **Screen capture.** Every channel that is on (1200 points each), plotted in the scope's own colors, with the volts axis matching the scope's screen. Live mode repeats the capture.
- **Full-memory capture** of one channel, up to **24 Mpts**, with progress and Cancel. About 33 s over USB, 38–40 s over LAN. Zooms and pans smoothly.
- **Measurements.** The scope's built-in Vpp, Vmax, Vmin, Vavg, Vrms, frequency, period, rise, fall and +duty, once or every 3 seconds.
- **Save** waveforms as CSV and the plot as PNG.
- **Screenshots** of the scope's screen (menus included), saved as PNG and optionally copied to the clipboard.
- **SCPI console** with command history.
- **Recovers from a pulled cable**: it detects the loss within a few seconds and reconnects cleanly.

| Full-memory capture (24 Mpts) | Scope screenshot |
|---|---|
| ![Full memory](docs/screenshots/full-memory.png) | ![Scope screenshot](docs/screenshots/scope-screenshot.png) |

## Requirements

- Windows 10 or 11, 64-bit.
- A **VISA library**, installed separately. Use one of:
  - [NI-VISA](https://www.ni.com/en/support/downloads/drivers/download.ni-visa.html). Tested. Tick ".NET Runtime" when installing.
  - R&S VISA. Smaller, and should also work.
- A Rigol DS1000Z-family oscilloscope, connected by USB or Ethernet.

The release download is **self-contained**: .NET does not need to be installed.

## Installing

1. Install a VISA library (see above) and restart Windows.
2. Download the ZIP from [Releases](../../releases) and unzip it anywhere.
3. Run `Rigol-DS1054Z-Control.exe`.
4. Click **Scan**, pick the scope, and click **Connect**.

Over LAN, the address looks like `TCPIP0::192.168.x.x::5555::SOCKET` or `TCPIP0::192.168.x.x::INSTR`.
The scope shows its address under **Utility → IO Setting → LAN Config**.

The full **[User Manual (PDF)](docs/Rigol-DS1054Z-Control-User-Manual.pdf)** covers every panel.

## Notes on this scope's firmware

These were found while testing on firmware 00.04.04.SP3, and the app works around them:

- `*OPT?` is not supported (it times out). Installed options are listed under **Utility → Options → Installed**.
- A VISA device clear can stop the scope answering over USB, so the app never sends one.
- An unmeasurable item (e.g. rise time at a slow timebase) is answered with `measure error!` **plus an extra blank line**. The app reads and discards that line; otherwise every later reply would be out of step.
- In **Normal** or **Single** sweep with no trigger, the scope does not answer a waveform request until it triggers. The app checks first and shows "Waiting for a trigger" instead of asking.

## Building from source

- Visual Studio 2026 with the **.NET desktop development** workload (.NET 10 SDK).
- Open `Rigol-DS1054Z-Control.slnx`. NuGet restores `IviFoundation.Visa` and `ScottPlot.WPF` automatically.
- For normal use and testing, run with **Ctrl+F5** (Start Without Debugging). Under the debugger, Visual Studio pauses on timeouts the app already handles.
- Self-contained single-file build:

  ```
  dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
  ```

  The output is in `bin\Release\net10.0-windows\win-x64\publish\`.

## Files the program writes

| What | Where |
|---|---|
| Settings | `%AppData%\Rigol-DS1054Z-Control\settings.json` |
| Screenshots, CSV and PNG files | `Documents\Rigol-DS1054Z` (changeable under File → Change save folder) |

## License and credits

Rigol DS1054Z Control is © 2026 T. Carter. It is **free and open-source software**, released under the
[GNU General Public License v3.0 or later](LICENSE) (GPL-3.0-or-later). You may use it for any purpose,
including commercial use, and study, share and change it. If you distribute it or a changed version,
you must do so under the same license and make the source code available.

Version 0.1.0 was released under the MIT License; from version 0.1.1 on, the GPL applies.

**Additional permission (GPL-3.0 section 7):** as the copyright holder, T. Carter gives permission to
combine this program with the IVI VISA.NET library (IviFoundation.Visa) and with any vendor VISA
library (such as NI-VISA or R&S VISA), and to distribute the result, even though those libraries are
not under the GPL. The GPL applies to this program's own code in all other respects.

It uses ScottPlot and IVI VISA.NET; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

This project is not affiliated with or endorsed by RIGOL Technologies. "Rigol", "DS1054Z" and "UltraVision" are trademarks of their owner.

This software is provided "as is", without warranty of any kind (see sections 15 and 16 of the [LICENSE](LICENSE)). You use it at your own risk.

Contact: T. Carter, codeman.tcarter@protonmail.com
