using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PCMonitor;

public partial class MainWindow : Window
{
    static Color TempLine => Theme.C("TempLine");
    static Color CpuColor => Theme.C("CpuAccent");
    static Color GpuColor => Theme.C("GpuAccent");

    readonly AppSettings _cfg = AppSettings.Load();
    readonly SensorService _svc = new();
    readonly ProcessMonitor _procMon = new();
    readonly PingMonitor _ping = new();
    readonly HistoryStore _history = new();
    readonly FpsMonitor _fps = new();

    readonly ObservableCollection<SensorRow> _rows = new();
    readonly Dictionary<string, SensorRow> _rowById = new();
    readonly ObservableCollection<ProcRow> _procRows = new();
    readonly Dictionary<string, (TextBlock value, Border? bar, TextBlock? sub)> _drives = new();
    readonly Dictionary<string, TextBlock> _cooling = new();
    string? _coolingKey;

    TextBlock _cpuClock = null!, _cpuPower = null!, _cpuCcd = null!;
    TextBlock _gpuHot = null!, _gpuMem = null!, _gpuClock = null!, _gpuPower = null!, _gpuFan = null!;

    Forms.NotifyIcon? _tray;
    Forms.ToolStripMenuItem? _trayOverlay, _trayWidget, _trayPlans;
    IntPtr _trayIconHandle;
    int _trayTick;
    Snapshot? _last;
    bool _exiting;
    float? _pingMs;
    float _pingLoss;

    OverlayWindow? _overlay;
    readonly bool _testMode = Environment.GetCommandLineArgs().Contains("--screenshot") || Environment.GetCommandLineArgs().Contains("--dump");

    readonly bool _isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    readonly bool _hasPawnIO = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO") != null;

    public MainWindow()
    {
        InitializeComponent();
        SideStatus.Text = _isAdmin ? "All sensors" : "Limited · restart as admin";
        SideStatusBtn.ToolTip = _isAdmin ? $"Running as admin: every sensor is available. Version {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}."
            : "Without admin rights: no CPU temperature, fans, per-core data, drive health or FPS. Click to restart as admin.";
        if (!_isAdmin) LiveDot.Fill = Theme.B("Warn");

        _cpuClock = Stat(CpuStats, "Clock");
        _cpuPower = Stat(CpuStats, "Package power");
        _cpuCcd = Stat(CpuStats, "CCD1");
        if (!_isAdmin) { CpuTempGauge.Note = "needs admin"; CpuTempGauge.NoteBrush = Theme.B("Warn"); }

        // One labelled row: a sixth row would make the stats column shrink to fit the gauges' height.
        _gpuClock = Stat(GpuStats, "Core / mem");
        _gpuClock.ToolTip = "GPU core clock / memory clock";
        _gpuPower = Stat(GpuStats, "Power");
        _gpuHot = Stat(GpuStats, "Hot spot");
        _gpuMem = Stat(GpuStats, "Memory junction");
        _gpuFan = Stat(GpuStats, "Fan");
        InitInsights();
        InitPages();
        RestoreWallpaperOnce();
        RemovePhoneFirewallRule();
        LayoutDashboard();
        InitHovers();
        ShowNotices();
        PreviewKeyDown += OnKeys;
        SensorList.PreviewMouseRightButtonUp += OnSensorRightClick;

        CpuChart.FixedMax = 100; CpuChart.AddSeries(TempLine, false); CpuChart.AddSeries(Res<SolidColorBrush>("CpuAccent").Color);
        GpuChart.FixedMax = 100; GpuChart.AddSeries(TempLine, false); GpuChart.AddSeries(Res<SolidColorBrush>("GpuAccent").Color);
        RamChart.FixedMax = 100; RamChart.AddSeries(Res<SolidColorBrush>("Mem").Color);
        NetChart.MinRange = 64 * 1024; NetChart.AddSeries(Res<SolidColorBrush>("NetDown").Color); NetChart.AddSeries(Res<SolidColorBrush>("NetUp").Color, false);

        SensorList.ItemsSource = _rows;
        ProcList.ItemsSource = _procRows;
        UpdateBanner();
        SetupTray();
        BuildSettings();
        // Where alerts go (Windows, Discord, quiet hours): second card in the left column, under the thresholds.
        var notifHost = new StackPanel();
        SettingsLeft.Children.Insert(1, notifHost);
        SmartAlertsCard(notifHost);
        NotificationsCard(notifHost);
        var logHost = new StackPanel();
        SettingsLeft.Children.Insert(2, logHost);
        AlertLogCard(logHost);
        var setupHost = new StackPanel();
        SettingsRight.Children.Insert(0, setupHost);
        SetupCard(setupHost);
        UpdatesCard(SettingsRight);
        ShortcutsCard(SettingsRight);

        _history.Enabled = _cfg.HistoryEnabled;
        _history.KeepDays = _cfg.HistoryDays;
        _ping.Host = _cfg.PingHost;

        _svc.Updated += s => Dispatcher.InvokeAsync(() => Safe("apply", () => Apply(s)));
        _svc.Failed += msg => Dispatcher.InvokeAsync(() => SubTitle.Text = "Sensor error: " + msg);
        _procMon.Updated += list => Dispatcher.InvokeAsync(() => Safe("processes", () => ApplyProcesses(list)));
        _ping.Updated += (ms, loss) => Dispatcher.InvokeAsync(() => { _pingMs = ms; _pingLoss = loss; UpdatePingText(); });

        StartupToggle.IsChecked = StartupTaskExists();
        GpuNote.MouseLeftButtonUp += (_, _) => TabCheckup.IsChecked = true;
        UpdateStartupStatus();
        bool startInTray = Environment.GetCommandLineArgs().Contains("--tray");
        if (startInTray) { WindowState = WindowState.Minimized; ShowInTaskbar = false; }
        Loaded += (_, _) =>
        {
            _svc.Start();
            _procMon.Start();
            _ping.Start();
            if (startInTray && !App.ShowPending) Hide();
            else if (startInTray) ShowFromTray();
            MakeShortcutsOnce();
            if (_cfg.Compact) SetCompact(true);
            var hc = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            hc.Tick += (_, _) => { hc.Interval = TimeSpan.FromMinutes(30); if (TabCheckup.IsChecked != true) BuildCheckup(); };
            hc.Start();
            if (!_testMode)
            {
                if (_cfg.OverlayOn) SetOverlay(true);
                if (_cfg.WidgetOn) SetWidget(true);
            }
            var argv = Environment.GetCommandLineArgs();
            int si = Array.IndexOf(argv, "--screenshot");
            if (si >= 0 && si + 1 < argv.Length) SelfScreenshot(argv[si + 1]);
        };
        SourceInitialized += (_, _) => { DarkTitleBar(); RegisterOverlayHotkey(); };
        Closing += OnClosing;
        // Catch up straight away when the window comes back from the tray or taskbar.
        void Redraw() { if (_last != null && IsVisible && WindowState != WindowState.Minimized) Safe("redraw", () => DrawDashboard(_last)); }
        IsVisibleChanged += (_, _) => Redraw();
        StateChanged += (_, _) => Redraw();

        var historyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        historyTimer.Tick += (_, _) => { if (HistoryView.Visibility == Visibility.Visible) LoadHistory(); };
        historyTimer.Start();
    }

    T Res<T>(string key) => (T)FindResource(key);

    /// <summary>Dispatcher.InvokeAsync swallows exceptions into its task; log them instead of losing them.</summary>
    static void Safe(string where, Action a)
    {
        try { a(); }
        catch (Exception e) { SensorService.LogError(where, e); }
    }

    // ------------------------------------------------------------- UI helpers

