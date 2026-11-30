using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace PCMonitor;

/// <summary>Everything the overlay can show, computed by the main window once a second.</summary>
public sealed class OverlayData
{
    public float? CpuTemp, CpuLoad, GpuTemp, GpuLoad, GpuHotspot, CpuClock, GpuClock, VramGb, VramPct, RamPct, CpuW, GpuW, Ping, Loss, NetDown, NetUp;
    public float? Fps, Low, DisplayedFps, LatencyMs, Jitter;
    public List<float>? FrameTimes;
    public int Stutters;
    public string Limit = "";
    public string? FpsNote;
    public double? SessionMinutes;
    public float CpuWarn = 85, CpuHot = 95, GpuWarn = 75, GpuHot = 85;
}

public static class OverlayLogic
{
    public static readonly (string key, string label)[] Catalog =
    {
        ("fps", "FPS and 1% low"), ("frametime", "Frame-time graph"), ("stutter", "Stutter count"),
        ("cpu", "CPU temperature and load"), ("gpu", "GPU temperature and load"), ("limit", "GPU-bound or not"),
        ("gpuclock", "GPU core clock"), ("cpuclock", "CPU clock"), ("hotspot", "GPU hot spot"),
        ("vram", "VRAM used"), ("ram", "RAM used"), ("power", "CPU and GPU power"),
        ("ping", "Ping"), ("net", "Network speed"), ("clock", "Time of day"), ("session", "Session timer"),
        ("latency", "Click-to-photon latency"),
    };

    public enum Level { Normal, Warn, Bad }

    /// <summary>FPS colour: orange below the target, red below 75% of it.</summary>
    public static Level FpsLevel(float? fps, int target) =>
        target <= 0 || fps is not float f ? Level.Normal : f < target * 0.75f ? Level.Bad : f < target ? Level.Warn : Level.Normal;

    public static Level TempLevel(float? t, float warn, float hot) => t >= hot ? Level.Bad : t >= warn ? Level.Warn : Level.Normal;

    /// <summary>Auto-hide: only show the overlay while something needs attention.</summary>
    public static bool ShouldShow(OverlayData d, OverlayLayout l)
    {
        if (!l.AutoHide) return true;
        return TempLevel(d.CpuTemp, d.CpuWarn, d.CpuHot) != Level.Normal
            || TempLevel(d.GpuTemp, d.GpuWarn, d.GpuHot) != Level.Normal
            || FpsLevel(d.Fps, l.FpsTarget) != Level.Normal
            || d.Ping >= 80 || d.Loss >= 2
            || d.Stutters >= 5
            || d.VramPct >= 95;
    }

    /// <summary>"GPU-bound" when the GPU is maxed; otherwise the limit is the CPU, an FPS cap or V-Sync.</summary>
    public static string LimitText(float? gpuLoad, bool hasFps) =>
        gpuLoad is not float g ? "" : g >= 95 ? "GPU-bound" : hasFps && g < 80 ? "CPU, FPS cap or V-Sync" : "";
}

/// <summary>The in-game overlay: click-through, top-most, built from an OverlayLayout.</summary>
public sealed class OverlayWindow : Window
{
    OverlayLayout _layout;
    readonly Border _root;
    readonly Panel _panel;
    readonly Dictionary<string, TextBlock> _vals = new();
    Polyline? _ft;
    Canvas? _ftHost;
    Line? _ftGuide;
    TextBlock? _ftLabel;
    bool _editing;
    public event Action<OverlayLayout>? Moved;

