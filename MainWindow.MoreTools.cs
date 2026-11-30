using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace PCMonitor;

/// <summary>Stress test, and where notifications go (Windows, Discord, quiet hours).</summary>
public partial class MainWindow
{
    StackPanel _stressPage = null!;

    void InitMoreTools()
    {
        _stressPage = AddPage(TabStress, BuildStress);
        InitBenchmarksAndUpdates();
    }

    static bool InHours(int from, int to) { int h = DateTime.Now.Hour; return from <= to ? h >= from && h < to : h >= from || h < to; }

    // ================================================================= stress

    sealed class StressResult
    {
        public DateTime When { get; set; }
        public string Kind { get; set; } = "";
        public double Minutes { get; set; }
        public float? CpuMax { get; set; }
        public float? CpuAvg { get; set; }
        public float? ClockAvg { get; set; }
        public float? CpuPowerAvg { get; set; }
        public float? GpuMax { get; set; }
        public float? HotspotMax { get; set; }
        public float? GpuPowerAvg { get; set; }
        public float? CpuThermalPct { get; set; }
        public float? GpuThermalPct { get; set; }
        public string Ended { get; set; } = "";
    }
    static string StressFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "stress.json");

    CancellationTokenSource? _stressCts;
    DateTime _stressStart;
    string _stressKind = "";
    int _stressMinutes = 5;
    readonly List<(float? cpuT, float? clock, float? cpuP, float? gpuT, float? hot, float? gpuP, Limits lim)> _stressLog = new();
    int _stressNoTemp;
    TextBlock? _stressLive;

    void StressTick(Snapshot s)
    {
        if (_stressCts == null) return;
        _stressLog.Add((s.CpuTemp, s.CpuClock, s.CpuPower, s.GpuTemp, s.GpuHotspot, s.GpuPower, _limits));
        var el = DateTime.Now - _stressStart;
        if (_stressKind == "cpu")
        {
            if (s.CpuTemp == null) { if (++_stressNoTemp >= 5) StopStress("Stopped: the CPU temperature couldn't be read."); }
            else _stressNoTemp = 0;
            if (s.CpuTemp >= 100) StopStress("Stopped for safety: CPU reached 100 °C.");
        }
        if (s.GpuTemp >= 92) StopStress("Stopped for safety: GPU reached 92 °C.");
        if (el.TotalMinutes >= _stressMinutes) StopStress("Finished.");
        if (_stressLive != null && _stressCts != null)
            _stressLive.Text = $"{el:mm\\:ss} of {_stressMinutes}:00   ·   CPU {Fmt.Deg(s.CpuTemp)} {Fmt.Ghz(s.CpuClock)} {Fmt.Watts(s.CpuPower)}   ·   GPU {Fmt.Deg(s.GpuTemp)} {Fmt.Watts(s.GpuPower)}";
    }

    void StartStress(string kind)
    {
        if (_stressCts != null) return;
        _stressKind = kind; _stressLog.Clear(); _stressNoTemp = 0;
        _stressStart = DateTime.Now;
        _stressCts = new CancellationTokenSource();
        if (kind == "cpu")
        {
            var ct = _stressCts.Token;
            for (int i = 0; i < Environment.ProcessorCount; i++)
                new Thread(() =>
                {
                    // Eight independent vector multiply-add chains per thread: each step doesn't wait for the previous result,
                    // so the SIMD units stay full (one dependent chain only measures latency and runs much cooler).
                    var a = new Vector<float>(0.99991f); var b = new Vector<float>(0.00009f);
                    Vector<float> x0 = Vector<float>.One, x1 = x0 * 0.9f, x2 = x0 * 0.8f, x3 = x0 * 0.7f, x4 = x0 * 0.6f, x5 = x0 * 0.5f, x6 = x0 * 0.4f, x7 = x0 * 0.3f;
                    while (!ct.IsCancellationRequested)
                        for (int k = 0; k < 50000; k++)
                        {
                            x0 = x0 * a + b; x1 = x1 * a + b; x2 = x2 * a + b; x3 = x3 * a + b;
                            x4 = x4 * a + b; x5 = x5 * a + b; x6 = x6 * a + b; x7 = x7 * a + b;
                        }
                    GC.KeepAlive(x0 + x1 + x2 + x3 + x4 + x5 + x6 + x7);
                }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "stress" }.Start();
        }
        BuildStress();
    }

    void StopStress(string why)
    {
        if (_stressCts == null) return;
        _stressCts.Cancel(); _stressCts = null;
        var L = _stressLog;
        float? Max(Func<(float? cpuT, float? clock, float? cpuP, float? gpuT, float? hot, float? gpuP, Limits lim), float?> f) { var v = L.Select(f).Where(x => x != null).ToList(); return v.Count > 0 ? v.Max() : null; }
        float? Avg(Func<(float? cpuT, float? clock, float? cpuP, float? gpuT, float? hot, float? gpuP, Limits lim), float?> f) { var v = L.Select(f).Where(x => x != null).Select(x => x!.Value).ToList(); return v.Count > 0 ? v.Average() : null; }
        var r = new StressResult
        {
            When = _stressStart, Kind = _stressKind == "cpu" ? "CPU stress" : "Recorded load", Minutes = (DateTime.Now - _stressStart).TotalMinutes, Ended = why,
            CpuMax = Max(x => x.cpuT), CpuAvg = Avg(x => x.cpuT), ClockAvg = Avg(x => x.clock), CpuPowerAvg = Avg(x => x.cpuP),
            GpuMax = Max(x => x.gpuT), HotspotMax = Max(x => x.hot), GpuPowerAvg = Avg(x => x.gpuP),
            CpuThermalPct = L.Count > 0 ? 100f * L.Count(x => x.lim.Cpu == Limit.Thermal) / L.Count : null,
            GpuThermalPct = L.Count > 0 ? 100f * L.Count(x => x.lim.Gpu == Limit.Thermal) / L.Count : null,
        };
        if (r.Minutes >= 0.5)
        {
            var all = LoadStress(); all.Insert(0, r);
            try { AppSettings.WriteAtomic(StressFile, JsonSerializer.Serialize(all.Take(30))); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.MoreTools.cs:420", ignored); }
        }
        Notify("Stress test: " + why, $"CPU max {Fmt.Deg(r.CpuMax)}, avg clock {Fmt.Ghz(r.ClockAvg)}. GPU max {Fmt.Deg(r.GpuMax)}.", Forms.ToolTipIcon.Info, sound: false);
        if (TabStress.IsChecked == true) BuildStress();
    }

    static List<StressResult> LoadStress()
    {
        try { if (File.Exists(StressFile)) return JsonSerializer.Deserialize<List<StressResult>>(File.ReadAllText(StressFile)) ?? new(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.MoreTools.cs:428", ignored); }
        return new();
    }

    void BuildStress()
    {
        _stressPage.Children.Clear();
        NewCard(_stressPage, "", out var hb);
        bool running = _stressCts != null;
        hb.Children.Add(new TextBlock { Text = running ? (_stressKind == "cpu" ? "CPU stress test running" : "Recording") : "Stress test", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = running ? Warm : Res<Brush>("Fg") });
        _stressLive = Para(hb, running ? "…" : "Loads the CPU fully for a few minutes and records temperatures, clocks and power, so you can compare before and after a change (new cooler, repaste, EXPO, fan curve). It stops itself if the CPU reaches 100 °C or the GPU 92 °C.", running ? Res<Brush>("Fg") : null);
        var row = new WrapPanel(); hb.Children.Add(row);
        if (running) Btn(row, "Stop", () => StopStress("Stopped by you."));
        else
        {
            var dur = new WrapPanel(); hb.Children.Insert(2, dur);
            Choices(dur, new[] { ("1 min", 1), ("5 min", 5), ("10 min", 10), ("30 min", 30) }, _stressMinutes, v => _stressMinutes = v);
            var cpuBtn = Btn(row, "Start CPU test", () => StartStress("cpu"));
            if (_last?.CpuTemp == null) { cpuBtn.IsEnabled = false; Para(hb, "The CPU test needs the CPU temperature, which needs admin rights (Restart as admin).", Warm, 12); }
            Btn(row, "Record only (run your own load)", () => StartStress("record"), "For the GPU: start a demanding game or benchmark (3DMark, FurMark, Unigine), then let this record it.");
        }

        var all = LoadStress();
        NewCard(_stressPage, "RESULTS", out var rb);
        if (all.Count == 0) Para(rb, "No results yet.", null, 12.5, 0);
        foreach (var r in all.Take(12))
        {
            var prev = all.Skip(all.IndexOf(r) + 1).FirstOrDefault(x => x.Kind == r.Kind);
            string delta = prev?.CpuMax is float pm && r.CpuMax is float cm ? $"  ({(cm - pm >= 0 ? "+" : "−")}{Math.Abs(cm - pm):0}° vs previous)" : "";
            CheckRow(rb, r.Ended.StartsWith("Stopped for safety", StringComparison.Ordinal) ? Status.Bad : Status.Info,
                $"{r.When:ddd d MMM HH:mm} · {r.Kind} · {r.Minutes:0.#} min",
                $"CPU max {Fmt.Deg(r.CpuMax)} (avg {Fmt.Deg(r.CpuAvg)}){delta}, clock {Fmt.Ghz(r.ClockAvg)}, {Fmt.Watts(r.CpuPowerAvg)}"
                + (r.CpuThermalPct >= 10 ? $", at its heat limit {r.CpuThermalPct:0}% of the time" : "")
                + $"  ·  GPU max {Fmt.Deg(r.GpuMax)}" + (r.HotspotMax != null ? $", hot spot {Fmt.Deg(r.HotspotMax)}" : "") + $", {Fmt.Watts(r.GpuPowerAvg)}.  {r.Ended}");
        }
        Para(_stressPage, "Memory: to check RAM is stable after turning on EXPO, use Windows Memory Diagnostic (restarts the PC and tests for ~20 minutes) or a dedicated tester such as TestMem5 or OCCT.", null, 12, 8).Margin = new Thickness(8, 8, 8, 0);
        Btn(_stressPage, "Windows Memory Diagnostic", () => Open("mdsched.exe")).Margin = new Thickness(8, 6, 0, 0);
    }

    /// <summary>
    /// The phone view was removed in 3.3. Delete the Windows Firewall rule it added (once, needs admin), so its port isn't left open.
    /// </summary>
    void RemovePhoneFirewallRule()
    {
        if (_testMode || _cfg.PhoneRuleRemoved || !_isAdmin) return;
        _ = Task.Run(() =>
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("netsh.exe", "advfirewall firewall delete rule name=\"PC Monitor phone view\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
                p.StandardOutput.ReadToEnd(); p.WaitForExit(5000);
            }
            catch (Exception ignored) { SensorService.LogIgnored("MainWindow.MoreTools.cs:RemovePhoneFirewallRule", ignored); }
            Dispatcher.InvokeAsync(() => { _cfg.PhoneRuleRemoved = true; _cfg.RemoteOn = false; _cfg.Save(); });
        });
    }

    // ========================================================== notifications

    void NotificationsCard(Panel host)
    {
        NewCard(host, "WHERE ALERTS GO", out var nb);
        Para(nb, "Warnings appear as Windows notifications. They can also go to a Discord channel (Channel settings → Integrations → Webhooks → New webhook → Copy URL), so you see them on your phone.", null, 12.5, 0);
        var hook = new TextBox { Text = _cfg.DiscordWebhook, Margin = new Thickness(0, 8, 0, 0), ToolTip = "Discord webhook URL" };
        hook.LostFocus += (_, _) => { string v = hook.Text.Trim(); if (v.Length == 0 || v.StartsWith("https://discord.com/api/webhooks/", StringComparison.OrdinalIgnoreCase) || v.StartsWith("https://discordapp.com/api/webhooks/", StringComparison.OrdinalIgnoreCase)) { _cfg.DiscordWebhook = v; _cfg.Save(); } else hook.Text = _cfg.DiscordWebhook; };
        nb.Children.Add(hook);
        Btn(nb, "Send a test", () => Notify("Test", "This is what a PC Monitor warning looks like.", Forms.ToolTipIcon.Info, sound: false));
        var quiet = new CheckBox { Content = $"Quiet hours: no pop-ups or sounds from {_cfg.QuietFrom}:00 to {_cfg.QuietTo}:00 (Discord still gets them)", IsChecked = _cfg.QuietHoursOn, Margin = new Thickness(0, 12, 0, 0) };
        quiet.Click += (_, _) => { _cfg.QuietHoursOn = quiet.IsChecked == true; _cfg.Save(); };
        nb.Children.Add(quiet);

    }

    static readonly HttpClient Hook = new() { Timeout = TimeSpan.FromSeconds(10) };

    void SendDiscord(string title, string text)
    {
        string url = _cfg.DiscordWebhook;
        if (string.IsNullOrEmpty(url) || _testMode) return;
        var body = JsonSerializer.Serialize(new { username = "PC Monitor", content = $"**{title}**\n{text}" });
        _ = Task.Run(async () => { try { using var c = new StringContent(body, Encoding.UTF8, "application/json"); await Hook.PostAsync(url, c); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.MoreTools.cs:596", ignored); } });
    }

    bool QuietNow => _cfg.QuietHoursOn && InHours(_cfg.QuietFrom, _cfg.QuietTo);

    /// <summary>Screenshots (--screenshot) end up in READMEs and bug reports: blur addresses that identify this PC or network.</summary>
    string? Private(string? value) =>
        value == null || !_testMode ? value
        : value.Contains(':') ? "XX:XX:XX:XX:XX:XX"
        : value.Count(c => c == '.') == 3 ? string.Join('.', value.Split('.').Take(2)) + ".x.x"
        : value;
}
