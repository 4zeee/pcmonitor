using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace PCMonitor;

/// <summary>Game sessions, throttling ("limited by") and the System tab (RAM speed / EXPO, BIOS, driver).</summary>
public partial class MainWindow
{
    TextBlock _cpuLimit = null!, _gpuLimit = null!;
    Limits _limits;
    SystemInfo? _sys;
    readonly SessionTracker _sessions = new();
    List<GameSession>? _sessionCache;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    static int ForegroundPid() { GetWindowThreadProcessId(GetForegroundWindow(), out uint pid); return (int)pid; }

    void InitInsights()
    {
        _cpuLimit = Stat(CpuStats, "Limited by");
        _gpuLimit = Stat(GpuStats, "Limited by");
        _cpuLimit.ToolTip = "CPUs boost until they reach their maximum temperature (95 °C for most Ryzen, 89 °C for Ryzen 7000 X3D, 100 °C for Intel). When the CPU sits there under load, the cooler is what limits its speed.";
        _gpuLimit.ToolTip = "What the NVIDIA driver says is stopping the GPU from clocking higher right now.\n"
                          + "Power limit: it's using all the power it's allowed (normal under heavy load).\n"
                          + "Temperature: it's slowing down because it's too hot.\n"
                          + "Nothing (full boost): it's running as fast as it can.";
        _sessions.Ignore = _cfg.SessionIgnore;
        RefreshSystemInfo();
        LoadGameFolders();
    }

    /// <summary>Reads the game library in the background so sessions also catch light games (the store folders are matched even before this finishes).</summary>
    async void LoadGameFolders()
    {
        if (_testMode) return;
        try
        {
            var games = await Task.Run(GameLibrary.Load);

            _sessions.GameFolders = GameLibrary.Folders(games);
        }
        catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Insights.cs:LoadGameFolders", ignored); }
    }

    async void RefreshSystemInfo()
    {
        try
        {
            _sys = await Task.Run(SystemInfo.Load);
            ShowRamSpeed();
            if (SystemView.Visibility == Visibility.Visible) BuildSystem();
        }
        catch (Exception e) { SensorService.LogError("sysinfo", e); }
    }

    void ShowRamSpeed()
    {
        if (_sys?.RunningMts is not int run) { RamSpeed.Text = ""; return; }
        string kind = _sys.IsDdr5 ? "DDR5" : "DDR";
        if (_sys.ProfileOff == true)
        {
            RamSpeed.Text = $"{kind}-{run} · rated {_sys.RatedMts}: EXPO/XMP is off (click for details)";
            RamSpeed.Foreground = Warm;
            RamSpeed.ToolTip = "Your RAM is running at its slow default speed. Turn on EXPO (or XMP) in the BIOS to run it at the speed it's sold at.";
        }
        else
        {
            RamSpeed.Text = $"{kind}-{run}" + (_sys.ProfileOff == false ? " · at rated speed" : "");
            RamSpeed.Foreground = Res<Brush>("Sub");
            RamSpeed.ToolTip = null;
        }
    }

    void OnRamSpeedClick(object sender, MouseButtonEventArgs e) => TabSystem.IsChecked = true;

    /// <summary>Called from Apply once a second.</summary>
    void ApplyInsights(Snapshot s)
    {
        _limits = Limits.Read(s);
        _gpuLimit.Text = Limits.Describe(_limits.Gpu, s.GpuLoad);
        _gpuLimit.Foreground = _limits.Gpu switch { Limit.Thermal or Limit.Hardware => Hot, Limit.Power => Warm, _ => Res<Brush>("Fg") };
        _cpuLimit.Text = s.CpuTemp == null ? "--" : Limits.Describe(_limits.Cpu, s.CpuLoad);
        _cpuLimit.Foreground = _limits.Cpu == Limit.Thermal ? Warm : Res<Brush>("Fg");

        if (_testMode || !_cfg.SessionsOn) return;
        bool was = _sessions.Active;
        var fps = _fps.Running ? _fps.Read() : ((float?, float?, string)?)null;
        var done = _sessions.Feed(s, _procMon.Latest, ForegroundPid(), fps, _limits);
        if (was && !_sessions.Active)
        {
            var frames = _fps.EndSession();
            if (done != null) ApplyFrameStats(done, frames);
        }
        if (done != null) SaveSession(done);
        if (was != _sessions.Active)
        {
            if (_sessions.Active) { GameModeOn(_sessions.CurrentPid); if (_sessions.CurrentPid is int gp) _fps.BeginSession(gp); }
            else GameModeOff();
            EnsureFps();
            // Count GPU use per process more often while looking for / playing a game.
            if (SessionsView.Visibility == Visibility.Visible) BuildSessions();
        }
        if (SessionsView.Visibility == Visibility.Visible) UpdateSessionsNow();
    }

