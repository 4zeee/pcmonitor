using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PCMonitor;

public partial class MainWindow
{
    readonly List<WidgetWindow> _widgets = new();

    /// <summary>The header "Widget" button: show or hide all widgets.</summary>
    void SetWidgets(bool on)
    {
        foreach (var w in _widgets) w.Close();
        _widgets.Clear();
        if (on)
        {
            if (_cfg.Widgets.Count == 0) _cfg.Widgets.Add(new WidgetDef { Left = _cfg.WidgetLeft, Top = _cfg.WidgetTop, Topmost = _cfg.WidgetTopmost });
            foreach (var d in _cfg.Widgets) OpenWidget(d);
        }
        WidgetToggle.IsChecked = on;
        if (_trayWidget != null) _trayWidget.Checked = on;
        if (!_testMode) { _cfg.WidgetOn = on; _cfg.Save(); }
    }

    void OpenWidget(WidgetDef d)
    {
        var w = new WidgetWindow(d);
        w.OpenMainRequested += ShowFromTray;
        w.Changed += () => _cfg.Save();
        w.RemoveRequested += () => { _cfg.Widgets.Remove(d); _cfg.Save(); w.Close(); _widgets.Remove(w); if (_widgets.Count == 0) SetWidgets(false); };
        w.Show();
        if (_last != null) w.Update(_last, _pingMs, _fps.Running ? _fps.Read().fps : null, PinnedValues(_last));
        _widgets.Add(w);
    }

    void RebuildWidgets() { if (_widgets.Count > 0) SetWidgets(true); }

    void UpdateWidgets(Snapshot s)
    {
        if (_widgets.Count == 0) return;
        var fps = _fps.Running ? _fps.Read().fps : null;
        var pins = PinnedValues(s);
        foreach (var w in _widgets) w.Update(s, _pingMs, fps, pins);
    }

    void WidgetsCard(Panel host)
    {
        NewCard(host, "DESKTOP WIDGETS", out var b);
        Para(b, "Small always-visible strips for a second screen or a corner of the desktop. Drag to move; right-click for options. \"Above the clock\" docks a thin strip just over the taskbar's clock (Windows 11 doesn't let apps put text inside the taskbar itself).", null, 12, 0);
        var row = new WrapPanel(); b.Children.Add(row);
        Btn(row, _widgets.Count > 0 ? "Hide widgets" : "Show widgets", () => { SetWidgets(_widgets.Count == 0); BuildOverlayPage(); });
        Btn(row, "Add a widget", () => { _cfg.Widgets.Add(new WidgetDef()); _cfg.Save(); SetWidgets(true); BuildOverlayPage(); });
        Btn(row, "Add an above-the-clock strip", () => { _cfg.Widgets.Add(new WidgetDef { Style = "dock", Items = new() { "cpu", "gpu", "fps" } }); _cfg.Save(); SetWidgets(true); BuildOverlayPage(); });
        int n = 0;
        foreach (var d in _cfg.Widgets.ToList())
        {
            n++;
            var box = new Border { Background = Res<Brush>("Raised"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Margin = new Thickness(0, 10, 0, 0) };
            var sp = new StackPanel(); box.Child = sp; b.Children.Add(box);
            sp.Children.Add(new TextBlock { Text = $"Widget {n}", FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Fg") });
            var st = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; sp.Children.Add(st);
            var dd = d;
            Choices(st, new[] { ("Solid", "solid"), ("Glass", "glass"), ("Vertical", "vertical"), ("Above the clock", "dock") }, d.Style, v => { dd.Style = v; _cfg.Save(); RebuildWidgets(); });
            var items = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; sp.Children.Add(items);
            foreach (var (key, label) in WidgetWindow.Catalog)
            {
                var cb = new CheckBox { Content = label, IsChecked = d.Items.Contains(key), Margin = new Thickness(0, 4, 14, 0) };
                var k = key;
                cb.Click += (_, _) => { if (cb.IsChecked == true) { if (!dd.Items.Contains(k)) dd.Items.Add(k); } else dd.Items.Remove(k); _cfg.Save(); RebuildWidgets(); };
                items.Children.Add(cb);
            }
            Btn(sp, "Remove", () => { _cfg.Widgets.Remove(dd); _cfg.Save(); RebuildWidgets(); BuildOverlayPage(); });
        }
    }

    // ------------------------------------------------------------ wallpaper

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfo(uint action, uint param, System.Text.StringBuilder? sb, uint winIni);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfo(uint action, uint param, string path, uint winIni);
    const uint SPI_GETDESKWALLPAPER = 0x73, SPI_SETDESKWALLPAPER = 0x14, SPIF_UPDATE = 0x3;
    static string StatsWallpaper => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "wallpaper-stats.png");

    static string CurrentWallpaper() { var sb = new System.Text.StringBuilder(520); SystemParametersInfo(SPI_GETDESKWALLPAPER, 520, sb, 0); return sb.ToString(); }

    /// <summary>
    /// The "stats on the wallpaper" feature was removed in 3.3. If it was on, put the user's own wallpaper back once
    /// and delete the generated picture.
    /// </summary>
    void RestoreWallpaperOnce()
    {
        if (_testMode || !_cfg.WallpaperOn) return;
        try
        {
            if (CurrentWallpaper().Equals(StatsWallpaper, StringComparison.OrdinalIgnoreCase) && File.Exists(_cfg.WallpaperOriginal))
                SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, _cfg.WallpaperOriginal, SPIF_UPDATE);
            if (File.Exists(StatsWallpaper)) File.Delete(StatsWallpaper);
        }
        catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Widgets.cs:RestoreWallpaper", ignored); }
        _cfg.WallpaperOn = false; _cfg.Save();
    }

}
