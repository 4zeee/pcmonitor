using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace PCMonitor;

/// <summary>
/// Reading an NVIDIA GPU straight from the driver's NVML library, for when LibreHardwareMonitor doesn't list it
/// (seen on some laptops). Uses the same device NVML picked for GPU tuning.
/// </summary>
public static partial class Nvml
{
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetName(IntPtr dev, byte[] name, uint len);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint celsius);
    [StructLayout(LayoutKind.Sequential)] struct Utilization { public uint Gpu, Memory; }
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out Utilization u);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetClockInfo(IntPtr dev, int type, out uint mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint milliwatts);

    public sealed record GpuReading(string Name, float? Temp, float? Load, float? Clock, float? MemClock, float? Power,
                                    float? VramUsedMb, float? VramTotalMb, float? FanPct);

    /// <summary>Set while a laptop's NVIDIA GPU is idle: background readings return nothing instead of waking it.</summary>
    public static volatile bool Asleep;

    /// <summary>One reading of the main NVIDIA GPU, or null when there's no NVIDIA driver or GPU.</summary>
    public static GpuReading? ReadGpu()
    {
        if (Asleep || !Ready()) return null;
        try
        {
            var buf = new byte[96];
            string name = "NVIDIA GPU";
            if (nvmlDeviceGetName(_dev, buf, (uint)buf.Length) == 0)
            {
                int end = Array.IndexOf(buf, (byte)0);
                name = Encoding.UTF8.GetString(buf, 0, end < 0 ? buf.Length : end).Trim();
            }
            float? temp = nvmlDeviceGetTemperature(_dev, 0, out uint t) == 0 ? t : null;
            float? load = nvmlDeviceGetUtilizationRates(_dev, out var u) == 0 ? u.Gpu : null;
            float? clock = nvmlDeviceGetClockInfo(_dev, 0, out uint gc) == 0 ? gc : null;
            float? mem = nvmlDeviceGetClockInfo(_dev, 2, out uint mc) == 0 ? mc : null;
            // Laptop GPUs often don't report power; that's left empty rather than shown as 0 W.
            float? power = nvmlDeviceGetPowerUsage(_dev, out uint mw) == 0 && mw > 0 ? mw / 1000f : null;
            float? used = null, total = null;
            if (nvmlDeviceGetMemoryInfo(_dev, out var m) == 0) { used = m.Used / 1048576f; total = m.Total / 1048576f; }
            return new GpuReading(name, temp, load, clock, mem, power, used, total, FanPct(0));
        }
        catch (Exception e) { Note(e); return null; }
    }
}

/// <summary>
/// When no NVIDIA GPU can be read, works out whether Windows knows of one anyway, and why it might be silent:
/// switched off by a laptop's GPU mode, disabled, missing its driver, or not answering.
/// </summary>
public static class NvidiaPresence
{
    public enum State { None, Off, Disabled, NoDriver, Problem, NotResponding }

    const string DisplayClass = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    static DateTime _at;
    static (string title, string detail) _last = ("", "");
    static readonly object Lock = new();

    /// <summary>A short line and an explanation, or empty strings when there's nothing to say. Checked at most once a minute.</summary>
    public static (string title, string detail) Note()
    {
        lock (Lock)
        {
            if (DateTime.UtcNow - _at < TimeSpan.FromMinutes(1)) return _last;
            _at = DateTime.UtcNow;
            var (state, name, code) = Check();
            _last = Describe(state, name, code);
            return _last;
        }
    }

