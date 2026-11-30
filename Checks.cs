using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PCMonitor;

// ================================================================= displays

public sealed class DisplayInfo
{
    public string Device = "";     // \\.\DISPLAY1
    public string Name = "";       // monitor's friendly name
    public string Adapter = "";    // GPU driving it
    public bool Primary;
    public int Width, Height, Hz, MaxHz, Bits;
    public bool IsVirtual => Adapter.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
    public List<int> RatesAtRes = new();
}

public static class Displays
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string? device, uint i, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsEx(string device, ref DEVMODE dm, IntPtr hwnd, uint flags, IntPtr param);

    const int ENUM_CURRENT_SETTINGS = -1;
    const int ATTACHED = 0x1, PRIMARY = 0x4;

    static DEVMODE NewMode() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    public static List<DisplayInfo> List()
    {
        var names = FriendlyNames();
        var list = new List<DisplayInfo>();
        for (uint i = 0; ; i++)
        {
            var ad = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref ad, 0)) break;
            if ((ad.StateFlags & ATTACHED) == 0) continue;
            var d = new DisplayInfo { Device = ad.DeviceName, Adapter = ad.DeviceString.Trim(), Primary = (ad.StateFlags & PRIMARY) != 0 };

            var mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (EnumDisplayDevices(ad.DeviceName, 0, ref mon, 1 /* EDD_GET_DEVICE_INTERFACE_NAME */))
            {
                // \\?\DISPLAY#GSM5B7F#5&...  ->  GSM5B7F
                var m = Regex.Match(mon.DeviceID ?? "", @"DISPLAY#([^#]+)#", RegexOptions.IgnoreCase);
                d.Name = m.Success && names.TryGetValue(m.Groups[1].Value.ToUpperInvariant(), out var fn) ? fn : (mon.DeviceString ?? "").Trim();
            }
            if (string.IsNullOrEmpty(d.Name)) d.Name = d.Device.Replace(@"\\.\", "");

            var cur = NewMode();
            if (EnumDisplaySettings(ad.DeviceName, ENUM_CURRENT_SETTINGS, ref cur))
            {
                d.Width = cur.dmPelsWidth; d.Height = cur.dmPelsHeight; d.Hz = cur.dmDisplayFrequency; d.Bits = cur.dmBitsPerPel;
                var rates = new SortedSet<int>();
                for (int k = 0; ; k++)
                {
                    var dm = NewMode();
                    if (!EnumDisplaySettings(ad.DeviceName, k, ref dm)) break;
                    if (dm.dmPelsWidth == d.Width && dm.dmPelsHeight == d.Height && dm.dmDisplayFrequency > 1) rates.Add(dm.dmDisplayFrequency);
                }
                d.RatesAtRes = rates.ToList();
                d.MaxHz = rates.Count > 0 ? rates.Max : d.Hz;
            }
            list.Add(d);
        }
        return list;
    }

    /// <summary>Monitor names from EDID, keyed by PnP id (e.g. GSM5B7F).</summary>
    static Dictionary<string, string> FriendlyNames()
    {
        var map = new Dictionary<string, string>();
        try
        {
            using var q = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, UserFriendlyName, ManufacturerName FROM WmiMonitorID");
            foreach (var o in q.Get())
            {
                string inst = o["InstanceName"]?.ToString() ?? "";
                var m = Regex.Match(inst, @"DISPLAY\\([^\\]+)\\", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                static string Dec(object? v) => v is ushort[] a ? new string(a.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim() : "";
                string name = Dec(o["UserFriendlyName"]);
                if (name.Length == 0) name = Dec(o["ManufacturerName"]) + " monitor";
                map[m.Groups[1].Value.ToUpperInvariant()] = name;
            }
        }
        catch (Exception ignored) { SensorService.LogIgnored("Checks.cs:122", ignored); }
        return map;
    }

    /// <summary>Changes the refresh rate (same resolution). Returns 0 on success (DISP_CHANGE_SUCCESSFUL).</summary>
    public static int SetRefresh(string device, int hz)
    {
        var dm = NewMode();
        if (!EnumDisplaySettings(device, ENUM_CURRENT_SETTINGS, ref dm)) return -1;
        dm.dmDisplayFrequency = hz;
        dm.dmFields = 0x400000; // DM_DISPLAYFREQUENCY
        return ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, 0x1 /* CDS_UPDATEREGISTRY */, IntPtr.Zero);
    }
}

// ==================================================================== Wi-Fi

