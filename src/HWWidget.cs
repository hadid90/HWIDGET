// HWIDGET - lightweight always-on-top hardware monitor for Windows.
// Copyright (C) 2026 HadiD90 - https://github.com/hadid90/HWIDGET
// SPDX-License-Identifier: GPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version. It is distributed WITHOUT ANY WARRANTY.
// Sensors: CPU/RAM/disk/network (Windows), GPU (NVIDIA NVML, queried only while an app uses the GPU),
// CPU temp + fans (ASUS ATK ACPI or Lenovo GameZone WMI). Fallback for anything missing:
// LibreHardwareMonitor / OpenHardwareMonitor (WMI) or HWiNFO (shared memory), if one of them is running.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32;
using System.Reflection;

[assembly: AssemblyTitle("HWIDGET")]
[assembly: AssemblyProduct("HWIDGET")]
[assembly: AssemblyDescription("Lightweight always-on-top hardware monitor")]
[assembly: AssemblyCompany("HadiD90")]
[assembly: AssemblyCopyright("Copyright (C) 2026 HadiD90. GPL-3.0-or-later.")]
[assembly: AssemblyVersion("7.4.0.0")]
[assembly: AssemblyFileVersion("7.4.0.0")]

static class App {
  public const string Name = "HWIDGET", Version = "7.4", Author = "HadiD90";
  public const string Repo = "https://github.com/hadid90/HWIDGET";
}

static class Nvml {
  const string D = "nvml.dll";
  [StructLayout(LayoutKind.Sequential)] public struct Util { public uint gpu; public uint mem; }
  [StructLayout(LayoutKind.Sequential)] public struct Mem { public ulong total; public ulong free; public ulong used; }
  [DllImport(D)] public static extern int nvmlInit_v2();
  [DllImport(D)] public static extern int nvmlShutdown();
  [DllImport(D)] public static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
  [DllImport(D)] public static extern int nvmlDeviceGetUtilizationRates(IntPtr d, out Util u);
  [DllImport(D)] public static extern int nvmlDeviceGetMemoryInfo(IntPtr d, out Mem m);
  [DllImport(D)] public static extern int nvmlDeviceGetPowerUsage(IntPtr d, out uint mw);
  [DllImport(D)] public static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr d, out uint mw);
  [DllImport(D)] public static extern int nvmlDeviceGetTemperature(IntPtr d, int sensor, out uint t);
  [DllImport(D)] public static extern int nvmlDeviceGetClockInfo(IntPtr d, int type, out uint mhz);
  [DllImport(D)] public static extern int nvmlDeviceGetMaxClockInfo(IntPtr d, int type, out uint mhz);
  [DllImport(D)] public static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr d, out ulong reasons);
}

// Device presence and power state (D0 = on, D3 = asleep), read from Windows without waking the device.
static class DevPower {
  [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid fmtid; public uint pid; }
  [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint dev, string id, uint flags);
  [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint dev, uint flags);
  [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_PropertyW(uint dev, ref DEVPROPKEY key, out uint type, byte[] buf, ref uint size, uint flags);
  public const int Gone = -2, Unknown = -1;
  // Gone = not present (Eco mode), disabled or not working; Unknown = present, power state not reported; 0..3 = D-state
  public static int State(string instanceId) {
    try {
      uint dev; if (CM_Locate_DevNodeW(out dev, instanceId, 0) != 0) return Gone;
      uint st, prob; if (CM_Get_DevNode_Status(out st, out prob, dev, 0) == 0 && (st & 0x400) != 0) return Gone; // DN_HAS_PROBLEM (disabled = 22)
      var k = new DEVPROPKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 32 }; // DEVPKEY_Device_PowerData
      uint type, size = 64; var buf = new byte[64];
      if (CM_Get_DevNode_PropertyW(dev, ref k, out type, buf, ref size, 0) != 0) return Unknown;
      int d = BitConverter.ToInt32(buf, 4) - 1; // PD_MostRecentPowerState: 1 = D0 ... 4 = D3
      return d >= 0 && d <= 3 ? d : Unknown;
    } catch { return Unknown; }
  }
  // NVIDIA display adapters Windows knows about, present or not (Eco mode removes the device but keeps its registry entry).
  public static List<string> NvidiaIds() {
    var ids = new List<string>();
    try {
      using (var pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI")) {
        if (pci == null) return ids;
        foreach (var dn in pci.GetSubKeyNames()) {
          if (!dn.StartsWith("VEN_10DE", StringComparison.OrdinalIgnoreCase)) continue;
          using (var d = pci.OpenSubKey(dn)) {
            if (d == null) continue;
            foreach (var inst in d.GetSubKeyNames()) {
              try {
                using (var i = d.OpenSubKey(inst)) {
                  var cg = i == null ? null : i.GetValue("ClassGUID") as string;
                  if (cg != null && cg.Equals("{4d36e968-e325-11ce-bfc1-08002be10318}", StringComparison.OrdinalIgnoreCase)) ids.Add(@"PCI\" + dn + @"\" + inst);
                }
              } catch { }
            }
          }
        }
      }
    } catch { }
    return ids;
  }
}

// Finds the NVIDIA adapter's LUID (to pick the right "GPU Adapter Memory" counter) and its VRAM size through DXGI.
static class Dxgi {
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  public struct DESC1 { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description; public uint VendorId, DeviceId, SubSysId, Revision; public UIntPtr DedVid, DedSys, Shared; public uint LuidLow; public int LuidHigh; public uint Flags; }
  [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  public interface IAdapter1 { void a(); void b(); void c(); void d(); void e(); void f(); void g(); [PreserveSig] int GetDesc1(out DESC1 d); }
  [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  public interface IFactory1 { void a(); void b(); void c(); void d(); void e(); void f(); void g(); void h(); void i(); [PreserveSig] int EnumAdapters1(uint i, out IAdapter1 ad); }
  [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IFactory1 f);
  public static string NvidiaLuid(out float vramGB) {
    vramGB = 0;
    try {
      var g = typeof(IFactory1).GUID; IFactory1 f; if (CreateDXGIFactory1(ref g, out f) != 0) return null;
      string res = null;
      for (uint i = 0; i < 8; i++) {
        IAdapter1 a; if (f.EnumAdapters1(i, out a) != 0) break;
        DESC1 d; int hr = a.GetDesc1(out d); Marshal.ReleaseComObject(a);
        if (hr == 0 && d.VendorId == 0x10DE) { vramGB = (float)(d.DedVid.ToUInt64() / 1073741824.0); res = string.Format("luid_0x{0:x8}_0x{1:x8}", d.LuidHigh, d.LuidLow); break; }
      }
      Marshal.ReleaseComObject(f);
      return res;
    } catch { return null; }
  }
}

static class Native {
  [StructLayout(LayoutKind.Sequential)] public class MS { public uint dwLength = 64; public uint dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
  [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx([In, Out] MS m);
  [DllImport("user32.dll")] public static extern bool ReleaseCapture();
  [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string w);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint msg, uint action, IntPtr p);
  [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int s);
  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr CreateFile(string n, uint a, uint s, IntPtr sa, uint c, uint f, IntPtr t);
  [DllImport("kernel32.dll", SetLastError = true)] public static extern bool DeviceIoControl(IntPtr h, uint code, byte[] i, uint il, byte[] o, uint ol, ref uint r, IntPtr ov);
  [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
}

static class Vendor {
  public static bool Asus, Lenovo, Admin;
  public static void Detect() {
    try {
      using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS")) {
        string m = ((k == null ? null : k.GetValue("SystemManufacturer") as string) ?? "").ToUpperInvariant();
        Asus = m.Contains("ASUS"); Lenovo = m.Contains("LENOVO");
      }
    } catch { }
    Admin = IsAdmin();
  }
  public static bool IsAdmin() { try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch { return false; } }
}

// ASUS ATK ACPI read-only status query (same interface G-Helper uses).
static class Atk {
  static IntPtr h = IntPtr.Zero; static bool tried; static int err;
  public static string Status() { return !tried ? "not tried" : h != IntPtr.Zero ? "open" : "not available (error " + err + ")"; }
  public static int Raw(uint id) {
    if (!tried) { tried = true; h = Native.CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero); if (h == new IntPtr(-1)) { err = Marshal.GetLastWin32Error(); h = IntPtr.Zero; } Log.W("ASUS ATKACPI: " + Status()); }
    if (h == IntPtr.Zero) return int.MinValue;
    byte[] a = new byte[16]; BitConverter.GetBytes(0x53545344u).CopyTo(a, 0); BitConverter.GetBytes(8u).CopyTo(a, 4); BitConverter.GetBytes(id).CopyTo(a, 8);
    byte[] o = new byte[16]; uint r = 0;
    if (!Native.DeviceIoControl(h, 0x0022240C, a, 16, o, 16, ref r, IntPtr.Zero)) return int.MinValue;
    return BitConverter.ToInt32(o, 0) - 65536;
  }
  public static int Fan(uint id) {
    int v = Raw(id); if (v == int.MinValue) return -1;
    if (v < 0) { v += 65536; if (v <= 0 || v > 100) return -1; }
    return v * 100;
  }
  public static int Temp(uint id) { int v = Raw(id); return (v > 0 && v < 125) ? v : -1; }
  public static void Close() { if (h != IntPtr.Zero) Native.CloseHandle(h); h = IntPtr.Zero; }
}

// Lenovo GameZone WMI (same interface Legion Toolkit / Vantage use). Needs admin.
static class Lnv {
  public const uint CpuFan = 0x04030001, GpuFan = 0x04030002, CpuTemp = 0x05040000, GpuTemp = 0x05050000;
  static ManagementObject om; static bool tried, logged; static ManagementBaseObject inp;
  public static string Status() { return !tried ? "not tried" : om != null ? "found" : "not found"; }
  public static int Get(uint id) {
    try {
      if (!tried) {
        tried = true;
        using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_OTHER_METHOD")) foreach (ManagementObject o in s.Get()) { om = o; break; }
        if (om != null) inp = om.GetMethodParameters("GetFeatureValue");
        Log.W("Lenovo LENOVO_OTHER_METHOD: " + Status());
      }
      if (om == null) return -1;
      inp["IDs"] = id;
      var outp = om.InvokeMethod("GetFeatureValue", inp, null);
      return Convert.ToInt32(outp["value"]);
    } catch (Exception e) { if (!logged) { logged = true; Log.Ex("Lenovo GetFeatureValue", e); } return -1; }
  }
}

class Theme { public bool Light; public Color Bg, Card, Border, Label, Value, Grid, Accent; }

class Metric {
  public string Key, Name, Short, Long, Desc, Wide, Typ;     // Wide: widest short value (sets the minimum card width); Typ: typical full value
  public string Val = "\u2014", VShort, Sub = "", SubShort = "", Why = "", Src = ""; // Src: fallback tool the reading came from
  public Color Col, Custom; public bool HasCustom, HeatOn;     // HeatOn: this card uses heat colors whatever the chart scheme
  public float HeatCool, HeatHot; public string HeatNote = ""; // chart value where the color is fully cyan / fully red
  public float[] H = Blank(100), H2;                          // NaN = no reading (gap in the chart)
  public bool MM, Range, Dim = true, Auto;                    // MM: has a second line; Range: second line is min / max
  public float Min = float.NaN, Max = float.NaN, Last, Floor = 1; public DateTime LastOk;
  public static float[] Blank(int n) { var a = new float[n]; for (int i = 0; i < n; i++) a[i] = float.NaN; return a; }
  public void Push(float v) { if (!float.IsNaN(v)) v = Math.Max(0f, Math.Min(100f, v)); Array.Copy(H, 1, H, 0, H.Length - 1); H[H.Length - 1] = v; }
  public void PushRaw(float v, float v2) {
    if (v < 0) v = 0; Array.Copy(H, 1, H, 0, H.Length - 1); H[H.Length - 1] = v;
    if (H2 != null) { if (v2 < 0) v2 = 0; Array.Copy(H2, 1, H2, 0, H2.Length - 1); H2[H2.Length - 1] = v2; }
  }
  public void Track(float v) { if (float.IsNaN(Min) || v < Min) Min = v; if (float.IsNaN(Max) || v > Max) Max = v; }
  public void Reset() { Min = float.NaN; Max = float.NaN; if (Range) { Sub = ""; SubShort = ""; } }
  public void Set(string v, string vs) { Val = v; VShort = vs; Dim = false; Why = ""; }    // a real reading
  public void State(string word, string why) { Val = word; VShort = null; Dim = true; Why = why; } // a status word (Off, Sleeping)
  public void None(string why) { Val = "\u2014"; VShort = null; Dim = true; Why = why ?? ""; }   // no reading
}

class MenuColors : ProfessionalColorTable {
  Theme t; public MenuColors(Theme t) { this.t = t; UseSystemColors = false; }
  public override Color ToolStripDropDownBackground { get { return t.Card; } }
  public override Color ImageMarginGradientBegin { get { return t.Card; } }
  public override Color ImageMarginGradientMiddle { get { return t.Card; } }
  public override Color ImageMarginGradientEnd { get { return t.Card; } }
  public override Color MenuBorder { get { return t.Border; } }
  public override Color MenuItemBorder { get { return Color.FromArgb(70, t.Accent); } }
  public override Color MenuItemSelected { get { return Color.FromArgb(45, t.Accent); } }
  public override Color SeparatorDark { get { return t.Border; } }
  public override Color SeparatorLight { get { return t.Card; } }
  public override Color CheckBackground { get { return Color.FromArgb(0, t.Accent); } }
  public override Color CheckSelectedBackground { get { return Color.FromArgb(0, t.Accent); } }
  public override Color CheckPressedBackground { get { return Color.FromArgb(0, t.Accent); } }
}

class MenuR : ToolStripProfessionalRenderer {
  Theme t; public MenuR(Theme t) : base(new MenuColors(t)) { this.t = t; RoundedEdges = false; }
  protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = t.Value; base.OnRenderArrow(e); }
  protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = e.Item.Enabled ? t.Value : t.Label; base.OnRenderItemText(e); }
  protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
    var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; var r = e.ImageRectangle;
    using (var p = new Pen(t.Accent, Math.Max(1.6f, r.Height / 9f))) {
      p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
      g.DrawLines(p, new PointF[] { new PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f), new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f), new PointF(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.30f) });
    }
  }
}

class W : Form {
  // ---- metrics & layout: a list of rows, each row any number of cards (cards share the row width) ----
  Dictionary<string, Metric> MK = new Dictionary<string, Metric>();
  List<List<string>> Grid = new List<List<string>>();
  static readonly string[] DefaultOrder = { "cpu", "cpupwr", "gpu", "gpupwr", "ram", "vram", "cputemp", "gputemp", "cpuclk", "gpuclk", "cpufan", "gpufan", "net", "disk", "gpushared", "gpulim", "battery" };
  static readonly string[] V5Keys = { "cpu", "cpupwr", "gpu", "gpupwr", "ram", "vram", "cputemp", "gputemp", "cpuclk", "gpuclk", "cpufan", "gpufan", "disk" };
  static readonly CultureInfo CI = CultureInfo.InvariantCulture;
  const string DASH = "\u2014", DEG = "\u00B0";

  Theme th; Timer T; PerformanceCounter cpu, dRead, dWrite, cpuPkg, cpuFreq, cpuPerf, gShared, gDed;
  List<PerformanceCounter[]> netC = new List<PerformanceCounter[]>(); DateTime netScan = DateTime.MinValue;
  int selfPid = Process.GetCurrentProcess().Id, tick = 0;
  ManagementObjectSearcher batQ; float totalRamGB = 16;
  float fanMax = 6500f, cpuPMax = 65f, cpuClkMax = 5200f, gpuClkMax = 3000f, dpiS = 1f;
  int scheme = 0; bool themeDirty = false;      // chart colors: 0 Windows accent, 1 multicolor, 2 heat

  // ---- NVIDIA GPU: its state comes from Windows (never wakes it); the driver is queried only while an app uses the GPU ----
  enum Gs { None, Off, Sleeping, Unused, Active }
  Gs gs = Gs.None; List<string> nvIds;
  DateTime nvScan = DateTime.MinValue, attachT = DateTime.MinValue, nvRetry = DateTime.MinValue, nvLimT = DateTime.MinValue;
  string nvLuid; float vramTot, pLim; IntPtr dev; bool nvOk, nvMissing;

  // ---- text size & layout (everything is sized from the text size, not from the window size) ----
  float ts = 1f; bool fitOnStart;                 // ts: 1 = 11 px label text at 100% Windows scaling
  const float P = 6, GAP = 5, CPX = 8, CPT = 4, CPB = 5, GG = 3, MINGRAPH = 14;
  Font fL, fV, fS; float fontU = -1, hH, sH, ascL, ascV; Graphics mg; Bitmap mgBmp;
  static readonly StringFormat sfEll = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
  int level = 2;                                  // 2 = graphs, 1 = values + min/max, 0 = values only
  int shapeLevel = 2; float shapeG = 24, shapeCW = 110;
  class Hit { public string Key; public RectangleF R; public int Row, Idx; public bool ShortName, ShortVal; }
  List<Hit> hits = new List<Hit>(); List<RectangleF> rowRects = new List<RectangleF>();
  float U { get { return dpiS * ts; } }

  string cfg; ContextMenuStrip cm; ToolStripMenuItem miTop, miRun, miOp, miAcc, miMulti, miHeat, miRunOff, miRunShow, miRunMin, miCards, miEdit, miText, miColor, miResetColors;
  NotifyIcon ni; ContextMenuStrip tm; bool allowShow = true, hover = false, exiting = false; IntPtr hIco = IntPtr.Zero;
  ToolTip tip; Timer tipT; string tipKey, tipText = ""; Font fT, fTB; float tipU = -1;
  string toast; Timer toastT; int wheelAcc;
  public static bool StartMin;
  const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
  const string TaskName = "HWWidget";

  // ---- edit mode state ----
  bool edit; float editBarH, hintH;
  string dragKey, dropSwap; bool dragFromTray, dragging; Point dragStart, dragPt;
  int dropRow = -1, dropIdx = -1; bool dropNewRow, dropRemove;
  List<KeyValuePair<string, RectangleF>> chips = new List<KeyValuePair<string, RectangleF>>(); RectangleF doneRect;
  const string EditHint = "Drag a card onto another card to swap them \u00B7 onto its left/right side for a new column \u00B7 onto its top/bottom edge for a new row \u00B7 onto this tray (or \u00D7) to hide it";

  static readonly Color[] Pal = { Color.FromArgb(76, 194, 255), Color.FromArgb(40, 200, 180), Color.FromArgb(108, 224, 128), Color.FromArgb(190, 230, 90),
    Color.FromArgb(255, 210, 70), Color.FromArgb(255, 160, 70), Color.FromArgb(255, 99, 99), Color.FromArgb(255, 110, 170),
    Color.FromArgb(230, 120, 240), Color.FromArgb(170, 140, 255), Color.FromArgb(110, 130, 255), Color.FromArgb(170, 170, 170) };
  static readonly string[] PalN = { "Blue", "Teal", "Green", "Lime", "Yellow", "Orange", "Red", "Pink", "Magenta", "Purple", "Indigo", "Gray" };

