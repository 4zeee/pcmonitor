using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace PCMonitor;

/// <summary>
/// Two small always-visible views:
/// - Overlay: click-through, top-most, pinned to a screen corner, for games in borderless/windowed mode.
/// - Widget: a compact draggable strip for a second monitor or a corner of the desktop.
/// </summary>
public sealed class MiniWindow : Window
{
    public bool IsOverlay { get; }
    readonly AppSettings _cfg;
    readonly StackPanel _panel;
    readonly TextBlock _cpu, _gpu, _ram, _net, _ping, _fps, _vram;
    public event Action? OpenMainRequested;
    public event Action? CloseRequested;

    static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xF0));
    static readonly Brush Sub = new SolidColorBrush(Color.FromRgb(0x8C, 0x92, 0xA3));

    public MiniWindow(AppSettings cfg, bool overlay)
    {
        _cfg = cfg;
        IsOverlay = overlay;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = !overlay;
        Topmost = overlay || cfg.WidgetTopmost;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Title = overlay ? "PC Monitor overlay" : "PC Monitor widget";

        _panel = new StackPanel { Orientation = overlay ? Orientation.Vertical : Orientation.Horizontal };
        var border = new Border
        {
            Child = _panel,
            CornerRadius = new CornerRadius(overlay ? 6 : 10),
            Padding = overlay ? new Thickness(10, 6, 10, 6) : new Thickness(14, 8, 14, 8),
            Background = new SolidColorBrush(Color.FromArgb((byte)(overlay ? 255 * Math.Clamp(cfg.OverlayOpacity, 0.2, 1) : 0xF2), 0x10, 0x12, 0x18)),
            BorderBrush = overlay ? null : new SolidColorBrush(Color.FromRgb(0x2A, 0x2F, 0x3D)),
            BorderThickness = new Thickness(overlay ? 0 : 1),
        };
        Content = border;

        _cpu = Item("CPU", Color.FromRgb(0x8B, 0x7C, 0xFF));
        _gpu = Item("GPU", Color.FromRgb(0x38, 0xD3, 0x9F));
        _vram = Item("VRAM", Color.FromRgb(0x38, 0xD3, 0x9F));
        _ram = Item("RAM", Color.FromRgb(0x8B, 0x7C, 0xFF));
        _net = Item("NET", Color.FromRgb(0x4C, 0xC2, 0xFF));
        _ping = Item("PING", Color.FromRgb(0xFF, 0x9F, 0x5A));
        _fps = Item("FPS", Color.FromRgb(0xFF, 0xD1, 0x66));
        if (overlay)
        {
            _ft = new System.Windows.Shapes.Polyline { Stroke = new SolidColorBrush(Color.FromRgb(0xFF, 0xD1, 0x66)), StrokeThickness = 1.2 };
            _ftHost = new Canvas { Height = 26, Width = 140, Margin = new Thickness(0, 2, 0, 2), ClipToBounds = true, Visibility = Visibility.Collapsed };
            _ftHost.Children.Add(_ft);
            _panel.Children.Add(_ftHost);
        }
        if (overlay) { Hide(_net); Hide(_ping); if (!cfg.OverlayFps) Hide(_fps); }
        else { Hide(_vram); Hide(_fps); }

        if (!overlay)
        {
            MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (Exception ignored) { SensorService.LogIgnored("MiniWindow.cs:74", ignored); } SavePos(); } };
            var menu = new ContextMenu();
            var top = new MenuItem { Header = "Always on top", IsCheckable = true, IsChecked = cfg.WidgetTopmost };
            top.Click += (_, _) => { cfg.WidgetTopmost = top.IsChecked; Topmost = top.IsChecked; cfg.Save(); };
            var open = new MenuItem { Header = "Open PC Monitor" };
            open.Click += (_, _) => OpenMainRequested?.Invoke();
            var close = new MenuItem { Header = "Close widget" };
            close.Click += (_, _) => CloseRequested?.Invoke();
            menu.Items.Add(top); menu.Items.Add(open); menu.Items.Add(new Separator()); menu.Items.Add(close);
            ContextMenu = menu;
            MouseDoubleClick += (_, _) => OpenMainRequested?.Invoke();
        }

        SourceInitialized += (_, _) => { if (overlay) MakeClickThrough(); };
        Loaded += (_, _) => Place();
        SizeChanged += (_, _) => { if (overlay) Place(); };
    }

    TextBlock Item(string label, Color accent)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = IsOverlay ? new Thickness(0, 1, 0, 1) : new Thickness(0, 0, 16, 0) };
        sp.Children.Add(new TextBlock
        {
            Text = label, Foreground = new SolidColorBrush(accent), FontWeight = FontWeights.SemiBold,
            FontSize = IsOverlay ? 12 : 11, Width = IsOverlay ? 40 : double.NaN, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
        });
        var v = new TextBlock { Text = "--", Foreground = Fg, FontSize = IsOverlay ? 13 : 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(v);
        _panel.Children.Add(sp);
        return v;
    }

    static void Hide(TextBlock tb) { if (tb.Parent is UIElement p) p.Visibility = Visibility.Collapsed; }
    static void Show(TextBlock tb, bool on) { if (tb.Parent is UIElement p) p.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }

    static string T(float? t) => Fmt.Deg(t);
    static string P(float? p) => p is float f ? $"{f:0}%" : "--";

    readonly System.Windows.Shapes.Polyline? _ft;
    readonly Canvas? _ftHost;

    public void Update(Snapshot s, float? ping, (float? fps, float? low, string app)? fps, string? fpsNote, System.Collections.Generic.List<float>? frameTimes = null)
    {
        if (_ftHost != null && _ft != null)
        {
            if (frameTimes is { Count: > 4 })
            {
                // Frame-time graph, last 2 s on a 0-50 ms scale: spikes are stutters.
                _ftHost.Visibility = Visibility.Visible;
                var pts = new PointCollection();
                double w = _ftHost.Width, h = _ftHost.Height;
                for (int i = 0; i < frameTimes.Count; i++)
                    pts.Add(new Point(i * w / (frameTimes.Count - 1), h - Math.Min(1, frameTimes[i] / 50.0) * h));
                _ft.Points = pts;
            }
            else _ftHost.Visibility = Visibility.Collapsed;
        }
        _cpu.Text = $"{T(s.CpuTemp)}  {P(s.CpuLoad)}";
        _gpu.Text = $"{T(s.GpuTemp)}  {P(s.GpuLoad)}";
        _ram.Text = P(s.RamLoad);
        _vram.Text = s.VramUsed is float vu ? $"{vu / 1024:0.0} GB" : "--";
        _net.Text = $"↓{Fmt.Rate(s.NetDown)}  ↑{Fmt.Rate(s.NetUp)}";
        _ping.Text = Fmt.Ms(ping);
        _cpu.Foreground = Heat(s.CpuTemp, 85, _cfg.CpuTemp.Threshold);
        _gpu.Foreground = Heat(s.GpuTemp, _cfg.GpuTemp.Threshold - 10, _cfg.GpuTemp.Threshold);
        if (IsOverlay && _cfg.OverlayFps)
        {
            Show(_fps, true);
            if (fps is { fps: float f } r) _fps.Text = $"{f:0}" + (r.low is float lo ? $"  1% {lo:0}" : "");
            else _fps.Text = fpsNote ?? "--";
            _fps.Foreground = fpsNote != null && fps?.fps == null ? Sub : Fg;
        }
        else if (IsOverlay) Show(_fps, false);
    }

    static Brush Heat(float? t, float warm, float hot) =>
        t >= hot ? new SolidColorBrush(Color.FromRgb(0xFF, 0x5C, 0x5C))
        : t >= warm ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB5, 0x47))
        : Fg;

    public void Place()
    {
        var wa = SystemParameters.WorkArea;
        if (IsOverlay)
        {
            const double m = 12;
            double w = ActualWidth, h = ActualHeight;
            // The overlay sits on the full screen (games cover the taskbar), not the work area.
            double sw = SystemParameters.PrimaryScreenWidth, sh = SystemParameters.PrimaryScreenHeight;
            (Left, Top) = _cfg.OverlayCorner switch
            {
                OverlayCorner.TopRight => (sw - w - m, m),
                OverlayCorner.BottomLeft => (m, sh - h - m),
                OverlayCorner.BottomRight => (sw - w - m, sh - h - m),
                _ => (m, m),
            };
            return;
        }
        double left = _cfg.WidgetLeft, top = _cfg.WidgetTop;
        bool onScreen = !double.IsNaN(left) && !double.IsNaN(top)
            && left > SystemParameters.VirtualScreenLeft - 50 && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50
            && top > SystemParameters.VirtualScreenTop - 10 && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 30;
        if (onScreen) { Left = left; Top = top; }
        else { Left = wa.Right - ActualWidth - 16; Top = wa.Bottom - ActualHeight - 16; }
    }

    void SavePos()
    {
        _cfg.WidgetLeft = Left;
        _cfg.WidgetTop = Top;
        _cfg.Save();
    }

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);

    void MakeClickThrough()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE);
    }
}
