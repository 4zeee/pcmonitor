using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace PCMonitor;

/// <summary>
/// Frame rate of the game in the foreground, read from Intel/GameTechDev PresentMon's CSV stream.
/// PresentMon (MIT licence, by Intel) isn't bundled, to keep the download small: Settings downloads a signed copy
/// into the app's tools folder with one click. It needs admin rights (ETW), which the app has when started from the startup task.
/// </summary>
public sealed class FpsMonitor : IDisposable
{
    const string Session = "PCMonitorFps";

    Process? _proc;
    readonly object _lock = new();
    // pid -> the last 5 s of frames
    readonly Dictionary<int, Queue<Frame>> _frames = new();
    public string? Error { get; private set; }
    public bool Running => _proc is { HasExited: false };

    /// <summary>
    /// Finds PresentMon. An admin copy (which is what can actually read frame rates) only runs a PresentMon that sits in the app's
    /// own folder and carries a valid Intel signature: settings.json and %AppData% can be changed by any program, so a path from
    /// there would let that program run code as admin.
    /// </summary>
    public static string? Locate(string configured) => Locate(configured, AppPaths.IsElevated);

    public static string? Locate(string configured, bool elevated)
    {
        string here = AppPaths.BaseDir;
        var dirs = elevated ? new[] { here, AppPaths.ToolsDir } : new[] { here, AppPaths.ToolsDir, Path.Combine(AppSettings.Dir, "tools") };
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) candidates.Add(configured);
        foreach (var dir in dirs)
            if (Directory.Exists(dir)) candidates.AddRange(Directory.GetFiles(dir, "PresentMon*.exe").OrderByDescending(f => f));
        foreach (var c in candidates)
        {
            if (!elevated) return c;
            if (AppPaths.IsUnder(c, here) && Trusted(c)) return c;
        }
        return null;
    }

    static readonly Dictionary<string, (DateTime when, bool ok)> _trust = new(StringComparer.OrdinalIgnoreCase);
    static bool Trusted(string path)
    {
        var when = File.GetLastWriteTimeUtc(path);
        lock (_trust)
        {
            if (_trust.TryGetValue(path, out var t) && t.when == when) return t.ok;
            bool ok = PresentMonDownload.IsTrusted(path);
            _trust[path] = (when, ok);
            return ok;
        }
    }

    bool _v1Fallback;
    DateTime _startedAt;
    string _exe = "";
    long _rows;

    /// <summary>
    /// Insurance: if PresentMon exits with an error, or sends a header but no frames for 8 s while a game is in front,
    /// start it once more with --v1_metrics (the old column set), which every PresentMon 2.x supports.
    /// </summary>
    public void CheckFallback(bool gameInFront)
    {
        if (_v1Fallback || _exe.Length == 0) return;
        bool died = _proc is { HasExited: true } && _proc.ExitCode != 0;
        bool silent = Running && gameInFront && Interlocked.Read(ref _rows) == 0 && DateTime.Now - _startedAt > TimeSpan.FromSeconds(8);
        if (!died && !silent) return;
        _v1Fallback = true;
        SensorService.LogError("presentmon", new InvalidOperationException($"No frames with PresentMon 2 metrics ({(died ? "exited " + _proc!.ExitCode : "silent")}, {Error}); retrying with --v1_metrics"));
        var exe = _exe;
        Stop();
        Start(exe);
    }

    public void Start(string exe)
    {
        if (Running) return;
        Error = null;
        _exe = exe; _startedAt = DateTime.Now; Interlocked.Exchange(ref _rows, 0);
        try
        {
            // PresentMon 2 default metrics: frame time, whether and how long each frame was displayed, GPU busy time and
            // click-to-photon latency. The CSV is parsed by column name, so a PresentMon 1.x (v1 column names) still works.
            var psi = new ProcessStartInfo(exe,
                $"--output_stdout --no_console_stats --session_name {Session} --stop_existing_session --exclude dwm.exe" + (_v1Fallback ? " --v1_metrics" : ""))
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            _proc = Process.Start(psi);
            if (_proc == null) { Error = "PresentMon didn't start"; return; }
            var p = _proc;
            new Thread(() => ReadLoop(p)) { IsBackground = true, Name = "presentmon" }.Start();
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Error = e.Data.Trim(); };
            p.BeginErrorReadLine();
        }
        catch (Exception e) { Error = e.Message; }
    }

    /// <summary>Column positions in PresentMon's CSV header (v2 default names, v2 --v2_metrics names, or v1 names).</summary>
    public sealed class Columns
    {
        public int Pid = -1, FrameMs = -1, GpuBusy = -1, Displayed = -1, Dropped = -1, Latency = -1;
        public bool Ok => Pid >= 0 && FrameMs >= 0;

        public static Columns Parse(string header)
        {
            var cols = header.Split(',').Select(c => c.Trim()).ToArray();
            int Find(params string[] names) => Array.FindIndex(cols, c => names.Any(n => string.Equals(c, n, StringComparison.OrdinalIgnoreCase)));
            return new Columns
            {
                Pid = Find("ProcessID"),
                FrameMs = Find("MsBetweenPresents", "FrameTime"),
                GpuBusy = Find("MsGPUBusy", "GPUBusy", "msGPUActive"),
                Displayed = Find("MsBetweenDisplayChange", "DisplayedTime"),
                Dropped = Find("Dropped"),
                Latency = Find("MsClickToPhotonLatency", "ClickToPhotonLatency"),
            };
        }
    }

    public sealed record Frame(int Pid, long Tick, float Ms, float? GpuBusy, bool Displayed, float? Latency);

    /// <summary>One CSV row as a frame, or null for rows to skip.</summary>
    public static Frame? ParseRow(string line, Columns c, long tick)
    {
        var parts = line.Split(',');
        float? F(int i) => i >= 0 && i < parts.Length && float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : null;
        if (c.Pid >= parts.Length || !int.TryParse(parts[c.Pid], out int pid)) return null;
        if (F(c.FrameMs) is not float ms || ms <= 0) return null;
        // Not displayed: v1 says Dropped=1; v2 prints "NA" (or 0) where the display time would be.
        bool displayed = c.Dropped >= 0 ? parts.ElementAtOrDefault(c.Dropped)?.Trim() != "1"
                       : c.Displayed < 0 || F(c.Displayed) is > 0;
        float? lat = F(c.Latency) is float l && l > 0 ? l : null;
        return new Frame(pid, tick, ms, F(c.GpuBusy), displayed, lat);
    }

    void ReadLoop(Process p)
    {
        try
        {
            string? header = p.StandardOutput.ReadLine();
            if (header == null) return;
            var cols = Columns.Parse(header);
            if (!cols.Ok) { Error = "Unexpected PresentMon output"; return; }
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (ParseRow(line, cols, Environment.TickCount64) is not Frame f) continue;
                Interlocked.Increment(ref _rows);
                lock (_lock) Add(f);
            }
        }
        catch (Exception ignored) { SensorService.LogIgnored("FpsMonitor.cs:ReadLoop", ignored); }
    }

    /// <summary>Called with the lock held, for every frame PresentMon reports.</summary>
    void Add(Frame f)
    {
        if (!_frames.TryGetValue(f.Pid, out var q)) _frames[f.Pid] = q = new Queue<Frame>();
        q.Enqueue(f);
        while (q.Count > 0 && f.Tick - q.Peek().Tick > 5000) q.Dequeue();

        // Stutter: much slower than the frames around it (moving median of the last 60), so it works at any frame rate.
        if (!_recent.TryGetValue(f.Pid, out var r)) _recent[f.Pid] = r = new Queue<float>();
        if (r.Count >= 20 && IsStutter(f.Ms, Median(r)))
        {
            if (!_stutters.TryGetValue(f.Pid, out var sq)) _stutters[f.Pid] = sq = new Queue<long>();
            sq.Enqueue(f.Tick);
        }
        r.Enqueue(f.Ms);
        while (r.Count > 60) r.Dequeue();

        if (f.Pid == _sessionPid) _session.Add(f.Ms);
        if (_recording && (_recPid == 0 || _recPid == f.Pid))
        {
            if (_recPid == 0 && f.Pid == ForegroundPid()) _recPid = f.Pid;
            if (_recPid == f.Pid) _rec.Add(f.Ms);
        }
    }

    /// <summary>A hitch: over twice the moving median and at least 4 ms longer (so tiny wobbles at 500 FPS don't count).</summary>
    public static bool IsStutter(float ms, float median) => ms > median * 2 && ms - median >= 4;

    static float Median(IEnumerable<float> v) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? 0 : a[a.Length / 2]; }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    /// <summary>FPS over the last second and the 1% low over the last five, for the foreground app.</summary>
    public (float? fps, float? low1, string app) Read()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint fg);
        long now = Environment.TickCount64;
        lock (_lock)
        {
            foreach (var key in _frames.Keys.ToList())
                if (_frames[key].Count == 0 || now - _frames[key].Last().Tick > 5000) { _frames.Remove(key); _recent.Remove(key); }
            if (!_frames.TryGetValue((int)fg, out var q) || q.Count < 2) return (null, null, "");
            var lastSec = q.Where(f => now - f.Tick <= 1000).Select(f => f.Ms).ToList();
            float? fps = lastSec.Count > 0 ? 1000f / lastSec.Average() : null;
            float? low = FrameStats.Low(q.Select(f => f.Ms).ToList(), 0.01);
            string name = "";
            try { name = Process.GetProcessById((int)fg).ProcessName; } catch (ArgumentException) { /* the game just closed */ }
            return (fps, low, name);
        }
    }

    /// <summary>Extra numbers for the overlay, over the last two seconds of the app in front.</summary>
    public sealed class Detail
    {
        public float? DisplayedFps, LatencyMs, GpuBusyRatio;
        public string Bound = "";
    }

    public Detail ReadDetail()
    {
        int fg = ForegroundPid();
        long now = Environment.TickCount64;
        var d = new Detail();
        lock (_lock)
        {
            if (!_frames.TryGetValue(fg, out var q)) return d;
            var win = q.Where(f => now - f.Tick <= 2000).ToList();
            if (win.Count < 4) return d;
            double span = Math.Max(0.25, (win[^1].Tick - win[0].Tick) / 1000.0);
            d.DisplayedFps = (float)(win.Count(f => f.Displayed) / span);
            var lat = win.Where(f => f.Latency != null).Select(f => f.Latency!.Value).ToList();
            if (lat.Count > 0) d.LatencyMs = lat.Average();
            (d.Bound, d.GpuBusyRatio) = Bottleneck(win.Select(f => (f.Ms, f.GpuBusy)).ToList());
        }
        return d;
    }

    /// <summary>
    /// What limits the frame rate, from PresentMon's GPU busy time: when the GPU is busy for (nearly) the whole frame it's the
    /// bottleneck; when it sits idle for a good part of each frame, the CPU (or an FPS cap / V-Sync) is.
    /// </summary>
    public static (string text, float? ratio) Bottleneck(IReadOnlyList<(float ms, float? gpuBusy)> frames)
    {
        var withGpu = frames.Where(f => f.gpuBusy != null).ToList();
        if (withGpu.Count < 10) return ("", null);
        float ratio = withGpu.Sum(f => f.gpuBusy!.Value) / Math.Max(0.001f, withGpu.Sum(f => f.ms));
        string text = ratio >= 0.9f ? "GPU-bound" : ratio < 0.75f ? "CPU-bound (or FPS cap)" : "";
        return (text, Math.Min(1, ratio));
    }

    static int ForegroundPid() { GetWindowThreadProcessId(GetForegroundWindow(), out uint p); return (int)p; }

    /// <summary>Frame times (ms) of the app in front over the last couple of seconds, oldest first, for the overlay graph.</summary>
    public List<float> RecentFrameTimes(int ms = 2000)
    {
        int fg = ForegroundPid();
        long now = Environment.TickCount64;
        lock (_lock) return _frames.TryGetValue(fg, out var q) ? q.Where(f => now - f.Tick <= ms).Select(f => f.Ms).ToList() : new();
    }

    readonly Dictionary<int, Queue<float>> _recent = new();
    readonly Dictionary<int, Queue<long>> _stutters = new();

    /// <summary>Stutters (hitches against the moving median) of the app in front, in the last minute.</summary>
    public int StuttersLastMinute()
    {
        int fg = ForegroundPid();
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (!_stutters.TryGetValue(fg, out var q)) return 0;
            while (q.Count > 0 && now - q.Peek() > 60000) q.Dequeue();
            return q.Count;
        }
    }

    // Session: every frame of the game recorded as a session, in a histogram (constant memory for hours of play).
    int _sessionPid;
    FrameHistogram _session = new();

    public void BeginSession(int pid) { lock (_lock) { _sessionPid = pid; _session = new FrameHistogram(); } }

    /// <summary>Ends the session's frame capture and hands back its histogram (empty if no frames arrived).</summary>
    public FrameHistogram EndSession() { lock (_lock) { var h = _session; _sessionPid = 0; _session = new FrameHistogram(); return h; } }

    // Benchmark recording: every frame of the app that was in front when recording started.
    bool _recording;
    int _recPid;
    readonly List<float> _rec = new();
    long _recStart;
    public bool Recording => _recording;

    public void StartRecording() { lock (_lock) { _rec.Clear(); _recPid = 0; _recording = true; _recStart = Environment.TickCount64; } }

    public (string app, List<float> frames, double seconds) StopRecording()
    {
        lock (_lock)
        {
            _recording = false;
            string name = "";
            try { if (_recPid > 0) name = Process.GetProcessById(_recPid).ProcessName; } catch { name = "game"; }
            return (name, _rec.ToList(), (Environment.TickCount64 - _recStart) / 1000.0);
        }
    }

    public void Stop()
    {
        var p = _proc;
        _proc = null;
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(); } catch (Exception ignored) { SensorService.LogIgnored("FpsMonitor.cs:203", ignored); }
        // Killing PresentMon leaves its ETW session running; ask a fresh copy to close it.
        try
        {
            using var t = Process.Start(new ProcessStartInfo(p.StartInfo.FileName, $"--terminate_existing_session --session_name {Session}")
            { CreateNoWindow = true, UseShellExecute = false });
            t?.WaitForExit(3000);
        }
        catch (Exception ignored) { SensorService.LogIgnored("FpsMonitor.cs:211", ignored); }
        lock (_lock) { _frames.Clear(); _recent.Clear(); _stutters.Clear(); }
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Frame-time maths shared by the overlay, sessions and benchmarks, so they always agree.
/// "1% low" here = the average FPS of the slowest 1% of frames (the "average of the worst frames" method; tools such as
/// CapFrameX also offer a percentile variant, which reads a little higher).
/// </summary>
public static class FrameStats
{
    public const string LowMethod = "1% low = average FPS of the slowest 1% of frames";