  int MaxPerRow { get { int m = 1; foreach (var r in Grid) m = Math.Max(m, r.Count); return m; } }

  void Heat(string key, float cool, float hot, string note) { var m = MK[key]; m.HeatCool = cool; m.HeatHot = hot; m.HeatNote = note; }
  void AddM(string key, string name, string sh, string lng, Color c, bool mm, string wide, string typ, string desc) {
    MK[key] = new Metric { Key = key, Name = name, Short = sh, Long = lng, Col = c, MM = mm, Wide = wide, Typ = typ, Desc = desc };
  }

  public W() {
    cfg = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "hwwidget.cfg");
    Log.Init(Path.GetDirectoryName(cfg));
    FormBorderStyle = FormBorderStyle.None; TopMost = true; ShowInTaskbar = false; DoubleBuffered = true; ResizeRedraw = true; KeyPreview = true;
    StartPosition = FormStartPosition.Manual; Text = "HW Widget"; AutoScaleMode = AutoScaleMode.None;
    using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpiS = g.DpiX / 96f;
    mgBmp = new Bitmap(1, 1); mg = Graphics.FromImage(mgBmp); mg.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    if (Vendor.Lenovo) fanMax = 5000f;
    AddM("cpu", "CPU", "CPU", "CPU load", Color.FromArgb(76, 194, 255), false, "100%", "100%", "How busy the processor is, all cores averaged (the same number Task Manager shows).");
    AddM("cpupwr", "CPU POWER", "CPU", "CPU power", Color.FromArgb(255, 170, 90), true, "99.9 W", "45.5 W", "Power the CPU package is drawing, from Windows' energy meter.");
    AddM("gpu", "GPU", "GPU", "GPU load", Color.FromArgb(108, 224, 128), false, "Sleeping", "Sleeping", "How busy the NVIDIA GPU is.");
    AddM("gpupwr", "GPU POWER", "GPU", "GPU power", Color.FromArgb(255, 128, 112), true, "188 W", "88 / 140 W", "Power the GPU is drawing, out of its current power limit.");
    AddM("ram", "RAM", "RAM", "RAM", Color.FromArgb(190, 150, 255), false, "88.8 GB", "18.8 / 32 GB", "System memory in use / installed.");
    AddM("vram", "VRAM", "VRAM", "VRAM", Color.FromArgb(70, 214, 196), false, "88.8 GB", "7.9 / 8 GB", "Dedicated GPU memory in use / total. A model has to fit in here to run at full speed.");
    AddM("cputemp", "CPU TEMP", "CPU", "CPU temp", Color.FromArgb(255, 150, 90), true, "100" + DEG + "C", "100" + DEG + "C", "CPU temperature from the laptop's embedded controller.");
    AddM("gputemp", "GPU TEMP", "GPU", "GPU temp", Color.FromArgb(255, 110, 150), true, "100" + DEG + "C", "100" + DEG + "C", "GPU temperature from the NVIDIA driver.");
    AddM("cpuclk", "CPU CLOCK", "CPU", "CPU clock", Color.FromArgb(100, 210, 255), false, "8.88 GHz", "8.88 GHz", "Effective CPU clock right now.");
    AddM("gpuclk", "GPU CLOCK", "GPU", "GPU clock", Color.FromArgb(150, 235, 110), false, "8.88 GHz", "8.88 GHz", "GPU core clock right now.");
    AddM("cpufan", "CPU FAN", "CPU", "CPU fan", Color.FromArgb(130, 170, 255), false, "8,888 RPM", "8,888 RPM", "CPU fan speed.");
    AddM("gpufan", "GPU FAN", "GPU", "GPU fan", Color.FromArgb(170, 230, 120), false, "8,888 RPM", "8,888 RPM", "GPU fan speed.");
    AddM("net", "NET", "NET", "Network", Color.FromArgb(90, 200, 250), false, "\u219388.8M \u219188.8M", "\u2193 8.8 MB/s   \u2191 888 KB/s", "Network traffic on all adapters. Solid line = download, dashed = upload. The chart scales to the recent peak.");
    AddM("disk", "DISK", "DISK", "Disk read / write", Color.FromArgb(255, 196, 80), false, "R 88.8M W 88.8M", "R 88.8 MB/s   W 8.8 MB/s", "Disk throughput on all drives. Solid line = read, dashed = write. The chart scales to the recent peak.");
    AddM("gpushared", "GPU SHARED", "SHARED", "GPU shared memory", Color.FromArgb(240, 140, 220), false, "88.8 GB", "88.8 GB", "System RAM the GPU is borrowing. If this climbs while a model runs, the model didn't fit in VRAM and runs slower.");
    AddM("gpulim", "GPU LIMIT", "LIMIT", "GPU limit reason", Color.FromArgb(255, 120, 80), false, "Thermal", "Thermal limit", "What is holding the GPU clock back: Power limit, Thermal limit, Power brake, HW slowdown, or Not limited.");
    AddM("battery", "BATTERY", "BAT", "Battery", Color.FromArgb(120, 220, 120), true, "100%", "100%", "Battery charge, and how fast it is charging or draining.");
    foreach (var k in new[] { "net", "disk" }) { MK[k].Auto = true; MK[k].H2 = Metric.Blank(100); MK[k].Floor = 1024 * 1024; }
    foreach (var k in new[] { "cpupwr", "gpupwr", "cputemp", "gputemp" }) MK[k].Range = true;
    // heat colors: chart value that is fully cyan, and fully red (battery is reversed: low charge is hot)
    Heat("cpu", 10, 90, "cyan below 10%, red above 90%");
    Heat("gpu", 10, 90, "cyan below 10%, red above 90%");
    Heat("cpupwr", 15, 85, "red near the highest power seen");
    Heat("gpupwr", 10, 85, "red near the GPU's power limit");
    Heat("ram", 40, 90, "cyan below 40% used, red above 90%");
    Heat("vram", 30, 95, "cyan below 30% used, red when nearly full");
    Heat("cputemp", 50, 90, "cyan at 50" + DEG + "C and below, red at 90" + DEG + "C and above");
    Heat("gputemp", 45, 85, "cyan at 45" + DEG + "C and below, red at 85" + DEG + "C and above");
    Heat("cpuclk", 30, 95, "red near the highest clock seen");
    Heat("gpuclk", 20, 95, "red near the GPU's maximum clock");
    Heat("cpufan", 15, 90, "red near the fastest speed seen");
    Heat("gpufan", 15, 90, "red near the fastest speed seen");
    Heat("net", 128 * 1024, 50 * 1048576, "cyan when quiet, red at 50 MB/s and above");
    Heat("disk", 1048576, 500 * 1048576, "cyan when quiet, red at 500 MB/s and above");
    Heat("gpushared", 2, 40, "red when the GPU borrows a lot of system RAM");
    Heat("gpulim", 0, 100, "red while the GPU is being held back");
    Heat("battery", 60, 15, "cyan above 60%, red at 15% and below");

