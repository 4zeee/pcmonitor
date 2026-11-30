using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Forms = System.Windows.Forms;

namespace PCMonitor;

/// <summary>FPS benchmarks, global hotkeys, staged self-update, history export and network page extras.</summary>
public partial class MainWindow
{
    readonly AppIoMonitor _appIo = new();
    StackPanel? _appIoHost;

    void InitBenchmarksAndUpdates()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        t.Tick += (_, _) => { if (TabNet.IsChecked == true && _appIoHost != null) Safe("appio", RefreshAppIo); };
        t.Start();
        var u = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        u.Tick += (_, _) => { CheckStagedUpdate(); _ = MaybeCheckOnline(); };
        u.Start();
        Loaded += (_, _) => CheckStagedUpdate();
        // First online check a minute after start, so it never slows down opening the app.
        var first = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        first.Tick += (_, _) => { first.Stop(); _ = MaybeCheckOnline(); };
        first.Start();
        // The admin dump also exercises per-app I/O tracing so it can be checked from the dump.
        if (Environment.GetCommandLineArgs().Contains("--dump") && _isAdmin) _appIo.Start();
    }

    // -------------------------------------------------------- network extras

    void NetworkExtras(Panel wrap)
    {
        // By app
        NewCard(_netPage, "BY APP (LIVE)", out var ab);
        _appIoHost = new StackPanel(); ab.Children.Add(_appIoHost);
        if (!_isAdmin) _appIoHost.Children.Add(Lock("Per-app use needs admin"));
        else { if (!_testMode) _appIo.Start(); Para(_appIoHost, _appIo.Error != null ? "Couldn't start: " + _appIo.Error : "Measuring…", null, 12.5, 0); }

        // Speed test
        NewCard(wrap, "SPEED TEST", out var sb, 440);
        var res = Para(sb, "Download and upload against Cloudflare. About 20 s, uses 200–500 MB.", null, 12.5, 0);
        Btn(sb, "Run speed test", async () =>
        {
            res.Text = "Starting…"; res.Foreground = Res<Brush>("Fg");
            try
            {
                var (d, u, l) = await NetSpeed.Run(m => Dispatcher.InvokeAsync(() => res.Text = m), CancellationToken.None);
                res.Text = $"↓ {d:0} Mb/s   ↑ {u:0} Mb/s   ·   {l:0} ms" + (_cfg.ServerHosts.Count == 0 && Vpn.Active().Count > 0 ? "   (through your VPN)" : "");
            }
            catch (Exception e) { res.Text = "Speed test failed: " + e.Message; }
        });

        LagTestCard(wrap);

        // Game servers
        NewCard(wrap, "PING TO GAME SERVERS", out var gb, 440);
        Desc(gb, "Ping the servers you play on, by address or name.");
        var list = new StackPanel { Margin = new Thickness(0, 6, 0, 0) }; gb.Children.Add(list);
        foreach (var h in _cfg.ServerHosts.ToList())
        {
            var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = h, Foreground = Res<Brush>("Fg"), VerticalAlignment = VerticalAlignment.Center });
            var ms = new TextBlock { Text = "…", Foreground = Res<Brush>("Fg"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(ms, 1); g.Children.Add(ms);
            var rm = new Button { Content = "✕", Padding = new Thickness(0) };
            var hh = h;
            rm.Click += (_, _) => { _cfg.ServerHosts.Remove(hh); _cfg.Save(); BuildNetwork(); };
            Grid.SetColumn(rm, 2); g.Children.Add(rm);
            list.Children.Add(g);
            _ = PingLoop(h, ms);
        }
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var box = new TextBox { Width = 220 };
        var add = new Button { Content = "Add", Margin = new Thickness(8, 0, 0, 0) };
        add.Click += (_, _) => { string v = box.Text.Trim(); if (v.Length > 0 && v.Length < 256 && !_cfg.ServerHosts.Contains(v)) { _cfg.ServerHosts.Add(v); _cfg.Save(); BuildNetwork(); } };
        addRow.Children.Add(box); addRow.Children.Add(add);
        gb.Children.Add(addRow);
    }

    async Task PingLoop(string host, TextBlock tb)
    {
        using var p = new Ping();
        while (tb.IsLoaded || !tb.IsInitialized || TabNet.IsChecked == true)
        {
            if (TabNet.IsChecked != true) break;
            try
            {
                var r = await p.SendPingAsync(host, 1500);
                tb.Text = r.Status == IPStatus.Success ? $"{r.RoundtripTime} ms" : "no reply";
                tb.Foreground = r.Status != IPStatus.Success ? Hot : r.RoundtripTime >= 80 ? Warm : Res<Brush>("Fg");
            }
            catch { tb.Text = "can't resolve"; tb.Foreground = Hot; }
            await Task.Delay(3000);
        }
    }

    readonly Dictionary<int, string> _pidNames = new();

    void RefreshAppIo()
    {
        if (_appIoHost == null || !_appIo.Running) return;
        var rates = _appIo.Sample();
        string Name(int pid)
        {
            if (_pidNames.TryGetValue(pid, out var n)) return n;
            try { using var p = Process.GetProcessById(pid); n = pid == 4 ? "Windows (System)" : p.ProcessName; } catch { n = $"pid {pid}"; }
            return _pidNames[pid] = n;
        }
        var byApp = rates.GroupBy(kv => Name(kv.Key)).Select(g => (name: g.Key, v: Enumerable.Range(0, 4).Select(i => g.Sum(x => x.Value[i])).ToArray())).ToList();
        RecordAppNet(byApp);
        _appIoHost.Children.Clear();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        _appIoHost.Children.Add(grid);
        StackPanel Col(string title, int a, int b, string la, string lb, int col)
        {
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = title, Style = Res<Style>("CardTitle"), Margin = new Thickness(0, 0, 0, 6) });
            var top = byApp.Where(x => x.v[a] + x.v[b] > 0).OrderByDescending(x => x.v[a] + x.v[b]).Take(8).ToList();
            if (top.Count == 0) sp.Children.Add(new TextBlock { Text = "Nothing right now.", Style = Res<Style>("Small") });
            foreach (var (name, v) in top)
            {
                var tb = Stat(sp, name, 12.5);
                tb.Text = $"{la} {Fmt.Rate(v[a])}   {lb} {Fmt.Rate(v[b])}";
                if (a == 0 && tb.Parent is Grid row) { row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); var sp2 = AppNetSpark(name); Grid.SetColumn(sp2, 2); row.Children.Add(sp2); }
            }
            Grid.SetColumn(sp, col);
            grid.Children.Add(sp);
            return sp;
        }
        Col("NETWORK", 0, 1, "↓", "↑", 0);
        Col("DISK", 2, 3, "R", "W", 2);
    }

    // ----------------------------------------------------------- benchmarks

    static string BenchFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "benchmarks.json");
    static string BenchCsvDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PCMonitor", "Benchmarks");
    static List<BenchResult> LoadBench() { try { if (File.Exists(BenchFile)) return JsonSerializer.Deserialize<List<BenchResult>>(File.ReadAllText(BenchFile)) ?? new(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.BenchmarksAndUpdates.cs:LoadBench", ignored); } return new(); }

    int _benchLength;                  // seconds; 0 = until stopped
    DispatcherTimer? _benchTimer;
    readonly List<BenchResult> _benchPicked = new();

    void ToggleBenchmark()
    {
        if (_fps.Recording)
        {
            _benchTimer?.Stop(); _benchTimer = null;
            var (app, frames, secs) = _fps.StopRecording();
            EnsureFps();
            if (frames.Count < 60) { Notify("Benchmark", "Too few frames recorded (is PresentMon set up, and was a game in front?).", Forms.ToolTipIcon.Info, false); return; }
            var r = new BenchResult
            {
                When = DateTime.Now, App = app, Seconds = secs, Frames = frames.Count, Avg = FrameStats.Average(frames) ?? 0,
                Low1 = FrameStats.Low(frames, 0.01) ?? 0, Low01 = FrameStats.Low(frames, 0.001) ?? 0, WorstMs = frames.Max(),
                Stutters = BenchMath.Stutters(frames),
            };
            // Every frame, so runs can be graphed and compared later (and opened in a spreadsheet or CapFrameX-style tools).
            try
            {
                Directory.CreateDirectory(BenchCsvDir);
                string safe = string.Concat((app.Length > 0 ? app : "game").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                r.Csv = Path.Combine(BenchCsvDir, $"{safe}-{r.When:yyyyMMdd-HHmmss}.csv");
                BenchMath.SaveCsv(r.Csv, frames);
            }
            catch (Exception e) { SensorService.LogError("benchmark csv", e); r.Csv = ""; }
            var all = LoadBench(); all.Insert(0, r);
            try { Directory.CreateDirectory(Path.GetDirectoryName(BenchFile)!); AppSettings.WriteAtomic(BenchFile, JsonSerializer.Serialize(all.Take(100))); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.BenchmarksAndUpdates.cs:SaveBench", ignored); }
            Notify($"Benchmark: {app}", $"{r.Avg:0} FPS average, 1% low {r.Low1:0}, 0.1% low {r.Low01:0} over {secs:0} s.", Forms.ToolTipIcon.Info, false);
            if (TabSessions.IsChecked == true) BuildSessions();
        }
        else
        {
            string? exe = FpsMonitor.Locate(_cfg.PresentMonPath);
            if (exe == null || !_isAdmin) { Notify("Benchmark", exe == null ? "Benchmarks need PresentMon (Settings → Game overlay)." : "Benchmarks need admin rights.", Forms.ToolTipIcon.Info, false); return; }
            _fps.Start(exe);
            _fps.StartRecording();
            if (_benchLength > 0)
            {
                _benchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_benchLength) };
                _benchTimer.Tick += (_, _) => { if (_fps.Recording) ToggleBenchmark(); };
                _benchTimer.Start();
            }
            Notify("Benchmark recording", _benchLength > 0 ? $"Recording the game in front for {_benchLength} s." : "Recording the game in front. Press Ctrl+Alt+B again to stop.", Forms.ToolTipIcon.Info, false);
        }
    }

    void BenchCard(Panel host)
    {
        NewCard(host, "FPS BENCHMARK", out var b, help: "Replay the same scene after a settings or driver change, then tick two runs to compare. Every frame is saved as CSV in Documents → PCMonitor → Benchmarks.");
        Desc(b, "Ctrl+Alt+B to start and stop, in game too. Tick two runs to compare.");
        if (FpsMonitor.Locate(_cfg.PresentMonPath) == null) Btn(b, "Get PresentMon", () => OnDownloadPresentMon(this, new RoutedEventArgs()));
        else if (!_isAdmin) b.Children.Add(Lock("FPS needs admin"));
        var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; b.Children.Add(row);
        Btn(row, _fps.Recording ? "Stop recording" : "Start recording", ToggleBenchmark);
        var lenHost = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) }; row.Children.Add(lenHost);
        Choices(lenHost, new[] { ("Until I stop it", 0), ("30 s", 30), ("60 s", 60) }, _benchLength, v => _benchLength = v);
        var all = LoadBench();
        if (all.Count == 0) return;

        var chartHost = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        b.Children.Add(chartHost);
        void Redraw()
        {
            chartHost.Children.Clear();
            var runs = _benchPicked.Select(r => (r, frames: BenchMath.LoadCsv(r.Csv))).Where(x => x.frames.Count > 1).ToList();
            if (runs.Count == 0) { Para(chartHost, "Tick a run to see its frame times; tick two to compare.", null, 12.5, 0); return; }
            chartHost.Children.Add(BenchChart(runs.Select(x => (x.r.App + " " + x.r.When.ToString("d MMM HH:mm", CultureInfo.CurrentCulture), x.frames)).ToList()));
            if (runs.Count == 2)
            {
                var (a, z) = (runs[1].r, runs[0].r); // older first
                if (a.When > z.When) (a, z) = (z, a);
                string Pct(float n, float o) => o > 0 ? $"{(n - o) / o * 100:+0;-0;0}%" : "";
                Para(chartHost, $"Newer vs older: average {Pct(z.Avg, a.Avg)}, 1% low {Pct(z.Low1, a.Low1)}, 0.1% low {Pct(z.Low01, a.Low01)}, stutters {a.Stutters} → {z.Stutters}.", Res<Brush>("Fg"), 12.5, 6);
            }
        }
        foreach (var r in all.Take(12))
        {
            var prev = all.Skip(all.IndexOf(r) + 1).FirstOrDefault(x => x.App == r.App);
            string d = prev != null ? $"  ({(r.Avg - prev.Avg >= 0 ? "+" : "−")}{Math.Abs(r.Avg - prev.Avg):0} vs previous)" : "";
            var line = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new ColumnDefinition());
            var pick = new CheckBox { IsChecked = _benchPicked.Any(p => p.When == r.When), IsEnabled = File.Exists(r.Csv), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 8, 0), ToolTip = File.Exists(r.Csv) ? "Show in the graph" : "Recorded before frame saving (3.3)" };
            var rr = r;
            pick.Click += (_, _) =>
            {
                _benchPicked.RemoveAll(p => p.When == rr.When);
                if (pick.IsChecked == true) { _benchPicked.Insert(0, rr); while (_benchPicked.Count > 2) _benchPicked.RemoveAt(2); }
                BuildSessions();
            };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = $"{r.App} · {r.When:ddd d MMM HH:mm} · {r.Seconds:0} s", Foreground = Res<Brush>("Fg"), FontWeight = FontWeights.SemiBold, FontSize = 13 });
            text.Children.Add(new TextBlock { Text = $"{r.Avg:0} FPS average{d} · 1% low {r.Low1:0} · 0.1% low {r.Low01:0} · worst frame {r.WorstMs:0} ms" + (r.Csv.Length > 0 ? $" · {r.Stutters} stutters" : ""), Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(text, 1);
            line.Children.Add(pick); line.Children.Add(text);
            b.Children.Add(line);
        }
        Btn(b, "Open benchmark folder", () => { Directory.CreateDirectory(BenchCsvDir); Open(BenchCsvDir); }).Margin = new Thickness(0, 8, 0, 0);
        Redraw();
    }

    /// <summary>Frame times over the run (left) and FPS by percentile, worst frames on the left (right), for one or two runs.</summary>
    FrameworkElement BenchChart(List<(string name, List<float> frames)> runs)
    {
        var brushes = new[] { Res<Brush>("Fps"), Res<Brush>("Cool") };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        const double W = 420, H = 110;

        Canvas Box() => new() { Width = W, Height = H, Background = Res<Brush>("Inset"), ClipToBounds = true };
        var time = Box();
        double top = Math.Clamp(runs.SelectMany(r => r.frames).DefaultIfEmpty(16.7f).Max() * 1.1, 8, 120);
        for (int i = 0; i < runs.Count; i++)
        {
            var f = BenchMath.Downsample(runs[i].frames, 600);
            var pl = new System.Windows.Shapes.Polyline { Stroke = brushes[i], StrokeThickness = 1 };
            for (int k = 0; k < f.Count; k++) pl.Points.Add(new Point(k * W / Math.Max(1, f.Count - 1), H - Math.Min(1, f[k] / top) * H));
            time.Children.Add(pl);
        }
        var pct = Box();
        var curves = runs.Select(r => BenchMath.PercentileCurve(r.frames, 100)).ToList();
        double fpsTop = curves.SelectMany(c => c).DefaultIfEmpty(60).Max() * 1.1;
        for (int i = 0; i < curves.Count; i++)
        {
            var pl = new System.Windows.Shapes.Polyline { Stroke = brushes[i], StrokeThickness = 1.6 };
            for (int k = 0; k < curves[i].Count; k++) pl.Points.Add(new Point(k * W / Math.Max(1, curves[i].Count - 1), H - Math.Min(1, curves[i][k] / fpsTop) * H));
            pct.Children.Add(pl);
        }
        StackPanel Panel(Canvas c, string caption) { var sp = new StackPanel(); sp.Children.Add(c); sp.Children.Add(new TextBlock { Text = caption, Style = Res<Style>("Small"), FontSize = 11, Margin = new Thickness(0, 3, 0, 0) }); return sp; }
        var left = Panel(time, $"Frame time over the run (top {top:0} ms; spikes are stutters)");
        var right = Panel(pct, $"FPS by percentile: worst frames on the left (top {fpsTop:0} FPS)");
        Grid.SetColumn(right, 2);
        grid.Children.Add(left); grid.Children.Add(right);
        var outer = new StackPanel();
        outer.Children.Add(grid);
        var legend = new TextBlock { Style = Res<Style>("Small"), Margin = new Thickness(0, 4, 0, 0) };
        for (int i = 0; i < runs.Count; i++) legend.Inlines.Add(new System.Windows.Documents.Run($"● {runs[i].name}   ") { Foreground = brushes[i] });
        outer.Children.Add(legend);
        return outer;
    }

    // ------------------------------------------------------------ hotkeys

    void HandleHotkey(int id)
    {
        switch (id)
        {
            case 0x5044: SetWidget(_widgets.Count == 0); break;
            case 0x5046: if (_gameModeOn) GameModeOff(); else GameModeOn(ForegroundPid()); Notify("Game mode", _gameModeOn ? "On" : "Off", Forms.ToolTipIcon.Info, false); break;
            case 0x5047: ToggleBenchmark(); break;
        }
    }

    void RegisterMoreHotkeys(IntPtr hwnd)
    {
        const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
        RegisterHotKey(hwnd, 0x5044, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)'W');
        RegisterHotKey(hwnd, 0x5046, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)'G');
        RegisterHotKey(hwnd, 0x5047, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)'B');
    }

    // ----------------------------------------------------------- self-update

    static string StagedExe => Path.Combine(AppPaths.UpdateDir, "PCMonitor.exe");

    bool _updateOffered;

    /// <summary>
    /// Updates arrive as a full publish folder in <see cref="AppPaths.UpdateDir"/> (inside the install folder for a Program Files
    /// install, so only admins can stage one). Offered only when its version is strictly newer than this copy.
    /// </summary>
    void CheckStagedUpdate()
    {
        if (_testMode || _updateOffered || !File.Exists(StagedExe)) return;
        var nu = Installer.FileVer(StagedExe);
        if (!Installer.IsNewer(nu, Installer.FileVer(AppPaths.Exe))) return;
        _updateOffered = true;
        UpdateBar.Visibility = Visibility.Visible;
        if (!Installer.UpdateAllowed)
        {
            // Admin copy outside Program Files: starting the staged exe would hand it admin rights. Say how to update safely.
            UpdateText.Text = $"Version {nu!.ToString(3)} is ready, but this copy runs as admin outside Program Files. Start it without admin to update, or install to Program Files.";
            UpdateApplyBtn.Visibility = Visibility.Collapsed;
            return;
        }
        UpdateText.Text = $"Version {nu!.ToString(3)} is ready. Takes a few seconds; settings are kept.";
    }

    void OnApplyUpdate(object sender, RoutedEventArgs e)
    {
        if (_updatePage != null) { Open(_updatePage); return; }
        if (Installer.BeginUpdate()) ExitApp();
    }

    // ------------------------------------------------------ online update check

    string? _updatePage;
    bool _checking, _downloadWaiting;
    TextBlock? _updateStatus;

    static bool Offline => Environment.GetCommandLineArgs().Any(a => a is "--screenshot" or "--dump" or "--selftest");

    /// <summary>Every 12 hours (sooner if a download was waiting for a game to end).</summary>
    async Task MaybeCheckOnline()
    {
        if (_testMode || Offline || !_cfg.AutoUpdateCheck) return;
        bool due = DateTime.Now - _cfg.LastUpdateCheck > TimeSpan.FromHours(12);
        if (!due && !(_downloadWaiting && !GameRunning)) return;
        await CheckOnline(manual: false);
    }

    bool GameRunning => _sessions.Active || _gameModeOn;

    static bool CanStage()
    {
        if (!Installer.UpdateAllowed) return false;
        try { Directory.CreateDirectory(AppPaths.UpdateDir); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return AppPaths.CanWrite(AppPaths.UpdateDir);
    }

    async Task CheckOnline(bool manual)
    {
        if (_checking) return;
        _checking = true;
        try
        {
            SetUpdateStatus("Checking…");
            var r = await UpdateCheck.FetchAsync();
            _cfg.LastUpdateCheck = DateTime.Now; _cfg.Save();
            var current = Installer.FileVer(AppPaths.Exe);
            if (r == null) { SetUpdateStatus("Couldn't reach GitHub. Tries again later."); return; }
            if (!Installer.IsNewer(r.Version, current)) { _downloadWaiting = false; SetUpdateStatus($"Up to date · checked {DateTime.Now:HH:mm}"); return; }
            // Already downloaded: the staged-update check offers it.
            if (File.Exists(StagedExe) && Installer.FileVer(StagedExe) is Version sv && sv >= r.Version) { _updateOffered = false; CheckStagedUpdate(); SetUpdateStatus($"Version {r.Version.ToString(3)} is ready"); return; }
            if (!r.CanSelfUpdate || !CanStage()) { OfferDownloadPage(r); return; }
            if (GameRunning && !manual) { _downloadWaiting = true; SetUpdateStatus($"Version {r.Version.ToString(3)} is out; downloads after your game"); return; }
            _downloadWaiting = false;
            SetUpdateStatus($"Downloading version {r.Version.ToString(3)}…");
            await UpdateCheck.DownloadAsync(r, AppPaths.UpdateDir);
            _updatePage = null;
            _updateOffered = false;
            CheckStagedUpdate();
            SetUpdateStatus($"Version {r.Version.ToString(3)} is ready");
        }
        catch (Exception e)
        {
            SensorService.LogError("update check", e);
            SetUpdateStatus(e is InvalidDataException ? e.Message : "Update check failed. Tries again later.");
        }
        finally { _checking = false; }
    }

    /// <summary>When the app can't install it itself (unsigned release, or no rights to the install folder): point to the page.</summary>
    void OfferDownloadPage(ReleaseInfo r)
    {
        _updatePage = r.PageUrl;
        UpdateBar.Visibility = Visibility.Visible;
        UpdateApplyBtn.Visibility = Visibility.Visible;
        UpdateApplyBtn.Content = "Download page";
        UpdateText.Text = $"Version {r.Version.ToString(3)} is out.";
        SetUpdateStatus($"Version {r.Version.ToString(3)} is out");
    }

    void SetUpdateStatus(string text) { if (_updateStatus != null) _updateStatus.Text = text; }

    void UpdatesCard(Panel host)
    {
        NewCard(host, "UPDATES", out var b, help: "Asks GitHub for the latest release every 12 hours. A new version downloads in the background and is only used if its signature checks out; then Restart to update appears. Nothing else is sent.");
        var on = new CheckBox { Content = "Check for updates", IsChecked = _cfg.AutoUpdateCheck };
        on.Click += (_, _) => { _cfg.AutoUpdateCheck = on.IsChecked == true; _cfg.Save(); };
        b.Children.Add(on);
        var row = new WrapPanel(); b.Children.Add(row);
        Btn(row, "Check now", () => _ = CheckOnline(manual: true));
        _updateStatus = Para(b, _cfg.LastUpdateCheck == default ? "Not checked yet" : $"Last checked {_cfg.LastUpdateCheck:ddd HH:mm}", null, 12.5, 6);
    }

    // ------------------------------------------------------- history export

    void OnExportHistory(object sender, RoutedEventArgs e)
    {
        var to = DateTime.Now; var from = to.AddHours(-_historyHours);
        var pts = HistoryStore.Load(from, to);
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PCMonitor");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"history-{from:yyyyMMdd-HHmm}-to-{to:yyyyMMdd-HHmm}.csv");
        var sb = new StringBuilder("time," + string.Join(",", HistoryStore.Columns) + "\n");
        foreach (var p in pts)
            sb.Append(p.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
              .AppendJoin(",", HistoryStore.Columns.Select(c => p.Values.TryGetValue(c, out var v) ? v.ToString("0.##", CultureInfo.InvariantCulture) : "")).Append('\n');
        File.WriteAllText(path, sb.ToString());
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    // ------------------------------------------------------------- devices

}
