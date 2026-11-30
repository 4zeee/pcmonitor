using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCMonitor;

/// <summary>Overlay editor page and per-game overlay layouts.</summary>
public partial class MainWindow
{
    StackPanel _overlayPage = null!;
    string _editingLayout = "";        // "" = default layout, otherwise a game's name
    bool _overlayDragging;

    void InitOverlayPage()
    {
        _overlayPage = AddPage(TabOverlay, BuildOverlayPage);
        // One-time move of the v2 overlay settings into the layout.
        if (_cfg.Overlay.Corner == OverlayCorner.TopLeft && _cfg.OverlayCorner != OverlayCorner.TopLeft) _cfg.Overlay.Corner = _cfg.OverlayCorner;
        if (Math.Abs(_cfg.Overlay.Opacity - 0.85) < 0.01 && Math.Abs(_cfg.OverlayOpacity - 0.85) > 0.01) _cfg.Overlay.Opacity = _cfg.OverlayOpacity;
    }

    /// <summary>The layout for the game being played (if it has its own), otherwise the default.</summary>
    OverlayLayout ActiveOverlayLayout()
    {
        if (_overlayDragging) return _overlay?.Layout ?? _cfg.Overlay;
        string? game = _sessions.CurrentApp;
        if (game == null && _cfg.GameOverlays.Count > 0)
        {
            try { using var p = Process.GetProcessById(ForegroundPid()); game = p.ProcessName; } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Overlay.cs:35", ignored); }
        }
        if (game != null)
            foreach (var (k, v) in _cfg.GameOverlays)
                if (string.Equals(k, game, StringComparison.OrdinalIgnoreCase)) return v;
        return _cfg.Overlay;
    }

    OverlayLayout EditingLayout() =>
        _editingLayout.Length > 0 && _cfg.GameOverlays.TryGetValue(_editingLayout, out var l) ? l : _cfg.Overlay;

    OverlayData BuildOverlayData(Snapshot s, (float? fps, float? low, string app)? fps) => new()
    {
        CpuTemp = s.CpuTemp, CpuLoad = s.CpuLoad, GpuTemp = s.GpuTemp, GpuLoad = s.GpuLoad, GpuHotspot = s.GpuHotspot, CpuClock = s.CpuClock, GpuClock = s.GpuClock,
        VramGb = s.VramUsed / 1024, VramPct = s.VramUsed is float u && s.VramTotal is float t && t > 0 ? u / t * 100 : null,
        RamPct = s.RamLoad, CpuW = s.CpuPower, GpuW = s.GpuPower, Ping = _pingMs, Loss = _pingLoss, Jitter = _ping.Jitter, NetDown = s.NetDown, NetUp = s.NetUp,
        Fps = fps?.fps, Low = fps?.low, FrameTimes = _fps.Running ? _fps.RecentFrameTimes(4000) : null, Stutters = _fps.Running ? _fps.StuttersLastMinute() : 0,
        Limit = OverlayLimit(s), FpsNote = FpsNote(),
        DisplayedFps = _fpsDetail?.DisplayedFps, LatencyMs = _fpsDetail?.LatencyMs,
        SessionMinutes = _sessions.Active ? (DateTime.Now - _sessions.CurrentStart!.Value).TotalMinutes : null,
        CpuWarn = CpuWarm, CpuHot = CpuHot, GpuWarn = GpuWarm, GpuHot = GpuHot,
    };

    FpsMonitor.Detail? _fpsDetail;

    /// <summary>The limit line: from PresentMon's GPU busy time when it's available, otherwise guessed from GPU load.</summary>
    string OverlayLimit(Snapshot s) =>
        _fpsDetail is { Bound.Length: > 0 } d ? d.Bound : OverlayLogic.LimitText(s.GpuLoad, _fps.Running);

    OverlayData? _lastOverlayData;
    System.Windows.Threading.DispatcherTimer? _overlayFast;

    /// <summary>
    /// Between the once-a-second sensor updates, refresh the FPS numbers and frame-time graph four times a second,
    /// so the overlay reacts to drops as they happen.
    /// </summary>
    void StartOverlayFastRefresh()
    {
        if (_overlayFast != null) return;
        _overlayFast = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _overlayFast.Tick += (_, _) =>
        {
            if (_overlay == null || _lastOverlayData is not OverlayData d || !_fps.Running) return;
            var r = _fps.Read();
            _fpsDetail = _fps.ReadDetail();
            d.Fps = r.fps; d.Low = r.low1; d.DisplayedFps = _fpsDetail.DisplayedFps; d.LatencyMs = _fpsDetail.LatencyMs;
            d.FrameTimes = _fps.RecentFrameTimes(4000); d.Stutters = _fps.StuttersLastMinute();
            if (_fpsDetail.Bound.Length > 0) d.Limit = _fpsDetail.Bound;
            _overlay.Update(d);
        };
        _overlayFast.Start();
    }

    static int? MaxRefresh()
    {
        try { return Displays.List().Where(d => !d.IsVirtual).Select(d => (int?)d.MaxHz).Max(); } catch { return null; }
    }

