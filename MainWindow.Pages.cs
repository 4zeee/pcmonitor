using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace PCMonitor;

/// <summary>Sidebar pages built in code: Checkup, Crashes &amp; uptime, Network (and the helpers they share).</summary>
public partial class MainWindow
{
    readonly List<(RadioButton nav, FrameworkElement view, Action? show)> _pages = new();

    /// <summary>Adds a scrolling page for a sidebar item and returns its content panel.</summary>
    StackPanel AddPage(RadioButton nav, Action? show)
    {
        var body = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };
        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body, Visibility = Visibility.Collapsed };
        Grid.SetRow(sv, 3);
        MainArea.Children.Add(sv);
        _pages.Add((nav, sv, show));
        return body;
    }

    /// <summary>
    /// A games-style description pane: settings rows stay one line, and hovering or tabbing to one fills a fixed panel
    /// on the right with what it does. Below ~900 px of width the pane hides and the same text becomes each item's tooltip.
    /// </summary>
    sealed class DescPane
    {
        public readonly Border Box;
        public readonly TextBlock Title, Body;
        public readonly string IntroTitle, Intro;
        public readonly List<(FrameworkElement el, string text)> Items = new();
        public bool Shown = true;
        public DescPane(Border box, TextBlock title, TextBlock body, string introTitle, string intro) { Box = box; Title = title; Body = body; IntroTitle = introTitle; Intro = intro; }
    }
    readonly Dictionary<Panel, DescPane> _panes = new();

    /// <summary>Like <see cref="AddPage"/>, with a description pane beside the scrolling content.</summary>
    StackPanel AddPageWithPane(RadioButton nav, Action? show, string introTitle, string intro)
    {
        var body = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };
        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body };
        var grid = new Grid { Visibility = Visibility.Collapsed };
        var paneCol = new ColumnDefinition { Width = new GridLength(300) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(paneCol);
        grid.Children.Add(sv);
        var title = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Fg"), TextWrapping = TextWrapping.Wrap };
        var text = new TextBlock { FontSize = 13, Foreground = Res<Brush>("Sub"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), LineHeight = 20 };
        var inner = new StackPanel();
        inner.Children.Add(new TextBlock { Text = "ABOUT", Style = Res<Style>("CardTitle"), Margin = new Thickness(0, 0, 0, 8) });
        inner.Children.Add(title);
        inner.Children.Add(text);
        var box = new Border { Style = Res<Style>("CardStyle"), VerticalAlignment = VerticalAlignment.Top, Child = inner, Margin = new Thickness(6, 6, 6, 6) };
        Grid.SetColumn(box, 1);
        grid.Children.Add(box);
        Grid.SetRow(grid, 3);
        MainArea.Children.Add(grid);
        _pages.Add((nav, grid, show));
        var pane = new DescPane(box, title, text, introTitle, intro);
        _panes[body] = pane;
        ShowDesc(pane, introTitle, intro);
        grid.SizeChanged += (_, _) =>
        {
            bool fit = grid.ActualWidth >= 900;
            if (fit == pane.Shown) return;
            pane.Shown = fit;
            paneCol.Width = new GridLength(fit ? 300 : 0);
            box.Visibility = fit ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (el, t) in pane.Items) el.ToolTip = fit ? null : t;
        };
        return body;
    }

    static void ShowDesc(DescPane p, string title, string text) { p.Title.Text = title; p.Body.Text = text; }

    /// <summary>Call at the start of a page rebuild: forget the old elements and show the page's own intro.</summary>
    void ResetDesc(Panel page)
    {
        if (!_panes.TryGetValue(page, out var p)) return;
        p.Items.Clear();
        ShowDesc(p, p.IntroTitle, p.Intro);
    }

    /// <summary>Hovering or focusing <paramref name="el"/> puts its explanation in the page's description pane.</summary>
    T Describe<T>(Panel page, T el, string title, string text) where T : FrameworkElement
    {
        if (!_panes.TryGetValue(page, out var p)) { el.ToolTip = text; return el; }
        p.Items.Add((el, text));
        if (!p.Shown) el.ToolTip = text;
        el.MouseEnter += (_, _) => ShowDesc(p, title, text);
        el.IsKeyboardFocusWithinChanged += (_, e) => { if (e.NewValue is true) ShowDesc(p, title, text); };
        return el;
    }

    StackPanel _checkupPage = null!, _crashPage = null!, _netPage = null!;

    void InitPages()
    {
        _checkupPage = AddPage(TabCheckup, BuildCheckup);
        _crashPage = AddPage(TabCrashes, BuildCrashes);
        _netPage = AddPage(TabNet, BuildNetwork);
        InitTuningPages();
        InitOverlayPage();
        InitAutomation();
        InitReports();

        Choices(UnitChoices, new[] { ("°C", false), ("°F", true) }, _cfg.Fahrenheit, v =>
        {
            _cfg.Fahrenheit = v; Fmt.Fahrenheit = v; _cfg.Save();
            if (_last != null) Apply(_last);
        });
        Fmt.Fahrenheit = _cfg.Fahrenheit;
        var accentHost = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var themeHost = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        DisplaySettings.Children.Add(new TextBlock { Text = "Theme", Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 0) });
        DisplaySettings.Children.Add(themeHost);
        Choices(themeHost, Theme.Names.Select(n => (n, n)), _cfg.Theme, v => { _cfg.Theme = v; _cfg.Save(); ApplyAccent(); });
        var scaleHost = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        DisplaySettings.Children.Add(new TextBlock { Text = "Size", Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 0), ToolTip = "Handy on 4K or DSR desktops" });
        DisplaySettings.Children.Add(scaleHost);
        Choices(scaleHost, new[] { ("100%", 1.0), ("110%", 1.1), ("125%", 1.25), ("150%", 1.5) }, _cfg.UiScale, v => { _cfg.UiScale = v; _cfg.Save(); ApplyScale(); });
        ApplyScale();
        DisplaySettings.Children.Add(new TextBlock { Text = "Accent colour", Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 0) });
        DisplaySettings.Children.Add(accentHost);
        Choices(accentHost, new[] { ("Blue", "#4C8DFF"), ("Teal", "#2EC4B6"), ("Violet", "#8B7CFF"), ("Orange", "#FF8A3D"), ("Pink", "#FF5FA2") }, _cfg.Accent, v => { _cfg.Accent = v; _cfg.Save(); ApplyAccent(); });
        ApplyAccent();
        _dashSettingsHost = new StackPanel();
        DisplaySettings.Children.Add(_dashSettingsHost);
        DashboardSettings(_dashSettingsHost);
        BackupCard(DisplaySettings);
        _ping.Updated += (ms, _) => Dispatcher.InvokeAsync(() => Safe("drops", () => TrackDrops(ms)));
        var netTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        netTimer.Tick += (_, _) => { if (TabNet.IsChecked == true) RefreshWifiCard(); };
        netTimer.Start();
    }

    /// <summary>Re-applies theme + accent: the shared brushes change colour in place, so the whole UI repaints.</summary>
    void ApplyAccent()
    {
        Theme.Apply(_cfg.Theme, _cfg.Accent);
        DarkTitleBar();
        HistoryChartCtl.Refresh();
    }

    void ApplyScale()
    {
        MainArea.LayoutTransform = new ScaleTransform(_cfg.UiScale, _cfg.UiScale);
        NavPanel.LayoutTransform = new ScaleTransform(_cfg.UiScale, _cfg.UiScale);
    }

    // ------------------------------------------------------------ UI helpers

    /// <summary>A card with a title and, when <paramref name="help"/> is given, a "?" next to it that explains the card on hover.</summary>
    Border NewCard(Panel host, string title, out StackPanel body, double width = double.NaN, string? help = null, bool hero = false)
    {
        var c = new Border { Style = Res<Style>(hero ? "HeroCard" : "CardStyle"), Width = width };
        body = new StackPanel();
        if (title.Length > 0) body.Children.Add(TitleRow(title, help));
        c.Child = body;
        host.Children.Add(c);
        return c;
    }

    FrameworkElement TitleRow(string title, string? help)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = title, Style = Res<Style>("CardTitle"), VerticalAlignment = VerticalAlignment.Center });
        if (help != null) row.Children.Add(HelpIcon(help));
        return row;
    }

    /// <summary>A small "?" that shows an explanation on hover or keyboard focus.</summary>
    FrameworkElement HelpIcon(string help)
    {
        var tip = new ToolTip { Content = new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 } };
        var b = new Button { Style = Res<Style>("Ghost"), Margin = new Thickness(4, -4, 0, -4), Padding = new Thickness(0), ToolTip = tip,
            Content = new TextBlock { Text = "\uE9CE", Style = Res<Style>("Icon"), FontSize = 12 } };
        ToolTipService.SetInitialShowDelay(b, 150);
        ToolTipService.SetShowDuration(b, 60000);
        b.Click += (_, _) => tip.IsOpen = !tip.IsOpen;
        System.Windows.Automation.AutomationProperties.SetName(b, "About: " + help);
        return b;
    }

    /// <summary>Status or result text. Help belongs in <see cref="Desc"/>, <see cref="More"/> or a card's "?".</summary>
    TextBlock Para(Panel p, string text, Brush? brush = null, double size = 12.5, double top = 4)
    {
        var t = new TextBlock { Text = text, Foreground = brush ?? Res<Brush>("Sub"), FontSize = Math.Max(12, size), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        p.Children.Add(t);
        return t;
    }

    /// <summary>The one line under a card title saying what the card is for.</summary>
    TextBlock Desc(Panel p, string text)
    {
        var t = new TextBlock { Text = text, Style = Res<Style>("Desc") };
        p.Children.Add(t);
        return t;
    }

    /// <summary>Reference text that most people read once: folded away behind "More".</summary>
    void More(Panel p, params string[] lines)
    {
        var body = new StackPanel { Visibility = Visibility.Collapsed, MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0) };
        foreach (var l in lines) body.Children.Add(new TextBlock { Text = l, Foreground = Res<Brush>("Sub"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        var chevron = new TextBlock { Text = "\uE70D", Style = Res<Style>("Icon"), FontSize = 9, Margin = new Thickness(6, 1, 0, 0) };
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        label.Children.Add(new TextBlock { Text = "More" });
        label.Children.Add(chevron);
        var toggle = new System.Windows.Controls.Primitives.ToggleButton { Style = Res<Style>("Ghost"), Content = label, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-6, 4, 0, 0) };
        toggle.Checked += (_, _) => { body.Visibility = Visibility.Visible; ((TextBlock)label.Children[0]).Text = "Less"; chevron.Text = "\uE70E"; };
        toggle.Unchecked += (_, _) => { body.Visibility = Visibility.Collapsed; ((TextBlock)label.Children[0]).Text = "More"; chevron.Text = "\uE70D"; };
        p.Children.Add(toggle);
        p.Children.Add(body);
    }

    /// <summary>Hardware safety limits: always visible, never folded away, and used for nothing else.</summary>
    void Safety(Panel p, params string[] lines)
    {
        var g = new Grid { Margin = new Thickness(0, 8, 0, 4), MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(new TextBlock { Text = "\uEA18", Style = Res<Style>("Icon"), Foreground = Res<Brush>("GpuAccent"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 8, 0) });
        var sp = new StackPanel();
        foreach (var l in lines) sp.Children.Add(new TextBlock { Text = l, Foreground = Res<Brush>("Fg"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 2) });
        Grid.SetColumn(sp, 1); g.Children.Add(sp);
        p.Children.Add(g);
    }

    /// <summary>Shown in place of a value or control that needs admin rights. Clicking it restarts as admin.</summary>
    FrameworkElement Lock(string text = "Needs admin")
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = "\uE72E", Style = Res<Style>("Icon"), FontSize = 11, Foreground = Warm, Margin = new Thickness(0, 0, 5, 0) });
        sp.Children.Add(new TextBlock { Text = text, Foreground = Warm, FontSize = 12 });
        var b = new Button { Style = Res<Style>("Ghost"), Content = sp, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-6, 2, 0, 0), ToolTip = "Restart as admin" };
        b.Click += (_, _) => OnElevate(this, new RoutedEventArgs());
        return b;
    }

    /// <summary>A short status word in a tinted pill ("On", "Card's own curve", "3 suggestions").</summary>
    Border Chip(string text, Brush fg)
    {
        var c = fg is SolidColorBrush sb ? sb.Color : Colors.Gray;
        var bg = new SolidColorBrush(Color.FromArgb(0x22, c.R, c.G, c.B)); bg.Freeze();
        return new Border { Background = bg, CornerRadius = new CornerRadius(3), Padding = new Thickness(7, 2, 7, 2), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, Foreground = fg, FontSize = 11.5, FontWeight = FontWeights.SemiBold } };
    }

    Button Btn(Panel p, string text, Action click, string? tip = null)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 8, 8, 0), HorizontalAlignment = HorizontalAlignment.Left, ToolTip = tip };
        b.Click += (_, _) => Safe("button " + text, click);
        p.Children.Add(b);
        return b;
    }

    Button Primary(Button b) { b.Style = Res<Style>("Primary"); return b; }

    /// <summary>A big reading with its unit set smaller and dimmer beside it ("21.4 GB"), so the number reads first.</summary>
    void SetValue(TextBlock tb, string number, string unit)
    {
        tb.Inlines.Clear();
        tb.Inlines.Add(new Run(number));
        if (unit.Length > 0) tb.Inlines.Add(new Run(" " + unit) { FontSize = tb.FontSize * 0.58, Foreground = Res<Brush>("Sub") });
    }

    /// <summary>Same, splitting an already formatted value such as "1.9 KB/s" at its last space.</summary>
    void SetValue(TextBlock tb, string formatted)
    {
        int i = formatted.LastIndexOf(' ');
        if (i > 0 && !char.IsDigit(formatted[^1])) SetValue(tb, formatted[..i], formatted[(i + 1)..]);
        else SetValue(tb, formatted, "");
    }

    /// <summary>An icon-only button (edit, delete, reset) with its name as tooltip and for screen readers.</summary>
    Button IconBtn(string glyph, string name, Action click)
    {
        var b = new Button { Style = Res<Style>("Ghost"), Margin = new Thickness(4, 0, 0, 0), ToolTip = name, Content = new TextBlock { Text = glyph, Style = Res<Style>("Icon") } };
        System.Windows.Automation.AutomationProperties.SetName(b, name);
        b.Click += (_, _) => Safe("button " + name, click);
        return b;
    }

    /// <summary>A thin progress bar with a label, for "how far along" values that would otherwise be a sentence.</summary>
    FrameworkElement Meter(double fraction, string label)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 8, 0, 0), MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Left };
        sp.Children.Add(new TextBlock { Text = label, Style = Res<Style>("Small") });
        var track = new Border { Background = Res<Brush>("Track"), Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 4, 0, 0) };
        var fill = new Border { Background = Res<Brush>("Accent"), CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left };
        track.Child = fill;
        track.SizeChanged += (_, _) => fill.Width = track.ActualWidth * Math.Clamp(fraction, 0, 1);
        sp.Children.Add(track);
        return sp;
    }

    static void Open(string target) { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception e) { SensorService.LogError("open " + target, e); } }

    /// <summary>
    /// Starts a game or launcher link without admin rights even when PC Monitor has them: explorer.exe hands it to the desktop's own
    /// (non-admin) Explorer. Games shouldn't run as admin, and some anti-cheats refuse to.
    /// </summary>
    static void OpenAsUser(string target)
    {
        if (!AppPaths.IsElevated) { Open(target); return; }
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + target + "\"") { UseShellExecute = false }); }
        catch (Exception e) { SensorService.LogError("open as user", e); }
    }

    enum Status { Good, Info, Warn, Bad, Unknown }

    Brush StatusBrush(Status s) => s switch
    {
        Status.Good => Res<Brush>("GpuAccent"),
        Status.Warn => Warm,
        Status.Bad => Hot,
        Status.Info => Res<Brush>("NetDown"),
        _ => Res<Brush>("Faint"),
    };

    static string StatusGlyph(Status s) => s switch
    {
        Status.Good => "\uE73E", Status.Warn => "\uE7BA", Status.Bad => "\uEA39", Status.Info => "\uE946", _ => "\uE9CE",
    };

    /// <summary>One line of a checklist: a status icon (shape and colour both carry the meaning), title, one line of detail, buttons.</summary>
    void CheckRow(Panel host, Status st, string title, string detail, params (string label, Action act)[] actions)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, detail.Length > 0 || actions.Length > 0 ? 12 : 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(new TextBlock { Text = StatusGlyph(st), Style = Res<Style>("Icon"), Foreground = StatusBrush(st), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title, Foreground = Res<Brush>("Fg"), FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (detail.Length > 0) { var dt = Para(sp, detail, null, 12.5, 2); dt.MaxWidth = 720; dt.HorizontalAlignment = HorizontalAlignment.Left; }
        if (actions.Length > 0)
        {
            var bp = new WrapPanel();
            foreach (var (label, act) in actions) Btn(bp, label, act);
            sp.Children.Add(bp);
        }
        Grid.SetColumn(sp, 1);
        row.Children.Add(sp);
        host.Children.Add(row);
    }

    // ---------------------------------------------------------------- checkup

    int _checkupTicket;
    public sealed record CheckResult(int Order, int Status, string Title, string Detail, string[] Actions);
    List<(Status st, string title)> _lastChecks = new();

    async void BuildCheckup()
    {
        int ticket = ++_checkupTicket;
        _checkupPage.Children.Clear();
        Para(_checkupPage, "Checking your PC…", null, 13, 0).Margin = new Thickness(8);
        var data = await Task.Run(() =>
        {
            var w = WinChecks.Read();
            var disp = Displays.List();
            var wifi = WifiInfo.Read();
            var vpn = Vpn.Active();
            var ev = EventHistory.Load(7);
            return (w, disp, wifi, vpn, ev);
        });
        if (ticket != _checkupTicket) return;
        _sys ??= await Task.Run(SystemInfo.Load);
        var (wc, displays, wifi, vpns, events) = data;
        var s = _last;

        var rows = new List<(Status st, string title, string detail, (string, Action)[] acts)>();
        void Add(Status st, string title, string detail, params (string, Action)[] acts) => rows.Add((st, title, detail, acts));

        // Memory speed
        if (_sys?.RunningMts is int run)
        {
            if (_sys.ProfileOff == true)
                Add(Status.Warn, $"RAM running at {run} MT/s instead of its rated {_sys.RatedMts}", "EXPO/XMP is off. Turn it on in the BIOS; CPU-heavy games gain the most.", ("How to fix", () => TabSystem.IsChecked = true));
            else Add(Status.Good, $"RAM at {run} MT/s" + (_sys.RatedMts is int r ? $" (rated {r})" : ""), "");
        }

        // An NVIDIA GPU Windows knows about but nothing can read.
        if (s is { GpuNoteTitle.Length: > 0 })
            Add(Status.Warn, s.GpuNoteTitle, s.GpuNoteDetail, ("Device Manager", () => Open("devmgmt.msc")));

        // Displays. Laptops drive their own screen from the built-in graphics by design, so only desktops get the cable check.
        var nvidia = !string.IsNullOrEmpty(s?.GpuName) && s!.GpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
        bool desktop = Battery() == null;
        foreach (var d in displays.Where(d => !d.IsVirtual))
        {
            if (nvidia && desktop && !d.Adapter.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                Add(Status.Bad, $"{d.Name} is plugged into the motherboard, not the graphics card",
                    $"Driven by {d.Adapter}, so games on it run on the built-in graphics. Move the cable to the {s!.GpuName}.");
            if (d.MaxHz > d.Hz + 1)
                Add(Status.Warn, $"{d.Name} is at {d.Hz} Hz but supports {d.MaxHz} Hz", $"At {d.Width}×{d.Height}. Higher is smoother in games and on the desktop.",
                    ($"Switch to {d.MaxHz} Hz", () => TryRefresh(d, d.MaxHz)), ("Display settings", () => Open("ms-settings:display-advanced")));
            else if (d.Hz > 0)
                Add(Status.Good, $"{d.Name}: {d.Width}×{d.Height} at {d.Hz} Hz", "");
        }

        // GPU slot
        if (wc.PcieMaxWidth is int mw && wc.PcieWidth is int cw)
        {
            string gen = wc.PcieMaxGen is int mg ? $"Gen {mg}" : "";
            if (mw < 16)
                Add(Status.Warn, $"Graphics card limited to PCIe x{mw}", "Check it's in the top slot and fully seated. Some boards drop to x8 when certain M.2 slots are in use.");
            else if (cw < mw)
                Add(Status.Warn, $"Graphics card running at x{cw} instead of x{mw}", "Reseat the card and check nothing in the BIOS limits the slot.");
            else
                Add(Status.Good, $"Graphics card on a full x{mw} {gen} slot".Trim(),
                    wc.GpuMaxGen is int gm && wc.PcieMaxGen is int sg && sg < gm ? $"The card supports Gen {gm}; this slot runs Gen {sg}. Costs very little." : "");
        }
        if (wc.Rebar is bool rb)
            Add(rb ? Status.Good : Status.Info, rb ? "Resizable BAR is on" : "Resizable BAR is off",
                rb ? "" : $"Only {wc.Bar1Mb} MB of VRAM is visible to the CPU. Turn on Above 4G Decoding and ReBAR in the BIOS for a few % in many games.");

        // Windows settings
        if (wc.Hags is bool hags)
            Add(hags ? Status.Good : Status.Info, hags ? "Hardware-accelerated GPU scheduling is on" : "Hardware-accelerated GPU scheduling is off",
                hags ? "" : nvidia ? "DLSS Frame Generation needs it on RTX 40/50 cards. Turn it on, then restart." : "Some games and frame generation features need it. Turn it on, then restart.", ("Graphics settings", () => Open("ms-settings:display-advancedgraphics")));
        if (wc.GameMode == false) Add(Status.Info, "Game Mode is off", "Stops Windows Update and background work interrupting games.", ("Turn on", () => Open("ms-settings:gaming-gamemode")));
        if (wc.MemoryIntegrity == true)
            Add(Status.Info, "Memory Integrity (Core Isolation) is on", "Costs a few % FPS in some games. Safer left on.", ("Core isolation", () => Open("windowsdefender://coreisolation")));
        if (wc.SecureBoot == false) Add(Status.Info, "Secure Boot is off", "Needed only for anti-cheats like Valorant and Battlefield 6: BIOS → Boot → Secure Boot.");
        else if (wc.SecureBoot == true) Add(Status.Good, "Secure Boot is on", "");
        if (wc.Tpm == false) Add(Status.Info, "TPM is off", "Needed for Windows 11 upgrades and some anti-cheats. Called fTPM on AMD boards, PTT on Intel.");
        if (wc.ActivePlan.Contains("saver", StringComparison.OrdinalIgnoreCase)) Add(Status.Warn, $"Power plan is \"{wc.ActivePlan}\"", "Holds the CPU back. Pick Balanced or High performance.", ("Change", () => TabSettings.IsChecked = true));

        // Network
        if (wifi is { Connected: true } wf)
        {
            bool slowBand = wf.Band.StartsWith("2.4", StringComparison.Ordinal);
            var st = wf.Signal < 35 ? Status.Warn : slowBand || wf.Signal < 50 ? Status.Info : Status.Good;
            Add(st, $"Wi-Fi: {wf.Band} {(wf.Signal is int sg2 ? $"at {sg2}% signal" : "")}".Trim(),
                (slowBand ? "2.4 GHz is slower and crowded; use the 5 or 6 GHz network. " : "")
                + (wf.Signal < 50 ? "A weak signal causes ping spikes. " : "")
                + "Ethernet is the most stable for games.", ("Network page", () => TabNet.IsChecked = true));
        }
        if (vpns.Count > 0) Add(Status.Info, $"VPN connected ({string.Join(", ", vpns)})", "Adds ping in online games.");

        // Drives
        foreach (var d in s?.Drives ?? new())
        {
            if (d.Used >= _cfg.DriveFullPct.Threshold) Add(Status.Warn, $"{d.Name} is {d.Used:0}% full", (d.FreeGb is float fr ? $"{Fmt.Gb(fr)} free. " : "") + "SSDs slow down when nearly full; keep 15–20% free.", ("Storage settings", () => Open("ms-settings:storagesense")));
            if (d.Life < 50) Add(Status.Bad, $"{d.Name} health is {d.Life:0}%", "Back up anything important on it.");
        }

        // Heat: now, and while gaming this week
        if (s?.CpuTemp >= CpuHot || s?.GpuTemp >= GpuHot)
            Add(Status.Bad, "Running hot right now", $"CPU {Fmt.Temp(s?.CpuTemp)}, GPU {Fmt.Temp(s?.GpuTemp)}. Check the fans spin and the case isn't blocked or dusty.");
        var hotGames = SessionStore.Load().Where(x => x.Start > DateTime.Now.AddDays(-7) && (x.GpuThermalLimitedPct >= 10 || x.CpuThermalLimitedPct >= 25)).ToList();
        if (hotGames.Count > 0)
            Add(Status.Warn, "Held back by heat while gaming", $"{Plural(hotGames.Count, "session")} this week ({string.Join(", ", hotGames.Select(x => x.App).Distinct().Take(3))}): the CPU or GPU throttled to stay cool. Better airflow or a dust clean gets that back.", ("Sessions", () => TabSessions.IsChecked = true));

        // Stability (last 7 days)
        int bsod = events.Count(e => e.Kind == EventKind.BlueScreen), whea = events.Count(e => e.Kind == EventKind.Hardware), pl = events.Count(e => e.Kind == EventKind.PowerLoss), tdr = events.Count(e => e.Kind == EventKind.DriverReset);
        if (bsod + whea + pl + tdr > 0)
            Add(bsod + whea > 0 ? Status.Bad : Status.Warn, "Crashes in the last 7 days",
                string.Join(", ", new[] { bsod > 0 ? Plural(bsod, "blue screen") : "", whea > 0 ? Plural(whea, "hardware error") : "", pl > 0 ? Plural(pl, "sudden shutdown") : "", tdr > 0 ? Plural(tdr, "graphics driver reset") : "" }.Where(x => x.Length > 0)) + ".",
                ("See details", () => TabCrashes.IsChecked = true));
        else Add(Status.Good, "No crashes in the last 7 days", "");

        // Firmware and drivers
        if (_sys?.BiosDate is DateTime bd && (DateTime.Now - bd).TotalDays > 365)
            Add(Status.Info, $"BIOS is {(DateTime.Now - bd).TotalDays / 365:0.#} years old", "Newer BIOS has memory fixes and new microcode. Updating resets BIOS settings, EXPO included.", ("Details", () => TabSystem.IsChecked = true));
        if (_sys?.GpuDriverDate is DateTime dd && (DateTime.Now - dd).TotalDays > 120)
            Add(Status.Info, $"Graphics driver is {(DateTime.Now - dd).TotalDays:0} days old", "New games often need a newer driver.", DriverLink(s?.GpuName));
        if (SysTools.PendingReboot()) Add(Status.Info, "A restart is waiting", "Updates finish installing after a restart.");
        // Security basics (the rest is in Windows Security).
        var sec = await Task.Run(SecurityInfo.Read);
        if (sec.RealTime == false && sec.AvName == "Microsoft Defender")
            Add(Status.Warn, "Antivirus real-time protection is off", "Files aren't scanned as they open. Turn it back on unless another antivirus replaces it.", ("Windows Security", () => Open("windowsdefender:")));
        var fwOff = sec.Firewall.Where(kv => kv.Value == false).Select(kv => kv.Key).ToList();
        if (fwOff.Count > 0)
            Add(Status.Warn, $"Windows Firewall is off ({string.Join(", ", fwOff)})", "Anything on the network can reach services on this PC.", ("Firewall settings", () => Open("windowsdefender://network")));
        if (wc.Uptime.TotalDays > 14) Add(Status.Info, $"Up for {wc.Uptime.TotalDays:0} days", "A restart clears memory leaks and finishes updates.");
        if (s?.SuperIoUnsupported == true) Add(Status.Unknown, "Case and CPU fan speeds can't be read", $"The board's {s.SuperIoName} chip isn't supported by the sensor library yet.");

        _checkupPage.Children.Clear();
        int fix = rows.Count(r => r.st is Status.Warn or Status.Bad), good = rows.Count(r => r.st == Status.Good);
        var head = NewCard(_checkupPage, "", out var hb, hero: true);
        int score = HealthScore(rows.Select(r => (r.st, r.title)));
        int tips = rows.Count(r => r.st is Status.Info or Status.Unknown);
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition()); top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock { Text = fix == 0 ? "Everything looks good" : $"{fix} to fix", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = fix == 0 ? Res<Brush>("GpuAccent") : Warm, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(HelpIcon("The score only counts real problems: crashes, heat, wrong RAM speed or refresh rate, a full or worn drive, a monitor on the wrong port. Suggestions don't lower it."));
        top.Children.Add(titleRow);
        var scoreText = new TextBlock { FontFamily = Res<FontFamily>("Mono"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        scoreText.Inlines.Add(new Run(score.ToString()) { FontSize = 28, Foreground = Res<Brush>("Fg") });
        scoreText.Inlines.Add(new Run(" /100") { FontSize = 13, Foreground = Res<Brush>("Sub") });
        Grid.SetColumn(scoreText, 1); top.Children.Add(scoreText);
        hb.Children.Add(top);
        var chips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var c in new[] { Chip($"{good} passed", Res<Brush>("GpuAccent")), tips > 0 ? Chip(Plural(tips, "suggestion"), Res<Brush>("NetDown")) : null, Chip($"Checked {DateTime.Now:HH:mm}", Res<Brush>("Sub")) })
            if (c != null) { c.Margin = new Thickness(0, 0, 6, 0); chips.Children.Add(c); }
        hb.Children.Add(chips);
        if (!_isAdmin) hb.Children.Add(Lock("TPM and drive health need admin"));
        var hr = new WrapPanel(); hb.Children.Add(hr);
        Btn(hr, "Check again", BuildCheckup);
        void Group(string title, IEnumerable<(Status st, string title, string detail, (string, Action)[] acts)> items, bool compact = false)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            NewCard(_checkupPage, title, out var lb);
            foreach (var r in list) CheckRow(lb, r.st, r.title, compact ? "" : r.detail, compact ? Array.Empty<(string, Action)>() : r.acts);
        }
        Group("TO FIX", rows.Where(r => r.st is Status.Bad or Status.Warn).OrderBy(r => r.st == Status.Bad ? 0 : 1));
        Group("SUGGESTIONS", rows.Where(r => r.st is Status.Info or Status.Unknown).OrderBy(r => r.st == Status.Info ? 0 : 1));
        Group("PASSED", rows.Where(r => r.st == Status.Good), compact: true);
        _lastChecks = rows.Select(r => (r.st, r.title)).ToList();
        UpdateStatusPill();
    }

    static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    static (string, Action) DriverLink(string? gpu)
    {
        gpu ??= "";
        if (gpu.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || gpu.StartsWith("AMD", StringComparison.OrdinalIgnoreCase))
            return ("AMD drivers", () => Open("https://www.amd.com/en/support/download/drivers.html"));
        if (gpu.Contains("Intel", StringComparison.OrdinalIgnoreCase) || gpu.Contains("Arc", StringComparison.OrdinalIgnoreCase))
            return ("Intel drivers", () => Open("https://www.intel.com/content/www/us/en/download-center/home.html"));
        return ("NVIDIA drivers", () => Open("https://www.nvidia.com/en-us/drivers/"));
    }

    /// <summary>Switches refresh rate and reverts after 15 s unless confirmed, like Windows does.</summary>
    void TryRefresh(DisplayInfo d, int hz)
    {
        int old = d.Hz;
        int r = Displays.SetRefresh(d.Device, hz);
        if (r != 0) { MessageBox.Show(this, $"Windows refused the change (code {r}).", "PC Monitor"); return; }
        var dlg = new Window
        {
            Title = "Keep this refresh rate?", Width = 380, Height = 170, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = Res<Brush>("Card"), Foreground = Res<Brush>("Fg"), ResizeMode = ResizeMode.NoResize, Topmost = true, Owner = this,
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        var msg = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        sp.Children.Add(msg);
        var bp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var keep = new Button { Content = "Keep", Margin = new Thickness(0, 0, 8, 0) };
        var back = new Button { Content = "Revert" };
        bp.Children.Add(keep); bp.Children.Add(back);
        sp.Children.Add(bp);
        dlg.Content = sp;
        int left = 15;
        bool kept = false;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Tick() { msg.Text = $"{d.Name} is now at {hz} Hz. Reverting to {old} Hz in {left} s unless you keep it."; }
        Tick();
        t.Tick += (_, _) => { if (--left <= 0) dlg.Close(); else Tick(); };
        keep.Click += (_, _) => { kept = true; dlg.Close(); };
        back.Click += (_, _) => dlg.Close();
        dlg.Closed += (_, _) => { t.Stop(); if (!kept) Displays.SetRefresh(d.Device, old); BuildCheckup(); };
        t.Start();
        dlg.ShowDialog();
    }

    // ---------------------------------------------------------------- crashes

    EventKind? _crashFilter;
    List<PcEvent>? _events;
    DateTime _eventsAt;

    async void BuildCrashes()
    {
        if (_events == null || DateTime.Now - _eventsAt > TimeSpan.FromMinutes(2))
        {
            _crashPage.Children.Clear();
            Para(_crashPage, "Reading the Windows event logs…", null, 13, 0).Margin = new Thickness(8);
            _events = await Task.Run(() => EventHistory.Load(30));
            _eventsAt = DateTime.Now;
        }
        var ev = _events;
        _crashPage.Children.Clear();

        // Summary
        var top = new WrapPanel();
        _crashPage.Children.Add(top);
        NewCard(top, "UPTIME", out var up, 300);
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        up.Children.Add(new TextBlock { Text = uptime.TotalDays >= 1 ? $"{(int)uptime.TotalDays} d {uptime.Hours} h" : $"{uptime.Hours} h {uptime.Minutes} min", Style = Res<Style>("Big") });
        Para(up, $"Started {DateTime.Now - uptime:ddd d MMM, HH:mm}");
        var lastWake = ev.FirstOrDefault(e => e.Kind == EventKind.Wake && e.Time > DateTime.Now - uptime);
        if (lastWake != null) Para(up, $"Last woke {lastWake.Time:ddd HH:mm}" + (lastWake.Detail.Length > 0 ? $" · {lastWake.Detail.Replace("Woken by: ", "by ")}" : ""));

        NewCard(top, "LAST 30 DAYS", out var sum, 520);
        var counts = new WrapPanel();
        void Count(string label, EventKind k, Brush b)
        {
            int n = ev.Count(e => e.Kind == k);
            var sp = new StackPanel { Margin = new Thickness(0, 0, 22, 4) };
            sp.Children.Add(new TextBlock { Text = n.ToString(CultureInfo.CurrentCulture), FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = n > 0 ? b : Res<Brush>("Fg") });
            sp.Children.Add(new TextBlock { Text = label, Style = Res<Style>("Small"), FontSize = 11 });
            counts.Children.Add(sp);
        }
        Count("blue screens", EventKind.BlueScreen, Hot);
        Count("hardware errors", EventKind.Hardware, Hot);
        Count("sudden shutdowns", EventKind.PowerLoss, Warm);
        Count("driver resets", EventKind.DriverReset, Warm);
        Count("app crashes", EventKind.AppCrash, Res<Brush>("Fg"));
        sum.Children.Add(counts);
        int serious = ev.Count(e => e.Kind is EventKind.BlueScreen or EventKind.Hardware);
        Para(sum, serious == 0 ? "No blue screens or hardware errors. Stable." :
            "If these started after turning on EXPO or an overclock, that setting is the likely cause: try the next lower memory speed or a looser profile.");

        // Filter chips
        var filters = new WrapPanel { Margin = new Thickness(6, 4, 6, 4) };
        _crashPage.Children.Add(filters);
        Choices(filters, new (string, EventKind?)[]
        {
            ("Everything", null), ("Blue screens", EventKind.BlueScreen), ("Hardware", EventKind.Hardware), ("Shutdowns", EventKind.PowerLoss),
            ("Driver resets", EventKind.DriverReset), ("App crashes", EventKind.AppCrash), ("Sleep / wake", EventKind.Wake), ("Restarts", EventKind.Shutdown), ("Updates", EventKind.Update),
        }, _crashFilter, v => { _crashFilter = v; BuildCrashes(); });

        // Timeline
        var shown = ev.Where(e => _crashFilter switch
        {
            null => e.Kind is not (EventKind.Sleep or EventKind.Wake),
            EventKind.Wake => e.Kind is EventKind.Wake or EventKind.Sleep,
            EventKind.AppCrash => e.Kind is EventKind.AppCrash or EventKind.AppHang,
            var k => e.Kind == k,
        }).Take(300).ToList();
        NewCard(_crashPage, "TIMELINE", out var tl);
        if (shown.Count == 0) Para(tl, "Nothing here in the last 30 days.");
        foreach (var day in shown.GroupBy(e => e.Time.Date))
        {
            tl.Children.Add(new TextBlock { Text = day.Key == DateTime.Today ? "Today" : day.Key == DateTime.Today.AddDays(-1) ? "Yesterday" : day.Key.ToString("dddd d MMMM", CultureInfo.CurrentCulture), Foreground = Res<Brush>("Fg"), FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 10, 0, 4) });
            foreach (var e in day)
            {
                var st = e.Kind switch
                {
                    EventKind.BlueScreen or EventKind.Hardware when !e.Title.StartsWith("Corrected", StringComparison.Ordinal) => Status.Bad,
                    EventKind.PowerLoss or EventKind.DriverReset or EventKind.AppHang or EventKind.AppCrash => Status.Warn,
                    EventKind.Update or EventKind.Shutdown => Status.Info,
                    _ => Status.Unknown,
                };
                CheckRow(tl, st, $"{e.Time:HH:mm}  {e.Title}", e.Detail);
            }
        }

        // Crash dumps
        NewCard(_crashPage, "CRASH DUMPS", out var dmp);
        string mdir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
        try
        {
            var files = Directory.Exists(mdir) ? new DirectoryInfo(mdir).GetFiles("*.dmp").OrderByDescending(f => f.LastWriteTime).ToList() : new();
            if (files.Count == 0) Para(dmp, "No blue-screen dump files.", null, 12.5, 0);
            foreach (var f in files.Take(10)) Stat(dmp, f.LastWriteTime.ToString("ddd d MMM yyyy, HH:mm", CultureInfo.CurrentCulture), 12.5).Text = $"{f.Name} · {Fmt.Bytes(f.Length)}";
        }
        catch { Para(dmp, "Reading the dump folder needs admin rights.", null, 12.5, 0); }
        More(dmp, "To find the driver at fault, open a dump in Microsoft's WinDbg and run !analyze -v. The blue-screen name above usually points the right way.");
        var dr = new WrapPanel(); dmp.Children.Add(dr);
        Btn(dr, "Open dump folder", () => Open(mdir));
        Btn(dr, "Get WinDbg", () => Open("ms-windows-store://pdp/?ProductId=9PGJGD53TN86"));

        Btn(_crashPage, "Read again", () => { _events = null; BuildCrashes(); }).Margin = new Thickness(6, 4, 0, 0);
    }

    // ---------------------------------------------------------------- network

    TextBlock? _wifiText;
    StackPanel? _dropList;
    readonly List<(DateTime start, DateTime? end)> _drops = new();
    int _missed;
    DateTime? _dropStart;
    static string DropsFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "drops.json");

    /// <summary>Three missed pings in a row = the connection dropped; it ends at the next reply.</summary>
    void TrackDrops(float? ms)
    {
        if (_testMode) return;
        if (_drops.Count == 0 && File.Exists(DropsFile))
            try { _drops.AddRange(JsonSerializer.Deserialize<List<DropRec>>(File.ReadAllText(DropsFile))!.Select(d => (d.Start, d.End))); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Pages.cs:468", ignored); }
        if (ms == null) { if (++_missed == 3) _dropStart = DateTime.Now.AddSeconds(-3); return; }
        _missed = 0;
        if (_dropStart is DateTime st)
        {
            _drops.Insert(0, (st, DateTime.Now));
            _dropStart = null;
            if (_drops.Count > 200) _drops.RemoveRange(200, _drops.Count - 200);
            try { AppSettings.WriteAtomic(DropsFile, JsonSerializer.Serialize(_drops.Select(d => new DropRec { Start = d.start, End = d.end }))); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Pages.cs:476", ignored); }
            if (TabNet.IsChecked == true) BuildNetwork();
        }
    }
    sealed class DropRec { public DateTime Start { get; set; } public DateTime? End { get; set; } }

    void BuildNetwork()
    {
        _netPage.Children.Clear();
        var wrap = new WrapPanel();
        _netPage.Children.Add(wrap);

        NewCard(wrap, "CONNECTION", out var cb, 440);
        _wifiText = Para(cb, "Reading…", Res<Brush>("Fg"), 13, 2);
        RefreshWifiCard();


        NewCard(wrap, "CONNECTION DROPS", out var db, 440);
        Desc(db, $"When {_cfg.PingHost} stops answering for 3 s or more.");
        _dropList = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        db.Children.Add(_dropList);
        var recent = _drops.Where(d => d.start > DateTime.Now.AddDays(-7)).ToList();
        if (_dropStart != null) Para(_dropList, $"Down right now (since {_dropStart:HH:mm:ss})", Hot, 13);
        if (recent.Count == 0) Para(_dropList, "No drops in the last 7 days.", Res<Brush>("GpuAccent"), 13);
        foreach (var d in recent.Take(15))
            Stat(_dropList, d.start.ToString("ddd d MMM HH:mm:ss", CultureInfo.CurrentCulture), 12.5).Text = d.end is DateTime e ? $"{(e - d.start).TotalSeconds:0} s" : "ongoing";

        NetworkExtras(wrap);
    }

    async void RefreshWifiCard()
    {
        if (_wifiText == null) return;
        var tb = _wifiText;
        var (w, nic) = await Task.Run(() => (WifiInfo.Read(), _last?.NetName));
        if (w is { Connected: true })
        {
            tb.Inlines.Clear();
            tb.Inlines.Add(new Run($"Wi-Fi: {(_testMode ? "(network name hidden)" : w.Ssid)}\n") { FontWeight = FontWeights.SemiBold, FontSize = 15 });
            tb.Inlines.Add(new Run($"{w.Band} · channel {w.Channel} · {w.Radio}\n") { Foreground = Res<Brush>("Sub") });
            var sigBrush = w.Signal >= 70 ? Res<Brush>("GpuAccent") : w.Signal >= 50 ? Warm : Hot;
            tb.Inlines.Add(new Run($"Signal {w.Signal}%") { Foreground = sigBrush, FontWeight = FontWeights.SemiBold });
            tb.Inlines.Add(new Run($"   ·   link {w.RxMbps:0} Mb/s down, {w.TxMbps:0} Mb/s up\n") { Foreground = Res<Brush>("Sub") });
            tb.Inlines.Add(new Run(w.Band.StartsWith("2.4", StringComparison.Ordinal) ? "On 2.4 GHz: switch to your router's 5 GHz network for lower, steadier ping." :
                w.Signal < 50 ? "Weak signal: expect ping spikes. Ethernet is best for games." : "Good. Ethernet is still the steadiest for online games.") { Foreground = Res<Brush>("Sub"), FontSize = 12 });
        }
        else tb.Text = nic != null ? $"Wired / other: {nic}" : "Not connected to Wi-Fi.";
    }


    // ------------------------------------------------------------ spec sheet

    string SpecSheet()
    {
        var s = _last; var si = _sys;
        var sb = new StringBuilder();
        void L(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) sb.AppendLine($"**{k}:** {v}"); }
        L("CPU", s?.CpuName);
        L("GPU", s?.GpuName + (si?.GpuDriver is { Length: > 0 } d ? $" (driver {d})" : ""));
        if (si != null && si.Ram.Count > 0)
            L("RAM", $"{si.Ram.Sum(m => m.Bytes) / 1073741824.0:0} GB ({si.Ram.Count}× {si.Ram[0].Bytes / 1073741824.0:0} GB {si.Ram[0].Part}) running at {si.RunningMts} MT/s" + (si.RatedMts is int r ? $", rated {r}" : ""));
        L("Motherboard", si != null ? $"{si.Board} (BIOS {si.BiosVersion}, {si.BiosDate:yyyy-MM-dd})" : s?.BoardName);
        foreach (var dr in s?.Drives ?? new()) L("Drive", dr.Name + (dr.TotalGb is float t ? $" ({Fmt.Gb(t)})" : ""));
        try { foreach (var dp in Displays.List().Where(x => !x.IsVirtual)) L("Display", $"{dp.Name} {dp.Width}×{dp.Height} @ {dp.Hz} Hz on {dp.Adapter}"); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Pages.cs:612", ignored); }
        L("OS", si?.Windows);
        return sb.ToString();
    }
}