    TextBlock Stat(Panel panel, string label, double labelSize = 13)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = label, Foreground = Res<Brush>("Sub"), FontSize = labelSize, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0), ToolTip = label });
        var v = new TextBlock { Text = "--", Foreground = Res<Brush>("Fg"), FontSize = labelSize, FontFamily = Res<FontFamily>("Mono"), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        panel.Children.Add(g);
        return v;
    }

    static Brush Hot => Theme.B("Hot");
    static Brush Warm => Theme.B("Warn");
    static Brush Cool => Theme.B("Cool");
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    static Brush TempBrush(float? t, float warm, float hot) => t switch
    {
        null => Theme.B("Faint"),
        _ when t >= hot => Hot,
        _ when t >= warm => Warm,
        _ => Cool,
    };

    static string Deg(float? t) => Fmt.Deg(t);

    float CpuHot => _cfg.CpuTemp.Threshold;
    float CpuWarm => CpuHot - 10;
    float GpuHot => _cfg.GpuTemp.Threshold;
    float GpuWarm => GpuHot - 10;

    /// <summary>For stats some hardware doesn't have (e.g. hot spot on RTX 50): hide the whole row when there's no value.</summary>
    static void Optional(TextBlock tb, float? v, Func<float?, string> fmt)
    {
        tb.Text = fmt(v);
        if (tb.Parent is UIElement row) row.Visibility = v is null ? Visibility.Collapsed : Visibility.Visible;
    }

    static void SetBar(Border bar, double frac)
    {
        if (bar.Parent is FrameworkElement p)
            bar.Width = Math.Max(0, p.ActualWidth * Math.Clamp(frac, 0, 1));
    }

    /// <summary>A row of segmented buttons (the same look as the tabs) for picking one option.</summary>
    void Choices<T>(Panel host, IEnumerable<(string label, T value)> items, T current, Action<T> pick)
    {
        host.Children.Clear();
        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        string group = "g" + Guid.NewGuid().ToString("N");
        foreach (var (label, value) in items)
        {
            var rb = new RadioButton { Style = Res<Style>("Tab"), Content = label, GroupName = group, IsChecked = EqualityComparer<T>.Default.Equals(value, current) };
            var v = value;
            rb.Checked += (_, _) => pick(v);
            strip.Children.Add(rb);
        }
        host.Children.Add(new Border { Background = Theme.B("Inset"), CornerRadius = new CornerRadius(5), Padding = new Thickness(3), Child = strip, Margin = new Thickness(0, 0, 0, 4) });
    }

    // ------------------------------------------------------------------ apply

    void Apply(Snapshot s)
    {
        _last = s;
        var parts = new List<string> { s.BoardName, s.CpuName, s.GpuName };
        var bat = Battery();
        if (bat != null) parts.Add(bat);
        SubTitle.Text = string.Join("  ·  ", parts.Where(x => !string.IsNullOrEmpty(x)));

        // Charts keep collecting while the window is hidden (no gaps when it comes back); only the drawing is skipped.
        CpuChart.Push(0, s.CpuTemp); CpuChart.Push(1, s.CpuLoad);
        GpuChart.Push(0, s.GpuTemp); GpuChart.Push(1, s.GpuLoad);
        RamChart.Push(0, s.RamLoad);
        NetChart.Push(0, s.NetDown); NetChart.Push(1, s.NetUp);
        _procMon.Slow = (s.GpuLoad ?? 0) < 40 && !_sessions.Active;
        bool drawing = IsVisible && WindowState != WindowState.Minimized;
        if (drawing) DrawDashboard(s);

        foreach (var (name, tick) in Ticks) RunTick(name, tick, s);
    }

    /// <summary>
    /// Everything that runs once a second besides drawing. Each feature runs on its own: one that throws is logged and the
    /// others still run, and one that takes over 50 ms is logged (once) so a slow feature can't hide.
    /// </summary>
    (string name, Action<Snapshot> tick)[]? _ticks;
    (string name, Action<Snapshot> tick)[] Ticks => _ticks ??= new (string, Action<Snapshot>)[]
    {
        ("tray", UpdateTray),
        ("history", s => { if (!_testMode) _history.Add(s, _pingMs); }),
        ("alerts", CheckAlerts),
        ("compact", UpdateMini),
        ("sessions", ApplyInsights),
        ("fan curve", TuneTick),
        ("stress", StressTick),
        ("trend", TrackTrend),
        ("long-term", TrackLongTerm),
        ("rules", AutomationTick),
        ("dump", MaybeDump),
    };
    readonly HashSet<string> _slowTicks = new();

    void RunTick(string name, Action<Snapshot> tick, Snapshot s)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try { tick(s); }
        catch (Exception e) { SensorService.LogError("tick " + name, e); }
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (ms > 50 && name != "dump" && _slowTicks.Add(name)) SensorService.LogError("slow tick " + name, new TimeoutException($"{ms:0} ms on the UI thread"));
    }

    /// <summary>Everything that only matters while the window is on screen.</summary>
    void DrawDashboard(Snapshot s)
    {
        // CPU
        CpuName.Text = s.CpuName;
        Animate(CpuTempGauge, s.CpuTemp ?? 0);
        CpuTempGauge.Text = Deg(s.CpuTemp);
        CpuTempGauge.RampWarm = CpuWarm; CpuTempGauge.RampHot = CpuHot;
        Animate(CpuLoadGauge, s.CpuLoad ?? 0);
        CpuLoadGauge.Text = Fmt.Pct(s.CpuLoad);
        _cpuClock.Text = Fmt.Ghz(s.CpuClock);
        _cpuPower.Text = Fmt.Watts(s.CpuPower);
        Optional(_cpuCcd, s.CpuCcdTemp, Fmt.Temp);
        CpuChart.Refresh();

        // GPU
        GpuName.Text = s.GpuName;
        if (s.GpuNoteTitle.Length > 0)
        {
            GpuNote.Text = s.GpuNoteTitle + " · details in Checkup";
            GpuNote.ToolTip = s.GpuNoteDetail;
            GpuNote.Foreground = Warm;
            GpuNote.Visibility = Visibility.Visible;
        }
        else if (s.GpuIdle)
        {
            GpuNote.Text = "Idle · temperature and clocks show when a game or app uses it";
            GpuNote.ToolTip = "Reading this laptop GPU's sensors would wake it up and use battery, so they pause while nothing is using it.";
            GpuNote.Foreground = Res<Brush>("Sub");
            GpuNote.Visibility = Visibility.Visible;
        }
        else GpuNote.Visibility = Visibility.Collapsed;
        Animate(GpuTempGauge, s.GpuTemp ?? 0);
        GpuTempGauge.Text = Deg(s.GpuTemp);
        GpuTempGauge.RampWarm = GpuWarm; GpuTempGauge.RampHot = GpuHot;
        Animate(GpuLoadGauge, s.GpuLoad ?? 0);
        GpuLoadGauge.Text = Fmt.Pct(s.GpuLoad);
        _gpuClock.Text = s.GpuClock is float gc && s.GpuMemClock is float mc ? $"{gc:N0} / {mc:N0} MHz" : Fmt.Mhz(s.GpuClock);
        _gpuPower.Text = Fmt.Watts(s.GpuPower);
        Optional(_gpuHot, s.GpuHotspot, Fmt.Temp);
        Optional(_gpuMem, s.GpuMemTemp, Fmt.Temp);
        _gpuFan.Text = s.GpuFanRpm is float rpm && rpm > 0
            ? $"{rpm:N0} RPM" + (s.GpuFanPct is float pct ? $" · {pct:0}%" : "")
            : s.GpuFanRpm == null ? (s.GpuFanPct is float p2 ? $"{p2:0}%" : "--")
            : "Stopped (0 RPM)";
        GpuChart.Refresh();

        // Memory
        if (s.RamUsed is float used && s.RamAvail is float avail)
        {
            SetValue(RamText, $"{used:0.0} / {used + avail:0}", "GB");
            RamSub.Text = $"{Fmt.Pct(s.RamLoad)} in use · {avail:0.0} GB free";
            SetBar(RamBar, used / (used + avail));
        }
        if (s.VramUsed is float vu && s.VramTotal is float vt && vt > 0)
        {
            VramText.Text = $"VRAM  {vu / 1024:0.0} / {vt / 1024:0} GB";
            SetBar(VramBar, vu / vt);
        }
        RamChart.Refresh();

        // Network
        NetName.Text = s.NetName;
        SetValue(NetDown, Fmt.Rate(s.NetDown));
        SetValue(NetUp, Fmt.Rate(s.NetUp));
        NetChart.Refresh();

        ApplyDrives(s);
        ApplyCooling(s);
        if (SensorsView.Visibility == Visibility.Visible) ApplyAllSensors(s);
        if (CoresView.Visibility == Visibility.Visible) ApplyCores(s);
        if (DrivesView.Visibility == Visibility.Visible) ApplyDriveHealth(s);
    }

    void UpdatePingText()
    {
        PingText.Text = $"Ping {_cfg.PingHost}:  " + (_pingMs is float ms ? $"{ms:0} ms" : "timed out")
            + (_ping.Jitter is float j ? $"  ·  jitter {j:0} ms" : "")
            + (_pingLoss > 0 ? $"  ·  {_pingLoss:0}% loss" + (_ping.WorstBurst >= 3 ? $" ({_ping.WorstBurst} in a row)" : "") + " (last min)" : "");
        PingText.Foreground = _pingMs is null || _pingLoss >= 5 || _pingMs >= 100 || _ping.Jitter >= 20 || _ping.WorstBurst >= 3 ? Warm : Res<Brush>("Sub");
    }

    static string? Battery()
    {
        var ps = Forms.SystemInformation.PowerStatus;
        if (ps.BatteryChargeStatus.HasFlag(Forms.BatteryChargeStatus.NoSystemBattery) || ps.BatteryChargeStatus == Forms.BatteryChargeStatus.Unknown) return null;
        string state = ps.PowerLineStatus == Forms.PowerLineStatus.Online
            ? (ps.BatteryChargeStatus.HasFlag(Forms.BatteryChargeStatus.Charging) ? "charging" : "plugged in")
            : ps.BatteryLifeRemaining > 0 ? $"{TimeSpan.FromSeconds(ps.BatteryLifeRemaining):h\\:mm} left" : "on battery";
        return $"Battery {ps.BatteryLifePercent * 100:0}% ({state})";
    }

    void ApplyDrives(Snapshot s)
    {
        if (s.Drives.Count == 0)
        {
            if (DriveList.Children.Count == 0)
                DriveList.Children.Add(new TextBlock { Text = "Drive health needs admin.", Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap });
            return;
        }
        if (_drives.Count != s.Drives.Count)
        {
            DriveList.Children.Clear();
            _drives.Clear();
            foreach (var d in s.Drives)
            {
                var head = new Grid();
                head.Children.Add(new TextBlock { Text = d.Name, Foreground = Res<Brush>("Fg"), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 52, 0) });
                var val = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
                head.Children.Add(val);
                var track = new Grid { Height = 4, Margin = new Thickness(0, 5, 0, 0) };
                track.Children.Add(new Border { Background = Res<Brush>("Track"), CornerRadius = new CornerRadius(2) });
                var bar = new Border { Background = Res<Brush>("NetDown"), CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
                track.Children.Add(bar);
                var sub = new TextBlock { Style = Res<Style>("Small"), FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
                var block = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
                block.Children.Add(head); block.Children.Add(track); block.Children.Add(sub);
                DriveList.Children.Add(block);
                _drives[d.Name + DriveList.Children.Count] = (val, bar, sub);
            }
        }
        int i = 0;
        foreach (var (val, bar, sub) in _drives.Values)
        {
            var d = s.Drives[i++];
            val.Text = Fmt.Temp(d.Temp);
            val.Foreground = d.Temp is null ? Res<Brush>("Sub") : TempBrush(d.Temp, 55, 65);
            if (bar != null && d.Used is float u) SetBar(bar, u / 100);
            if (sub != null)
            {
                var parts = new List<string>();
                if (d.Life is float life) parts.Add($"{life:0}% health");
                if (d.Used is float u2) parts.Add($"{u2:0}% used");
                if (d.Read is float r && d.Write is float w) parts.Add($"R {Fmt.Rate(r)}  W {Fmt.Rate(w)}");
                sub.Text = string.Join("  ·  ", parts);
            }
        }
    }

    void ApplyCooling(Snapshot s)
    {
        string key = string.Join("|", s.Fans.Select(f => "F" + f.Name).Concat(s.Temps.Select(t => "T" + t.Name)));
        if (key != _coolingKey)
        {
            _coolingKey = key;
            CoolingList.Children.Clear();
            _cooling.Clear();
            if (s.Fans.Count > 0) CoolingList.Children.Add(Heading("Fans"));
            foreach (var f in s.Fans) _cooling["F" + f.Name] = Stat(CoolingList, f.Name);
            if (s.Temps.Count > 0) CoolingList.Children.Add(Heading("Temperatures"));
            foreach (var t in s.Temps) _cooling["T" + t.Name] = Stat(CoolingList, t.Name);
            if (s.Fans.Count == 0)
            {
                string why = !_hasPawnIO ? "Fan speeds need the PawnIO driver."
                           : !_isAdmin ? "Fans and board temperatures need admin."
                           : s.SuperIoUnsupported
                               ? $"Fan speeds can't be read: the {s.SuperIoName} sensor chip on this board isn't supported by LibreHardwareMonitor yet."
                               : "No readable fan sensors found.";
                CoolingList.Children.Add(new TextBlock
                {
                    Text = why, Style = Res<Style>("Small"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, CoolingList.Children.Count == 0 ? 0 : 12, 0, 0),
                });
            }
        }
        foreach (var f in s.Fans) if (_cooling.TryGetValue("F" + f.Name, out var tb)) tb.Text = Fmt.Rpm(f.Value);
        foreach (var t in s.Temps) if (_cooling.TryGetValue("T" + t.Name, out var tb)) tb.Text = Fmt.Temp(t.Value);
    }

    TextBlock Heading(string text) => new()
    {
        Text = text.ToUpperInvariant(), Style = Res<Style>("CardTitle"), Foreground = Res<Brush>("Faint"),
        Margin = new Thickness(0, CoolingList.Children.Count == 0 ? 0 : 10, 0, 2), FontSize = 10,
    };

    int _sensorsBuiltFor = -1;

    void ApplyAllSensors(Snapshot s)
    {
        if (_sensorsBuiltFor != s.All.Count)
        {
            _sensorsBuiltFor = s.All.Count;
            _rows.Clear();
            _rowById.Clear();
            // Without admin many sensors exist but never report: fold each device's empty rows into one line instead of a wall of "--".
            foreach (var hw in s.All.GroupBy(r => r.Hardware))
            {
                _rows.Add(new SensorRow { IsHeader = true, Name = hw.Key });
                int locked = 0;
                foreach (var r in hw)
                {
                    if (!_isAdmin && !r.IsNote && r.Value == null) { locked++; continue; }
                    var row = new SensorRow { Id = r.Id, Hardware = r.Hardware, Name = r.Name, Type = r.IsNote ? "" : r.Type.ToString() };
                    _rows.Add(row);
                    _rowById[r.Id] = row;
                }
                if (locked > 0) _rows.Add(new SensorRow { Name = $"{locked} more reading{(locked == 1 ? "" : "s")} need admin", Type = "" });
            }
        }
        foreach (var r in s.All)
        {
            if (r.IsNote || !_rowById.TryGetValue(r.Id, out var row)) continue;
            row.Value = Fmt.Sensor(r.Type, r.Value);
            row.Min = Fmt.Sensor(r.Type, r.Min);
            row.Max = Fmt.Sensor(r.Type, r.Max);
        }
    }

    // -------------------------------------------------------------- processes

    string _procSort = "Cpu";
    List<ProcStat>? _procLast;

    void OnProcSort(object sender, RoutedEventArgs e)
    {
        _procSort = (string)((Button)sender).Tag;
        if (_procLast != null) ApplyProcesses(_procLast);
    }

    void OnProcFilter(object sender, TextChangedEventArgs e)
    {
        if (ProcFilterHint != null) ProcFilterHint.Visibility = ProcFilter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_procLast != null) ApplyProcesses(_procLast);
    }
    void OnProcGroup(object sender, RoutedEventArgs e) { if (_procLast != null) ApplyProcesses(_procLast); }

    void ApplyProcesses(List<ProcStat> raw)
    {
        _procLast = raw;
        if (ProcView.Visibility != Visibility.Visible) return;
        bool group = ProcGroup.IsChecked == true;
        var list = group ? ProcessMonitor.Group(raw) : raw;
        string f = ProcFilter.Text.Trim();
        if (f.Length > 0) list = list.Where(p => p.Name.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
        IEnumerable<ProcStat> sorted = _procSort switch
        {
            "Name" => list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            "Mem" => list.OrderByDescending(p => p.MemBytes),
            "Gpu" => list.OrderByDescending(p => p.Gpu).ThenByDescending(p => p.VramBytes),
            "Vram" => list.OrderByDescending(p => p.VramBytes),
            _ => list.OrderByDescending(p => p.Cpu).ThenByDescending(p => p.MemBytes),
        };
        var top = sorted.Take(120).ToList();
        ProcCount.Text = $"{raw.Count} processes · CPU {raw.Sum(p => p.Cpu):0}% · sorted by {_procSort switch { "Mem" => "memory", "Gpu" => "GPU", "Vram" => "VRAM", "Name" => "name", _ => "CPU" }}";
        while (_procRows.Count > top.Count) _procRows.RemoveAt(_procRows.Count - 1);
        while (_procRows.Count < top.Count) _procRows.Add(new ProcRow());
        var fg = Res<Brush>("Fg"); var faint = Res<Brush>("Faint");
        for (int i = 0; i < top.Count; i++)
        {
            var p = top[i]; var r = _procRows[i];
            r.Name = p.Count > 1 ? $"{p.Name}  ({p.Count})" : p.Name;
            r.Pid = p.Count > 1 ? "" : p.Pid.ToString(CultureInfo.InvariantCulture);
            r.Cpu = $"{p.Cpu:0.0}%";
            r.CpuBrush = p.Cpu >= 25 ? Warm : p.Cpu >= 0.05 ? fg : faint;
            r.Mem = Fmt.Bytes(p.MemBytes);
            r.Gpu = p.Gpu >= 0.05 ? $"{p.Gpu:0.0}%" : "0%";
            r.GpuBrush = p.Gpu >= 25 ? Warm : p.Gpu >= 0.05 ? fg : faint;
            r.Vram = p.VramBytes > 0 ? Fmt.Bytes(p.VramBytes) : "";
        }
    }

    // ------------------------------------------------------------------ cores

    string? _coresKey;
    readonly List<(TextBlock load, Border bar, TextBlock clock, TextBlock sub)> _coreTiles = new();
    readonly List<TextBlock> _ccdHeads = new();

    static int CoresPerCcd(Snapshot s) => s.CcdTemps.Count > 1 ? (int)Math.Ceiling(s.Cores.Count / (double)s.CcdTemps.Count) : int.MaxValue;

    void ApplyCores(Snapshot s)
    {
        if (s.Cores.Count == 0)
        {
            CoresSummary.Text = _isAdmin ? "No per-core sensors found." : "Per-core clocks and temperatures need admin. Click Limited in the sidebar to restart as admin.";
            if (CoresPanel.Children.Count > 0) { CoresPanel.Children.Clear(); _coresKey = null; }
            return;
        }
        string key = s.Cores.Count + "/" + s.CcdTemps.Count;
        int perCcd = CoresPerCcd(s);
        if (key != _coresKey)
        {
            _coresKey = key;
            CoresPanel.Children.Clear();
            _coreTiles.Clear();
            _ccdHeads.Clear();
            WrapPanel? wrap = null;
            for (int i = 0; i < s.Cores.Count; i++)
            {
                if (wrap == null || (perCcd != int.MaxValue && i % perCcd == 0))
                {
                    if (perCcd != int.MaxValue)
                    {
                        var h = new TextBlock { Style = Res<Style>("CardTitle"), Foreground = Res<Brush>("Fg"), FontSize = 12, Margin = new Thickness(0, CoresPanel.Children.Count == 0 ? 0 : 12, 0, 6) };
                        _ccdHeads.Add(h);
                        CoresPanel.Children.Add(h);
                    }
                    wrap = new WrapPanel();
                    CoresPanel.Children.Add(wrap);
                }
                var tile = new Border { Background = Theme.B("Inset"), CornerRadius = new CornerRadius(5), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 8, 8), Width = 150 };
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock { Text = $"Core {s.Cores[i].Index}", Style = Res<Style>("Small"), FontSize = 11 });
                var load = new TextBlock { Style = Res<Style>("Big"), FontSize = 20 };
                sp.Children.Add(load);
                var track = new Grid { Height = 4, Margin = new Thickness(0, 4, 0, 6) };
                track.Children.Add(new Border { Background = Res<Brush>("Track"), CornerRadius = new CornerRadius(2) });
                var bar = new Border { Background = Res<Brush>("CpuAccent"), CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
                track.Children.Add(bar);
                sp.Children.Add(track);
                var clock = new TextBlock { Foreground = Res<Brush>("Fg"), FontSize = 12.5, FontWeight = FontWeights.SemiBold };
                sp.Children.Add(clock);
                var sub = new TextBlock { Style = Res<Style>("Small"), FontSize = 11 };
                sp.Children.Add(sub);
                tile.Child = sp;
                wrap.Children.Add(tile);
                _coreTiles.Add((load, bar, clock, sub));
            }
            Dispatcher.InvokeAsync(() => ApplyCores(s), DispatcherPriority.Loaded); // bars need a layout pass for their width
        }

        for (int i = 0; i < s.Cores.Count && i < _coreTiles.Count; i++)
        {
            var c = s.Cores[i];
            var (load, bar, clock, sub) = _coreTiles[i];
            load.Text = Fmt.Pct(c.Load);
            SetBar(bar, (c.Load ?? 0) / 100);
            bar.Background = c.Load >= 90 ? Warm : Res<Brush>("CpuAccent");
            clock.Text = Fmt.Ghz(c.Clock);
            var bits = new List<string>();
            if (c.EffClock is float e) bits.Add($"eff {Fmt.Ghz(e)}");
            if (c.Temp is float t) bits.Add(Fmt.Deg(t));
            if (c.Power is float w && w > 0) bits.Add($"{w:0.0} W");
            sub.Text = string.Join(" · ", bits);
        }

        for (int k = 0; k < _ccdHeads.Count && k < s.CcdTemps.Count; k++)
        {
            var cores = s.Cores.Skip(k * perCcd).Take(perCcd).ToList();
            float avg = cores.Where(c => c.Load != null).Select(c => c.Load!.Value).DefaultIfEmpty(0).Average();
            _ccdHeads[k].Text = $"{s.CcdTemps[k].Name}  ·  {Fmt.Temp(s.CcdTemps[k].Value)}  ·  average load {avg:0}%";
        }

        var busiest = s.Cores.Where(c => c.Load != null).OrderByDescending(c => c.Load).FirstOrDefault();
        var fastest = s.Cores.Where(c => c.Clock != null).OrderByDescending(c => c.Clock).FirstOrDefault();
        var summary = new List<string> { $"{s.Cores.Count} cores" };
        if (busiest != null) summary.Add($"busiest: core {busiest.Index} at {busiest.Load:0}%");
        if (fastest != null) summary.Add($"fastest: core {fastest.Index} at {Fmt.Ghz(fastest.Clock)}");
        if (s.CcdTemps.Count > 1 && perCcd != int.MaxValue)
        {
            var loads = Enumerable.Range(0, s.CcdTemps.Count)
                .Select(k => s.Cores.Skip(k * perCcd).Take(perCcd).Sum(c => c.Load ?? 0)).ToList();
            int heavy = loads.IndexOf(loads.Max());
            if (loads.Max() > 0) summary.Add($"most work is on {s.CcdTemps[heavy].Name}");
            if (s.CpuName.Contains("X3D", StringComparison.OrdinalIgnoreCase))
                summary.Add("on X3D chips, CCD1 has the 3D V-Cache, which is where games run best");
        }
        else if (s.CcdTemps.Count == 1) summary.Add($"one CCD at {Fmt.Temp(s.CcdTemps[0].Value)}");
        CoresSummary.Text = string.Join("  ·  ", summary);
    }

    // ------------------------------------------------------------ drive health

    DateTime _lastDriveBuild = DateTime.MinValue;

    void ApplyDriveHealth(Snapshot s)
    {
        if (DateTime.Now - _lastDriveBuild < TimeSpan.FromSeconds(3)) return;
        _lastDriveBuild = DateTime.Now;
        DriveCards.Children.Clear();
        if (s.Drives.Count == 0)
        {
            DrivesNote.Text = _isAdmin ? "No drives found." : "Drive health needs admin. Click Limited in the sidebar to restart as admin.";
            return;
        }
        DrivesNote.Text = _isAdmin ? "" : "Only capacity without admin. Health, wear and hours need admin.";
        DrivesNote.ToolTip = "From each drive's SMART data. Life is the drive's own estimate. NVMe \"percentage used\" hits 100% at rated endurance; the drive usually keeps working.";
        foreach (var d in s.Drives)
        {
            var card = new Border { Style = Res<Style>("CardStyle"), Width = 370 };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = d.Name, Style = Res<Style>("CardName"), Margin = new Thickness(0) });

            string verdict; Brush vb;
            bool badAttr = d.Attributes.Any(a => a.Id is 0x05 or 0xC5 or 0xC6 && a.Raw > 0);
            if (d.Life is float life)
            {
                verdict = life >= 90 ? "Good" : life >= 50 ? "OK" : life >= 10 ? "Worn" : "Replace soon";
                vb = life >= 50 ? Res<Brush>("GpuAccent") : life >= 10 ? Warm : Hot;
            }
            else if (d.Attributes.Count > 0 || d.PowerOnHours != null) { verdict = "Good"; vb = Res<Brush>("GpuAccent"); }
            else { verdict = _isAdmin ? "No SMART data" : "Health needs admin"; vb = Res<Brush>("Sub"); }
            if (badAttr) { verdict = "Warning: bad sectors"; vb = Hot; }
            if (d.Spare is float sp0 && d.SpareThreshold is float st && st > 0 && sp0 <= st) { verdict = "Warning: spare below threshold"; vb = Hot; }
            sp.Children.Add(new TextBlock { Text = verdict + (d.Life is float l2 ? $"  ·  {l2:0}% life left" : ""), Foreground = vb, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 8) });

            var rows = new StackPanel();
            void R(string label, string? v) { if (v != null) Stat(rows, label, 12.5).Text = v; }
            R("Temperature", d.Temp is float t ? Fmt.Temp(t) + (d.TempWarning is float tw ? $"  (warn {tw:0}°" + (d.TempCritical is float tc ? $", crit {tc:0}°)" : ")") : "") : null);
            R("Wear (percentage used)", d.PercentUsed is float pu ? $"{pu:0}%" : null);
            R("Available spare", d.Spare is float spv ? $"{spv:0}%" + (d.SpareThreshold is float sth ? $" (threshold {sth:0}%)" : "") : null);
            R("Data written", d.DataWrittenGb is float dw ? Fmt.Gb(dw) : null);
            R("Data read", d.DataReadGb is float dr ? Fmt.Gb(dr) : null);
            R("Powered on", d.PowerOnHours is float h ? $"{h:N0} h ({h / 24:N0} days)" : null);
            R("Power cycles", d.PowerOnCount is float pc ? $"{pc:N0}" : null);
            R("Wear forecast", d.PercentUsed is float wu && d.PowerOnHours is float wh && wh > 100
                ? (wu < 1 ? "under 1% worn so far: decades left at this rate" : $"rated endurance in about {(100 - wu) / (wu / wh) / (8 * 365):0} years at 8 hours a day (drives usually keep working past it)")
                : null);
            if (d.TotalGb is float tot) R("Capacity", $"{Fmt.Gb(tot)}" + (d.FreeGb is float fr ? $"  ·  {Fmt.Gb(fr)} free" : ""));
            foreach (var a in d.Attributes.Where(a => a.Id is 0x05 or 0xC5 or 0xC6 or 0xBB or 0xC4))
                R(a.Name, a.Raw.ToString("N0", CultureInfo.CurrentCulture));
            sp.Children.Add(rows);
            if (d.Attributes.Count > 0)
            {
                var all = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
                foreach (var a in d.Attributes)
                    Stat(all, $"{a.Id:X2}  {a.Name}", 11.5).Text = a.Raw.ToString("N0", CultureInfo.CurrentCulture);
                var toggle = new Button { Content = $"All SMART attributes ({d.Attributes.Count})", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
                toggle.Click += (_, _) => all.Visibility = all.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                sp.Children.Add(toggle);
                sp.Children.Add(all);
            }
            card.Child = sp;
            DriveCards.Children.Add(card);
        }
    }

    // ---------------------------------------------------------------- history

    string _historyMetric = "temp";
    int _historyHours = 1;
    int _historyLoad;

    void OnHistoryMetric(object sender, RoutedEventArgs e) { _historyMetric = (string)((FrameworkElement)sender).Tag; if (IsLoaded) LoadHistory(); }
    void OnHistoryRange(object sender, RoutedEventArgs e) { _historyHours = int.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture); if (IsLoaded) LoadHistory(); }
    void OnOpenHistoryFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(HistoryStore.Dir);
        Process.Start(new ProcessStartInfo("explorer.exe", HistoryStore.Dir) { UseShellExecute = true });
    }

    async void LoadHistory()
    {
        int ticket = ++_historyLoad;
        var to = DateTime.Now;
        var from = to.AddHours(-_historyHours);
        (string col, string name, string unit, Color color)[] lines = _historyMetric switch
        {
            "load" => new[] { ("cpu_load", "CPU", "%", CpuColor), ("gpu_load", "GPU", "%", GpuColor), ("ram_load", "RAM", "%", Theme.C("NetDown")) },
            "power" => new[] { ("cpu_power", "CPU", " W", CpuColor), ("gpu_power", "GPU", " W", GpuColor) },
            "vram" => new[] { ("vram_used_gb", "VRAM", " GB", GpuColor) },
            "net" => new[] { ("net_down_mbps", "Down", " Mb/s", Theme.C("NetDown")), ("net_up_mbps", "Up", " Mb/s", Theme.C("NetUp")) },
            "ping" => new[] { ("ping_ms", "Ping", " ms", Theme.C("NetUp")) },
            _ => new[] { ("cpu_temp", "CPU", " °C", CpuColor), ("gpu_temp", "GPU", " °C", GpuColor), ("gpu_hotspot", "GPU hot spot", " °C", TempLine) },
        };
        if (_historyHours >= 2160)
        {
            var tl = TrendLines(from);
            var ch = HistoryChartCtl;
            ch.Lines.Clear(); ch.Lines.AddRange(tl.Where(l => l.Points.Count > 0)); ch.From = from; ch.To = to; ch.FixedMax = 100;
            ch.EmptyText = "One point a day, starting today. Check back in a few days.";
            ch.Refresh();
            HistoryStats.Children.Clear();
            HistoryStats.Children.Add(new TextBlock { Text = "Daily temperature at the same load. A slow climb means dust or old paste.", Style = Res<Style>("Small"), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Measured only at matching loads (GPU at full power, CPU over 80%, CPU idle), so days compare fairly." });
            return;
        }
        var built = await Task.Run(() =>
        {
            var pts = HistoryStore.Load(from, to);
            var result = new List<HistoryChart.Line>();
            foreach (var (col, name, unit, color) in lines)
            {
                var raw = pts.Where(p => p.Values.ContainsKey(col)).Select(p => (p.Time, (double)p.Values[col])).ToList();
                result.Add(new HistoryChart.Line { Name = name, Unit = unit, Color = color, Points = Downsample(raw, from, to, 900) });
            }
            return result;
        });
        if (ticket != _historyLoad) return;
        var chart = HistoryChartCtl;
        chart.Lines.Clear();
        chart.Lines.AddRange(built.Where(l => l.Points.Count > 0));
        chart.From = from; chart.To = to;
        chart.FixedMax = _historyMetric is "temp" or "load" ? 100 : null;
        chart.EmptyText = _cfg.HistoryEnabled ? "No history for this range yet. It fills in while the app runs, in the tray too." : "History is turned off in Settings.";
        chart.Refresh();

        HistoryStats.Children.Clear();
        foreach (var l in chart.Lines)
        {
            var vals = l.Points.Select(p => p.v).ToList();
            var tb = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 22, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Res<Brush>("Sub") };
            tb.Inlines.Add(new System.Windows.Documents.Run("● " + l.Name + "  ") { Foreground = new SolidColorBrush(l.Color) });
            tb.Inlines.Add(new System.Windows.Documents.Run($"avg {vals.Average():0.#}{l.Unit} · max {vals.Max():0.#}{l.Unit}"));
            HistoryStats.Children.Add(tb);
        }
    }

    static List<(DateTime t, double v)> Downsample(List<(DateTime t, double v)> pts, DateTime from, DateTime to, int buckets)
    {
        if (pts.Count <= buckets) return pts;
        double span = (to - from).Ticks / (double)buckets;
        // Keep the max of each bucket: short spikes are what people look for in a history chart.
        return pts.GroupBy(p => (long)((p.t - from).Ticks / span))
                  .Select(g => (g.First().t, g.Max(p => p.v)))
                  .ToList();
    }

    // ---------------------------------------------------------- tab, banner

    void OnTab(object sender, RoutedEventArgs e)
    {
        if (DashboardView == null || SettingsView == null) return;
        var map = new (RadioButton tab, FrameworkElement view)[]
        {
            (TabDash, DashboardView), (TabProc, ProcView), (TabCores, CoresView), (TabDrives, DrivesView),
            (TabHistory, HistoryView), (TabSessions, SessionsView), (TabSystem, SystemView), (TabAll, SensorsView), (TabSettings, SettingsView),
        };
        foreach (var (tab, view) in map) view.Visibility = tab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (sender is RadioButton { IsChecked: true } picked)
        {
            UpdateNav(picked);
        }
        Notices.Visibility = TabDash.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        // The hardware line belongs to Home; on other pages it only crowds the header buttons.
        SubTitle.Visibility = TabDash.IsChecked == true || SubTitle.Text.StartsWith("Sensor error", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        UpdateBanner();
        foreach (var (nav, view, show) in _pages)
        {
            bool on = nav.IsChecked == true;
            view.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on) Safe("page " + nav.Content, () => show?.Invoke());
        }
        _procMon.Paused = TabProc.IsChecked != true;
        // Per-app network tracing (a kernel ETW session) only runs while the Network page is open.
        if (TabNet.IsChecked != true && _appIo.Running && !_testMode) _appIo.Stop();
        if (TabProc.IsChecked == true) { _procMon.Poke(); if (_procLast != null) ApplyProcesses(_procLast); }
        if (_last != null)
        {
            if (TabAll.IsChecked == true) ApplyAllSensors(_last);
            if (TabCores.IsChecked == true) ApplyCores(_last);
            if (TabDrives.IsChecked == true) { _lastDriveBuild = DateTime.MinValue; ApplyDriveHealth(_last); }
        }
        if (TabHistory.IsChecked == true) LoadHistory();
        if (TabSessions.IsChecked == true) BuildSessions();
        if (TabSystem.IsChecked == true) BuildSystem();
        if (TabSettings.IsChecked == true) { BuildPlans(); UpdateFpsStatus(); RefreshSetupViews(); }
    }

    /// <summary>
    /// Missing driver or admin rights: said once, on Home. Other pages show a lock on the values it affects,
    /// and the sidebar status stays amber until it's fixed.
    /// </summary>
    void UpdateBanner()
    {
        var parts = new List<string>();
        if (!_hasPawnIO)
            parts.Add("The PawnIO driver isn't installed: no CPU temperature, clocks, power or fans.");
        if (!_isAdmin && !_cfg.AdminBannerHidden)
            parts.Add("Not running as admin: no CPU temperature, fans, per-core data, drive health or FPS.");
        Banner.Visibility = parts.Count > 0 && TabDash.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        BannerText.Text = string.Join("\n", parts);
        ElevateBtn.Visibility = _isAdmin ? Visibility.Collapsed : Visibility.Visible;
        PawnIoBtn.Visibility = _hasPawnIO ? Visibility.Collapsed : Visibility.Visible;
        BannerClose.Visibility = _hasPawnIO ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnInstallPawnIo(object sender, RoutedEventArgs e) => InstallPawnIo();

    bool _pawnIoInstalling;

    /// <summary>Downloads PawnIO's signed installer and runs it; once the driver is there, offers a restart so the sensors pick it up.</summary>
    async void InstallPawnIo()
    {
        if (_pawnIoInstalling) return;
        _pawnIoInstalling = true;
        PawnIoBtn.IsEnabled = false;
        PawnIoBtn.Content = "Downloading…";
        try
        {
            if (await PawnIoSetup.InstallAsync())
            {
                if (MessageBox.Show(this, "PawnIO is installed. Restart PC Monitor now to read CPU temperatures, clocks and power?", "PC Monitor", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--handover") { UseShellExecute = true, Verb = _isAdmin ? "runas" : "" });
                    ExitApp();
                }
                else PawnIoBtn.Content = "Restart to use PawnIO";
            }
            else if (!PawnIoSetup.Installed) PawnIoBtn.Content = "Install PawnIO";
        }
        catch (Exception ex)
        {
            SensorService.LogError("pawnio install", ex);
            PawnIoBtn.Content = "Install PawnIO";
            MessageBox.Show(this, "PawnIO couldn't be installed: " + ex.Message + "\n\nYou can also get it from pawnio.eu.", "PC Monitor");
        }
        finally { PawnIoBtn.IsEnabled = true; _pawnIoInstalling = false; }
    }

    void OnBannerClose(object sender, RoutedEventArgs e) { _cfg.AdminBannerHidden = true; _cfg.Save(); UpdateBanner(); }

    void OnSideStatus(object sender, RoutedEventArgs e)
    {
        if (!_isAdmin) OnElevate(sender, e);
    }

    void OnElevate(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--handover") { UseShellExecute = true, Verb = "runas" });
            ExitApp();
        }
        catch (Win32Exception) { /* UAC prompt cancelled */ }
    }

    // --------------------------------------------------------------- settings

    readonly List<(AlertRule rule, CheckBox on, TextBox value)> _alertRows = new();
    TextBox _sustainBox = null!, _cooldownBox = null!;
    CheckBox _soundCheck = null!;
    bool _loadingSettings;

    void BuildSettings()
    {
        _loadingSettings = true;
        void Rule(string label, AlertRule rule, string unit)
        {
            var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            var on = new CheckBox { Content = label, IsChecked = rule.Enabled, VerticalAlignment = VerticalAlignment.Center };
            on.Click += OnSettingChanged;
            var box = new TextBox { Text = rule.Threshold.ToString("0", CultureInfo.InvariantCulture), HorizontalContentAlignment = HorizontalAlignment.Right };
            box.LostFocus += OnSettingChanged;
            var u = new TextBlock { Text = unit, Style = Res<Style>("Small"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            Grid.SetColumn(box, 1); Grid.SetColumn(u, 2);
            g.Children.Add(on); g.Children.Add(box); g.Children.Add(u);
            AlertSettings.Children.Add(g);
            _alertRows.Add((rule, on, box));
        }
        Rule("CPU temperature", _cfg.CpuTemp, "°C");
        Rule("GPU temperature", _cfg.GpuTemp, "°C");
        Rule("GPU hot spot", _cfg.GpuHotspot, "°C");
        Rule("GPU memory junction", _cfg.GpuMemTemp, "°C");
        Rule("VRAM in use", _cfg.VramPct, "%");
        Rule("RAM in use", _cfg.RamPct, "%");
        Rule("Any drive temperature", _cfg.DriveTemp, "°C");
        Rule("Any drive nearly full", _cfg.DriveFullPct, "%");

        var timing = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        TextBlock L(string t) => new() { Text = t, Style = Res<Style>("Small"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _sustainBox = new TextBox { Width = 50, Text = _cfg.SustainSeconds.ToString(CultureInfo.InvariantCulture) };
        _cooldownBox = new TextBox { Width = 50, Text = _cfg.CooldownMinutes.ToString(CultureInfo.InvariantCulture) };
        _sustainBox.LostFocus += OnSettingChanged; _cooldownBox.LostFocus += OnSettingChanged;
        timing.Children.Add(L("Hold for"));
        timing.Children.Add(_sustainBox);
        timing.Children.Add(L("s"));
        timing.Children.Add(L("   Repeat every"));
        timing.Children.Add(_cooldownBox);
        timing.Children.Add(L("min"));
        timing.ToolTip = "A warning fires once the reading has stayed over its limit this long, then waits this long before repeating.";
        AlertSettings.Children.Add(timing);
        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        _soundCheck = new CheckBox { Content = "Play a sound", IsChecked = _cfg.AlertSound, VerticalAlignment = VerticalAlignment.Center };
        _soundCheck.Click += OnSettingChanged;
        var test = new Button { Content = "Send a test warning", Margin = new Thickness(16, 0, 0, 0) };
        test.Click += (_, _) => Notify("Test warning", "This is what a warning looks like.");
        bottom.Children.Add(_soundCheck); bottom.Children.Add(test);
        AlertSettings.Children.Add(bottom);

        Choices(TrayChoices, new[] { ("CPU temp", TrayValue.CpuTemp), ("GPU temp", TrayValue.GpuTemp), ("CPU load", TrayValue.CpuLoad), ("GPU load", TrayValue.GpuLoad), ("Cycle", TrayValue.Cycle) },
                _cfg.Tray, v => { _cfg.Tray = v; _cfg.Save(); if (_last != null) UpdateTray(_last); });

        FpsCheck.IsChecked = _cfg.OverlayFps;
        PresentMonPath.Text = _cfg.PresentMonPath;
        PingHostBox.Text = _cfg.PingHost;
        HistoryCheck.IsChecked = _cfg.HistoryEnabled;
        HistoryDaysBox.Text = _cfg.HistoryDays.ToString(CultureInfo.InvariantCulture);
        BatteryText.Text = Battery() ?? "No battery: this is a desktop.";
        _loadingSettings = false;
    }

    void OnSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        static float F(TextBox b, float fallback) => float.TryParse(b.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : fallback;
        foreach (var (rule, on, box) in _alertRows)
        {
            rule.Enabled = on.IsChecked == true;
            rule.Threshold = F(box, rule.Threshold);
            box.Text = rule.Threshold.ToString("0", CultureInfo.InvariantCulture);
        }
        _cfg.SustainSeconds = (int)Math.Clamp(F(_sustainBox, _cfg.SustainSeconds), 1, 3600);
        _cfg.CooldownMinutes = (int)Math.Clamp(F(_cooldownBox, _cfg.CooldownMinutes), 1, 1440);
        _sustainBox.Text = _cfg.SustainSeconds.ToString(CultureInfo.InvariantCulture);
        _cooldownBox.Text = _cfg.CooldownMinutes.ToString(CultureInfo.InvariantCulture);
        _cfg.AlertSound = _soundCheck.IsChecked == true;

        bool overlayChanged = _cfg.OverlayFps != (FpsCheck.IsChecked == true);
        _cfg.OverlayFps = FpsCheck.IsChecked == true;

        string host = PingHostBox.Text.Trim();
        if (host.Length > 0 && host != _cfg.PingHost) { _cfg.PingHost = host; _ping.Host = host; _ping.ResetStats(); }
        PingHostBox.Text = _cfg.PingHost;

        _cfg.HistoryEnabled = HistoryCheck.IsChecked == true;
        _cfg.HistoryDays = (int)Math.Clamp(F(HistoryDaysBox, _cfg.HistoryDays), 1, 365);
        HistoryDaysBox.Text = _cfg.HistoryDays.ToString(CultureInfo.InvariantCulture);
        _history.Enabled = _cfg.HistoryEnabled;
        _history.KeepDays = _cfg.HistoryDays;
        _cfg.Save();
        if (overlayChanged) RebuildOverlay();
        UpdateFpsStatus();
    }

    void OnOpenOverlayPage(object sender, RoutedEventArgs e) => TabOverlay.IsChecked = true;

    /// <summary>A PresentMon the user already has: copied into the app's tools folder (an admin copy only runs PresentMon from there).</summary>
    void OnBrowsePresentMon(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "PresentMon|PresentMon*.exe|Programs|*.exe", Title = "Find PresentMon (console version)" };
        if (dlg.ShowDialog(this) != true) return;
        if (!PresentMonDownload.IsTrusted(dlg.FileName))
        {
            MessageBox.Show(this, "That file doesn't carry a valid Intel signature, so PC Monitor won't run it. Use Download PresentMon instead.", "PC Monitor");
            return;
        }
        try
        {
            string dest = Path.Combine(AppPaths.ToolsDir, Path.GetFileName(dlg.FileName));
            if (!AppPaths.IsUnder(dlg.FileName, AppPaths.ToolsDir))
            {
                if (!AppPaths.CanWrite(AppPaths.ToolsDir)) { MessageBox.Show(this, "PC Monitor's folder can't be written without admin rights. Restart as admin, then try again.", "PC Monitor"); return; }
                File.Copy(dlg.FileName, dest, true);
            }
            UsePresentMon(dest);
        }
        catch (Exception ex) { SensorService.LogError("presentmon copy", ex); MessageBox.Show(this, "Couldn't copy it: " + ex.Message, "PC Monitor"); }
    }

    async void OnDownloadPresentMon(object sender, RoutedEventArgs e)
    {
        if (!AppPaths.CanWrite(AppPaths.ToolsDir))
        {
            MessageBox.Show(this, "PC Monitor's folder can't be written without admin rights (and FPS needs admin anyway). Restart as admin, then press Download again.", "PC Monitor");
            return;
        }
        PresentMonDownloadBtn.IsEnabled = false;
        PresentMonDownloadBtn.Content = "Downloading…";
        try { UsePresentMon(await PresentMonDownload.DownloadAsync()); }
        catch (Exception ex)
        {
            SensorService.LogError("presentmon download", ex);
            FpsStatus.Text = "Download failed: " + ex.Message;
        }
        finally { PresentMonDownloadBtn.IsEnabled = true; PresentMonDownloadBtn.Content = "Download PresentMon"; }
    }

    void UsePresentMon(string path)
    {
        _cfg.PresentMonPath = path;
        _cfg.OverlayFps = true;
        FpsCheck.IsChecked = true;
        PresentMonPath.Text = path;
        _cfg.Save();
        RebuildOverlay();
        UpdateFpsStatus();
    }

    void BuildPlans()
    {
        var plans = PowerPlans.List();
        if (plans.Count == 0) { PlanChoices.Children.Clear(); PlanChoices.Children.Add(new TextBlock { Text = "Couldn't read power plans.", Style = Res<Style>("Small") }); return; }
        Choices(PlanChoices, plans.Select(p => (p.Name, p.Id)), plans.FirstOrDefault(p => p.Active)?.Id ?? Guid.Empty, id => PowerPlans.SetActive(id));
    }

    // ---------------------------------------------------- start with Windows

    static bool StartupTaskExists() => StartupTask.Exists();

    async void OnStartupToggle(object sender, RoutedEventArgs e)
    {
        bool enable = StartupToggle.IsChecked == true;
        StartupToggle.IsEnabled = false;
        try
        {
            if (!enable) { await Task.Run(() => StartupTask.Run(StartupTask.Script(false, "", false), StartupTask.Query()?.elevated == true)); return; }
            if (AppPaths.IsProtectedInstall)
            {
                // Program Files: safe to start as admin with no prompt.
                await Task.Run(() => StartupTask.Run(StartupTask.Script(true, AppPaths.Exe, true), true));
                return;
            }
            var pick = MessageBox.Show(this,
                "Most sensors (CPU temperature, fans, drive health, FPS) need admin rights.\n\n" +
                "Starting as admin without a prompt is only safe from Program Files, where other programs can't swap the file. Install there now?\n\n" +
                "Yes: install to Program Files and start as admin.\nNo: start from this folder without admin rights.",
                "Start with Windows", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (pick == MessageBoxResult.Yes) { if (Installer.BeginInstall(true)) ExitApp(); }
            else if (pick == MessageBoxResult.No) await Task.Run(() => StartupTask.Run(StartupTask.Script(true, AppPaths.Exe, false), false));
        }
        finally
        {
            if (!_exiting)
            {
                StartupToggle.IsChecked = await Task.Run(StartupTaskExists);
                StartupToggle.IsEnabled = true;
                UpdateStartupStatus();
            }
        }
    }

    /// <summary>After installing into Program Files, add desktop and Start menu shortcuts once.</summary>
    void MakeShortcutsOnce()
    {
        if (_testMode || Offline || _cfg.ShortcutsMade || !AppPaths.IsProtectedInstall) return;
        string exe = AppPaths.Exe;
        _ = Task.Run(() =>
        {
            bool ok = AppLinks.CreateBoth(exe);
            Dispatcher.InvokeAsync(() => { if (ok) { _cfg.ShortcutsMade = true; _cfg.Save(); } UpdateStartupStatus(); });
        });
    }

    void OnShortcut(object sender, RoutedEventArgs e)
    {
        bool ok = AppLinks.CreateBoth(AppPaths.Exe);
        if (ok) { _cfg.ShortcutsMade = true; _cfg.Save(); }
        UpdateStartupStatus();
        if (!ok) MessageBox.Show("Couldn't add the shortcut. The error log has the details.", "PC Monitor");
    }

    void OnInstall(object sender, RoutedEventArgs e)
    {
        var task = StartupTask.Query();
        if (Installer.BeginInstall(task != null)) ExitApp();
    }

    /// <summary>Explains where the app runs from, and offers the move to Program Files when an admin startup task points at a normal folder.</summary>
    async void UpdateStartupStatus()
    {
        var task = await Task.Run(StartupTask.Query);
        bool unsafeTask = task is { elevated: true } t && !AppPaths.IsUnder(t.exe, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        StartupStatus.Text = AppPaths.IsProtectedInstall
            ? "Installed in Program Files." + (task is { elevated: true } ? " Starts at sign-in with admin rights." : "")
            : unsafeTask
                ? "The startup task runs this copy as admin from a folder other programs can change. Install to Program Files to fix that."
                : "Running as a portable copy from " + AppPaths.BaseDir.TrimEnd('\\') + ".";
        StartupStatus.Foreground = unsafeTask ? Warm : Res<Brush>("Sub");
        InstallBtn.Visibility = AppPaths.IsProtectedInstall ? Visibility.Collapsed : Visibility.Visible;
        ShortcutBtn.Visibility = AppPaths.IsProtectedInstall && !File.Exists(AppLinks.DesktopLink) ? Visibility.Visible : Visibility.Collapsed;
        if (unsafeTask && !_unsafeTaskNoticeShown) { _unsafeTaskNoticeShown = true; ShowUnsafeTaskNotice(); }
    }
    bool _unsafeTaskNoticeShown;

    void ShowUnsafeTaskNotice()
    {
        // One slim line, like the admin banner, so it doesn't squeeze the dashboard.
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = "Starts as admin from a folder any program can change. Install to Program Files to close that gap; settings and history stay.", Foreground = Theme.B("BannerFg"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        var btn = new Button { Content = "Install to Program Files" };
        btn.Click += (_, _) => OnInstall(this, new RoutedEventArgs());
        Grid.SetColumn(btn, 1); g.Children.Add(btn);
        Notices.Children.Add(new Border { Background = Theme.B("BannerBg"), BorderBrush = Theme.B("BannerBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(6, 0, 6, 8), Child = g });
    }

    // ------------------------------------------------------- overlay, widget

    void OnOverlayToggle(object sender, RoutedEventArgs e) => SetOverlay(OverlayToggle.IsChecked == true);
    void OnWidgetToggle(object sender, RoutedEventArgs e) => SetWidget(WidgetToggle.IsChecked == true);

    void SetOverlay(bool on)
    {
        if (on && _overlay == null)
        {
            _overlay = new OverlayWindow(ActiveOverlayLayout());
            _overlay.Moved += _ => _cfg.Save();
            _overlay.Show();
        }
        else if (!on && _overlay != null)
        {
            _overlay.Close();
            _overlay = null;
        }
        OverlayToggle.IsChecked = on;
        if (_trayOverlay != null) _trayOverlay.Checked = on;
        if (!_testMode) { _cfg.OverlayOn = on; _cfg.Save(); }
        EnsureFps();
        if (_last != null) UpdateMini(_last);
    }

    void RebuildOverlay()
    {
        if (_overlay == null) { EnsureFps(); return; }
        SetOverlay(false);
        SetOverlay(true);
    }

    void SetWidget(bool on) => SetWidgets(on);

    string? FpsNote()
    {
        if (!_cfg.OverlayFps) return null;
        if (_fps.Running) return _fps.Error;
        if (FpsMonitor.Locate(_cfg.PresentMonPath) == null) return "needs PresentMon";
        if (!_isAdmin) return "needs admin";
        return _fps.Error ?? "starting…";
    }

    void EnsureFps()
    {
        // FPS is read while the overlay shows it, and during game sessions so the summary has it.
        bool want = (_overlay != null && _cfg.OverlayFps) || _sessions.Active || _fps.Recording;
        string? exe = FpsMonitor.Locate(_cfg.PresentMonPath);
        if (want && exe != null && _isAdmin) _fps.Start(exe);
        else if (_fps.Running) _fps.Stop();
    }

    void UpdateFpsStatus()
    {
        string? exe = FpsMonitor.Locate(_cfg.PresentMonPath);
        FpsStatus.Text = exe == null ? "Not found. The overlay works without FPS."
                       : !_isAdmin ? "Found. Reading FPS needs admin."
                       : _fps.Running ? "Running for the window in front." + (_fps.Error != null ? $" Last message: {_fps.Error}" : "")
                       : "Found. Runs while the overlay is on.";
    }

    void UpdateMini(Snapshot s)
    {
        if (!_testMode) _fps.CheckFallback(_sessions.Active || _fps.Recording);
        (float?, float?, string)? fps = _fps.Running ? _fps.Read() : null;
        if (_overlay != null)
        {
            var want = ActiveOverlayLayout();
            if (!ReferenceEquals(want, _overlay.Layout)) _overlay.SetLayout(want);
            _fpsDetail = _fps.Running ? _fps.ReadDetail() : null;
            _lastOverlayData = BuildOverlayData(s, fps);
            _overlay.Update(_lastOverlayData);
            StartOverlayFastRefresh();
        }
        UpdateWidgets(s);
    }

    const int HotkeyId = 0x5043; // "PC"
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    void RegisterOverlayHotkey()
    {
        if (_testMode) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
        RegisterHotKey(hwnd, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)'O');
        RegisterMoreHotkeys(hwnd);
        HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
        {
            if (msg == 0x0312) { int id = wp.ToInt32(); if (id == HotkeyId) SetOverlay(_overlay == null); else Safe("hotkey", () => HandleHotkey(id)); handled = true; }
            return IntPtr.Zero;
        });
    }

    // ------------------------------------------------------------------- tray

    void SetupTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowFromTray());
        _trayOverlay = new Forms.ToolStripMenuItem("Game overlay (Ctrl+Alt+O)", null, (_, _) => SetOverlay(_overlay == null));
        _trayWidget = new Forms.ToolStripMenuItem("Widget", null, (_, _) => SetWidget(_widgets.Count == 0));
        _trayPlans = new Forms.ToolStripMenuItem("Power plan");
        _trayPlans.DropDownItems.Add("(loading)");
        menu.Items.Add(_trayOverlay);
        menu.Items.Add(_trayWidget);
        menu.Items.Add(_trayPlans);
        var trayProfiles = new Forms.ToolStripMenuItem("Profile");
        trayProfiles.DropDownItems.Add("(loading)");
        menu.Items.Add(trayProfiles);
        menu.Opening += (_, _) =>
        {
            trayProfiles.DropDownItems.Clear();
            foreach (var pr in _cfg.Profiles) { var pp = pr; trayProfiles.DropDownItems.Add(new Forms.ToolStripMenuItem(pr.Name, null, (_, _) => ApplyProfile(pp, true)) { Checked = pr.Name == _cfg.ActiveProfile }); }
        };
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        menu.Opening += (_, _) =>
        {
            _trayPlans.DropDownItems.Clear();
            foreach (var p in PowerPlans.List())
            {
                var id = p.Id;
                _trayPlans.DropDownItems.Add(new Forms.ToolStripMenuItem(p.Name, null, (_, _) => PowerPlans.SetActive(id)) { Checked = p.Active });
            }
            if (_trayPlans.DropDownItems.Count == 0) _trayPlans.DropDownItems.Add("(none found)");
        };
        _tray = new Forms.NotifyIcon { Text = "PC Monitor", Visible = true, ContextMenuStrip = menu, Icon = Drawing.SystemIcons.Application };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowFromTray(); };
    }

    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

    void UpdateTray(Snapshot s)
    {
        if (_tray == null) return;
        string tip = $"CPU {Deg(s.CpuTemp)} · {Fmt.Pct(s.CpuLoad)}\nGPU {Deg(s.GpuTemp)} · {Fmt.Pct(s.GpuLoad)}\nRAM {Fmt.Pct(s.RamLoad)}";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;

        var which = _cfg.Tray;
        if (which == TrayValue.Cycle)
        {
            // Show each value for three seconds.
            var order = new[] { TrayValue.CpuTemp, TrayValue.GpuTemp, TrayValue.CpuLoad, TrayValue.GpuLoad };
            which = order[(_trayTick++ / 3) % order.Length];
        }
        // Fall back to the GPU temperature when the CPU can't be read (no admin / no PawnIO).
        if (which == TrayValue.CpuTemp && s.CpuTemp == null) which = TrayValue.GpuTemp;

        bool isCpu = which is TrayValue.CpuTemp or TrayValue.CpuLoad;
        bool isTemp = which is TrayValue.CpuTemp or TrayValue.GpuTemp;
        float? v = which switch { TrayValue.CpuTemp => s.CpuTemp, TrayValue.GpuTemp => s.GpuTemp, TrayValue.CpuLoad => s.CpuLoad, _ => s.GpuLoad };
        float warm = isCpu ? CpuWarm : GpuWarm, hot = isCpu ? CpuHot : GpuHot;
        string label = v is float f ? Math.Min(f, 999).ToString("0", CultureInfo.InvariantCulture) : "--";
        var baseColor = isCpu ? Drawing.Color.FromArgb(139, 124, 255) : Drawing.Color.FromArgb(32, 170, 120);
        var color = isTemp && v >= hot ? Drawing.Color.FromArgb(255, 92, 92)
                  : isTemp && v >= warm ? Drawing.Color.FromArgb(255, 181, 71)
                  : baseColor;
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var bg = new Drawing.SolidBrush(color);
            if (isTemp) g.FillEllipse(bg, 0, 0, 31, 31);
            else g.FillRectangle(bg, 0, 0, 32, 32); // square = load, circle = temperature
            using var font = new Drawing.Font("Segoe UI", label.Length > 2 ? 12f : 15f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            var size = g.MeasureString(label, font);
            g.DrawString(label, font, Drawing.Brushes.White, (32 - size.Width) / 2, (32 - size.Height) / 2 + 1);
        }
        IntPtr h = bmp.GetHicon();
        var old = _tray.Icon;
        _tray.Icon = Drawing.Icon.FromHandle(h);
        if (_trayIconHandle != IntPtr.Zero) { old?.Dispose(); DestroyIcon(_trayIconHandle); }
        _trayIconHandle = h;
    }

    // ----------------------------------------------------------------- alerts

    readonly Dictionary<string, int> _runs = new();
    readonly Dictionary<string, DateTime> _lastAlert = new();

    void CheckAlerts(Snapshot s)
    {
        var procs = _procMon.Latest;
        string Top(Func<ProcStat, double> by, string what)
        {
            var g = ProcessMonitor.Group(procs).OrderByDescending(by).FirstOrDefault();
            return g == null || by(g) <= 0 ? "" : $" Using the most {what}: {g.Name}.";
        }
        var hottestDrive = s.Drives.Where(d => d.Temp != null).OrderByDescending(d => d.Temp).FirstOrDefault();
        float? vramPct = s.VramUsed is float u && s.VramTotal is float t && t > 0 ? u / t * 100 : null;
        var fullest = s.Drives.Where(d => d.Used != null).OrderByDescending(d => d.Used).FirstOrDefault();

        var checks = new (string key, AlertRule rule, float? value, Func<string> msg)[]
        {
            ("cpu", _cfg.CpuTemp, s.CpuTemp, () => $"CPU is at {Fmt.Temp(s.CpuTemp)}." + Top(p => p.Cpu, "CPU")),
            ("gpu", _cfg.GpuTemp, s.GpuTemp, () => $"GPU is at {Fmt.Temp(s.GpuTemp)}." + Top(p => p.Gpu, "GPU")),
            ("hotspot", _cfg.GpuHotspot, s.GpuHotspot, () => $"GPU hot spot is at {Fmt.Temp(s.GpuHotspot)}." + Top(p => p.Gpu, "GPU")),
            ("gpumem", _cfg.GpuMemTemp, s.GpuMemTemp, () => $"GPU memory is at {Fmt.Temp(s.GpuMemTemp)}." + Top(p => p.Gpu, "GPU")),
            ("vram", _cfg.VramPct, vramPct, () => $"VRAM is {vramPct:0}% full ({s.VramUsed / 1024:0.0} of {s.VramTotal / 1024:0} GB)." + Top(p => p.VramBytes, "VRAM")),
            ("ram", _cfg.RamPct, s.RamLoad, () => $"RAM is {s.RamLoad:0}% full ({s.RamAvail:0.0} GB free)." + Top(p => p.MemBytes, "memory")),
            ("drive", _cfg.DriveTemp, hottestDrive?.Temp, () => $"{hottestDrive?.Name} is at {Fmt.Temp(hottestDrive?.Temp)}."),
            ("drivefull", _cfg.DriveFullPct, fullest?.Used, () => $"{fullest?.Name} is {fullest?.Used:0}% full" + (fullest?.FreeGb is float fr ? $" ({Fmt.Gb(fr)} free)." : ".") + " Nearly full SSDs get slower and wear faster."),
        };

        var messages = new List<string>();
        foreach (var (key, rule, value, msg) in checks)
        {
            bool over = rule.Enabled && value >= rule.Threshold;
            int run = over ? _runs.GetValueOrDefault(key) + 1 : 0;
            _runs[key] = run;
            if (run < _cfg.SustainSeconds) continue;
            // A full drive doesn't change minute to minute: remind once a day.
            var cooldown = key == "drivefull" ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(_cfg.CooldownMinutes);
            if (DateTime.Now - _lastAlert.GetValueOrDefault(key, DateTime.MinValue) < cooldown) continue;
            _lastAlert[key] = DateTime.Now;
            messages.Add(msg());
        }
        if (messages.Count > 0)
            Notify(messages.Count == 1 ? "Warning" : $"{messages.Count} warnings",
                   string.Join("\n", messages) + $"\n(for {_cfg.SustainSeconds} s or more)");
    }

    void Notify(string title, string text, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Warning, bool sound = true)
    {
        SendDiscord(title, text);
        LogAlert(title, text);
        if (_tray == null || QuietNow) return;
        _tray.ShowBalloonTip(8000, title, ShortForBalloon(text), icon);
        if (sound && _cfg.AlertSound) System.Media.SystemSounds.Exclamation.Play();
    }


    // ------------------------------------------------------------ test hooks

    int _dumpCount;

    /// <summary>Test hook: --dump file writes every sensor (and the parsed values) after a few readings, then exits.</summary>
    void MaybeDump(Snapshot s)
    {
        var argv = Environment.GetCommandLineArgs();
        int di = Array.IndexOf(argv, "--dump");
        if (di < 0 || di + 1 >= argv.Length || ++_dumpCount != 4) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"admin={_isAdmin} pawnio={_hasPawnIO}");
        sb.AppendLine($"cpu={s.CpuName} temp={s.CpuTemp} load={s.CpuLoad} clock={s.CpuClock} power={s.CpuPower}");
        sb.AppendLine($"gpu={s.GpuName} temp={s.GpuTemp} load={s.GpuLoad} vramUsedMB={s.VramUsed} vramTotalMB={s.VramTotal} fromNvml={s.GpuFromNvml} idle={s.GpuIdle} note={s.GpuNoteTitle}");
        sb.AppendLine($"ram used={s.RamUsed} avail={s.RamAvail} load={s.RamLoad}");
        sb.AppendLine($"superio={s.SuperIoName} unsupported={s.SuperIoUnsupported} fans={string.Join("; ", s.Fans.Select(f => $"{f.Name}={f.Value}"))}");
        sb.AppendLine($"cores={s.Cores.Count} ccds={string.Join("; ", s.CcdTemps.Select(c => $"{c.Name}={c.Value}"))}");
        foreach (var c in s.Cores) sb.AppendLine($"  core {c.Index}: load={c.Load} clock={c.Clock} eff={c.EffClock} temp={c.Temp} power={c.Power}");
        foreach (var d in s.Drives) sb.AppendLine($"drive {d.Name}: temp={d.Temp} life={d.Life} used%={d.PercentUsed} spare={d.Spare} written={d.DataWrittenGb} hours={d.PowerOnHours} cycles={d.PowerOnCount} total={d.TotalGb} attrs={d.Attributes.Count}");
        sb.AppendLine($"ping={_pingMs} loss={_pingLoss} procs={_procMon.Latest.Count} topCpu={_procMon.Latest.OrderByDescending(p => p.Cpu).FirstOrDefault()?.Name} topGpu={_procMon.Latest.OrderByDescending(p => p.Gpu).FirstOrDefault()?.Name}");
        sb.AppendLine($"plans={string.Join("; ", PowerPlans.List().Select(p => p.Name + (p.Active ? "*" : "")))} battery={Battery()}");
        sb.AppendLine($"limits gpu={_limits.Gpu} (reasons=0x{Nvml.Reasons() ?? 0:X}) cpu={_limits.Cpu}");
        if (_sys != null)
            sb.AppendLine($"sys ram={_sys.RunningMts} rated={_sys.RatedMts} jedec={_sys.JedecMts} profileOff={_sys.ProfileOff} ddr5={_sys.IsDdr5} bios={_sys.BiosVersion} {_sys.BiosDate:yyyy-MM-dd} board={_sys.Board} driver={_sys.GpuDriver} {_sys.GpuDriverDate:yyyy-MM-dd} pl={_sys.GpuPowerLimit} win={_sys.Windows}");
        try
        {
            foreach (var d in Displays.List()) sb.AppendLine($"display {d.Device} name={d.Name} adapter={d.Adapter} {d.Width}x{d.Height}@{d.Hz} max={d.MaxHz} rates={string.Join("/", d.RatesAtRes)} virtual={d.IsVirtual}");
            var wc = WinChecks.Read();
            sb.AppendLine($"win hags={wc.Hags} gamemode={wc.GameMode} vbs={wc.Vbs} hvci={wc.MemoryIntegrity} secureboot={wc.SecureBoot} tpm={wc.Tpm} {wc.TpmVersion} pcie=gen{wc.PcieGen}x{wc.PcieWidth} max=gen{wc.PcieMaxGen}x{wc.PcieMaxWidth} gpuMaxGen={wc.GpuMaxGen} bar1={wc.Bar1Mb} vram={wc.VramMb} rebar={wc.Rebar} plan={wc.ActivePlan}");
            var w = WifiInfo.Read();
            sb.AppendLine($"wifi state={w?.State} ssid={(w?.Ssid.Length > 0 ? "(set)" : "")} band={w?.Band} ch={w?.Channel} radio={w?.Radio} signal={w?.Signal} rx={w?.RxMbps} tx={w?.TxMbps} vpn={string.Join(",", Vpn.Active())}");
            sb.AppendLine($"fans={Nvml.FanCount()} fanRange={Nvml.FanRange()} fan0={Nvml.FanPct(0)} power={Nvml.PowerRange()} offsets={Nvml.Offsets()}");
            var io = _appIo.Running ? _appIo.Sample() : null;
            sb.AppendLine($"appio running={_appIo.Running} error={_appIo.Error} pids={io?.Count} topNet={(io == null ? "" : string.Join(",", io.OrderByDescending(k => k.Value[0] + k.Value[1]).Take(3).Select(k => k.Key + ":" + (k.Value[0] + k.Value[1]))))} topDisk={(io == null ? "" : string.Join(",", io.OrderByDescending(k => k.Value[2] + k.Value[3]).Take(3).Select(k => k.Key + ":" + (k.Value[2] + k.Value[3]))))}");
            var sec = SecurityInfo.Read();
            sb.AppendLine($"security av={sec.AvName} rt={sec.RealTime} fw={string.Join(",", sec.Firewall.Select(k => k.Key + "=" + k.Value))} reboot={sec.PendingReboot}");
            try { var md = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump"); sb.AppendLine($"minidumps={(Directory.Exists(md) ? Directory.GetFiles(md).Length : 0)}"); } catch (Exception me) { sb.AppendLine("minidumps error " + me.Message); }
            sb.AppendLine($"theme={Theme.Current} cardFrozen={(Application.Current.Resources["Card"] as Freezable)?.IsFrozen}");
        }
        catch (Exception e) { sb.AppendLine("checks failed: " + e.Message); }
        sb.AppendLine("---- all sensors");
        foreach (var r in s.All) sb.AppendLine($"{r.Hardware} | {r.Name} | {r.Type} | {r.Value}");
        File.WriteAllText(argv[di + 1], sb.ToString());
        if (!argv.Contains("--screenshot")) ExitApp();
    }

    /// <summary>Test hook: saves PNGs of every tab (plus the overlay and widget) to the given folder, then exits.</summary>
    async void SelfScreenshot(string dir)
    {
        Directory.CreateDirectory(dir);
        void Save(FrameworkElement root, Brush bg, string name)
        {
            var dpi = VisualTreeHelper.GetDpi(root);
            double w = root.ActualWidth + root.Margin.Left + root.Margin.Right;
            double h = root.ActualHeight + root.Margin.Top + root.Margin.Bottom;
            if (w < 1 || h < 1) return;
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)(w * dpi.DpiScaleX), (int)(h * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            var vis = new DrawingVisual();
            using (var dc = vis.RenderOpen())
            {
                dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
                dc.DrawRectangle(new VisualBrush(root), null, new Rect(root.Margin.Left, root.Margin.Top, root.ActualWidth, root.ActualHeight));
            }
            rtb.Render(vis);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var f = File.Create(Path.Combine(dir, name));
            enc.Save(f);
        }
        await Task.Delay(8000);
        var tabs = new (RadioButton tab, string file)[]
        {
            (TabDash, "dashboard.png"), (TabProc, "processes.png"), (TabCores, "cores.png"), (TabDrives, "drives.png"),
            (TabHistory, "history.png"), (TabSessions, "sessions.png"), (TabSystem, "system.png"), (TabAll, "sensors.png"), (TabSettings, "settings.png"),
        };
        foreach (var (tab, file) in tabs)
        {
            tab.IsChecked = true;
            await Task.Delay(tab == TabProc ? 5000 : 2500);
            Save((FrameworkElement)Content, Background, file);
        }
        foreach (var (nav, _, _) in _pages.ToList())
        {
            nav.IsChecked = true;
            await Task.Delay(6000); // these pages load in the background
            Save((FrameworkElement)Content, Background, "page-" + nav.Content.ToString()!.Replace(" ", "").Replace("&", "") + ".png");
        }
        SetOverlay(true);
        SetWidget(true);
        await Task.Delay(2500);
        if (_overlay?.Content is FrameworkElement o) Save(o, Brushes.DimGray, "overlay.png");
        if (_widgets.FirstOrDefault()?.Content is FrameworkElement wd) Save(wd, Brushes.DimGray, "widget.png");
        ExitApp();
    }

    // ------------------------------------------------------------- lifecycle

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        ExitApp();
    }

    void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try { var hw = new WindowInteropHelper(this).Handle; foreach (var id in new[] { HotkeyId, 0x5044, 0x5045, 0x5046, 0x5047, 0x5048 }) UnregisterHotKey(hw, id); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.xaml.cs:1442", ignored); }
        try { _appIo.Dispose(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.xaml.cs:1443", ignored); }
        try { var frames = _fps.EndSession(); if (_sessions.Finish() is GameSession g) { ApplyFrameStats(g, frames); SessionStore.Add(g); } } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.xaml.cs:1444", ignored); }
        RevertHardware();
        try { _stressCts?.Cancel(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.xaml.cs:1446", ignored); }
        _svc.Dispose();
        _procMon.Dispose();
        _ping.Dispose();
        _fps.Dispose();
        _history.Dispose();
        _overlay?.Close();
        foreach (var w in _widgets.ToList()) w.Close();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        if (_trayIconHandle != IntPtr.Zero) DestroyIcon(_trayIconHandle);
        Application.Current.Shutdown();
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    void DarkTitleBar()
    {
        int on = Theme.IsLight ? 0 : 1;
        var hwnd = new WindowInteropHelper(this).Handle;
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
    }
}
