using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace PCMonitor;

/// <summary>
/// Every colour in the app is a named brush in Application.Resources. Switching theme changes those
/// brushes' colours in place, so everything bound to them (StaticResource included) repaints at once.
/// New code must use these tokens, never a hex literal.
/// </summary>
public static class Theme
{
    public static readonly string[] Names = { "Dark", "OLED black", "Light" };

    // Dark themes: blue-black with cool greys.
    static readonly Dictionary<string, string> Dark = new()
    {
        ["Bg"] = "#080B10", ["Card"] = "#0D121A", ["CardBorder"] = "#1A2331", ["Track"] = "#1C2738",
        ["Fg"] = "#E6ECF5", ["Sub"] = "#8C9AB1", ["Faint"] = "#6E7C94",
        // Data colours are fixed per metric and match the overlay and widgets; Accent is the user's colour, for the UI only.
        ["Accent"] = "#4C8DFF", ["CpuAccent"] = "#7C8CFF", ["Mem"] = "#C77DFF",
        ["GpuAccent"] = "#38D39F", ["NetUp"] = "#FF9F5A", ["NetDown"] = "#4CC2FF",
        ["Warn"] = "#FFB547", ["Hot"] = "#FF5C5C", ["Cool"] = "#4CC2FF", ["TempLine"] = "#FF7A7A", ["Fps"] = "#FFD166",
        ["Inset"] = "#090D13", ["Raised"] = "#121925", ["RowHover"] = "#131B27", ["AccentText"] = "#B9B0FF",
        ["Control"] = "#111824", ["ControlBorder"] = "#223047", ["ControlHover"] = "#172233", ["ControlOn"] = "#1A2A44",
        ["CheckBorder"] = "#3A4860", ["Thumb"] = "#2A3547", ["Sidebar"] = "#090C12", ["SidebarBorder"] = "#161E2A",
        ["NavHover"] = "#101722", ["NavOn"] = "#131C2A", ["SegmentOn"] = "#18222F",
        ["BannerBg"] = "#241D10", ["BannerBorder"] = "#5A4420", ["BannerFg"] = "#FFD9A0",
        ["OkBg"] = "#0F2420", ["OkBorder"] = "#1F5546", ["OkFg"] = "#A8F0D0",
        ["ChartGrid"] = "#1F8AB4FF", ["ChartCursor"] = "#66FFFFFF", ["TipBg"] = "#EE111824", ["OnAccent"] = "#FFFFFF",
        // Worked out from the accent in Apply.
        ["AccentGlow"] = "#804C8DFF", ["AccentSoft"] = "#224C8DFF", ["GridLine"] = "#0C4C8DFF",
    };

    static readonly Dictionary<string, string> Oled = new(Dark)
    {
        ["Bg"] = "#000000", ["Card"] = "#06080C", ["CardBorder"] = "#141B26", ["Inset"] = "#030406", ["Raised"] = "#0D121A",
        ["Sidebar"] = "#000000", ["SidebarBorder"] = "#10151E", ["NavHover"] = "#0A0F16", ["NavOn"] = "#0F1520", ["Track"] = "#18222F",
    };

    static readonly Dictionary<string, string> Light = new()
    {
        ["Bg"] = "#F2F3F6", ["Card"] = "#FFFFFF", ["CardBorder"] = "#E1E4EB", ["Track"] = "#E5E8EE",
        ["Fg"] = "#1A1D24", ["Sub"] = "#535A6B", ["Faint"] = "#646B7A",
        ["Accent"] = "#2F6FE0", ["CpuAccent"] = "#4F5BD5", ["Mem"] = "#8A3FC7",
        ["GpuAccent"] = "#0B7F5C", ["NetUp"] = "#B85A12", ["NetDown"] = "#0F74B8",
        ["Warn"] = "#9A5B00", ["Hot"] = "#C62828", ["Cool"] = "#0F74B8", ["TempLine"] = "#D04545", ["Fps"] = "#8A6500",
        ["Inset"] = "#EEF0F4", ["Raised"] = "#F6F7FA", ["RowHover"] = "#EEF0F5", ["AccentText"] = "#5546D6",
        ["Control"] = "#EEF0F4", ["ControlBorder"] = "#D3D8E1", ["ControlHover"] = "#E3E7EE", ["ControlOn"] = "#E2DCFF",
        ["CheckBorder"] = "#B7BDCA", ["Thumb"] = "#C4C9D4", ["Sidebar"] = "#EBEDF1", ["SidebarBorder"] = "#DCDFE6",
        ["NavHover"] = "#E0E3E9", ["NavOn"] = "#D8DCE5", ["SegmentOn"] = "#FFFFFF",
        ["BannerBg"] = "#FFF3DC", ["BannerBorder"] = "#EECB85", ["BannerFg"] = "#7A4A00",
        ["OkBg"] = "#E2F5EC", ["OkBorder"] = "#A6DCC3", ["OkFg"] = "#0D6A46",
        ["ChartGrid"] = "#1A000000", ["ChartCursor"] = "#55000000", ["TipBg"] = "#F7FFFFFF", ["OnAccent"] = "#FFFFFF",
        ["AccentGlow"] = "#662F6FE0", ["AccentSoft"] = "#1A2F6FE0", ["GridLine"] = "#0E2F6FE0",
    };

