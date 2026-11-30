using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace PCMonitor;

/// <summary>Session highlights, latency guide, driver history, long-term trend, network tests, per-app network graph.</summary>
public partial class MainWindow
{
    void InitReports()
    {
        Loaded += async (_, _) =>
        {
            await Task.Delay(15000);
            Safe("drivers", CheckDriverChange);
        };
    }

    // ------------------------------------------------------------- library

    // ---------------------------------------------------- sessions extras

    static string SnapshotDiff(GameSession before, GameSession now)
    {
        var d = new List<string>();
        if (before.Driver != null && now.Driver != null && before.Driver != now.Driver) d.Add($"driver {before.Driver} → {now.Driver}");
        if (before.RamMts != null && now.RamMts != null && before.RamMts != now.RamMts) d.Add($"RAM {before.RamMts} → {now.RamMts} MT/s");
        if (before.GpuPowerLimitW is float a && now.GpuPowerLimitW is float b && Math.Abs(a - b) > 2) d.Add($"GPU power limit {a:0} → {b:0} W");
        if (before.Profile != now.Profile && (before.Profile ?? now.Profile) != null) d.Add($"profile {before.Profile ?? "none"} → {now.Profile ?? "none"}");
        return d.Count == 0 ? "" : " Changed since then: " + string.Join(", ", d) + ".";
    }

    void HighlightsCard(List<GameSession> all)
    {
        var week = all.Where(x => x.Start > DateTime.Now.AddDays(-7)).ToList();
        if (week.Count < 2) return;
        var box = new Border { Background = Res<Brush>("Raised"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 12) };
        var sp = new StackPanel(); box.Child = sp;
        sp.Children.Add(new TextBlock { Text = "THIS WEEK'S HIGHLIGHTS", Style = Res<Style>("CardTitle") });
        var longest = week.OrderByDescending(x => x.Minutes).First();
        sp.Children.Add(new TextBlock { Text = $"Longest: {longest.App}, {Dur(longest.Minutes)} on {longest.Start:ddd}", Foreground = Res<Brush>("Fg"), Margin = new Thickness(0, 4, 0, 0) });
        // Best relative to that game's usual FPS.
        var best = week.Where(x => x.FpsAvg != null).Select(x =>
        {
            var same = all.Where(o => o.App == x.App && o.FpsAvg != null).ToList();
            return (x, gain: same.Count >= 2 ? x.FpsAvg!.Value - same.Average(o => o.FpsAvg!.Value) : 0f);
        }).OrderByDescending(t => t.gain).FirstOrDefault();
        if (best.x != null && best.gain > 1) sp.Children.Add(new TextBlock { Text = $"Smoothest: {best.x.App} on {best.x.Start:ddd}, {best.gain:0} FPS above its usual", Foreground = Res<Brush>("Fg") });
        var hottest = week.Where(x => x.GpuTempMax != null).OrderByDescending(x => x.GpuTempMax).FirstOrDefault();
        if (hottest != null) sp.Children.Add(new TextBlock { Text = $"Hottest: {hottest.App}, GPU up to {Deg(hottest.GpuTempMax)}", Foreground = Res<Brush>("Fg") });
        SessionList.Children.Add(box);
    }

