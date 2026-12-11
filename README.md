# HWIDGET

A small, always-on-top hardware monitor for Windows laptops. Keep it in a corner while you game, render or run AI models, and see at a glance what the CPU and GPU are doing.

![HWIDGET in heat-color mode during a CPU load spike](docs/screenshots/heat.png)

- **Light**: one ~100 KB program, no installs, no services, no internet access, no telemetry.
- **Never wakes a sleeping GPU**: the NVIDIA driver is only asked for readings while an app is already using the GPU, so the dGPU can stay powered down on battery.
- **Readable at any size**: text size is set on its own (Ctrl + scroll). Shrink the window and the graphs step aside, leaving the values.
- **Heat colors**: charts run from cyan to red as a value climbs, so a hot CPU stands out without reading numbers.
- **Your layout**: drag cards into any number of rows and columns, swap them, hide them, color each one.
- Follows the Windows light/dark theme and accent color.

## What it shows

| Card | Source |
|---|---|
| CPU load, clock | Windows performance counters |
| CPU power | Windows Energy Meter (RAPL) |
| CPU temperature, CPU/GPU fans | Laptop embedded controller: ASUS (ATK ACPI) and Lenovo (GameZone WMI) |
| GPU load, power, temperature, clock, limit reason | NVIDIA driver (NVML) |
| VRAM, GPU shared memory | NVIDIA driver while active, Windows counters otherwise |
| RAM, network, disk, battery | Windows |
| Anything the above can't read on your PC | **Fallback**: LibreHardwareMonitor, OpenHardwareMonitor or HWiNFO, if one is running (see below) |

GPU cards show **Off** when the GPU is switched off (Eco / iGPU-only mode), **Sleeping** when Windows has powered it down, **0%** when it's awake but unused, and **â€”** when there's no reading. Hover any card for an explanation.

![The same widget at three window sizes](docs/screenshots/sizes.png)

## Install

1. Download `HWIDGET-<version>.zip` from the [Releases](https://github.com/hadid90/HWIDGET/releases) page and extract it.
2. Double-click `install.cmd`. No admin rights needed: it installs to `%LOCALAPPDATA%\HWWidget`, adds a Start menu entry and an Installed apps entry, and starts the widget.
3. The program isn't code-signed, so SmartScreen may warn you: **More info â†’ Run anyway**.

Right-click the tray icon â†’ **Start with Windows** to launch it at logon. On Lenovo laptops the fan and temperature sensors need admin rights, so the widget asks for elevation once at startup.

Uninstall from **Settings â†’ Apps â†’ Installed apps â†’ HWIDGET**, or run `uninstall.cmd`.

## Use

| Action | How |
|---|---|
| Move | Drag the widget |
| Resize | Drag an edge or corner |
| Slim ↔ graphs | Double-click the widget (each mode remembers its own size) |
| Text size | Ctrl + scroll, or right-click â†’ Text size |
| Zoom everything | Ctrl + Shift + scroll |
| Snap to a size | Right-click â†’ Fit size |
| Arrange cards | Right-click â†’ Edit cards. Drop on a card to swap, on its side for a new column, on its top/bottom edge for a new row, on the tray to hide |
| Color a card | Right-click the card â†’ its color menu (swatch, any color, or Heat) |
| Color scheme | Right-click â†’ Chart colors: Windows accent, Multicolor or Heat |
| Hide to tray | Hover â†’ أ—, or right-click â†’ Hide to tray. Left-click the tray icon to bring it back |

Settings are saved in `hwwidget.cfg` next to the program. Version, license and links are under right-click → **About HWIDGET**.

![About HWIDGET](docs/screenshots/about.png)

## Build from source

Requirements: Windows 10/11. That's it. The build uses the C# compiler that ships with the .NET Framework in every Windows install.

```powershell
git clone https://github.com/hadid90/HWIDGET.git
cd HWIDGET
powershell -ExecutionPolicy Bypass -File build.ps1     # -> build\HWWidget.exe
powershell -ExecutionPolicy Bypass -File package.ps1   # -> dist\HWIDGET-<version>.zip
```

The whole app is one file, [`src/HWWidget.cs`](src/HWWidget.cs), written for C# 5 (the built-in compiler's level), WinForms + GDI+, no NuGet packages.

Pushing a tag like `v7.4` makes the GitHub Actions workflow build the package and attach it to a release.

## Supported hardware

Runs on Windows 10 (1903 or newer) and Windows 11, 64-bit, desktops and laptops. It needs the .NET Framework 4.8 that those versions already include.

| Readings | Built in | Other PCs |
|---|---|---|
| CPU load and clock, RAM, network, disk | Any PC | |
| CPU power | Any PC whose CPU exposes Windows' Energy Meter (most AMD Ryzen and Intel Core from the last few years) | fallback tool |
| CPU temperature, fans | ASUS laptops (ATK ACPI, tested on a ROG Zephyrus G14) and Lenovo laptops with GameZone WMI (tested on a LOQ) | fallback tool |
| GPU load, power, temperature, clock | NVIDIA GPUs (NVML) | AMD / Intel GPUs: fallback tool |
| VRAM, GPU limit reason | NVIDIA GPUs | not available |
| Battery | Laptops | desktops show a dash |

### Fallback sensors

Reading temperatures and fans on every motherboard needs a kernel driver, which HWIDGET deliberately doesn't ship. Instead, if one of these tools is running, HWIDGET takes whatever it can't read itself from there (checked in this order):

1. **[LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)** (free, open source). Run it as administrator; HWIDGET reads its WMI sensors. Tick *Options → Run On Windows Startup* and *Start Minimized* to keep it in the background.
2. **OpenHardwareMonitor**, same way (older, unmaintained).
3. **[HWiNFO](https://www.hwinfo.com/)**: turn on *Settings → Shared Memory Support*. In the free version shared memory switches itself off after 12 hours until you turn it on again, so LibreHardwareMonitor is the better choice for always-on use.

Hover a card to see where its reading comes from. Nothing is installed or started for you, and the built-in readers always come first.

## Reporting a problem

Right-click the widget (or the tray icon) → **Diagnostics**:

- **Save diagnostics report (to Desktop)** writes one text file with your Windows version, PC model, CPU and GPU, which sensor sources worked, what every card shows and why, and your settings. No personal files, nothing is sent anywhere.
- For problems that come and go, turn on **Debug logging** first (or start `HWWidget.exe --debug`), use the widget until the problem shows up, then save the report: it includes the last part of the log.

Attach the file to an [issue](https://github.com/hadid90/HWIDGET/issues). Crashes are always written to `hwwidget-debug.log` next to the program, even with debug logging off. `HWWidget.exe --report=C:\path\report.txt` writes a report without opening the widget.

## License

Copyright آ© 2026 HadiD90.

HWIDGET is free software: you can redistribute it and/or modify it under the terms of the [GNU General Public License v3.0](LICENSE) or (at your option) any later version. It is distributed in the hope that it will be useful, but **without any warranty**.