    /// <param name="frameMs">Frame times in milliseconds.</param>
    /// <param name="fraction">0.01 for the 1% low, 0.001 for the 0.1% low.</param>
    public static float? Low(IReadOnlyCollection<float> frameMs, double fraction)
    {
        if (frameMs.Count < 2) return null;
        int n = Math.Max(1, (int)(frameMs.Count * fraction));
        float worstAvg = frameMs.OrderByDescending(x => x).Take(n).Average();
        return worstAvg > 0 ? 1000f / worstAvg : null;
    }

    public static float? Average(IReadOnlyCollection<float> frameMs) => frameMs.Count == 0 ? null : 1000f / frameMs.Average();

    /// <summary>Top of the frame-time graph: room above the slowest recent frame, never squashed below a 60 FPS frame.</summary>
    public static double GraphScale(IReadOnlyList<float> frameMs) =>
        Math.Clamp(frameMs.Count == 0 ? 33.3 : frameMs.Max() * 1.25, 16.7, 100);
}

/// <summary>
/// Frame times of a whole session in 0.05 ms buckets (up to 1 s; slower frames go in the last bucket with their real time
/// kept in the sum). Gives the session's real average, 1% and 0.1% lows without keeping millions of frames.
/// </summary>
public sealed class FrameHistogram
{
    const float Step = 0.05f;
    const int Buckets = 20000;
    readonly int[] _n = new int[Buckets];
    readonly double[] _sum = new double[Buckets];
    public long Count { get; private set; }
    public double TotalMs { get; private set; }

    public void Add(float ms)
    {
        if (ms <= 0 || float.IsNaN(ms)) return;
        int i = Math.Min(Buckets - 1, (int)(ms / Step));
        _n[i]++; _sum[i] += ms;
        Count++; TotalMs += ms;
    }

    public float? AverageFps => Count < 2 || TotalMs <= 0 ? null : (float)(Count * 1000.0 / TotalMs);

    /// <summary>Average FPS of the slowest <paramref name="fraction"/> of frames (same method as <see cref="FrameStats.Low"/>).</summary>
    public float? Low(double fraction)
    {
        if (Count < 2) return null;
        long want = Math.Max(1, (long)(Count * fraction)), got = 0;
        double sum = 0;
        for (int i = Buckets - 1; i >= 0 && got < want; i--)
        {
            if (_n[i] == 0) continue;
            long take = Math.Min(_n[i], want - got);
            sum += _sum[i] / _n[i] * take; // frames in one bucket are within 0.05 ms of each other
            got += take;
        }
        return sum > 0 ? (float)(got * 1000.0 / sum) : null;
    }
}