public sealed class WifiInfo
{
    public string Adapter = "", Ssid = "", Band = "", Radio = "", State = "";
    public int? Channel, Signal;
    public double? RxMbps, TxMbps;
    public bool Connected => State.StartsWith("connected", StringComparison.OrdinalIgnoreCase);

    public static WifiInfo? Read()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("netsh.exe", "wlan show interfaces")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in text.Split('\n'))
            {
                int i = line.IndexOf(" : ", StringComparison.Ordinal);
                if (i < 0) continue;
                string k = line[..i].Trim(), v = line[(i + 3)..].Trim();
                if (!kv.ContainsKey(k)) kv[k] = v;
            }
            if (!kv.ContainsKey("State")) return null;
            static int? I(string? s) => s != null && int.TryParse(Regex.Match(s, @"\d+").Value, out var n) ? n : null;
            static double? D(string? s) => s != null && double.TryParse(Regex.Match(s, @"[\d.]+").Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
            var w = new WifiInfo
            {
                Adapter = kv.GetValueOrDefault("Description") ?? kv.GetValueOrDefault("Name") ?? "",
                State = kv.GetValueOrDefault("State") ?? "",
                Ssid = kv.GetValueOrDefault("SSID") ?? "",
                Radio = kv.GetValueOrDefault("Radio type") ?? "",
                Band = kv.GetValueOrDefault("Band") ?? "",
                Channel = I(kv.GetValueOrDefault("Channel")),
                Signal = I(kv.GetValueOrDefault("Signal")),
                RxMbps = D(kv.GetValueOrDefault("Receive rate (Mbps)")),
                TxMbps = D(kv.GetValueOrDefault("Transmit rate (Mbps)")),
            };
            if (w.Band.Length == 0 && w.Channel is int ch) w.Band = ch <= 14 ? "2.4 GHz" : ch >= 190 || ch < 0 ? "6 GHz" : "5 GHz";
            return w;
        }
        catch { return null; }
    }
}

public static class Vpn
{
    static readonly string[] Words = { "nord", "proton", "openvpn", "wireguard", "tap-", "tun", "vpn", "mullvad", "expressvpn", "surfshark", "wintun" };

    /// <summary>VPN adapters that are up right now.</summary>
    public static List<string> Active()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && Words.Any(w => (n.Name + " " + n.Description).Contains(w, StringComparison.OrdinalIgnoreCase)))
                .Select(n => n.Name).ToList();
        }
        catch { return new(); }
    }
}

// =========================================================== windows checks

public sealed class WinChecks
{
    public bool? Hags, GameMode, Vbs, MemoryIntegrity, SecureBoot, Tpm;
    public string? TpmVersion;
    public int? PcieGen, PcieWidth, PcieMaxGen, PcieMaxWidth, GpuMaxGen;
    public long? Bar1Mb, VramMb;
    public bool? Rebar => Bar1Mb is long b && VramMb is long v && v > 0 ? b >= v * 0.9 : null;
    public string ActivePlan = "";
    public TimeSpan Uptime;

    static object? Reg(RegistryKey root, string path, string name) { try { using var k = root.OpenSubKey(path); return k?.GetValue(name); } catch { return null; } }

