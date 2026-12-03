using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace PCMonitor;

public sealed class DriveStat
{
    public string Name = "";
    public float? Temp, Used, Read, Write;
    // Health (SMART), where the drive reports it
    public float? Life, PercentUsed, Spare, SpareThreshold, DataReadGb, DataWrittenGb, PowerOnHours, PowerOnCount;
    public float? TotalGb, FreeGb, TempWarning, TempCritical;
    public List<(byte Id, string Name, float Raw, byte Threshold)> Attributes = new();
}

public sealed record CoreStat(int Index, float? Load, float? Clock, float? EffClock, float? Temp, float? Power);
public sealed record NamedValue(string Name, float? Value);

public sealed class SensorReading
{
    public string Id = "";
    public string Hardware = "";
    public string Name = "";
    public SensorType Type;
    public bool IsNote;
    public float? Value, Min, Max;
}

public sealed class Snapshot
{
    public string BoardName = "", CpuName = "", GpuName = "", SuperIoName = "";
    public bool SuperIoUnsupported;
    /// <summary>The GPU values came from NVIDIA's own library because LibreHardwareMonitor didn't list the card.</summary>
    public bool GpuFromNvml;
    /// <summary>A laptop's NVIDIA GPU is idle, so its temperature, clocks and power aren't read; load and VRAM come from Windows.</summary>
    public bool GpuIdle;
    /// <summary>Set when Windows knows of an NVIDIA GPU that can't be read: a short line and the explanation.</summary>
    public string GpuNoteTitle = "", GpuNoteDetail = "";

    public float? CpuTemp, CpuCcdTemp, CpuLoad, CpuClock, CpuPower;
    public float? GpuTemp, GpuHotspot, GpuMemTemp, GpuLoad, GpuClock, GpuMemClock, GpuPower;
    public float? GpuFanRpm, GpuFanPct, VramUsed, VramTotal;
    public float? RamUsed, RamAvail, RamLoad;

    public string NetName = "";
    public float? NetUp, NetDown;

    public List<DriveStat> Drives = new();
    public List<CoreStat> Cores = new();
    public List<NamedValue> CcdTemps = new();
    public List<NamedValue> Fans = new();
    public List<NamedValue> Temps = new();
    public List<SensorReading> All = new();
}

