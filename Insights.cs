using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCMonitor;

// ===================================================================== NVML

/// <summary>
/// NVIDIA's management library (nvml.dll ships with the driver). Used for the one thing the sensor
/// library doesn't give: why the GPU isn't boosting higher right now. Works without admin.
/// </summary>
public static partial class Nvml
{
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrentClocksEventReasons(IntPtr dev, out ulong reasons);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr dev, out ulong reasons);
    [DllImport("nvml.dll")] static extern int nvmlSystemGetDriverVersion(byte[] buf, uint len);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr dev, out uint milliwatts);

    public const ulong Idle = 0x1, AppClocks = 0x2, SwPower = 0x4, HwSlowdown = 0x8, SyncBoost = 0x10,
                       SwThermal = 0x20, HwThermal = 0x40, PowerBrake = 0x80, DisplayClock = 0x100;

    static bool _tried, _ok, _oldApi;
    static IntPtr _dev;


    static readonly object InitLock = new();

    /// <summary>
    /// Opens NVML once (thread-safe). With more than one NVIDIA GPU it uses the one with the most memory, which is the
    /// gaming card rather than a small second card for extra screens.
    /// </summary>
    static bool Ready()
    {
        lock (InitLock)
        {
            if (_tried) return _ok;
            _tried = true;
            try
            {
                if (nvmlInit_v2() != 0 || nvmlDeviceGetCount_v2(out uint n) != 0 || n == 0) return false;
                ulong best = 0;
                for (uint i = 0; i < n; i++)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(i, out var d) != 0) continue;
                    ulong total = 0;
                    try { if (nvmlDeviceGetMemoryInfo(d, out var m) == 0) total = m.Total; } catch (Exception e) { Note(e); }
                    if (!_ok || total > best) { _dev = d; best = total; _ok = true; }
                }
                GpuCount = (int)n;
            }
            catch (Exception e) { Note(e); _ok = false; } // no NVIDIA driver
            return _ok;
        }
    }

    public static int GpuCount { get; private set; }

    /// <summary>NVML functions this driver doesn't have (a newer feature on an old driver, or a removed one).</summary>
    public static readonly HashSet<string> Missing = new();

    /// <summary>"Function missing" is worth telling the user about; "no NVIDIA driver at all" isn't.</summary>
    static void Note(Exception e)
    {
        if (e is EntryPointNotFoundException ep)
            lock (Missing) Missing.Add(ep.Message.Contains('\'') ? ep.Message.Split('\'')[1] : ep.Message);
    }

    /// <summary>The clock event reason bits for the first NVIDIA GPU, or null when there isn't one.</summary>
    public static ulong? Reasons()
    {
        if (Asleep || !Ready()) return null;
        try
        {
            ulong r;
            if (!_oldApi)
            {
                try { return nvmlDeviceGetCurrentClocksEventReasons(_dev, out r) == 0 ? r : null; }
                catch (EntryPointNotFoundException) { _oldApi = true; }
            }
            return nvmlDeviceGetCurrentClocksThrottleReasons(_dev, out r) == 0 ? r : null;
        }
        catch (Exception e) { Note(e); return null; }
    }

    public static string? DriverVersion()
    {
        if (!Ready()) return null;
        try
        {
            var buf = new byte[80];
            return nvmlSystemGetDriverVersion(buf, (uint)buf.Length) == 0 ? Encoding.ASCII.GetString(buf).TrimEnd('\0') : null;
        }
        catch (Exception e) { Note(e); return null; }
    }

    public static float? PowerLimitW()
    {
        if (!Ready()) return null;
        try { return nvmlDeviceGetEnforcedPowerLimit(_dev, out uint mw) == 0 ? mw / 1000f : null; }
        catch (Exception e) { Note(e); return null; }
    }

    [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr dev, out uint v);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr dev, out uint v);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMaxPcieLinkGeneration(IntPtr dev, out uint v);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMaxPcieLinkWidth(IntPtr dev, out uint v);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetGpuMaxPcieLinkGeneration(IntPtr dev, out uint v);

    /// <summary>Current and best-possible PCIe link. maxGen/maxWidth are for this GPU in this slot.</summary>
    public static (int gen, int width, int maxGen, int maxWidth, int gpuMaxGen)? Pcie()
    {
        if (Asleep || !Ready()) return null;
        try
        {
            if (nvmlDeviceGetCurrPcieLinkGeneration(_dev, out uint g) != 0 || nvmlDeviceGetCurrPcieLinkWidth(_dev, out uint w) != 0) return null;
            nvmlDeviceGetMaxPcieLinkGeneration(_dev, out uint mg);
            nvmlDeviceGetMaxPcieLinkWidth(_dev, out uint mw);
            uint gm = 0;
            try { nvmlDeviceGetGpuMaxPcieLinkGeneration(_dev, out gm); } catch (EntryPointNotFoundException) { }
            return ((int)g, (int)w, (int)mg, (int)mw, (int)gm);
        }
        catch (Exception e) { Note(e); return null; }
    }

    [StructLayout(LayoutKind.Sequential)] struct Bar1Info { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] struct MemInfo { public ulong Total, Free, Used; }
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetBAR1MemoryInfo(IntPtr dev, out Bar1Info info);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo(IntPtr dev, out MemInfo info);

    /// <summary>BAR1 size vs VRAM: with Resizable BAR on, BAR1 covers (nearly) all of VRAM; off, it's 256 MB.</summary>
    public static (long bar1Mb, long vramMb)? Bar1()
    {
        if (Asleep || !Ready()) return null;
        try
        {
            if (nvmlDeviceGetBAR1MemoryInfo(_dev, out var b) != 0 || nvmlDeviceGetMemoryInfo(_dev, out var m) != 0) return null;
            return ((long)(b.Total >> 20), (long)(m.Total >> 20));
        }
        catch (Exception e) { Note(e); return null; }
    }

    // ---- control (used by GPU tuning; every setter has a matching reset)

    [DllImport("nvml.dll")] static extern int nvmlDeviceGetNumFans(IntPtr dev, out uint n);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeed_v2(IntPtr dev, uint fan, out uint pct);
    [DllImport("nvml.dll")] static extern int nvmlDeviceSetFanSpeed_v2(IntPtr dev, uint fan, uint pct);
    [DllImport("nvml.dll")] static extern int nvmlDeviceSetDefaultFanSpeed_v2(IntPtr dev, uint fan);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMinMaxFanSpeed(IntPtr dev, out uint min, out uint max);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr dev, out uint minMw, out uint maxMw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerManagementLimit(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceSetPowerManagementLimit(IntPtr dev, uint mw);

    public static int FanCount() { if (!Ready()) return 0; try { return nvmlDeviceGetNumFans(_dev, out uint n) == 0 ? (int)n : 0; } catch (Exception e) { Note(e); return 0; } }
    public static (int min, int max)? FanRange()
    {
        if (!Ready()) return null;
        try { return nvmlDeviceGetMinMaxFanSpeed(_dev, out uint a, out uint b) == 0 ? ((int)a, (int)b) : null; } catch (Exception e) { Note(e); return null; }
    }
    public static int? FanPct(int fan) { if (!Ready()) return null; try { return nvmlDeviceGetFanSpeed_v2(_dev, (uint)fan, out uint p) == 0 ? (int)p : null; } catch (Exception e) { Note(e); return null; } }
    /// <summary>NVML return code (0 = OK, 4 = no permission: needs admin).</summary>
    public static int SetFan(int fan, int pct) { if (!Ready()) return -1; try { return nvmlDeviceSetFanSpeed_v2(_dev, (uint)fan, (uint)pct); } catch (Exception e) { Note(e); return -1; } }
    public static int ResetFan(int fan) { if (!Ready()) return -1; try { return nvmlDeviceSetDefaultFanSpeed_v2(_dev, (uint)fan); } catch (Exception e) { Note(e); return -1; } }

    public static (float min, float max, float def, float cur)? PowerRange()
    {
        if (!Ready()) return null;
        try
        {
            if (nvmlDeviceGetPowerManagementLimitConstraints(_dev, out uint a, out uint b) != 0) return null;
            nvmlDeviceGetPowerManagementDefaultLimit(_dev, out uint d);
            nvmlDeviceGetPowerManagementLimit(_dev, out uint c);
            return (a / 1000f, b / 1000f, d / 1000f, c / 1000f);
        }
        catch (Exception e) { Note(e); return null; }
    }
    public static int SetPowerLimit(float watts) { if (!Ready()) return -1; try { return nvmlDeviceSetPowerManagementLimit(_dev, (uint)(watts * 1000)); } catch (Exception e) { Note(e); return -1; } }

    [DllImport("nvml.dll")] static extern int nvmlDeviceGetGpcClkVfOffset(IntPtr dev, out int mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceSetGpcClkVfOffset(IntPtr dev, int mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemClkVfOffset(IntPtr dev, out int mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceSetMemClkVfOffset(IntPtr dev, int mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetGpcClkMinMaxVfOffset(IntPtr dev, out int min, out int max);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemClkMinMaxVfOffset(IntPtr dev, out int min, out int max);

    /// <summary>Current core/memory clock offsets and the range the driver allows; null when not supported.</summary>
    public static (int core, int mem, int coreMin, int coreMax, int memMin, int memMax)? Offsets()
    {
        if (!Ready()) return null;
        try
        {
            if (nvmlDeviceGetGpcClkVfOffset(_dev, out int c) != 0 || nvmlDeviceGetMemClkVfOffset(_dev, out int m) != 0) return null;
            nvmlDeviceGetGpcClkMinMaxVfOffset(_dev, out int cmin, out int cmax);
            nvmlDeviceGetMemClkMinMaxVfOffset(_dev, out int mmin, out int mmax);
            return (c, m, cmin, cmax, mmin, mmax);
        }
        catch (Exception e) { Note(e); return null; }
    }
    public static int SetCoreOffset(int mhz) { if (!Ready()) return -1; try { return nvmlDeviceSetGpcClkVfOffset(_dev, mhz); } catch (Exception e) { Note(e); return -1; } }
    public static int SetMemOffset(int mhz) { if (!Ready()) return -1; try { return nvmlDeviceSetMemClkVfOffset(_dev, mhz); } catch (Exception e) { Note(e); return -1; } }

    public static string Err(int code) => code switch
    {
        0 => "OK", 2 => "invalid value", 3 => "not supported by this GPU/driver", 4 => "needs admin rights", -1 => "NVIDIA driver not available", _ => $"error {code}",
    };
}

// =================================================================== limits

public enum Limit { None, Idle, Power, Thermal, Hardware, Other }

/// <summary>What is holding the CPU and GPU back at this moment.</summary>
public readonly record struct Limits(Limit Gpu, Limit Cpu)
{
    // An idle laptop GPU isn't asked (that would wake it); it is idle by definition.
    public static Limits Read(Snapshot s) => Map(s.GpuIdle ? Nvml.Idle : Nvml.Reasons(), s);

    /// <summary>Pure mapping from NVML clock-event bits + readings to limits (unit-tested).</summary>
    public static Limits Map(ulong? reasons, Snapshot s)
    {
        Limit gpu = Limit.None;
        if (reasons is ulong r)
        {
            gpu = (r & (Nvml.SwThermal | Nvml.HwThermal)) != 0 ? Limit.Thermal
                : (r & (Nvml.SwPower | Nvml.PowerBrake)) != 0 ? Limit.Power
                : (r & Nvml.HwSlowdown) != 0 ? Limit.Hardware
                : (r & Nvml.Idle) != 0 ? Limit.Idle
                : (r & (Nvml.AppClocks | Nvml.SyncBoost)) != 0 ? Limit.Other
                : Limit.None;
        }
        else gpu = Limit.Other; // unknown: no NVIDIA GPU / driver
        // The driver also flags power cap while lightly loaded (it parks the clocks); that isn't a real limit.
        if (gpu is Limit.Power or Limit.Hardware && !(s.GpuLoad >= 50)) gpu = Limit.None;

        // CPUs boost until they reach their maximum temperature (TjMax). Sitting near it under load means heat is the cap.
        float tj = CpuHeat.LimitFor(s.CpuName);
        Limit cpu = s.CpuLoad is not float load || load < 5 ? Limit.Idle
                  : s.CpuTemp >= tj - 2 && load >= 30 ? Limit.Thermal
                  : Limit.None;
        return new Limits(gpu, cpu);
    }

    public static string Describe(Limit l, float? load) => l switch
    {
        Limit.Power => "Power limit",
        Limit.Thermal => "Temperature",
        Limit.Hardware => "Hardware slowdown",
        Limit.Idle => "Nothing (idle)",
        Limit.Other => "--",
        _ => load >= 50 ? "Nothing (full boost)" : "Nothing",
    };
}

// ============================================================== system info

public sealed class RamModule
{
    public string Slot = "", Part = "", Maker = "";
    public long Bytes;
    public int RatedMts, JedecMts, RunningMts;
}

public sealed class SystemInfo
{
    public List<RamModule> Ram = new();
    public string BiosVendor = "", BiosVersion = "", Board = "";
    public DateTime? BiosDate;
    public string GpuDriver = "";
    public DateTime? GpuDriverDate;
    public float? GpuPowerLimit;
    public string Windows = "";

    public int? RunningMts => Ram.Count > 0 && Ram.All(m => m.RunningMts > 0) ? Ram.Min(m => m.RunningMts) : null;
    public int? RatedMts => Ram.Count > 0 && Ram.All(m => m.RatedMts > 0) ? Ram.Min(m => m.RatedMts) : null;
    public int? JedecMts => Ram.Count > 0 && Ram.All(m => m.JedecMts > 0) ? Ram.Min(m => m.JedecMts) : null;
    public bool IsDdr5;

    /// <summary>True when the RAM runs well below what the kit is sold as: EXPO/XMP is off.</summary>
    public bool? ProfileOff => RunningMts is int run && RatedMts is int rated ? run < rated - 100 : null;

    // Kits sell under their XMP/EXPO speed, which is usually the 4-digit number in the part number
    // (G.Skill F5-6000J3636F16G, Corsair CMK32GX5M2B6000C36, Kingston KF560C36 = 5600, Crucial ...56C46 = 5600).
    internal static int RatedFromPart(string part, int jedec)
    {
        foreach (Match m in Regex.Matches(part, @"(?<!\d)([3-9]\d{3})(?!\d)"))
        {
            int v = int.Parse(m.Value, CultureInfo.InvariantCulture);
            if (v >= 2133 && v <= 9600 && v >= jedec) return v;
        }
        // Kingston style: 3 digits (tens of MT/s) then C + latency, e.g. KF560C36 = 5600.
        var kf = Regex.Match(part, @"(?<!\d)([4-9]\d0)C\d{2}");
        if (kf.Success) { int v = int.Parse(kf.Groups[1].Value, CultureInfo.InvariantCulture) * 10; if (v >= jedec && v <= 9600) return v; }
        // Crucial style: 2-digit hundreds followed by C + latency, e.g. CP16G56C46 = 5600.
        var k = Regex.Match(part, @"(?<!\d)([2-9]\d)C\d{2}");
        if (k.Success)
        {
            int v = int.Parse(k.Groups[1].Value, CultureInfo.InvariantCulture) * 100;
            if (v >= jedec && v <= 9600) return v;
        }
        return 0;
    }

    static DateTime? WmiDate(object? v)
    {
        try { return v is string s && s.Length >= 14 ? ManagementDateTimeConverter.ToDateTime(s) : null; }
        catch { return null; }
    }

    static IEnumerable<ManagementBaseObject> Query(string wql)
    {
        var list = new List<ManagementBaseObject>();
        try
        {
            using var q = new ManagementObjectSearcher(wql);
            foreach (var o in q.Get()) list.Add(o);
        }
        catch (Exception ignored) { SensorService.LogIgnored("Insights.cs:296", ignored); }
        return list;
    }

    static string Str(ManagementBaseObject o, string prop) { try { return (o[prop]?.ToString() ?? "").Trim(); } catch { return ""; } }
    static int Int(ManagementBaseObject o, string prop) { try { return o[prop] is null ? 0 : Convert.ToInt32(o[prop], CultureInfo.InvariantCulture); } catch { return 0; } }

    /// <summary>Slow (WMI, around a second): call off the UI thread.</summary>
    public static SystemInfo Load()
    {
        var si = new SystemInfo();
        foreach (var o in Query("SELECT DeviceLocator, BankLabel, PartNumber, Manufacturer, Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory"))
        {
            int jedec = Int(o, "Speed");
            string part = Str(o, "PartNumber");
            var m = new RamModule
            {
                Slot = Str(o, "DeviceLocator"), Part = part, Maker = Str(o, "Manufacturer"),
                Bytes = long.TryParse(Str(o, "Capacity"), out var b) ? b : 0,
                JedecMts = jedec, RunningMts = Int(o, "ConfiguredClockSpeed"),
                RatedMts = RatedFromPart(part, jedec),
            };
            if (Int(o, "SMBIOSMemoryType") == 34) si.IsDdr5 = true;
            si.Ram.Add(m);
        }
        foreach (var o in Query("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS"))
        {
            si.BiosVendor = Str(o, "Manufacturer");
            si.BiosVersion = Str(o, "SMBIOSBIOSVersion");
            si.BiosDate = WmiDate(o["ReleaseDate"]);
        }
        foreach (var o in Query("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
            si.Board = (Str(o, "Manufacturer").Replace("ASUSTeK COMPUTER INC.", "ASUS") + " " + Str(o, "Product")).Trim();
        foreach (var o in Query("SELECT Name, DriverVersion, DriverDate FROM Win32_VideoController"))
        {
            if (!Str(o, "Name").Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) continue;
            si.GpuDriverDate = WmiDate(o["DriverDate"]);
            // Windows shows 32.0.16.1742; NVIDIA calls that 617.42 (the last five digits).
            var digits = Str(o, "DriverVersion").Replace(".", "");
            if (digits.Length >= 5) si.GpuDriver = digits[^5..^2] + "." + digits[^2..];
        }
        si.GpuDriver = Nvml.DriverVersion() ?? si.GpuDriver;
        si.GpuPowerLimit = Nvml.PowerLimitW();
        foreach (var o in Query("SELECT Caption, BuildNumber FROM Win32_OperatingSystem"))
            si.Windows = $"{Str(o, "Caption").Replace("Microsoft ", "")} (build {Str(o, "BuildNumber")})";
        return si;
    }
}

// ================================================================ sessions

/// <summary>
/// The temperature a CPU boosts up to before it slows itself down (TjMax), by model. Ryzen 7000/9000 run to 95 °C by design,
/// X3D chips stop earlier, Intel Core runs to 100 °C.
/// </summary>
public static class CpuHeat
{
    public static float LimitFor(string? cpuName)
    {
        string n = cpuName ?? "";
        bool amd = n.Contains("Ryzen", StringComparison.OrdinalIgnoreCase) || n.StartsWith("AMD", StringComparison.OrdinalIgnoreCase);
        if (!amd) return n.Contains("Intel", StringComparison.OrdinalIgnoreCase) || n.Contains("Core", StringComparison.OrdinalIgnoreCase) ? 100 : 95;
        var m = Regex.Match(n, @"\b(\d)(\d{3})(X3D|X|G|GE|HX|HS|H|U)?\b", RegexOptions.IgnoreCase);
        if (!m.Success) return 95;
        int series = m.Groups[1].Value[0] - '0';
        string suffix = m.Groups[3].Value.ToUpperInvariant();
        bool laptop = suffix is "HX" or "HS" or "H" or "U";
        if (laptop) return 95;
        return (series, suffix) switch
        {
            (7, "X3D") => 89,            // 7800X3D / 7900X3D / 7950X3D
            (9, "X3D") => 95,            // 9800X3D raised it back to 95
            (5, "X3D") => 90,
            (5, _) => 90,                // Ryzen 5000 desktop (5600X is 95, the rest 90; 90 is the safe side)
            _ => 95,                     // Ryzen 3000 / 7000 / 9000
        };
    }
}

public sealed class GameSession
{
    public string App { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public double Minutes => (End - Start).TotalMinutes;

    public float? FpsAvg { get; set; }
    public float? FpsLow { get; set; }
    /// <summary>0.1% low, from every frame of the session (null for sessions recorded before 3.3).</summary>
    public float? FpsLow01 { get; set; }
    /// <summary>Frames counted for the FPS numbers (0 = FPS came from per-second samples, as before 3.3).</summary>
    public long Frames { get; set; }
    /// <summary>One point every 15 s: minutes since start, FPS, CPU temp, GPU temp, GPU load.</summary>
    public List<float?[]> Timeline { get; set; } = new();
    public float? CpuTempAvg { get; set; }
    public float? CpuTempMax { get; set; }
    public float? CpuLoadAvg { get; set; }
    public float? CpuPowerAvg { get; set; }
    public float? GpuTempAvg { get; set; }
    public float? GpuTempMax { get; set; }
    public float? HotspotMax { get; set; }
    public float? GpuLoadAvg { get; set; }
    public float? GpuPowerAvg { get; set; }
    public float? GpuPowerMax { get; set; }
    public float? VramMaxGb { get; set; }
    public float? RamMaxPct { get; set; }
    /// <summary>Share of the busy time (GPU at 80%+) the GPU spent at its power or temperature limit, 0-100.</summary>
    public float? GpuPowerLimitedPct { get; set; }
    public float? GpuThermalLimitedPct { get; set; }
    public float? CpuThermalLimitedPct { get; set; }
    // What the PC was set to, so later sessions can explain FPS changes.
    public string? Driver { get; set; }
    public int? RamMts { get; set; }
    public float? GpuPowerLimitW { get; set; }
    public string? Profile { get; set; }
}

/// <summary>
/// Notices when a game is being played (an app in front for 30 s that runs from a game library folder or uses a good share of the GPU),
/// collects temperatures, load, power, FPS and limits while it runs, and hands back a summary when it closes.
/// </summary>
public sealed class SessionTracker
{
    public int StartAfterSeconds { get; set; } = 30;
    public double MinMinutes { get; set; } = 3;
    const float GpuForGame = 25;

    // Apps that use the GPU in front but aren't games.
    static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PCMonitor", "explorer", "dwm", "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi", "arc",
        "Discord", "steamwebhelper", "steam", "EpicGamesLauncher", "obs64", "obs", "vlc", "mpv", "Spotify",
        "ApplicationFrameHost", "Code", "devenv", "Photoshop", "Illustrator", "AfterFX", "Premiere Pro", "Resolve",
        "blender", "Aseprite", "figma", "Figma", "Teams", "ms-teams", "Zoom", "Taskmgr", "SearchHost", "ShellExperienceHost",
        "StartMenuExperienceHost", "TextInputHost", "LockApp", "wallpaper64", "wallpaper32", "lively", "Medal", "NVIDIA app",
        "NVIDIA Overlay", "WindowsTerminal", "powershell", "cmd", "Unity", "UnrealEditor",
        // Chat and assistant desktop apps (Electron/WebView) can briefly use a lot of GPU while animating.
        "slack", "Notion", "Obsidian", "ChatGPT", "claude", "WhatsApp", "Telegram", "Signal",
    };

    int _candidatePid, _candidateRun;
    string _candidateName = "";
    Acc? _cur;
    public IReadOnlyCollection<string> Ignore { get; set; } = Array.Empty<string>();

    public string? CurrentApp => _cur?.App;
    public int? CurrentPid => _cur?.Pid;
    public DateTime? CurrentStart => _cur?.Start;
    public bool Active => _cur != null;

    sealed class Acc
    {
        public string App = "";
        public int Pid;
        public DateTime Start, LastFront;
        public readonly Dictionary<string, (double sum, int n, double max)> V = new();
        public int Busy, GpuPower, GpuThermal, CpuBusy, CpuThermal;
        public readonly List<float?[]> Timeline = new();
        public DateTime NextPoint;
        public void Add(string k, float? v)
        {
            if (v is not float f || float.IsNaN(f)) return;
            var (sum, n, max) = V.GetValueOrDefault(k, (0, 0, double.MinValue));
            V[k] = (sum + f, n + 1, Math.Max(max, f));
        }
        public float? Avg(string k) => V.TryGetValue(k, out var a) && a.n > 0 ? (float)(a.sum / a.n) : null;
        public float? Max(string k) => V.TryGetValue(k, out var a) && a.n > 0 ? (float)a.max : null;
    }

    /// <summary>Install folders from the game library (Steam, Epic, EA, Xbox, Riot), set once it has loaded.</summary>
    public IReadOnlyCollection<string> GameFolders { get; set; } = Array.Empty<string>();

    int _pathPid;
    bool _pathIsGame;
    bool InGameFolder(int pid)
    {
        if (pid == _pathPid) return _pathIsGame;
        _pathPid = pid;
        _pathIsGame = ImagePath(pid) is string path && IsGamePath(path, GameFolders);
        return _pathIsGame;
    }

    /// <summary>True for an exe inside a store's game folder or a known game install folder.</summary>
    public static bool IsGamePath(string path, IEnumerable<string> folders)
    {
        foreach (var marker in new[] { @"\steamapps\common\", @"\Epic Games\", @"\XboxGames\", @"\Riot Games\", @"\EA Games\" })
            if (path.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var f in folders)
        {
            if (f.Length < 4) continue;   // never a whole drive
            if (path.StartsWith(f.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

    /// <summary>Full exe path. Uses limited query rights, so it works for most anti-cheat-protected games too.</summary>
    static string? ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    static bool Alive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    /// <summary>Feed once a second. Returns a finished session when one ends.</summary>
    public GameSession? Feed(Snapshot s, IReadOnlyList<ProcStat> procs, int fgPid, (float? fps, float? low, string app)? fps, Limits limits)
    {
        if (_cur != null)
        {
            bool front = fgPid == _cur.Pid;
            if (front) _cur.LastFront = DateTime.Now;
            if (!Alive(_cur.Pid) || DateTime.Now - _cur.LastFront > TimeSpan.FromMinutes(10)) return Finish();

            _cur.Add("cpuT", s.CpuTemp); _cur.Add("cpuL", s.CpuLoad); _cur.Add("cpuP", s.CpuPower);
            if (DateTime.Now >= _cur.NextPoint && _cur.Timeline.Count < 2000)
            {
                _cur.NextPoint = DateTime.Now.AddSeconds(15);
                _cur.Timeline.Add(new float?[] { (float)(DateTime.Now - _cur.Start).TotalMinutes, front ? fps?.fps : null, s.CpuTemp, s.GpuTemp, s.GpuLoad });
            }
            _cur.Add("gpuT", s.GpuTemp); _cur.Add("hot", s.GpuHotspot); _cur.Add("gpuL", s.GpuLoad);
            _cur.Add("gpuP", s.GpuPower); _cur.Add("vram", s.VramUsed / 1024); _cur.Add("ram", s.RamLoad);
            if (front && fps is { fps: float f } r) { _cur.Add("fps", f); _cur.Add("low", r.low); }
            if (s.GpuLoad >= 80)
            {
                _cur.Busy++;
                if (limits.Gpu == Limit.Power) _cur.GpuPower++;
                if (limits.Gpu == Limit.Thermal) _cur.GpuThermal++;
            }
            if (s.CpuLoad >= 30) { _cur.CpuBusy++; if (limits.Cpu == Limit.Thermal) _cur.CpuThermal++; }
            return null;
        }

        // Not in a session: is the app in front a game? Either it runs from a game library folder
        // (light 2D games can use ~10% of a fast GPU), or it uses a good share of the GPU.
        var me = procs.FirstOrDefault(p => p.Pid == fgPid);
        bool candidate = me != null && !NotGames.Contains(me.Name) && !Ignore.Contains(me.Name, StringComparer.OrdinalIgnoreCase)
            && (me.Gpu >= GpuForGame || InGameFolder(me.Pid));
        if (!candidate) { _candidatePid = 0; _candidateRun = 0; return null; }
        if (me!.Pid != _candidatePid) { _candidatePid = me.Pid; _candidateName = me.Name; _candidateRun = 0; }
        // The process list refreshes every few seconds, so count wall time rather than samples.
        _candidateRun++;
        if (_candidateRun >= StartAfterSeconds)
        {
            _cur = new Acc { App = _candidateName, Pid = _candidatePid, Start = DateTime.Now.AddSeconds(-StartAfterSeconds), LastFront = DateTime.Now };
            _candidatePid = 0; _candidateRun = 0;
        }
        return null;
    }

    /// <summary>Ends the current session (game closed, or PC Monitor exiting). Null when it was too short to keep.</summary>
    public GameSession? Finish()
    {
        var a = _cur;
        _cur = null;
        if (a == null) return null;
        var end = a.LastFront < DateTime.Now.AddMinutes(-1) ? a.LastFront : DateTime.Now;
        if ((end - a.Start).TotalMinutes < MinMinutes) return null;
        static float? Pct(int part, int whole) => whole >= 30 ? 100f * part / whole : null;
        return new GameSession
        {
            App = a.App, Start = a.Start, End = end, Timeline = a.Timeline,
            FpsAvg = a.Avg("fps"), FpsLow = a.Avg("low"),
            CpuTempAvg = a.Avg("cpuT"), CpuTempMax = a.Max("cpuT"), CpuLoadAvg = a.Avg("cpuL"), CpuPowerAvg = a.Avg("cpuP"),
            GpuTempAvg = a.Avg("gpuT"), GpuTempMax = a.Max("gpuT"), HotspotMax = a.Max("hot"), GpuLoadAvg = a.Avg("gpuL"),
            GpuPowerAvg = a.Avg("gpuP"), GpuPowerMax = a.Max("gpuP"), VramMaxGb = a.Max("vram"), RamMaxPct = a.Max("ram"),
            GpuPowerLimitedPct = Pct(a.GpuPower, a.Busy), GpuThermalLimitedPct = Pct(a.GpuThermal, a.Busy),
            CpuThermalLimitedPct = Pct(a.CpuThermal, a.CpuBusy),
        };
    }
}

public static class SessionStore
{
    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "sessions.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static List<GameSession> Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<List<GameSession>>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception ignored) { SensorService.LogIgnored("Insights.cs:503", ignored); }
        return new();
    }

    public static void Save(List<GameSession> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            AppSettings.WriteAtomic(FilePath, JsonSerializer.Serialize(all.OrderByDescending(x => x.Start).Take(300).ToList(), Json));
        }
        catch (Exception ignored) { SensorService.LogIgnored("Insights.cs:514", ignored); }
    }

    public static void Add(GameSession s)
    {
        var all = Load();
        all.Add(s);
        Save(all);
    }
}
