using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace PCMonitor;

/// <summary>A named bundle of settings. Null fields mean "leave as it is".</summary>
public sealed class Profile
{
    public string Name { get; set; } = "";
    public string? PowerPlan { get; set; }          // plan name contains this ("High", "Balanced"...)
    public int? GpuPowerPct { get; set; }           // % of the default power limit
    public string? Fan { get; set; }                // "auto", "Quiet", "Balanced", "Cool"
    public bool? Overlay { get; set; }
    public int? Brightness { get; set; }            // monitor brightness 0-100

    public string Describe()
    {
        var p = new List<string>();
        if (PowerPlan != null) p.Add($"{PowerPlan} plan");
        if (GpuPowerPct != null) p.Add($"GPU power {GpuPowerPct}%");
        if (Fan != null) p.Add(Fan == "auto" ? "card's own fan curve" : $"{Fan} fan curve");
        if (Overlay != null) p.Add(Overlay == true ? "overlay on" : "overlay off");
        if (Brightness != null) p.Add($"brightness {Brightness}%");
        return p.Count == 0 ? "changes nothing" : string.Join(", ", p);
    }

    public static List<Profile> Defaults() => new()
    {
        new() { Name = "Normal", PowerPlan = "Balanced", GpuPowerPct = 100, Fan = "auto" },
        new() { Name = "Quiet", PowerPlan = "Balanced", GpuPowerPct = 80, Fan = "Quiet" },
        new() { Name = "Gaming", PowerPlan = "High performance", GpuPowerPct = 100, Fan = "Balanced", Overlay = true },
        new() { Name = "Max", PowerPlan = "High performance", GpuPowerPct = 120, Fan = "Cool", Overlay = true },
    };
}

public enum TriggerKind { Metric, Schedule, AppRunning, Idle, Game }
public enum RuleAction { Profile, Notify, Dim }

public sealed class Rule
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public TriggerKind Trigger { get; set; }
    // Metric
    public string Metric { get; set; } = "gpu_temp";   // cpu_temp, gpu_temp, cpu_load, gpu_load, ram, vram, ping, fps
    public bool Above { get; set; } = true;
    public float Value { get; set; } = 80;
    public int ForSeconds { get; set; } = 60;
    // Schedule
    public int FromHour { get; set; } = 23;
    public int ToHour { get; set; } = 8;
    public string Days { get; set; } = "all";           // all, weekdays, weekend
    // App
    public string App { get; set; } = "";
    // Idle
    public int IdleMinutes { get; set; } = 30;
    // Action
    public RuleAction Action { get; set; } = RuleAction.Profile;
    public string Profile { get; set; } = "Quiet";
    public int DimTo { get; set; } = 20;
    public string Message { get; set; } = "";

    public string Describe()
    {
        string when = Trigger switch
        {
            TriggerKind.Metric => $"{MetricLabel(Metric)} {(Above ? "above" : "below")} {Value:0}{MetricUnit(Metric)} for {ForSeconds} s",
            TriggerKind.Schedule => $"from {FromHour}:00 to {ToHour}:00{(Days == "weekdays" ? " on weekdays" : Days == "weekend" ? " at weekends" : "")}",
            TriggerKind.AppRunning => $"{App} is running",
            TriggerKind.Idle => $"no mouse or keyboard for {IdleMinutes} min",
            TriggerKind.Game => "a game is being played",
            _ => "?",
        };
        string what = Action switch
        {
            RuleAction.Profile => $"use the {Profile} profile (and go back afterwards)",
            RuleAction.Dim => $"dim the monitor to {DimTo}% (and restore afterwards)",
            _ => "send a notification",
        };
        return $"When {when}: {what}";
    }

    public static string MetricLabel(string m) => m switch
    {
        "cpu_temp" => "CPU temperature", "gpu_temp" => "GPU temperature", "cpu_load" => "CPU load", "gpu_load" => "GPU load",
        "ram" => "RAM use", "vram" => "VRAM use", "ping" => "ping", "fps" => "FPS", _ => m,
    };
    public static string MetricUnit(string m) => m switch { "cpu_temp" or "gpu_temp" => "°C", "ping" => " ms", "fps" => "", _ => "%" };

    public static List<Rule> Examples() => new()
    {
        new() { Name = "Quiet at night", Trigger = TriggerKind.Schedule, FromHour = 23, ToHour = 8, Action = RuleAction.Profile, Profile = "Quiet" },
        new() { Name = "Gaming profile while playing", Trigger = TriggerKind.Game, Action = RuleAction.Profile, Profile = "Gaming" },
        new() { Name = "Dim when away", Trigger = TriggerKind.Idle, IdleMinutes = 20, Action = RuleAction.Dim, DimTo = 15 },
        new() { Name = "Hot GPU", Trigger = TriggerKind.Metric, Metric = "gpu_temp", Above = true, Value = 83, ForSeconds = 60, Action = RuleAction.Notify, Message = "GPU has been above 83 °C for a minute." },
        new() { Name = "Streaming", Trigger = TriggerKind.AppRunning, App = "obs64", Action = RuleAction.Profile, Profile = "Max" },
    };
}