    void LatencyCard(Panel host)
    {
        NewCard(host, "LOW LATENCY AND SMOOTHNESS", out var b);
        int hz = MaxRefresh() ?? 60;
        int cap = hz - Math.Max(3, hz / 40); // a few FPS under the refresh rate keeps variable refresh active
        string gpu = _last?.GpuName ?? "";
        bool amd = gpu.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || gpu.StartsWith("AMD", StringComparison.OrdinalIgnoreCase);
        bool intel = gpu.Contains("Intel", StringComparison.OrdinalIgnoreCase) || gpu.Contains("Arc", StringComparison.OrdinalIgnoreCase);
        Para(b, $"These live in the graphics driver's own settings, which other apps can't read, so here's the recommended setup for a {hz} Hz monitor with variable refresh (G-Sync / FreeSync):", null, 12.5, 0);
        string[] lines = amd ? new[]
        {
            "In games with AMD Anti-Lag 2: turn it on. It cuts input lag the most.",
            "AMD Software → Display: turn on AMD FreeSync for this monitor.",
            $"AMD Software → Gaming → Graphics: Radeon Anti-Lag on, Wait for Vertical Refresh off, Frame Rate Target Control at {cap} FPS.",
            $"In games: V-Sync off. Capping a few FPS under {hz} keeps FreeSync active and avoids tearing and lag spikes.",
        } : intel ? new[]
        {
            "In games with Intel XeLL or a low-latency option: turn it on.",
            "Intel Graphics Software → Display: turn on Adaptive Sync for this monitor.",
            $"Cap the frame rate a few FPS under {hz} (in the game, or with Intel's frame limiter) so Adaptive Sync stays active.",
        } : new[]
        {
            "In games with NVIDIA Reflex: turn it on (On + Boost if you're CPU-limited). It cuts input lag the most.",
            "NVIDIA Control Panel → Set up G-SYNC: enable for full screen and windowed mode.",
            $"NVIDIA Control Panel → Manage 3D settings: Vertical sync On, Low Latency Mode On (Ultra only for games without Reflex), Max frame rate {cap}.",
            $"In games: V-Sync off (the driver handles it). Capping a few FPS under {hz} keeps G-Sync active and avoids tearing and lag spikes.",
        };
        foreach (var line in lines) Para(b, "• " + line, Res<Brush>("Fg"), 12.5, 6);
        if (amd) Btn(b, "Open AMD Software", () => Open("shell:AppsFolder\\AdvancedMicroDevicesInc-RSXCM_fhmx3h6dzfmvj!App"));
        else if (!intel) Btn(b, "Open NVIDIA Control Panel", () => Open("shell:AppsFolder\\NVIDIACorp.NVIDIAControlPanel_56jk4scgqyzce!NVIDIACorp.NVIDIAControlPanel"));
    }

    // ------------------------------------------------------ driver history

