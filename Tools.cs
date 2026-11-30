using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace PCMonitor;

public sealed record SteamGame(string Name, string Library, long Bytes, string AppId, string InstallDir = "");

public static class Steam
{
    public static List<SteamGame> Games()
    {
        var list = new List<SteamGame>();
        try
        {
            string? steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath")?.ToString()?.Replace('/', '\\');
            if (steam == null) return list;
            var libs = new List<string> { steam };
            string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    string t = File.ReadAllText(acf);
                    string name = Regex.Match(t, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    long.TryParse(Regex.Match(t, "\"SizeOnDisk\"\\s+\"(\\d+)\"").Groups[1].Value, out long size);
                    string id = Regex.Match(t, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                    string dir = Regex.Match(t, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    if (name.Length > 0) list.Add(new SteamGame(name, lib, size, id, dir.Length > 0 ? Path.Combine(apps, "common", dir) : ""));
                }
            }
        }
        catch (Exception ignored) { SensorService.LogIgnored("Tools.cs:303", ignored); }
        return list.OrderByDescending(g => g.Bytes).ToList();
    }
}

public static class NetSpeed
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Download and upload speed against Cloudflare's public speed test endpoints (no account, nothing personal sent).</summary>
    public static async Task<(double downMbps, double upMbps, double latencyMs)> Run(Action<string> progress, CancellationToken ct)
    {
        progress("Measuring latency…");
        var lat = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            using var resp = await Http.GetAsync("https://speed.cloudflare.com/__down?bytes=0", ct);
            lat.Add(sw.Elapsed.TotalMilliseconds);
        }
        progress("Downloading…");
        long got = 0;
        var dl = Stopwatch.StartNew();
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var tasks = Enumerable.Range(0, 4).Select(async _ =>
            {
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        using var s = await Http.GetStreamAsync("https://speed.cloudflare.com/__down?bytes=50000000", cts.Token);
                        var b = new byte[1 << 16];
                        int n;
                        while ((n = await s.ReadAsync(b, cts.Token)) > 0) Interlocked.Add(ref got, n);
                    }
                }
                catch (Exception ignored) { SensorService.LogIgnored("Tools.cs:390", ignored); }
            }).ToArray();
            await Task.WhenAll(tasks);
        }
        double down = got * 8 / 1e6 / dl.Elapsed.TotalSeconds;
        progress("Uploading…");
        long sent = 0;
        var payload = new byte[10_000_000];
        new Random(2).NextBytes(payload);
        var ul = Stopwatch.StartNew();
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var tasks = Enumerable.Range(0, 3).Select(async _ =>
            {
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        using var c = new ByteArrayContent(payload);
                        using var r = await Http.PostAsync("https://speed.cloudflare.com/__up", c, cts.Token);
                        Interlocked.Add(ref sent, payload.Length);
                    }
                }
                catch (Exception ignored) { SensorService.LogIgnored("Tools.cs:414", ignored); }
            }).ToArray();
            await Task.WhenAll(tasks);
        }
        double up = sent * 8 / 1e6 / ul.Elapsed.TotalSeconds;
        return (down, up, lat.Skip(1).DefaultIfEmpty(lat.FirstOrDefault()).Min());
    }
}

public sealed class SecurityInfo
{
    public bool? Antivirus, RealTime;
    public DateTime? SignaturesUpdated, LastScan;
    public string AvName = "";
    public Dictionary<string, bool?> Firewall = new();
    public bool? PendingReboot;

    public static SecurityInfo Read()
    {
        var s = new SecurityInfo();
        try
        {
            using var q = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender", "SELECT AntivirusEnabled, RealTimeProtectionEnabled, AntivirusSignatureLastUpdated, QuickScanEndTime FROM MSFT_MpComputerStatus");
            foreach (var o in q.Get())
            {
                s.Antivirus = o["AntivirusEnabled"] as bool?;
                s.RealTime = o["RealTimeProtectionEnabled"] as bool?;
                s.SignaturesUpdated = o["AntivirusSignatureLastUpdated"] is string a ? ManagementDateTimeConverter.ToDateTime(a) : null;
                s.LastScan = o["QuickScanEndTime"] is string b ? ManagementDateTimeConverter.ToDateTime(b) : null;
                s.AvName = "Microsoft Defender";
            }
        }
        catch (Exception ignored) { SensorService.LogIgnored("Tools.cs:498", ignored); }
        try
        {
            using var q = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct");
            var names = q.Get().Cast<ManagementBaseObject>().Select(o => o["displayName"]?.ToString() ?? "").Where(n => n.Length > 0).ToList();
            if (names.Count > 0) s.AvName = string.Join(", ", names);
        }
        catch (Exception ignored) { SensorService.LogIgnored("Tools.cs:505", ignored); }
        foreach (var (name, key) in new[] { ("Private", "StandardProfile"), ("Public", "PublicProfile"), ("Domain", "DomainProfile") })
        {
            try { s.Firewall[name] = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{key}")?.GetValue("EnableFirewall") is int v ? v == 1 : null; }
            catch { s.Firewall[name] = null; }
        }
        s.PendingReboot = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") != null
                       || Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") != null;
        return s;
    }
}

// ================================================================ misc tools

public static class SysTools
{
    public static bool PendingReboot() =>
        Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") != null
        || Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") != null;

    public static string? InstalledVersion(string nameContains)
    {
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            foreach (var path in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                try
                {
                    using var k = root.OpenSubKey(path);
                    if (k == null) continue;
                    foreach (var sub in k.GetSubKeyNames())
                    {
                        using var e = k.OpenSubKey(sub);
                        if ((e?.GetValue("DisplayName")?.ToString() ?? "").Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                            return e!.GetValue("DisplayVersion")?.ToString();
                    }
                }
                catch (Exception ignored) { SensorService.LogIgnored("Tools.cs:608", ignored); }
            }
        return null;
    }

}
