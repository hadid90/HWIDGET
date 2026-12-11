# Changelog

## 7.4
- **Fallback sensors**: readings the widget can't get itself (temperatures and fans on non-ASUS/Lenovo PCs, AMD/Intel GPUs, CPU power) are taken from LibreHardwareMonitor, OpenHardwareMonitor or HWiNFO (shared memory) when one of them is running. The card's tooltip says where a reading came from.
- **Diagnostics** menu: Debug logging (also `--debug`), Save diagnostics report (to Desktop), Open log folder. `--report[=file]` writes a report and exits. Crashes are always logged.
- Clearer hints on cards without a sensor.

## 7.3
- **Double-click to switch** between slim (values only, no graphs) and the full size with graphs. Each mode remembers the size you last left it at, also after a restart (`full=` / `slim=` in the config). A drag, the edges and the close button are not affected.

## 7.2
- **About HWIDGET** page (right-click the widget or the tray icon): version, author, GitHub link, license.
- New name: HWIDGET. The installer renames the Start menu entry and Installed apps entry; settings carry over.
- Version is now stored in the program itself; the installer reads it from there.
- Source published under GPL-3.0-or-later.

## 7.1
- **Heat colors**: charts go from cyan through blue, violet and magenta to red as a value climbs. Each card has its own cool and hot points (CPU temp: cyan at 50 °C, red at 90 °C). Turn it on for every card (Chart colors → Heat) or for single cards (right-click a card).

## 7.0
- Text size independent of the window size (Ctrl + scroll; Ctrl + Shift + scroll zooms everything).
- Graphs hide automatically when the widget gets too small; values stay readable, with a thin level bar.
- Fit size presets: Smallest, Values + min/max, Small / Medium / Large graphs.
- Edit cards: drop a card on another card to swap them.
- Per-card colors (12 swatches or any color), alongside Windows accent and Multicolor.
- Clear GPU states: Off (Eco mode / disabled), Sleeping, 0 %, and a dash for "no reading", with hover tooltips explaining each card.
- Fixed: GPU cards stuck on "n/a" when the laptop started in Eco mode; the GPU is now picked up when it is switched back on.
- Installer closes / repoints a copy running as administrator (Lenovo).

## 6.x and earlier
- Tray icon, start with Windows (visible or minimized), drag-to-arrange cards in any number of rows and columns, network / disk / GPU shared memory / GPU limit reason / battery cards, min/max for power and temperature, Lenovo LOQ support, NVIDIA GPU left asleep when idle.