    sealed class DriverRec { public DateTime When { get; set; } public string Gpu { get; set; } = ""; public string Chipset { get; set; } = ""; public string Bios { get; set; } = ""; }
    static string DriverFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "driver-history.json");
    static List<DriverRec> LoadDrivers() { try { if (File.Exists(DriverFile)) return JsonSerializer.Deserialize<List<DriverRec>>(File.ReadAllText(DriverFile)) ?? new(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:285", ignored); } return new(); }

    void CheckDriverChange()
    {
        if (_testMode || _sys == null) return;
        var rec = new DriverRec { When = DateTime.Now, Gpu = _sys.GpuDriver, Chipset = SysTools.InstalledVersion("AMD Chipset Software") ?? "", Bios = _sys.BiosVersion };
        var all = LoadDrivers();
        var last = all.LastOrDefault();
        if (last == null || last.Gpu != rec.Gpu || last.Chipset != rec.Chipset || last.Bios != rec.Bios)
        {
            all.Add(rec);
            try { AppSettings.WriteAtomic(DriverFile, JsonSerializer.Serialize(all.TakeLast(100))); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:296", ignored); }
        }
        if (_cfg.LastDriver.Length > 0 && rec.Gpu.Length > 0 && _cfg.LastDriver != rec.Gpu)
        {
            _cfg.DriverChangedAt = DateTime.Now;
            Notify("Graphics driver updated", $"{_cfg.LastDriver} → {rec.Gpu}. Each game rebuilds its shaders the first time you launch it, so expect some stutter for the first few minutes in each.", Forms.ToolTipIcon.Info, false);
        }
        if (rec.Gpu.Length > 0) _cfg.LastDriver = rec.Gpu;
        _cfg.Save();
    }

    void DriverCard(Panel host)
    {
        var c = new Border { Style = Res<Style>("CardStyle"), Width = 420 };
        var b = new StackPanel(); c.Child = b; host.Children.Add(c);
        b.Children.Add(new TextBlock { Text = "DRIVER AND BIOS HISTORY", Style = Res<Style>("CardTitle") });
        var all = LoadDrivers();
        if (all.Count == 0) b.Children.Add(new TextBlock { Text = "Recording starts now: every driver or BIOS change is noted here.", Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        foreach (var r in all.AsEnumerable().Reverse().Take(8)) Stat(b, r.When.ToString("d MMM yyyy", CultureInfo.CurrentCulture), 12.5).Text = $"GPU {r.Gpu} · chipset {(r.Chipset.Length > 0 ? r.Chipset : "?")} · BIOS {r.Bios}";
        b.Children.Add(new TextBlock { Text = "If a new driver causes problems: Device Manager → Display adapters → your GPU → Properties → Driver → Roll Back, or install the older version from NVIDIA's driver archive. A restore point before updating makes this easy.", Style = Res<Style>("Small"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        var row = new WrapPanel(); b.Children.Add(row);
        Btn(row, "NVIDIA driver archive", () => Open("https://www.nvidia.com/en-us/drivers/results/"));
        var msg = new TextBlock { Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap };
        Btn(row, "Back up installed drivers", async () =>
        {
            if (!_isAdmin) { msg.Text = "Needs admin rights."; return; }
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PCMonitor", $"DriverBackup-{DateTime.Now:yyyyMMdd}");
            Directory.CreateDirectory(dir);
            msg.Text = "Copying drivers (a few minutes, can be 1-3 GB)…";
            int rc = await Task.Run(() => { using var p = Process.Start(new ProcessStartInfo("pnputil.exe", $"/export-driver * \"{dir}\"") { CreateNoWindow = true, UseShellExecute = false })!; p.WaitForExit(); return p.ExitCode; });
            msg.Text = rc == 0 ? $"Saved to {dir}. To restore one: Device Manager → Update driver → Browse my computer → that folder." : $"pnputil returned {rc}.";
        }, "Copies every installed third-party driver to Documents\\PCMonitor so you can reinstall them offline");
        b.Children.Add(msg);
    }

    // ------------------------------------------------------------ boot time

    // ------------------------------------------------------- weekly report

    // ------------------------------------------------------- long-term trend

    // day -> [cpu load-temp sum, n, gpu load-temp sum, n, cpu idle-temp sum, n]
    Dictionary<string, double[]> _trendDays = new();
    bool _trendLoaded;
    static string TrendFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "trend.json");
    static Dictionary<string, double[]> LoadTrend() { try { if (File.Exists(TrendFile)) return JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(TrendFile)) ?? new(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:410", ignored); } return new(); }

    void TrackLongTerm(Snapshot s)
    {
        if (_testMode) return;
        if (!_trendLoaded) { _trendLoaded = true; _trendDays = LoadTrend(); }
        string k = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!_trendDays.TryGetValue(k, out var a)) _trendDays[k] = a = new double[6];
        // Only compare like with like, so a hot day of gaming doesn't look like dust: the CPU under heavy all-core load,
        // the GPU at (nearly) its power limit, and the CPU idle. A rising line at the same load means cooling got worse.
        if (s.CpuTemp is float ct && s.CpuLoad is float cl) { if (cl >= 80) { a[0] += ct; a[1]++; } else if (cl < 10) { a[4] += ct; a[5]++; } }
        _gpuLimitW ??= Nvml.PowerLimitW() ?? 0;
        bool gpuFull = s.GpuLoad >= 90 && (_gpuLimitW <= 0 || s.GpuPower >= _gpuLimitW * 0.85f);
        if (s.GpuTemp is float gt && gpuFull) { a[2] += gt; a[3]++; }
        if (_autoTick % 300 == 0) try { AppSettings.WriteAtomic(TrendFile, JsonSerializer.Serialize(_trendDays)); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:SaveTrend", ignored); }
    }

    float? _gpuLimitW;

    /// <summary>The "90 days" History range: one point per day from the long-term file.</summary>
    List<HistoryChart.Line> TrendLines(DateTime from)
    {
        var t = LoadTrend();
        foreach (var (k, v) in _trendDays) t[k] = v;
        HistoryChart.Line L(string name, int sum, int n, Color c) => new()
        {
            Name = name, Unit = " °C", Color = c,
            Points = t.Select(kv => (day: DateTime.Parse(kv.Key, CultureInfo.InvariantCulture).AddHours(12), v: kv.Value)).Where(x => x.day >= from && x.v[n] >= 60)
                      .OrderBy(x => x.day).Select(x => (x.day, x.v[sum] / x.v[n])).ToList(),
        };
        return new() { L("GPU at full power", 2, 3, GpuColor), L("CPU at 80%+ load", 0, 1, CpuColor), L("CPU idle", 4, 5, Theme.C("NetDown")) };
    }

    // --------------------------------------------------------- network extras

    void LagTestCard(Panel host)
    {
        NewCard(host, "LAG UNDER LOAD (BUFFERBLOAT)", out var b, 440);
        var res = Para(b, "Measures ping while the connection is busy downloading. If it shoots up, games lag whenever someone streams or a download runs. Takes about 20 seconds.", null, 12.5, 0);
        Btn(b, "Run lag test", async () =>
        {
            res.Foreground = Res<Brush>("Fg");
            try
            {
                res.Text = "Measuring idle ping…";
                var idle = await PingSeries(TimeSpan.FromSeconds(5));
                res.Text = "Measuring ping while downloading…";
                using var cts = new CancellationTokenSource();
                var load = NetSpeed.Run(_ => { }, cts.Token);
                await Task.Delay(2500);
                var busy = await PingSeries(TimeSpan.FromSeconds(8));
                cts.Cancel();
                try { await load; } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:456", ignored); }
                if (idle.Count == 0 || busy.Count == 0) { res.Text = "Pings didn't come back; try again."; return; }
                double Med(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s[s.Count / 2]; }
                double i0 = Med(idle), b0 = Med(busy), d = b0 - i0;
                string grade = d < 5 ? "A+" : d < 30 ? "A" : d < 60 ? "B" : d < 200 ? "C" : "F";
                res.Text = $"Grade {grade}: idle {i0:0} ms, under load {b0:0} ms (+{Math.Max(0, d):0} ms)." + (d >= 60 ? " Turn on SQM / Smart Queue (or QoS) in your router settings to fix this." : " Your connection stays responsive under load.");
                res.Foreground = d >= 60 ? Warm : Res<Brush>("GpuAccent");
            }
            catch (Exception e) { res.Text = "Test failed: " + e.Message; }
        });
    }

    async Task<List<double>> PingSeries(TimeSpan span)
    {
        var list = new List<double>();
        using var p = new Ping();
        var end = DateTime.Now + span;
        while (DateTime.Now < end)
        {
            try { var r = await p.SendPingAsync(_cfg.PingHost, 1000); if (r.Status == IPStatus.Success) list.Add(r.RoundtripTime); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:475", ignored); }
            await Task.Delay(200);
        }
        return list;
    }

    // ------------------------------------------------- per-app network graph

    readonly Dictionary<string, Queue<long>> _appNetHist = new();

    void RecordAppNet(IEnumerable<(string name, long[] v)> byApp)
    {
        var seen = new HashSet<string>();
        foreach (var (name, v) in byApp) { seen.Add(name); if (!_appNetHist.TryGetValue(name, out var q)) _appNetHist[name] = q = new Queue<long>(); q.Enqueue(v[0] + v[1]); while (q.Count > 30) q.Dequeue(); }
        foreach (var (name, q) in _appNetHist) if (!seen.Contains(name)) { q.Enqueue(0); while (q.Count > 30) q.Dequeue(); }
    }

    FrameworkElement AppNetSpark(string name)
    {
        var c = new Canvas { Width = 90, Height = 18, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (_appNetHist.TryGetValue(name, out var q) && q.Count > 1)
        {
            var v = q.ToList(); double max = Math.Max(1, v.Max());
            var pl = new System.Windows.Shapes.Polyline { Stroke = Res<Brush>("NetDown"), StrokeThickness = 1.3 };
            for (int i = 0; i < v.Count; i++) pl.Points.Add(new Point(i * 90.0 / 29, 18 - v[i] / max * 16 - 1));
            c.Children.Add(pl);
        }
        return c;
    }
}
