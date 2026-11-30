using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PCMonitor;

/// <summary>
/// Controls: GPU power limit, fan curve and clock offsets; monitor refresh/brightness; game mode.
/// Everything is off until turned on, and every change has a way back (reset button, and a revert on exit or crash).
/// </summary>
public partial class MainWindow
{
    StackPanel _gpuPage = null!, _gamePage = null!;
    static string FanFlag => System.IO.Path.Combine(AppSettings.Dir, "fan-manual.flag");
    bool _fanManual, _offsetsApplied;
    int _fanSet = -1, _fanTick;
    float _fanSetAtTemp;

    void InitTuningPages()
    {
        _gpuPage = AddPage(TabGpuTune, BuildGpuTuning);
        _gamePage = AddPage(TabGame, BuildGameMode);
        // GPU tuning only works through NVIDIA's NVML; other cards don't get an empty page.
        if (!_testMode && Nvml.PowerRange() == null && Nvml.FanCount() == 0) TabGpuTune.Visibility = Visibility.Collapsed;
        InitMoreTools();

        // Crash safety: whatever happens, hand the fans back to the driver.
        // A background-thread crash can't be stopped, so log it and hand the hardware back before the process goes.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) SensorService.LogError("crash", ex); RevertHardware(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RevertHardware();
        // A UI-thread error (often an async page builder) is logged and the app keeps running: closing PC Monitor mid-game
        // over one broken card helps nobody. Hardware is only reset if the same error keeps coming back.
        Application.Current.DispatcherUnhandledException += (_, e) =>
        {
            SensorService.LogError("ui", e.Exception);
            e.Handled = true;
            if (++_uiErrors >= 20) { RevertHardware(); e.Handled = false; }
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { SensorService.LogError("task", e.Exception); e.SetObserved(); };

        // A previous run that died while controlling the fan left it fixed: reset it now.
        if (File.Exists(FanFlag) && !_cfg.FanCurveOn) { for (int i = 0; i < Math.Max(2, Nvml.FanCount()); i++) Nvml.ResetFan(i); TryDelete(FanFlag); }
        if (!_testMode && _cfg.ApplyTuningAtStart && _isAdmin) ApplySavedTuning();
    }

    static void TryDelete(string f) { try { File.Delete(f); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:46", ignored); } }

    /// <summary>Hands the fan back to the card's own curve (and nothing else).</summary>
    void RevertFan()
    {
        try { if (_fanManual) { for (int i = 0; i < Math.Max(1, Nvml.FanCount()); i++) Nvml.ResetFan(i); _fanManual = false; _fanSet = -1; TryDelete(FanFlag); } } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:51", ignored); }
    }

    bool _powerApplied;
    int _uiErrors;

    /// <summary>Full revert on exit or crash: fan, clock offsets, power limit and game mode.</summary>
    void RevertHardware()
    {
        try
        {
            RevertFan();
            if (_offsetsApplied) { Nvml.SetCoreOffset(0); Nvml.SetMemOffset(0); _offsetsApplied = false; }
            // Same for the power limit: back to the card's default (re-applied at start if the user chose that).
            if (_powerApplied && Nvml.PowerRange() is { } pr) { Nvml.SetPowerLimit(pr.def); _powerApplied = false; }
            GameModeOff();
        }
        catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:63", ignored); }
    }

    void ApplySavedTuning()
    {
        if (_cfg.GpuPowerLimitW > 0 && Nvml.SetPowerLimit(_cfg.GpuPowerLimitW) == 0) _powerApplied = true;
        if (_cfg.CoreOffset != 0 || _cfg.MemOffset != 0)
        {
            if (Nvml.SetCoreOffset(_cfg.CoreOffset) == 0 && Nvml.SetMemOffset(_cfg.MemOffset) == 0) _offsetsApplied = true;
        }
    }

    // --------------------------------------------------------------- fan loop

    internal static int CurveAtForTest(List<int[]> curve, float t) => CurveAt(curve, t);

    static int CurveAt(List<int[]> curve, float t)
    {
        var pts = curve.OrderBy(p => p[0]).ToList();
        if (pts.Count == 0) return 100;
        if (t <= pts[0][0]) return pts[0][1];
        for (int i = 1; i < pts.Count; i++)
            if (t <= pts[i][0])
            {
                float f = (t - pts[i - 1][0]) / Math.Max(1f, pts[i][0] - pts[i - 1][0]);
                return (int)Math.Round(pts[i - 1][1] + f * (pts[i][1] - pts[i - 1][1]));
            }
        return pts[^1][1];
    }

    /// <summary>Called once a second from Apply.</summary>
    void TuneTick(Snapshot s)
    {
        if (_testMode) return;
        if (!_cfg.FanCurveOn)
        {
            if (_fanManual) { for (int i = 0; i < Math.Max(1, Nvml.FanCount()); i++) Nvml.ResetFan(i); _fanManual = false; _fanSet = -1; TryDelete(FanFlag); }
            return;
        }
        if (++_fanTick % 2 != 0) return;
        if (s.GpuTemp is not float t) { RevertFan(); return; } // can't see the temperature: let the driver drive
        var range = Nvml.FanRange() ?? (30, 100);
        int target = t >= 87 ? 100 : Math.Clamp(CurveAt(_cfg.FanCurve, t), range.min, range.max);
        // Hysteresis: speed up straight away, slow down only once it's 3 °C cooler than when it last sped up.
        if (_fanSet >= 0 && target < _fanSet && t > _fanSetAtTemp - 3) return;
        if (target == _fanSet) return;
        int fans = Math.Max(1, Nvml.FanCount());
        int rc = 0;
        for (int i = 0; i < fans; i++) rc |= Nvml.SetFan(i, target);
        if (rc != 0) { _fanStatus = "Couldn't set the fan: " + Nvml.Err(rc); return; }
        if (!_fanManual) { _fanManual = true; try { Directory.CreateDirectory(AppSettings.Dir); File.WriteAllText(FanFlag, DateTime.Now.ToString("o")); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:113", ignored); } }
        _fanSet = target; _fanSetAtTemp = t;
        _fanStatus = $"Fan curve running: {t:0} °C → {target}%";
    }
    string _fanStatus = "";

    // --------------------------------------------------------------- GPU page

    void BuildGpuTuning()
    {
        _gpuPage.Children.Clear();
        if (Nvml.PowerRange() == null && Nvml.FanCount() == 0)
        {
            NewCard(_gpuPage, "", out var nb);
            Para(nb, "No NVIDIA GPU found: GPU tuning works with NVIDIA cards only.", Res<Brush>("Fg"), 14, 0);
            return;
        }
        if (!_isAdmin)
        {
            NewCard(_gpuPage, "", out var ab);
            Para(ab, "Changing GPU settings needs admin rights. You can look, but changes will be refused until PC Monitor runs as admin.", Warm, 13, 0);
            Btn(ab, "Restart as admin", () => OnElevate(this, new RoutedEventArgs()));
        }
        var wrap = new WrapPanel();
        _gpuPage.Children.Add(wrap);

        // Power limit
        if (Nvml.PowerRange() is { } pr)
        {
            NewCard(wrap, "POWER LIMIT", out var pb, 470);
            var big = new TextBlock { Text = $"{pr.cur:0} W", Style = Res<Style>("Big") };
            pb.Children.Add(big);
            Para(pb, $"Default {pr.def:0} W, allowed {pr.min:0} to {pr.max:0} W. Lowering it (for example to 80%) cuts heat and noise for a few % of FPS; raising it only helps if the card is power-limited and stays cool.");
            var slider = new Slider { Minimum = pr.min, Maximum = pr.max, Value = pr.cur, TickFrequency = 5, IsSnapToTickEnabled = true, Margin = new Thickness(0, 10, 0, 0) };
            slider.ValueChanged += (_, _) => big.Text = $"{slider.Value:0} W ({slider.Value / pr.def * 100:0}% of default)";
            pb.Children.Add(slider);
            var row = new WrapPanel();
            pb.Children.Add(row);
            var msg = new TextBlock { Style = Res<Style>("Small"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
            Btn(row, "Apply", () =>
            {
                int rc = Nvml.SetPowerLimit((float)slider.Value);
                msg.Text = rc == 0 ? $"Set to {slider.Value:0} W." : "Refused: " + Nvml.Err(rc);
                if (rc == 0) { _cfg.GpuPowerLimitW = (float)slider.Value; _cfg.Save(); _powerApplied = true; }
            });
            Btn(row, "Reset to default", () =>
            {
                int rc = Nvml.SetPowerLimit(pr.def);
                slider.Value = pr.def;
                msg.Text = rc == 0 ? "Back to default." : "Refused: " + Nvml.Err(rc);
                if (rc == 0) { _cfg.GpuPowerLimitW = 0; _cfg.Save(); _powerApplied = false; }
            });
            foreach (var pct in new[] { 70, 80, 90 })
                Btn(row, $"{pct}%", () => slider.Value = Math.Clamp(Math.Round(pr.def * pct / 100 / 5) * 5, pr.min, pr.max));
            pb.Children.Add(msg);
        }

        // Fan curve
        if (Nvml.FanCount() > 0)
        {
            NewCard(wrap, "GPU FAN CURVE", out var fb, 470);
            var on = new CheckBox { Content = "Use my fan curve (off = the card's own automatic curve)", IsChecked = _cfg.FanCurveOn };
            fb.Children.Add(on);
            var status = Para(fb, _cfg.FanCurveOn ? (_fanStatus.Length > 0 ? _fanStatus : "Starting…") : "Off: the card controls its fan.");
            var canvas = new Canvas { Height = 150, Margin = new Thickness(0, 10, 0, 6), Background = Theme.B("Inset"), ClipToBounds = true };
            fb.Children.Add(canvas);
            var grid = new UniformGrid { Columns = 5, Margin = new Thickness(0, 4, 0, 0) };
            fb.Children.Add(grid);
            var boxes = new List<(TextBox t, TextBox p)>();
            void Draw()
            {
                canvas.Children.Clear();
                double w = canvas.ActualWidth > 0 ? canvas.ActualWidth : 430, h = canvas.Height;
                double X(double t) => (t - 25) / (95 - 25) * w; double Y(double p) => h - p / 100 * h;
                foreach (var gl in new[] { 25, 50, 75 }) canvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = Y(gl), Y2 = Y(gl), Stroke = Res<Brush>("Track"), StrokeThickness = 1 });
                var pl = new Polyline { Stroke = Res<Brush>("GpuAccent"), StrokeThickness = 2 };
                var pts = _cfg.FanCurve.OrderBy(p => p[0]).ToList();
                if (pts.Count > 0) pl.Points.Add(new Point(0, Y(pts[0][1])));
                foreach (var p in pts) pl.Points.Add(new Point(X(p[0]), Y(p[1])));
                if (pts.Count > 0) pl.Points.Add(new Point(w, Y(pts[^1][1])));
                canvas.Children.Add(pl);
                foreach (var p in pts) { var e = new Ellipse { Width = 7, Height = 7, Fill = Res<Brush>("GpuAccent") }; Canvas.SetLeft(e, X(p[0]) - 3.5); Canvas.SetTop(e, Y(p[1]) - 3.5); canvas.Children.Add(e); }
                if (_last?.GpuTemp is float gt)
                {
                    var now = new Line { X1 = X(gt), X2 = X(gt), Y1 = 0, Y2 = h, Stroke = TempBrush(gt, GpuWarm, GpuHot), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 } };
                    canvas.Children.Add(now);
                    var lbl = new TextBlock { Text = $"now {Fmt.Deg(gt)} → {CurveAt(_cfg.FanCurve, gt)}%", Foreground = Res<Brush>("Sub"), FontSize = 11 };
                    Canvas.SetLeft(lbl, Math.Min(X(gt) + 4, w - 110)); Canvas.SetTop(lbl, 4); canvas.Children.Add(lbl);
                }
                var axis = new TextBlock { Text = "25°C → 95°C   ·   0 → 100%", Foreground = Res<Brush>("Faint"), FontSize = 10 };
                Canvas.SetLeft(axis, 4); Canvas.SetTop(axis, h - 16); canvas.Children.Add(axis);
            }
            canvas.SizeChanged += (_, _) => Draw();
            void Fill()
            {
                grid.Children.Clear(); boxes.Clear();
                foreach (var p in _cfg.FanCurve.OrderBy(p => p[0]))
                {
                    var sp = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
                    var t = new TextBox { Text = p[0].ToString(CultureInfo.InvariantCulture) };
                    var pc = new TextBox { Text = p[1].ToString(CultureInfo.InvariantCulture), Margin = new Thickness(0, 4, 0, 0) };
                    sp.Children.Add(new TextBlock { Text = "°C / %", Style = Res<Style>("Small"), FontSize = 10.5 });
                    sp.Children.Add(t); sp.Children.Add(pc);
                    t.LostFocus += (_, _) => Commit(); pc.LostFocus += (_, _) => Commit();
                    grid.Children.Add(sp);
                    boxes.Add((t, pc));
                }
                Draw();
            }
            var range = Nvml.FanRange() ?? (30, 100);
            void Commit()
            {
                var pts = new List<int[]>();
                foreach (var (t, p) in boxes)
                    if (int.TryParse(t.Text, out int tv) && int.TryParse(p.Text, out int pv))
                        pts.Add(new[] { Math.Clamp(tv, 20, 95), Math.Clamp(pv, range.min, 100) });
                if (pts.Count >= 2) { _cfg.FanCurve = pts; _cfg.Save(); _fanSet = -1; }
                Fill();
            }
            Fill();
            var presets = new WrapPanel();
            fb.Children.Add(presets);
            void Preset(string name, int[][] c) => Btn(presets, name, () => { _cfg.FanCurve = c.ToList(); _cfg.Save(); _fanSet = -1; Fill(); });
            Preset("Quiet", new[] { new[] { 50, range.min }, new[] { 60, 40 }, new[] { 70, 55 }, new[] { 78, 75 }, new[] { 85, 100 } });
            Preset("Balanced", new[] { new[] { 40, range.min }, new[] { 55, 40 }, new[] { 65, 55 }, new[] { 75, 75 }, new[] { 83, 100 } });
            Preset("Cool", new[] { new[] { 35, 40 }, new[] { 50, 55 }, new[] { 60, 70 }, new[] { 70, 85 }, new[] { 78, 100 } });
            Para(fb, $"The card allows {range.min}% to {range.max}%. Safety: at 87 °C the fan goes to 100% whatever the curve says, and the card's own curve takes over if PC Monitor closes, crashes, or can't read the temperature. (If Windows force-kills PC Monitor the fan stays at its last speed until PC Monitor starts again or the PC restarts.)", null, 11.5, 8);
            on.Click += (_, _) =>
            {
                _cfg.FanCurveOn = on.IsChecked == true; _cfg.Save(); _fanSet = -1;
                status.Text = _cfg.FanCurveOn ? "Starting…" : "Off: the card controls its fan.";
                if (!_isAdmin && _cfg.FanCurveOn) status.Text = "Needs admin rights to take control of the fan.";
            };
            var t2 = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t2.Tick += (_, _) => { if (TabGpuTune.IsChecked != true) { t2.Stop(); return; } if (_cfg.FanCurveOn && _fanStatus.Length > 0) status.Text = _fanStatus; Draw(); };
            t2.Start();
        }

        // Clock offsets
        if (Nvml.Offsets() is { } of)
        {
            NewCard(wrap, "CLOCK OFFSETS (OVERCLOCK / UNDERCLOCK)", out var ob, 470);
            Para(ob, $"Now: core {of.core:+0;-0;0} MHz, memory {of.mem:+0;-0;0} MHz. Add a little at a time and test in games: too much causes crashes or driver resets (which show in Crashes & uptime), never damage. Offsets reset when PC Monitor closes or the PC restarts.", null, 12.5, 0);
            int cMin = Math.Max(of.coreMin, -300), cMax = Math.Min(of.coreMax, 300), mMin = Math.Max(of.memMin, -1000), mMax = Math.Min(of.memMax, 2000);
            var core = new Slider { Minimum = cMin, Maximum = cMax, Value = of.core, TickFrequency = 15, IsSnapToTickEnabled = true, Margin = new Thickness(0, 10, 0, 0) };
            var mem = new Slider { Minimum = mMin, Maximum = mMax, Value = of.mem, TickFrequency = 50, IsSnapToTickEnabled = true, Margin = new Thickness(0, 6, 0, 0) };
            var cl = new TextBlock { Foreground = Res<Brush>("Fg"), Margin = new Thickness(0, 8, 0, 0) };
            var ml = new TextBlock { Foreground = Res<Brush>("Fg"), Margin = new Thickness(0, 8, 0, 0) };
            void L() { cl.Text = $"Core  {core.Value:+0;-0;0} MHz"; ml.Text = $"Memory  {mem.Value:+0;-0;0} MHz"; }
            core.ValueChanged += (_, _) => L(); mem.ValueChanged += (_, _) => L(); L();
            ob.Children.Add(cl); ob.Children.Add(core); ob.Children.Add(ml); ob.Children.Add(mem);
            var row = new WrapPanel(); ob.Children.Add(row);
            var msg = new TextBlock { Style = Res<Style>("Small"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
            Btn(row, "Apply", () =>
            {
                int a = Nvml.SetCoreOffset((int)core.Value), b = Nvml.SetMemOffset((int)mem.Value);
                msg.Text = a == 0 && b == 0 ? "Applied. Play something demanding for 15+ minutes to check it's stable." : $"Refused: core {Nvml.Err(a)}, memory {Nvml.Err(b)}";
                if (a == 0 && b == 0) { _offsetsApplied = core.Value != 0 || mem.Value != 0; _cfg.CoreOffset = (int)core.Value; _cfg.MemOffset = (int)mem.Value; _cfg.Save(); }
            });
            Btn(row, "Reset to 0", () =>
            {
                core.Value = 0; mem.Value = 0;
                int a = Nvml.SetCoreOffset(0), b = Nvml.SetMemOffset(0);
                msg.Text = a == 0 && b == 0 ? "Back to stock clocks." : $"Refused: {Nvml.Err(a)}";
                _offsetsApplied = false; _cfg.CoreOffset = 0; _cfg.MemOffset = 0; _cfg.Save();
            });
            ob.Children.Add(msg);
            Para(ob, "GeForce cards have no public way to edit the voltage/frequency curve itself (true undervolting); for that use MSI Afterburner. A lower power limit plus a small core offset gets most of the same benefit.", null, 11.5, 8);
        }

        // Undervolt-style preset: GeForce has no public V/F-curve API, so this is the closest safe equivalent.
        if (Nvml.PowerRange() is { } upr && Nvml.Offsets() is { } uof)
        {
            NewCard(wrap, "EFFICIENCY PRESET (UNDERVOLT-STYLE)", out var ub, 470);
            Para(ub, "Most RTX owners undervolt for less heat and noise at nearly the same FPS. Without a curve editor, the closest equivalent is a lower power limit plus a small core offset: the card runs at lower voltage but keeps most of its clock speed.", null, 12.5, 0);
            int target = (int)Math.Clamp(Math.Round(upr.def * 0.8 / 5) * 5, upr.min, upr.max);
            int coreUp = Math.Min(120, uof.coreMax);
            Para(ub, $"Preset: power limit {target} W (80% of {upr.def:0} W) and core +{coreUp} MHz. Nothing changes until you press Apply, and it's undone when PC Monitor closes unless you tick \"apply when PC Monitor starts\".", Res<Brush>("Fg"), 12.5, 6);
            var umsg = new TextBlock { Style = Res<Style>("Small"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
            var urow = new WrapPanel(); ub.Children.Add(urow);
            Btn(urow, "Apply preset", () =>
            {
                int a = Nvml.SetPowerLimit(target), b = Nvml.SetCoreOffset(coreUp);
                if (a == 0) { _cfg.GpuPowerLimitW = target; _powerApplied = true; }
                if (b == 0) { _cfg.CoreOffset = coreUp; _offsetsApplied = true; }
                _cfg.Save();
                umsg.Text = a == 0 && b == 0 ? "Applied. Now check it: play a demanding game for 15 minutes (or use Checkup → Stress test → Record only). If a game crashes or the driver resets, lower the core offset."
                                             : $"Refused: power {Nvml.Err(a)}, core {Nvml.Err(b)}";
            });
            Btn(urow, "Back to stock", () =>
            {
                int a = Nvml.SetPowerLimit(upr.def), b = Nvml.SetCoreOffset(0);
                if (a == 0) { _cfg.GpuPowerLimitW = 0; _powerApplied = false; }
                if (b == 0) { _cfg.CoreOffset = 0; _offsetsApplied = _cfg.MemOffset != 0; }
                _cfg.Save();
                umsg.Text = a == 0 && b == 0 ? "Back to stock." : $"Refused: power {Nvml.Err(a)}, core {Nvml.Err(b)}";
            });
            Btn(urow, "Open stress test", () => TabStress.IsChecked = true);
            ub.Children.Add(umsg);
        }

        if (Nvml.Missing.Count > 0)
            Para(_gpuPage, "Your NVIDIA driver doesn't have: " + string.Join(", ", Nvml.Missing) + ". The settings that need them are hidden or refused; a newer driver usually adds them.", Warm, 12, 8).Margin = new Thickness(8, 8, 8, 0);

        NewCard(_gpuPage, "", out var sb);
        var atStart = new CheckBox { Content = "Apply my power limit and clock offsets when PC Monitor starts", IsChecked = _cfg.ApplyTuningAtStart };
        atStart.Click += (_, _) => { _cfg.ApplyTuningAtStart = atStart.IsChecked == true; _cfg.Save(); };
        sb.Children.Add(atStart);
        Para(sb, "Off by default: if a setting turns out unstable, a restart gets you back to stock.", null, 11.5);
    }

    // ----------------------------------------------------------- displays page

    // ---------------------------------------------------------- game mode page

    bool _gameModeOn, _overlayByGame;
    Guid? _planBefore;
    readonly Dictionary<int, ProcessPriorityClass> _priorBefore = new();

    void GameModeOn(int? gamePid)
    {
        if (_gameModeOn) return;
        _gameModeOn = true;
        try
        {
            if (_cfg.GameAutoPlan && Guid.TryParse(_cfg.GamePlan, out var plan))
            {
                var cur = PowerPlans.List().FirstOrDefault(p => p.Active);
                if (cur != null && cur.Id != plan) { _planBefore = cur.Id; PowerPlans.SetActive(plan); }
            }
            if (_cfg.GameAutoOverlay && _overlay == null) { SetOverlay(true); _overlayByGame = true; }
            void Prio(Process p, ProcessPriorityClass c) { try { if (!_priorBefore.ContainsKey(p.Id)) _priorBefore[p.Id] = p.PriorityClass; p.PriorityClass = c; } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:364", ignored); } }
            if (_cfg.GameHighPriority && gamePid is int gp) { try { using var g = Process.GetProcessById(gp); Prio(g, ProcessPriorityClass.High); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:365", ignored); } }
            foreach (var name in _cfg.GameLowerApps)
                foreach (var p in Process.GetProcessesByName(name)) using (p) Prio(p, ProcessPriorityClass.BelowNormal);
        }
        catch (Exception e) { SensorService.LogError("gamemode on", e); }
    }

    void GameModeOff()
    {
        if (!_gameModeOn) return;
        _gameModeOn = false;
        try
        {
            if (_planBefore is Guid pb) { PowerPlans.SetActive(pb); _planBefore = null; }
            if (_overlayByGame) { _overlayByGame = false; if (_overlay != null) Dispatcher.Invoke(() => SetOverlay(false)); }
            foreach (var (pid, prio) in _priorBefore) { try { using var p = Process.GetProcessById(pid); p.PriorityClass = prio; } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:380", ignored); } }
            _priorBefore.Clear();
        }
        catch (Exception e) { SensorService.LogError("gamemode off", e); }
    }

    void BuildGameMode()
    {
        _gamePage.Children.Clear();
        NewCard(_gamePage, "", out var hb);
        hb.Children.Add(new TextBlock { Text = _gameModeOn ? "Game mode is on" : "Game mode is off", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = _gameModeOn ? Res<Brush>("GpuAccent") : Res<Brush>("Fg") });
        Para(hb, "Game mode starts by itself with a game session (an app in front using the GPU heavily for 30 seconds) and undoes everything when the game closes. Pick what it does below.");
        var hr = new WrapPanel(); hb.Children.Add(hr);
        Btn(hr, _gameModeOn ? "Stop now" : "Start now (no game needed)", () => { if (_gameModeOn) GameModeOff(); else GameModeOn(null); BuildGameMode(); });

        NewCard(_gamePage, "WHILE PLAYING", out var b);
        CheckBox Opt(string text, bool val, Action<bool> set)
        {
            var c = new CheckBox { Content = text, IsChecked = val, Margin = new Thickness(0, 6, 0, 0) };
            c.Click += (_, _) => { set(c.IsChecked == true); _cfg.Save(); };
            b.Children.Add(c);
            return c;
        }
        Opt("Switch the power plan to:", _cfg.GameAutoPlan, v => _cfg.GameAutoPlan = v);
        var planHost = new WrapPanel { Margin = new Thickness(24, 4, 0, 0) };
        b.Children.Add(planHost);
        var plans = PowerPlans.List();
        if (string.IsNullOrEmpty(_cfg.GamePlan)) _cfg.GamePlan = (PowerPlans.Find(plans, "High performance") ?? plans.FirstOrDefault())?.Id.ToString() ?? "";
        Choices(planHost, plans.Select(p => (p.Name, p.Id.ToString())), _cfg.GamePlan, v => { _cfg.GamePlan = v; _cfg.Save(); });
        Opt("Turn on the overlay (and off again afterwards)", _cfg.GameAutoOverlay, v => _cfg.GameAutoOverlay = v);
        Opt("Give the game high CPU priority", _cfg.GameHighPriority, v => _cfg.GameHighPriority = v);
        Para(b, "Lower the priority of these apps so they don't steal CPU time from the game (they keep running):", Res<Brush>("Fg"), 12.5, 12);
        var appsHost = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        b.Children.Add(appsHost);
        foreach (var a in _cfg.GameLowerApps.ToList())
        {
            var chip = new Button { Content = a + "  ✕", Margin = new Thickness(0, 4, 6, 0), ToolTip = "Remove" };
            chip.Click += (_, _) => { _cfg.GameLowerApps.Remove(a); _cfg.Save(); BuildGameMode(); };
            appsHost.Children.Add(chip);
        }
        var addRow = new StackPanel { Orientation = Orientation.Horizontal };
        b.Children.Add(addRow);
        var running = new List<string>();
        try
        {
            running = Process.GetProcesses().Where(p => { try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; } })
                .Select(p => p.ProcessName).Where(n => !_cfg.GameLowerApps.Contains(n, StringComparer.OrdinalIgnoreCase) && n != "PCMonitor" && !ShellApps.Contains(n))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).Take(12).ToList();
        }
        catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Tuning.cs:429", ignored); }
        var pick = PickerBox(addRow, running, "Program name, e.g. chrome");
        var add = new Button { Content = "Add", Margin = new Thickness(0, 8, 0, 0) };
        add.Click += (_, _) =>
        {
            string n = (pick.Text ?? "").Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
            if (n.Length == 0 || _cfg.GameLowerApps.Contains(n, StringComparer.OrdinalIgnoreCase)) return;
            if (ShellApps.Contains(n) && MessageBox.Show(this, $"{n} is part of Windows itself. Lowering it can make alt-tab, the taskbar or typing in game chat laggy. Add it anyway?", "Game mode", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            _cfg.GameLowerApps.Add(n); _cfg.Save(); BuildGameMode();
        };
        addRow.Children.Add(add);
        Para(b, "Good candidates: browsers, launchers (Steam, Epic, EA), cloud sync (MEGAsync, OneDrive), Discord if you're not in a call. Leave Windows' own parts (Explorer, the taskbar, text input) alone: lowering them makes alt-tab and chat laggy.", null, 11.5, 8);
        LatencyCard(_gamePage);
    }

    /// <summary>Windows' own UI processes: lowering their priority makes alt-tab, the taskbar and typing lag.</summary>
    static readonly HashSet<string> ShellApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "TextInputHost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "ApplicationFrameHost",
        "ctfmon", "csrss", "winlogon", "LockApp", "SystemSettings", "Taskmgr", "audiodg",
    };
}
