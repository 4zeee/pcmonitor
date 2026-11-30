using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace PCMonitor;

public sealed class LibraryGame
{
    public string Name = "", Platform = "", Folder = "", Launch = "";
    public long Bytes;
    public HashSet<string> Exes = new(StringComparer.OrdinalIgnoreCase);
}

public static class GameLibrary
{
    static IEnumerable<string> ExeNames(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        var opts = new System.IO.EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        int n = 0;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, "*.exe", opts); } catch { yield break; }
        foreach (var f in files) { if (++n > 200) yield break; yield return Path.GetFileNameWithoutExtension(f); }
    }

    /// <summary>Installed games from Steam, Epic, EA app, Xbox and Riot. Slow (reads folders): off the UI thread.</summary>
    public static List<LibraryGame> Load()
    {
        var list = new List<LibraryGame>();
        foreach (var g in Steam.Games())
        {
            if (NotAGame(g.Name)) continue;
            var lg = new LibraryGame { Name = g.Name, Platform = "Steam", Folder = g.InstallDir, Bytes = g.Bytes, Launch = $"steam://rungameid/{g.AppId}" };
            foreach (var e in ExeNames(g.InstallDir)) lg.Exes.Add(e);
            list.Add(lg);
        }
        string epic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (Directory.Exists(epic))
            foreach (var f in Directory.GetFiles(epic, "*.item"))
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    var r = doc.RootElement;
                    string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    // Epic manifests also list the Unreal Engine itself, plugins and Fab assets.
                    bool tool = S("AppName").StartsWith("UE_", StringComparison.OrdinalIgnoreCase)
                        || (r.TryGetProperty("AppCategories", out var cats) && cats.ValueKind == JsonValueKind.Array && cats.EnumerateArray().Any(c => c.GetString() is "engines" or "plugins" or "assets"));
                    if (tool || NotAGame(S("DisplayName"))) continue;
                    var lg = new LibraryGame { Name = S("DisplayName"), Platform = "Epic", Folder = S("InstallLocation"), Launch = $"com.epicgames.launcher://apps/{S("AppName")}?action=launch&silent=true" };
                    if (r.TryGetProperty("InstallSize", out var sz) && sz.TryGetInt64(out long b)) lg.Bytes = b;
                    foreach (var e in ExeNames(lg.Folder)) lg.Exes.Add(e);
                    if (lg.Name.Length > 0) list.Add(lg);
                }
                catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:68", ignored); }
        foreach (var (name, dir, launch) in new[] { ("VALORANT", @"C:\Riot Games\VALORANT", "riotclient://launch?product=valorant&patchline=live"), ("League of Legends", @"C:\Riot Games\League of Legends", "riotclient://launch?product=league_of_legends&patchline=live") })
            if (Directory.Exists(dir))
            {
                var lg = new LibraryGame { Name = name, Platform = "Riot", Folder = dir, Launch = launch };
                foreach (var e in ExeNames(dir)) lg.Exes.Add(e);
                try { lg.Bytes = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(x => x.Length); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.LibraryAndReports.cs:74", ignored); }
                list.Add(lg);
            }
        list.AddRange(EaGames());
        list.AddRange(XboxGames());
        return list;
    }

    /// <summary>Install folders of the listed games, so sessions can recognise a game that barely uses the GPU.</summary>
    public static List<string> Folders(IEnumerable<LibraryGame> games) =>
        games.Select(g => g.Folder).Where(f => f.Length > 3 && Directory.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Steam and Epic also list tools, runtimes and engines.</summary>
    public static bool NotAGame(string name) =>
        name.Length == 0
        || name.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase) || name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Unreal Engine", StringComparison.OrdinalIgnoreCase) || name.Equals("SteamVR", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Dedicated Server", StringComparison.OrdinalIgnoreCase) || name.EndsWith(" SDK", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Wallpaper Engine", StringComparison.OrdinalIgnoreCase);

    /// <summary>EA app games, from their uninstall entries (publisher Electronic Arts, not the EA app itself).</summary>
    static IEnumerable<LibraryGame> EaGames()
    {
        var found = new List<LibraryGame>();
        foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(root);
                if (key == null) continue;
                foreach (var sub in key.GetSubKeyNames())
                {
                    using var k = key.OpenSubKey(sub);
                    string pub = k?.GetValue("Publisher")?.ToString() ?? "", name = k?.GetValue("DisplayName")?.ToString() ?? "", dir = k?.GetValue("InstallLocation")?.ToString()?.Trim('"') ?? "";
                    if (!pub.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase) || name.StartsWith("EA app", StringComparison.OrdinalIgnoreCase) || name.StartsWith("EA Desktop", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Origin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Directory.Exists(dir) || found.Any(f => f.Name == name)) continue;
                    var lg = new LibraryGame { Name = name, Platform = "EA app", Folder = dir };
                    if (long.TryParse(k?.GetValue("EstimatedSize")?.ToString(), out long kb)) lg.Bytes = kb * 1024;
                    foreach (var e in ExeNames(dir)) lg.Exes.Add(e);
                    found.Add(lg);
                }
            }
            catch (Exception e) { SensorService.LogError("library ea", e); }
        }
        return found;
    }

    /// <summary>Xbox app / Game Pass games: each drive's XboxGames folder holds one folder per game with a MicrosoftGame.config.</summary>
    static IEnumerable<LibraryGame> XboxGames()
    {
        var found = new List<LibraryGame>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            string root = Path.Combine(drive.RootDirectory.FullName, "XboxGames");
            if (!Directory.Exists(root)) continue;
            foreach (var game in Directory.GetDirectories(root))
            {
                try
                {
                    string cfg = Path.Combine(game, "Content", "MicrosoftGame.config");
                    if (!File.Exists(cfg)) continue;
                    var doc = System.Xml.Linq.XDocument.Load(cfg);
                    string? Attr(string el, string at) => doc.Descendants().FirstOrDefault(x => x.Name.LocalName == el)?.Attribute(at)?.Value;
                    string name = Attr("ShellVisuals", "DefaultDisplayName") ?? Path.GetFileName(game);
                    if (name.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase)) name = Path.GetFileName(game);
                    string? store = doc.Descendants().FirstOrDefault(x => x.Name.LocalName == "StoreId")?.Value;
                    var lg = new LibraryGame { Name = name, Platform = "Xbox", Folder = game, Launch = store != null ? $"msxbox://game/?productId={store}" : "" };
                    foreach (var exe in doc.Descendants().Where(x => x.Name.LocalName == "Executable").Select(x => x.Attribute("Name")?.Value).Where(v => v != null))
                        lg.Exes.Add(Path.GetFileNameWithoutExtension(exe!));
                    foreach (var e in ExeNames(Path.Combine(game, "Content"))) lg.Exes.Add(e);
                    found.Add(lg);
                }
                catch (Exception e) { SensorService.LogError("library xbox", e); }
            }
        }
        return found;
    }
}