    static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    static Brush Fixed(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    // The overlay sits over games, so it keeps its own dark palette whatever the app theme is.
    static readonly Brush Fg = Fixed("#E8EAF0"), Sub = Fixed("#8C92A3"), WarnB = Fixed("#FFB547"), BadB = Fixed("#FF5C5C"),
        CpuC = Fixed("#7C8CFF"), MemC = Fixed("#C77DFF"), EditC = Fixed("#4C8DFF"), Edge = Fixed("#22FFFFFF"), GpuC = Fixed("#38D39F"), NetC = Fixed("#4CC2FF"), PingC = Fixed("#FF9F5A"), FpsC = Fixed("#FFD166");

    public OverlayWindow(OverlayLayout layout)
    {
        _layout = layout;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; ShowActivated = false; Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Title = "PC Monitor overlay";
        _panel = new StackPanel();
        _root = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6), Child = _panel };
        Content = _root;
        Build();
        SourceInitialized += (_, _) => SetClickThrough(true);
        Loaded += (_, _) => Place();
        SizeChanged += (_, _) => { if (!_editing) Place(); };
        MouseLeftButtonDown += (_, e) => { if (_editing && e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (Exception ignored) { SensorService.LogIgnored("Overlay.cs:95", ignored); } SaveFree(); } };
    }

    public OverlayLayout Layout => _layout;

    public void SetLayout(OverlayLayout l) { _layout = l; Build(); Place(); }

    void Build()
    {
        _vals.Clear();
        _panel.Children.Clear();
        bool line = _layout.Style == "line", fpsOnly = _layout.Style == "fps";
        if (_panel is StackPanel sp) sp.Orientation = line ? Orientation.Horizontal : Orientation.Vertical;
        _root.Background = new SolidColorBrush(Color.FromArgb((byte)(255 * Math.Clamp(_layout.Opacity, 0, 1)), 0x0A, 0x0D, 0x12));
        _root.LayoutTransform = new ScaleTransform(_layout.Scale, _layout.Scale);
        _root.BorderBrush = _editing ? EditC : Edge;
        _root.BorderThickness = new Thickness(_editing ? 2 : 1);
        var items = fpsOnly ? new List<string> { "fps" } : _layout.Items;
        foreach (var key in items)
        {
            if (key == "frametime")
            {
                if (line) continue;
                // Like RivaTuner's graph: each frame is a point, spikes are stutters. The dashed line is a 60 FPS frame (16.7 ms).
                _ft = new Polyline { Stroke = FpsC, StrokeThickness = 1.2 };
                _ftGuide = new Line { Stroke = Sub, StrokeThickness = 0.8, StrokeDashArray = new DoubleCollection { 3, 3 }, X1 = 0, X2 = 170 };
                _ftHost = new Canvas { Height = 30, Width = 170, Margin = new Thickness(0, 2, 0, 0), ClipToBounds = true };
                _ftHost.Children.Add(_ftGuide);
                _ftHost.Children.Add(_ft);
                _ftLabel = new TextBlock { Foreground = Sub, FontSize = 10.5, Margin = new Thickness(0, 0, 0, 2) };
                var ftBox = new StackPanel();
                ftBox.Children.Add(_ftHost); ftBox.Children.Add(_ftLabel);
                _panel.Children.Add(ftBox);
                continue;
            }
            var (label, color) = key switch
            {
                "fps" => ("FPS", FpsC), "stutter" => ("STUT", FpsC), "cpu" => ("CPU", CpuC), "gpu" => ("GPU", GpuC), "limit" => ("", GpuC),
                "vram" => ("VRAM", GpuC), "ram" => ("RAM", MemC), "power" => ("PWR", PingC), "ping" => ("PING", PingC),
                "net" => ("NET", NetC), "gpuclock" => ("GCLK", GpuC), "cpuclock" => ("CCLK", CpuC), "hotspot" => ("HOT", GpuC), "clock" => ("", Sub), "session" => ("", Sub), "latency" => ("LAT", PingC), _ => (key.ToUpperInvariant(), Sub),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = line ? new Thickness(0, 0, 14, 0) : new Thickness(0, 1, 0, 1) };
            if (label.Length > 0 && !fpsOnly)
                row.Children.Add(new TextBlock { Text = label, Foreground = color, FontWeight = FontWeights.SemiBold, FontSize = 12, Width = line ? double.NaN : 42, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            var v = new TextBlock { Text = "--", Foreground = Fg, FontSize = fpsOnly ? 26 : 13, FontWeight = FontWeights.SemiBold, FontFamily = Mono, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(v);
            _vals[key] = v;
            _panel.Children.Add(row);
        }
    }

    static string D(float? t) => Fmt.Deg(t);
    static string P(float? p) => p is float f ? $"{f:0}%" : "--";
    Brush L(OverlayLogic.Level l) => l switch { OverlayLogic.Level.Bad => BadB, OverlayLogic.Level.Warn => WarnB, _ => Fg };

    public void Update(OverlayData d)
    {
        bool show = _editing || OverlayLogic.ShouldShow(d, _layout);
        _root.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        if (!show) return;
        void S(string k, string text, Brush? b = null) { if (_vals.TryGetValue(k, out var tb)) { tb.Text = text; tb.Foreground = b ?? Fg; } }
        if (d.Fps is float f)
            S("fps", _layout.Style == "fps" ? $"{f:0}" : $"{f:0}" + (d.Low is float lo ? $"   1% {lo:0}" : "")
                // Frames the game made but the screen never showed (V-Sync off, over the refresh rate): show what was displayed.
                + (d.DisplayedFps is float df && df < f * 0.9f ? $"   shown {df:0}" : ""), L(OverlayLogic.FpsLevel(f, _layout.FpsTarget)));
        else S("fps", d.FpsNote ?? "--", Sub);
        S("stutter", d.Fps == null ? "--" : $"{d.Stutters}/min", d.Stutters >= 5 ? WarnB : Fg);
        S("cpu", $"{D(d.CpuTemp)}  {P(d.CpuLoad)}", L(OverlayLogic.TempLevel(d.CpuTemp, d.CpuWarn, d.CpuHot)));
        S("gpu", $"{D(d.GpuTemp)}  {P(d.GpuLoad)}", L(OverlayLogic.TempLevel(d.GpuTemp, d.GpuWarn, d.GpuHot)));
        S("limit", d.Limit.Length > 0 ? d.Limit : " ", d.Limit.StartsWith("CPU", StringComparison.Ordinal) ? WarnB : Sub);
        S("vram", d.VramGb is float v ? $"{v:0.0} GB" : "--", d.VramPct >= 95 ? WarnB : Fg);
        S("ram", P(d.RamPct));
        S("power", $"{(d.CpuW is float c ? $"{c:0}" : "--")} / {(d.GpuW is float g ? $"{g:0}" : "--")} W");
        S("ping", d.Ping is float p ? $"{p:0} ms" + (d.Jitter >= 5 ? $" ±{d.Jitter:0}" : "") + (d.Loss >= 1 ? $"  {d.Loss:0}% loss" : "") : "timeout", d.Ping >= 80 || d.Loss >= 2 || d.Jitter >= 20 || d.Ping == null ? WarnB : Fg);
        S("net", $"↓{Fmt.Rate(d.NetDown)} ↑{Fmt.Rate(d.NetUp)}");
        S("gpuclock", d.GpuClock is float gc ? $"{gc:0} MHz" : "--");
        S("cpuclock", d.CpuClock is float cc ? $"{cc / 1000:0.00} GHz" : "--");
        S("hotspot", D(d.GpuHotspot), L(OverlayLogic.TempLevel(d.GpuHotspot, d.GpuWarn + 15, d.GpuHot + 15)));
        S("clock", DateTime.Now.ToString("HH:mm"));
        S("latency", d.LatencyMs is float lat ? $"{lat:0} ms" : "--", d.LatencyMs >= 60 ? WarnB : Fg);
        void RowVisible(string k, bool on) { if (_vals.TryGetValue(k, out var tb) && tb.Parent is UIElement row) row.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }
        RowVisible("limit", d.Limit.Length > 0);
        RowVisible("hotspot", d.GpuHotspot != null); // RTX 50 cards don't report one
        RowVisible("session", d.SessionMinutes != null);
        S("session", d.SessionMinutes is double m ? (m >= 60 ? $"Playing {(int)(m / 60)} h {(int)(m % 60)} min" : $"Playing {(int)m} min") : " ", Sub);
        if (_ftHost != null && _ft != null)
        {
            if (d.FrameTimes is { Count: > 4 } ft)
            {
                _ftHost.Visibility = Visibility.Visible;
                if (_ftLabel != null) _ftLabel.Visibility = Visibility.Visible;
                var pts = new PointCollection();
                double w = _ftHost.Width, h = _ftHost.Height, top = FrameStats.GraphScale(ft);
                for (int i = 0; i < ft.Count; i++) pts.Add(new Point(i * w / (ft.Count - 1), h - Math.Min(1, ft[i] / top) * h));
                _ft.Points = pts;
                if (_ftGuide != null) { _ftGuide.Y1 = _ftGuide.Y2 = h - 16.7 / top * h; }
                if (_ftLabel != null) _ftLabel.Text = $"{ft.Average():0.0} ms avg · worst {ft.Max():0.0} ms · scale {top:0} ms";
            }
            else { _ftHost.Visibility = Visibility.Collapsed; if (_ftLabel != null) _ftLabel.Visibility = Visibility.Collapsed; }
        }
    }

    /// <summary>The chosen monitor's area in WPF units (the primary one if it's unset or unplugged).</summary>
    Rect ScreenRect()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var sc = screens.FirstOrDefault(x => string.Equals(x.DeviceName, _layout.Monitor, StringComparison.OrdinalIgnoreCase)) ?? System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];
        var dpi = VisualTreeHelper.GetDpi(this);
        var b = sc.Bounds;
        return new Rect(b.Left / dpi.DpiScaleX, b.Top / dpi.DpiScaleY, b.Width / dpi.DpiScaleX, b.Height / dpi.DpiScaleY);
    }

    public void Place()
    {
        var r = ScreenRect();
        double sw = r.Width, sh = r.Height, w = ActualWidth, h = ActualHeight, m = 12;
        if (_layout.Free) { Left = r.Left + Math.Clamp(_layout.FreeX * sw, 0, Math.Max(0, sw - w)); Top = r.Top + Math.Clamp(_layout.FreeY * sh, 0, Math.Max(0, sh - h)); return; }
        var (x, y) = _layout.Corner switch
        {
            OverlayCorner.TopRight => (sw - w - m, m),
            OverlayCorner.BottomLeft => (m, sh - h - m),
            OverlayCorner.BottomRight => (sw - w - m, sh - h - m),
            _ => (m, m),
        };
        Left = r.Left + x; Top = r.Top + y;
    }

    /// <summary>Edit mode: the overlay can be dragged anywhere (it stops being click-through until done).</summary>
    public void SetEditing(bool on)
    {
        _editing = on;
        SetClickThrough(!on);
        if (on) { var r = ScreenRect(); _layout.Free = true; _layout.FreeX = (Left - r.Left) / r.Width; _layout.FreeY = (Top - r.Top) / r.Height; }
        Build();
    }

    void SaveFree()
    {
        var r = ScreenRect();
        _layout.Free = true;
        _layout.FreeX = (Left - r.Left) / r.Width;
        _layout.FreeY = (Top - r.Top) / r.Height;
        Moved?.Invoke(_layout);
    }

    const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);

    void SetClickThrough(bool on)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int s = GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
        s = on ? s | WS_EX_TRANSPARENT : s & ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, s);
    }
}