/// <summary>Polls LibreHardwareMonitor on a background thread and publishes snapshots.</summary>
public sealed class SensorService : IDisposable
{
    readonly Computer _pc = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = true,
        IsMotherboardEnabled = true,
        IsStorageEnabled = true,
        IsNetworkEnabled = true,
        IsControllerEnabled = true,
        IsPsuEnabled = true,
    };

    readonly AutoResetEvent _wake = new(false);
    Thread? _thread;
    volatile bool _running;

    public int IntervalMs { get; set; } = 1000;
    public event Action<Snapshot>? Updated;
    public event Action<string>? Failed;

    public void Start()
    {
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "sensor-poll" };
        _thread.Start();
    }

    void Loop()
    {
        try { _pc.Open(); }
        catch (Exception e) { LogError("open", e); Failed?.Invoke("Could not open sensors: " + e.Message); return; }

        while (_running)
        {
            var sw = Stopwatch.StartNew();
            try { Updated?.Invoke(Read()); }
            catch (Exception e) { LogError("read", e); Failed?.Invoke(e.Message); }
            int wait = IntervalMs - (int)sw.ElapsedMilliseconds;
            if (wait > 0) _wake.WaitOne(wait);
        }

        try { _pc.Close(); } catch (Exception ignored) { SensorService.LogIgnored("SensorService.cs:98", ignored); }
    }

    static readonly HashSet<string> _logged = new();

    /// <summary>errors.log, rotated at 1 MB (the previous one is kept as errors.old.log) so logging never stops.</summary>
    static string LogPath()
    {
        var path = System.IO.Path.Combine(AppSettings.Dir, "errors.log");
        try
        {
            if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 1_000_000)
                System.IO.File.Move(path, System.IO.Path.Combine(AppSettings.Dir, "errors.old.log"), overwrite: true);
        }
        catch { /* another copy is rotating it */ }
        return path;
    }

    /// <summary>Appends an error to %AppData%\PCMonitor\errors.log, each distinct error once per run.</summary>
    public static void LogError(string where, Exception e)
    {
        try
        {
            lock (_logged) { if (!_logged.Add(where + e.GetType().Name + e.Message)) return; }
            var path = LogPath();
            System.IO.Directory.CreateDirectory(AppSettings.Dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(AppSettings.Dir, "errors.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{where}] {e}" + Environment.NewLine + Environment.NewLine);
        }
        catch { }
    }

    static readonly HashSet<string> _ignored = new();

    /// <summary>
    /// For failures the app deliberately carries on after (a process that exited, a sensor that vanished): logged once per place
    /// per run, marked [ignored], so they're visible when something is actually wrong without filling the log.
    /// </summary>
    public static void LogIgnored(string where, Exception e)
    {
        lock (_ignored) { if (!_ignored.Add(where + e.GetType().Name)) return; }
        try
        {
            var path = LogPath();
            System.IO.Directory.CreateDirectory(AppSettings.Dir);
            System.IO.File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [ignored] [{where}] {e.GetType().Name}: {e.Message}" + Environment.NewLine);
        }
        catch { /* logging must never throw */ }
    }

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        _thread?.Join(3000);
    }

    // ---------------------------------------------------------------- reading

    static void UpdateAll(IHardware h)
    {
        h.Update();
        foreach (var sub in h.SubHardware) UpdateAll(sub);
    }

    IHardware? _placeholderChip;

    /// <summary>
    /// A Super I/O chip that is detected but not really supported reads every fan as 0 RPM
    /// and every voltage as one or two constant values (2.04 V / 4.08 V on the NCT6701D).
    /// </summary>
    static bool IsPlaceholderChip(IHardware chip)
    {
        var fans = chip.Sensors.Where(x => x.SensorType == SensorType.Fan).ToList();
        var volts = chip.Sensors.Where(x => x.SensorType == SensorType.Voltage).Select(x => Clean(x.Value)).Where(v => v != null).ToList();
        return fans.Count > 0 && fans.All(f => (Clean(f.Value) ?? 0) == 0)
            && volts.Count >= 4 && volts.Select(v => Math.Round(v!.Value, 2)).Distinct().Count() <= 2;
    }

    static readonly System.Text.RegularExpressions.Regex Digits = new(@"\d+");

    /// <summary>
    /// Same idea as <see cref="IsPlaceholderChip"/>, per sensor family: without admin rights the CPU driver can't read
    /// per-core values and returns one constant for all of them (every "Core #n VID" at 1.550 V, every core power at 0 W).
    /// Four or more sensors of one family that have never moved and all agree aren't real readings.
    /// </summary>
    public static HashSet<ISensor> UnreadSensors(IHardware h)
    {
        var sensors = h.Sensors.ToList();
        var idx = UnreadIndexes(sensors.Select(x => (x.SensorType, x.Name, x.Value, x.Min, x.Max)).ToList());
        return idx.Select(i => sensors[i]).ToHashSet();
    }

    /// <summary>The rule behind <see cref="UnreadSensors"/> on plain values, so it can be tested against sensor dumps from real PCs.</summary>
    public static List<int> UnreadIndexes(IReadOnlyList<(SensorType type, string name, float? value, float? min, float? max)> sensors)
    {
        var bad = new List<int>();
        foreach (var g in Enumerable.Range(0, sensors.Count)
                     .Where(i => sensors[i].type is SensorType.Voltage or SensorType.Power or SensorType.Clock or SensorType.Temperature)
                     .GroupBy(i => (sensors[i].type, Digits.Replace(sensors[i].name, "#"))))
        {
            var list = g.ToList();
            if (list.Count < 4) continue;
            if (list.Select(i => Clean(sensors[i].value) is float v ? Math.Round(v, 3) : double.NaN).Distinct().Count() == 1
                && list.All(i => Clean(sensors[i].min) == Clean(sensors[i].max)))
                bad.AddRange(list);
        }
        return bad;
    }

    static IEnumerable<IHardware> Flatten(IHardware h)
    {
        yield return h;
        foreach (var sub in h.SubHardware)
            foreach (var x in Flatten(sub)) yield return x;
    }

    static IEnumerable<ISensor> SensorsOf(IHardware h) => Flatten(h).SelectMany(x => x.Sensors);

    static float? Clean(float? v) => v is float f && !float.IsNaN(f) && !float.IsInfinity(f) ? f : null;

    /// <summary>Value that has to be positive to mean anything (temps, clocks, power when the driver is missing read 0).</summary>
    static float? Pos(ISensor? s) => Clean(s?.Value) is float f && f > 0 ? f : null;
    static float? Val(ISensor? s) => Clean(s?.Value);

    /// <summary>Data sensors were GB in older library builds and are bytes in newer ones; always return GB.</summary>
    static float? Gb(ISensor? s) => Val(s) is float v ? (v > 1e6f ? v / (1024f * 1024 * 1024) : v) : null;

    static ISensor? Find(IHardware h, SensorType type, params string[] names)
    {
        var sensors = SensorsOf(h).Where(s => s.SensorType == type).ToList();
        foreach (var n in names)
        {
            var hit = sensors.FirstOrDefault(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return null;
    }

    static ISensor? FindStarts(IHardware h, SensorType type, string prefix) =>
        SensorsOf(h).FirstOrDefault(s => s.SensorType == type && s.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public static bool IsJunkAdapter(string name) =>
        name.Contains("Filter", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("QoS", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("WFP", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Kernel Debugger", StringComparison.OrdinalIgnoreCase);

    static readonly System.Text.RegularExpressions.Regex CoreLoadRx = new(@"^CPU Core #(\d+)(?: Thread #\d+)?$");
    static readonly System.Text.RegularExpressions.Regex CoreRx = new(@"^Core #(\d+)( \(Effective\)| \(SMU\))?$");

    static void ReadCores(IHardware cpu, Snapshot s)
    {
        var loads = new Dictionary<int, List<float>>();
        var clock = new Dictionary<int, float?>();
        var eff = new Dictionary<int, float?>();
        var temp = new Dictionary<int, float?>();
        var power = new Dictionary<int, float?>();
        foreach (var x in SensorsOf(cpu))
        {
            if (x.SensorType == SensorType.Load)
            {
                var m = CoreLoadRx.Match(x.Name);
                if (m.Success && Val(x) is float v)
                {
                    int i = int.Parse(m.Groups[1].Value);
                    if (!loads.TryGetValue(i, out var list)) loads[i] = list = new List<float>();
                    list.Add(v);
                }
                continue;
            }
            var c = CoreRx.Match(x.Name);
            if (!c.Success) continue;
            int n = int.Parse(c.Groups[1].Value);
            string suffix = c.Groups[2].Value;
            switch (x.SensorType)
            {
                case SensorType.Clock when suffix == "": clock[n] = Pos(x); break;
                case SensorType.Clock when suffix.Contains("Effective"): eff[n] = Pos(x); break;
                case SensorType.Temperature when suffix == "": temp[n] = Pos(x); break;
                case SensorType.Power: power[n] = Pos(x); break;
            }
        }
        // Without admin rights (no APIC ids) the library names each logical processor "CPU Core #n",
        // so an 8-core / 16-thread chip shows 16 "cores". Fold sibling threads back onto their core.
        int physical = clock.Count;
        if (physical > 0 && loads.Count > physical && loads.Count % physical == 0 && loads.Values.All(l => l.Count == 1))
        {
            int per = loads.Count / physical;
            loads = loads.GroupBy(kv => (kv.Key - 1) / per + 1).ToDictionary(g => g.Key, g => g.SelectMany(kv => kv.Value).ToList());
        }
        var ids = loads.Keys.Union(clock.Keys).OrderBy(i => i);
        foreach (int i in ids)
        {
            s.Cores.Add(new CoreStat(i,
                // With SMT a core's load is the busier of its two threads, like Task Manager's per-core view.
                loads.TryGetValue(i, out var l) ? l.Max() : null,
                clock.GetValueOrDefault(i), eff.GetValueOrDefault(i), temp.GetValueOrDefault(i), power.GetValueOrDefault(i)));
        }
        foreach (var x in SensorsOf(cpu).Where(x => x.SensorType == SensorType.Temperature && System.Text.RegularExpressions.Regex.IsMatch(x.Name, @"^CCD\d+ \(Tdie\)$") && Pos(x) != null))
            s.CcdTemps.Add(new NamedValue(x.Name.Replace(" (Tdie)", ""), Pos(x)));
    }

    readonly GpuActivity _gpuActivity = new();

    Snapshot Read()
    {
        _gpuActivity.Sample();
        bool gpuIdle = _gpuActivity.Gated && _gpuActivity.Idle;
        Nvml.Asleep = gpuIdle;
        // Asking an idle laptop GPU for readings wakes it up: leave it alone until something uses it.
        foreach (var h in _pc.Hardware)
            if (!(gpuIdle && h.HardwareType == HardwareType.GpuNvidia)) UpdateAll(h);

        var s = new Snapshot();
        var hw = _pc.Hardware.ToList();

        // Motherboard
        var board = hw.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard);
        if (board != null)
        {
            s.BoardName = board.Name;
            var superIo = board.SubHardware.FirstOrDefault(x => x.HardwareType == HardwareType.SuperIO);
            s.SuperIoName = superIo?.Name ?? "";
            s.SuperIoUnsupported = superIo != null && IsPlaceholderChip(superIo);
            if (s.SuperIoUnsupported) _placeholderChip = superIo;
            foreach (var sensor in SensorsOf(board))
            {
                if (sensor.SensorType == SensorType.Fan && Pos(sensor) is float rpm)
                    s.Fans.Add(new NamedValue(sensor.Name, rpm));
                // SuperIO chips report unconnected inputs as -55, 0 or 127; keep the plausible ones.
                if (sensor.SensorType == SensorType.Temperature && Val(sensor) is float t && t > 1 && t < 115)
                    s.Temps.Add(new NamedValue(sensor.Name, t));
            }
        }

        // CPU
        var cpu = hw.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        if (cpu != null)
        {
            s.CpuName = cpu.Name;
            s.CpuTemp = Pos(Find(cpu, SensorType.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core (Tctl)", "Core (Tdie)", "Core Max", "Core Average"))
                        ?? Pos(SensorsOf(cpu).FirstOrDefault(x => x.SensorType == SensorType.Temperature && Pos(x) != null));
            s.CpuCcdTemp = Pos(FindStarts(cpu, SensorType.Temperature, "CCD1"));
            s.CpuLoad = Val(Find(cpu, SensorType.Load, "CPU Total"));
            s.CpuClock = Pos(Find(cpu, SensorType.Clock, "Cores (Average)"));
            if (s.CpuClock == null)
            {
                var cores = SensorsOf(cpu).Where(x => x.SensorType == SensorType.Clock && x.Name.StartsWith("Core #") && !x.Name.Contains("Effective"))
                                          .Select(Pos).Where(v => v != null).ToList();
                if (cores.Count > 0) s.CpuClock = cores.Average();
            }
            s.CpuPower = Pos(Find(cpu, SensorType.Power, "Package", "CPU Package"));
            ReadCores(cpu, s);
        }

        // GPU: prefer a discrete card (NVIDIA first, then the one with the most memory).
        var gpus = hw.Where(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel).ToList();
        var gpu = gpus.OrderBy(g => g.HardwareType == HardwareType.GpuNvidia ? 0 : 1)
                      .ThenByDescending(g => Val(Find(g, SensorType.Data, "GPU Memory Total", "D3D Dedicated Memory Total")) ?? 0)
                      .FirstOrDefault();
        if (gpu != null)
        {
            s.GpuName = gpu.Name;
            s.GpuTemp = Pos(Find(gpu, SensorType.Temperature, "GPU Core"));
            s.GpuHotspot = Pos(Find(gpu, SensorType.Temperature, "GPU Hot Spot", "GPU Hotspot"));
            s.GpuMemTemp = Pos(Find(gpu, SensorType.Temperature, "GPU Memory Junction", "GPU Memory"));
            s.GpuLoad = Val(Find(gpu, SensorType.Load, "GPU Core"));
            s.GpuClock = Pos(Find(gpu, SensorType.Clock, "GPU Core"));
            s.GpuMemClock = Pos(Find(gpu, SensorType.Clock, "GPU Memory"));
            s.GpuPower = Pos(Find(gpu, SensorType.Power, "GPU Package", "GPU Power", "GPU Core"));
            s.GpuFanRpm = Val(SensorsOf(gpu).FirstOrDefault(x => x.SensorType == SensorType.Fan));
            s.GpuFanPct = Val(SensorsOf(gpu).FirstOrDefault(x => x.SensorType == SensorType.Control));
            // The library has reported these in MB, GB and bytes across versions; scale both by what the total looks like.
            var used = Val(Find(gpu, SensorType.Data, "GPU Memory Used", "D3D Dedicated Memory Used"));
            var total = Val(Find(gpu, SensorType.Data, "GPU Memory Total", "D3D Dedicated Memory Total"));
            float toMb = total switch { > 1e7f => 1f / (1024 * 1024), > 1000f => 1f, > 0f => 1024f, _ => 1f };
            s.VramUsed = used * toMb;
            s.VramTotal = total * toMb;
        }

        // No NVIDIA GPU from the library (seen on some laptops): read it from NVIDIA's driver directly, or explain why it's silent.
        // Test hook PCMONITOR_TEST_GPU: "nvml" pretends the library missed the card, "off" also pretends NVML can't see it.
        string? fake = Environment.GetEnvironmentVariable("PCMONITOR_TEST_GPU");
        bool libraryHasNvidia = fake is not ("nvml" or "off") && gpus.Any(g => g.HardwareType == HardwareType.GpuNvidia);
        if (gpuIdle && (libraryHasNvidia || _gpuActivity.Name != null))
        {
            // Idle laptop GPU: what Windows knows, nothing from the GPU itself.
            s.GpuIdle = true;
            if (!libraryHasNvidia) s.GpuName = _gpuActivity.Name!;
            s.GpuTemp = s.GpuHotspot = s.GpuMemTemp = s.GpuClock = s.GpuMemClock = s.GpuPower = s.GpuFanRpm = s.GpuFanPct = null;
            s.GpuLoad = _gpuActivity.Load ?? 0;
            s.VramUsed = _gpuActivity.VramUsedMb ?? s.VramUsed;
            s.VramTotal = _gpuActivity.VramTotalMb ?? s.VramTotal;
        }
        else if (!libraryHasNvidia)
        {
            if (fake == "off")
            {
                s.GpuName = gpus.FirstOrDefault(g => g.HardwareType != HardwareType.GpuNvidia)?.Name ?? "";
                (s.GpuNoteTitle, s.GpuNoteDetail) = NvidiaPresence.Describe(NvidiaPresence.State.Off, "NVIDIA GeForce RTX 5050 Laptop GPU", 0);
            }
            else if (Nvml.ReadGpu() is { } n)
            {
                s.GpuFromNvml = true;
                s.GpuName = n.Name;
                s.GpuTemp = n.Temp; s.GpuLoad = n.Load; s.GpuClock = n.Clock; s.GpuMemClock = n.MemClock; s.GpuPower = n.Power;
                s.GpuHotspot = null; s.GpuMemTemp = null; s.GpuFanRpm = null; s.GpuFanPct = n.FanPct;
                s.VramUsed = n.VramUsedMb; s.VramTotal = n.VramTotalMb;
            }
            else (s.GpuNoteTitle, s.GpuNoteDetail) = NvidiaPresence.Note();
        }

        // Memory (+ DIMM temperatures when SPD access is available)
        foreach (var mem in hw.Where(h => h.HardwareType == HardwareType.Memory))
        {
            if (mem.Name == "Total Memory" || mem.Identifier.ToString() == "/ram")
            {
                s.RamUsed = Gb(Find(mem, SensorType.Data, "Memory Used"));
                s.RamAvail = Gb(Find(mem, SensorType.Data, "Memory Available"));
                s.RamLoad = Val(Find(mem, SensorType.Load, "Memory"));
            }
            else
            {
                // DIMM sticks also expose their configured limits as "temperatures"; only the live reading is named "DIMM #n".
                foreach (var t in SensorsOf(mem).Where(x => x.SensorType == SensorType.Temperature && x.Name.StartsWith("DIMM") && Pos(x) != null))
                    s.Temps.Add(new NamedValue("RAM " + t.Name, Pos(t)));
            }
        }

        // AIO / fan controllers (NZXT Kraken, Corsair Commander, ...)
        foreach (var ctl in hw.Where(h => h.HardwareType is HardwareType.Cooler or HardwareType.EmbeddedController))
        {
            foreach (var x in SensorsOf(ctl))
            {
                if (x.SensorType == SensorType.Fan && Pos(x) is float rpm) s.Fans.Add(new NamedValue($"{ctl.Name} {x.Name}", rpm));
                if (x.SensorType == SensorType.Temperature && Pos(x) is float t) s.Temps.Add(new NamedValue($"{ctl.Name} {x.Name}", t));
            }
        }

        // Storage
        foreach (var d in hw.Where(h => h.HardwareType == HardwareType.Storage))
        {
            var ds = new DriveStat
            {
                Name = d.Name,
                Temp = Pos(Find(d, SensorType.Temperature, "Temperature", "Composite Temperature")) ?? Pos(SensorsOf(d).FirstOrDefault(x => x.SensorType == SensorType.Temperature && !x.Name.Contains("Warning") && !x.Name.Contains("Critical"))),
                Used = Val(Find(d, SensorType.Load, "Used Space")),
                Read = Val(Find(d, SensorType.Throughput, "Read Rate")),
                Write = Val(Find(d, SensorType.Throughput, "Write Rate")),
                Life = Val(Find(d, SensorType.Level, "Life", "Remaining Life")),
                PercentUsed = Val(Find(d, SensorType.Level, "Percentage Used")),
                Spare = Val(Find(d, SensorType.Level, "Available Spare")),
                SpareThreshold = Val(Find(d, SensorType.Level, "Available Spare Threshold")),
                DataReadGb = Gb(Find(d, SensorType.Data, "Data Read", "Total Bytes Read")),
                DataWrittenGb = Gb(Find(d, SensorType.Data, "Data Written", "Total Bytes Written")),
                PowerOnHours = Val(Find(d, SensorType.Factor, "Power On Hours")),
                PowerOnCount = Val(Find(d, SensorType.Factor, "Power On Count", "Power Cycles")),
                TotalGb = Gb(Find(d, SensorType.Data, "Total Space")),
                FreeGb = Gb(Find(d, SensorType.Data, "Free Space")),
                TempWarning = Pos(Find(d, SensorType.Temperature, "Warning Temperature")),
                TempCritical = Pos(Find(d, SensorType.Temperature, "Critical Temperature")),
            };
            // Without admin rights the SMART sensors exist but all read 0; treat that as "not available".
            if ((ds.Spare ?? 0) == 0 && (ds.SpareThreshold ?? 0) == 0 && (ds.PercentUsed ?? 0) == 0 && ds.Life == null && ds.PowerOnHours == null)
                ds.Spare = ds.SpareThreshold = ds.PercentUsed = null;
            if (d is LibreHardwareMonitor.Hardware.Storage.ISmart smart)
            {
                try
                {
                    foreach (var a in smart.Attributes)
                        ds.Attributes.Add((a.Id, a.Name, a.Value, a.Threshold));
                }
                catch (Exception ignored) { SensorService.LogIgnored("SensorService.cs:392", ignored); }
            }
            s.Drives.Add(ds);
        }

        // Network: the adapter that has moved the most data is the one in use.
        var nic = hw.Where(h => h.HardwareType == HardwareType.Network && !IsJunkAdapter(h.Name))
                    .OrderByDescending(h => (Val(Find(h, SensorType.Data, "Data Downloaded")) ?? 0) + (Val(Find(h, SensorType.Data, "Data Uploaded")) ?? 0))
                    .FirstOrDefault();
        if (nic != null)
        {
            s.NetName = nic.Name;
            s.NetUp = Val(Find(nic, SensorType.Throughput, "Upload Speed"));
            s.NetDown = Val(Find(nic, SensorType.Throughput, "Download Speed"));
        }

        // Flat list for the "All sensors" view
        foreach (var h in hw)
        {
            if (h.HardwareType == HardwareType.Network && IsJunkAdapter(h.Name)) continue;
            foreach (var sub in Flatten(h))
            {
                string hwName = sub == h ? h.Name : $"{h.Name} › {sub.Name}";
                if (sub == _placeholderChip)
                {
                    s.All.Add(new SensorReading
                    {
                        Id = "note:" + sub.Identifier, Hardware = hwName, IsNote = true,
                        Name = "Chip not supported yet: its fan and voltage values are placeholders, so they're hidden",
                    });
                    continue;
                }
                var unread = UnreadSensors(sub);
                foreach (var x in sub.Sensors.OrderBy(x => x.SensorType).ThenBy(x => x.Index))
                {
                    bool blank = unread.Contains(x) || (x.SensorType is SensorType.Power or SensorType.Clock or SensorType.Temperature && Clean(x.Value) == 0);
                    s.All.Add(new SensorReading
                    {
                        Id = x.Identifier.ToString(),
                        Hardware = hwName,
                        Name = x.Name,
                        Type = x.SensorType,
                        Value = blank ? null : Clean(x.Value),
                        Min = blank ? null : Clean(x.Min),
                        Max = blank ? null : Clean(x.Max),
                    });
                }
            }
        }

        return s;
    }
}
