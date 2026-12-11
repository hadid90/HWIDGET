HWIDGET - small always-on-top hardware monitor for Windows 10/11
================================================================
https://github.com/hadid90/HWIDGET  -  free software under the GNU GPL v3

Shows CPU / GPU load, power, temperatures, clocks, fans, RAM / VRAM, network, disk and battery.
- GPU readings need an NVIDIA GPU (uses the NVIDIA driver).
- CPU temperature and fan speeds work on ASUS and Lenovo laptops.
- On other PCs (and for AMD/Intel GPUs), run LibreHardwareMonitor as administrator,
  or HWiNFO with Settings > Shared Memory Support on, and HWIDGET fills in the
  missing readings from it. (HWiNFO free turns shared memory off after 12 hours.)

INSTALL
  1. Extract the zip anywhere.
  2. Double-click install.cmd. No admin rights needed; it installs to
     %LOCALAPPDATA%\HWWidget and adds a Start menu shortcut.
  3. If Windows SmartScreen says "Windows protected your PC", click
     More info > Run anyway (the app isn't code-signed).

USE
  - Drag the widget to move it, drag its edges to resize.
  - Ctrl + scroll changes the text size; Ctrl + Shift + scroll zooms everything.
  - When the widget gets too small for graphs, they hide and only the values stay.
  - Hover a card to see what it means (and why a value shows Off, Sleeping or a dash).
  - Chart colors > Heat colors each chart by its value: cyan when low, through blue,
    violet and magenta, to red when high (for example CPU temp is cyan at 50C, red at 90C).
    Hover a card to see where its colors start and end.
  - Right-click a card to give it its own color, or Heat for that card only.
  - Right-click the widget or the tray icon for everything else: edit cards, text size,
    fit size, opacity, chart colors, Start with Windows, reset min/max, exit.
  - Edit cards: drop a card on another card to swap them, on its left/right side for
    a new column, on its top/bottom edge for a new row, or on the tray to hide it.

GPU STATES
  Off       the NVIDIA GPU is switched off (Eco / iGPU-only mode) or disabled
  Sleeping  nothing needs the GPU, Windows powered it down (about 0 W)
  0%        awake but unused; detailed readings pause so it can go back to sleep
  -         no reading right now (hover the card for the reason)

PROBLEMS
  Right-click the widget > Diagnostics > Save diagnostics report (to Desktop),
  and send that file. For problems that come and go, turn on Diagnostics >
  Debug logging first, wait until it happens, then save the report.

UNINSTALL
  Settings > Apps > Installed apps > HWIDGET > Uninstall
  or run uninstall.cmd (from this folder or the install folder).

SOURCE
  The full C# source is on GitHub: https://github.com/hadid90/HWIDGET
  Right-click the widget > About HWIDGET for the version and license.