    Opacity = 0.95; int lx = int.MinValue, ly = 0, cw = 0, ch = 0;
    LoadCfg(ref lx, ref ly, ref cw, ref ch);
    Clean(); EnsureFonts(); ComputeMins();
    LoadTheme();
    if (fitOnStart || cw <= 0 || ch <= 0) { // first run of v7: readable text with small graphs
      var fs = FitSize(2);
      if (lx != int.MinValue && cw > 0) { var s0 = Screen.FromPoint(new Point(lx, ly)).WorkingArea; if (lx + cw / 2 > s0.Left + s0.Width / 2) lx = lx + cw - fs.Width; }
      ClientSize = fs;
    } else ClientSize = new Size(Math.Max(cw, MinimumSize.Width), Math.Max(ch, MinimumSize.Height));
    var wa = Screen.PrimaryScreen.WorkingArea;
    Location = lx == int.MinValue ? new Point(wa.Right - Width - 16, wa.Top + 16) : new Point(lx, ly);
    bool vis = false; foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(Bounds)) vis = true;
    if (!vis) Location = new Point(wa.Right - Width - 16, wa.Top + 16);
    var sa = Screen.FromRectangle(Bounds).WorkingArea;
    if (Height > sa.Height) ClientSize = new Size(ClientSize.Width, Math.Max(MinimumSize.Height, sa.Height - 32));
    Location = new Point(Math.Max(sa.Left, Math.Min(Left, sa.Right - Width)), Math.Max(sa.Top, Math.Min(Top, sa.Bottom - Height)));

    try { cpu = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total"); cpu.NextValue(); }
    catch { try { cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpu.NextValue(); } catch { cpu = null; } }
    try { dRead = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total"); dWrite = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total"); dRead.NextValue(); dWrite.NextValue(); } catch { dRead = null; dWrite = null; }
    try { var ms0 = new Native.MS(); if (Native.GlobalMemoryStatusEx(ms0)) totalRamGB = ms0.ullTotalPhys / 1073741824f; } catch { }
    try { batQ = new ManagementObjectSearcher(@"root\WMI", "SELECT ChargeRate, DischargeRate, RemainingCapacity, PowerOnline, Charging FROM BatteryStatus"); } catch { batQ = null; }
    try { cpuFreq = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total"); cpuPerf = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total"); cpuFreq.NextValue(); cpuPerf.NextValue(); } catch { cpuFreq = null; cpuPerf = null; }
    try { // CPU package power from Windows' energy meter (AMD/Intel RAPL)
      var cat = new PerformanceCounterCategory("Energy Meter");
      foreach (var inst in cat.GetInstanceNames()) if (inst.ToLowerInvariant().Contains("pkg")) { cpuPkg = new PerformanceCounter("Energy Meter", "Power", inst); cpuPkg.NextValue(); break; }
    } catch { cpuPkg = null; }
    nvIds = DevPower.NvidiaIds(); nvScan = DateTime.Now;
    if (nvIds.Count == 0) try { using (var s = new ManagementObjectSearcher("SELECT PNPDeviceID FROM Win32_VideoController WHERE Name LIKE '%NVIDIA%'")) foreach (ManagementObject o in s.Get()) { var id = o["PNPDeviceID"] as string; if (id != null) nvIds.Add(id); } } catch { }

    allowShow = !StartMin;
    if (Log.On) LogStart();
    BuildMenu(); BuildTray(); BuildTip();
    MouseDown += OnDown;
    MouseMove += OnMove;
    MouseUp += OnUp;
    MouseLeave += (s, e) => { if (ClientRectangle.Contains(PointToClient(Cursor.Position))) return; hover = false; HideTip(); Invalidate(); };
    ResizeEnd += (s, e) => { if (edit) UpdateEditBar(); Save(); };
    FormClosing += (s, e) => { Save(); if (!exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideWidget(); } };
    T = new Timer { Interval = 1000 };
    T.Tick += (s, e) => {
      if (themeDirty) { themeDirty = false; LoadTheme(); ApplyDwm(); }
      Sample(); UpdateTray();
      if (!ClientRectangle.Contains(PointToClient(Cursor.Position))) { if (hover) hover = false; if (tipKey != null) HideTip(); }
      if (Visible) Invalidate();
    };
    T.Start();
    Sample();
    if (ReportPath != null) { var rt = new Timer { Interval = 5000 }; rt.Tick += (s, e) => { rt.Stop(); SaveReport(); ExitApp(); }; rt.Start(); }
  }

  void LogStart() {
    Log.W("==== start ====\r\n" + Log.Env());
    Log.W("counters: cpu " + (cpu != null) + ", disk " + (dRead != null) + ", cpu clock " + (cpuFreq != null) + ", cpu power (Energy Meter) " + (cpuPkg != null) + ", battery WMI " + (batQ != null));
    Log.W("NVIDIA devices in registry: " + (nvIds.Count == 0 ? "none" : string.Join(", ", nvIds.ToArray())));
  }
  public static bool debugArg; public static string ReportPath; // --report[=file]: write a diagnostics report and exit
  void SetDebug(bool on) {
    if (on == Log.On) return;
    if (!on) Log.W("debug logging turned off");
    Log.On = on; Save();
    if (on) { LogStart(); Atk.Raw(0); Lnv.Get(0); Toast("Debug log on"); } else Toast("Debug log off");
  }
  // one text file with everything needed to fix a problem on a PC we can't test on
  void SaveReport() {
    try {
      var sb = new StringBuilder("HWIDGET diagnostics report, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CI) + "\r\n\r\n");
      sb.Append(Log.Env());
      sb.Append("\r\nSensor sources\r\n");
      sb.Append("  Windows counters: cpu " + (cpu != null) + ", disk " + (dRead != null) + ", cpu clock " + (cpuFreq != null) + ", cpu power (Energy Meter) " + (cpuPkg != null) + ", battery WMI " + (batQ != null) + "\r\n");
      sb.Append("  ASUS ATKACPI: " + Atk.Status() + "   Lenovo WMI: " + Lnv.Status() + "\r\n");
      sb.Append("  NVIDIA: state " + gs + ", devices " + (nvIds == null ? 0 : nvIds.Count) + ", NVML " + (nvOk ? "ready" : nvMissing ? "nvml.dll missing" : "not started") + ", LUID " + (nvLuid ?? "-") + "\r\n");
      Ext.Refresh(); sb.Append("  Fallback tool: " + Ext.Status() + "\r\n");
      foreach (var r in Ext.All()) sb.Append("    " + r.Dev + " " + r.Kind + " '" + r.Label + "' = " + r.V.ToString("0.##", CI) + "\r\n");
      sb.Append("\r\nCards\r\n");
      foreach (var k in DefaultOrder) { var m = MK[k]; sb.Append("  " + m.Long + ": " + m.Val + (m.Sub.Length > 0 ? "  (" + m.Sub + ")" : "") + (m.Src.Length > 0 ? "  [from " + m.Src + "]" : "") + (m.Why.Length > 0 ? "  -- " + m.Why : "") + "\r\n"); }
      sb.Append("\r\nSettings (" + cfg + ")\r\n"); try { sb.Append(File.ReadAllText(cfg)).Append("\r\n"); } catch { sb.Append("  (none)\r\n"); }
      if (Log.PathName != null && File.Exists(Log.PathName)) {
        var lines = File.ReadAllLines(Log.PathName); int from = Math.Max(0, lines.Length - 400);
        sb.Append("\r\nDebug log, last " + (lines.Length - from) + " lines\r\n");
        for (int i = from; i < lines.Length; i++) sb.Append(lines[i]).Append("\r\n");
      } else sb.Append("\r\nDebug log: off. Turn on Diagnostics \u2192 Debug logging, use the widget until the problem shows, then save the report again.\r\n");
      string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
      string fn = Path.Combine(dir, "HWIDGET-report-" + Environment.MachineName + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm", CI) + ".txt");
      if (ReportPath != null && ReportPath.Length > 0) fn = Path.GetFullPath(ReportPath);
      File.WriteAllText(fn, sb.ToString(), Encoding.UTF8);
      if (ReportPath == null || ReportPath.Length == 0) Process.Start("explorer.exe", "/select,\"" + fn + "\"");
    } catch (Exception e) { Log.Ex("SaveReport", e); MessageBox.Show("Couldn't save the report: " + e.Message, App.Name); }
  }
  ToolStripMenuItem DiagMenu() {
    var d = new ToolStripMenuItem("Diagnostics");
    var on = new ToolStripMenuItem("Debug logging", null, (s, e) => SetDebug(!Log.On));
    var rep = new ToolStripMenuItem("Save diagnostics report (to Desktop)", null, (s, e) => SaveReport());
    var open = new ToolStripMenuItem("Open log folder", null, (s, e) => { try { Process.Start("explorer.exe", "\"" + Path.GetDirectoryName(cfg) + "\""); } catch { } });
    var hint = new ToolStripMenuItem("Send the report file to get a problem fixed"); hint.Enabled = false;
    d.DropDownItems.AddRange(new ToolStripItem[] { on, rep, open, new ToolStripSeparator(), hint });
    d.DropDownOpening += (s, e) => { on.Checked = Log.On; };
    return d;
  }

  // ---- fonts & measuring ----
  void EnsureFonts() {
    float u = U; if (Math.Abs(u - fontU) < 0.0001f) return;
    if (fL != null) { fL.Dispose(); fV.Dispose(); fS.Dispose(); }
    fL = new Font("Segoe UI", 11f * u, FontStyle.Regular, GraphicsUnit.Pixel);
    fV = new Font("Segoe UI Semibold", 11.5f * u, FontStyle.Regular, GraphicsUnit.Pixel);
    fS = new Font("Segoe UI", 9.5f * u, FontStyle.Regular, GraphicsUnit.Pixel);
    hH = Math.Max(fL.GetHeight(), fV.GetHeight()); sH = fS.GetHeight(); ascL = Asc(fL); ascV = Asc(fV);
    fontU = u;
  }
  static float Asc(Font f) { try { return f.Size * f.FontFamily.GetCellAscent(f.Style) / f.FontFamily.GetEmHeight(f.Style); } catch { return f.Size; } }
  float Meas(string s, Font f) { return string.IsNullOrEmpty(s) ? 0 : mg.MeasureString(s, f).Width; }

  // ---- layout ----
  List<string> HiddenKeys() {
    var vis = new HashSet<string>(); foreach (var r in Grid) foreach (var k in r) vis.Add(k);
    var h = new List<string>(); foreach (var k in DefaultOrder) if (!vis.Contains(k)) h.Add(k); return h;
  }
  void Clean() { // drop unknown/duplicate keys and empty rows
    var seen = new HashSet<string>();
    foreach (var r in Grid) r.RemoveAll(k => !MK.ContainsKey(k) || !seen.Add(k));
    Grid.RemoveAll(r => r.Count == 0);
    if (Grid.Count == 0 && !edit) Grid.Add(new List<string> { "cpu" });
  }
  bool RowMM(int i) { foreach (var k in Grid[i]) if (MK[k].MM) return true; return false; }
  // height of row i without graph space. lvl 0: values only, 1: + min/max line, 2: + gap above the graph
  float RowH(int i, int lvl) {
    float u = U, h = (CPT + CPB) * u + hH;
    if (lvl >= 1 && RowMM(i)) h += sH;
    if (lvl >= 2) h += GG * u;
    return h;
  }
  float CardMinW(Metric m) { float u = U; return 2 * CPX * u + Meas(m.Short, fL) + 5 * u + Meas(m.Wide, fV) + (edit ? 18 * u : 0); }
  float CardFitW(Metric m) { float u = U; return Math.Max(CardMinW(m), 2 * CPX * u + Meas(m.Name, fL) + 10 * u + Meas(m.Typ, fV) + (edit ? 18 * u : 0)); }

  // smallest window that still shows every value without clipping (graphs hidden)
  void ComputeMins() {
    EnsureFonts(); float u = U, pad = P * u, gap = GAP * u; int n = Grid.Count;
    float wmax = 90 * u;
    foreach (var r in Grid) { float mw = 0; foreach (var k in r) mw = Math.Max(mw, CardMinW(MK[k])); wmax = Math.Max(wmax, r.Count * mw + gap * (r.Count - 1)); }
    if (edit) wmax = Math.Max(wmax, 170 * u);
    float h = 2 * pad + gap * Math.Max(0, n - 1) + editBarH;
    if (n == 0) h += 40 * u; else for (int i = 0; i < n; i++) h += RowH(i, 0);
    MinimumSize = new Size((int)Math.Ceiling(2 * pad + wmax), (int)Math.Ceiling(h));
  }

  // card rectangles for the current window size; picks graphs / values + min/max / values only
  void DoLayout() {
    EnsureFonts(); float u = U, pad = P * u, gap = GAP * u;
    float Wd = ClientSize.Width, Ht = ClientSize.Height - editBarH; int n = Grid.Count;
    hits.Clear(); rowRects.Clear();
    if (n == 0) return;
    float avail = Ht - 2 * pad - gap * (n - 1), s0 = 0, s1 = 0, s2 = 0;
    for (int i = 0; i < n; i++) { s0 += RowH(i, 0); s1 += RowH(i, 1); s2 += RowH(i, 2); }
    float extra;
    if (avail - s2 >= n * MINGRAPH * u) { level = 2; extra = (avail - s2) / n; }
    else if (avail >= s1) { level = 1; extra = (avail - s1) / n; }
    else { level = 0; extra = Math.Max(0, avail - s0) / n; }
    float y = pad, cwMax = 0; int mc = 0;
    for (int i = 0; i < n; i++) {
      var r = Grid[i]; int c = r.Count; float rh = RowH(i, level) + extra;
      float cw = (Wd - 2 * pad - gap * (c - 1)) / c;
      if (c > mc) { mc = c; cwMax = cw; }
      rowRects.Add(new RectangleF(pad, y, Wd - 2 * pad, rh));
      // short labels are picked per row from typical values, so a row reads consistently and doesn't flicker as numbers change
      float inner = cw - 2 * CPX * u - (edit ? 18 * u : 0); bool sn = false;
      foreach (var k in r) if (Meas(MK[k].Name, fL) + 6 * u + Meas(MK[k].Typ, fV) > inner) sn = true;
      for (int j = 0; j < c; j++) {
        var m = MK[r[j]]; bool sv = Meas(sn ? m.Short : m.Name, fL) + 6 * u + Meas(m.Typ, fV) > inner;
        hits.Add(new Hit { Key = r[j], R = new RectangleF(pad + j * (cw + gap), y, cw, rh), Row = i, Idx = j, ShortName = sn, ShortVal = sv });
      }
      y += rh + gap;
    }
    shapeLevel = level; shapeG = level == 2 ? extra / u : 0; shapeCW = cwMax / u;
  }
  string CardAt(Point p) { DoLayout(); foreach (var h in hits) if (h.R.Contains(p)) return h.Key; return null; }

  // window size for a fit preset. 0 smallest, 1 values + min/max, 2 small graphs, 3 medium, 4 large
  Size FitSize(int mode) {
    EnsureFonts(); ComputeMins();
    if (mode == 0) return MinimumSize;
    float u = U, pad = P * u, gap = GAP * u; int n = Grid.Count; float wmax = 0;
    foreach (var r in Grid) { float mw = 0; foreach (var k in r) mw = Math.Max(mw, CardFitW(MK[k])); wmax = Math.Max(wmax, r.Count * mw + gap * (r.Count - 1)); }
    float w = 2 * pad + wmax; if (mode == 3) w *= 1.15f; else if (mode == 4) w *= 1.3f;
    float gh = mode == 2 ? 20 : mode == 3 ? 32 : 48;
    float h = 2 * pad + gap * Math.Max(0, n - 1) + editBarH;
    for (int i = 0; i < n; i++) h += mode == 1 ? RowH(i, 1) : RowH(i, 2) + gh * u;
    return new Size((int)Math.Ceiling(Math.Max(w, MinimumSize.Width)), (int)Math.Ceiling(Math.Max(h, MinimumSize.Height)) + 1);
  }
  void Fit(int mode) { var s = FitSize(mode); ResizeTo(s.Width, s.Height); }

  void SetGridFromFlat(List<string> flat, int cols) {
    Grid.Clear();
    for (int i = 0; i < flat.Count; i += cols) Grid.Add(flat.GetRange(i, Math.Min(cols, flat.Count - i)));
  }
  void QuickLayout(int cols) {
    var flat = new List<string>(); foreach (var r in Grid) flat.AddRange(r);
    SetGridFromFlat(flat, cols); ApplyLayout();
  }
  // after the cards change: keep the card width and graph height the user had, grow/shrink the window around them
  void ApplyLayout() {
    int lv = shapeLevel; float g = Math.Max(shapeG, MINGRAPH), cw = shapeCW;
    Clean();
    float u = U, pad = P * u, gap = GAP * u; int n = Grid.Count, mc = MaxPerRow;
    float w = 2 * pad + mc * cw * u + gap * (mc - 1);
    ComputeMins();
    w = Math.Max(w, MinimumSize.Width);
    if (edit) editBarH = BarHeight(w);
    float h = 2 * pad + gap * Math.Max(0, n - 1) + editBarH;
    for (int i = 0; i < n; i++) h += RowH(i, lv) + (lv == 2 ? g * u : 0);
    if (n == 0) h += 40 * u;
    ComputeMins();
    ResizeTo((int)Math.Ceiling(w), (int)Math.Ceiling(h));
  }
  void ShowCard(string key, bool show) {
    if (show) { if (HiddenKeys().Contains(key)) Grid.Add(new List<string> { key }); }
    else foreach (var r in Grid) r.Remove(key);
    ApplyLayout();
  }

  // text size changes keep the window size (it only grows if the text no longer fits); zoom scales both
  void SetText(float nts, bool zoom) {
    nts = (float)Math.Round(Math.Max(0.7f, Math.Min(2.2f, nts)) * 20f) / 20f;
    float old = ts, f = nts / ts; int w = ClientSize.Width, h = (int)Math.Round(ClientSize.Height - editBarH);
    ts = nts; EnsureFonts();
    if (zoom) { w = (int)Math.Round(w * f); h = (int)Math.Round(h * f); }
    if (edit) editBarH = BarHeight(Math.Max(w, 170 * U));
    ComputeMins();
    var scr = Screen.FromControl(this).WorkingArea;
    if (MinimumSize.Height > scr.Height - 16 || MinimumSize.Width > scr.Width - 16) { // too big for the screen: undo
      ts = old; EnsureFonts(); if (edit) editBarH = BarHeight(ClientSize.Width); ComputeMins(); Toast("Too big for the screen"); return;
    }
    ResizeTo(w, (int)(h + editBarH));
    Toast("Text " + Math.Round(ts * 100).ToString(CI) + "%");
  }

  // ---- config (key=value; older formats still read) ----
  void LoadCfg(ref int lx, ref int ly, ref int cw, ref int ch) {
    SetGridFromFlat(new List<string>(DefaultOrder), 2);
    string txt = null; try { txt = File.ReadAllText(cfg); } catch { }
    if (string.IsNullOrEmpty(txt)) return;
    try {
      if (!txt.Contains("=")) { // v1-v3 comma format
        var p = txt.Split(',');
        lx = int.Parse(p[0]); ly = int.Parse(p[1]);
        if (p.Length > 2) Opacity = double.Parse(p[2], CI);
        if (p.Length >= 6) scheme = p[5].Trim() == "1" ? 1 : 0;
        fitOnStart = true; return;
      }
      string cards = null, layout = null, known = null, colors = null, sch = null; int cols = 2; bool hasText = false;
      foreach (var line in txt.Split('\n')) {
        int eq = line.IndexOf('='); if (eq < 0) continue;
        string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
        if (k == "x") lx = int.Parse(v); else if (k == "y") ly = int.Parse(v);
        else if (k == "w") cw = int.Parse(v); else if (k == "h") ch = int.Parse(v);
        else if (k == "opacity") Opacity = double.Parse(v, CI);
        else if (k == "multi") scheme = v == "1" ? 1 : 0;
        else if (k == "scheme") sch = v;
        else if (k == "cols") cols = Math.Max(1, int.Parse(v));
        else if (k == "cards") cards = v;
        else if (k == "layout") layout = v;
        else if (k == "known") known = v;
        else if (k == "colors") colors = v;
        else if (k == "full" || k == "slim") {
          var p = v.Split(','); int a, b;
          if (p.Length == 2 && int.TryParse(p[0], out a) && int.TryParse(p[1], out b) && a > 0 && b > 0) { if (k == "full") fullSz = new Size(a, b); else slimSz = new Size(a, b); }
        }
        else if (k == "debug") Log.On = Log.On || v == "1";
        else if (k == "text") { float t; if (float.TryParse(v, NumberStyles.Float, CI, out t)) { ts = Math.Max(0.7f, Math.Min(2.2f, t)); hasText = true; } }
      }
      fitOnStart = !hasText;
      if (sch == "heat") scheme = 2; else if (sch == "multi") scheme = 1; else if (sch == "accent") scheme = 0;
      if (layout != null) {
        Grid.Clear();
        foreach (var row in layout.Split('|')) { var r = new List<string>(); foreach (var it in row.Split(',')) { var key = it.Trim(); if (key.Length > 0) r.Add(key); } Grid.Add(r); }
      } else if (cards != null) { // v4 format: ordered list with ! for hidden + column count
        var flat = new List<string>();
        foreach (var it in cards.Split(',')) { var key = it.Trim(); if (key.Length > 0 && !key.StartsWith("!")) flat.Add(key); }
        SetGridFromFlat(flat, cols); cw = 0; ch = 0;
      }
      if (colors != null) foreach (var it in colors.Split(',')) {
        int c = it.IndexOf(':'); if (c < 0) continue; string key = it.Substring(0, c).Trim(), hex = it.Substring(c + 1).Trim().TrimStart('#');
        if (MK.ContainsKey(key) && hex.Equals("heat", StringComparison.OrdinalIgnoreCase)) { MK[key].HeatOn = true; continue; }
        int rgb; if (MK.ContainsKey(key) && hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CI, out rgb)) { MK[key].HasCustom = true; MK[key].Custom = Color.FromArgb(255, Color.FromArgb(rgb)); }
      }
      // cards added in a newer version than the saved layout: put them at the bottom, two per row
      var kn = new HashSet<string>(known != null ? known.Split(',') : V5Keys); var add = new List<string>();
      foreach (var key in DefaultOrder) if (!kn.Contains(key)) add.Add(key);
      if (add.Contains("net")) foreach (var r in Grid) if (r.Count == 1 && r[0] == "disk") { r.Insert(0, "net"); add.Remove("net"); break; }
      for (int i = 0; i < add.Count; i += 2) { Grid.Add(add.GetRange(i, Math.Min(2, add.Count - i))); fitOnStart = true; }
    } catch { }
  }
  void Save() {
    if (ReportPath != null) return; // a report run never touches the settings
    try {
      var sb = new StringBuilder();
      sb.Append("x=" + Left + "\ny=" + Top + "\nw=" + ClientSize.Width + "\nh=" + (int)(ClientSize.Height - editBarH) + "\nopacity=" + Opacity.ToString(CI) + "\nmulti=" + (scheme == 1 ? "1" : "0") + "\nscheme=" + (scheme == 2 ? "heat" : scheme == 1 ? "multi" : "accent"));
      if (!fullSz.IsEmpty) sb.Append("\nfull=" + fullSz.Width + "," + fullSz.Height);
      if (!slimSz.IsEmpty) sb.Append("\nslim=" + slimSz.Width + "," + slimSz.Height);
      sb.Append("\ntext=" + ts.ToString("0.##", CI) + "\nlayout=");
      for (int i = 0; i < Grid.Count; i++) { if (i > 0) sb.Append('|'); sb.Append(string.Join(",", Grid[i].ToArray())); }
      sb.Append("\nknown=" + string.Join(",", DefaultOrder));
      var cl = new List<string>(); foreach (var k in DefaultOrder) { var m = MK[k]; if (m.HeatOn) cl.Add(k + ":heat"); else if (m.HasCustom) cl.Add(k + ":#" + m.Custom.R.ToString("X2") + m.Custom.G.ToString("X2") + m.Custom.B.ToString("X2")); }
      sb.Append("\ncolors=" + string.Join(",", cl.ToArray()));
      if (Log.On && !debugArg) sb.Append("\ndebug=1");
      File.WriteAllText(cfg, sb.ToString());
    } catch { }
  }

  protected override bool ShowWithoutActivation { get { return true; } } // also lets hover tooltips show while another app has focus
  protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x80; return c; } }
  protected override void OnHandleCreated(EventArgs e) {
    base.OnHandleCreated(e); ApplyDwm();
    try { Native.ChangeWindowMessageFilterEx(Handle, 0x8001, 1, IntPtr.Zero); } catch { } // let a non-admin launch wake an admin instance
  }

  protected override void WndProc(ref Message m) {
    if (m.Msg == 0x8001) { ShowWidget(); return; } // second launch asks us to show
    if (m.Msg == 0x84) { // WM_NCHITTEST: edges and corners resize like a normal window
      base.WndProc(ref m);
      if ((int)m.Result == 1) {
        long lp = m.LParam.ToInt64();
        var pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
        int g = (int)(7 * dpiS);
        bool l = pt.X < g, r = pt.X >= ClientSize.Width - g, t = pt.Y < g, b = pt.Y >= ClientSize.Height - g;
        int hit = 1;
        if (t && l) hit = 13; else if (t && r) hit = 14; else if (b && l) hit = 16; else if (b && r) hit = 17;
        else if (l) hit = 10; else if (r) hit = 11; else if (t) hit = 12; else if (b) hit = 15;
        m.Result = (IntPtr)hit;
      }
      return;
    }
    base.WndProc(ref m);
    if (m.Msg == 0x1A || m.Msg == 0x320) themeDirty = true;
  }

  // Ctrl + scroll = text size, Ctrl + Shift + scroll = zoom everything
  protected override void OnMouseWheel(MouseEventArgs e) {
    base.OnMouseWheel(e);
    if ((ModifierKeys & Keys.Control) != Keys.Control) return;
    wheelAcc += e.Delta; int steps = wheelAcc / 120; if (steps == 0) return; wheelAcc -= steps * 120;
    HideTip();
    if ((ModifierKeys & Keys.Shift) == Keys.Shift) SetText(ts * (float)Math.Pow(1.1, steps), true);
    else SetText(ts + 0.05f * steps, false);
  }
  protected override void OnKeyDown(KeyEventArgs e) {
    base.OnKeyDown(e);
    if (e.KeyCode == Keys.Escape && edit) { if (dragKey != null) { dragKey = null; dragging = false; Capture = false; Invalidate(); } else ExitEdit(); }
    if (e.Control && (e.KeyCode == Keys.Oemplus || e.KeyCode == Keys.Add)) SetText(ts + 0.05f, false);
    if (e.Control && (e.KeyCode == Keys.OemMinus || e.KeyCode == Keys.Subtract)) SetText(ts - 0.05f, false);
    if (e.Control && (e.KeyCode == Keys.D0 || e.KeyCode == Keys.NumPad0)) SetText(1f, false);
  }

  void ResizeTo(int w, int h) {
    int oldRight = Right; var scr = Screen.FromControl(this).WorkingArea;
    bool rightSide = Left + Width / 2 > scr.Left + scr.Width / 2;
    ClientSize = new Size(Math.Max(MinimumSize.Width, Math.Min(w, scr.Width - 16)), Math.Max(MinimumSize.Height, Math.Min(h, scr.Height - 16)));
    if (rightSide) Left = oldRight - Width;
    if (Right > scr.Right) Left = Math.Max(scr.Left, scr.Right - Width);
    if (Left < scr.Left) Left = scr.Left;
    if (Bottom > scr.Bottom) Top = Math.Max(scr.Top, scr.Bottom - Height);
    Invalidate(); Save();
  }

  void ApplyDwm() {
    if (!IsHandleCreated) return;
    try { int v = 2; Native.DwmSetWindowAttribute(Handle, 33, ref v, 4); int d = th.Light ? 0 : 1; Native.DwmSetWindowAttribute(Handle, 20, ref d, 4); } catch { }
  }

  void LoadTheme() {
    th = Themes.Load(); BackColor = th.Bg;
    if (cm != null) cm.Renderer = new MenuR(th);
    if (tm != null) tm.Renderer = new MenuR(th);
    if (ni != null) MakeTrayIcon();
    Invalidate();
  }

  // ---- colors: Windows accent, multicolor, or a color picked per card ----
  static float Lum(Color c) { return c.R * 0.299f + c.G * 0.587f + c.B * 0.114f; }
  static Color Dk(Color c) { return Color.FromArgb((int)(c.R * 0.7), (int)(c.G * 0.7), (int)(c.B * 0.7)); }
  Color ForTheme(Color c) { return th.Light && Lum(c) > 165 ? Dk(c) : c; } // keep bright picks readable on the light theme
  Color AutoColor(Metric m) { return scheme == 1 ? (th.Light ? Dk(m.Col) : m.Col) : th.Accent; }

  // ---- heat colors: cyan when a value is low, then blue, violet and magenta, to red when it is high ----
  bool UsesHeat(Metric m) { return m.HeatOn || (!m.HasCustom && scheme == 2); }
  static float Clamp01(float v) { return v < 0 ? 0 : v > 1 ? 1 : v; }
  static float HeatT(Metric m, float v) { return float.IsNaN(v) ? 0 : Clamp01((v - m.HeatCool) / (m.HeatHot - m.HeatCool)); }
  Color HeatColor(float t) { // hue 190 (cyan) to 350 (red), skipping green and yellow
    float h = (190f + 160f * Clamp01(t)) % 360f, s = th.Light ? 0.85f : 0.76f, v = th.Light ? 0.80f : 1f;
    float c = v * s, x = c * (1 - Math.Abs(h / 60f % 2 - 1)), mm = v - c; float r, g, b;
    int sec = (int)(h / 60f) % 6;
    if (sec == 0) { r = c; g = x; b = 0; } else if (sec == 1) { r = x; g = c; b = 0; } else if (sec == 2) { r = 0; g = c; b = x; }
    else if (sec == 3) { r = 0; g = x; b = c; } else if (sec == 4) { r = x; g = 0; b = c; } else { r = c; g = 0; b = x; }
    return Color.FromArgb((int)((r + mm) * 255), (int)((g + mm) * 255), (int)((b + mm) * 255));
  }
  // gradient whose color at each point is the heat color of the value drawn there (vertical for charts, horizontal for bars)
  LinearGradientBrush HeatBrush(Metric m, PointF from, PointF to, float v0, float v1, int a0, int a1) {
    var lg = new LinearGradientBrush(from, to, Color.Black, Color.White);
    const int N = 16; var cols = new Color[N]; var pos = new float[N];
    for (int k = 0; k < N; k++) { float p = k / (float)(N - 1); cols[k] = Color.FromArgb(a0 + (int)((a1 - a0) * p), HeatColor(HeatT(m, v0 + (v1 - v0) * p))); pos[k] = p; }
    lg.InterpolationColors = new ColorBlend(N) { Colors = cols, Positions = pos };
    return lg;
  }
  LinearGradientBrush ChartHeat(Metric m, RectangleF r, float scale, int aBottom, int aTop, float u) {
    float ext = 3 * u, k = (r.Height + 2 * ext) / r.Height; // reach a little past the chart so thick lines don't wrap colors
    return HeatBrush(m, new PointF(r.X, r.Bottom + ext), new PointF(r.X, r.Top - ext), -scale * (k - 1) / 2, scale * (k + 1) / 2, aBottom, aTop);
  }
  Bitmap HeatSwatch(bool sel) {
    int sz = Math.Max(12, (int)(16 * dpiS)); var b = new Bitmap(sz, sz);
    var hm = new Metric { HeatCool = 0, HeatHot = 1 };
    using (var g = Graphics.FromImage(b)) {
      g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Color.Transparent);
      using (var p = RR(new RectangleF(1, 1, sz - 2.5f, sz - 2.5f), 3 * dpiS)) using (var br = HeatBrush(hm, new PointF(0, 0), new PointF(sz, 0), 0, 1, 255, 255)) using (var pn = new Pen(Color.FromArgb(110, th.Value), 1f)) { g.FillPath(br, p); g.DrawPath(pn, p); }
      if (sel) using (var pn = new Pen(Color.White, 1.8f * dpiS) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        g.DrawLines(pn, new[] { new PointF(sz * 0.27f, sz * 0.52f), new PointF(sz * 0.44f, sz * 0.69f), new PointF(sz * 0.75f, sz * 0.32f) });
    }
    return b;
  }
  Color CardColor(Metric m) { return m.HasCustom ? ForTheme(m.Custom) : AutoColor(m); }

  Bitmap Swatch(Color c, bool sel) {
    int sz = Math.Max(12, (int)(16 * dpiS)); var b = new Bitmap(sz, sz);
    using (var g = Graphics.FromImage(b)) {
      g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Color.Transparent);
      using (var p = RR(new RectangleF(1, 1, sz - 2.5f, sz - 2.5f), 3 * dpiS)) using (var br = new SolidBrush(c)) using (var pn = new Pen(Color.FromArgb(110, th.Value), 1f)) { g.FillPath(br, p); g.DrawPath(pn, p); }
      if (sel) {
        Color fg = Lum(c) > 150 ? Color.FromArgb(20, 20, 20) : Color.White;
        using (var pn = new Pen(fg, 1.8f * dpiS) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
          g.DrawLines(pn, new[] { new PointF(sz * 0.27f, sz * 0.52f), new PointF(sz * 0.44f, sz * 0.69f), new PointF(sz * 0.75f, sz * 0.32f) });
      }
    }
    return b;
  }
  void BuildColorMenu(string key) {
    var m = MK[key];
    foreach (ToolStripItem it in miColor.DropDownItems) if (it.Image != null) it.Image.Dispose();
    miColor.DropDownItems.Clear();
    int isz = Math.Max(12, (int)(16 * dpiS)); miColor.DropDown.ImageScalingSize = new Size(isz, isz);
    bool auto = !m.HasCustom && !m.HeatOn;
    miColor.DropDownItems.Add(new ToolStripMenuItem("Automatic (" + (scheme == 2 ? "heat" : scheme == 1 ? "multicolor" : "Windows accent") + ")", scheme == 2 ? HeatSwatch(auto) : Swatch(AutoColor(m), auto), (s, e) => { m.HasCustom = false; m.HeatOn = false; Save(); Invalidate(); }));
    miColor.DropDownItems.Add(new ToolStripMenuItem("Heat (cyan when low, red when high)", HeatSwatch(m.HeatOn), (s, e) => { m.HeatOn = true; m.HasCustom = false; Save(); Invalidate(); }));
    miColor.DropDownItems.Add(new ToolStripSeparator());
    for (int i = 0; i < Pal.Length; i++) {
      Color c = Pal[i]; bool sel = m.HasCustom && m.Custom.ToArgb() == c.ToArgb();
      miColor.DropDownItems.Add(new ToolStripMenuItem(PalN[i], Swatch(ForTheme(c), sel), (s, e) => { m.HasCustom = true; m.HeatOn = false; m.Custom = c; Save(); Invalidate(); }));
    }
    miColor.DropDownItems.Add(new ToolStripSeparator());
    int cur = m.Custom.ToArgb(); bool other = m.HasCustom && Array.FindIndex(Pal, c => c.ToArgb() == cur) < 0;
    miColor.DropDownItems.Add(new ToolStripMenuItem("More colors\u2026", other ? Swatch(ForTheme(m.Custom), true) : null, (s, e) => PickColor(m)));
  }
  void PickColor(Metric m) {
    using (var d = new ColorDialog { FullOpen = true, AnyColor = true, Color = m.HasCustom ? m.Custom : AutoColor(m) }) {
      var cc = new int[16]; for (int i = 0; i < Pal.Length; i++) cc[i] = Pal[i].R | (Pal[i].G << 8) | (Pal[i].B << 16); d.CustomColors = cc;
      if (d.ShowDialog(this) == DialogResult.OK) { m.HasCustom = true; m.HeatOn = false; m.Custom = Color.FromArgb(255, d.Color); Save(); Invalidate(); }
    }
  }

  void BuildMenu() {
    cm = new ContextMenuStrip(); cm.Font = new Font("Segoe UI", 9f);
    var miHide = new ToolStripMenuItem("Hide to tray", null, (s, e) => HideWidget());
    miColor = new ToolStripMenuItem("Card color");
    miEdit = new ToolStripMenuItem("Edit cards", null, (s, e) => { if (edit) ExitEdit(); else EnterEdit(); });
    miCards = new ToolStripMenuItem("Show cards");
    var miQuick = new ToolStripMenuItem("Quick layout");
    foreach (int n in new[] { 1, 2, 3, 4 }) { int nn = n; miQuick.DropDownItems.Add(new ToolStripMenuItem(n + (n == 1 ? " column" : " columns"), null, (s, e) => QuickLayout(nn))); }
    miQuick.DropDownItems.Add(new ToolStripSeparator());
    miQuick.DropDownItems.Add(new ToolStripMenuItem("Reset to default", null, (s, e) => { SetGridFromFlat(new List<string>(DefaultOrder), 2); ApplyLayout(); }));
    miText = new ToolStripMenuItem("Text size");
    foreach (int v in new[] { 80, 90, 100, 110, 125, 150, 175, 200 }) { int vv = v; var it = new ToolStripMenuItem(v + "%" + (v == 100 ? "  (default)" : ""), null, (s, e) => SetText(vv / 100f, false)); it.Tag = vv; miText.DropDownItems.Add(it); }
    miText.DropDownItems.Add(new ToolStripSeparator());
    var tt = new ToolStripMenuItem("Ctrl + scroll on the widget"); tt.Enabled = false; miText.DropDownItems.Add(tt);
    var miFit = new ToolStripMenuItem("Fit size");
    string[] fn = { "Smallest (values only)", "Values + min / max", "Small graphs", "Medium graphs", "Large graphs" };
    for (int i = 0; i < fn.Length; i++) { int ii = i; miFit.DropDownItems.Add(new ToolStripMenuItem(fn[i], null, (s, e) => Fit(ii))); }
    miFit.DropDownItems.Add(new ToolStripSeparator());
    var ft = new ToolStripMenuItem("Ctrl + Shift + scroll zooms text and window"); ft.Enabled = false; miFit.DropDownItems.Add(ft);
    miOp = new ToolStripMenuItem("Opacity");
    foreach (int o in new[] { 100, 95, 85, 75, 60, 40 }) { int oo = o; var it = new ToolStripMenuItem(o + "%", null, (s, e) => { Opacity = oo / 100.0; Save(); }); it.Tag = oo; miOp.DropDownItems.Add(it); }
    var miCol = new ToolStripMenuItem("Chart colors");
    miAcc = new ToolStripMenuItem("Windows accent color", null, (s, e) => { scheme = 0; Save(); Invalidate(); });
    miMulti = new ToolStripMenuItem("Multicolor", null, (s, e) => { scheme = 1; Save(); Invalidate(); });
    miHeat = new ToolStripMenuItem("Heat: cyan when low, red when high", null, (s, e) => { scheme = 2; Save(); Invalidate(); });
    miResetColors = new ToolStripMenuItem("Reset custom card colors", null, (s, e) => { foreach (var m in MK.Values) { m.HasCustom = false; m.HeatOn = false; } Save(); Invalidate(); });
    var ct = new ToolStripMenuItem("Right-click a card to give it its own color"); ct.Enabled = false;
    miCol.DropDownItems.AddRange(new ToolStripItem[] { miAcc, miMulti, miHeat, new ToolStripSeparator(), miResetColors, ct });
    var miReset = new ToolStripMenuItem("Reset min / max", null, (s, e) => { foreach (var m in MK.Values) m.Reset(); Invalidate(); });
    miTop = new ToolStripMenuItem("Always on top", null, (s, e) => { TopMost = !TopMost; });
    miRun = new ToolStripMenuItem("Start with Windows");
    miRunOff = new ToolStripMenuItem("Off", null, (s, e) => SetRun(0));
    miRunShow = new ToolStripMenuItem("Start visible", null, (s, e) => SetRun(1));
    miRunMin = new ToolStripMenuItem("Start minimized to tray", null, (s, e) => SetRun(2));
    miRun.DropDownItems.AddRange(new ToolStripItem[] { miRunOff, miRunShow, miRunMin });
    var hint = new ToolStripMenuItem("Drag edges to resize \u00B7 double-click: slim / graphs \u00B7 hover a card for details"); hint.Enabled = false;
    var miAbout = new ToolStripMenuItem("About " + App.Name, null, (s, e) => ShowAbout());
    cm.Items.AddRange(new ToolStripItem[] { miHide, new ToolStripSeparator(), miColor, miEdit, miCards, miQuick, miText, miFit, miOp, miCol, miReset, new ToolStripSeparator(), miTop, miRun, new ToolStripSeparator(), hint, DiagMenu(), miAbout, new ToolStripMenuItem("Exit", null, (s, e) => ExitApp()) });
    cm.Opening += (s, e) => {
      HideTip();
      if (dragKey != null) { e.Cancel = true; return; }
      miEdit.Text = edit ? "Finish editing" : "Edit cards";
      string ck = CardAt(PointToClient(Cursor.Position));
      miColor.Visible = ck != null;
      if (ck != null) { miColor.Text = MK[ck].Long + " color"; BuildColorMenu(ck); }
      miCards.DropDownItems.Clear();
      var hidden = HiddenKeys();
      foreach (var k in DefaultOrder) {
        string key = k; bool shown = !hidden.Contains(k);
        var it = new ToolStripMenuItem(MK[k].Long) { Checked = shown };
        it.Click += (s2, e2) => ShowCard(key, !shown);
        miCards.DropDownItems.Add(it);
      }
      foreach (ToolStripItem it in miText.DropDownItems) { var mi = it as ToolStripMenuItem; if (mi != null && mi.Tag is int) mi.Checked = Math.Abs((int)mi.Tag / 100f - ts) < 0.01f; }
      foreach (ToolStripMenuItem it in miOp.DropDownItems) it.Checked = Math.Abs((int)it.Tag / 100.0 - Opacity) < 0.01;
      bool anyCustom = false; foreach (var m in MK.Values) if (m.HasCustom || m.HeatOn) anyCustom = true; miResetColors.Enabled = anyCustom;
      miAcc.Checked = scheme == 0; miMulti.Checked = scheme == 1; miHeat.Checked = scheme == 2; miTop.Checked = TopMost; int rm = RunMode(); miRunOff.Checked = rm == 0; miRunShow.Checked = rm == 1; miRunMin.Checked = rm == 2;
    };
    cm.Renderer = new MenuR(th);
    ContextMenuStrip = cm;
  }

  // ---- hover tooltips: what the value means and why a card shows Off / Sleeping / a dash ----
  void BuildTip() {
    tip = new ToolTip { OwnerDraw = true, ShowAlways = true, UseAnimation = false, UseFading = false };
    tip.Popup += (s, e) => { e.ToolTipSize = TipSize(tipText); };
    tip.Draw += (s, e) => DrawTip(e.Graphics, e.Bounds, e.ToolTipText);
    tipT = new Timer { Interval = 550 };
    tipT.Tick += (s, e) => { tipT.Stop(); ShowTip(); };
  }
  string TipText(Metric m) {
    var sb = new StringBuilder(m.Long + ":  " + (m.Val == DASH ? "no reading" : m.Val));
    sb.Append('\n').Append(m.Desc);
    if (m.Why.Length > 0) sb.Append("\n\n").Append(m.Why);
    if (m.Src.Length > 0 && !m.Dim) sb.Append("\n\nRead from ").Append(m.Src).Append(" (fallback: this PC's own sensor isn't supported).");
    if (UsesHeat(m) && m.HeatNote.Length > 0) sb.Append("\n\nHeat colors: ").Append(m.HeatNote).Append('.');
    if (m.Range && !float.IsNaN(m.Min)) sb.Append("\n\nThe second line is the lowest and highest since the widget started (right-click \u2192 Reset min / max).");
    return sb.ToString();
  }
  void UpdateTip(Point p) {
    string k = null;
    if (!edit && !(hover && CloseRect().Contains(p))) foreach (var h in hits) if (h.R.Contains(p)) { k = h.Key; break; }
    if (k == tipKey) return;
    tip.Hide(this); tipT.Stop(); tipKey = k;
    if (k != null) tipT.Start();
  }
  void HideTip() { if (tip == null) return; tipT.Stop(); tip.Hide(this); tipKey = null; }
  void ShowTip() {
    if (tipKey == null || !Visible || edit || cm.Visible) return;
    var sp = Cursor.Position; if (!Bounds.Contains(sp)) return;
    string text = TipText(MK[tipKey]); var sz = TipSize(text); var wa = Screen.FromPoint(sp).WorkingArea;
    int x = sp.X + (int)(12 * dpiS), y = sp.Y + (int)(20 * dpiS);
    if (x + sz.Width > wa.Right) x = Math.Max(wa.Left, sp.X - sz.Width - (int)(10 * dpiS));
    if (y + sz.Height > wa.Bottom) y = Math.Max(wa.Top, sp.Y - sz.Height - (int)(10 * dpiS));
    var cp = PointToClient(new Point(x, y));
    tipText = text; tip.Show(text, this, cp.X, cp.Y, 30000);
  }
  void TipFonts() {
    float k = dpiS * Math.Max(1f, ts); if (Math.Abs(k - tipU) < 0.0001f) return;
    if (fT != null) { fT.Dispose(); fTB.Dispose(); }
    fT = new Font("Segoe UI", 12f * k, FontStyle.Regular, GraphicsUnit.Pixel); fTB = new Font("Segoe UI Semibold", 12f * k, FontStyle.Regular, GraphicsUnit.Pixel); tipU = k;
  }
  static void SplitTip(string t, out string a, out string b) { int i = t.IndexOf('\n'); if (i < 0) { a = t; b = ""; } else { a = t.Substring(0, i); b = t.Substring(i + 1); } }
  Size TipSize(string t) {
    TipFonts(); if (t.Length == 0) return new Size(1, 1);
    float k = tipU, maxW = 330 * k, pad = 9 * k; string a, b; SplitTip(t, out a, out b);
    var sa = mg.MeasureString(a, fTB, (int)maxW); var sb = b.Length > 0 ? mg.MeasureString(b, fT, (int)maxW) : SizeF.Empty;
    return new Size((int)Math.Ceiling(Math.Max(sa.Width, sb.Width) + 2 * pad + 2), (int)Math.Ceiling(sa.Height + (b.Length > 0 ? sb.Height + 4 * k : 0) + 2 * pad));
  }
  void DrawTip(Graphics g, Rectangle r, string t) {
    TipFonts(); g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    float k = tipU, pad = 9 * k, w = r.Width - 2 * pad; string a, b; SplitTip(t ?? "", out a, out b);
    using (var bg = new SolidBrush(th.Card)) g.FillRectangle(bg, r);
    using (var pn = new Pen(th.Border)) g.DrawRectangle(pn, r.X, r.Y, r.Width - 1, r.Height - 1);
    using (var vb = new SolidBrush(th.Value)) using (var lb = new SolidBrush(th.Label)) {
      var sa = g.MeasureString(a, fTB, (int)Math.Ceiling(w));
      g.DrawString(a, fTB, vb, new RectangleF(r.X + pad, r.Y + pad, w + 1, sa.Height + 1));
      if (b.Length > 0) g.DrawString(b, fT, lb, new RectangleF(r.X + pad, r.Y + pad + sa.Height + 4 * k, w + 1, r.Height));
    }
  }

  void Toast(string s) {
    toast = s;
    if (toastT == null) { toastT = new Timer { Interval = 1200 }; toastT.Tick += (a, b) => { toastT.Stop(); toast = null; Invalidate(); }; }
    toastT.Stop(); toastT.Start(); Invalidate();
  }

  // ---- edit mode: drag cards; drop on a card to swap, on its sides for a column, on its top/bottom for a row ----
  void EnterEdit() {
    if (!Visible) ShowWidget();
    HideTip(); edit = true; hover = false;
    int h = ClientSize.Height;
    Clean(); editBarH = BarHeight(Math.Max(ClientSize.Width, 170 * U)); ComputeMins();
    ResizeTo(ClientSize.Width, (int)(h + editBarH)); UpdateEditBar();
  }
  void ExitEdit() {
    if (!edit) return;
    int h = (int)(ClientSize.Height - editBarH);
    edit = false; dragKey = null; dragging = false; Capture = false; editBarH = 0;
    Clean(); ComputeMins(); ResizeTo(ClientSize.Width, h);
  }
  void UpdateEditBar() {
    float nb = BarHeight(ClientSize.Width); if (Math.Abs(nb - editBarH) < 1) return;
    int h = (int)(ClientSize.Height - editBarH); editBarH = nb; ComputeMins(); ResizeTo(ClientSize.Width, (int)(h + editBarH));
  }
  // lay out the hidden-card tray (chips that wrap onto more lines) and return its height
  float BarHeight(float width) {
    chips.Clear(); float u = U;
    using (var f = new Font("Segoe UI", 10f * u, FontStyle.Regular, GraphicsUnit.Pixel)) using (var hf = new Font("Segoe UI", 9f * u, FontStyle.Regular, GraphicsUnit.Pixel)) {
      float pad = 8 * u, chipH = (float)Math.Ceiling(f.GetHeight() + 7 * u), x = pad, y = pad, doneW = Meas("Done", f) + 26 * u;
      float right = width - pad - doneW - 8 * u;
      float lw = Meas("Hidden:", f) + 4 * u; x += lw;
      foreach (var k in HiddenKeys()) {
        float w = Meas("+ " + MK[k].Long, f) + 14 * u;
        if (x + w > right && x > pad + lw) { x = pad + lw; y += chipH + 5 * u; }
        chips.Add(new KeyValuePair<string, RectangleF>(k, new RectangleF(x, y, w, chipH)));
        x += w + 5 * u;
      }
      doneRect = new RectangleF(width - pad - doneW, pad, doneW, chipH);
      hintH = mg.MeasureString(EditHint, hf, (int)Math.Max(40, width - 2 * pad)).Height + 2 * u;
      return (float)Math.Ceiling(y + chipH + pad + hintH + 6 * u);
    }
  }
  void RemoveKey(string key) { foreach (var r in Grid) r.Remove(key); }
  void Find(string key, out int row, out int idx) { row = -1; idx = -1; for (int r = 0; r < Grid.Count; r++) { int i = Grid[r].IndexOf(key); if (i >= 0) { row = r; idx = i; return; } } }
  RectangleF XRect(RectangleF card) { float u = U, d = 15 * u; return new RectangleF(card.Right - d - 4 * u, card.Y + 4 * u, d, d); }
  float BarTop { get { return ClientSize.Height - editBarH; } }

  void OnDown(object sender, MouseEventArgs e) {
    if (e.Button != MouseButtons.Left) return;
    HideTip();
    if (edit) {
      DoLayout();
      if (doneRect.Contains(e.X, e.Y - BarTop)) { ExitEdit(); return; }
      foreach (var h in hits) if (XRect(h.R).Contains(e.Location)) { RemoveKey(h.Key); ApplyLayout(); return; }
      foreach (var c in chips) if (c.Value.Contains(e.X, e.Y - BarTop)) { dragKey = c.Key; dragFromTray = true; dragStart = e.Location; Capture = true; return; }
      foreach (var h in hits) if (h.R.Contains(e.Location)) { dragKey = h.Key; dragFromTray = false; dragStart = e.Location; Capture = true; return; }
    } else if (hover && CloseRect().Contains(e.Location)) { HideWidget(); lastDownT = 0; return; }
    else {
      // double-click: a second press soon after, close by, with no window move in between (a drag moves it)
      int now = Environment.TickCount; var sp = Cursor.Position; var dz = SystemInformation.DoubleClickSize;
      if (lastDownT != 0 && unchecked(now - lastDownT) <= SystemInformation.DoubleClickTime && Math.Abs(sp.X - lastDownPt.X) <= dz.Width && Math.Abs(sp.Y - lastDownPt.Y) <= dz.Height && Location == lastDownLoc) {
        lastDownT = 0; ToggleSlim(); return;
      }
      lastDownT = now; if (lastDownT == 0) lastDownT = 1; lastDownPt = sp; lastDownLoc = Location;
    }
    Native.ReleaseCapture(); Native.SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); Save();
  }

  // double-click: slim (values, no graphs) <-> graphs. Each side remembers the size it was left at.
  int lastDownT; Point lastDownPt, lastDownLoc;
  Size fullSz = Size.Empty, slimSz = Size.Empty;
  void ToggleSlim() {
    if (edit) return;
    HideTip(); DoLayout();
    var cur = new Size(ClientSize.Width, (int)(ClientSize.Height - editBarH));
    if (level == 2) {
      fullSz = cur;
      var t = slimSz.IsEmpty ? new Size(cur.Width, FitSize(1).Height) : slimSz;
      ResizeTo(t.Width, t.Height); DoLayout();
      if (level == 2) { var f = FitSize(1); ResizeTo(Math.Min(ClientSize.Width, Math.Max(f.Width, MinimumSize.Width)), f.Height); } // text grew since: drop the graphs anyway
      Toast("Slim");
    } else {
      slimSz = cur;
      var t = fullSz.IsEmpty ? FitSize(2) : fullSz;
      ResizeTo(t.Width, t.Height); DoLayout();
      if (level < 2) { var f = FitSize(2); ResizeTo(Math.Max(ClientSize.Width, f.Width), f.Height); } // remembered size too small for graphs now
      Toast("Graphs");
    }
    Save();
  }
  void OnMove(object sender, MouseEventArgs e) {
    if (edit && dragKey != null) {
      if (!dragging && (Math.Abs(e.X - dragStart.X) > 4 || Math.Abs(e.Y - dragStart.Y) > 4)) dragging = true;
      if (dragging) { dragPt = e.Location; ComputeDrop(e.Location); Invalidate(); }
      return;
    }
    if (!hover) { hover = true; Invalidate(); }
    UpdateTip(e.Location);
  }
  void OnUp(object sender, MouseEventArgs e) {
    if (!(edit && dragKey != null)) return;
    if (dragging) ApplyDrop();
    dragKey = null; dragging = false; dropSwap = null; Capture = false; Invalidate();
  }

  void ComputeDrop(Point p) {
    dropRemove = false; dropRow = -1; dropNewRow = false; dropIdx = -1; dropSwap = null;
    if (p.X < 0 || p.X >= ClientSize.Width || p.Y < 0 || p.Y >= ClientSize.Height) return; // outside: cancel
    if (p.Y >= BarTop) { dropRemove = !dragFromTray; return; }                               // onto the tray: hide
    DoLayout(); float u = U, gap = GAP * u;
    int n = rowRects.Count;
    if (n == 0) { dropNewRow = true; dropRow = 0; return; }
    for (int r = 0; r < n; r++) {
      var rr = rowRects[r];
      float bandTop = r == 0 ? float.MinValue : (rowRects[r - 1].Bottom + rr.Top) / 2;
      float bandBot = r == n - 1 ? float.MaxValue : (rr.Bottom + rowRects[r + 1].Top) / 2;
      if (p.Y < bandTop || p.Y >= bandBot) continue;
      float edge = Math.Min(rr.Height * 0.28f, 14 * u);
      if (p.Y < rr.Top + edge) { dropNewRow = true; dropRow = r; return; }      // top edge: new row above
      if (p.Y > rr.Bottom - edge) { dropNewRow = true; dropRow = r + 1; return; } // bottom edge: new row below
      Hit t = null;
      foreach (var h in hits) if (h.Row == r && (t == null || p.X >= h.R.Left - gap / 2)) t = h;
      if (t == null) return;
      float side = Math.Min(t.R.Width * 0.25f, 26 * u);
      if (p.X < t.R.Left + side) { dropRow = r; dropIdx = t.Idx; }               // left side: new column before
      else if (p.X > t.R.Right - side) { dropRow = r; dropIdx = t.Idx + 1; }     // right side: new column after
      else if (t.Key != dragKey) dropSwap = t.Key;                              // middle: swap (or replace, from the tray)
      return;
    }
  }
  void ApplyDrop() {
    if (dropRemove) { RemoveKey(dragKey); ApplyLayout(); return; }
    if (dropSwap != null) {
      int tr, ti, sr, si; Find(dropSwap, out tr, out ti); Find(dragKey, out sr, out si);
      if (tr < 0) return;
      Grid[tr][ti] = dragKey;
      if (sr >= 0) Grid[sr][si] = dropSwap; // swap; from the tray the replaced card goes to the tray
      ApplyLayout(); return;
    }
    if (dropRow < 0) return;
    int oR, oI; Find(dragKey, out oR, out oI);
    int row = dropRow, idx = dropIdx;
    if (oR >= 0) {
      bool vanish = Grid[oR].Count == 1;
      if (vanish && (row == oR || row == oR + 1) && (dropNewRow || row == oR)) return; // dropped where it already is
      Grid[oR].RemoveAt(oI);
      if (!dropNewRow && row == oR && idx > oI) idx--;
      if (vanish) { Grid.RemoveAt(oR); if (row > oR) row--; }
    }
    if (dropNewRow) Grid.Insert(Math.Max(0, Math.Min(row, Grid.Count)), new List<string> { dragKey });
    else { row = Math.Max(0, Math.Min(row, Grid.Count - 1)); Grid[row].Insert(Math.Max(0, Math.Min(idx, Grid[row].Count)), dragKey); }
    ApplyLayout();
  }
  string DragText() {
    if (!dragging || dragKey == null) return null;
    var m = MK[dragKey];
    if (dropSwap != null) return dragFromTray ? "Replace " + MK[dropSwap].Long + " with " + m.Long + " (" + MK[dropSwap].Long + " goes to the tray)" : "Swap " + m.Long + " with " + MK[dropSwap].Long;
    if (dropRemove) return "Hide " + m.Long;
    if (dropNewRow) return "Put " + m.Long + " on a new row";
    if (dropRow >= 0) return "Put " + m.Long + " in a new column";
    return "Release here to cancel";
  }
  // ---- start with Windows: Run key normally; an elevated logon task on Lenovo (sensors need admin) ----
  bool UseTask { get { return Vendor.Lenovo && Vendor.IsAdmin(); } }
  static string Sch(string args, out int code) {
    code = -1;
    try {
      var psi = new ProcessStartInfo("schtasks.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
      using (var p = Process.Start(psi)) { string o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); code = p.ExitCode; return o; }
    } catch { return ""; }
  }
  int RunMode() {
    if (Vendor.Lenovo) {
      int code; string x = Sch("/Query /TN " + TaskName + " /XML", out code);
      if (code == 0) return x.Contains("--minimized") ? 2 : 1;
    }
    using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) {
      var v = k == null ? null : k.GetValue("HWWidget") as string;
      if (v == null) return 0; return v.Contains("--minimized") ? 2 : 1;
    }
  }
  void SetRun(int mode) {
    string exe = Application.ExecutablePath; int code;
    if (UseTask) {
      using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) k.DeleteValue("HWWidget", false);
      if (mode == 0) { Sch("/Delete /F /TN " + TaskName, out code); return; }
      string user = WindowsIdentity.GetCurrent().Name;
      string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
        "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
        "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + SecurityElement.Escape(user) + "</UserId><Delay>PT10S</Delay></LogonTrigger></Triggers>" +
        "<Principals><Principal id=\"Author\"><UserId>" + SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
        "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
        "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>7</Priority></Settings>" +
        "<Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(exe) + "</Command><Arguments>" + (mode == 2 ? "--minimized " : "") + "--noelevate</Arguments></Exec></Actions></Task>";
      string tmp = Path.Combine(Path.GetTempPath(), "hwwidget_task.xml");
      File.WriteAllText(tmp, xml, Encoding.Unicode);
      Sch("/Create /F /TN " + TaskName + " /XML \"" + tmp + "\"", out code);
      try { File.Delete(tmp); } catch { }
      return;
    }
    using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) {
      if (mode == 0) k.DeleteValue("HWWidget", false);
      else k.SetValue("HWWidget", "\"" + exe + "\"" + (mode == 2 ? " --minimized" : ""));
    }
  }
  // ---- tray / visibility ----
  protected override void SetVisibleCore(bool v) {
    if (!allowShow) { v = false; if (!IsHandleCreated) CreateHandle(); }
    base.SetVisibleCore(v);
  }
  void ShowWidget() { allowShow = true; Show(); Activate(); Invalidate(); }
  void HideWidget() { if (edit) ExitEdit(); HideTip(); hover = false; Save(); Hide(); }
  void ToggleWidget() { if (Visible) HideWidget(); else ShowWidget(); }
  void ExitApp() { exiting = true; if (ni != null) { ni.Visible = false; ni.Dispose(); } Close(); Application.Exit(); }
  Rectangle CloseRect() { float u = U; int d = (int)(14 * u); return new Rectangle(ClientSize.Width - d - (int)(4 * u), (int)(4 * u), d, d); }

  void BuildTray() {
    tm = new ContextMenuStrip(); tm.Font = new Font("Segoe UI", 9f);
    var tShow = new ToolStripMenuItem("Show / hide widget", null, (s, e) => ToggleWidget()); tShow.Font = new Font(tm.Font, FontStyle.Bold);
    var tCustom = new ToolStripMenuItem("Edit cards", null, (s, e) => { ShowWidget(); if (!edit) EnterEdit(); });
    var tReset = new ToolStripMenuItem("Reset min / max", null, (s, e) => { foreach (var m in MK.Values) m.Reset(); Invalidate(); });
    var tRun = new ToolStripMenuItem("Start with Windows");
    var r0 = new ToolStripMenuItem("Off", null, (s, e) => SetRun(0));
    var r1 = new ToolStripMenuItem("Start visible", null, (s, e) => SetRun(1));
    var r2 = new ToolStripMenuItem("Start minimized to tray", null, (s, e) => SetRun(2));
    tRun.DropDownItems.AddRange(new ToolStripItem[] { r0, r1, r2 });
    tm.Items.AddRange(new ToolStripItem[] { tShow, tCustom, tReset, tRun, new ToolStripSeparator(), DiagMenu(), new ToolStripMenuItem("About " + App.Name, null, (s, e) => ShowAbout()), new ToolStripMenuItem("Exit", null, (s, e) => ExitApp()) });
    tm.Opening += (s, e) => { int rm = RunMode(); r0.Checked = rm == 0; r1.Checked = rm == 1; r2.Checked = rm == 2; };
    tm.Renderer = new MenuR(th);
    ni = new NotifyIcon { ContextMenuStrip = tm, Text = "HW Widget" };
    ni.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleWidget(); };
    MakeTrayIcon(); ni.Visible = true;
  }

  void MakeTrayIcon() {
    int sz = SystemInformation.SmallIconSize.Width;
    using (var bmp = new Bitmap(sz, sz)) {
      using (var g = Graphics.FromImage(bmp)) {
        g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Color.Transparent);
        float f = sz / 16f;
        using (var p = RR(new RectangleF(0.5f, 0.5f, sz - 1f, sz - 1f), 3.5f * f)) using (var b = new SolidBrush(th.Accent)) g.FillPath(b, p);
        Color fg = Lum(th.Accent) > 150 ? Color.FromArgb(20, 20, 20) : Color.White;
        using (var pn = new Pen(fg, 1.6f * f)) {
          pn.LineJoin = LineJoin.Round; pn.StartCap = LineCap.Round; pn.EndCap = LineCap.Round;
          g.DrawLines(pn, new PointF[] { new PointF(3f * f, 10.5f * f), new PointF(5.5f * f, 10.5f * f), new PointF(7.5f * f, 5f * f), new PointF(9.5f * f, 12f * f), new PointF(11f * f, 8f * f), new PointF(13f * f, 8f * f) });
        }
      }
      IntPtr h = bmp.GetHicon(); IntPtr old = hIco; ni.Icon = Icon.FromHandle(h); hIco = h;
      if (old != IntPtr.Zero) Native.DestroyIcon(old);
    }
  }

  void UpdateTray() {
    if (ni == null) return;
    var gp = MK["gpupwr"]; var gt = MK["gputemp"];
    string t = "CPU " + MK["cpu"].Val + "  " + MK["cputemp"].Val + "  " + (MK["cpupwr"].VShort ?? MK["cpupwr"].Val)
      + "\nGPU " + MK["gpu"].Val + (gt.Val == DASH ? "" : "  " + gt.Val) + (gp.Val == DASH ? "" : "  " + (gp.VShort ?? gp.Val));
    if (t.Length > 63) t = t.Substring(0, 63);
    ni.Text = t;
  }

  // ---- sensors ----
  static void MinMax(Metric m, string unit) {
    if (float.IsNaN(m.Min)) return;
    m.Sub = "min " + m.Min.ToString("0", CI) + unit + "   max " + m.Max.ToString("0", CI) + unit;
    m.SubShort = m.Min.ToString("0", CI) + "\u2013" + m.Max.ToString("0", CI) + unit;
  }
  string SensorWhy() {
    if (Vendor.Lenovo && !Vendor.Admin) return "Lenovo's fan and temperature sensors need admin rights. Restart the widget and accept the Windows prompt.";
    if (!Vendor.Asus && !Vendor.Lenovo) return "Fan and temperature sensors are built in for ASUS and Lenovo laptops only. On other PCs, run LibreHardwareMonitor or HWiNFO (Settings \u2192 Shared Memory Support) and the widget picks the readings up.";
    return "This laptop doesn't report this sensor to Windows. Running LibreHardwareMonitor or HWiNFO (with Shared Memory Support) can fill it in.";
  }
  void Fan(Metric m, int rpm) {
    if (rpm < 0) { m.Push(float.NaN); m.None(SensorWhy()); return; }
    fanMax = Math.Max(fanMax, rpm); m.Push(rpm * 100f / fanMax);
    m.Set(rpm.ToString("N0", CI) + " RPM", null);
  }
  void Temp(Metric m, float t, string why) {
    if (t <= 0 || t > 125) { // brief sensor dropouts: hold the last good reading for up to 10 s
      if (m.Last > 0 && (DateTime.Now - m.LastOk).TotalSeconds < 10) t = m.Last;
      else { m.Push(float.NaN); m.None(why); return; }
    } else { m.Last = t; m.LastOk = DateTime.Now; }
    m.Push(t); m.Track(t); m.Set(t.ToString("0", CI) + DEG + "C", null); MinMax(m, DEG);
  }
  void Clock(Metric m, float mhz, float max, string why) {
    if (mhz <= 0) { m.Push(float.NaN); m.None(why); return; }
    m.Push(mhz * 100f / max);
    m.Set(mhz >= 1000 ? (mhz / 1000f).ToString("0.00", CI) + " GHz" : mhz.ToString("0", CI) + " MHz", null);
  }
  // built-in reading first; if it has none, ask the fallback tool (LibreHardwareMonitor / HWiNFO), if one is running
  float Fb(Metric m, float built, Func<float> ext) {
    if (built > 0) { m.Src = ""; return built; }
    float v = float.NaN; try { v = ext(); } catch (Exception e) { Log.Ex("fallback " + m.Key, e); }
    if (!float.IsNaN(v) && v > 0) { m.Src = Ext.Source; return v; }
    m.Src = ""; return built;
  }
  int CpuTemp() { return Vendor.Asus ? Atk.Temp(0x00120094) : Vendor.Lenovo ? Lnv.Get(Lnv.CpuTemp) : -1; }
  int CpuFan() { return Vendor.Asus ? Atk.Fan(0x00110013) : Vendor.Lenovo ? Lnv.Get(Lnv.CpuFan) : -1; }
  int GpuFan() { return Vendor.Asus ? Atk.Fan(0x00110014) : Vendor.Lenovo ? Lnv.Get(Lnv.GpuFan) : -1; }

  void Sample() {
    tick++;
    var mc = MK["cpu"]; float c = float.NaN;
    try { if (cpu != null) c = cpu.NextValue(); } catch { }
    if (float.IsNaN(c)) { mc.Push(float.NaN); mc.None("Windows didn't return the CPU load."); }
    else { c = Math.Max(0f, Math.Min(100f, c)); mc.Push(c); mc.Set(c.ToString("0", CI) + "%", null); }

    var cp = MK["cpupwr"]; float w = -1;
    try { if (cpuPkg != null) w = cpuPkg.NextValue() / 1000f; } catch { }
    if (w <= 0) { float f = Fb(cp, -1, Ext.CpuPower); if (f > 0) w = f; } else cp.Src = "";
    if (w >= 0) {
      cpuPMax = Math.Max(cpuPMax, w); cp.Push(w * 100f / cpuPMax); cp.Track(w);
      cp.Set((w < 100 ? w.ToString("0.0", CI) : w.ToString("0", CI)) + " W", w.ToString("0", CI) + " W"); MinMax(cp, " W");
    } else { cp.Push(float.NaN); cp.None("Windows has no power meter for this CPU (Energy Meter counters)."); }

    float clk = -1; try { if (cpuFreq != null) clk = cpuFreq.NextValue() * cpuPerf.NextValue() / 100f; } catch { }
    if (clk > 0) cpuClkMax = Math.Max(cpuClkMax, clk);
    Clock(MK["cpuclk"], clk, cpuClkMax, "Windows doesn't report the CPU clock on this PC.");

    var ms = new Native.MS(); var rm = MK["ram"];
    if (Native.GlobalMemoryStatusEx(ms)) {
      double used = (ms.ullTotalPhys - ms.ullAvailPhys) / 1073741824.0, tot = ms.ullTotalPhys / 1073741824.0;
      rm.Push((float)(used / tot * 100)); rm.Set(used.ToString("0.0", CI) + " / " + tot.ToString("0", CI) + " GB", used.ToString("0.0", CI) + " GB");
    }
    SampleGpu();
    SampleExtra();
    Temp(MK["cputemp"], Fb(MK["cputemp"], CpuTemp(), Ext.CpuTemp), SensorWhy());
    Fan(MK["cpufan"], (int)Fb(MK["cpufan"], CpuFan(), Ext.CpuFan));
    Fan(MK["gpufan"], (int)Fb(MK["gpufan"], GpuFan(), Ext.GpuFan));
    if (Log.On && tick % 10 == 1) LogValues();
  }

  // ---- GPU ----
  void UpdateGpuState() {
    if (nvIds == null || (nvIds.Count == 0 && (DateTime.Now - nvScan).TotalSeconds > 60)) { nvIds = DevPower.NvidiaIds(); nvScan = DateTime.Now; }
    Gs s = nvIds.Count == 0 ? Gs.None : Gs.Off;
    foreach (var id in nvIds) { int d = DevPower.State(id); if (d == DevPower.Gone) continue; s = d >= 1 ? Gs.Sleeping : Gs.Unused; break; }
    bool was = gs >= Gs.Sleeping, now = s >= Gs.Sleeping;
    if (was && !now) GpuDetach();                       // switched off (Eco) or disabled
    if (now && (!was || ((nvLuid == null || gDed == null) && (DateTime.Now - attachT).TotalSeconds > 5))) GpuAttach(); // (re)appeared
    if (s == Gs.Unused && OthersOnGpu()) s = Gs.Active;
    if (s != gs) Log.W("NVIDIA GPU state " + gs + " -> " + s + " (devices: " + nvIds.Count + ")");
    gs = s;
  }
  void GpuAttach() {
    attachT = DateTime.Now; float vt;
    string luid = Dxgi.NvidiaLuid(out vt); if (vt > 0) vramTot = vt;
    if (luid == null || (luid == nvLuid && gDed != null)) return;
    nvLuid = luid; DisposeGpuCounters();
    try {
      foreach (var inst in new PerformanceCounterCategory("GPU Adapter Memory").GetInstanceNames())
        if (inst.ToLowerInvariant().StartsWith(luid)) {
          gShared = new PerformanceCounter("GPU Adapter Memory", "Shared Usage", inst); gShared.NextValue();
          gDed = new PerformanceCounter("GPU Adapter Memory", "Dedicated Usage", inst); gDed.NextValue();
          break;
        }
    } catch { DisposeGpuCounters(); }
  }
  void GpuDetach() { NvClose(); nvLuid = null; DisposeGpuCounters(); }
  void DisposeGpuCounters() { if (gShared != null) gShared.Dispose(); if (gDed != null) gDed.Dispose(); gShared = null; gDed = null; }
  bool NvReady() { // NVML is started lazily, only once an app is already using the GPU
    if (nvOk) return true;
    if (nvMissing || DateTime.Now < nvRetry) return false;
    try {
      int rc = Nvml.nvmlInit_v2();
      if (rc == 0 && Nvml.nvmlDeviceGetHandleByIndex_v2(0, out dev) == 0) {
        nvOk = true; uint l, mc;
        if (Nvml.nvmlDeviceGetEnforcedPowerLimit(dev, out l) == 0 && l > 0) pLim = l / 1000f;
        if (Nvml.nvmlDeviceGetMaxClockInfo(dev, 0, out mc) == 0 && mc > 0) gpuClkMax = mc;
        nvLimT = DateTime.Now; return true;
      }
      if (rc == 0) Nvml.nvmlShutdown();
      Log.W("NVML init rc=" + rc);
    } catch (DllNotFoundException) { nvMissing = true; Log.W("nvml.dll not found"); }
    catch (EntryPointNotFoundException) { nvMissing = true; }
    catch { }
    nvRetry = DateTime.Now.AddSeconds(5);
    return false;
  }
  void NvClose() { if (nvOk) { try { Nvml.nvmlShutdown(); } catch { } } nvOk = false; dev = IntPtr.Zero; }
  bool OthersOnGpu() { // does any process other than us (and System) have work on the NVIDIA adapter?
    if (nvLuid == null) return false; // unknown adapter: don't risk keeping the GPU awake
    try {
      foreach (var inst in new PerformanceCounterCategory("GPU Engine").GetInstanceNames()) {
        if (inst.IndexOf(nvLuid, StringComparison.OrdinalIgnoreCase) < 0) continue;
        int i = inst.IndexOf("pid_"); if (i < 0) continue;
        int j = inst.IndexOf('_', i + 4); int pid;
        if (int.TryParse(inst.Substring(i + 4, (j < 0 ? inst.Length : j) - i - 4), out pid) && pid != selfPid && pid > 4) return true;
      }
      return false;
    } catch { return false; }
  }
  string GpuWhy() {
    switch (gs) {
      case Gs.None: return "No NVIDIA GPU found on this PC.";
      case Gs.Off: return Vendor.Asus ? "The NVIDIA GPU is switched off (Eco mode in G-Helper or Armoury Crate). Switch to Standard or Optimized to use it."
                                      : "The NVIDIA GPU is switched off or disabled (iGPU-only / hybrid-off mode, or disabled in Device Manager).";
      case Gs.Sleeping: return "No app needs the GPU, so Windows put it into deep sleep. It draws close to 0 W. The widget leaves it alone so it stays asleep.";
      case Gs.Unused: return "The GPU is awake but no app is using it, so it will fall asleep in a few seconds. Detailed readings pause so the widget doesn't keep it awake.";
      default: return nvMissing ? "The NVIDIA monitoring library (nvml.dll) wasn't found. Reinstalling the GPU driver fixes this." : "The NVIDIA driver didn't answer. The widget retries every few seconds.";
    }
  }
  string GpuWhyShort() {
    switch (gs) {
      case Gs.None: return "No NVIDIA GPU found.";
      case Gs.Off: return "The GPU is switched off" + (Vendor.Asus ? " (Eco mode)." : ".");
      case Gs.Sleeping: return "The GPU is asleep. It isn't read, so it stays asleep.";
      case Gs.Unused: return "Not read while no app is using the GPU, so it can fall asleep.";
      default: return GpuWhy();
    }
  }
  void VramFromWindows(Metric vr, string why) { // Windows' own counter: doesn't wake the GPU
    float ded = float.NaN; try { if (gDed != null) ded = gDed.NextValue() / 1073741824f; } catch { }
    if (float.IsNaN(ded)) { vr.Push(float.NaN); vr.None(why.Length > 0 ? why : "Windows didn't report the GPU memory."); return; }
    if (vramTot > 0) { vr.Push(ded / vramTot * 100); vr.Set(ded.ToString("0.0", CI) + " / " + vramTot.ToString("0", CI) + " GB", ded.ToString("0.0", CI) + " GB"); }
    else { vr.Push(float.NaN); vr.Set(ded.ToString("0.0", CI) + " GB", null); }
  }
  void SampleGpu() {
    UpdateGpuState();
    var gl = MK["gpu"]; var gp = MK["gpupwr"]; var gt = MK["gputemp"]; var gc = MK["gpuclk"]; var vr = MK["vram"]; var lm = MK["gpulim"];
    if (gs == Gs.Active && NvReady() && PollNvml(gl, gp, gt, gc, vr, lm)) return;
    if (gs == Gs.None && ExtGpu(gl, gp, gt, gc, vr, lm)) return;
    string w = GpuWhy(), ws = GpuWhyShort();
    switch (gs) {
      case Gs.Off: gl.Push(0); gl.State("Off", w); break;
      case Gs.Sleeping: gl.Push(0); gl.State("Sleeping", w); break;
      case Gs.Unused: gl.Push(0); gl.Set("0%", null); gl.Why = w; break;
      default: gl.Push(float.NaN); gl.None(w); break; // no GPU, or the driver didn't answer
    }
    if (gs == Gs.Off || gs == Gs.Sleeping) { gp.Push(0); gp.Set("0 W", null); gp.Why = ws; }
    else { gp.Push(float.NaN); gp.None(ws); }
    float lt = Vendor.Lenovo && (gs == Gs.Sleeping || gs == Gs.Unused) ? Lnv.Get(Lnv.GpuTemp) : -1; // Lenovo's EC reads it without waking the GPU
    if (lt > 0 && lt < 125) Temp(gt, lt, ws); else { gt.Push(float.NaN); gt.None(ws); }
    gc.Push(float.NaN); gc.None(ws);
    if (gs >= Gs.Sleeping) VramFromWindows(vr, ws); else { vr.Push(float.NaN); vr.None(ws); }
    lm.Push(float.NaN); lm.None(ws);
  }
  // no NVIDIA GPU (AMD / Intel graphics): take GPU readings from the fallback tool, if one is running
  bool ExtGpu(Metric gl, Metric gp, Metric gt, Metric gc, Metric vr, Metric lm) {
    float ld = Ext.GpuLoad(), tp = Ext.GpuTemp(), pw = Ext.GpuPower(), ck = Ext.GpuClock();
    if (float.IsNaN(ld) && float.IsNaN(tp) && float.IsNaN(pw) && float.IsNaN(ck)) return false;
    string src = Ext.Source, no = src + " doesn't report this for your GPU.";
    gl.Src = src; gp.Src = src; gt.Src = src; gc.Src = src;
    if (!float.IsNaN(ld)) { ld = Math.Min(100, ld); gl.Push(ld); gl.Set(ld.ToString("0", CI) + "%", null); } else { gl.Push(0); gl.Set("0%", null); }
    if (!float.IsNaN(pw)) { gpExtMax = Math.Max(gpExtMax, pw); gp.Push(pw * 100f / gpExtMax); gp.Track(pw); gp.Set(pw.ToString("0.0", CI) + " W", pw.ToString("0", CI) + " W"); MinMax(gp, " W"); }
    else { gp.Push(float.NaN); gp.None(no); }
    Temp(gt, float.IsNaN(tp) ? -1 : tp, no);
    if (!float.IsNaN(ck)) gpuClkMax = Math.Max(gpuClkMax, ck);
    Clock(gc, float.IsNaN(ck) ? -1 : ck, gpuClkMax, no);
    vr.Push(float.NaN); vr.None("VRAM is read for NVIDIA GPUs only.");
    lm.Push(float.NaN); lm.None("The limit reason is read for NVIDIA GPUs only.");
    return true;
  }
  float gpExtMax = 30f;
  void LogValues() {
    var sb = new StringBuilder("values:");
    foreach (var k in DefaultOrder) { var m = MK[k]; sb.Append("  " + k + "=" + m.Val + (m.Src.Length > 0 ? "[" + m.Src + "]" : "")); }
    sb.Append("  gpu-state=" + gs);
    Log.W(sb.ToString());
  }
  bool PollNvml(Metric gl, Metric gp, Metric gt, Metric gc, Metric vr, Metric lm) {
    Nvml.Util ut; int rc = Nvml.nvmlDeviceGetUtilizationRates(dev, out ut);
    if (rc != 0) { if (rc == 1 || rc == 9 || rc == 15 || rc == 16 || rc == 999) { NvClose(); nvRetry = DateTime.Now.AddSeconds(5); } return false; }
    gl.Push(ut.gpu); gl.Set(ut.gpu.ToString(CI) + "%", null);
    Nvml.Mem mem;
    if (Nvml.nvmlDeviceGetMemoryInfo(dev, out mem) == 0 && mem.total > 0) {
      double uu = mem.used / 1073741824.0, tt = mem.total / 1073741824.0; vramTot = (float)tt;
      vr.Push((float)(uu / tt * 100)); vr.Set(uu.ToString("0.0", CI) + " / " + tt.ToString("0", CI) + " GB", uu.ToString("0.0", CI) + " GB");
    } else VramFromWindows(vr, "");
    if ((DateTime.Now - nvLimT).TotalSeconds > 10) { uint l; if (Nvml.nvmlDeviceGetEnforcedPowerLimit(dev, out l) == 0 && l > 0) pLim = l / 1000f; nvLimT = DateTime.Now; }
    uint mw;
    if (Nvml.nvmlDeviceGetPowerUsage(dev, out mw) == 0) {
      float w = mw / 1000f, lim = pLim > 0 ? pLim : Math.Max(w, 100f);
      gp.Push(w / lim * 100); gp.Track(w);
      gp.Set(w.ToString("0", CI) + " / " + lim.ToString("0", CI) + " W", w.ToString("0", CI) + " W"); MinMax(gp, " W");
    } else { gp.Push(float.NaN); gp.None("The NVIDIA driver doesn't report power for this GPU."); }
    uint clk; Clock(gc, Nvml.nvmlDeviceGetClockInfo(dev, 0, out clk) == 0 ? (float)clk : -1f, gpuClkMax, "The NVIDIA driver didn't report the clock.");
    uint t; Temp(gt, Nvml.nvmlDeviceGetTemperature(dev, 0, out t) == 0 ? (float)t : -1f, "The NVIDIA driver didn't report the temperature.");
    ulong rs;
    if (Nvml.nvmlDeviceGetCurrentClocksThrottleReasons(dev, out rs) == 0) {
      string v, vs, why = ""; bool limited = true;
      if ((rs & 0x60) != 0) { v = "Thermal limit"; vs = "Thermal"; why = "The GPU is slowing down because it's hot. Better airflow or a stronger fan curve helps."; }
      else if ((rs & 0x80) != 0) { v = "Power brake"; vs = "Brake"; why = "Power is being cut from outside the GPU, usually because the charger can't supply enough or the laptop is on battery."; }
      else if ((rs & 0x4) != 0) { v = "Power limit"; vs = "Power"; why = "The GPU reached its power limit. Normal under heavy load; a higher performance mode raises the limit."; }
      else if ((rs & 0x8) != 0) { v = "HW slowdown"; vs = "HW slow"; why = "The hardware forced a slowdown to protect itself (temperature or power)."; }
      else { v = "Not limited"; vs = "None"; limited = false; }
      lm.Push(limited ? 100 : 0); lm.Set(v, vs); lm.Why = why;
    } else { lm.Push(float.NaN); lm.None("The NVIDIA driver doesn't report throttle reasons for this GPU."); }
    return true;
  }

  static string Rate(float b) {
    if (b < 1024 * 1024) return (b / 1024f).ToString("0", CI) + " KB/s";
    float mb = b / 1048576f; return (mb < 100 ? mb.ToString("0.0", CI) : mb.ToString("0", CI)) + " MB/s";
  }
  static string RateS(float b) {
    if (b < 1024 * 1024) return (b / 1024f).ToString("0", CI) + "K";
    float mb = b / 1048576f; return (mb < 100 ? mb.ToString("0.0", CI) : mb.ToString("0", CI)) + "M";
  }
  void SampleExtra() {
    // network: sum of all adapters, adapter list refreshed every 30 s
    if ((DateTime.Now - netScan).TotalSeconds > 30) {
      netScan = DateTime.Now;
      try {
        foreach (var p in netC) { p[0].Dispose(); p[1].Dispose(); } netC.Clear();
        foreach (var inst in new PerformanceCounterCategory("Network Interface").GetInstanceNames()) {
          var a = new PerformanceCounter("Network Interface", "Bytes Received/sec", inst); var b = new PerformanceCounter("Network Interface", "Bytes Sent/sec", inst);
          a.NextValue(); b.NextValue(); netC.Add(new[] { a, b });
        }
      } catch { }
    }
    float rx = 0, txb = 0; foreach (var p in netC) { try { rx += p[0].NextValue(); txb += p[1].NextValue(); } catch { } }
    var net = MK["net"]; net.PushRaw(rx, txb);
    net.Set("\u2193 " + Rate(rx) + "   \u2191 " + Rate(txb), "\u2193" + RateS(rx) + " \u2191" + RateS(txb));

    var dk = MK["disk"];
    if (dRead != null) {
      float r = 0, w = 0; try { r = dRead.NextValue(); w = dWrite.NextValue(); } catch { }
      dk.PushRaw(r, w); dk.Set("R " + Rate(r) + "   W " + Rate(w), "R " + RateS(r) + " W " + RateS(w));
    } else { dk.PushRaw(float.NaN, float.NaN); dk.None("Windows' disk counters are turned off on this PC."); }

    var sh = MK["gpushared"];
    float v = float.NaN; if (gs >= Gs.Sleeping && gShared != null) try { v = gShared.NextValue() / 1073741824f; } catch { }
    if (!float.IsNaN(v)) { sh.Push(v * 100f / Math.Max(1f, totalRamGB / 2f)); sh.Set(v.ToString("0.0", CI) + " GB", null); }
    else { sh.Push(float.NaN); sh.None(gs >= Gs.Sleeping ? "Windows didn't report the GPU's shared memory." : GpuWhyShort()); }

    var bt = MK["battery"]; var ps = SystemInformation.PowerStatus;
    if (ps.BatteryChargeStatus == BatteryChargeStatus.NoSystemBattery || ps.BatteryLifePercent > 1.01f) { bt.Push(float.NaN); bt.None("This PC has no battery."); bt.Sub = ""; bt.SubShort = ""; }
    else {
      float pct = ps.BatteryLifePercent * 100f; bt.Push(pct); bt.Set(pct.ToString("0", CI) + "%", null);
      if (batQ != null && (tick % 3 == 1 || bt.Sub.Length == 0)) {
        try {
          foreach (ManagementObject o in batQ.Get()) {
            int cr = Convert.ToInt32(o["ChargeRate"]), dr = Convert.ToInt32(o["DischargeRate"]), rem = Convert.ToInt32(o["RemainingCapacity"]);
            bool online = Convert.ToBoolean(o["PowerOnline"]);
            if (dr > 0 && !online) {
              float hrs = rem / (float)dr; int hh = (int)hrs, mm = (int)((hrs - hh) * 60); string wt = (dr / 1000f).ToString("0.0", CI);
              bt.Sub = "draining " + wt + " W   " + hh + "h " + mm.ToString("00") + "m left"; bt.SubShort = "\u2212" + wt + " W  " + hh + "h" + mm.ToString("00");
            } else if (cr > 0) { string wt = (cr / 1000f).ToString("0.0", CI); bt.Sub = "charging " + wt + " W"; bt.SubShort = "+" + wt + " W"; }
            else { bt.Sub = online ? "plugged in, not charging" : "on battery"; bt.SubShort = online ? "plugged in" : "on battery"; }
            break;
          }
        } catch { bt.Sub = bt.SubShort = ps.PowerLineStatus == PowerLineStatus.Online ? "plugged in" : "on battery"; }
      } else if (batQ == null) bt.Sub = bt.SubShort = ps.PowerLineStatus == PowerLineStatus.Online ? "plugged in" : "on battery";
    }
  }

  // ---- drawing ----
  public static GraphicsPath RR(RectangleF r, float rad) {
    var p = new GraphicsPath(); float d = Math.Max(0.5f, Math.Min(rad * 2, Math.Min(r.Width, r.Height)));
    p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
    p.CloseFigure(); return p;
  }

  protected override void OnPaint(PaintEventArgs e) {
    var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    g.Clear(th.Bg);
    DoLayout(); float u = U;
    foreach (var h in hits) {
      bool isDragged = edit && dragging && !dragFromTray && h.Key == dragKey;
      bool rowMM = RowMM(h.Row);
      DrawCard(g, MK[h.Key], h.R, isDragged, rowMM, h.ShortName, h.ShortVal);
      if (edit && !isDragged) DrawEditOverlay(g, h.R);
    }
    if (edit && Grid.Count == 0)
      using (var b = new SolidBrush(th.Label)) g.DrawString("Drag a card here from the tray below", fL, b, P * u, P * u);

    if (edit) { DrawDropIndicator(g); DrawBar(g); if (dragging) DrawGhost(g); }
    else {
      using (var gb = new SolidBrush(Color.FromArgb(90, th.Label))) { // resize grip hint
        float d = 2f * u, x0 = ClientSize.Width - 4 * u, y0 = ClientSize.Height - 4 * u;
        for (int a = 0; a < 3; a++) for (int b = 0; b <= a; b++) g.FillEllipse(gb, x0 - b * 4 * u - d / 2, y0 - (a - b) * 4 * u - d / 2, d, d);
      }
      if (hover) { // close-to-tray button
        var cr = CloseRect();
        using (var b = new SolidBrush(th.Light ? Color.FromArgb(225, 225, 225) : Color.FromArgb(70, 70, 70))) g.FillEllipse(b, cr);
        using (var pn = new Pen(th.Value, 1.4f * u)) {
          float q = cr.Width * 0.33f;
          g.DrawLine(pn, cr.X + q, cr.Y + q, cr.Right - q, cr.Bottom - q); g.DrawLine(pn, cr.Right - q, cr.Y + q, cr.X + q, cr.Bottom - q);
        }
      }
    }
    if (toast != null) DrawToast(g);
  }

  void DrawCard(Graphics g, Metric m, RectangleF card, bool faded, bool rowMM, bool shortName, bool shortVal) {
    float u = U;
    using (var cardB = new SolidBrush(faded ? th.Bg : th.Card)) using (var bordP = new Pen(faded ? th.Accent : th.Border, 1f)) using (var path = RR(card, 6 * u)) { g.FillPath(cardB, path); g.DrawPath(bordP, path); }
    if (faded) return;
    Color c = CardColor(m);
    float xr = edit ? 18 * u : 0, tx = card.X + CPX * u, inner = card.Width - 2 * CPX * u - xr, sp = 6 * u;
    // full name + full value, else short name, else short value
    string name = shortName ? m.Short : m.Name, val = shortVal && m.VShort != null ? m.VShort : m.Val; float vw = Meas(val, fV), nw = Meas(name, fL);
    if (nw + sp + vw > inner && name != m.Short) { name = m.Short; nw = Meas(name, fL); }
    if (nw + sp + vw > inner && m.VShort != null && val != m.VShort) { val = m.VShort; vw = Meas(val, fV); }
    float block = hH + (level >= 1 && rowMM ? sH : 0);
    float ty = level == 2 ? card.Y + CPT * u : card.Y + Math.Max(1f, (card.Height - 2.5f * u - block) / 2);
    using (var lb = new SolidBrush(th.Label)) using (var vb = new SolidBrush(m.Dim ? th.Label : th.Value)) {
      g.DrawString(name, fL, lb, new RectangleF(tx, ty + (ascV - ascL), Math.Max(1, inner - vw - sp + 3 * u), hH), sfEll);
      g.DrawString(val, fV, vb, card.Right - CPX * u - xr - vw, ty);
      if (level >= 1 && m.MM && m.Sub.Length > 0) {
        string sub = m.Sub; if (Meas(sub, fS) > inner + xr && m.SubShort.Length > 0) sub = m.SubShort;
        g.DrawString(sub, fS, lb, new RectangleF(tx, ty + hH, inner + xr, sH + 1), sfEll);
      }
    }
    if (level == 2) {
      float top = card.Y + CPT * u + hH + (m.MM ? sH : 0) + GG * u, bottom = card.Bottom - CPB * u;
      if (bottom - top >= 3) DrawGraph(g, m, new RectangleF(tx, top, card.Width - 2 * CPX * u, bottom - top), c, u);
    } else DrawLevelBar(g, m, card, c, u);
  }

  float ChartMax(Metric m) {
    float mx = m.Floor;
    foreach (var v in m.H) if (!float.IsNaN(v)) mx = Math.Max(mx, v);
    if (m.H2 != null) foreach (var v in m.H2) if (!float.IsNaN(v)) mx = Math.Max(mx, v);
    return mx * 1.1f;
  }
  // graphs hidden: a thin bar along the bottom keeps the card's color and shows the current level
  void DrawLevelBar(Graphics g, Metric m, RectangleF card, Color c, float u) {
    float v = m.H[m.H.Length - 1], full = m.Auto ? ChartMax(m) : 100f;
    if (m.Auto && m.H2 != null) { float v2 = m.H2[m.H2.Length - 1]; if (!float.IsNaN(v2)) v = float.IsNaN(v) ? v2 : Math.Max(v, v2); }
    float bh = Math.Max(2f, 2.2f * u), x0 = card.X + CPX * u, w = card.Width - 2 * CPX * u, y0 = card.Bottom - 2.5f * u - bh * 0.5f;
    using (var tb = new SolidBrush(th.Grid)) using (var p = RR(new RectangleF(x0, y0, w, bh), bh / 2)) g.FillPath(tb, p);
    if (float.IsNaN(v)) return;
    float fw = w * Clamp01(v / full); if (fw < bh) return;
    using (Brush fb = UsesHeat(m) ? (Brush)HeatBrush(m, new PointF(x0 - 1, 0), new PointF(x0 + w + 1, 0), 0, full, 255, 255) : new SolidBrush(c))
    using (var p = RR(new RectangleF(x0, y0, fw, bh), bh / 2)) g.FillPath(fb, p);
  }

  void DrawGraph(Graphics g, Metric m, RectangleF r, Color c, float u) {
    using (var gp = new Pen(th.Grid, 1f)) { g.DrawLine(gp, r.Left, r.Top + r.Height / 2, r.Right, r.Top + r.Height / 2); g.DrawLine(gp, r.Left, r.Bottom, r.Right, r.Bottom); }
    float scale = m.Auto ? ChartMax(m) : 100f;
    Brush line, fill, line2;
    if (UsesHeat(m)) { // the color follows the value: low parts of the line are cyan, high parts red
      line = ChartHeat(m, r, scale, 255, 255, u); fill = ChartHeat(m, r, scale, 12, 120, u); line2 = ChartHeat(m, r, scale, 200, 200, u);
    } else {
      line = new SolidBrush(c);
      fill = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2), Color.FromArgb(120, c), Color.FromArgb(12, c), LinearGradientMode.Vertical);
      line2 = new SolidBrush(Color.FromArgb(230, (c.R + th.Value.R) / 2, (c.G + th.Value.G) / 2, (c.B + th.Value.B) / 2)); // upload / write: lighter tint
    }
    Series(g, m.H, r, scale, line, fill, 1.6f * u, false);
    if (m.H2 != null) Series(g, m.H2, r, scale, line2, null, 1.2f * u, true); // second series: thin dashed line
    line.Dispose(); fill.Dispose(); line2.Dispose();
  }
  // draws one series; NaN values (no reading) leave a gap
  void Series(Graphics g, float[] h, RectangleF r, float scale, Brush line, Brush lg, float width, bool dashed) {
    int n = h.Length; float step = r.Width / (n - 1);
    using (var pn = new Pen(line, width)) {
      pn.LineJoin = LineJoin.Round; if (dashed) pn.DashStyle = DashStyle.Dash;
      int i = 0;
      while (i < n) {
        while (i < n && float.IsNaN(h[i])) i++;
        int a = i; while (i < n && !float.IsNaN(h[i])) i++;
        if (i == a) break;
        var pts = new List<PointF>(i - a + 3);
        for (int k = a; k < i; k++) pts.Add(new PointF(r.Left + step * k, r.Bottom - r.Height * Math.Max(0f, Math.Min(1f, h[k] / scale))));
        if (pts.Count == 1) { var p0 = pts[0]; if (a == n - 1) pts.Insert(0, new PointF(p0.X - step * 0.8f, p0.Y)); else pts.Add(new PointF(p0.X + step * 0.8f, p0.Y)); }
        if (lg != null) {
          var poly = new List<PointF>(pts); poly.Add(new PointF(pts[pts.Count - 1].X, r.Bottom)); poly.Add(new PointF(pts[0].X, r.Bottom));
          g.FillPolygon(lg, poly.ToArray());
        }
        g.DrawLines(pn, pts.ToArray());
      }
    }
  }

  void DrawEditOverlay(Graphics g, RectangleF rc) {
    float u = U;
    using (var pn = new Pen(Color.FromArgb(170, th.Accent), 1.5f * u) { DashStyle = DashStyle.Dash })
    using (var path = RR(rc, 6 * u)) g.DrawPath(pn, path);
    var x = XRect(rc);
    using (var b = new SolidBrush(th.Light ? Color.FromArgb(225, 225, 225) : Color.FromArgb(75, 75, 75))) g.FillEllipse(b, x);
    using (var pn = new Pen(th.Value, 1.3f * u)) { float q = x.Width * 0.32f; g.DrawLine(pn, x.X + q, x.Y + q, x.Right - q, x.Bottom - q); g.DrawLine(pn, x.Right - q, x.Y + q, x.X + q, x.Bottom - q); }
  }

  void DrawDropIndicator(Graphics g) {
    if (!dragging) return;
    float u = U, gap = GAP * u;
    if (dropSwap != null) { // highlight the card that will be swapped / replaced
      foreach (var h in hits) if (h.Key == dropSwap) {
        using (var b = new SolidBrush(Color.FromArgb(55, th.Accent))) using (var pn = new Pen(th.Accent, 2.5f * u)) using (var path = RR(h.R, 6 * u)) { g.FillPath(b, path); g.DrawPath(pn, path); }
        string t = dragFromTray ? "Replace" : "Swap"; var sz = g.MeasureString(t, fV);
        var pr = new RectangleF(h.R.X + (h.R.Width - sz.Width - 14 * u) / 2, h.R.Y + (h.R.Height - sz.Height - 4 * u) / 2, sz.Width + 14 * u, sz.Height + 4 * u);
        using (var b = new SolidBrush(th.Accent)) using (var path = RR(pr, pr.Height / 2)) g.FillPath(b, path);
        using (var b = new SolidBrush(Lum(th.Accent) > 150 ? Color.Black : Color.White)) g.DrawString(t, fV, b, pr.X + 7 * u, pr.Y + 2 * u);
      }
      return;
    }
    if (dropRemove || dropRow < 0) return;
    using (var pn = new Pen(th.Accent, 3f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
      int n = rowRects.Count;
      if (dropNewRow) {
        float yy = n == 0 ? P * u : dropRow <= 0 ? rowRects[0].Top - gap / 2 : dropRow >= n ? rowRects[n - 1].Bottom + gap / 2 : (rowRects[dropRow - 1].Bottom + rowRects[dropRow].Top) / 2;
        yy = Math.Max(2 * u, Math.Min(BarTop - 2 * u, yy));
        g.DrawLine(pn, P * u, yy, ClientSize.Width - P * u, yy);
      } else {
        var row = hits.FindAll(h => h.Row == dropRow);
        if (row.Count == 0) return;
        float xx = dropIdx <= 0 ? row[0].R.Left - gap / 2 : dropIdx >= row.Count ? row[row.Count - 1].R.Right + gap / 2 : (row[dropIdx - 1].R.Right + row[dropIdx].R.Left) / 2;
        xx = Math.Max(2 * u, Math.Min(ClientSize.Width - 2 * u, xx));
        g.DrawLine(pn, xx, rowRects[dropRow].Top, xx, rowRects[dropRow].Bottom);
      }
    }
  }

  void DrawGhost(Graphics g) {
    float u = U; var m = MK[dragKey]; float w = Meas(m.Name, fL) + 28 * u, h = hH + 12 * u;
    var r = new RectangleF(dragPt.X - w / 2, dragPt.Y - h / 2, w, h);
    using (var b = new SolidBrush(Color.FromArgb(220, th.Card))) using (var pn = new Pen(th.Accent, 1.5f * u)) using (var path = RR(r, 6 * u)) { g.FillPath(b, path); g.DrawPath(pn, path); }
    using (var tb = new SolidBrush(th.Value)) { var sz = g.MeasureString(m.Name, fL); g.DrawString(m.Name, fL, tb, r.X + (w - sz.Width) / 2, r.Y + (h - sz.Height) / 2); }
  }

  void DrawBar(Graphics g) {
    float u = U, top = BarTop;
    var barRect = new RectangleF(0, top, ClientSize.Width, editBarH);
    bool hot = dragging && dropRemove;
    using (var b = new SolidBrush(hot ? Color.FromArgb(60, 200, 60, 60) : th.Card)) g.FillRectangle(b, barRect);
    using (var pn = new Pen(hot ? Color.FromArgb(220, 90, 90) : th.Border, 1f)) g.DrawLine(pn, 0, top, ClientSize.Width, top);
    using (var f = new Font("Segoe UI", 10f * u, FontStyle.Regular, GraphicsUnit.Pixel)) using (var hf = new Font("Segoe UI", 9f * u, FontStyle.Regular, GraphicsUnit.Pixel))
    using (var lb = new SolidBrush(th.Label)) using (var vb = new SolidBrush(th.Value)) {
      float pad = 8 * u, chipH = doneRect.Height;
      var hs = g.MeasureString("Hidden:", f);
      g.DrawString("Hidden:", f, lb, pad, top + pad + (chipH - hs.Height) / 2);
      if (chips.Count == 0) g.DrawString("none", f, lb, pad + Meas("Hidden: ", f), top + pad + (chipH - hs.Height) / 2);
      foreach (var c in chips) {
        var r = new RectangleF(c.Value.X, c.Value.Y + top, c.Value.Width, c.Value.Height);
        using (var cb = new SolidBrush(th.Bg)) using (var pn = new Pen(th.Border, 1f)) using (var path = RR(r, r.Height / 2)) { g.FillPath(cb, path); g.DrawPath(pn, path); }
        var sz = g.MeasureString("+ " + MK[c.Key].Long, f);
        g.DrawString("+ " + MK[c.Key].Long, f, vb, r.X + (r.Width - sz.Width) / 2, r.Y + (r.Height - sz.Height) / 2);
      }
      var d = new RectangleF(doneRect.X, doneRect.Y + top, doneRect.Width, doneRect.Height);
      using (var db = new SolidBrush(th.Accent)) using (var path = RR(d, 5 * u)) g.FillPath(db, path);
      using (var fb = new SolidBrush(Lum(th.Accent) > 150 ? Color.Black : Color.White)) { var sz = g.MeasureString("Done", f); g.DrawString("Done", f, fb, d.X + (d.Width - sz.Width) / 2, d.Y + (d.Height - sz.Height) / 2); }
      var hr = new RectangleF(pad, top + editBarH - hintH - 5 * u, ClientSize.Width - 2 * pad, hintH + 2 * u);
      string dt = DragText();
      if (dt != null) using (var ab = new SolidBrush(th.Value)) using (var bf = new Font("Segoe UI Semibold", 9.5f * u, FontStyle.Regular, GraphicsUnit.Pixel)) g.DrawString(dt, bf, ab, hr);
      else g.DrawString(EditHint, hf, lb, hr);
    }
  }

  void DrawToast(Graphics g) {
    float u = U;
    using (var f = new Font("Segoe UI Semibold", 12f * u, FontStyle.Regular, GraphicsUnit.Pixel)) {
      var sz = g.MeasureString(toast, f); float w = sz.Width + 20 * u, h = sz.Height + 8 * u, ht = ClientSize.Height - editBarH;
      var r = new RectangleF((ClientSize.Width - w) / 2, (ht - h) / 2, w, h);
      using (var p = RR(r, h / 2)) using (var b = new SolidBrush(Color.FromArgb(240, th.Accent))) g.FillPath(b, p);
      using (var b = new SolidBrush(Lum(th.Accent) > 150 ? Color.Black : Color.White)) g.DrawString(toast, f, b, r.X + 10 * u, r.Y + 4 * u);
    }
  }
  // ---- About ----
  Form about;
  void ShowAbout() {
    HideTip();
    if (about != null && !about.IsDisposed) { about.Activate(); return; }
    float k = dpiS;
    var f = new Form { Text = "About " + App.Name, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                       StartPosition = FormStartPosition.Manual, BackColor = th.Bg, TopMost = TopMost, AutoScaleMode = AutoScaleMode.None, Font = new Font("Segoe UI", 9.5f) };
    try { f.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
    f.HandleCreated += (s, e) => { try { int d = th.Light ? 0 : 1; Native.DwmSetWindowAttribute(f.Handle, 20, ref d, 4); int r = 2; Native.DwmSetWindowAttribute(f.Handle, 33, ref r, 4); } catch { } };
    int pad = (int)(22 * k), w = (int)(420 * k), y = pad;
    Func<string, float, FontStyle, Color, Label> add = (text, size, style, col) => {
      var l = new Label { Text = text, AutoSize = false, Width = w - 2 * pad, Left = pad, Top = y, ForeColor = col, BackColor = th.Bg, Font = new Font(size >= 14 ? "Segoe UI Semibold" : "Segoe UI", size, style) };
      l.Height = TextRenderer.MeasureText(text, l.Font, new Size(l.Width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height + 4; // Labels draw with GDI, so measure with GDI
      f.Controls.Add(l); y = l.Bottom + (int)(6 * k); return l;
    };
    Func<string, string, LinkLabel> link = (text, url) => {
      var l = new LinkLabel { Text = text, AutoSize = true, Left = pad, Top = y, BackColor = th.Bg, LinkColor = th.Accent, ActiveLinkColor = th.Accent, VisitedLinkColor = th.Accent, LinkBehavior = LinkBehavior.HoverUnderline };
      l.LinkClicked += (s, e) => { try { Process.Start(url); } catch { } };
      f.Controls.Add(l); y = l.Bottom + (int)(4 * k); return l;
    };
    var logo = new PictureBox { Left = pad, Top = y, Width = (int)(44 * k), Height = (int)(44 * k), SizeMode = PictureBoxSizeMode.Zoom, BackColor = th.Bg };
    try { logo.Image = Icon.ExtractAssociatedIcon(Application.ExecutablePath).ToBitmap(); } catch { }
    f.Controls.Add(logo);
    var t1 = new Label { Text = App.Name, AutoSize = true, Left = logo.Right + (int)(12 * k), Top = y - (int)(2 * k), ForeColor = th.Value, BackColor = th.Bg, Font = new Font("Segoe UI Semibold", 18f) };
    var t2 = new Label { Text = "Version " + App.Version + "  \u00B7  by " + App.Author, AutoSize = true, Left = t1.Left, ForeColor = th.Label, BackColor = th.Bg };
    f.Controls.Add(t1); f.Controls.Add(t2); t2.Top = t1.Bottom;
    y = Math.Max(logo.Bottom, t2.Bottom) + (int)(16 * k);
    add("A small, always-on-top hardware monitor for Windows laptops. Watch CPU and GPU load, power, temperatures, clocks, fans, RAM and VRAM, network, disk and battery while you game or run AI models.", 9.5f, FontStyle.Regular, th.Value);
    add("It never wakes a sleeping NVIDIA GPU: the driver is only asked for readings while an app is already using the GPU. Fan and CPU temperature readings come from the laptop's own controller (ASUS ATK ACPI, Lenovo GameZone WMI).", 9f, FontStyle.Regular, th.Label);
    add("On other PCs, missing readings can come from LibreHardwareMonitor or HWiNFO (Shared Memory Support) if one of them is running. Problems? Right-click \u2192 Diagnostics \u2192 Save diagnostics report, and attach the file to an issue.", 9f, FontStyle.Regular, th.Label);
    add("No internet access, no telemetry, no ads. Settings are kept in hwwidget.cfg next to the program.", 9f, FontStyle.Regular, th.Label);
    y += (int)(4 * k);
    link("Source code and releases on GitHub", App.Repo);
    link("Report a problem or suggest a feature", App.Repo + "/issues");
    link("License: GNU GPL v3.0 or later", "https://www.gnu.org/licenses/gpl-3.0.html");
    y += (int)(6 * k);
    add("Copyright \u00A9 2026 " + App.Author + ". Free software: you may share and change it under the GPL. It comes with no warranty.", 8.5f, FontStyle.Regular, th.Label);
    var ok = new Button { Text = "Close", Width = (int)(96 * k), Height = (int)(30 * k), FlatStyle = FlatStyle.Flat, BackColor = th.Accent, ForeColor = Lum(th.Accent) > 150 ? Color.Black : Color.White, DialogResult = DialogResult.OK };
    ok.FlatAppearance.BorderSize = 0; ok.Left = w - pad - ok.Width; ok.Top = y + (int)(8 * k);
    f.Controls.Add(ok); f.AcceptButton = ok; f.CancelButton = ok;
    f.ClientSize = new Size(w, ok.Bottom + pad);
    var scr = Screen.FromControl(this).WorkingArea;
    f.Location = new Point(Math.Max(scr.Left, Math.Min(scr.Right - f.Width, Left + Width / 2 - f.Width / 2)), Math.Max(scr.Top, Math.Min(scr.Bottom - f.Height, Top + 40)));
    about = f; f.FormClosed += (s, e) => { about = null; };
    f.Show(this);
  }

  [STAThread] static void Main(string[] args) {
    bool noElevate = false;
    foreach (var a in args) {
      if (a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) StartMin = true;
      if (a.Equals("--noelevate", StringComparison.OrdinalIgnoreCase)) noElevate = true;
      if (a.Equals("--debug", StringComparison.OrdinalIgnoreCase)) { Log.On = true; debugArg = true; }
      if (a.StartsWith("--report", StringComparison.OrdinalIgnoreCase)) { ReportPath = a.Length > 9 ? a.Substring(9).Trim('"') : ""; StartMin = true; }
    }
    System.Threading.Mutex mx = null; bool created = true;
    if (ReportPath == null) try { mx = new System.Threading.Mutex(true, "HWWidget_SingleInstance", out created); }
    catch { mx = null; created = false; } // an admin instance owns it
    if (ReportPath == null && !created) { IntPtr h = Native.FindWindow(null, "HW Widget"); if (h != IntPtr.Zero) Native.PostMessage(h, 0x8001, IntPtr.Zero, IntPtr.Zero); return; }
    Vendor.Detect();
    if (Vendor.Lenovo && !Vendor.IsAdmin() && !noElevate && ReportPath == null) { // Lenovo sensors need admin: relaunch elevated once
      mx.ReleaseMutex(); mx.Dispose();
      try {
        Process.Start(new ProcessStartInfo(Application.ExecutablePath, (StartMin ? "--minimized " : "") + (debugArg ? "--debug " : "") + "--noelevate") { Verb = "runas", UseShellExecute = true });
        return;
      } catch { mx = new System.Threading.Mutex(true, "HWWidget_SingleInstance", out created); } // UAC declined: run without fan/temp sensors
    }
    try { Native.SetProcessDPIAware(); } catch { }
    Log.Init(Path.GetDirectoryName(Application.ExecutablePath));
    // crashes are always written to the log, even with debug logging off
    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
    Application.ThreadException += (s, e) => { bool o = Log.On; Log.On = true; Log.Ex("UI thread", e.Exception); Log.On = o; };
    AppDomain.CurrentDomain.UnhandledException += (s, e) => { Log.On = true; Log.W("CRASH: " + e.ExceptionObject); };
    Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
    Application.Run(new W()); Atk.Close(); GC.KeepAlive(mx);
  }
}
// ---- fallback sensors: LibreHardwareMonitor / OpenHardwareMonitor (WMI) or HWiNFO (shared memory) ----
// Used only for readings the built-in readers can't get on this PC. Nothing is installed or started:
// if one of these tools is running, its readings are picked up. Order: LibreHardwareMonitor, OpenHardwareMonitor, HWiNFO.
class ExtR { public string Dev, Kind, Label; public float V; } // Dev: cpu / gpu / other; Kind: temp / fan / power / load / clock
static class Ext {
  public static string Source = "";                 // name of the tool in use, "" = none found
  static List<ExtR> rs = new List<ExtR>();
  static DateTime scanT = DateTime.MinValue, readT = DateTime.MinValue;
  static string lastErr = "";
  public static string Status() {
    if (Source.Length > 0) return Source + " (" + rs.Count + " readings)";
    return "none running" + (lastErr.Length > 0 ? " (" + lastErr + ")" : "");
  }
  public static List<ExtR> All() { Refresh(); return rs; }
  // read at most once per second; look for a source again every 15 s while none is found
  public static void Refresh() {
    if ((DateTime.Now - readT).TotalMilliseconds < 800) return;
    readT = DateTime.Now;
    if (Source.Length == 0 && (DateTime.Now - scanT).TotalSeconds < 15) return;
    scanT = DateTime.Now;
    var n = new List<ExtR>(); string src = "";
    if (Wmi(@"root\LibreHardwareMonitor", n)) src = "LibreHardwareMonitor";
    else if (Wmi(@"root\OpenHardwareMonitor", n)) src = "OpenHardwareMonitor";
    else if (Hwinfo(n)) src = "HWiNFO";
    if (src != Source) Log.W("fallback sensor source: " + (src.Length > 0 ? src + ", " + n.Count + " readings" : "none") + (lastErr.Length > 0 ? " (" + lastErr + ")" : ""));
    if (src != Source && src.Length > 0 && Log.On) foreach (var r in n) Log.W("  " + r.Dev + " " + r.Kind + " '" + r.Label + "' = " + r.V.ToString("0.##", CultureInfo.InvariantCulture));
    Source = src; rs = n;
  }

  static bool Wmi(string ns, List<ExtR> o) {
    try {
      var scope = new ManagementScope(ns); scope.Connect();
      using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name, SensorType, Value, Parent FROM Sensor"))) {
        foreach (ManagementObject m in s.Get()) {
          string ty = (m["SensorType"] as string) ?? "", par = ((m["Parent"] as string) ?? "").ToLowerInvariant(), kind = null;
          if (ty == "Temperature") kind = "temp"; else if (ty == "Fan") kind = "fan"; else if (ty == "Power") kind = "power"; else if (ty == "Load") kind = "load"; else if (ty == "Clock") kind = "clock";
          if (kind == null || m["Value"] == null) continue;
          string dev = par.Contains("cpu") ? "cpu" : par.Contains("gpu") ? "gpu" : "other";
          o.Add(new ExtR { Dev = dev, Kind = kind, Label = (m["Name"] as string) ?? "", V = Convert.ToSingle(m["Value"]) });
        }
      }
      return o.Count > 0;
    } catch (Exception e) { if (!(e is ManagementException)) lastErr = e.GetType().Name; o.Clear(); return false; }
  }

  // HWiNFO "Shared Memory Support" (Settings). In the free version it switches itself off after 12 hours.
  static bool Hwinfo(List<ExtR> o) {
    try {
      using (var mm = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting("Global\\HWiNFO_SENS_SM2", System.IO.MemoryMappedFiles.MemoryMappedFileRights.Read))
      using (var v = mm.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read)) {
        if (v.ReadUInt32(0) != 0x53695748) { lastErr = "HWiNFO shared memory is off"; return false; } // "HWiS"; "DEAD" when switched off
        uint sOff = v.ReadUInt32(20), sSize = v.ReadUInt32(24), sNum = v.ReadUInt32(28), rOff = v.ReadUInt32(32), rSize = v.ReadUInt32(36), rNum = v.ReadUInt32(40);
        if (sNum > 4096 || rNum > 65536) return false;
        var names = new string[sNum];
        for (uint i = 0; i < sNum; i++) names[i] = Str(v, sOff + i * sSize + 8, 128);
        for (uint i = 0; i < rNum; i++) {
          long b = rOff + i * rSize; uint t = v.ReadUInt32(b), si = v.ReadUInt32(b + 4);
          string kind = t == 1 ? "temp" : t == 3 ? "fan" : t == 5 ? "power" : t == 6 ? "clock" : t == 7 ? "load" : null;
          if (kind == null) continue;
          string sn = si < sNum ? names[si].ToLowerInvariant() : "", label = Str(v, b + 12, 128);
          string dev = sn.StartsWith("cpu") ? "cpu" : sn.StartsWith("gpu") ? "gpu" : "other";
          o.Add(new ExtR { Dev = dev, Kind = kind, Label = label, V = (float)v.ReadDouble(b + 284) });
        }
      }
      return o.Count > 0;
    } catch (FileNotFoundException) { return false; }
    catch (Exception e) { lastErr = "HWiNFO: " + e.GetType().Name; o.Clear(); return false; }
  }
  static string Str(System.IO.MemoryMappedFiles.MemoryMappedViewAccessor v, long at, int max) {
    var b = new byte[max]; v.ReadArray(at, b, 0, max); int n = Array.IndexOf(b, (byte)0); if (n < 0) n = max;
    return Encoding.Default.GetString(b, 0, n);
  }

  // first reading whose label contains one of the words, tried in order; dev "" = any device
  public static float Find(string dev, string kind, params string[] words) {
    var all = All(); if (all.Count == 0) return float.NaN;
    foreach (var w in words) foreach (var r in all)
      if (r.Kind == kind && (dev.Length == 0 || r.Dev == dev) && r.Label.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 && !float.IsNaN(r.V) && r.V > 0) return r.V;
    return float.NaN;
  }
  public static float CpuTemp() {
    float t = Find("cpu", "temp", "CPU Package", "Tctl/Tdie", "Tdie", "Tctl", "Core Max", "CPU Die", "Core (", "Package", "Core");
    return float.IsNaN(t) ? Find("", "temp", "CPU Package", "CPU") : t;
  }
  public static float CpuPower() { return Find("cpu", "power", "CPU Package Power", "Package", "CPU Cores", "CPU"); }
  public static float CpuFan() {
    float f = Find("", "fan", "CPU", "Processor");
    if (!float.IsNaN(f)) return f;
    foreach (var r in All()) if (r.Kind == "fan" && r.Dev == "other" && r.V > 0 && r.Label.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) < 0) return r.V; // first board fan
    return float.NaN;
  }
  public static float GpuFan() { return Find("", "fan", "GPU"); }
  public static float GpuTemp() { return Find("gpu", "temp", "GPU Temperature", "GPU Core", "Edge", "GPU"); }
  public static float GpuLoad() { return Find("gpu", "load", "GPU Core Load", "GPU Utilization", "GPU Core", "GPU D3D Usage", "D3D 3D", "GPU"); }
  public static float GpuPower() { return Find("gpu", "power", "GPU Power", "Total Board Power", "GPU Package", "GPU ASIC Power", "GPU"); }
  public static float GpuClock() { return Find("gpu", "clock", "GPU Clock", "GPU Core", "GPU"); }
}

