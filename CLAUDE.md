# HWIDGET – notes for working on this repo

Always-on-top hardware monitor widget for Windows laptops. Owner: HadiD90 (GitHub `hadid90`). License GPL-3.0-or-later.
Main machines: ASUS ROG Zephyrus G14 (`ZEPHYRUS`, NVIDIA RTX 4060, G-Helper) and Lenovo LOQ (work laptop). Check `$env:COMPUTERNAME` before acting on a machine.

## Build rules (don't break these)
- Single source file `src/HWWidget.cs`, compiled by the **.NET Framework 4 csc.exe** that ships with Windows (`build.ps1`). That compiler is **C# 5**: no string interpolation (`$""`), no `?.`, no `nameof`, no expression-bodied members, no `out var`, no auto-property initializers.
- Keep the source **ASCII only**: write non-ASCII characters as `\uXXXX` escapes (csc reads BOM-less files in the ANSI code page, so `°` would become `Â°`).
- References: System.Windows.Forms, System.Drawing, System.Management, System.Core (MemoryMappedFiles) only. No NuGet.
- Version: `App.Version` + `AssemblyVersion`/`AssemblyFileVersion` at the top of the source. The installer and `package.ps1` read the version from the built exe. Update `CHANGELOG.md` too.
- Quick syntax check on Linux: `mcs -langversion:5 -target:winexe -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Management.dll src/HWWidget.cs` (mono-mcs). The real build is csc on Windows.

## Architecture (one file, in this order)
- Interop: `Nvml` (nvml.dll), `DevPower` (cfgmgr32: device present? D-state?), `Dxgi` (NVIDIA adapter LUID + VRAM size), `Native`, `Vendor` (ASUS/Lenovo/admin), `Atk` (ASUS ATKACPI DSTS: CPU fan 0x00110013, GPU fan 0x00110014, CPU temp 0x00120094), `Lnv` (Lenovo `LENOVO_OTHER_METHOD.GetFeatureValue`, needs admin).
- `Metric`: one card. `H`/`H2` = last 100 samples; **NaN = no reading** (chart gap). `Set` = real reading, `State` = dim status word (Off, Sleeping), `None` = dim dash with a reason (`Why`) shown in the tooltip.
- `W` (the form): layout grid = `List<List<string>>` rows of card keys. Everything is sized from the text size `ts` (`U = dpiS * ts`), never from the window size. `DoLayout` picks level 2 (graphs), 1 (values + min/max) or 0 (values only) from the available height; `ComputeMins` sets the window minimum so text never clips.
- GPU state machine (`UpdateGpuState`): None / Off (device not present or disabled: Eco mode) / Sleeping (D3) / Unused (D0, no other process on the adapter, found via "GPU Engine" counter instance names with the LUID) / Active. **NVML is only initialized and polled in Active**, otherwise polling would keep the dGPU awake (~20 W). LUID and memory counters are re-fetched when the GPU reappears (it gets a new LUID).
- Colors: `scheme` 0 accent / 1 multicolor / 2 heat; per-card `HasCustom` color or `HeatOn`. Heat = hue 190 (cyan) to 350 (red) between per-metric `HeatCool`/`HeatHot`.
- Config `hwwidget.cfg` (next to the exe), key=value: x, y, w, h, opacity, multi, scheme, text, layout (`a,b|c,d`), known (keys the layout already knew about, so new cards get appended), colors (`key:#RRGGBB` or `key:heat`), full / slim (`w,h` last size in each double-click mode; `ToggleSlim`). Double-click is detected by hand in `OnDown` (time + distance + window not moved), because the first click enters the window-drag loop. Older formats are still read in `LoadCfg`.
- Fallback sensors (`Ext`, near the end): LibreHardwareMonitor / OpenHardwareMonitor WMI (`Sensor` class) or HWiNFO shared memory `Global\HWiNFO_SENS_SM2`, normalised to `ExtR {Dev cpu/gpu/other, Kind temp/fan/power/load/clock, Label, V}`; picked by label keywords (`Ext.CpuTemp` etc.). `W.Fb(metric, builtIn, ext)` uses the built-in value first; `Metric.Src` names the tool for the tooltip. GPU fallback only when there is no NVIDIA GPU (`ExtGpu`).
- Diagnostics (`Log`): `hwwidget-debug.log` next to the exe, on with `--debug` or cfg `debug=1` (menu Diagnostics), 4 MB rotate. `SaveReport` = env + source status + card values + cfg + last 400 log lines. `--report[=file]` skips the single-instance mutex, never saves the cfg, writes the report after 5 s and exits. Use it to test a build while another copy is running.
- Single instance: mutex `HWWidget_SingleInstance`; a second launch posts message 0x8001 to the window titled `HW Widget` (keep that window title). On Lenovo the app relaunches itself elevated (`--noelevate` prevents loops); startup then uses a scheduled task `HWWidget` instead of the Run key.

## Testing tips
- After building, replace a running copy: stop `HWWidget`, copy the exe, start it **through `explorer.exe`** (processes started from automation can inherit a hidden window state).
- To look at the widget when the screen is locked, capture it with `PrintWindow` (flag 2) on `FindWindow(null, "HW Widget")`, and resize with `SetWindowPos` to test the layout levels.
- An elevated copy (Lenovo, or installed from an elevated prompt) can only be closed from an elevated process.
- Desktop Commander's read_file/edit_block decode files in the ANSI code page (Arabic here): non-ASCII in .md shows garbled but the file is fine. Edit docs with UTF-8-aware tools.

## Release
`package.ps1` → `dist\HWIDGET-<ver>.zip` (exe, icon, install/uninstall .cmd/.ps1, README.txt, LICENSE.txt). `.github/workflows/release.yml` builds on windows-latest on every push; a push to main whose `App.Version` has no release yet publishes release `v<ver>` (tag created by the workflow, notes from CHANGELOG, zip attached). So releasing = bump the version + push to main. Pushing a tag `v<ver>` also works. Never commit exe/zip/cfg (see .gitignore).