    public static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    public static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public static string Current { get; private set; } = "Dark";
    public static bool IsLight => Current == "Light";
    public static event Action? Changed;

    /// <summary>Holds one token's colour; each theme brush's Color is data-bound to it.</summary>
    sealed class ColorBox : DependencyObject
    {
        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(Color), typeof(ColorBox));
        public Color Value { get => (Color)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    }
    static readonly Dictionary<string, ColorBox> Boxes = new();

    /// <summary>
    /// Adds every token brush to the app's resources before App.xaml loads. Resource dictionaries freeze
    /// plain brushes (so changing their colour later does nothing); a brush whose Color is data-bound
    /// can't be frozen, so changing the bound value recolours everything that uses it.
    /// </summary>
    public static void Install(ResourceDictionary res)
    {
        foreach (var (key, hex) in Dark)
        {
            var box = new ColorBox { Value = (Color)ColorConverter.ConvertFromString(hex) };
            var brush = new SolidColorBrush();
            System.Windows.Data.BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new System.Windows.Data.Binding(nameof(ColorBox.Value)) { Source = box });
            Boxes[key] = box;
            res[key] = brush;
        }

        // Hero cards only: the edge is lit in the accent at the top-left corner, fading into the normal border.
        res["CardEdge"] = Gradient(new Point(0, 0), new Point(1, 1), ("AccentGlow", 0), ("CardBorder", 0.45), ("CardBorder", 1));
        // Selected sidebar entry and tab: a soft accent wash from the left.
        res["NavOnWash"] = Gradient(new Point(0, 0.5), new Point(1, 0.5), ("AccentSoft", 0), ("NavOn", 0.7));
        // Hairline under the page header.
        res["HeaderLine"] = Gradient(new Point(0, 0.5), new Point(1, 0.5), ("AccentGlow", 0), ("CardBorder", 0.4), ("Bg", 1));
        // Faint 24 px grid behind the pages.
        var line = (Brush)res["GridLine"];
        var grid = new GeometryGroup();
        grid.Children.Add(new LineGeometry(new Point(0, 0), new Point(24, 0)));
        grid.Children.Add(new LineGeometry(new Point(0, 0), new Point(0, 24)));
        res["GridBrush"] = new DrawingBrush(new GeometryDrawing(null, new Pen(line, 1), grid))
        {
            TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 24, 24), ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 24, 24), ViewboxUnits = BrushMappingMode.Absolute,
        };
    }

    static LinearGradientBrush Gradient(Point a, Point b, params (string key, double at)[] stops)
    {
        var g = new LinearGradientBrush { StartPoint = a, EndPoint = b };
        foreach (var (key, at) in stops)
        {
            var stop = new GradientStop { Offset = at };
            System.Windows.Data.BindingOperations.SetBinding(stop, GradientStop.ColorProperty, new System.Windows.Data.Binding(nameof(ColorBox.Value)) { Source = Boxes[key] });
            g.GradientStops.Add(stop);
        }
        return g;
    }

    /// <summary>Sets every token's colour for a theme (and the accent).</summary>
    /// <summary>Test hook (--theme): overrides the saved theme for this run.</summary>
    public static string? Forced;

    public static void Apply(string name, string? accent = null)
    {
        if (Forced != null) name = Forced;
        var map = name == "Light" ? Light : name == "OLED black" ? Oled : Dark;
        Current = map == Light ? "Light" : map == Oled ? "OLED black" : "Dark";
        foreach (var (key, hex) in map)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            if (key == "Accent" && !string.IsNullOrEmpty(accent))
                try { c = (Color)ColorConverter.ConvertFromString(accent); if (map == Light) c = Darken(c, 0.82); } catch (Exception ignored) { SensorService.LogIgnored("Theme.cs:95", ignored); }
            if (Boxes.TryGetValue(key, out var box)) box.Value = c;
        }
        var acc = Boxes["Accent"].Value;
        bool light = map == Light;
        Boxes["AccentText"].Value = light ? Darken(acc, 0.8) : Mix(acc, Colors.White, 0.4);
        Boxes["AccentGlow"].Value = Color.FromArgb(light ? (byte)0x77 : (byte)0xBB, acc.R, acc.G, acc.B);
        Boxes["AccentSoft"].Value = Color.FromArgb(light ? (byte)0x1A : (byte)0x26, acc.R, acc.G, acc.B);
        Boxes["GridLine"].Value = Color.FromArgb(light ? (byte)0x0C : (byte)0x12, acc.R, acc.G, acc.B);
        Changed?.Invoke();
    }

    static Color Mix(Color a, Color b, double t) =>
        Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    static Color Darken(Color c, double f) => Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    public static Brush B(string key) => Application.Current?.Resources[key] as Brush ?? Brushes.Magenta;
    public static Color C(string key) => (B(key) as SolidColorBrush)?.Color ?? Colors.Magenta;
}
