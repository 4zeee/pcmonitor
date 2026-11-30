using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace PCMonitor;

/// <summary>Profiles (one button for a whole setup), rules (when X, do Y) and smart temperature alerts.</summary>
public partial class MainWindow
{
    StackPanel _autoPage = null!;
    readonly RuleLogic.Engine _engine = new();
    readonly Dictionary<Rule, string> _ruleRestore = new();       // rule -> profile that was active before it
    readonly Dictionary<Rule, Dictionary<string, int>> _dimRestore = new();
    SmartBaseline _baseline = new();
    readonly Dictionary<string, int> _smartRun = new();
    readonly Dictionary<string, DateTime> _smartLast = new();
    HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    int _autoTick;
    string? _editProfile;

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    static double IdleSeconds()
    {
        var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref li) ? (unchecked((uint)Environment.TickCount - li.dwTime)) / 1000.0 : 0;
    }

    void InitAutomation()
    {
        _autoPage = AddPage(TabAuto, BuildAutomation);
        _baseline = SmartBaseline.Load();
    }

    static List<int[]> FanPreset(string name, int min) => name switch
    {
        "Quiet" => new() { new[] { 50, min }, new[] { 60, 40 }, new[] { 70, 55 }, new[] { 78, 75 }, new[] { 85, 100 } },
        "Cool" => new() { new[] { 35, 40 }, new[] { 50, 55 }, new[] { 60, 70 }, new[] { 70, 85 }, new[] { 78, 100 } },
        _ => new() { new[] { 40, min }, new[] { 55, 40 }, new[] { 65, 55 }, new[] { 75, 75 }, new[] { 83, 100 } },
    };

    /// <summary>Applies every field the profile sets. Nothing happens in test mode.</summary>
    void ApplyProfile(Profile p, bool announce)
    {
        if (_testMode) return;
        try
        {
            if (p.PowerPlan != null)
            {
                var plan = PowerPlans.Find(PowerPlans.List(), p.PowerPlan);
                if (plan != null && !plan.Active) PowerPlans.SetActive(plan.Id);
            }
            if (p.GpuPowerPct is int pct && Nvml.PowerRange() is { } pr && _isAdmin)
                { if (Nvml.SetPowerLimit(Math.Clamp(pr.def * pct / 100f, pr.min, pr.max)) == 0) _powerApplied = true; }
            if (p.Fan != null)
            {
                if (p.Fan == "auto") _cfg.FanCurveOn = false;
                else { _cfg.FanCurve = FanPreset(p.Fan, Nvml.FanRange()?.min ?? 30); _cfg.FanCurveOn = _isAdmin; }
                _fanSet = -1;
            }
            if (p.Overlay is bool ov && (_overlay != null) != ov) SetOverlay(ov);
            if (p.Brightness is int br) _ = Task.Run(() => { foreach (var d in Displays.List().Where(d => !d.IsVirtual)) Ddc.SetBrightness(d.Device, br); });
            _cfg.ActiveProfile = p.Name;
            _cfg.Save();
            if (announce) Notify("Profile: " + p.Name, p.Describe(), Forms.ToolTipIcon.Info, sound: false);
        }
        catch (Exception e) { SensorService.LogError("profile", e); }
    }

    Profile? FindProfile(string name) => _cfg.Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    void AutomationTick(Snapshot s)
    {
        if (_testMode) return;
        _autoTick++;
        // Smart alerts: learn normal temperatures per load level; warn when far above normal for a minute.
        _baseline.Learn("cpu", s.CpuTemp, s.CpuLoad);
        _baseline.Learn("gpu", s.GpuTemp, s.GpuLoad);
        if (_autoTick % 300 == 0) _baseline.Save();
        if (_cfg.SmartAlertsOn)
            foreach (var (part, temp, load) in new[] { ("CPU", s.CpuTemp, s.CpuLoad), ("GPU", s.GpuTemp, s.GpuLoad) })
            {
                double? ex = _baseline.Excess(part.ToLowerInvariant(), temp, load);
                int run = ex >= 10 ? _smartRun.GetValueOrDefault(part) + 1 : 0;
                _smartRun[part] = run;
                if (run == 60 && DateTime.Now - _smartLast.GetValueOrDefault(part, DateTime.MinValue) > TimeSpan.FromHours(6))
                {
                    _smartLast[part] = DateTime.Now;
                    Notify($"{part} running hotter than usual", $"{part} is at {Fmt.Temp(temp)}, about {ex:0}° above its normal for {load:0}% load. Common causes: dust, a fan that stopped or slowed, or a hot room.", Forms.ToolTipIcon.Warning);
                }
            }

        if (_cfg.Rules.Count == 0) return;
        if (_autoTick % 5 == 1)
            try { _running = new HashSet<string>(Process.GetProcesses().Select(p => { using (p) return p.ProcessName; }), StringComparer.OrdinalIgnoreCase); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.Automation.cs:111", ignored); }
        var fps = _fps.Running ? _fps.Read().fps : null;
        var ctx = new RuleContext
        {
            Now = DateTime.Now, Running = _running, IdleSeconds = IdleSeconds(), Gaming = _sessions.Active,
            Metrics = new()
            {
                ["cpu_temp"] = s.CpuTemp, ["gpu_temp"] = s.GpuTemp, ["cpu_load"] = s.CpuLoad, ["gpu_load"] = s.GpuLoad, ["ram"] = s.RamLoad,
                ["vram"] = s.VramUsed is float u && s.VramTotal is float t && t > 0 ? u / t * 100 : null, ["ping"] = _pingMs, ["fps"] = fps,
            },
        };
        var (started, ended) = _engine.Step(_cfg.Rules, ctx);
        foreach (var r in ended) Safe("rule end", () => EndRule(r));
        foreach (var r in started) Safe("rule start", () => StartRule(r));
        if ((started.Count > 0 || ended.Count > 0) && TabAuto.IsChecked == true) BuildAutomation();
    }

    void StartRule(Rule r)
    {
        switch (r.Action)
        {
            case RuleAction.Profile:
                if (FindProfile(r.Profile) is Profile p) { _ruleRestore[r] = _cfg.ActiveProfile; ApplyProfile(p, announce: true); }
                break;
            case RuleAction.Dim:
                var list = Displays.List().Where(d => !d.IsVirtual).ToList();
                var dim = r.DimTo;
                _ = Task.Run(() =>
                {
                    var before = new Dictionary<string, int>();
                    foreach (var d in list) if (Ddc.Read(d.Device).bright is { } b) { before[d.Device] = b.cur; Ddc.SetBrightness(d.Device, dim); }
                    Dispatcher.Invoke(() => _dimRestore[r] = before);
                });
                break;
            default:
                Notify(r.Name.Length > 0 ? r.Name : "PC Monitor rule", r.Message.Length > 0 ? r.Message : r.Describe(), Forms.ToolTipIcon.Info, sound: false);
                break;
        }
    }

    void EndRule(Rule r)
    {
        if (r.Action == RuleAction.Profile && _ruleRestore.Remove(r, out var prev) && _cfg.ActiveProfile.Equals(r.Profile, StringComparison.OrdinalIgnoreCase))
        {
            if (FindProfile(prev) is Profile back) ApplyProfile(back, announce: true);
            else if (FindProfile("Normal") is Profile normal) ApplyProfile(normal, announce: true);
        }
        if (r.Action == RuleAction.Dim && _dimRestore.Remove(r, out var before))
            _ = Task.Run(() => { foreach (var (dev, v) in before) Ddc.SetBrightness(dev, v); });
    }

    // ------------------------------------------------------------------- page

    void BuildAutomation()
    {
        _autoPage.Children.Clear();

        // Profiles
        NewCard(_autoPage, "PROFILES", out var pb, help: "A profile switches the power plan, GPU power limit, fan curve and overlay together. Apply one here, from the tray menu, or from a rule. GPU power and fan changes need admin rights.");
        Desc(pb, "Switch several settings at once.");
        foreach (var p in _cfg.Profiles.ToList())
        {
            bool active = p.Name.Equals(_cfg.ActiveProfile, StringComparison.OrdinalIgnoreCase);
            var g = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var sp = new StackPanel();
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
            nameRow.Children.Add(new TextBlock { Text = p.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Fg"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            if (active) nameRow.Children.Add(Chip("Active", Res<Brush>("GpuAccent")));
            sp.Children.Add(nameRow);
            sp.Children.Add(new TextBlock { Text = p.Describe(), Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap });
            g.Children.Add(sp);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var pp = p;
            var apply = new Button { Content = "Apply", Margin = new Thickness(6, 0, 0, 0) }; apply.Click += (_, _) => { ApplyProfile(pp, true); BuildAutomation(); };
            var edit = IconBtn(_editProfile == p.Name ? "\uE73E" : "\uE70F", _editProfile == p.Name ? "Done" : "Edit", () => { _editProfile = _editProfile == pp.Name ? null : pp.Name; _cfg.Save(); BuildAutomation(); });
            btns.Children.Add(apply); btns.Children.Add(edit);
            var builtIn = Profile.Defaults().FirstOrDefault(d => d.Name.Equals(pp.Name, StringComparison.OrdinalIgnoreCase));
            if (builtIn != null)
                btns.Children.Add(IconBtn("\uE72C", "Reset to the built-in settings", () => { int i = _cfg.Profiles.IndexOf(pp); if (i >= 0) _cfg.Profiles[i] = builtIn; _cfg.Save(); BuildAutomation(); }));
            else if (_cfg.Profiles.Count > 1)
                btns.Children.Add(IconBtn("\uE74D", "Delete", () => { _cfg.Profiles.Remove(pp); _cfg.Save(); BuildAutomation(); }));
            Grid.SetColumn(btns, 1); g.Children.Add(btns);
            pb.Children.Add(g);
            if (_editProfile == p.Name) ProfileEditor(pb, p);
        }
        var prow = new WrapPanel(); pb.Children.Add(prow);
        Btn(prow, "New profile", () =>
        {
            int n = 1; while (FindProfile($"My profile {n}") != null) n++;
            var np = new Profile { Name = $"My profile {n}" }; _cfg.Profiles.Add(np); _editProfile = np.Name; _cfg.Save(); BuildAutomation();
        });
        if (_cfg.Profiles.Count == 0 || !_cfg.Profiles.Any(p => p.Name == "Normal")) Btn(prow, "Restore the built-in profiles", () => { foreach (var d in Profile.Defaults()) if (FindProfile(d.Name) == null) _cfg.Profiles.Add(d); _cfg.Save(); BuildAutomation(); });

        // Rules
        NewCard(_autoPage, "RULES", out var rb, help: "Rules run while the app is open, minimised to the tray included.");
        Desc(rb, "Do something when a condition holds; undone when it ends.");
        if (_cfg.Rules.Count == 0) Para(rb, "No rules yet. Start from an example or build one below.", Res<Brush>("Fg"), 13, 8);
        foreach (var r in _cfg.Rules.ToList())
        {
            bool on = _engine.Active.Contains(r);
            var g = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var en = new CheckBox { IsChecked = r.Enabled, VerticalAlignment = VerticalAlignment.Top };
            var rr = r;
            en.Click += (_, _) => { rr.Enabled = en.IsChecked == true; _cfg.Save(); };
            var text = new StackPanel { Margin = new Thickness(24, 0, 0, 0) };
            var rn = new StackPanel { Orientation = Orientation.Horizontal };
            rn.Children.Add(new TextBlock { Text = r.Name.Length > 0 ? r.Name : "Rule", FontWeight = FontWeights.SemiBold, FontSize = 13.5, Foreground = Res<Brush>("Fg"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            if (on) rn.Children.Add(Chip("Running", Res<Brush>("GpuAccent")));
            text.Children.Add(rn);
            text.Children.Add(new TextBlock { Text = r.Describe(), Style = Res<Style>("Small"), TextWrapping = TextWrapping.Wrap });
            var left = new Grid(); left.Children.Add(en); left.Children.Add(text);
            g.Children.Add(left);
            var del = IconBtn("\uE74D", "Delete", () => { if (_engine.Active.Contains(rr)) EndRule(rr); _engine.Active.Remove(rr); _cfg.Rules.Remove(rr); _cfg.Save(); BuildAutomation(); });
            del.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(del, 1); g.Children.Add(del);
            rb.Children.Add(g);
        }
        rb.Children.Add(new TextBlock { Text = "Examples", Style = Res<Style>("Small"), Margin = new Thickness(0, 14, 0, 0) });
        var ex = new WrapPanel(); rb.Children.Add(ex);
        foreach (var e in Rule.Examples())
        {
            var ee = e;
            Btn(ex, e.Name, () => { _cfg.Rules.Add(ee); _cfg.Save(); BuildAutomation(); }, e.Describe());
        }
        RuleBuilder(rb);
    }

    /// <summary>Learned "hotter than usual" alerts. Shown in Settings with the other alerts.</summary>
    void SmartAlertsCard(Panel host)
    {
        NewCard(host, "SMART TEMPERATURE ALERTS", out var sb, help: "Learns your normal CPU and GPU temperature at each load level, about 10 minutes per level. Catches slow changes a fixed limit misses, like dust building up.");
        var so = new CheckBox { Content = "Warn at 10 °C above normal for the load", IsChecked = _cfg.SmartAlertsOn };
        so.Click += (_, _) => { _cfg.SmartAlertsOn = so.IsChecked == true; _cfg.Save(); };
        sb.Children.Add(so);
        int learned = _baseline.Buckets.Count(b => b.Value[1] >= SmartBaseline.MinSamples);
        sb.Children.Add(Meter(learned / 20.0, $"Learned {learned}/20 load levels"));
    }

    void ProfileEditor(Panel host, Profile p)
    {
        var box = new Border { Background = Res<Brush>("Raised"), CornerRadius = new CornerRadius(5), Padding = new Thickness(12), Margin = new Thickness(0, 8, 0, 0) };
        var sp = new StackPanel(); box.Child = sp; host.Children.Add(box);
        var name = new TextBox { Text = p.Name, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        name.LostFocus += (_, _) =>
        {
            string n = name.Text.Trim();
            if (n.Length > 0 && FindProfile(n) is null)
            {
                foreach (var r in _cfg.Rules.Where(r => r.Profile == p.Name)) r.Profile = n;
                if (_cfg.ActiveProfile == p.Name) _cfg.ActiveProfile = n;
                p.Name = n; _editProfile = n; _cfg.Save();
            }
        };
        sp.Children.Add(name);
        void Row<T>(string label, IEnumerable<(string, T)> opts, T cur, Action<T> set)
        {
            sp.Children.Add(new TextBlock { Text = label, Style = Res<Style>("Small"), Margin = new Thickness(0, 10, 0, 4) });
            var h = new WrapPanel(); sp.Children.Add(h);
            Choices(h, opts, cur, v => { set(v); _cfg.Save(); });
        }
        var plans = PowerPlans.List().Select(x => x.Name).ToList();
        Row("Power plan", new[] { ("Leave", (string?)null) }.Concat(plans.Select(n => (n, (string?)n))), p.PowerPlan, v => p.PowerPlan = v);
        Row("GPU power limit", new[] { ("Leave", (int?)null), ("70%", 70), ("80%", 80), ("90%", 90), ("100%", 100), ("110%", 110), ("120%", 120) }, p.GpuPowerPct, v => p.GpuPowerPct = v);
        Row("GPU fan", new[] { ("Leave", (string?)null), ("Card's own", "auto"), ("Quiet", "Quiet"), ("Balanced", "Balanced"), ("Cool", "Cool") }, p.Fan, v => p.Fan = v);
        Row("Overlay", new[] { ("Leave", (bool?)null), ("On", true), ("Off", false) }, p.Overlay, v => p.Overlay = v);
        Row("Monitor brightness", new[] { ("Leave", (int?)null), ("20%", 20), ("40%", 40), ("60%", 60), ("80%", 80), ("100%", 100) }, p.Brightness, v => p.Brightness = v);
    }

    Rule _draft = new() { Name = "", Trigger = TriggerKind.Metric };

    void RuleBuilder(Panel host)
    {
        var box = new Border { Background = Res<Brush>("Raised"), CornerRadius = new CornerRadius(5), Padding = new Thickness(12), Margin = new Thickness(0, 14, 0, 0) };
        var sp = new StackPanel(); box.Child = sp; host.Children.Add(box);
        sp.Children.Add(new TextBlock { Text = "BUILD A RULE", Style = Res<Style>("CardTitle") });
        var r = _draft;
        void Rebuild() => BuildAutomation();
        TextBox Num(string label, float v, Action<float> set, double w = 60)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            row.Children.Add(new TextBlock { Text = label + " ", Style = Res<Style>("Small"), VerticalAlignment = VerticalAlignment.Center });
            var tb = new TextBox { Text = v.ToString("0", CultureInfo.InvariantCulture), Width = w };
            tb.LostFocus += (_, _) => { if (float.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) set(f); };
            row.Children.Add(tb);
            sp.Children.Add(row);
            return tb;
        }
        sp.Children.Add(new TextBlock { Text = "When", Style = Res<Style>("Small"), Margin = new Thickness(0, 8, 0, 4) });
        var th = new WrapPanel(); sp.Children.Add(th);
        Choices(th, new[] { ("A reading", TriggerKind.Metric), ("Time of day", TriggerKind.Schedule), ("An app runs", TriggerKind.AppRunning), ("I'm away", TriggerKind.Idle), ("Gaming", TriggerKind.Game) }, r.Trigger, v => { r.Trigger = v; Rebuild(); });
        switch (r.Trigger)
        {
            case TriggerKind.Metric:
                var mh = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; sp.Children.Add(mh);
                Choices(mh, new[] { "gpu_temp", "cpu_temp", "gpu_load", "cpu_load", "ram", "vram", "ping", "fps" }.Select(m => (Rule.MetricLabel(m), m)), r.Metric, v => { r.Metric = v; });
                var oh = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; sp.Children.Add(oh);
                Choices(oh, new[] { ("goes above", true), ("goes below", false) }, r.Above, v => r.Above = v);
                Num("Value", r.Value, v => r.Value = v);
                Num("For at least (seconds)", r.ForSeconds, v => r.ForSeconds = (int)Math.Clamp(v, 1, 3600));
                break;
            case TriggerKind.Schedule:
                Num("From hour (0-23)", r.FromHour, v => r.FromHour = (int)Math.Clamp(v, 0, 23));
                Num("To hour (0-23)", r.ToHour, v => r.ToHour = (int)Math.Clamp(v, 0, 23));
                var dh = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; sp.Children.Add(dh);
                Choices(dh, new[] { ("Every day", "all"), ("Weekdays", "weekdays"), ("Weekends", "weekend") }, r.Days, v => r.Days = v);
                break;
            case TriggerKind.AppRunning:
                var ar = new WrapPanel(); sp.Children.Add(ar);
                var running = _running.Count > 0 ? _running : new HashSet<string>(Process.GetProcesses().Select(p => { using (p) return p.ProcessName; }), StringComparer.OrdinalIgnoreCase);
                var common = new[] { "obs64", "Discord", "Teams", "Zoom", "steam", "Spotify", "blender", "Resolve", "Photoshop" }.Where(running.Contains);
                var ab = PickerBox(ar, common, "Program name, e.g. obs64");
                ab.Text = r.App;
                ab.LostFocus += (_, _) => r.App = ab.Text.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
                break;
            case TriggerKind.Idle:
                Num("No mouse or keyboard for (minutes)", r.IdleMinutes, v => r.IdleMinutes = (int)Math.Clamp(v, 1, 600));
                break;
        }
        sp.Children.Add(new TextBlock { Text = "Then", Style = Res<Style>("Small"), Margin = new Thickness(0, 12, 0, 4) });
        var ah = new WrapPanel(); sp.Children.Add(ah);
        Choices(ah, new[] { ("Use a profile", RuleAction.Profile), ("Dim the monitor", RuleAction.Dim), ("Notify me", RuleAction.Notify) }, r.Action, v => { r.Action = v; Rebuild(); });
        if (r.Action == RuleAction.Profile)
        {
            var ph = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; sp.Children.Add(ph);
            if (FindProfile(r.Profile) == null) r.Profile = _cfg.Profiles.FirstOrDefault()?.Name ?? "";
            Choices(ph, _cfg.Profiles.Select(p => (p.Name, p.Name)), r.Profile, v => r.Profile = v);
        }
        else if (r.Action == RuleAction.Dim) Num("Brightness (%)", r.DimTo, v => r.DimTo = (int)Math.Clamp(v, 0, 100));
        else
        {
            var mt = new TextBox { Text = r.Message, Margin = new Thickness(0, 6, 0, 0), ToolTip = "Message (optional)" };
            mt.LostFocus += (_, _) => r.Message = mt.Text;
            sp.Children.Add(mt);
        }
        var nameRow = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        nameRow.Children.Add(new TextBlock { Text = "Name ", Style = Res<Style>("Small"), VerticalAlignment = VerticalAlignment.Center });
        var nb = new TextBox { Text = r.Name, Width = 220 };
        nb.LostFocus += (_, _) => r.Name = nb.Text.Trim();
        nameRow.Children.Add(nb);
        sp.Children.Add(nameRow);
        Btn(sp, "Add rule", () =>
        {
            Keyboard_Commit();
            if (r.Trigger == TriggerKind.AppRunning && r.App.Length == 0) { MessageBox.Show(this, "Type the program's name first.", "PC Monitor"); return; }
            if (r.Name.Length == 0) r.Name = r.Trigger switch { TriggerKind.Schedule => "Schedule", TriggerKind.AppRunning => r.App, TriggerKind.Idle => "When away", TriggerKind.Game => "While gaming", _ => Rule.MetricLabel(r.Metric) };
            _cfg.Rules.Add(r); _cfg.Save();
            _draft = new Rule { Trigger = TriggerKind.Metric };
            BuildAutomation();
        });
    }

    /// <summary>Text boxes commit on LostFocus; move focus so the last edit is kept when a button is clicked.</summary>
    void Keyboard_Commit() => System.Windows.Input.Keyboard.ClearFocus();
}