    public static WinChecks Read()
    {
        var c = new WinChecks();
        // Hardware-accelerated GPU scheduling: 2 = on, 1 = off. Needed for DLSS Frame Generation.
        c.Hags = Reg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode") is int h ? h == 2 : null;
        // Game Mode is on unless turned off (value missing = on).
        c.GameMode = Reg(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled") is int g ? g != 0 : true;
        c.MemoryIntegrity = Reg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled") is int mi ? mi == 1 : false;
        c.SecureBoot = Reg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled") is int sb ? sb == 1 : null;
        try
        {
            using var q = new ManagementObjectSearcher(@"root\Microsoft\Windows\DeviceGuard", "SELECT VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard");
            foreach (var o in q.Get()) c.Vbs = Convert.ToInt32(o["VirtualizationBasedSecurityStatus"], CultureInfo.InvariantCulture) == 2;
        }
        catch (Exception ignored) { SensorService.LogIgnored("Checks.cs:229", ignored); }
        try
        {
            using var q = new ManagementObjectSearcher(@"root\cimv2\Security\MicrosoftTpm", "SELECT IsEnabled_InitialValue, SpecVersion FROM Win32_Tpm");
            foreach (var o in q.Get())
            {
                c.Tpm = o["IsEnabled_InitialValue"] is bool b ? b : null;
                c.TpmVersion = (o["SpecVersion"]?.ToString() ?? "").Split(',').FirstOrDefault()?.Trim();
            }
            c.Tpm ??= false;
        }
        catch { /* needs admin */ }

        var pcie = Nvml.Pcie();
        if (pcie is { } p) { c.PcieGen = p.gen; c.PcieWidth = p.width; c.PcieMaxGen = p.maxGen; c.PcieMaxWidth = p.maxWidth; c.GpuMaxGen = p.gpuMaxGen; }
        if (Nvml.Bar1() is { } bar) { c.Bar1Mb = bar.bar1Mb; c.VramMb = bar.vramMb; }
        c.ActivePlan = PowerPlans.List().FirstOrDefault(x => x.Active)?.Name ?? "";
        c.Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        return c;
    }
}

// ============================================================== event log

public enum EventKind { BlueScreen, PowerLoss, Hardware, DriverReset, AppCrash, AppHang, Shutdown, Sleep, Wake, Update }

public sealed record PcEvent(DateTime Time, EventKind Kind, string Title, string Detail);

public static class EventHistory
{
    static readonly Dictionary<uint, (string name, string hint)> BugChecks = new()
    {
        [0x0A] = ("IRQL_NOT_LESS_OR_EQUAL", "Usually a driver, sometimes unstable RAM."),
        [0x19] = ("BAD_POOL_HEADER", "Often unstable RAM or a bad driver."),
        [0x1A] = ("MEMORY_MANAGEMENT", "Very often unstable RAM (EXPO/overclock) or a failing module."),
        [0x1E] = ("KMODE_EXCEPTION_NOT_HANDLED", "Usually a driver."),
        [0x3B] = ("SYSTEM_SERVICE_EXCEPTION", "Usually a driver; sometimes RAM."),
        [0x50] = ("PAGE_FAULT_IN_NONPAGED_AREA", "Often RAM, sometimes a driver or antivirus."),
        [0x7E] = ("SYSTEM_THREAD_EXCEPTION_NOT_HANDLED", "Usually a driver."),
        [0x9F] = ("DRIVER_POWER_STATE_FAILURE", "A driver failed going to or from sleep."),
        [0xA0] = ("INTERNAL_POWER_ERROR", "Power management problem."),
        [0xC2] = ("BAD_POOL_CALLER", "Usually a driver; sometimes RAM."),
        [0xD1] = ("DRIVER_IRQL_NOT_LESS_OR_EQUAL", "A driver (often network or storage)."),
        [0xEF] = ("CRITICAL_PROCESS_DIED", "A core Windows process stopped: corrupted files or storage trouble."),
        [0x101] = ("CLOCK_WATCHDOG_TIMEOUT", "CPU stopped responding: CPU overclock/undervolt (PBO, Curve Optimizer) instability."),
        [0x116] = ("VIDEO_TDR_FAILURE", "Graphics driver crashed and couldn't recover: driver, GPU overclock, or power."),
        [0x117] = ("VIDEO_TDR_TIMEOUT_DETECTED", "Graphics driver stopped responding."),
        [0x124] = ("WHEA_UNCORRECTABLE_ERROR", "Hardware error: usually CPU/RAM overclock or voltage instability."),
        [0x133] = ("DPC_WATCHDOG_VIOLATION", "A driver took too long: often storage or network drivers, or SSD firmware."),
        [0x139] = ("KERNEL_SECURITY_CHECK_FAILURE", "Often a driver or RAM."),
        [0x13A] = ("KERNEL_MODE_HEAP_CORRUPTION", "A driver corrupted memory; sometimes RAM."),
        [0x1E0] = ("ATTEMPTED_SWITCH_FROM_DPC", "Driver problem."),
    };

    /// <summary>"The bugcheck was: 0x00000133 (...)" -> ("Blue screen: DPC_WATCHDOG_VIOLATION", hint).</summary>
    public static (string title, string hint) ParseBugcheck(string desc)
    {
        var m = Regex.Match(desc, @"0x([0-9a-fA-F]{8})");
        if (!m.Success || !uint.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint code)) return ("Blue screen", "");
        return BugChecks.TryGetValue(code, out var bc) ? ($"Blue screen: {bc.name}", bc.hint) : ($"Blue screen: 0x{code:X}", "");
    }

