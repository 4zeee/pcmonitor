using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PCMonitor;

// ===================================================================== ping

/// <summary>Pings one host every second off the UI thread and keeps a minute of results for loss %.</summary>
public sealed class PingMonitor : IDisposable
{
    readonly CancellationTokenSource _cts = new();
    readonly Queue<float?> _recent = new();

    /// <summary>Jitter over the last minute: the average change between one reply and the next, in ms.</summary>
    public float? Jitter { get; private set; }
    /// <summary>Longest run of lost pings in a row over the last minute (a burst hurts games more than scattered losses).</summary>
    public int WorstBurst { get; private set; }

    /// <summary>Jitter as games feel it: mean absolute difference between consecutive replies (timeouts skipped).</summary>
    public static float? JitterOf(IEnumerable<float?> rtts)
    {
        var ok = rtts.Where(r => r != null).Select(r => r!.Value).ToList();
        if (ok.Count < 3) return null;
        double sum = 0;
        for (int i = 1; i < ok.Count; i++) sum += Math.Abs(ok[i] - ok[i - 1]);
        return (float)(sum / (ok.Count - 1));
    }

    public static int BurstOf(IEnumerable<float?> rtts)
    {
        int worst = 0, run = 0;
        foreach (var r in rtts) { run = r == null ? run + 1 : 0; worst = Math.Max(worst, run); }
        return worst;
    }
    public string Host { get; set; } = "1.1.1.1";
    public event Action<float?, float>? Updated; // (latency ms or null on timeout, loss % over the last 60)

    public void Start() => Task.Run(Loop);

    async Task Loop()
    {
        using var ping = new Ping();
        while (!_cts.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            float? ms = null;
            try
            {
                var reply = await ping.SendPingAsync(Host, 1000);
                if (reply.Status == IPStatus.Success) ms = reply.RoundtripTime;
            }
            catch (Exception ignored) { SensorService.LogIgnored("Services.cs:38", ignored); }
            _recent.Enqueue(ms);
            while (_recent.Count > 60) _recent.Dequeue();
            float loss = 100f * _recent.Count(r => r == null) / _recent.Count;
            Jitter = JitterOf(_recent);
            WorstBurst = BurstOf(_recent);
            Updated?.Invoke(ms, loss);
            var left = TimeSpan.FromSeconds(1) - (DateTime.UtcNow - started);
            try { if (left > TimeSpan.Zero) await Task.Delay(left, _cts.Token); } catch (OperationCanceledException) { /* stopping */ }
        }
    }

    public void ResetStats() => _recent.Clear();
    public void Dispose() => _cts.Cancel();
}

// ================================================================== history

public sealed class HistoryPoint
{
    public DateTime Time;
    public readonly Dictionary<string, float> Values = new();
}