    /// <summary>The session over time: FPS (own scale) and CPU / GPU temperature (0-100 °C), one point every 15 s.</summary>
    FrameworkElement SessionTimeline(List<float?[]> tl)
    {
        const double W = 640, H = 64;
        var host = new StackPanel { Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var c = new Canvas { Width = W, Height = H, Background = Res<Brush>("Inset"), ClipToBounds = true };
        double minutes = Math.Max(0.5, tl[^1][0] ?? 1);
        float fpsMax = tl.Select(p => p.Length > 1 ? p[1] : null).Where(v => v != null).Select(v => v!.Value).DefaultIfEmpty(0).Max();
        void Line(int col, Brush b, double max)
        {
            var pl = new System.Windows.Shapes.Polyline { Stroke = b, StrokeThickness = 1.4 };
            foreach (var p in tl)
                if (p.Length > col && p[col] is float v && p[0] is float m)
                    pl.Points.Add(new Point(m / minutes * W, H - 2 - Math.Min(1, v / max) * (H - 4)));
            if (pl.Points.Count > 1) c.Children.Add(pl);
        }
        Line(2, Res<Brush>("CpuAccent"), 100);
        Line(3, Res<Brush>("GpuAccent"), 100);
        if (fpsMax > 0) Line(1, Res<Brush>("Fps"), fpsMax * 1.1);
        host.Children.Add(c);
        var legend = new TextBlock { Style = Res<Style>("Small"), FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
        legend.Inlines.Add(new System.Windows.Documents.Run("● CPU °C  ") { Foreground = Res<Brush>("CpuAccent") });
        legend.Inlines.Add(new System.Windows.Documents.Run("● GPU °C  ") { Foreground = Res<Brush>("GpuAccent") });
        if (fpsMax > 0) legend.Inlines.Add(new System.Windows.Documents.Run($"● FPS (top {fpsMax * 1.1:0})  ") { Foreground = Res<Brush>("Fps") });
        legend.Inlines.Add(new System.Windows.Documents.Run($"over {minutes:0} min"));
        host.Children.Add(legend);
        return host;
    }

    /// <summary>
    /// Replaces the session's FPS numbers with ones from every frame (average, 1% and 0.1% low), when PresentMon saw enough
    /// frames. Otherwise the per-second samples stay (no PresentMon, or the game ran in the background).
    /// </summary>
    static void ApplyFrameStats(GameSession g, FrameHistogram h)
    {
        if (h.Count < 300) return;
        g.FpsAvg = h.AverageFps; g.FpsLow = h.Low(0.01); g.FpsLow01 = h.Low(0.001); g.Frames = h.Count;
    }

    void SaveSession(GameSession g)
    {
        g.Driver = _sys?.GpuDriver; g.RamMts = _sys?.RunningMts; g.GpuPowerLimitW = Nvml.PowerRange()?.cur; g.Profile = _cfg.ActiveProfile.Length > 0 ? _cfg.ActiveProfile : null;
        SessionStore.Add(g);
        _sessionCache = null;
        string fps = g.FpsAvg is float f ? $", {f:0} FPS average" : "";
        string limit = g.GpuThermalLimitedPct >= 10 ? $" GPU was held back by heat {g.GpuThermalLimitedPct:0}% of the time."
                     : g.CpuThermalLimitedPct >= 25 ? $" CPU was at its temperature limit {g.CpuThermalLimitedPct:0}% of the time." : "";
        Notify("Session saved: " + g.App,
               $"{Dur(g.Minutes)}{fps}. CPU max {Deg(g.CpuTempMax)}, GPU max {Deg(g.GpuTempMax)}.{limit}", Forms.ToolTipIcon.Info, sound: false);
        if (SessionsView.Visibility == Visibility.Visible) BuildSessions();
    }

    static string Dur(double minutes) => minutes >= 60 ? $"{(int)(minutes / 60)} h {(int)(minutes % 60)} min" : $"{Math.Max(1, (int)minutes)} min";

    // --------------------------------------------------------------- sessions

    CheckBox? _sessionsOnCheck;

    void UpdateSessionsNow()
    {
        string fpsNote = FpsMonitor.Locate(_cfg.PresentMonPath) == null ? " FPS is recorded too once PresentMon is set up (Settings → Game overlay)."
                       : !_isAdmin ? " FPS needs admin rights." : "";
        SessionsNow.Text = !_cfg.SessionsOn ? "Recording is off."
            : _sessions.Active ? $"Recording {_sessions.CurrentApp} for {Dur((DateTime.Now - _sessions.CurrentStart!.Value).TotalMinutes)}. The summary is saved when the game closes." + fpsNote
            : "A session starts by itself when a game from your library (or any app using the GPU heavily) is in front for 30 seconds, and is saved when it closes (if it ran 3 minutes or more)." + fpsNote;
    }

    void BuildSessions()
    {
        UpdateSessionsNow();
        SessionList.Children.Clear();

        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        _sessionsOnCheck = new CheckBox { Content = "Record game sessions", IsChecked = _cfg.SessionsOn, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        _sessionsOnCheck.Click += (_, _) =>
        {
            _cfg.SessionsOn = _sessionsOnCheck.IsChecked == true; _cfg.Save();
            if (!_cfg.SessionsOn) { var frames = _fps.EndSession(); var g = _sessions.Finish(); if (g != null) { ApplyFrameStats(g, frames); SaveSession(g); } }
            UpdateSessionsNow();
        };
        top.Children.Add(_sessionsOnCheck);
        if (_cfg.SessionIgnore.Count > 0)
        {
            var clear = new Button { Content = $"Stop ignoring {_cfg.SessionIgnore.Count} app(s)", ToolTip = string.Join(", ", _cfg.SessionIgnore) };
            clear.Click += (_, _) => { _cfg.SessionIgnore.Clear(); _cfg.Save(); BuildSessions(); };
            top.Children.Add(clear);
        }
        SessionList.Children.Add(top);
        BenchCard(SessionList);

        var all = _sessionCache ??= SessionStore.Load().OrderByDescending(x => x.Start).ToList();

        if (all.Count == 0)
        {
            NewCard(SessionList, "NO SESSIONS YET", out var eb);
            Para(eb, "Play any game for 3 minutes or more and it shows up here by itself, with temperatures, power and what held the PC back.", Res<Brush>("Fg"), 13, 0);
            if (SetupItems().Any(i => !i.Ok && i.Name != "PawnIO driver"))
            {
                Para(eb, "To also get FPS and lows, and to record games without opening PC Monitor first:", null, 12, 8);
                SetupChecklist(eb, onlyMissing: true);
            }
        }
        HighlightsCard(all);

        // This week at a glance
        var week = all.Where(x => x.Start > DateTime.Now.AddDays(-7)).ToList();
        if (week.Count > 0)
        {
            var wk = new Border { Background = Theme.B("Raised"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 12) };
            var wsp = new StackPanel();
            wsp.Children.Add(new TextBlock { Text = "LAST 7 DAYS", Style = Res<Style>("CardTitle") });
            double hours = week.Sum(x => x.Minutes) / 60;
            var tops = week.GroupBy(x => x.App).Select(g => (app: g.Key, min: g.Sum(x => x.Minutes))).OrderByDescending(x => x.min).Take(3);
            wsp.Children.Add(new TextBlock { Text = $"{hours:0.#} hours played in {week.Count} session{(week.Count == 1 ? "" : "s")}", FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Fg"), Margin = new Thickness(0, 4, 0, 2) });
            wsp.Children.Add(new TextBlock { Text = "Most played: " + string.Join(", ", tops.Select(t => $"{t.app} ({Dur(t.min)})")), Style = Res<Style>("Small") });
            var maxCpu = week.Max(x => x.CpuTempMax); var maxGpu = week.Max(x => x.GpuTempMax);
            wsp.Children.Add(new TextBlock { Text = $"Hottest: CPU {Deg(maxCpu)}, GPU {Deg(maxGpu)}", Style = Res<Style>("Small") });
            // Dust check: GPU temperature under heavy load, now vs a month or more ago.
            var heavy = all.Where(x => x.GpuLoadAvg >= 85 && x.GpuTempAvg != null).ToList();
            var recent = heavy.Where(x => x.Start > DateTime.Now.AddDays(-14)).ToList();
            var older = heavy.Where(x => x.Start < DateTime.Now.AddDays(-30)).ToList();
            if (recent.Count >= 2 && older.Count >= 2)
            {
                float delta = recent.Average(x => x.GpuTempAvg!.Value) - older.Average(x => x.GpuTempAvg!.Value);
                if (delta >= 4) wsp.Children.Add(new TextBlock { Text = $"Under heavy load the GPU now runs {delta:0}° hotter than a month ago. Dust in the filters or fans is the usual cause: worth a clean.", Foreground = Warm, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            }            wk.Child = wsp;
            SessionList.Children.Add(wk);
        }

        if (all.Count == 0)
        {
            SessionList.Children.Add(new TextBlock { Text = "No sessions yet. Play something for a few minutes and it'll show up here.", Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 0) });
            return;
        }
        foreach (var g in all.Take(60))
        {
            var prev = all.FirstOrDefault(x => x.App == g.App && x.Start < g.Start);
            SessionList.Children.Add(SessionCard(g, prev));
        }
    }

    UIElement SessionCard(GameSession g, GameSession? prev)
    {
        var card = new Border { Background = Theme.B("Raised"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8) };
        var sp = new StackPanel();

        var head = new Grid();
        var title = new TextBlock { FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Fg") };
        title.Inlines.Add(new System.Windows.Documents.Run(g.App));
        title.Inlines.Add(new System.Windows.Documents.Run($"   {g.Start:ddd d MMM, HH:mm} · {Dur(g.Minutes)}") { Foreground = Res<Brush>("Sub"), FontWeight = FontWeights.Normal, FontSize = 12.5 });
        head.Children.Add(title);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ignore = new Button { Content = "Not a game", ToolTip = $"Don't record {g.App} again and remove its sessions", Margin = new Thickness(0, 0, 6, 0) };
        ignore.Click += (_, _) =>
        {
            if (!_cfg.SessionIgnore.Contains(g.App, StringComparer.OrdinalIgnoreCase)) _cfg.SessionIgnore.Add(g.App);
            _cfg.Save();
            SessionStore.Save(SessionStore.Load().Where(x => x.App != g.App).ToList());
            _sessionCache = null; BuildSessions();
        };
        var del = new Button { Content = "Delete" };
        del.Click += (_, _) =>
        {
            SessionStore.Save(SessionStore.Load().Where(x => !(x.App == g.App && x.Start == g.Start)).ToList());
            _sessionCache = null; BuildSessions();
        };
        btns.Children.Add(ignore); btns.Children.Add(del);
        head.Children.Add(btns);
        sp.Children.Add(head);

        var stats = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        void S(string label, string value, string? delta = null, Brush? deltaBrush = null)
        {
            var b = new StackPanel { Margin = new Thickness(0, 0, 26, 4), MinWidth = 90 };
            b.Children.Add(new TextBlock { Text = label, Style = Res<Style>("Small"), FontSize = 11 });
            var v = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Fg") };
            v.Inlines.Add(new System.Windows.Documents.Run(value));
            if (delta != null) v.Inlines.Add(new System.Windows.Documents.Run("  " + delta) { FontSize = 11.5, FontWeight = FontWeights.Normal, Foreground = deltaBrush ?? Res<Brush>("Sub") });
            b.Children.Add(v);
            stats.Children.Add(b);
        }
        // Change vs the last session of the same game. higherIsBetter decides the colour.
        (string?, Brush?) D(float? now, float? before, string unit, bool higherIsBetter)
        {
            if (now is not float n || before is not float b) return (null, null);
            float d = n - b;
            if (Math.Abs(d) < 0.5f) return ("±0", null);
            bool good = higherIsBetter ? d > 0 : d < 0;
            return ((d > 0 ? "+" : "−") + Math.Abs(d).ToString("0", CultureInfo.CurrentCulture) + unit, good ? Res<Brush>("GpuAccent") : Warm);
        }
        void SD(string label, float? v, Func<float, string> fmt, float? before, string unit, bool higherIsBetter)
        {
            if (v is not float f) return;
            var (d, b) = D(v, before, unit, higherIsBetter);
            S(label, fmt(f), d, b);
        }
        if (g.FpsAvg is float fa)
        {
            SD("Avg FPS", fa, x => x.ToString("0", CultureInfo.CurrentCulture), prev?.FpsAvg, "", true);
            SD("1% low", g.FpsLow, x => x.ToString("0", CultureInfo.CurrentCulture), prev?.FpsLow, "", true);
            SD("0.1% low", g.FpsLow01, x => x.ToString("0", CultureInfo.CurrentCulture), prev?.FpsLow01, "", true);
        }
        SD("CPU temp avg / max", g.CpuTempAvg, x => $"{x:0}° / {g.CpuTempMax:0}°", prev?.CpuTempAvg, "°", false);
        SD("GPU temp avg / max", g.GpuTempAvg, x => $"{x:0}° / {g.GpuTempMax:0}°", prev?.GpuTempAvg, "°", false);
        SD("Hot spot max", g.HotspotMax, x => $"{x:0}°", prev?.HotspotMax, "°", false);
        SD("GPU load", g.GpuLoadAvg, x => $"{x:0}%", null, "", true);
        SD("GPU power avg / max", g.GpuPowerAvg, x => $"{x:0} / {g.GpuPowerMax:0} W", prev?.GpuPowerAvg, " W", false);
        SD("CPU load", g.CpuLoadAvg, x => $"{x:0}%", null, "", true);
        SD("VRAM peak", g.VramMaxGb, x => $"{x:0.0} GB", null, "", false);
        SD("RAM peak", g.RamMaxPct, x => $"{x:0}%", null, "", false);
        sp.Children.Add(stats);
        if (g.Timeline.Count >= 4) sp.Children.Add(SessionTimeline(g.Timeline));

        var notes = new List<(string text, Brush brush)>();
        if (g.GpuThermalLimitedPct >= 5) notes.Add(($"GPU slowed down by heat {g.GpuThermalLimitedPct:0}% of the time under load. Check case airflow and the GPU fan curve.", Hot));
        if (g.GpuPowerLimitedPct >= 50) notes.Add(($"GPU at its power limit {g.GpuPowerLimitedPct:0}% of the time under load: it's giving all it can (normal for demanding games).", Res<Brush>("Sub")));
        if (g.CpuThermalLimitedPct >= 25) notes.Add(($"CPU at its {Fmt.Deg(CpuHeat.LimitFor(_last?.CpuName))} limit {g.CpuThermalLimitedPct:0}% of the time under load: the cooler is limiting boost clocks.", Warm));
        if (g.GpuLoadAvg < 70 && g.CpuLoadAvg > 0 && g.FpsAvg != null) notes.Add(("GPU averaged under 70% load: the game was likely held back by the CPU, an FPS cap or V-Sync.", Res<Brush>("Sub")));
        foreach (var (text, brush) in notes)
            sp.Children.Add(new TextBlock { Text = text, Foreground = brush, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        if (prev != null)
            sp.Children.Add(new TextBlock { Text = $"Compared with {prev.Start:d MMM HH:mm}." + SnapshotDiff(prev, g), Style = Res<Style>("Small"), FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });

        card.Child = sp;
        return card;
    }

    // ----------------------------------------------------------------- system

    void BuildSystem()
    {
        SystemCards.Children.Clear();
        if (_sys == null)
        {
            SystemCards.Children.Add(new TextBlock { Text = "Reading system information…", Style = Res<Style>("Small"), Margin = new Thickness(10) });
            return;
        }
        var si = _sys;
        Border Card(string title, out StackPanel body)
        {
            var c = new Border { Style = Res<Style>("CardStyle"), Width = 420 };
            body = new StackPanel();
            body.Children.Add(new TextBlock { Text = title, Style = Res<Style>("CardTitle") });
            c.Child = body;
            SystemCards.Children.Add(c);
            return c;
        }
        TextBlock Verdict(Panel p, string text, Brush b)
        {
            var t = new TextBlock { Text = text, Foreground = b, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 6), TextWrapping = TextWrapping.Wrap };
            p.Children.Add(t);
            return t;
        }
        TextBlock Note(Panel p, string text) { var t = new TextBlock { Text = text, Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) }; p.Children.Add(t); return t; }
        Button Link(Panel p, string text, string url)
        {
            var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            b.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Insights.cs:303", ignored); } };
            p.Children.Add(b);
            return b;
        }

        // Memory
        Card("MEMORY SPEED", out var mem);
        string kind = si.IsDdr5 ? "DDR5" : "DDR";
        bool amdCpu = (_last?.CpuName ?? "").Contains("AMD", StringComparison.OrdinalIgnoreCase) || (_last?.CpuName ?? "").Contains("Ryzen", StringComparison.OrdinalIgnoreCase);
        string profile = amdCpu ? "EXPO" : "XMP";
        if (si.RunningMts is int run)
        {
            if (si.ProfileOff == true)
            {
                Verdict(mem, $"EXPO/XMP is off: running at {run} instead of {si.RatedMts} MT/s", Warm);
                Note(mem, $"Your kit is sold as {kind}-{si.RatedMts}, but it's running at the slow default speed ({run} MT/s). "
                        + "That's usually because the memory profile was never turned on, or a BIOS update or reset turned it off. "
                        + "Faster RAM helps CPU-heavy games and 1% lows, often by 5 to 15%.");
                Note(mem, "To fix it: restart into the BIOS (press Delete while the PC starts), find the memory profile setting "
                        + $"({BiosMemoryHint(si.Board, profile)}), save and restart. "
                        + "If the PC won't start afterwards, it resets itself after a few tries, or clear CMOS.");
            }
            else if (si.ProfileOff == false) Verdict(mem, $"Running at its rated {run} MT/s", Res<Brush>("GpuAccent"));
            else Verdict(mem, $"Running at {run} MT/s", Res<Brush>("Fg"));
        }
        else Verdict(mem, "Speed not reported by Windows", Res<Brush>("Sub"));
        foreach (var m in si.Ram)
            Stat(mem, $"{m.Slot}  {m.Part}", 12.5).Text = $"{m.Bytes / 1073741824.0:0} GB · {m.RunningMts} MT/s" + (m.RatedMts > 0 ? $" (rated {m.RatedMts})" : "");
        if (si.Ram.Count > 0 && si.JedecMts is int j) Note(mem, $"Default (JEDEC) speed for these modules: {j} MT/s. Rated speed is read from the part number.");

        // BIOS
        Card("BIOS", out var bios);
        var age = si.BiosDate is DateTime bd ? DateTime.Now - bd : (TimeSpan?)null;
        if (age is TimeSpan a && a.TotalDays > 365)
        {
            Verdict(bios, $"Version {si.BiosVersion} is {a.TotalDays / 365:0.#} years old", Warm);
            Note(bios, "Newer BIOS versions usually bring memory stability fixes, CPU microcode and security updates. Worth a look, not an emergency: if the PC is stable, there's no rush. "
                     + $"Check your board's support page. Updating resets BIOS settings, including {profile}, so turn it back on afterwards.");
        }
        else Verdict(bios, $"Version {si.BiosVersion}", Res<Brush>("Fg"));
        Stat(bios, "Board", 12.5).Text = si.Board;
        Stat(bios, "Vendor", 12.5).Text = si.BiosVendor;
        if (si.BiosDate is DateTime d2) Stat(bios, "Release date", 12.5).Text = d2.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
        foreach (var (maker, url) in new[] { ("ASUS", "https://www.asus.com/support/download-center/"), ("MSI", "https://www.msi.com/support/download"), ("Gigabyte", "https://www.gigabyte.com/Support"), ("ASRock", "https://www.asrock.com/support/index.asp") })
            if (si.Board.Contains(maker, StringComparison.OrdinalIgnoreCase) || (maker == "MSI" && si.Board.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase)))
                Link(bios, $"Find BIOS updates ({maker})", url);

        // GPU driver
        Card("GRAPHICS DRIVER", out var drv);
        if (!string.IsNullOrEmpty(si.GpuDriver))
        {
            var dAge = si.GpuDriverDate is DateTime dd ? DateTime.Now - dd : (TimeSpan?)null;
            Verdict(drv, $"NVIDIA {si.GpuDriver}", dAge?.TotalDays > 120 ? Warm : Res<Brush>("Fg"));
            if (si.GpuDriverDate is DateTime dd2) Stat(drv, "Released", 12.5).Text = dd2.ToString("d MMM yyyy", CultureInfo.CurrentCulture) + (dAge is TimeSpan t ? $" ({t.TotalDays:0} days ago)" : "");
            if (si.GpuPowerLimit is float pl) Stat(drv, "GPU power limit", 12.5).Text = $"{pl:0} W";
            if (dAge?.TotalDays > 120) Note(drv, "This driver is over four months old. New games often need newer drivers for best performance.");
            Link(drv, "NVIDIA drivers page", "https://www.nvidia.com/en-us/drivers/");
        }
        else Verdict(drv, "No NVIDIA driver found", Res<Brush>("Sub"));

        // Windows
        Card("WINDOWS", out var win);
        Verdict(win, si.Windows, Res<Brush>("Fg"));
        var refresh = new Button { Content = "Read again", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        refresh.Click += (_, _) => { _sys = null; BuildSystem(); RefreshSystemInfo(); };
        win.Children.Add(refresh);

        // Spec sheet
        Card("SHARE YOUR SPECS", out var share);
        Note(share, "Copies a parts list (CPU, GPU, RAM speed, board and BIOS, drives, displays, Windows) formatted for Reddit or Discord, handy when asking for help.");
        var copy = new Button { Content = "Copy spec sheet", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        copy.Click += (_, _) => { try { Clipboard.SetText(SpecSheet()); copy.Content = "Copied"; } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Insights.cs:374", ignored); } };
        share.Children.Add(copy);

        // Chipset driver and safety net
        Card("CHIPSET DRIVER", out var misc);
        if (amdCpu)
        {
            string? chipset = SysTools.InstalledVersion("AMD Chipset Software");
            Stat(misc, "AMD chipset driver", 12.5).Text = chipset ?? "not found";
            Note(misc, chipset == null ? "Install AMD's chipset driver for your board (from amd.com or your board maker's site): it improves power management and core scheduling."
                                       : "Check amd.com/en/support for a newer chipset driver now and then.");
        }
        else
        {
            string? chipset = SysTools.InstalledVersion("Intel(R) Chipset Device Software") ?? SysTools.InstalledVersion("Intel Chipset Device Software");
            Stat(misc, "Intel chipset software", 12.5).Text = chipset ?? "not listed";
            Note(misc, "On Intel PCs Windows Update installs what the chipset needs, so this one rarely matters. Keep Windows 11 updated for the best core scheduling on 12th-gen and newer.");
        }
        DriverCard(SystemCards);
    }

    /// <summary>Where the memory profile lives in each board maker's BIOS.</summary>
    static string BiosMemoryHint(string board, string profile)
    {
        bool Has(string x) => board.Contains(x, StringComparison.OrdinalIgnoreCase);
        if (Has("ASUS")) return $"on ASUS boards: Ai Tweaker → Ai Overclock Tuner → {profile} I, or press F7 for Advanced Mode first";
        if (Has("MSI") || Has("Micro-Star")) return $"on MSI boards: the {profile} button at the top of EZ Mode, or OC → Extreme Memory Profile";
        if (Has("Gigabyte")) return $"on Gigabyte boards: Tweaker → Extreme Memory Profile / {profile}";
        if (Has("ASRock")) return "on ASRock boards: OC Tweaker → DRAM Configuration → Load XMP/EXPO Setting";
        return $"it's usually called {profile}, under an overclocking or memory section";
    }

}
