using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCMonitor;

/// <summary>
/// "What's working": the three things most sensors depend on (admin rights, the PawnIO driver, PresentMon), shown as a live
/// checklist on first run, in Settings and wherever a page is empty because one is missing. Also the alert history and the
/// list of keyboard shortcuts.
/// </summary>
public partial class MainWindow
{
    sealed record SetupItem(string Name, bool Ok, string Unlocks, string? FixLabel, Action? Fix);

    (DateTime at, bool pm, bool task)? _setupCache;

    List<SetupItem> SetupItems()
    {
        // StartupTask.Exists starts schtasks and Locate checks signatures: work them out at most every few seconds.
        if (_setupCache is not { } c || DateTime.Now - c.at > TimeSpan.FromSeconds(5))
            _setupCache = c = (DateTime.Now, FpsMonitor.Locate(_cfg.PresentMonPath, _isAdmin) != null, StartupTaskExists());
        bool pm = c.pm, task = c.task;
        return SetupList(pm, task);
    }

    List<SetupItem> SetupList(bool pm, bool task) => new()
    {
        new("Running as admin", _isAdmin,
            "CPU temperature, fans, per-core data, drive health and FPS",
            _isAdmin ? null : AppPaths.IsProtectedInstall ? "Restart as admin" : "Install and start with Windows",
            _isAdmin ? null : AppPaths.IsProtectedInstall ? () => OnElevate(this, new RoutedEventArgs()) : () => { TabSettings.IsChecked = true; StartupToggle.BringIntoView(); }),
        new("PawnIO driver", _hasPawnIO,
            "CPU temperature, clocks and power on modern Windows",
            _hasPawnIO ? null : "Get PawnIO", _hasPawnIO ? null : () => Open("https://pawnio.eu/")),
        new("PresentMon (for FPS)", pm,
            "FPS, 1% and 0.1% lows, frame-time graph, benchmarks",
            pm ? null : "Download PresentMon",
            pm ? null : () => OnDownloadPresentMon(this, new RoutedEventArgs())),
        new("Starts with Windows", task,
            "game sessions recorded without opening PC Monitor first",
            task ? null : "Set it up", task ? null : () => { TabSettings.IsChecked = true; StartupToggle.BringIntoView(); }),
    };

    /// <summary>The checklist itself: a tick or a cross per item, what it unlocks, and one button to fix it.</summary>
    void SetupChecklist(Panel host, bool onlyMissing = false)
    {
        foreach (var it in SetupItems().Where(i => !onlyMissing || !i.Ok))
        {
            var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = it.Ok ? "✓" : "✗", Foreground = it.Ok ? Res<Brush>("GpuAccent") : Warm, FontWeight = FontWeights.Bold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = it.Name, Foreground = Res<Brush>("Fg"), FontWeight = FontWeights.SemiBold, FontSize = 13 });
            sp.Children.Add(new TextBlock { Text = (it.Ok ? "Gives you: " : "Needed for: ") + it.Unlocks, Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(sp, 1); g.Children.Add(sp);
            if (it.FixLabel != null && it.Fix != null)
            {
                var b = new Button { Content = it.FixLabel, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                var fix = it.Fix;
                b.Click += (_, _) => { fix(); RefreshSetupViews(); };
                Grid.SetColumn(b, 2); g.Children.Add(b);
            }
            host.Children.Add(g);
        }
    }

    StackPanel? _setupSettingsHost;

    void SetupCard(Panel host)
    {
        var border = new Border { Style = Res<Style>("CardStyle") };
        var sp = new StackPanel();
        border.Child = sp;
        sp.Children.Add(new TextBlock { Text = "WHAT'S WORKING", Style = Res<Style>("CardTitle") });
        _setupSettingsHost = new StackPanel();
        sp.Children.Add(_setupSettingsHost);
        SetupChecklist(_setupSettingsHost);
        host.Children.Add(border);
    }

    void RefreshSetupViews()
    {
        _setupCache = null;
        if (_setupSettingsHost != null) { _setupSettingsHost.Children.Clear(); SetupChecklist(_setupSettingsHost); }
        if (!_cfg.FirstRunDone) ShowNotices();
    }

    // ----------------------------------------------------------- alert log

    sealed class AlertEntry { public DateTime When { get; set; } public string Title { get; set; } = ""; public string Text { get; set; } = ""; }
    static string AlertFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "alerts.json");
    List<AlertEntry>? _alerts;
    StackPanel? _alertLogHost;