    public static (string title, string detail) Describe(State state, string name, int code)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "The NVIDIA GPU";
        const string reinstall = "Reinstalling the driver from nvidia.com usually fixes it.";
        return state switch
        {
            State.Off => ($"{name} is switched off",
                "Windows has seen this GPU before but it isn't connected right now. Many laptops turn it off to save battery, often called Eco or iGPU-only mode. Switch to Standard, Hybrid or Optimus in the laptop maker's app, then restart the laptop."),
            State.Disabled => ($"{name} is disabled", "It's turned off in Device Manager. Right-click it under Display adapters and choose Enable device."),
            State.NoDriver => ($"{name} has no driver", "Install the latest driver from nvidia.com."),
            State.Problem => ($"{name} has a driver problem", $"Windows reports error code {code} for it. {reinstall}"),
            State.NotResponding => ($"{name} isn't responding", $"Windows lists it, but its sensors can't be read. {reinstall}"),
            _ => ("", ""),
        };
    }

    /// <summary>"@oem12.inf,%nvidia_dev.2d58%;NVIDIA GeForce RTX 5050 Laptop GPU" → the part after the last semicolon.</summary>
    public static string CleanName(string? desc)
    {
        if (string.IsNullOrWhiteSpace(desc)) return "";
        int i = desc.LastIndexOf(';');
        return (i >= 0 ? desc[(i + 1)..] : desc).Trim();
    }

    static (State state, string name, int code) Check()
    {
        // A connected NVIDIA display device, working or not.
        try
        {
            using var q = new ManagementObjectSearcher(
                $"SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'PCI\\\\VEN_10DE%' AND ClassGuid = '{DisplayClass}'");
            foreach (ManagementBaseObject o in q.Get())
            {
                string name = o["Name"] as string ?? "";
                int code = Convert.ToInt32(o["ConfigManagerErrorCode"] ?? 0);
                return code switch
                {
                    0 => (State.NotResponding, name, 0),
                    22 => (State.Disabled, name, code),
                    28 => (State.NoDriver, name, code),
                    _ => (State.Problem, name, code),
                };
            }
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException or InvalidCastException or FormatException) { }

        // Not connected now: has Windows seen one before? A laptop's GPU mode removes it from the PCI bus entirely.
        try
        {
            using var pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
            if (pci != null)
                foreach (var dev in pci.GetSubKeyNames().Where(n => n.StartsWith("VEN_10DE", StringComparison.OrdinalIgnoreCase)))
                {
                    using var dk = pci.OpenSubKey(dev);
                    if (dk == null) continue;
                    foreach (var inst in dk.GetSubKeyNames())
                    {
                        using var ik = dk.OpenSubKey(inst);
                        if (!string.Equals(ik?.GetValue("ClassGUID") as string, DisplayClass, StringComparison.OrdinalIgnoreCase)) continue;
                        return (State.Off, CleanName(ik!.GetValue("FriendlyName") as string ?? ik.GetValue("DeviceDesc") as string), 0);
                    }
                }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
        return (State.None, "", 0);
    }
}

/// <summary>
/// On laptops the NVIDIA GPU powers down when nothing uses it, and asking it for sensor readings wakes it up and drains the
/// battery. Windows' own GPU counters (the ones Task Manager shows) are kept by Windows and don't touch the GPU, so they
/// decide when the GPU may be asked: only while something is already using it, and for a short while after.
/// Desktops are never gated; their GPU doesn't sleep.
/// </summary>
public sealed class GpuActivity
{
    /// <summary>How long after the last GPU work readings continue, so a loading screen doesn't flip the card to idle.</summary>
    static readonly TimeSpan Linger = TimeSpan.FromSeconds(15);

    Dictionary<string, CounterSample> _prev = new();
    DateTime _lastBusy = DateTime.MinValue;
    DateTime _adaptersAt = DateTime.MinValue;
    List<(string luid, string name, long vram)> _adapters = new();

    /// <summary>A laptop with an NVIDIA GPU: readings are only taken while it's in use.</summary>
    public bool Gated { get; private set; }
    /// <summary>Gated and nothing has used the GPU for a while: don't ask it for anything.</summary>
    public bool Idle { get; private set; }
    public string? Name { get; private set; }
    public float? Load { get; private set; }
    public float? VramUsedMb { get; private set; }
    public float? VramTotalMb { get; private set; }