/// <summary>
/// Always-on rolling log: one CSV per day in %LocalAppData%\PCMonitor\history, one row every 5 seconds.
/// Columns are read back by header name so new columns can be added later.
/// </summary>
public sealed class HistoryStore
{
    public static readonly string[] Columns =
    {
        "cpu_temp", "cpu_load", "cpu_power", "cpu_clock",
        "gpu_temp", "gpu_hotspot", "gpu_load", "gpu_power", "vram_used_gb",
        "ram_load", "net_down_mbps", "net_up_mbps", "ping_ms",
    };

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "history");

    const int EverySeconds = 5;
    readonly Dictionary<string, (double sum, int n)> _acc = new();
    DateTime _bucketStart = DateTime.MinValue;
    StreamWriter? _file;
    DateTime _fileDay;

    public bool Enabled { get; set; } = true;
    public int KeepDays { get; set; } = 14;

    /// <summary>Feeds one sample (about once a second); writes the average of each 5 s bucket.</summary>
    public void Add(Snapshot s, float? ping)
    {
        if (!Enabled) return;
        var now = DateTime.Now;
        if (_bucketStart == DateTime.MinValue) _bucketStart = now;
        void A(string k, float? v) { if (v is float f && !float.IsNaN(f)) { var (sum, n) = _acc.GetValueOrDefault(k); _acc[k] = (sum + f, n + 1); } }
        A("cpu_temp", s.CpuTemp); A("cpu_load", s.CpuLoad); A("cpu_power", s.CpuPower); A("cpu_clock", s.CpuClock);
        A("gpu_temp", s.GpuTemp); A("gpu_hotspot", s.GpuHotspot); A("gpu_load", s.GpuLoad); A("gpu_power", s.GpuPower);
        A("vram_used_gb", s.VramUsed / 1024); A("ram_load", s.RamLoad);
        A("net_down_mbps", s.NetDown * 8 / 1e6f); A("net_up_mbps", s.NetUp * 8 / 1e6f); A("ping_ms", ping);

        if ((now - _bucketStart).TotalSeconds < EverySeconds) return;
        try { Write(_bucketStart, now); } catch (Exception ignored) { SensorService.LogIgnored("Services.cs:97", ignored); }
        _acc.Clear();
        _bucketStart = now;
    }

    void Write(DateTime bucket, DateTime now)
    {
        if (_file == null || _fileDay != now.Date)
        {
            _file?.Dispose();
            Directory.CreateDirectory(Dir);
            string path = Path.Combine(Dir, $"{now:yyyy-MM-dd}.csv");
            bool isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
            // FileShare.Read so the History tab can read today's file while it is being written.
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _file = new StreamWriter(fs) { AutoFlush = true };
            if (isNew) _file.WriteLine("time," + string.Join(",", Columns));
            _fileDay = now.Date;
            Prune();
        }
        var mid = bucket + (now - bucket) / 2;
        _file.WriteLine(mid.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "," + string.Join(",",
            Columns.Select(c => _acc.TryGetValue(c, out var a) && a.n > 0 ? (a.sum / a.n).ToString("0.##", CultureInfo.InvariantCulture) : "")));
    }

    void Prune()
    {
        try
        {
            foreach (var f in Directory.GetFiles(Dir, "*.csv"))
                if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    && day < DateTime.Today.AddDays(-KeepDays))
                    File.Delete(f);
        }
        catch (Exception ignored) { SensorService.LogIgnored("Services.cs:131", ignored); }
    }

    /// <summary>Reads every point between from and to (inclusive).</summary>
    public static List<HistoryPoint> Load(DateTime from, DateTime to)
    {
        var result = new List<HistoryPoint>();
        if (!Directory.Exists(Dir)) return result;
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            string path = Path.Combine(Dir, $"{day:yyyy-MM-dd}.csv");
            if (!File.Exists(path)) continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var r = new StreamReader(fs);
                string? header = r.ReadLine();
                if (header == null) continue;
                var cols = header.Split(',');
                string? line;
                while ((line = r.ReadLine()) != null)
                {
                    var parts = line.Split(',');
                    if (parts.Length < 2 || !DateTime.TryParseExact(parts[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) continue;
                    if (t < from || t > to) continue;
                    var p = new HistoryPoint { Time = t };
                    for (int i = 1; i < parts.Length && i < cols.Length; i++)
                        if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) p.Values[cols[i]] = v;
                    result.Add(p);
                }
            }
            catch (Exception ignored) { SensorService.LogIgnored("Services.cs:162", ignored); }
        }
        return result;
    }

    public void Dispose() => _file?.Dispose();
}

// =============================================================== power plans

public sealed record PowerPlan(Guid Id, string Name, bool Active);

public static class PowerPlans
{
    /// <summary>Windows' built-in plans have the same GUID in every language; their names are translated.</summary>
    public static readonly Dictionary<string, Guid> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Balanced"] = new("381b4222-f694-41f0-9685-ff5bb260df2e"),
        ["High performance"] = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"),
        ["Power saver"] = new("a1841308-3537-48fc-a0a1-f3ad3a1c3a6a"),
        ["Ultimate Performance"] = new("e9a42b02-d5df-448d-aa00-03f14749eb61"),
    };

    /// <summary>A plan by GUID, by built-in English name (matched by GUID, so it works on any Windows language), or by name.</summary>
    public static PowerPlan? Find(IReadOnlyList<PowerPlan> plans, string nameOrId)
    {
        if (Guid.TryParse(nameOrId, out var g)) return plans.FirstOrDefault(p => p.Id == g);
        if (Known.TryGetValue(nameOrId, out var k) && plans.FirstOrDefault(p => p.Id == k) is { } byGuid) return byGuid;
        return plans.FirstOrDefault(p => p.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase))
            ?? plans.FirstOrDefault(p => p.Name.Contains(nameOrId, StringComparison.OrdinalIgnoreCase));
    }

    static readonly Regex Line = new(@"([0-9a-fA-F-]{36})\s+\((.+?)\)(\s*\*)?");

    public static List<PowerPlan> List()
    {
        var plans = new List<PowerPlan>();
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powercfg.exe", "/list")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            foreach (Match m in Line.Matches(output))
                plans.Add(new PowerPlan(Guid.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim(), m.Groups[3].Success));
        }
        catch (Exception ignored) { SensorService.LogIgnored("Services.cs:190", ignored); }
        return plans;
    }

    public static void SetActive(Guid id)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powercfg.exe", $"/setactive {id}") { CreateNoWindow = true, UseShellExecute = false })!;
            p.WaitForExit(3000);
        }
        catch (Exception ignored) { SensorService.LogIgnored("Services.cs:201", ignored); }
    }
}
