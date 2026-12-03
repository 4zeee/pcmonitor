using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PCMonitor;

public enum TrayValue { CpuTemp, GpuTemp, CpuLoad, GpuLoad, Cycle }
public enum OverlayCorner { TopLeft, TopRight, BottomLeft, BottomRight }

public sealed class AlertRule
{
    public bool Enabled { get; set; } = true;
    public float Threshold { get; set; }
    public AlertRule() { }
    public AlertRule(float threshold, bool enabled = true) { Threshold = threshold; Enabled = enabled; }
}

/// <summary>Everything about how the in-game overlay looks. One default, plus optional per-game copies.</summary>
public sealed class OverlayLayout
{
    public System.Collections.Generic.List<string> Items { get; set; } = new() { "fps", "frametime", "cpu", "gpu", "limit", "vram", "ram" };
    public string Style { get; set; } = "list";        // list, line, fps
    public double Scale { get; set; } = 1.0;
    public OverlayCorner Corner { get; set; } = OverlayCorner.TopLeft;
    public bool Free { get; set; }
    public double FreeX { get; set; } = 0.02;          // fraction of the screen
    public double FreeY { get; set; } = 0.02;
    public int FpsTarget { get; set; }                 // 0 = no target
    public bool AutoHide { get; set; }
    public double Opacity { get; set; } = 0.85;
    /// <summary>Monitor device name as Windows reports it (ends in DISPLAY1, DISPLAY2...); empty = the primary monitor.</summary>
    public string Monitor { get; set; } = "";

    public OverlayLayout Clone() => (OverlayLayout)MemberwiseClone() is var c ? WithItems(c) : this;
    static OverlayLayout WithItems(OverlayLayout c) { c.Items = new(c.Items); return c; }
}

/// <summary>One desktop widget: which values, how it looks, where it sits.</summary>
public sealed class WidgetDef
{
    public string Id { get; set; } = System.Guid.NewGuid().ToString("N")[..8];
    public System.Collections.Generic.List<string> Items { get; set; } = new() { "cpu", "gpu", "ram", "net", "ping" };
    public string Style { get; set; } = "solid";      // solid, glass, vertical, dock
    public bool Topmost { get; set; } = true;
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
}

/// <summary>User settings, saved as JSON in %AppData%\PCMonitor\settings.json.</summary>
public sealed class AppSettings
{
    // Alerts. Ryzen 7000 boosts until it reaches 95 °C by design, so 95 is the CPU default.
    public AlertRule CpuTemp { get; set; } = new(95);
    public AlertRule GpuTemp { get; set; } = new(85);
    public AlertRule GpuHotspot { get; set; } = new(100);
    public AlertRule GpuMemTemp { get; set; } = new(100);
    public AlertRule VramPct { get; set; } = new(95, false);
    public AlertRule RamPct { get; set; } = new(90);
    public AlertRule DriveTemp { get; set; } = new(70);
    public AlertRule DriveFullPct { get; set; } = new(90);
    public bool Fahrenheit { get; set; }
    public int SustainSeconds { get; set; } = 30;
    public int CooldownMinutes { get; set; } = 5;
    public bool AlertSound { get; set; } = true;

    // Tray
    public TrayValue Tray { get; set; } = TrayValue.CpuTemp;

    // History
    public bool HistoryEnabled { get; set; } = true;
    public int HistoryDays { get; set; } = 14;

    // Network
    public string PingHost { get; set; } = "1.1.1.1";

    // Overlay / widget
    public bool OverlayOn { get; set; }
    public OverlayCorner OverlayCorner { get; set; } = OverlayCorner.TopLeft;
    public double OverlayOpacity { get; set; } = 0.85;
    public bool OverlayFps { get; set; } = true;
    public string PresentMonPath { get; set; } = "";

    public OverlayLayout Overlay { get; set; } = new();
    public System.Collections.Generic.Dictionary<string, OverlayLayout> GameOverlays { get; set; } = new();

    public bool WidgetOn { get; set; }
    public bool WidgetTopmost { get; set; } = true;
    public double WidgetLeft { get; set; } = double.NaN;
    public double WidgetTop { get; set; } = double.NaN;

    // Game sessions
    public bool SessionsOn { get; set; } = true;
    public System.Collections.Generic.List<string> SessionIgnore { get; set; } = new();

    // GPU tuning (all off / default until changed)
    public float GpuPowerLimitW { get; set; }            // 0 = leave the driver default
    public bool FanCurveOn { get; set; }
    public System.Collections.Generic.List<int[]> FanCurve { get; set; } = new() { new[] { 40, 30 }, new[] { 55, 40 }, new[] { 65, 55 }, new[] { 75, 75 }, new[] { 83, 100 } };
    public int CoreOffset { get; set; }
    public int MemOffset { get; set; }
    public bool ApplyTuningAtStart { get; set; }

    // Game mode (runs while a game session is active)
    public bool GameAutoPlan { get; set; }
    public string GamePlan { get; set; } = "";
    public bool GameAutoOverlay { get; set; }
    public bool GameHighPriority { get; set; }
    public System.Collections.Generic.List<string> GameLowerApps { get; set; } = new();

    // Notifications
    public string DiscordWebhook { get; set; } = "";
    public bool QuietHoursOn { get; set; }
    public int QuietFrom { get; set; } = 23;
    public int QuietTo { get; set; } = 8;

    // Network
    public System.Collections.Generic.List<string> ServerHosts { get; set; } = new();