// ---- debug log: turned on from the menu (Debug logging) or with --debug; kept next to the settings ----
static class Log {
  public static bool On; public static string PathName;
  static readonly object lk = new object();
  public static void Init(string dir) { PathName = Path.Combine(dir, "hwwidget-debug.log"); }
  public static void W(string s) {
    if (!On || PathName == null) return;
    lock (lk) {
      try {
        var fi = new FileInfo(PathName);
        if (fi.Exists && fi.Length > 4 * 1024 * 1024) { File.Copy(PathName, PathName + ".old", true); File.Delete(PathName); }
        File.AppendAllText(PathName, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + s + "\r\n");
      } catch { }
    }
  }
  public static void Ex(string where, Exception e) { W("ERROR in " + where + ": " + e); }
  // a description of this PC that helps fix problems on machines we can't test on
  public static string Env() {
    var sb = new StringBuilder();
    sb.Append(App.Name + " " + App.Version + "  exe: " + Application.ExecutablePath + "\r\n");
    try { using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) sb.Append("Windows: " + (Convert.ToInt32(k.GetValue("CurrentBuild")) >= 22000 ? ((string)k.GetValue("ProductName")).Replace("Windows 10", "Windows 11") : k.GetValue("ProductName")) + " " + k.GetValue("DisplayVersion") + " build " + k.GetValue("CurrentBuild") + "." + k.GetValue("UBR") + (Environment.Is64BitOperatingSystem ? " x64" : " x86") + "\r\n"); } catch { }
    try { using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full")) sb.Append(".NET Framework release: " + k.GetValue("Release") + "  CLR " + Environment.Version + "\r\n"); } catch { }
    try { using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS")) sb.Append("PC: " + k.GetValue("SystemManufacturer") + " / " + k.GetValue("SystemProductName") + " / board " + k.GetValue("BaseBoardManufacturer") + " " + k.GetValue("BaseBoardProduct") + " / BIOS " + k.GetValue("BIOSVersion") + "\r\n"); } catch { }
    try { using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")) sb.Append("CPU: " + ((k.GetValue("ProcessorNameString") as string) ?? "").Trim() + "  (" + Environment.ProcessorCount + " threads)\r\n"); } catch { }
    try { using (var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, PNPDeviceID FROM Win32_VideoController")) foreach (ManagementObject o in s.Get()) sb.Append("GPU: " + o["Name"] + "  driver " + o["DriverVersion"] + "  " + o["PNPDeviceID"] + "\r\n"); } catch (Exception e) { sb.Append("GPU query failed: " + e.Message + "\r\n"); }
    try { var ps = SystemInformation.PowerStatus; sb.Append("Battery: " + ps.BatteryChargeStatus + ", AC " + ps.PowerLineStatus + "\r\n"); } catch { }
    sb.Append("Vendor detected: " + (Vendor.Asus ? "ASUS" : Vendor.Lenovo ? "Lenovo" : "other") + "  admin: " + Vendor.IsAdmin() + "\r\n");
    try { foreach (var sc in Screen.AllScreens) sb.Append("Screen: " + sc.Bounds + (sc.Primary ? " primary" : "") + "\r\n"); } catch { }
    return sb.ToString();
  }
}

static class Themes {
  public static Theme Load() {
    var t = new Theme();
    try { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) if (k != null) t.Light = Convert.ToInt32(k.GetValue("AppsUseLightTheme", 0)) == 1; } catch { }
    Color acc = Color.FromArgb(0, 120, 212); bool got = false;
    try {
      using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent")) {
        byte[] b = k == null ? null : k.GetValue("AccentPalette") as byte[];
        if (b != null && b.Length >= 32) { int i = (t.Light ? 4 : 1) * 4; acc = Color.FromArgb(b[i], b[i + 1], b[i + 2]); got = true; }
      }
    } catch { }
    if (!got) try {
      using (var d = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM")) {
        if (d != null) { int v = Convert.ToInt32(d.GetValue("AccentColor", 0)); acc = Color.FromArgb(v & 0xFF, (v >> 8) & 0xFF, (v >> 16) & 0xFF); }
      }
    } catch { }
    t.Accent = acc;
    if (t.Light) { t.Bg = Color.FromArgb(243, 243, 243); t.Card = Color.FromArgb(251, 251, 251); t.Border = Color.FromArgb(229, 229, 229); t.Label = Color.FromArgb(96, 96, 96); t.Value = Color.FromArgb(26, 26, 26); t.Grid = Color.FromArgb(234, 234, 234); }
    else { t.Bg = Color.FromArgb(32, 32, 32); t.Card = Color.FromArgb(43, 43, 43); t.Border = Color.FromArgb(58, 58, 58); t.Label = Color.FromArgb(170, 170, 170); t.Value = Color.FromArgb(255, 255, 255); t.Grid = Color.FromArgb(56, 56, 56); }
    return t;
  }
}

