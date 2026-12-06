First public release (pre-release): Stage 1.

**Download:** `Rigol-DS1054Z-Control-v0.1.0.zip` below. Unzip it and run `Rigol-DS1054Z-Control.exe`. .NET is included; you only need a VISA library (NI-VISA or R&S VISA) installed first. See the README.

### What it does
- USB and LAN control of the Rigol DS1000Z family (DS1054Z, DS1074Z, DS1104Z and variants).
- Run control, channel, timebase, edge-trigger and acquire settings, read back from the scope after every change, with an option to follow the scope's knobs.
- Screen capture of all channels that are on, in the scope's colors, with Live mode.
- Full-memory capture of one channel, up to 24 Mpts (about 33 s over USB, 38–40 s over LAN).
- The scope's built-in measurements, once or every 3 seconds.
- CSV and PNG saving, scope screenshots, SCPI console.
- Detects a pulled cable within a few seconds and reconnects cleanly.

### Tested on
- DS1054Z with the 100 MHz and option unlocks (reports as DS1104Z), firmware 00.04.04.SP3, over USB and LAN, Windows 11, NI-VISA. All four channels.

### Known limitations
- Screen capture over LAN gets slower on the higher channels (about 0.8 s on CH1 up to 3.8 s on CH4); to be looked at in the next version.
- The trigger panel sets the edge trigger only. Other trigger types set on the scope are shown but not edited.
- Firmware quirks (`*OPT?` unsupported, the extra line after `measure error!`, no reply to waveform requests while waiting for a trigger) are worked around; see the README.

### Coming next
- Stage 2: ripple tools (ripple preset, Vpp/Vrms tracking and logging, FFT).
- Stage 3: UART, I2C and SPI decoding on the PC.

### Documentation
The User Manual (PDF) is attached and is also in the `docs` folder of the repository.