    // Profiles and rules
    public System.Collections.Generic.List<Profile> Profiles { get; set; } = Profile.Defaults();
    public System.Collections.Generic.List<Rule> Rules { get; set; } = new();
    public string ActiveProfile { get; set; } = "";
    public bool SmartAlertsOn { get; set; } = true;

    // Dashboard and app
    public System.Collections.Generic.List<string> DashHidden { get; set; } = new();
    public System.Collections.Generic.List<string> DashTop { get; set; } = new() { "cpu", "gpu" };
    public System.Collections.Generic.List<string> DashBottom { get; set; } = new() { "mem", "storage", "net", "cool" };
    public bool Compact { get; set; }
    public System.Collections.Generic.List<string> Pins { get; set; } = new();
    public bool FirstRunDone { get; set; }
    /// <summary>The "no admin rights" banner on Home was closed; the sidebar status still says Limited.</summary>
    public bool AdminBannerHidden { get; set; }
    /// <summary>Desktop and Start menu shortcuts were made once after installing; deleting them later is respected.</summary>
    public bool ShortcutsMade { get; set; }
    /// <summary>Ask GitHub for a newer signed release every 12 hours and download it in the background.</summary>
    public bool AutoUpdateCheck { get; set; } = true;
    public DateTime LastUpdateCheck { get; set; }
    public string LastSeenVersion { get; set; } = "";
    public string LastDriver { get; set; } = "";
    public DateTime DriverChangedAt { get; set; }
    // Left over from removed features, kept only so 3.3 can clean up after them once.
    public bool WallpaperOn { get; set; }
    public string WallpaperOriginal { get; set; } = "";
    public bool RemoteOn { get; set; }
    public bool PhoneRuleRemoved { get; set; }
    public System.Collections.Generic.List<WidgetDef> Widgets { get; set; } = new();

    // Look
    public string Accent { get; set; } = "#4C8DFF";
    public string Theme { get; set; } = "Dark";
    public double UiScale { get; set; } = 1.0;

    // ------------------------------------------------------------ storage

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCMonitor");
    static string FilePath => Path.Combine(Dir, "settings.json");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>Set after importing a settings file, so this copy doesn't overwrite it with its old settings before restarting.</summary>
    public static bool SaveBlocked { get; set; }

    public static AppSettings Load() => LoadFrom(FilePath);

    /// <summary>Format of settings.json. Older files load fine (unknown fields are ignored, missing ones get defaults); bump this when a field changes meaning.</summary>
    public const int CurrentSchema = 3;
    public int SchemaVersion { get; set; } = CurrentSchema;

    /// <summary>
    /// Pulls values a hand-edited or damaged file could have put out of range back into range, so a typo can't
    /// set a fan to 400% or make the history keep a negative number of days.
    /// </summary>
    public AppSettings Validated()
    {
        foreach (var r in new[] { CpuTemp, GpuTemp, GpuHotspot, GpuMemTemp, VramPct, RamPct, DriveTemp, DriveFullPct })
            if (r != null) r.Threshold = Math.Clamp(r.Threshold, 1, 150);
        SustainSeconds = Math.Clamp(SustainSeconds, 0, 600);
        CooldownMinutes = Math.Clamp(CooldownMinutes, 1, 1440);
        HistoryDays = Math.Clamp(HistoryDays, 1, 365);
        UiScale = Math.Clamp(UiScale, 0.75, 2);
        QuietFrom = Math.Clamp(QuietFrom, 0, 23); QuietTo = Math.Clamp(QuietTo, 0, 23);
        FanCurve = (FanCurve ?? new()).Where(pt => pt is { Length: >= 2 })
            .Select(pt => new[] { Math.Clamp(pt[0], 20, 100), Math.Clamp(pt[1], 0, 100) })
            .OrderBy(pt => pt[0]).ToList();
        if (FanCurve.Count < 2) FanCurve = new AppSettings().FanCurve;
        foreach (var l in new[] { Overlay }.Concat(GameOverlays?.Values ?? Enumerable.Empty<OverlayLayout>()))
            if (l != null) { l.Scale = Math.Clamp(l.Scale, 0.5, 3); l.Opacity = Math.Clamp(l.Opacity, 0, 1); l.FpsTarget = Math.Clamp(l.FpsTarget, 0, 1000); }
        SchemaVersion = CurrentSchema;
        return this;
    }

    /// <summary>Reads the settings file; if it's broken (e.g. a crash mid-write on an older version), falls back to the backup, then to defaults.</summary>
    public static AppSettings LoadFrom(string path, bool log = true)
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (File.Exists(candidate) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(candidate), Json) is AppSettings s) return s.Validated();
            }
            catch (Exception e) { if (log) SensorService.LogError("settings load " + Path.GetFileName(candidate), e); }
        }
        return new AppSettings();
    }

    public void Save() { if (!SaveBlocked) SaveTo(FilePath); }

    /// <summary>
    /// Writes to a temp file next to the real one, then swaps it in (keeping the previous file as .bak),
    /// so a crash or power cut mid-save never leaves a half-written settings file.
    /// </summary>
    public void SaveTo(string path)
    {
        try { WriteAtomic(path, JsonSerializer.Serialize(this, Json)); }
        catch (Exception e) { SensorService.LogError("settings save", e); }
    }

    /// <summary>
    /// Writes a file so that it's either the old version or the new one, never half-written: temp file, flush to disk,
    /// then swap in (the previous file is kept as .bak). Used for settings and every data file the app keeps.
    /// </summary>
    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new StreamWriter(f))
        {
            w.Write(text);
            w.Flush();
            f.Flush(true);
        }
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", true);
        else File.Move(tmp, path);
    }
}