/// <summary>What rules are evaluated against, gathered once a second.</summary>
public sealed class RuleContext
{
    public Dictionary<string, float?> Metrics = new();
    public DateTime Now = DateTime.Now;
    public HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
    public double IdleSeconds;
    public bool Gaming;
}

public static class RuleLogic
{
    /// <summary>Whether the trigger's condition holds right now (Metric rules also need ForSeconds in a row; see Engine).</summary>
    public static bool Holds(Rule r, RuleContext c)
    {
        switch (r.Trigger)
        {
            case TriggerKind.Metric:
                return c.Metrics.TryGetValue(r.Metric, out var v) && v is float f && (r.Above ? f > r.Value : f < r.Value);
            case TriggerKind.Schedule:
            {
                bool weekend = c.Now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
                // A window past midnight belongs to the day it started on.
                bool startedYesterday = r.FromHour > r.ToHour && c.Now.Hour < r.ToHour;
                var day = startedYesterday ? c.Now.AddDays(-1).DayOfWeek : c.Now.DayOfWeek;
                bool dayOk = r.Days switch { "weekdays" => day is not (DayOfWeek.Saturday or DayOfWeek.Sunday), "weekend" => day is DayOfWeek.Saturday or DayOfWeek.Sunday, _ => true };
                int h = c.Now.Hour;
                bool inHours = r.FromHour == r.ToHour || (r.FromHour < r.ToHour ? h >= r.FromHour && h < r.ToHour : h >= r.FromHour || h < r.ToHour);
                _ = weekend;
                return dayOk && inHours;
            }
            case TriggerKind.AppRunning: return r.App.Length > 0 && c.Running.Contains(r.App.Replace(".exe", "", StringComparison.OrdinalIgnoreCase));
            case TriggerKind.Idle: return c.IdleSeconds >= r.IdleMinutes * 60;
            case TriggerKind.Game: return c.Gaming;
            default: return false;
        }
    }

    /// <summary>Tracks how long each rule's condition has held and reports when rules turn on or off.</summary>
    public sealed class Engine
    {
        readonly Dictionary<Rule, int> _held = new();
        public readonly HashSet<Rule> Active = new();

        public (List<Rule> started, List<Rule> ended) Step(IEnumerable<Rule> rules, RuleContext c)
        {
            var started = new List<Rule>(); var ended = new List<Rule>();
            var list = rules.ToList();
            foreach (var r in Active.Where(a => !list.Contains(a) || !a.Enabled).ToList()) { Active.Remove(r); ended.Add(r); }
            foreach (var r in list.Where(r => r.Enabled))
            {
                bool holds = Holds(r, c);
                if (holds) { _held[r] = _held.GetValueOrDefault(r) + 1; _gone[r] = 0; }
                else { _held[r] = 0; _gone[r] = _gone.GetValueOrDefault(r) + 1; }
                bool metric = r.Trigger == TriggerKind.Metric;
                int need = metric ? Math.Max(1, r.ForSeconds) : 1;
                // Metric rules switch off only after the condition has been gone for 10 s, so they don't flicker.
                if (!Active.Contains(r) && _held[r] >= need) { Active.Add(r); started.Add(r); }
                else if (Active.Contains(r) && _gone[r] >= (metric ? 10 : 1)) { Active.Remove(r); ended.Add(r); }
            }
            return (started, ended);
        }
        readonly Dictionary<Rule, int> _gone = new();
    }
}

/// <summary>
/// Learns the usual temperature at each load level (10% steps) and flags readings well above it:
/// "the GPU is 12 °C hotter than it normally is at this load" usually means dust, a stopped fan or dried paste.
/// </summary>
public sealed class SmartBaseline
{
    public Dictionary<string, double[]> Buckets { get; set; } = new(); // key "gpu:9" -> [mean, count]
    public const int MinSamples = 600;  // ten minutes at that load before trusting it

    static string Key(string part, float load) => $"{part}:{Math.Clamp((int)(load / 10), 0, 9)}";

    public void Learn(string part, float? temp, float? load)
    {
        if (temp is not float t || load is not float l) return;
        string k = Key(part, l);
        var b = Buckets.GetValueOrDefault(k) ?? new double[2];
        // Running mean that slowly forgets (half-life ~ a few days of play), so it follows the seasons.
        double n = Math.Min(b[1] + 1, 20000);
        b[0] += (t - b[0]) / n;
        b[1] = n;
        Buckets[k] = b;
    }

    /// <summary>Degrees above normal for this load, or null when there isn't enough history yet.</summary>
    public double? Excess(string part, float? temp, float? load)
    {
        if (temp is not float t || load is not float l) return null;
        if (!Buckets.TryGetValue(Key(part, l), out var b) || b[1] < MinSamples) return null;
        return t - b[0];
    }

    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "baseline.json");
    public static SmartBaseline Load() { try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<SmartBaseline>(File.ReadAllText(FilePath)) ?? new(); } catch (Exception ignored) { SensorService.LogIgnored("Automation.cs:204", ignored); } return new(); }
    public void Save() { try { AppSettings.WriteAtomic(FilePath, JsonSerializer.Serialize(this)); } catch (Exception ignored) { SensorService.LogIgnored("Automation.cs:205", ignored); } }
}
