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

/// <summary>A desktop widget built from a WidgetDef (several can be open at once).</summary>
public sealed class WidgetWindow : Window
{
    public WidgetDef Def { get; }
    readonly StackPanel _panel;
    readonly Border _root;
    readonly Dictionary<string, TextBlock> _vals = new();
    public event Action? OpenMainRequested, Changed, RemoveRequested;

    public static readonly (string key, string label)[] Catalog =
    {
        ("cpu", "CPU"), ("gpu", "GPU"), ("ram", "RAM"), ("vram", "VRAM"), ("net", "Network"), ("ping", "Ping"), ("fps", "FPS"), ("power", "Power"), ("clock", "Time"), ("pins", "Pinned sensors"),
    };

    public WidgetWindow(WidgetDef def)
    {
        Def = def;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; ShowActivated = false;
        Topmost = def.Topmost || def.Style == "dock";
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Title = "PC Monitor widget";
        _panel = new StackPanel { Orientation = def.Style == "vertical" ? Orientation.Vertical : Orientation.Horizontal };
        bool dock = def.Style == "dock";
        _root = new Border
        {
            Child = _panel, CornerRadius = new CornerRadius(dock ? 6 : 10),
            Padding = dock ? new Thickness(8, 3, 8, 3) : new Thickness(14, 8, 14, 8),
            Background = def.Style is "glass" or "dock" ? new SolidColorBrush(Color.FromArgb(0x99, 0x10, 0x12, 0x18)) : Theme.B("Card"),
            BorderBrush = def.Style == "solid" || def.Style == "vertical" ? Theme.B("CardBorder") : null,
            BorderThickness = new Thickness(def.Style is "solid" or "vertical" ? 1 : 0),
        };
        Content = _root;
        foreach (var k in def.Items) Item(k);
        if (!dock) MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Widgets.cs:51", ignored); } Def.Left = Left; Def.Top = Top; Changed?.Invoke(); } };
        var menu = new ContextMenu();
        var top = new MenuItem { Header = "Always on top", IsCheckable = true, IsChecked = def.Topmost };
        top.Click += (_, _) => { Def.Topmost = top.IsChecked; Topmost = top.IsChecked; Changed?.Invoke(); };
        var open = new MenuItem { Header = "Open PC Monitor" }; open.Click += (_, _) => OpenMainRequested?.Invoke();
        var rm = new MenuItem { Header = "Remove this widget" }; rm.Click += (_, _) => RemoveRequested?.Invoke();
        menu.Items.Add(top); menu.Items.Add(open); menu.Items.Add(new Separator()); menu.Items.Add(rm);
        ContextMenu = menu;
        MouseDoubleClick += (_, _) => OpenMainRequested?.Invoke();
        Loaded += (_, _) => Place();
        SizeChanged += (_, _) => { if (dock) Place(); };
    }

    void Item(string key)
    {
        bool dock = Def.Style == "dock", vert = Def.Style == "vertical";
        bool dark = Def.Style is "glass" or "dock";
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = vert ? new Thickness(0, 1, 0, 1) : new Thickness(0, 0, dock ? 10 : 16, 0) };
        string label = Catalog.FirstOrDefault(c => c.key == key).label?.ToUpperInvariant() ?? key;
        if (key is "clock" or "pins") label = "";
        if (key == "net") label = "NET";
        if (label.Length > 0)
            sp.Children.Add(new TextBlock { Text = label, Foreground = Theme.B(key is "gpu" or "vram" ? "GpuAccent" : key is "net" ? "NetDown" : key is "ping" or "power" ? "NetUp" : key == "fps" ? "Fps" : key == "ram" ? "Mem" : "CpuAccent"), FontWeight = FontWeights.SemiBold, FontSize = dock ? 10.5 : 11, Width = vert ? 44 : double.NaN, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        var v = new TextBlock { Text = "--", Foreground = dark ? Brushes.WhiteSmoke : Theme.B("Fg"), FontSize = dock ? 11.5 : 12.5, FontWeight = FontWeights.SemiBold, FontFamily = Theme.Mono, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(v);
        _panel.Children.Add(sp);
        _vals[key] = v;
    }

    public void Update(Snapshot s, float? ping, float? fps, List<(string name, string value)> pins)
    {
        void S(string k, string t) { if (_vals.TryGetValue(k, out var tb)) tb.Text = t; }
        S("cpu", $"{Fmt.Deg(s.CpuTemp)}  {Fmt.Pct(s.CpuLoad)}");
        S("gpu", $"{Fmt.Deg(s.GpuTemp)}  {Fmt.Pct(s.GpuLoad)}");
        S("ram", Fmt.Pct(s.RamLoad));
        S("vram", s.VramUsed is float vu ? $"{vu / 1024:0.0} GB" : "--");
        S("net", $"↓{Fmt.Rate(s.NetDown)} ↑{Fmt.Rate(s.NetUp)}");
        S("ping", Fmt.Ms(ping));
        S("fps", fps is float f ? $"{f:0}" : "--");
        S("power", $"{(s.CpuPower is float c ? $"{c:0}" : "--")}/{(s.GpuPower is float g ? $"{g:0}" : "--")} W");
        S("clock", DateTime.Now.ToString("HH:mm"));
        S("pins", pins.Count == 0 ? "(pin sensors in All sensors)" : string.Join(Def.Style == "vertical" ? "\n" : "   ", pins.Select(p => $"{p.name} {p.value}")));
    }

    public void Place()
    {
        var wa = SystemParameters.WorkArea;
        if (Def.Style == "dock") { Left = wa.Right - ActualWidth - 8; Top = wa.Bottom - ActualHeight - 4; return; }
        bool onScreen = !double.IsNaN(Def.Left) && !double.IsNaN(Def.Top)
            && Def.Left > SystemParameters.VirtualScreenLeft - 50 && Def.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50
            && Def.Top > SystemParameters.VirtualScreenTop - 10 && Def.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 30;
        if (onScreen) { Left = Def.Left; Top = Def.Top; }
        else { Left = wa.Right - ActualWidth - 16; Top = wa.Bottom - ActualHeight - 16; }
    }
}