    static IEnumerable<EventRecord> Query(string log, string xpath, int max)
    {
        var list = new List<EventRecord>();
        try
        {
            using var r = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true });
            for (int i = 0; i < max; i++)
            {
                var e = r.ReadEvent();
                if (e == null) break;
                list.Add(e);
            }
        }
        catch (Exception ignored) { SensorService.LogIgnored("Checks.cs:304", ignored); }
        return list;
    }

    static string Prop(EventRecord e, int i) { try { return e.Properties.Count > i ? e.Properties[i].Value?.ToString() ?? "" : ""; } catch { return ""; } }
    static string Desc(EventRecord e) { try { return e.FormatDescription() ?? ""; } catch { return ""; } }

    /// <summary>Slow (reads the event logs): call off the UI thread.</summary>
    public static List<PcEvent> Load(int days)
    {
        long ms = (long)TimeSpan.FromDays(days).TotalMilliseconds;
        string T = $"TimeCreated[timediff(@SystemTime) <= {ms}]";
        var all = new List<PcEvent>();

        foreach (var e in Query("System", $"*[System[Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting' or @Name='BugCheck'] and EventID=1001 and {T}]]", 100))
        {
            var (title, hint) = ParseBugcheck(Desc(e));
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.BlueScreen, title, hint));
        }
        foreach (var e in Query("System", $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and {T}]]", 100))
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.PowerLoss, "Shut off without shutting down",
                "The PC lost power, was held off with the power button, froze and was reset, or crashed too hard to show a blue screen."));
        foreach (var e in Query("System", $"*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and {T}]]", 200))
        {
            string d = Desc(e);
            string first = d.Split('\n').FirstOrDefault()?.Trim() ?? "";
            string comp = Regex.Match(d, @"Component:\s*(.+)").Groups[1].Value.Trim();
            bool fatal = e.Level is 1 or 2;
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.Hardware,
                (fatal ? "Hardware error" : "Corrected hardware error") + (comp.Length > 0 ? $" ({comp})" : ""),
                first + (comp.Contains("Processor", StringComparison.OrdinalIgnoreCase) || comp.Contains("Memory", StringComparison.OrdinalIgnoreCase) || comp.Contains("Cache", StringComparison.OrdinalIgnoreCase)
                    ? " Repeated CPU/memory errors usually mean an unstable overclock, EXPO or PBO setting." : "")));
        }
        foreach (var e in Query("System", $"*[System[Provider[@Name='Display'] and EventID=4101 and {T}]]", 100))
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.DriverReset, "Graphics driver reset",
                "The screen went black for a moment while the graphics driver restarted. Causes: driver bugs, GPU overclock, overheating or power."));
        foreach (var e in Query("System", $"*[System[Provider[@Name='nvlddmkm'] and (Level=1 or Level=2) and {T}]]", 100))
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.DriverReset, $"NVIDIA driver error (event {e.Id})",
                e.Id == 153 ? "The GPU stopped responding and was reset." : "The NVIDIA driver logged an error."));
        foreach (var e in Query("Application", $"*[System[Provider[@Name='Application Error'] and EventID=1000 and {T}]]", 200))
        {
            string app = Prop(e, 0), module = Prop(e, 3);
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.AppCrash, $"{app} crashed", module.Length > 0 ? $"Faulting module: {module}" : ""));
        }
        foreach (var e in Query("Application", $"*[System[Provider[@Name='Application Hang'] and EventID=1002 and {T}]]", 100))
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.AppHang, $"{Prop(e, 0)} stopped responding", "It was closed after hanging."));
        foreach (var e in Query("System", $"*[System[Provider[@Name='User32'] and EventID=1074 and {T}]]", 100))
        {
            string who = Path.GetFileName(Prop(e, 0).Split(' ')[0]), reason = Prop(e, 2), type = Prop(e, 4);
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.Shutdown, $"{(type.Length > 0 ? char.ToUpper(type[0]) + type[1..] : "Shutdown")} by {who}", reason));
        }
        foreach (var e in Query("System", $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=42 and {T}]]", 100))
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.Sleep, "Went to sleep", ""));
        foreach (var e in Query("System", $"*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1 and {T}]]", 100))
        {
            string src = Regex.Match(Desc(e), @"Wake Source:\s*(.+)").Groups[1].Value.Trim();
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.Wake, "Woke up", src.Length > 0 ? $"Woken by: {src}" : ""));
        }
        foreach (var e in Query("System", $"*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and EventID=19 and {T}]]", 300))
        {
            string what = Prop(e, 0);
            // Defender definition updates arrive several times a day; they never matter for stability.
            if (what.Contains("Security Intelligence Update", StringComparison.OrdinalIgnoreCase)) continue;
            all.Add(new PcEvent(e.TimeCreated ?? DateTime.MinValue, EventKind.Update, "Update installed", what));
        }
        return all.OrderByDescending(x => x.Time).ToList();
    }
}