    List<AlertEntry> Alerts()
    {
        if (_alerts != null) return _alerts;
        try { if (File.Exists(AlertFile)) _alerts = JsonSerializer.Deserialize<List<AlertEntry>>(File.ReadAllText(AlertFile)); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Setup.cs:Alerts", ignored); }
        return _alerts ??= new();
    }

    /// <summary>Every warning is kept (last 50), so one that popped up mid-game can be read in full later.</summary>
    void LogAlert(string title, string text)
    {
        if (_testMode) return;
        var all = Alerts();
        all.Insert(0, new AlertEntry { When = DateTime.Now, Title = title, Text = text });
        if (all.Count > 50) all.RemoveRange(50, all.Count - 50);
        try { AppSettings.WriteAtomic(AlertFile, JsonSerializer.Serialize(all)); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Setup.cs:LogAlert", ignored); }
        if (_alertLogHost != null) FillAlertLog();
    }

    void AlertLogCard(Panel host)
    {
        var border = new Border { Style = Res<Style>("CardStyle") };
        var sp = new StackPanel();
        border.Child = sp;
        sp.Children.Add(new TextBlock { Text = "RECENT ALERTS", Style = Res<Style>("CardTitle") });
        _alertLogHost = new StackPanel();
        sp.Children.Add(_alertLogHost);
        FillAlertLog();
        host.Children.Add(border);
    }

    void FillAlertLog()
    {
        if (_alertLogHost == null) return;
        _alertLogHost.Children.Clear();
        var all = Alerts();
        if (all.Count == 0) { Para(_alertLogHost, "No alerts yet. Warnings and notices appear here as well as in Windows notifications.", null, 12, 4); return; }
        foreach (var a in all.Take(12))
        {
            _alertLogHost.Children.Add(new TextBlock { Text = $"{a.When:ddd d MMM HH:mm}  ·  {a.Title}", Foreground = Res<Brush>("Fg"), FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 6, 0, 0) });
            _alertLogHost.Children.Add(new TextBlock { Text = a.Text, Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap });
        }
        if (all.Count > 0) Btn(_alertLogHost, "Clear", () => { all.Clear(); try { File.Delete(AlertFile); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Setup.cs:ClearAlerts", ignored); } FillAlertLog(); }).Margin = new Thickness(0, 8, 0, 0);
    }

    /// <summary>Windows cuts notification text short; cut at a word and point to the full text in Settings.</summary>
    static string ShortForBalloon(string text, int max = 240)
    {
        if (text.Length <= max) return text;
        int cut = text.LastIndexOf(' ', max - 30);
        return text[..(cut > 40 ? cut : max - 30)] + "… (full text: Settings → Recent alerts)";
    }

    // ------------------------------------------------------- shortcuts

    static readonly (string keys, string what)[] Shortcuts =
    {
        ("Ctrl+Alt+O", "Overlay on / off (works in games)"),
        ("Ctrl+Alt+B", "Start / stop a benchmark recording"),
        ("Ctrl+Alt+G", "Game mode on / off"),
        ("Ctrl+Alt+W", "Widgets on / off"),
        ("Ctrl+F", "Search pages, settings and sensors"),
        ("Ctrl+1 … 9", "Jump to a sidebar page"),
        ("Ctrl+Tab", "Next page (Ctrl+Shift+Tab: previous)"),
    };

    void ShortcutsCard(Panel host)
    {
        var border = new Border { Style = Res<Style>("CardStyle") };
        var sp = new StackPanel();
        border.Child = sp;
        sp.Children.Add(new TextBlock { Text = "KEYBOARD SHORTCUTS", Style = Res<Style>("CardTitle") });
        foreach (var (keys, what) in Shortcuts)
        {
            var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = keys, Foreground = Res<Brush>("Fg"), FontWeight = FontWeights.SemiBold, FontSize = 12.5 });
            var t = new TextBlock { Text = what, Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(t, 1); g.Children.Add(t);
            sp.Children.Add(g);
        }
        Para(sp, "The Ctrl+Alt shortcuts work everywhere, even in a full-screen game. If another app already uses one, that shortcut won't work in PC Monitor.", null, 11.5, 6);
        host.Children.Add(border);
    }
}