    static bool OnLaptop()
    {
        var ps = System.Windows.Forms.SystemInformation.PowerStatus;
        return !ps.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery)
               && ps.BatteryChargeStatus != System.Windows.Forms.BatteryChargeStatus.Unknown;
    }

    /// <summary>Each NVIDIA adapter Windows has registered. Entries from earlier boots stay in the registry but never match a counter.</summary>
    static List<(string luid, string name, long vram)> NvidiaAdapters()
    {
        var list = new List<(string, string, long)>();
        try
        {
            using var dx = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
            if (dx == null) return list;
            foreach (var sub in dx.GetSubKeyNames())
            {
                using var k = dx.OpenSubKey(sub);
                if (k?.GetValue("VendorId") is not int ven || ven != 0x10DE) continue;
                if (k.GetValue("AdapterLuid") is not long luid) continue;
                list.Add((LuidKey(luid), k.GetValue("Description") as string ?? "NVIDIA GPU", Convert.ToInt64(k.GetValue("DedicatedVideoMemory") ?? 0L)));
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException or InvalidCastException) { }
        return list;
    }

    /// <summary>The adapter part of a GPU counter name: "luid_0x00000000_0x00013F66".</summary>
    public static string LuidKey(long luid) => $"luid_0x{(uint)(luid >> 32):X8}_0x{(uint)luid:X8}";

    /// <summary>Busiest engine on the given adapters, in percent, the way Task Manager shows GPU load.</summary>
    public static float BusiestEngine(IEnumerable<(string instance, float pct)> engines, IReadOnlyCollection<string> luids)
    {
        var perType = new Dictionary<string, float>();
        foreach (var (inst, pct) in engines)
        {
            if (pct <= 0 || !luids.Any(l => inst.Contains(l, StringComparison.OrdinalIgnoreCase))) continue;
            int e = inst.IndexOf("engtype_", StringComparison.Ordinal);
            string type = e >= 0 ? inst[(e + 8)..] : "";
            perType[type] = perType.GetValueOrDefault(type) + pct;
        }
        return perType.Count == 0 ? 0 : Math.Min(100, perType.Values.Max());
    }

    public void Sample()
    {
        string? fake = Environment.GetEnvironmentVariable("PCMONITOR_TEST_GPU");
        if (DateTime.UtcNow - _adaptersAt > TimeSpan.FromMinutes(1)) { _adapters = NvidiaAdapters(); _adaptersAt = DateTime.UtcNow; }
        Gated = (OnLaptop() || fake is "laptop" or "idle") && _adapters.Count > 0;
        if (!Gated) { Idle = false; return; }
        try
        {
            var util = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
            var next = new Dictionary<string, CounterSample>();
            var engines = new List<(string, float)>();
            if (util != null)
                foreach (InstanceData d in util.Values)
                {
                    next[d.InstanceName] = d.Sample;
                    if (_prev.TryGetValue(d.InstanceName, out var p)) engines.Add((d.InstanceName, CounterSample.Calculate(p, d.Sample)));
                }
            bool first = _prev.Count == 0;
            _prev = next;
            // Only adapters that exist this boot.
            var live = _adapters.Where(a => next.Keys.Any(k => k.Contains(a.luid, StringComparison.OrdinalIgnoreCase))).ToList();
            if (live.Count == 0) { Idle = false; Name = null; return; } // switched off: nothing to wake, the usual checks explain it
            var luids = live.Select(a => a.luid).ToList();
            Name = live[0].name;
            Load = first ? null : BusiestEngine(engines, luids);
            if (Load > 0.5f) _lastBusy = DateTime.UtcNow;
            Idle = fake == "idle" || DateTime.UtcNow - _lastBusy > Linger;

            VramTotalMb = live[0].vram > 0 ? live[0].vram / 1048576f : null;
            var ded = new PerformanceCounterCategory("GPU Adapter Memory").ReadCategory()["Dedicated Usage"];
            if (ded != null)
            {
                long used = 0;
                foreach (InstanceData d in ded.Values)
                    if (luids.Any(l => d.InstanceName.StartsWith(l, StringComparison.OrdinalIgnoreCase))) used += d.RawValue;
                VramUsedMb = used / 1048576f;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // No GPU counters (very old driver): can't tell, so don't hold readings back.
            Idle = false;
        }
    }
}
