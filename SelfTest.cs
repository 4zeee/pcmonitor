using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace PCMonitor;

/// <summary>
/// `PCMonitor.exe --selftest out.txt`: checks the pure logic (no hardware writes, no UI) and writes PASS/FAIL lines.
/// </summary>
public static class SelfTest
{
    static bool Installer_IsApp(string rel) => AppPaths.IsAppFile(rel, false);

    static bool TryImport(System.Security.Cryptography.ECDsa ec, string b64)
    {
        try { ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(b64), out _); return true; } catch { return false; }
    }

    public static int Run(string path)
    {
        var sb = new StringBuilder();
        int fails = 0;
        void Check(string name, bool ok, string detail = "") { sb.AppendLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  (" + detail + ")" : "")}"); if (!ok) fails++; }
        void Try(string name, Action a) { try { a(); } catch (Exception e) { Check(name, false, e.GetType().Name + ": " + e.Message); } }

        Try("fan curve", () =>
        {
            var c = new List<int[]> { new[] { 40, 30 }, new[] { 60, 50 }, new[] { 80, 100 } };
            Check("curve below first point", MainWindow.CurveAtForTest(c, 20) == 30);
            Check("curve interpolates", MainWindow.CurveAtForTest(c, 50) == 40, MainWindow.CurveAtForTest(c, 50).ToString());
            Check("curve above last point", MainWindow.CurveAtForTest(c, 95) == 100);
            Check("curve unordered input", MainWindow.CurveAtForTest(new List<int[]> { new[] { 80, 100 }, new[] { 40, 30 } }, 60) == 65);
        });

        Try("ram part numbers", () =>
        {
            Check("G.Skill F5-6000J3636F16G", SystemInfo.RatedFromPart("F5-6000J3636F16G", 4800) == 6000);
            Check("Corsair CMK32GX5M2B6000C36", SystemInfo.RatedFromPart("CMK32GX5M2B6000C36", 4800) == 6000);
            Check("Kingston KF560C36BBEK2-32", SystemInfo.RatedFromPart("KF560C36BBEK2-32", 4800) == 5600);
            Check("Crucial CP16G56C46U5", SystemInfo.RatedFromPart("CP16G56C46U5", 4800) == 5600);
            Check("unknown part", SystemInfo.RatedFromPart("M425R1GB4BB0-CQK", 4800) == 0, SystemInfo.RatedFromPart("M425R1GB4BB0-CQK", 4800).ToString());
        });

        Try("limits mapping", () =>
        {
            var busy = new Snapshot { GpuLoad = 98, CpuLoad = 60, CpuTemp = 94 };
            var idle = new Snapshot { GpuLoad = 5, CpuLoad = 2, CpuTemp = 45 };
            Check("power cap under load", Limits.Map(Nvml.SwPower, busy).Gpu == Limit.Power);
            Check("power cap ignored when idle", Limits.Map(Nvml.SwPower, idle).Gpu == Limit.None);
            Check("thermal wins over power", Limits.Map(Nvml.SwPower | Nvml.HwThermal, busy).Gpu == Limit.Thermal);
            Check("no bits = full boost", Limits.Map(0, busy).Gpu == Limit.None);
            Check("idle bit", Limits.Map(Nvml.Idle, idle).Gpu == Limit.Idle);
            Check("cpu at 94 °C under load = thermal", Limits.Map(0, busy).Cpu == Limit.Thermal);
            Check("cpu idle", Limits.Map(0, idle).Cpu == Limit.Idle);
        });

        Try("bugcheck parse", () =>
        {
            Check("0x133", EventHistory.ParseBugcheck("The computer has rebooted from a bugcheck.  The bugcheck was: 0x00000133 (0x0000000000000001, ...)").title.Contains("DPC_WATCHDOG_VIOLATION"));
            Check("0x124 hint", EventHistory.ParseBugcheck("The bugcheck was: 0x00000124 (...)").hint.Contains("Hardware"));
            Check("unknown code", EventHistory.ParseBugcheck("The bugcheck was: 0x0000dead (...)").title == "Blue screen: 0xDEAD");
            Check("no code", EventHistory.ParseBugcheck("garbage").title == "Blue screen");
        });

        Try("session tracker", () =>
        {
            using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
            var tr = new SessionTracker { StartAfterSeconds = 3, MinMinutes = 0 };
            var procs = new List<ProcStat> { new() { Pid = child.Id, Name = "TestGame", Gpu = 60 } };
            var snap = new Snapshot { CpuTemp = 70, GpuTemp = 65, GpuLoad = 97, CpuLoad = 40, GpuPower = 200 };
            for (int i = 0; i < 2; i++) tr.Feed(snap, procs, child.Id, null, default);
            Check("not started before the delay", !tr.Active);
            tr.Feed(snap, procs, child.Id, null, default);
            Check("started after the delay", tr.Active && tr.CurrentApp == "TestGame");
            for (int i = 0; i < 5; i++) tr.Feed(snap, procs, child.Id, ((float?)120f, (float?)80f, "TestGame"), new Limits(Limit.Power, Limit.None));
            var low = new List<ProcStat> { new() { Pid = 999999, Name = "explorer", Gpu = 80 } };
            Check("background app ignored", tr.Active);
            child.Kill(); child.WaitForExit(3000);
            var done = tr.Feed(snap, low, 0, null, default);
            Check("finished when the game closed", done != null && !tr.Active);
            Check("session fps recorded", done?.FpsAvg is float f && Math.Abs(f - 120) < 0.5f, done?.FpsAvg?.ToString() ?? "null");
            Check("non-games don't start sessions", Enumerable.Range(0, 5).All(_ => tr.Feed(snap, low, 999999, null, default) == null) && !tr.Active);

            // A light game (low GPU use) still counts when it runs from a game library folder.
            var light = new List<ProcStat> { new() { Pid = Environment.ProcessId, Name = "LightGame", Gpu = 8 } };
            var tr2 = new SessionTracker { StartAfterSeconds = 2, MinMinutes = 0 };
            for (int i = 0; i < 3; i++) tr2.Feed(snap, light, Environment.ProcessId, null, default);
            Check("light app outside game folders ignored", !tr2.Active);
            var tr3 = new SessionTracker { StartAfterSeconds = 2, MinMinutes = 0, GameFolders = new[] { AppContext.BaseDirectory } };
            for (int i = 0; i < 3; i++) tr3.Feed(snap, light, Environment.ProcessId, null, default);
            Check("light game in a library folder starts a session", tr3.Active);
            Check("steam folder is a game path", SessionTracker.IsGamePath(@"D:\SteamLibrary\steamapps\common\The King is Watching\The King is Watching.exe", Array.Empty<string>()));
            Check("drive root never matches", !SessionTracker.IsGamePath(@"C:\Windows\notepad.exe", new[] { @"C:\" }));
            Check("folder prefix needs a separator", !SessionTracker.IsGamePath(@"D:\Games2\x.exe", new[] { @"D:\Games" }));
        });

        Try("theme", () =>
        {
            var b = Application.Current.Resources["Card"] as SolidColorBrush;
            Check("theme brushes are shared and not frozen", b != null && !b.IsFrozen);
            var before = b!.Color;
            string original = Theme.Current;
            Theme.Apply(Theme.IsLight ? "Dark" : "Light");
            var light = b.Color;
            Theme.Apply(original);
            Check("theme switch recolours in place", light != before && b.Color == before, $"{before} -> {light}");
        });

        Try("overlay logic", () =>
        {
            Check("fps under target is orange", OverlayLogic.FpsLevel(100, 120) == OverlayLogic.Level.Warn);
            Check("fps far under target is red", OverlayLogic.FpsLevel(80, 120) == OverlayLogic.Level.Bad);
            Check("no target = never coloured", OverlayLogic.FpsLevel(20, 0) == OverlayLogic.Level.Normal);
            var calm = new OverlayData { CpuTemp = 60, GpuTemp = 60, Fps = 144, Ping = 15, Loss = 0 };
            var hot = new OverlayData { CpuTemp = 60, GpuTemp = 90, Fps = 144, Ping = 15, Loss = 0 };
            var auto = new OverlayLayout { AutoHide = true, FpsTarget = 120 };
            Check("auto-hide hides when all is well", !OverlayLogic.ShouldShow(calm, auto));
            Check("auto-hide shows when the GPU is hot", OverlayLogic.ShouldShow(hot, auto));
            Check("auto-hide off always shows", OverlayLogic.ShouldShow(calm, new OverlayLayout()));
            Check("GPU-bound label", OverlayLogic.LimitText(98, true) == "GPU-bound");
            Check("not GPU-bound label", OverlayLogic.LimitText(60, true).StartsWith("CPU", StringComparison.Ordinal));
            var a = new OverlayLayout(); var b = a.Clone(); b.Items.Add("clock");
            Check("layout clone is independent", a.Items.Count != b.Items.Count);
        
        });

        Try("rules", () =>
        {
            var night = new Rule { Trigger = TriggerKind.Schedule, FromHour = 23, ToHour = 8 };
            Check("schedule across midnight: 01:00 inside", RuleLogic.Holds(night, new RuleContext { Now = new DateTime(2026, 11, 26, 1, 0, 0) }));
            Check("schedule across midnight: 12:00 outside", !RuleLogic.Holds(night, new RuleContext { Now = new DateTime(2026, 11, 26, 12, 0, 0) }));
            var weekday = new Rule { Trigger = TriggerKind.Schedule, FromHour = 9, ToHour = 17, Days = "weekdays" };
            Check("weekday rule on a Saturday", !RuleLogic.Holds(weekday, new RuleContext { Now = new DateTime(2026, 11, 28, 10, 0, 0) }));
            Check("weekday rule on a Thursday", RuleLogic.Holds(weekday, new RuleContext { Now = new DateTime(2026, 11, 26, 10, 0, 0) }));
            var obs = new Rule { Trigger = TriggerKind.AppRunning, App = "obs64.exe" };
            Check("app rule ignores .exe and case", RuleLogic.Holds(obs, new RuleContext { Running = new(StringComparer.OrdinalIgnoreCase) { "OBS64" } }));
            var hot = new Rule { Trigger = TriggerKind.Metric, Metric = "gpu_temp", Above = true, Value = 80, ForSeconds = 3 };
            var eng = new RuleLogic.Engine();
            var hotCtx = new RuleContext { Metrics = new() { ["gpu_temp"] = 85 } };
            var coolCtx = new RuleContext { Metrics = new() { ["gpu_temp"] = 70 } };
            eng.Step(new[] { hot }, hotCtx); eng.Step(new[] { hot }, hotCtx);
            Check("metric rule waits ForSeconds", !eng.Active.Contains(hot));
            var (st, _) = eng.Step(new[] { hot }, hotCtx);
            Check("metric rule starts after ForSeconds", st.Contains(hot) && eng.Active.Contains(hot));
            for (int i = 0; i < 9; i++) eng.Step(new[] { hot }, coolCtx);
            Check("metric rule holds through a short dip", eng.Active.Contains(hot));
            var (_, en) = eng.Step(new[] { hot }, coolCtx);
            Check("metric rule ends after 10 s below", en.Contains(hot) && !eng.Active.Contains(hot));
            var idle = new Rule { Trigger = TriggerKind.Idle, IdleMinutes = 20 };
            Check("idle rule", RuleLogic.Holds(idle, new RuleContext { IdleSeconds = 1300 }) && !RuleLogic.Holds(idle, new RuleContext { IdleSeconds = 60 }));
            var disabled = new Rule { Trigger = TriggerKind.Game, Enabled = false };
            var (st2, _) = new RuleLogic.Engine().Step(new[] { disabled }, new RuleContext { Gaming = true });
            Check("disabled rules never start", st2.Count == 0);
            Check("profile describe", new Profile { PowerPlan = "Balanced", GpuPowerPct = 80 }.Describe().Contains("80%"));
        });

        Try("smart baseline", () =>
        {
            var b = new SmartBaseline();
            for (int i = 0; i < SmartBaseline.MinSamples; i++) b.Learn("gpu", 65, 97);
            Check("learns the normal temperature", b.Excess("gpu", 65, 96) is double e && Math.Abs(e) < 0.5);
            Check("flags hotter than normal", b.Excess("gpu", 78, 95) is double e2 && e2 > 12);
            Check("no opinion without history", b.Excess("gpu", 78, 20) == null);
        });

        Try("updates and install", () =>
        {
            Check("newer version is offered", Installer.IsNewer(new Version(3, 2, 0, 0), new Version(3, 1, 0, 0)));
            Check("same version is not offered", !Installer.IsNewer(new Version(3, 2, 0, 0), new Version(3, 2, 0, 0)));
            Check("older version is not offered", !Installer.IsNewer(new Version(3, 0, 0, 0), new Version(3, 2, 0, 0)));
            Check("missing version is not offered", !Installer.IsNewer(null, new Version(3, 2, 0, 0)));
            Check("path under folder", AppPaths.IsUnder(@"C:\Program Files\PCMonitor\tools\x.exe", @"C:\Program Files"));
            Check("lookalike folder isn't under", !AppPaths.IsUnder(@"C:\Program Files Evil\x.exe", @"C:\Program Files"));
            Check("relative tricks resolved", !AppPaths.IsUnder(@"C:\Program Files\..\Users\x.exe", @"C:\Program Files"));
        });

        Try("trusted PresentMon", () =>
        {
            // A fake PresentMon in a user folder: a normal copy may use it, an admin copy must not.
            string dir = Path.Combine(Path.GetTempPath(), "pcm-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string fake = Path.Combine(dir, "PresentMon-9.9.9-x64.exe");
            File.WriteAllText(fake, "not a real program");
            try
            {
                Check("non-admin copy uses the configured path", FpsMonitor.Locate(fake, false) == fake);
                Check("admin copy refuses a path outside its folder", FpsMonitor.Locate(fake, true) != fake);
                Check("unsigned file isn't trusted", !PresentMonDownload.IsTrusted(fake));
            }
            finally { Directory.Delete(dir, true); }
        });

        Try("settings save", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "pcm-selftest-" + Guid.NewGuid().ToString("N"));
            string file = Path.Combine(dir, "settings.json");
            try
            {
                var a = new AppSettings { PingHost = "first.example" };
                a.SaveTo(file);
                Check("first save creates the file", File.Exists(file) && !File.Exists(file + ".tmp"));
                a.PingHost = "second.example";
                a.SaveTo(file);
                Check("second save keeps a backup", File.Exists(file + ".bak") && AppSettings.LoadFrom(file + ".bak").PingHost == "first.example");
                Check("second save is readable", AppSettings.LoadFrom(file).PingHost == "second.example");
                File.WriteAllText(file, "{ broken");
                Check("broken file falls back to the backup", AppSettings.LoadFrom(file, log: false).PingHost == "first.example");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        });

        Try("updates refused for an admin portable copy", () =>
        {
            Check("update rule", Installer.UpdateAllowed == (!AppPaths.IsElevated || AppPaths.IsProtectedInstall));
        });

        Try("sensor fixtures", () =>
        {
            // From a --dump of a Ryzen 7 7700X without admin rights: per-core VIDs and SMU powers can't be read and all show the
            // same placeholder; loads are real. Add dumps from other PCs here as they're reported.
            (LibreHardwareMonitor.Hardware.SensorType, string, float?, float?, float?) S(LibreHardwareMonitor.Hardware.SensorType t, string n, float? v) => (t, n, v, v, v);
            var noAdmin = new List<(LibreHardwareMonitor.Hardware.SensorType, string, float?, float?, float?)>();
            for (int i = 1; i <= 8; i++) noAdmin.Add(S(LibreHardwareMonitor.Hardware.SensorType.Voltage, $"Core #{i} VID", 1.55f));
            for (int i = 1; i <= 8; i++) noAdmin.Add(S(LibreHardwareMonitor.Hardware.SensorType.Power, $"Core #{i} (SMU)", 0f));
            for (int i = 1; i <= 16; i++) noAdmin.Add((LibreHardwareMonitor.Hardware.SensorType.Load, $"CPU Core #{i}", i * 2f, 0f, 40f));
            var bad = SensorService.UnreadIndexes(noAdmin);
            Check("placeholder VIDs and powers hidden", bad.Count == 16 && bad.All(i => i < 16));
            var admin = new List<(LibreHardwareMonitor.Hardware.SensorType, string, float?, float?, float?)>();
            for (int i = 1; i <= 8; i++) admin.Add((LibreHardwareMonitor.Hardware.SensorType.Voltage, $"Core #{i} VID", 1.1f + i * 0.01f, 0.9f, 1.3f));
            Check("real per-core values kept", SensorService.UnreadIndexes(admin).Count == 0);
        });

        Try("3.2 settings still load", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "pcm-legacy-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string file = Path.Combine(dir, "settings.json");
                File.WriteAllText(file, "{\"PingHost\":\"legacy.example\",\"CrosshairOn\":true,\"RgbMode\":\"temp\",\"RemotePin\":\"123456\",\"RemotePort\":8765,\"MoreToolsOpen\":true,\"TraySecond\":\"GpuTemp\",\"DataCapGb\":500,\"WeeklyReportOn\":true,\"PricePerKwh\":0.3,"
                    + "\"Profiles\":[{\"Name\":\"Night\",\"Lights\":\"off\",\"PowerPlan\":\"Balanced\"}],\"FanCurve\":[[45,35],[80,90]]}");
                var s = AppSettings.LoadFrom(file, log: false);
                Check("old keys ignored, real values kept", s.PingHost == "legacy.example" && s.Profiles.Count == 1 && s.Profiles[0].Name == "Night" && s.FanCurve[0][0] == 45);
                // The real file from this PC, when the test run points at a copy of it.
                if (Environment.GetEnvironmentVariable("PCMONITOR_SELFTEST_SETTINGS") is { Length: > 0 } real && File.Exists(real))
                {
                    var r = AppSettings.LoadFrom(real, log: false);
                    Check("this PC's settings load", r.Profiles.Count > 0 && r.FanCurve.Count >= 2, $"{r.Profiles.Count} profiles, ping {r.PingHost}");
                }
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        });

        Try("update check", () =>
        {
            const string rel = "https://github.com/4zeee/pcmonitor/releases/download/v9.1.0/";
            string json = "{\"tag_name\":\"v9.1.0\",\"draft\":false,\"prerelease\":false,\"html_url\":\"https://github.com/4zeee/pcmonitor/releases/tag/v9.1.0\",\"assets\":["
                + "{\"name\":\"PCMonitor-9.1.0-win-x64.zip\",\"size\":10,\"browser_download_url\":\"" + rel + "PCMonitor-9.1.0-win-x64.zip\"},"
                + "{\"name\":\"PCMonitor-9.1.0-win-x64.exe\",\"size\":1234,\"browser_download_url\":\"" + rel + "PCMonitor-9.1.0-win-x64.exe\"},"
                + "{\"name\":\"PCMonitor-9.1.0-win-x64.exe.sig\",\"size\":96,\"browser_download_url\":\"" + rel + "PCMonitor-9.1.0-win-x64.exe.sig\"}]}";
            var r = UpdateCheck.Parse(json);
            Check("release read", r != null && r.Version == new Version(9, 1, 0) && r.ExeSize == 1234 && r.CanSelfUpdate);
            Check("newer than this copy", Installer.IsNewer(r?.Version, new Version(3, 5, 3, 0)));
            Check("same version not offered", !Installer.IsNewer(new Version(3, 5, 3), new Version(3, 5, 3)));
            var unsigned = UpdateCheck.Parse(json.Replace("PCMonitor-9.1.0-win-x64.exe.sig", "notes.txt"));
            Check("unsigned release only gets a link", unsigned != null && !unsigned.CanSelfUpdate);
            var foreign = UpdateCheck.Parse(json.Replace(rel, "https://example.com/"));
            Check("files from elsewhere ignored", foreign != null && !foreign.CanSelfUpdate);
            Check("drafts ignored", UpdateCheck.Parse(json.Replace("\"draft\":false", "\"draft\":true")) == null);
            Check("built-in public key loads", UpdateSigning.Verify(Path.Combine(AppContext.BaseDirectory, "nope"), "AA==") == false
                && System.Security.Cryptography.ECDsa.Create() is var ec0 && TryImport(ec0, UpdateSigning.PublicKey));

            // Sign and verify with a throwaway key, never the real one.
            string dir = Path.Combine(Path.GetTempPath(), "pcm-sign-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string key = Path.Combine(dir, "test.key"), file = Path.Combine(dir, "PCMonitor.exe");
                UpdateSigning.GenerateKey(key);
                string pub = File.ReadAllText(key + ".pub");
                File.WriteAllText(file, "pretend exe");
                UpdateSigning.Sign(file, key);
                string sig = File.ReadAllText(file + ".sig");
                Check("signed file verifies", UpdateSigning.Verify(file, sig, pub));
                Check("not with another key", !UpdateSigning.Verify(file, sig));
                File.AppendAllText(file, "!");
                Check("tampered file fails", !UpdateSigning.Verify(file, sig, pub));
                bool refused = false;
                try { UpdateSigning.GenerateKey(key); } catch (IOException) { refused = true; }
                Check("existing key never overwritten", refused);
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        });

        // The real signing key (only on the release PC) must match the public key built into the app.
        if (Environment.GetEnvironmentVariable("PCMONITOR_SELFTEST_SIGNKEY") is { Length: > 0 } realKey && File.Exists(realKey)) Try("release key matches app", () =>
        {
            string f = Path.Combine(Path.GetTempPath(), "pcm-keycheck-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(f, "key check");
                UpdateSigning.Sign(f, realKey);
                Check("release key matches built-in public key", UpdateSigning.Verify(f, File.ReadAllText(f + ".sig")));
            }
            finally { try { File.Delete(f); File.Delete(f + ".sig"); } catch (IOException) { } }
        });

        // Network tests only when asked for (PCMONITOR_SELFTEST_NETWORK=1), so normal runs stay offline.
        if (Environment.GetEnvironmentVariable("PCMONITOR_SELFTEST_NETWORK") == "1") Try("update check online", () =>
        {
            var live = System.Threading.Tasks.Task.Run(() => UpdateCheck.FetchAsync()).GetAwaiter().GetResult();
            Check("GitHub latest release read", live != null && live.Version >= new Version(3, 5, 2), live == null ? "null" : $"{live.Version} signed={live.CanSelfUpdate}");

            // Full download path against a local server: streamed, size-checked, signature-checked, then staged.
            string dir = Path.Combine(Path.GetTempPath(), "pcm-dl-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var listener = new System.Net.HttpListener();
            try
            {
                string key = Path.Combine(dir, "t.key"), exe = Path.Combine(dir, "src.exe");
                UpdateSigning.GenerateKey(key);
                File.WriteAllBytes(exe, System.Security.Cryptography.RandomNumberGenerator.GetBytes(300_000));
                UpdateSigning.Sign(exe, key);
                int port = 18000 + Random.Shared.Next(2000);
                string prefix = $"http://localhost:{port}/";
                listener.Prefixes.Add(prefix);
                listener.Start();
                byte[] body = File.ReadAllBytes(exe), sigBytes = File.ReadAllBytes(exe + ".sig");
                bool tamper = false;
                var server = System.Threading.Tasks.Task.Run(() =>
                {
                    while (listener.IsListening)
                    {
                        System.Net.HttpListenerContext c;
                        try { c = listener.GetContext(); } catch { return; }
                        byte[] data = c.Request.Url!.AbsolutePath.EndsWith(".sig") ? sigBytes : body.ToArray();
                        if (tamper && !c.Request.Url.AbsolutePath.EndsWith(".sig")) data[^1] ^= 1;
                        c.Response.ContentLength64 = data.Length;
                        c.Response.OutputStream.Write(data);
                        c.Response.Close();
                    }
                });
                var rel = new ReleaseInfo(new Version(9, 9, 9), prefix, prefix + "a.exe", body.Length, prefix + "a.exe.sig");
                string pub = File.ReadAllText(key + ".pub"), stage = Path.Combine(dir, "update");
                string got = System.Threading.Tasks.Task.Run(() => UpdateCheck.DownloadAsync(rel, stage, default, pub)).GetAwaiter().GetResult();
                Check("download staged as PCMonitor.exe", got.EndsWith("PCMonitor.exe") && File.ReadAllBytes(got).SequenceEqual(body));
                File.Delete(got);
                tamper = true;
                bool refused = false;
                try { System.Threading.Tasks.Task.Run(() => UpdateCheck.DownloadAsync(rel, stage, default, pub)).GetAwaiter().GetResult(); } catch (InvalidDataException) { refused = true; }
                Check("tampered download refused and deleted", refused && !File.Exists(Path.Combine(stage, "PCMonitor.exe")) && !File.Exists(Path.Combine(stage, "PCMonitor.exe.download")));
            }
            finally { try { listener.Stop(); } catch { } try { Directory.Delete(dir, true); } catch (IOException) { } }
        });

        Try("settings validation", () =>
        {
            var s = new AppSettings { HistoryDays = -5, UiScale = 9 };
            s.FanCurve = new List<int[]> { new[] { 80, 400 }, new[] { 30, -10 } };
            s.CpuTemp.Threshold = 999;
            s.Validated();
            Check("history days clamped", s.HistoryDays == 1);
            Check("fan curve clamped and sorted", s.FanCurve[0][0] == 30 && s.FanCurve[0][1] == 0 && s.FanCurve[1][1] == 100);
            Check("alert threshold clamped", s.CpuTemp.Threshold == 150);
            Check("schema version set", s.SchemaVersion == AppSettings.CurrentSchema);
        });

        Try("power plans by GUID", () =>
        {
            var plans = new List<PowerPlan> { new(new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), "Höchstleistung", false), new(new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), "Ausbalanciert", true) };
            Check("English name finds a translated plan", PowerPlans.Find(plans, "High performance")?.Name == "Höchstleistung");
            Check("GUID string works", PowerPlans.Find(plans, "381b4222-f694-41f0-9685-ff5bb260df2e")?.Name == "Ausbalanciert");
        });

        Try("ping jitter", () =>
        {
            Check("steady ping has no jitter", PingMonitor.JitterOf(new float?[] { 20, 20, 20, 20 }) == 0);
            Check("jitter is the average change", PingMonitor.JitterOf(new float?[] { 20, 30, 20, 30 }) == 10);
            Check("timeouts don't count as jitter", PingMonitor.JitterOf(new float?[] { 20, null, 20, 20 }) == 0);
            Check("loss burst", PingMonitor.BurstOf(new float?[] { 20, null, null, null, 20, null }) == 3);
        });

        Try("CPU heat limit", () =>
        {
            Check("7700X is 95", CpuHeat.LimitFor("AMD Ryzen 7 7700X 8-Core Processor") == 95);
            Check("7800X3D is 89", CpuHeat.LimitFor("AMD Ryzen 7 7800X3D 8-Core Processor") == 89);
            Check("9800X3D is 95", CpuHeat.LimitFor("AMD Ryzen 7 9800X3D") == 95);
            Check("5800X is 90", CpuHeat.LimitFor("AMD Ryzen 7 5800X") == 90);
            Check("Intel is 100", CpuHeat.LimitFor("13th Gen Intel(R) Core(TM) i7-13700K") == 100);
        });

        Try("PresentMon CSV", () =>
        {
            // Header exactly as PresentMon 2.6 prints it by default (from its CsvOutput.cpp), and the v1 header.
            var v2 = FpsMonitor.Columns.Parse("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,TimeInMs,MsBetweenSimulationStart,MsBetweenPresents,MsBetweenDisplayChange,MsInPresentAPI,MsRenderPresentLatency,MsUntilDisplayed,CPUStartTimeInMs,MsBetweenAppStart,MsCPUBusy,MsCPUWait,MsGPULatency,MsGPUTime,MsGPUBusy,MsGPUWait,MsAnimationError,AnimationTime,MsFlipDelay,MsAllInputToPhotonLatency,MsClickToPhotonLatency");
            Check("v2 columns found", v2.Ok && v2.FrameMs == 10 && v2.GpuBusy == 21 && v2.Displayed == 11 && v2.Latency == 27 && v2.Dropped < 0);
            var row = "game.exe,1234,0x1,DXGI,0,0,1,Hardware: Independent Flip,1000.5,0,6.94,6.94,0.1,1,2,999,6.94,5,1.94,0.5,6.4,6.2,0.2,0,0,0,NA,25.5";
            var f = FpsMonitor.ParseRow(row, v2, 0);
            Check("v2 row parsed", f is { Pid: 1234, Displayed: true } && Math.Abs(f.Ms - 6.94f) < 0.001f && f.GpuBusy is float gb && Math.Abs(gb - 6.2f) < 0.001f && f.Latency is float la && Math.Abs(la - 25.5f) < 0.01f);
            var notShown = FpsMonitor.ParseRow(row.Replace(",6.94,6.94,0.1,", ",6.94,NA,0.1,"), v2, 0);
            Check("v2 NA display = not displayed", notShown is { Displayed: false });
            var v1 = FpsMonitor.Columns.Parse("Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,Dropped,TimeInSeconds,msInPresentAPI,msBetweenPresents");
            Check("v1 columns found", v1.Ok && v1.FrameMs == 9 && v1.Dropped == 6 && v1.GpuBusy < 0);
            Check("v1 dropped frame", FpsMonitor.ParseRow("g.exe,5,0x1,DXGI,0,0,1,1.0,0.1,16.6", v1, 0) is { Displayed: false });
            Check("junk row skipped", FpsMonitor.ParseRow("g.exe,notapid,x", v2, 0) == null);
        });

        Try("bottleneck and stutter", () =>
        {
            var gpuBound = Enumerable.Repeat((10f, (float?)9.8f), 20).ToList();
            var cpuBound = Enumerable.Repeat((10f, (float?)5f), 20).ToList();
            Check("GPU busy all frame = GPU-bound", FpsMonitor.Bottleneck(gpuBound).text == "GPU-bound");
            Check("GPU idle half the frame = CPU-bound", FpsMonitor.Bottleneck(cpuBound).text.StartsWith("CPU", StringComparison.Ordinal));
            Check("no GPU data = no guess", FpsMonitor.Bottleneck(Enumerable.Repeat((10f, (float?)null), 20).ToList()).text == "");
            Check("15 ms hitch at 200 FPS is a stutter", FpsMonitor.IsStutter(15, 5));
            Check("small wobble at 500 FPS isn't", !FpsMonitor.IsStutter(5, 2));
            var run = Enumerable.Repeat(5f, 200).ToList(); run[100] = 20; run[150] = 25;
            Check("benchmark stutter count", BenchMath.Stutters(run) == 2, BenchMath.Stutters(run).ToString());
        });

        Try("session frame histogram", () =>
        {
            var rnd = new Random(7);
            var frames = Enumerable.Range(0, 50000).Select(_ => (float)(6 + rnd.NextDouble() * 4 + (rnd.Next(200) == 0 ? 30 : 0))).ToList();
            var h = new FrameHistogram(); foreach (var f in frames) h.Add(f);
            float exact1 = FrameStats.Low(frames, 0.01)!.Value, exact01 = FrameStats.Low(frames, 0.001)!.Value, avg = FrameStats.Average(frames)!.Value;
            Check("histogram 1% low matches exact", Math.Abs(h.Low(0.01)!.Value - exact1) < 0.5f, $"{h.Low(0.01)} vs {exact1}");
            Check("histogram 0.1% low matches exact", Math.Abs(h.Low(0.001)!.Value - exact01) < 0.5f, $"{h.Low(0.001)} vs {exact01}");
            Check("histogram average matches exact", Math.Abs(h.AverageFps!.Value - avg) < 0.01f);
            Check("percentile curve starts at the worst frame", BenchMath.PercentileCurve(frames, 100)[0] < BenchMath.PercentileCurve(frames, 100)[99]);
        });

        Try("frame stats", () =>
        {
            var frames = Enumerable.Repeat(10f, 990).Concat(Enumerable.Repeat(40f, 10)).ToList(); // 1% of frames at 40 ms
            Check("1% low is the slowest 1%", FrameStats.Low(frames, 0.01) is float l && Math.Abs(l - 25) < 0.01, FrameStats.Low(frames, 0.01)?.ToString() ?? "null");
            Check("average fps", FrameStats.Average(frames) is float a && Math.Abs(a - 1000f / 10.3f) < 0.1);
            Check("too few frames", FrameStats.Low(new List<float> { 10 }, 0.01) == null);
            Check("graph scale floor", FrameStats.GraphScale(new List<float> { 5, 6 }) >= 16.7);
        });

        Try("game library filters", () =>
        {
            Check("Unreal Engine isn't a game", GameLibrary.NotAGame("Unreal Engine 5.4"));
            Check("Proton isn't a game", GameLibrary.NotAGame("Proton Experimental"));
            Check("a game is a game", !GameLibrary.NotAGame("Slay the Spire 2"));
        });

        Try("unreadable NVIDIA GPU", () =>
        {
            Check("driver name cleaned", NvidiaPresence.CleanName("@oem12.inf,%nvidia_dev.2d58%;NVIDIA GeForce RTX 5050 Laptop GPU") == "NVIDIA GeForce RTX 5050 Laptop GPU");
            Check("plain name kept", NvidiaPresence.CleanName("NVIDIA GeForce RTX 5050 Laptop GPU") == "NVIDIA GeForce RTX 5050 Laptop GPU");
            var off = NvidiaPresence.Describe(NvidiaPresence.State.Off, "NVIDIA GeForce RTX 5050 Laptop GPU", 0);
            Check("switched-off GPU explained", off.title == "NVIDIA GeForce RTX 5050 Laptop GPU is switched off" && off.detail.Contains("Eco"));
            Check("error code shown", NvidiaPresence.Describe(NvidiaPresence.State.Problem, "X", 43).detail.Contains("43"));
            Check("no GPU, no message", NvidiaPresence.Describe(NvidiaPresence.State.None, "", 0).title == "");
            Check("unnamed GPU still named", NvidiaPresence.Describe(NvidiaPresence.State.NoDriver, "", 28).title.StartsWith("The NVIDIA GPU"));
            var n = Nvml.ReadGpu();
            var note = NvidiaPresence.Note();
            Check("Windows lists this PC's NVIDIA GPU", n == null || note.title.EndsWith("isn't responding"), note.title);
            Check("NVML reads this PC's GPU", n == null || (n.Name.Contains("NVIDIA") && n.Temp > 0 && n.VramTotalMb > 0), n == null ? "no NVIDIA" : $"{n.Name} {n.Temp}C {n.Load}% {n.Clock}MHz {n.Power}W {n.VramUsedMb}/{n.VramTotalMb}MB fan {n.FanPct}");
        });

        Try("laptop GPU idle check", () =>
        {
            string nv = GpuActivity.LuidKey(0x13F66), igpu = GpuActivity.LuidKey(0x154A0);
            Check("luid key matches counter names", nv == "luid_0x00000000_0x00013F66");
            var engines = new[]
            {
                ($"pid_10_{nv.ToLower()}_phys_0_eng_0_engtype_3D", 30f), ($"pid_11_{nv.ToLower()}_phys_0_eng_0_engtype_3D", 25f),
                ($"pid_10_{nv.ToLower()}_phys_0_eng_1_engtype_videodecode", 70f), ($"pid_12_{igpu.ToLower()}_phys_0_eng_0_engtype_3D", 90f),
            };
            Check("load is the busiest engine on the NVIDIA GPU", GpuActivity.BusiestEngine(engines, new[] { nv }) == 70f);
            Check("engines of one type add up", GpuActivity.BusiestEngine(engines.Where(e => !e.Item1.Contains("videodecode")), new[] { nv }) == 55f);
            Check("other GPUs' work doesn't count", GpuActivity.BusiestEngine(engines.Skip(3), new[] { nv }) == 0f);
        });

        Try("PawnIO installer check", () =>
        {
            Check("PawnIO's signer accepted", PawnIoSetup.IsPawnIoSigner("E=admin@namazso.eu, CN=namazso.eu, O=namazso, L=Debrecen, C=HU"));
            Check("look-alike signer refused", !PawnIoSetup.IsPawnIoSigner("CN=namazso.eu.evil.com, O=namazso inc, C=US"));
            Check("other signer refused", !PawnIoSetup.IsPawnIoSigner("CN=Intel Corporation, O=Intel Corporation"));
            Check("PresentMon licence travels with the app", Installer_IsApp(@"tools\PresentMon-LICENSE.txt") && !Installer_IsApp(@"tools\notes.txt"));
            string fake = Path.Combine(Path.GetTempPath(), "pcm-fake-" + Guid.NewGuid().ToString("N") + ".exe");
            File.WriteAllText(fake, "not signed");
            try { Check("unsigned installer refused", !PawnIoSetup.IsTrusted(fake)); } finally { File.Delete(fake); }
            // PCMONITOR_SELFTEST_PAWNIO=<path to a downloaded PawnIO_setup.exe> also checks the real installer passes.
            if (Environment.GetEnvironmentVariable("PCMONITOR_SELFTEST_PAWNIO") is { Length: > 0 } real)
                Check("real PawnIO installer accepted", PawnIoSetup.IsTrusted(real));
        });

        Try("shortcuts", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "pcm-lnk-" + Guid.NewGuid().ToString("N"));
            try
            {
                string link = Path.Combine(dir, "sub", "PC Monitor.lnk");
                Check("shortcut written", AppLinks.Create(link, AppPaths.Exe) && new FileInfo(link).Length > 0);
                Check("links named PC Monitor", Path.GetFileName(AppLinks.DesktopLink) == "PC Monitor.lnk" && Path.GetFileName(AppLinks.StartMenuLink) == "PC Monitor.lnk");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        });

        Try("install copies only app files", () =>
        {
            Check("exe", AppPaths.IsAppFile("PCMonitor.exe"));
            Check("library", AppPaths.IsAppFile("LibreHardwareMonitorLib.dll"));
            Check("native folder", AppPaths.IsAppFile(@"amd64\KernelTraceControl.dll"));
            Check("PresentMon in tools", AppPaths.IsAppFile(@"tools\PresentMon-2.6.0-x64.exe"));
            Check("not a random download", !AppPaths.IsAppFile("holiday-photos.zip"));
            Check("not another program", !AppPaths.IsAppFile("SomeInstaller.exe"));
            Check("not a random subfolder", !AppPaths.IsAppFile(@"Games\thing.dll"));
            Check("not other tools", !AppPaths.IsAppFile(@"tools\evil.exe"));
            Check("single-file build leaves stray DLLs", !AppPaths.IsAppFile("random.dll", multiFile: false) && AppPaths.IsAppFile(@"tools\PresentMon-2.6.0-x64.exe", multiFile: false));
            // The single-file download has a versioned name; installing must still produce PCMonitor.exe.
            var src = Path.Combine(Path.GetTempPath(), "pcm-copy-" + Guid.NewGuid().ToString("N"));
            var dst = Path.Combine(Path.GetTempPath(), "pcm-copy-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(src);
                string renamed = Path.Combine(src, "PCMonitor-9.9.9-win-x64.exe");
                File.WriteAllText(renamed, "exe");
                File.WriteAllText(Path.Combine(src, "stray.dll"), "x");
                AppPaths.CopyFolder(src, dst, renamed);
                Check("renamed exe installs as PCMonitor.exe", File.Exists(Path.Combine(dst, "PCMonitor.exe")) && !File.Exists(Path.Combine(dst, "stray.dll")));
            }
            finally { try { Directory.Delete(src, true); Directory.Delete(dst, true); } catch (IOException) { } }
        });

        // Lets a build script check that a failing run really exits non-zero.
        if (Environment.GetEnvironmentVariable("PCMONITOR_SELFTEST_FORCE_FAIL") == "1") Check("forced failure (PCMONITOR_SELFTEST_FORCE_FAIL)", false);

        foreach (var t in ExtraTests) Try(t.name, () => t.run(Check));

        sb.Insert(0, $"{(fails == 0 ? "ALL PASSED" : fails + " FAILED")}\n");
        File.WriteAllText(path, sb.ToString());
        return fails;
    }

    /// <summary>Later modules (profiles, rules, overlay layouts) register their own tests here.</summary>
    public static readonly List<(string name, Action<Action<string, bool, string>> run)> ExtraTests = new();
}
