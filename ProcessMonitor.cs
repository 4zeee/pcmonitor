using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace PCMonitor;

public sealed class ProcStat
{
    public int Pid;
    public string Name = "";
    public int Count = 1;          // >1 when grouped by app
    public float Cpu;              // % of the whole CPU
    public long MemBytes;          // private working set (what Task Manager shows)
    public float Gpu;              // busiest GPU engine, %
    public long VramBytes;         // dedicated GPU memory
}

/// <summary>
/// Samples per-process CPU, memory and GPU use from Windows performance counters every two seconds,
/// on its own thread. Reading whole categories at once is much cheaper than opening every process,
/// and works for protected processes too.
/// </summary>
public sealed class ProcessMonitor : IDisposable
{
    readonly AutoResetEvent _wake = new(false);
    Thread? _thread;
    volatile bool _running;
    public volatile bool Paused = true;

    public int IntervalMs { get; set; } = 2000;
    /// <summary>Set while nothing needs fresh per-process numbers (list hidden, GPU near idle, no game running): sample every ~10 s.</summary>
    public volatile bool Slow;
    public event Action<List<ProcStat>>? Updated;

    /// <summary>The most recent sample, for alerts that name the likely cause.</summary>
    public volatile List<ProcStat> Latest = new();

    Dictionary<string, CounterSample> _prevCpu = new();
    Dictionary<string, CounterSample> _prevGpu = new();

    public void Start()
    {
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "process-poll", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public void Poke() => _wake.Set();

    void Loop()
    {
        while (_running)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var list = Sample(full: !Paused);
                Latest = list;
                if (!Paused) Updated?.Invoke(list);
            }
            catch (Exception e) { SensorService.LogError("process sample", e); }
            int wait = IntervalMs - (int)sw.ElapsedMilliseconds;
            // Sample slower while nobody is looking at the list; alerts only need a rough picture.
            if (Paused) wait += Slow ? 8000 : 3000;
            if (wait > 0) _wake.WaitOne(wait);
        }
    }

    static readonly int Cores = Environment.ProcessorCount;

    /// <param name="full">Also read per-process VRAM (only shown in the process list).</param>
    List<ProcStat> Sample(bool full)
    {
        var byPid = new Dictionary<int, ProcStat>();

        // ---- CPU + memory from the Process category
        var cat = new PerformanceCounterCategory("Process").ReadCategory();
        var ids = cat["ID Process"];
        var cpu = cat["% Processor Time"];
        var mem = cat["Working Set - Private"];
        var nextCpu = new Dictionary<string, CounterSample>();
        foreach (InstanceData idd in ids.Values)
        {
            string inst = idd.InstanceName;
            if (inst is "_Total" or "Idle") continue;
            int pid = (int)idd.RawValue;
            if (pid == 0) continue;
            string key = inst + "|" + pid;
            var ps = new ProcStat { Pid = pid, Name = BaseName(inst) };
            if (cpu?[inst] is InstanceData c)
            {
                nextCpu[key] = c.Sample;
                if (_prevCpu.TryGetValue(key, out var prev))
                    ps.Cpu = Math.Max(0, CounterSample.Calculate(prev, c.Sample) / Cores);
            }
            if (mem?[inst] is InstanceData m) ps.MemBytes = m.RawValue;
            byPid[pid] = ps;
        }
        _prevCpu = nextCpu;

        // ---- GPU engines: instance names look like pid_1234_luid_0x..._phys_0_eng_0_engtype_3D
        try
        {
            var gcat = new PerformanceCounterCategory("GPU Engine").ReadCategory();
            var util = gcat["Utilization Percentage"];
            var nextGpu = new Dictionary<string, CounterSample>();
            var perEngine = new Dictionary<(int pid, string eng), float>();
            if (util != null)
            {
                foreach (InstanceData d in util.Values)
                {
                    string inst = d.InstanceName;
                    nextGpu[inst] = d.Sample;
                    if (!_prevGpu.TryGetValue(inst, out var prev)) continue;
                    float v = CounterSample.Calculate(prev, d.Sample);
                    if (v <= 0) continue;
                    int pid = PidOf(inst);
                    int e = inst.IndexOf("engtype_", StringComparison.Ordinal);
                    string eng = e >= 0 ? inst[(e + 8)..] : "";
                    perEngine[(pid, eng)] = perEngine.GetValueOrDefault((pid, eng)) + v;
                }
            }
            _prevGpu = nextGpu;
            foreach (var ((pid, _), v) in perEngine)
                if (byPid.TryGetValue(pid, out var ps)) ps.Gpu = Math.Min(100, Math.Max(ps.Gpu, v));

            if (full)
            {
                var mcat = new PerformanceCounterCategory("GPU Process Memory").ReadCategory();
                var ded = mcat["Dedicated Usage"];
                if (ded != null)
                    foreach (InstanceData d in ded.Values)
                        if (byPid.TryGetValue(PidOf(d.InstanceName), out var ps)) ps.VramBytes += d.RawValue;
            }
        }
        catch { /* GPU counters missing (old driver / no WDDM 2.4) */ }

        return byPid.Values.ToList();
    }

    static string BaseName(string inst)
    {
        int h = inst.LastIndexOf('#');
        return h > 0 ? inst[..h] : inst;
    }

    static int PidOf(string inst)
    {
        // "pid_1234_..."
        if (!inst.StartsWith("pid_", StringComparison.Ordinal)) return -1;
        int end = inst.IndexOf('_', 4);
        return end > 4 && int.TryParse(inst.AsSpan(4, end - 4), out int pid) ? pid : -1;
    }

    /// <summary>Merges processes with the same name (all chrome.exe, ...), like Task Manager's app groups.</summary>
    public static List<ProcStat> Group(List<ProcStat> list) =>
        list.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => new ProcStat
        {
            Pid = g.First().Pid,
            Name = g.Key,
            Count = g.Count(),
            Cpu = g.Sum(p => p.Cpu),
            MemBytes = g.Sum(p => p.MemBytes),
            Gpu = Math.Min(100, g.Sum(p => p.Gpu)),
            VramBytes = g.Sum(p => p.VramBytes),
        }).ToList();

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        _thread?.Join(2000);
    }
}
