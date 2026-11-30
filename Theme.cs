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

    static readonly Dictionary<string, string> Dark = new()
    {
        ["Bg"] = "#0E1014", ["Card"] = "#161920", ["CardBorder"] = "#232733", ["Track"] = "#262A35",
        ["Fg"] = "#E8EAF0", ["Sub"] = "#8C92A3", ["Faint"] = "#5C6273",
        ["CpuAccent"] = "#8B7CFF", ["GpuAccent"] = "#38D39F", ["NetUp"] = "#FF9F5A", ["NetDown"] = "#4CC2FF",
        ["Warn"] = "#FFB547", ["Hot"] = "#FF5C5C", ["Cool"] = "#4CC2FF", ["TempLine"] = "#FF7A7A", ["Fps"] = "#FFD166",
        ["Inset"] = "#11141A", ["Raised"] = "#1B1F28", ["RowHover"] = "#1C2029", ["AccentText"] = "#B9B0FF",
        ["Control"] = "#232733", ["ControlBorder"] = "#30354A", ["ControlHover"] = "#2D3242", ["ControlOn"] = "#3A2F7A",
        ["CheckBorder"] = "#454B60", ["Thumb"] = "#3A3F4F", ["Sidebar"] = "#12141A", ["SidebarBorder"] = "#1F232D",
        ["NavHover"] = "#1A1E27", ["NavOn"] = "#232733", ["SegmentOn"] = "#262A35",
        ["BannerBg"] = "#2A2214", ["BannerBorder"] = "#5A4420", ["BannerFg"] = "#FFD9A0",
        ["OkBg"] = "#172A22", ["OkBorder"] = "#25563F", ["OkFg"] = "#A8F0D0",
        ["ChartGrid"] = "#22FFFFFF", ["ChartCursor"] = "#66FFFFFF", ["TipBg"] = "#EE1C202A", ["OnAccent"] = "#FFFFFF",
    };

    static readonly Dictionary<string, string> Oled = new(Dark)
    {
        ["Bg"] = "#000000", ["Card"] = "#0B0C0F", ["CardBorder"] = "#1A1D24", ["Inset"] = "#050608", ["Raised"] = "#121419",
        ["Sidebar"] = "#000000", ["SidebarBorder"] = "#15171C", ["NavHover"] = "#101216", ["NavOn"] = "#181B22", ["Track"] = "#1E2129",
    };

    static readonly Dictionary<string, string> Light = new()
    {
        ["Bg"] = "#F2F3F6", ["Card"] = "#FFFFFF", ["CardBorder"] = "#E1E4EB", ["Track"] = "#E5E8EE",
        ["Fg"] = "#1A1D24", ["Sub"] = "#5B6273", ["Faint"] = "#9AA0AE",
        ["CpuAccent"] = "#6B5CE7", ["GpuAccent"] = "#10A276", ["NetUp"] = "#DD7426", ["NetDown"] = "#1C8CD2",
        ["Warn"] = "#C27400", ["Hot"] = "#D63A3A", ["Cool"] = "#1C8CD2", ["TempLine"] = "#E05555", ["Fps"] = "#B7791F",
        ["Inset"] = "#EEF0F4", ["Raised"] = "#F6F7FA", ["RowHover"] = "#EEF0F5", ["AccentText"] = "#5546D6",
        ["Control"] = "#EEF0F4", ["ControlBorder"] = "#D3D8E1", ["ControlHover"] = "#E3E7EE", ["ControlOn"] = "#E2DCFF",
        ["CheckBorder"] = "#B7BDCA", ["Thumb"] = "#C4C9D4", ["Sidebar"] = "#EBEDF1", ["SidebarBorder"] = "#DCDFE6",
        ["NavHover"] = "#E0E3E9", ["NavOn"] = "#D8DCE5", ["SegmentOn"] = "#FFFFFF",
        ["BannerBg"] = "#FFF3DC", ["BannerBorder"] = "#EECB85", ["BannerFg"] = "#7A4A00",
        ["OkBg"] = "#E2F5EC", ["OkBorder"] = "#A6DCC3", ["OkFg"] = "#0D6A46",
        ["ChartGrid"] = "#1A000000", ["ChartCursor"] = "#55000000", ["TipBg"] = "#F7FFFFFF", ["OnAccent"] = "#FFFFFF",
    };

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
            if (key == "CpuAccent" && !string.IsNullOrEmpty(accent))
                try { c = (Color)ColorConverter.ConvertFromString(accent); if (map == Light) c = Darken(c, 0.82); } catch (Exception ignored) { SensorService.LogIgnored("Theme.cs:95", ignored); }
            if (Boxes.TryGetValue(key, out var box)) box.Value = c;
        }
        Changed?.Invoke();
    }

    static Color Darken(Color c, double f) => Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    public static Brush B(string key) => Application.Current?.Resources[key] as Brush ?? Brushes.Magenta;
    public static Color C(string key) => (B(key) as SolidColorBrush)?.Color ?? Colors.Magenta;
}