    /// <summary>A text box with clickable suggestions under it (instead of a ComboBox, which doesn't follow the theme).</summary>
    TextBox PickerBox(Panel host, IEnumerable<string> suggestions, string hint)
    {
        var box = new TextBox { Width = 240, Margin = new Thickness(0, 8, 8, 0), ToolTip = hint };
        host.Children.Add(box);
        var chips = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var s in suggestions)
        {
            var b = new Button { Content = s, Margin = new Thickness(0, 4, 6, 0) };
            var v = s;
            b.Click += (_, _) => box.Text = v;
            chips.Children.Add(b);
        }
        if (chips.Children.Count > 0 && host.Parent is Panel outer) outer.Children.Insert(outer.Children.IndexOf(host) + 1, chips);
        return box;
    }

    void BuildOverlayPage()
    {
        _overlayPage.Children.Clear();
        var L = EditingLayout();
        // FPS needs admin + PresentMon: say so here, where it's missed, with the button to fix it.
        if (SetupItems().Take(3).Any(i => !i.Ok && i.Name != "PawnIO driver"))
        {
            NewCard(_overlayPage, "FOR FPS IN THE OVERLAY", out var fb);
            SetupChecklist(fb, onlyMissing: true);
        }
        void Changed() { _cfg.Save(); if (_overlay != null && ReferenceEquals(_overlay.Layout, L)) _overlay.SetLayout(L); else RebuildOverlay(); BuildOverlayPage(); }

        // Which layout
        NewCard(_overlayPage, "", out var hb);
        var top = new WrapPanel();
        hb.Children.Add(top);
        var onBtn = new CheckBox { Content = "Overlay on (Ctrl+Alt+O)", IsChecked = _overlay != null, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
        onBtn.Click += (_, _) => SetOverlay(onBtn.IsChecked == true);
        top.Children.Add(onBtn);
        var layoutsHost = new WrapPanel();
        top.Children.Add(layoutsHost);
        Choices(layoutsHost, new[] { ("Default", "") }.Concat(_cfg.GameOverlays.Keys.OrderBy(k => k).Select(k => (k, k))), _editingLayout, v => { _editingLayout = v; BuildOverlayPage(); });
        Para(hb, _editingLayout.Length == 0
            ? "The default layout is used for every game without its own. Give a game its own layout below and it switches automatically while you play it."
            : $"This layout is used while {_editingLayout} is running; other games use the default.", null, 12, 6);
        var addRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        hb.Children.Add(addRow);
        var suggestions = SessionStore.Load().Select(x => x.App).Prepend(_sessions.CurrentApp ?? "").Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(8);
        var pick = PickerBox(addRow, suggestions, "Game's program name, e.g. SlayTheSpire2");
        Btn(addRow, "Add a layout for this game", () =>
        {
            string n = (pick.Text ?? "").Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
            if (n.Length == 0) return;
            if (!_cfg.GameOverlays.Keys.Any(k => k.Equals(n, StringComparison.OrdinalIgnoreCase))) _cfg.GameOverlays[n] = _cfg.Overlay.Clone();
            _editingLayout = _cfg.GameOverlays.Keys.First(k => k.Equals(n, StringComparison.OrdinalIgnoreCase));
            Changed();
        });
        if (_editingLayout.Length > 0) Btn(addRow, $"Delete {_editingLayout}'s layout", () => { _cfg.GameOverlays.Remove(_editingLayout); _editingLayout = ""; Changed(); });

        var wrap = new WrapPanel();
        _overlayPage.Children.Add(wrap);

        // Look
        NewCard(wrap, "STYLE", out var sb, 440);
        var styleHost = new WrapPanel(); sb.Children.Add(styleHost);
        Choices(styleHost, new[] { ("List", "list"), ("One line", "line"), ("FPS only", "fps") }, L.Style, v => { L.Style = v; Changed(); });
        sb.Children.Add(new TextBlock { Text = "Size", Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 4) });
        var scaleHost = new WrapPanel(); sb.Children.Add(scaleHost);
        Choices(scaleHost, new[] { ("Small", 0.85), ("Normal", 1.0), ("Large", 1.25), ("Huge", 1.6) }, new[] { 0.85, 1.0, 1.25, 1.6 }.OrderBy(x => Math.Abs(x - L.Scale)).First(), v => { L.Scale = v; Changed(); });
        sb.Children.Add(new TextBlock { Text = "Background", Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 4) });
        var opHost = new WrapPanel(); sb.Children.Add(opHost);
        Choices(opHost, new[] { ("None", 0.0), ("50%", 0.5), ("85%", 0.85), ("Solid", 1.0) }, new[] { 0.0, 0.5, 0.85, 1.0 }.OrderBy(x => Math.Abs(x - L.Opacity)).First(), v => { L.Opacity = v; Changed(); });
        Para(sb, "On a 4K screen, or a desktop running above the monitor's own resolution (NVIDIA DSR / AMD VSR), everything looks smaller: Large suits that.", null, 11.5, 8);

        // Position
        NewCard(wrap, "POSITION", out var pb, 440);
        var cornerHost = new WrapPanel(); pb.Children.Add(cornerHost);
        Choices(cornerHost, new[] { ("Top left", (OverlayCorner?)OverlayCorner.TopLeft), ("Top right", OverlayCorner.TopRight), ("Bottom left", OverlayCorner.BottomLeft), ("Bottom right", OverlayCorner.BottomRight), ("Custom", null) },
            L.Free ? null : L.Corner, v => { if (v is OverlayCorner c) { L.Corner = c; L.Free = false; } else L.Free = true; Changed(); });
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (screens.Length > 1)
        {
            pb.Children.Add(new TextBlock { Text = "Monitor", Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 4) });
            var monHost = new WrapPanel(); pb.Children.Add(monHost);
            var opts = new List<(string, string)> { ("Main monitor", "") };
            for (int i = 0; i < screens.Length; i++)
                if (!screens[i].Primary) opts.Add(($"Monitor {i + 1} ({screens[i].Bounds.Width}×{screens[i].Bounds.Height})", screens[i].DeviceName));
            Choices(monHost, opts, L.Monitor, v => { L.Monitor = v; Changed(); });
        }
        var dragBtn = Btn(pb, _overlayDragging ? "Done moving" : "Drag it anywhere", () =>
        {
            if (_overlay == null) SetOverlay(true);
            _overlayDragging = !_overlayDragging;
            _overlay!.SetEditing(_overlayDragging);
            if (!_overlayDragging) _cfg.Save();
            BuildOverlayPage();
        });
        Para(pb, _overlayDragging ? "The overlay has a purple outline: drag it with the mouse, then press Done moving." : "Positions are saved as a share of the screen, so they survive resolution changes.", _overlayDragging ? Res<Brush>("CpuAccent") : null, 12, 6);

        // Items
        NewCard(wrap, "WHAT TO SHOW", out var ib, 440);
        if (L.Style == "fps") Para(ib, "FPS only style shows just the frame rate.", null, 12, 0);
        var ordered = L.Items.Concat(OverlayLogic.Catalog.Select(c => c.key).Where(k => !L.Items.Contains(k))).ToList();
        foreach (var key in ordered)
        {
            string label = OverlayLogic.Catalog.FirstOrDefault(c => c.key == key).label ?? key;
            var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var cb = new CheckBox { Content = label, IsChecked = L.Items.Contains(key) };
            var k = key;
            cb.Click += (_, _) => { if (cb.IsChecked == true) { if (!L.Items.Contains(k)) L.Items.Add(k); } else L.Items.Remove(k); Changed(); };
            g.Children.Add(cb);
            if (L.Items.Contains(key))
            {
                var arrows = new StackPanel { Orientation = Orientation.Horizontal };
                var up = new Button { Content = "↑", Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0), ToolTip = "Move up" };
                var dn = new Button { Content = "↓", Padding = new Thickness(0), ToolTip = "Move down" };
                up.Click += (_, _) => { int i = L.Items.IndexOf(k); if (i > 0) { L.Items.RemoveAt(i); L.Items.Insert(i - 1, k); Changed(); } };
                dn.Click += (_, _) => { int i = L.Items.IndexOf(k); if (i >= 0 && i < L.Items.Count - 1) { L.Items.RemoveAt(i); L.Items.Insert(i + 1, k); Changed(); } };
                arrows.Children.Add(up); arrows.Children.Add(dn);
                Grid.SetColumn(arrows, 1); g.Children.Add(arrows);
            }
            ib.Children.Add(g);
        }

        // Smart
        NewCard(wrap, "TARGETS AND AUTO-HIDE", out var tb, 440);
        var tr = new WrapPanel();
        tr.Children.Add(new TextBlock { Text = "FPS target ", Style = Res<Style>("Small"), VerticalAlignment = VerticalAlignment.Center });
        var target = new TextBox { Text = L.FpsTarget > 0 ? L.FpsTarget.ToString(CultureInfo.InvariantCulture) : "", Width = 60 };
        target.LostFocus += (_, _) => { L.FpsTarget = int.TryParse(target.Text, out int v) ? Math.Clamp(v, 0, 1000) : 0; Changed(); };
        tr.Children.Add(target);
        tb.Children.Add(tr);
        Para(tb, "FPS turns orange below the target and red below 75% of it. Leave empty for no colours." + (MaxRefresh() is int hz ? $" Your main monitor does {hz} Hz." : ""), null, 12, 4);
        var ah = new CheckBox { Content = "Auto-hide: only show the overlay when something needs attention", IsChecked = L.AutoHide, Margin = new Thickness(0, 10, 0, 0) };
        ah.Click += (_, _) => { L.AutoHide = ah.IsChecked == true; Changed(); };
        tb.Children.Add(ah);
        Para(tb, "It appears when the CPU or GPU runs hot, FPS drops under the target, ping goes over 80 ms or loses packets, the game stutters 5+ times a minute, or VRAM is nearly full.", null, 11.5, 4);

        WidgetsCard(_overlayPage);
    }
}
