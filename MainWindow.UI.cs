using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PCMonitor;

/// <summary>
/// Dashboard layout (show/hide/reorder cards), compact view, hover history, click-to-drill, health pill,
/// animations, keyboard navigation, search, pinned sensors, welcome and what's-new cards, settings backup.
/// </summary>
public partial class MainWindow
{
    // ----------------------------------------------------------- dashboard

    Dictionary<string, (Border card, string name)> DashCards() => new()
    {
        ["cpu"] = (CardCpu, "Processor"), ["gpu"] = (CardGpu, "Graphics"), ["mem"] = (CardMem, "Memory"),
        ["storage"] = (CardStorage, "Storage"), ["net"] = (CardNet, "Network"), ["cool"] = (CardCool, "Cooling & board"),
    };

    /// <summary>Lays the dashboard out from the saved order and hidden list (12-column grid, cards share each row).</summary>
    void LayoutDashboard()
    {
        var cards = DashCards();
        var g = DashboardView;
        g.ColumnDefinitions.Clear();
        for (int i = 0; i < 12; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(List<string> order, int row, IEnumerable<string> all)
        {
            var keys = order.Where(all.Contains).Concat(all.Where(k => !order.Contains(k))).ToList();
            var vis = keys.Where(k => !_cfg.DashHidden.Contains(k)).ToList();
            foreach (var k in keys) cards[k].card.Visibility = vis.Contains(k) ? Visibility.Visible : Visibility.Collapsed;
            int span = vis.Count == 0 ? 12 : 12 / vis.Count;
            for (int i = 0; i < vis.Count; i++)
            {
                var c = cards[vis[i]].card;
                Grid.SetRow(c, row); Grid.SetColumn(c, i * span); Grid.SetColumnSpan(c, i == vis.Count - 1 ? 12 - i * span : span);
            }
            g.RowDefinitions[row].Height = vis.Count == 0 ? new GridLength(0) : new GridLength(row == 0 ? 1.2 : 1, GridUnitType.Star);
        }
        Row(_cfg.DashTop, 0, new[] { "cpu", "gpu" });
        Row(_cfg.DashBottom, 1, new[] { "mem", "storage", "net", "cool" });
    }

    void DashboardSettings(Panel host)
    {
        host.Children.Add(new TextBlock { Text = "Dashboard cards (tick to show, arrows to reorder within a row)", Style = Res<Style>("Small"), Margin = new Thickness(0, 12, 0, 4) });
        var cards = DashCards();
        foreach (var (rowList, keys) in new[] { (_cfg.DashTop, new[] { "cpu", "gpu" }), (_cfg.DashBottom, new[] { "mem", "storage", "net", "cool" }) })
        {
            var order = rowList.Where(keys.Contains).Concat(keys.Where(k => !rowList.Contains(k))).ToList();
            rowList.Clear(); rowList.AddRange(order);
            var wp = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
            foreach (var k in order)
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 4) };
                var cb = new CheckBox { Content = cards[k].name, IsChecked = !_cfg.DashHidden.Contains(k), VerticalAlignment = VerticalAlignment.Center };
                var key = k; var list = rowList;
                cb.Click += (_, _) => { if (cb.IsChecked == true) _cfg.DashHidden.Remove(key); else if (!_cfg.DashHidden.Contains(key)) _cfg.DashHidden.Add(key); _cfg.Save(); LayoutDashboard(); };
                var left = new Button { Content = "←", Padding = new Thickness(0), Margin = new Thickness(6, 0, 2, 0), ToolTip = "Move left" };
                var right = new Button { Content = "→", Padding = new Thickness(0), ToolTip = "Move right" };
                left.Click += (_, _) => { int i = list.IndexOf(key); if (i > 0) { list.RemoveAt(i); list.Insert(i - 1, key); _cfg.Save(); LayoutDashboard(); RebuildDashSettings(); } };
                right.Click += (_, _) => { int i = list.IndexOf(key); if (i < list.Count - 1) { list.RemoveAt(i); list.Insert(i + 1, key); _cfg.Save(); LayoutDashboard(); RebuildDashSettings(); } };
                sp.Children.Add(cb); sp.Children.Add(left); sp.Children.Add(right);
                wp.Children.Add(sp);
            }
            host.Children.Add(wp);
        }
    }
    StackPanel? _dashSettingsHost;
    void RebuildDashSettings() { if (_dashSettingsHost == null) return; _dashSettingsHost.Children.Clear(); DashboardSettings(_dashSettingsHost); }

    // -------------------------------------------------------------- compact

    double _fullW, _fullH;

    void OnCompact(object sender, RoutedEventArgs e) => SetCompact(CompactToggle.IsChecked == true);

    void SetCompact(bool on)
    {
        _cfg.Compact = on; _cfg.Save();
        CompactToggle.IsChecked = on;
        SideCol.Width = on ? new GridLength(0) : new GridLength(200);
        SideBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        foreach (var chart in new FrameworkElement[] { CpuChart, GpuChart })
            if (chart.Parent is FrameworkElement holder) holder.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on)
        {
            TabDash.IsChecked = true;
            if (WindowState == WindowState.Normal) { _fullW = Width; _fullH = Height; }
            MinWidth = 640; MinHeight = 420;
            Width = 900; Height = 560;
        }
        else
        {
            MinWidth = 960; MinHeight = 640;
            if (_fullW > 0) { Width = _fullW; Height = _fullH; }
        }
    }

    // -------------------------------------------------------- hover history

    readonly Dictionary<string, Queue<float>> _trend = new();

    void TrackTrend(Snapshot s)
    {
        void T(string k, float? v) { if (v is not float f) return; if (!_trend.TryGetValue(k, out var q)) _trend[k] = q = new Queue<float>(); q.Enqueue(f); while (q.Count > 300) q.Dequeue(); }
        T("CPU temperature", s.CpuTemp); T("CPU load", s.CpuLoad); T("CPU clock", s.CpuClock); T("CPU power", s.CpuPower);
        T("GPU temperature", s.GpuTemp); T("GPU load", s.GpuLoad); T("GPU power", s.GpuPower); T("GPU clock", s.GpuClock);
        T("GPU hot spot", s.GpuHotspot); T("GPU memory", s.GpuMemTemp); T("GPU fan", s.GpuFanRpm);
        T("RAM", s.RamLoad); T("VRAM", s.VramUsed / 1024); T("Download", s.NetDown); T("Upload", s.NetUp);
    }

    /// <summary>Hovering the element shows that value's last 5 minutes.</summary>
    void HoverHistory(FrameworkElement el, string key)
    {
        var tip = new ToolTip { Background = Res<Brush>("Card"), BorderBrush = Res<Brush>("CardBorder"), Foreground = Res<Brush>("Fg"), Padding = new Thickness(10) };
        el.ToolTip = tip;
        tip.Opened += (_, _) =>
        {
            var sp = new StackPanel { Width = 260 };
            var vals = _trend.TryGetValue(key, out var q) ? q.ToList() : new List<float>();
            sp.Children.Add(new TextBlock { Text = $"{key} · last {Math.Max(1, vals.Count / 60)} min", Foreground = Res<Brush>("Sub"), FontSize = 11 });
            if (vals.Count > 1)
            {
                var c = new Canvas { Height = 60, Width = 260, Margin = new Thickness(0, 6, 0, 4) };
                float min = vals.Min(), max = vals.Max(); if (max - min < 1) max = min + 1;
                var pl = new System.Windows.Shapes.Polyline { Stroke = Res<Brush>("CpuAccent"), StrokeThickness = 1.5 };
                for (int i = 0; i < vals.Count; i++) pl.Points.Add(new Point(i * 260.0 / (vals.Count - 1), 60 - (vals[i] - min) / (max - min) * 56 - 2));
                c.Children.Add(pl);
                sp.Children.Add(c);
                sp.Children.Add(new TextBlock { Text = $"min {min:0.#} · avg {vals.Average():0.#} · max {max:0.#}", Foreground = Res<Brush>("Fg"), FontSize = 11.5 });
            }
            else sp.Children.Add(new TextBlock { Text = "Collecting…", Foreground = Res<Brush>("Fg") });
            tip.Content = sp;
        };
    }

    void InitHovers()
    {
        HoverHistory(CpuTempGauge, "CPU temperature"); HoverHistory(CpuLoadGauge, "CPU load");
        HoverHistory(GpuTempGauge, "GPU temperature"); HoverHistory(GpuLoadGauge, "GPU load");
        foreach (var (tb, key) in new (TextBlock, string)[] { (_cpuClock, "CPU clock"), (_cpuPower, "CPU power"), (_gpuClock, "GPU clock"), (_gpuPower, "GPU power"), (_gpuHot, "GPU hot spot"), (_gpuMem, "GPU memory"), (_gpuFan, "GPU fan") })
            if (tb.Parent is FrameworkElement row) HoverHistory(row, key);
        HoverHistory(RamText, "RAM"); HoverHistory(VramText, "VRAM"); HoverHistory(NetDown, "Download"); HoverHistory(NetUp, "Upload");

        // Click to drill into History.
        void Drill(FrameworkElement el, string metric)
        {
            el.Cursor = Cursors.Hand;
            el.MouseLeftButtonUp += (_, _) => OpenHistory(metric);
        }
        Drill(CpuTempGauge, "temp"); Drill(GpuTempGauge, "temp"); Drill(CpuLoadGauge, "load"); Drill(GpuLoadGauge, "load");
        Drill(RamText, "load"); Drill(VramText, "vram"); Drill(NetDown, "net"); Drill(NetUp, "net");
    }

    void OpenHistory(string metric)
    {
        TabHistory.IsChecked = true;
        foreach (var rb in FindAll<RadioButton>(HistoryView).Where(r => r.GroupName == "hm"))
            if ((string)rb.Tag == metric) rb.IsChecked = true;
    }

    static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var d in FindAll<T>(c)) yield return d;
        }
    }

    // -------------------------------------------------------------- animation

    static void Animate(RingGauge g, double to)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(450)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        g.BeginAnimation(RingGauge.ValueProperty, a);
    }

    // ------------------------------------------------------------ health pill

    int _healthScore = -1;

    static int HealthScore(IEnumerable<(Status st, string title)> checks) =>
        Math.Clamp(100 - checks.Sum(c => c.st switch { Status.Bad => 15, Status.Warn => 6, _ => 0 }), 0, 100);

    void UpdateStatusPill()
    {
        if (_lastChecks.Count == 0) { StatusPill.Content = "Checking…"; return; }
        _healthScore = HealthScore(_lastChecks);
        int fix = _lastChecks.Count(c => c.st is Status.Warn or Status.Bad);
        // Only real problems colour the pill; suggestions (old BIOS, Secure Boot off...) stay on the Checkup page.
        StatusPill.Content = fix == 0 ? $"● Health {_healthScore}" : $"● Health {_healthScore}  ·  {fix} to fix";
        StatusPill.Foreground = fix == 0 ? Res<Brush>("Sub") : _lastChecks.Any(c => c.st == Status.Bad) ? Hot : Warm;
    }

    void OnStatusPill(object sender, RoutedEventArgs e) => TabCheckup.IsChecked = true;

    // ------------------------------------------------------------- keyboard

    void OnKeys(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ctrl && e.Key == Key.F) { if (_cfg.Compact) SetCompact(false); SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; return; }
        if (e.Key == Key.Escape && SearchBox.IsKeyboardFocused) { SearchBox.Text = ""; Keyboard.ClearFocus(); e.Handled = true; return; }
        if (ctrl && e.Key is >= Key.D1 and <= Key.D9 && !(Keyboard.FocusedElement is TextBox))
        {
            var navs = NavPanel.Children.OfType<RadioButton>().Where(r => r.Visibility == Visibility.Visible).ToList();
            int i = e.Key - Key.D1;
            if (i < navs.Count) { navs[i].IsChecked = true; e.Handled = true; }
        }
        if (ctrl && e.Key is Key.Tab or Key.PageDown or Key.PageUp)
        {
            var navs = NavPanel.Children.OfType<RadioButton>().Where(r => r.Visibility == Visibility.Visible).ToList();
            int cur = navs.FindIndex(r => r.IsChecked == true || r.Tag as string == "on");
            bool back = e.Key == Key.PageUp || (e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
            navs[(cur + (back ? navs.Count - 1 : 1)) % navs.Count].IsChecked = true;
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------ nav groups

    /// <summary>Sidebar entries that hold several pages, shown as tabs at the top of the page.</summary>
    (RadioButton leader, string title, (RadioButton tab, string label)[] tabs)[]? _navGroups;

    (RadioButton leader, string title, (RadioButton tab, string label)[] tabs)[] NavGroups => _navGroups ??= new[]
    {
        (TabAll, "Sensors", new[] { (TabAll, "All sensors"), (TabProc, "Processes"), (TabCores, "CPU cores"), (TabDrives, "Drives") }),
        (TabAuto, "Profiles & game mode", new[] { (TabAuto, "Profiles & rules"), (TabGame, "Game mode") }),
        (TabCheckup, "Checkup", new[] { (TabCheckup, "Checkup"), (TabCrashes, "Crashes & uptime"), (TabSystem, "System"), (TabStress, "Stress test") }),
    };

    static bool IsSubPage(FrameworkElement nav) => nav.Tag as string == "sub";

    /// <summary>Page title, the tab strip and the lit sidebar entry for the page that was just opened.</summary>
    void UpdateNav(RadioButton picked)
    {
        var group = NavGroups.FirstOrDefault(g => g.tabs.Any(t => t.tab == picked));
        foreach (var g in NavGroups) g.leader.Tag = g.leader == group.leader && picked != g.leader ? "on" : null;
        SubTabs.Children.Clear();
        if (group.leader == null)
        {
            PageTitle.Text = picked.Content?.ToString() ?? "";
            SubTabs.Visibility = Visibility.Collapsed;
            return;
        }
        PageTitle.Text = group.title;
        foreach (var (tab, label) in group.tabs)
        {
            var b = new ToggleButton { Content = label, IsChecked = tab == picked, Style = Res<Style>("Pill"), Margin = new Thickness(0, 0, 6, 0) };
            var t = tab;
            b.Click += (_, _) => { b.IsChecked = true; t.IsChecked = true; };
            SubTabs.Children.Add(b);
        }
        SubTabs.Visibility = Visibility.Visible;
    }

    // --------------------------------------------------------------- search

    static readonly (string words, string page)[] SearchIndex =
    {
        ("temperature temp heat hot fan curve cooling undervolt", "GPU tuning"), ("fps frame rate overlay hud stutter frametime widget tray", "Overlay & widgets"),
        ("theme dark light oled accent colour color size scale units fahrenheit hotkey shortcut", "Settings"), ("alert warning notification threshold discord quiet", "Settings"),
        ("ram memory expo xmp speed bios driver chipset specs", "System"), ("power limit overclock offset clock", "GPU tuning"),
        ("refresh hz monitor display", "Checkup"), ("wifi wi-fi ping jitter speed bufferbloat lag server", "Network"),
        ("crash blue screen bsod whea uptime sleep wake", "Crashes & uptime"), ("health checkup secure boot tpm resizable bar hags antivirus firewall", "Checkup"),
        ("profile rule schedule automation idle quiet", "Profiles & game mode"), ("session game played fps benchmark 1% low", "Sessions & benchmarks"),
        ("game mode priority boost latency reflex gsync", "Game mode"), ("stress test memory test", "Stress test"),
        ("process app cpu usage", "Processes"), ("cores ccd per-core", "CPU cores"), ("smart wear drive health", "Drives"), ("chart graph trend history dust", "History"),
    };

    void OnSearch(object sender, TextChangedEventArgs e)
    {
        SearchResults.Children.Clear();
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        string q = SearchBox.Text.Trim();
        // Search also finds the pages that are tabs inside another page.
        var navs = NavPanel.Children.OfType<RadioButton>().Where(r => r.Visibility == Visibility.Visible || IsSubPage(r)).ToList();
        if (q.Length < 2) { ApplySensorFilter(""); return; }
        var hits = new List<(string label, Action go)>();
        foreach (var n in navs.Where(n => (n.Content?.ToString() ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)))
            hits.Add(("→ " + n.Content, () => n.IsChecked = true));
        foreach (var (words, page) in SearchIndex.Where(s => s.words.Split(' ').Any(w => w.StartsWith(q, StringComparison.OrdinalIgnoreCase))))
        {
            var nav = navs.FirstOrDefault(n => (n.Content?.ToString() ?? "") == page);
            if (nav != null && !hits.Any(h => h.label == "→ " + page)) hits.Add(("→ " + page, () => nav.IsChecked = true));
        }
        var sensors = _last?.All.Where(r => !r.IsNote && (r.Name + " " + r.Hardware).Contains(q, StringComparison.OrdinalIgnoreCase)).Take(6).ToList() ?? new();
        foreach (var r in sensors)
            hits.Add(($"{r.Name} · {Fmt.Sensor(r.Type, r.Value)}", () => { TabAll.IsChecked = true; ApplySensorFilter(q); }));
        if (sensors.Count > 0) hits.Add(($"All sensors matching \"{q}\"", () => { TabAll.IsChecked = true; ApplySensorFilter(q); }));
        foreach (var (label, go) in hits.Take(10))
        {
            var b = new Button { Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 3) };
            b.Click += (_, _) => go();
            SearchResults.Children.Add(b);
        }
        if (hits.Count == 0) SearchResults.Children.Add(new TextBlock { Text = "Nothing found", Style = Res<Style>("Small"), Margin = new Thickness(8, 0, 0, 4) });
    }

    void ApplySensorFilter(string q)
    {
        var view = CollectionViewSource.GetDefaultView(_rows);
        view.Filter = q.Length < 2 ? null : o => o is SensorRow r && !r.IsHeader && (r.Name + " " + r.Hardware).Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    // ----------------------------------------------------------------- pins

    void OnSensorRightClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not SensorRow row || row.IsHeader || row.Id.Length == 0) return;
        bool pinned = _cfg.Pins.Contains(row.Id);
        var menu = new ContextMenu();
        var item = new MenuItem { Header = pinned ? "Unpin" : "Pin to the dashboard and widgets" };
        item.Click += (_, _) => { if (pinned) _cfg.Pins.Remove(row.Id); else _cfg.Pins.Add(row.Id); _cfg.Save(); _coolingKey = null; RebuildWidgets(); };
        menu.Items.Add(item);
        menu.IsOpen = true;
        e.Handled = true;
    }

    List<(string name, string value)> PinnedValues(Snapshot s) =>
        _cfg.Pins.Select(id => s.All.FirstOrDefault(r => r.Id == id)).Where(r => r != null)
                 .Select(r => (r!.Name, Fmt.Sensor(r.Type, r.Value))).ToList();

    // --------------------------------------------------- welcome / what's new

    void ShowNotices()
    {
        Notices.Children.Clear();
        string ver = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";
        if (!_cfg.FirstRunDone)
        {
            var (card, body) = Notice("Welcome to PC Monitor");
            int missing = SetupItems().Count(i => !i.Ok);
            Para(body, missing == 0 ? "Everything's set up: all sensors, FPS and game sessions work." : "Most readings depend on these. Each one ticks itself off once it's done:", Res<Brush>("Fg"), 13, 2);
            SetupChecklist(body);
            var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; body.Children.Add(row);
            Btn(row, "Run the Checkup", () => TabCheckup.IsChecked = true);
            Btn(row, missing == 0 ? "Got it" : "Hide this (it's also in Settings)", () => { _cfg.FirstRunDone = true; _cfg.LastSeenVersion = ver; _cfg.Save(); ShowNotices(); });
        }
        else if (_cfg.LastSeenVersion != ver && Changelog.Notes.TryGetValue(ver, out var notes))
        {
            var (card, body) = Notice($"What's new in {ver}");
            foreach (var n in notes) Para(body, "• " + n, Res<Brush>("Fg"), 12.5, 2);
            var row = new WrapPanel(); body.Children.Add(row);
            Btn(row, "Got it", () => { _cfg.LastSeenVersion = ver; _cfg.Save(); ShowNotices(); });
        }
    }

    (Border, StackPanel) Notice(string title)
    {
        var body = new StackPanel();
        var card = new Border { Background = Res<Brush>("Card"), BorderBrush = Res<Brush>("CpuAccent"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(6, 0, 6, 8), Child = body };
        body.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Fg") });
        Notices.Children.Add(card);
        return (card, body);
    }

    // ------------------------------------------------------ settings backup

    void BackupCard(Panel host)
    {
        host.Children.Add(new TextBlock { Text = "Settings backup", Style = Res<Style>("Small"), Margin = new Thickness(0, 12, 0, 4) });
        var row = new WrapPanel(); host.Children.Add(row);
        Btn(row, "Export settings…", () =>
        {
            var dlg = new SaveFileDialog { FileName = $"PCMonitor-settings-{DateTime.Now:yyyyMMdd}.json", Filter = "Settings|*.json" };
            if (dlg.ShowDialog(this) == true) { _cfg.Save(); File.Copy(Path.Combine(AppSettings.Dir, "settings.json"), dlg.FileName, true); }
        }, "Everything: warnings, fan curves, profiles, rules, overlay layouts, widgets");
        Btn(row, "Import settings…", () =>
        {
            var dlg = new OpenFileDialog { Filter = "Settings|*.json" };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var text = File.ReadAllText(dlg.FileName);
                if (JsonSerializer.Deserialize<AppSettings>(text, new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }) == null) throw new InvalidDataException();
                AppSettings.WriteAtomic(Path.Combine(AppSettings.Dir, "settings.json"), text);
                if (MessageBox.Show(this, "Settings imported. Restart PC Monitor now to use them?", "PC Monitor", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                {
                    AppSettings.SaveBlocked = true; // don't let this copy write its old settings over the imported file on exit
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--handover") { UseShellExecute = true, Verb = _isAdmin ? "runas" : "" });
                    ExitApp();
                }
            }
            catch { MessageBox.Show(this, "That file isn't a PC Monitor settings file.", "PC Monitor"); }
        });
        Btn(row, "Report a problem…", () =>
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"PC Monitor {typeof(MainWindow).Assembly.GetName().Version} on {_sys?.Windows}");
            sb.AppendLine($"{_last?.CpuName} · {_last?.GpuName} · {_sys?.Board} · admin={_isAdmin}");
            try { var log = Path.Combine(AppSettings.Dir, "errors.log"); if (File.Exists(log)) sb.AppendLine("--- last errors ---").AppendLine(string.Join("\n", File.ReadAllLines(log).TakeLast(40))); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.UI.cs:393", ignored); }
            try { Clipboard.SetText(sb.ToString()); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.UI.cs:394", ignored); }
            MessageBox.Show(this, "A short report (versions and recent errors, nothing personal) is on the clipboard. Paste it wherever you're asking for help.", "PC Monitor");
            Open(AppSettings.Dir);
        });
    }
}

