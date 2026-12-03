using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace PCMonitor;

/// <summary>
/// Where the app lives and which folders an elevated copy may trust.
///
/// "Start with Windows" runs PC Monitor as admin with no UAC prompt. An admin process must never run or install files that
/// ordinary programs can change, or any program could use it to get admin rights. So when the app is installed under
/// Program Files (only admins can write there), it only trusts its own folder: PresentMon comes from <c>tools\</c> next to the exe,
/// updates from <c>update\</c> next to the exe. A portable copy (anywhere else) can't be protected like that, so it isn't allowed
/// to register an admin startup task; it can still be run as admin by hand, with a UAC prompt each time.
/// </summary>
public static class AppPaths
{
    public static string BaseDir => AppContext.BaseDirectory.TrimEnd('\\') + "\\";
    public static string Exe => Environment.ProcessPath ?? Path.Combine(BaseDir, "PCMonitor.exe");

    public static string ProgramFilesDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PCMonitor") + "\\";

    public static bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>True when the exe sits under Program Files, where only admins can change files.</summary>
    public static bool IsProtectedInstall => IsUnder(BaseDir, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));

    public static bool IsUnder(string path, string folder)
    {
        try
        {
            string p = Path.GetFullPath(path).TrimEnd('\\') + "\\";
            string f = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>PresentMon and other helpers. Inside the install folder, so it's as protected as the exe.</summary>
    public static string ToolsDir => Path.Combine(BaseDir, "tools");

    /// <summary>Staged updates: next to the exe for a Program Files install (admins only), in LocalAppData for a portable copy.</summary>
    public static string UpdateDir => IsProtectedInstall
        ? Path.Combine(BaseDir, "update")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor", "update");

    public static bool CanWrite(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Only the app's own files: the exe, PresentMon in tools and, for a multi-file build (one with PCMonitor.dll beside the exe),
    /// its DLLs, config and native-library folders. A single-file build needs nothing else, so stray DLLs in Downloads stay put.
    /// If someone unzipped PC Monitor straight into Downloads, installing must not drag the rest of Downloads into Program Files.
    /// </summary>
    public static bool IsAppFile(string rel, bool multiFile = true)
    {
        string[] parts = rel.Split('\\');
        if (parts.Length == 1)
            return parts[0].Equals("PCMonitor.exe", StringComparison.OrdinalIgnoreCase)
                || multiFile && (parts[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    || parts[0].EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
                    || parts[0].EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase));
        string top = parts[0].ToLowerInvariant();
        if (top == "tools")
            return parts.Length == 2 && parts[1].StartsWith("PresentMon", StringComparison.OrdinalIgnoreCase)
                && (parts[1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || parts[1].EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
        return multiFile && top is "amd64" or "x86" or "x64" or "arm64" or "runtimes" && rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Copies the app into another folder. The running exe always goes in as PCMonitor.exe, whatever it was called
    /// (the single-file download is named PCMonitor-x.y.z-win-x64.exe); other files follow <see cref="IsAppFile"/>.
    /// </summary>
    public static void CopyFolder(string from, string to, string? exe = null)
    {
        from = Path.GetFullPath(from).TrimEnd('\\'); to = Path.GetFullPath(to).TrimEnd('\\');
        Directory.CreateDirectory(to);
        exe ??= Environment.ProcessPath;
        bool multiFile = File.Exists(Path.Combine(from, "PCMonitor.dll"));
        if (exe != null && File.Exists(exe)) CopyWithRetry(exe, Path.Combine(to, "PCMonitor.exe"));
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(from, "*", opts))
        {
            string rel = file[(from.Length + 1)..];
            if (!IsAppFile(rel, multiFile)) continue;
            if (exe != null && string.Equals(Path.GetFullPath(file), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.Equals("PCMonitor.exe", StringComparison.OrdinalIgnoreCase) && exe != null) continue; // the running exe is the one to install
            string dest = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            CopyWithRetry(file, dest);
        }
        if (!File.Exists(Path.Combine(to, "PCMonitor.exe"))) throw new FileNotFoundException("PCMonitor.exe wasn't copied to " + to);
    }

    static void CopyWithRetry(string file, string dest)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { File.Copy(file, dest, true); return; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(500); } // the old copy may still be closing
        }
    }

    public static void WaitForExit(int pid, int ms)
    {
        try { using var p = Process.GetProcessById(pid); p.WaitForExit(ms); } catch (Exception ignored) { SensorService.LogIgnored("Install.cs:89", ignored); }
    }
}

/// <summary>Desktop and Start menu shortcuts.</summary>
public static class AppLinks
{
    public static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PC Monitor.lnk");
    public static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PC Monitor.lnk");

    /// <summary>Writes a .lnk to <paramref name="exe"/> through the Windows shell. False if it couldn't.</summary>
    public static bool Create(string link, string exe)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return false;
            dynamic shell = Activator.CreateInstance(type)!;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(link)!);
                dynamic sc = shell.CreateShortcut(link);
                sc.TargetPath = exe;
                sc.WorkingDirectory = Path.GetDirectoryName(exe);
                sc.IconLocation = exe + ",0";
                sc.Description = "CPU, GPU and memory temperatures, loads and fans";
                sc.Save();
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc);
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
            return File.Exists(link);
        }
        catch (Exception e) { SensorService.LogIgnored("AppLinks.Create", e); return false; }
    }

    /// <summary>Both shortcuts, pointing at this copy. True when both exist afterwards.</summary>
    public static bool CreateBoth(string exe) => Create(DesktopLink, exe) & Create(StartMenuLink, exe);
}

/// <summary>The "Start with Windows" scheduled task.</summary>
public static class StartupTask
{
    public const string Name = "PCMonitor";

    public static bool Exists() => Query() != null;

    /// <summary>The exe the task starts and whether it runs as admin, or null when there's no task.</summary>
    public static (string exe, bool elevated)? Query()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Query /TN {Name} /XML")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            string xml = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            if (p.ExitCode != 0) return null;
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            string exe = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value.Trim('"') ?? "";
            bool elevated = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "RunLevel")?.Value == "HighestAvailable";
            return (exe, elevated);
        }
        catch { return null; }
    }

    /// <summary>Starts the task now (works without admin for the user's own task). False if Task Scheduler refused.</summary>
    public static bool StartNow()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Run /TN {Name}")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(5000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>PowerShell that registers (or removes) the task. Admin only for a Program Files install.</summary>
    public static string Script(bool enable, string exe, bool elevated)
    {
        string e = exe.Replace("'", "''");
        string user = WindowsIdentity.GetCurrent().Name.Replace("'", "''");
        // ExecutionTimeLimit 0 stops Task Scheduler killing it after the default 72 hours.
        return enable
            ? $"$a=New-ScheduledTaskAction -Execute '{e}' -Argument '--tray';" +
              $"$t=New-ScheduledTaskTrigger -AtLogOn -User '{user}';" +
              "$s=New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries;" +
              $"$p=New-ScheduledTaskPrincipal -UserId '{user}' -RunLevel {(elevated ? "Highest" : "Limited")} -LogonType Interactive;" +
              $"Register-ScheduledTask -TaskName '{Name}' -Action $a -Trigger $t -Settings $s -Principal $p -Force"
            : $"Unregister-ScheduledTask -TaskName '{Name}' -Confirm:$false";
    }

    /// <summary>Runs the script, asking for admin (UAC) when this process doesn't have it. False when the prompt was cancelled.</summary>
    public static bool Run(string script, bool needAdmin)
    {
        try
        {
            string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), $"-NoProfile -NonInteractive -EncodedCommand {encoded}")
            { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
            if (needAdmin && !AppPaths.IsElevated) psi.Verb = "runas";
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return true;
        }
        catch (Win32Exception) { return false; } // UAC prompt cancelled
    }
}

/// <summary>Installing into Program Files, and applying staged updates. Both run as a separate copy of the exe before the window opens.</summary>
public static class Installer
{
    /// <summary>
    /// Starts an elevated copy of this exe that copies the app into Program Files, re-points the startup task at it and starts it.
    /// Returns false if the UAC prompt was cancelled.
    /// </summary>
    public static bool BeginInstall(bool registerTask)
    {
        try
        {
            var psi = new ProcessStartInfo(AppPaths.Exe, $"--install {Environment.ProcessId} {(registerTask ? "task" : "notask")}") { UseShellExecute = true };
            if (!AppPaths.IsElevated) psi.Verb = "runas";
            Process.Start(psi);
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>`--install pid task|notask`: runs elevated, from the old (portable) copy.</summary>
    public static void RunInstall(string[] args)
    {
        int i = Array.IndexOf(args, "--install");
        int.TryParse(i + 1 < args.Length ? args[i + 1] : "", out int pid);
        bool task = i + 2 < args.Length && args[i + 2] == "task";
        try
        {
            if (!AppPaths.IsElevated) throw new UnauthorizedAccessException("Installing needs admin rights.");
            if (pid > 0) AppPaths.WaitForExit(pid, 15000);
            string target = AppPaths.ProgramFilesDir;
            AppPaths.CopyFolder(AppPaths.BaseDir, target);
            // Bring PresentMon along if the user had picked one somewhere else.
            var cfg = AppSettings.Load();
            if (File.Exists(cfg.PresentMonPath) && !AppPaths.IsUnder(cfg.PresentMonPath, target))
            {
                Directory.CreateDirectory(Path.Combine(target, "tools"));
                string dest = Path.Combine(target, "tools", Path.GetFileName(cfg.PresentMonPath));
                if (PresentMonDownload.IsTrusted(cfg.PresentMonPath)) { File.Copy(cfg.PresentMonPath, dest, true); cfg.PresentMonPath = dest; cfg.Save(); }
            }
            string exe = Path.Combine(target, "PCMonitor.exe");
            if (task) StartupTask.Run(StartupTask.Script(true, exe, true), true);
            Process.Start(new ProcessStartInfo(exe, "--handover") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            SensorService.LogError("install", e);
            System.Windows.MessageBox.Show("PC Monitor couldn't be installed into Program Files:\n" + e.Message, "PC Monitor");
        }
    }

    /// <summary>A staged update is offered only when its version is strictly newer than this copy.</summary>
    public static bool IsNewer(Version? staged, Version? current) => staged != null && current != null && staged > current;

    public static Version? FileVer(string path)
    {
        try { var v = FileVersionInfo.GetVersionInfo(path); return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart); } catch { return null; }
    }

    /// <summary>
    /// Restart into a staged update: the staged (new) exe is started with `--apply-update`, waits for this copy to exit, copies itself
    /// over the install folder and starts it. For a Program Files install the staged folder is inside the install folder, so it's
    /// admin-only too. Returns false if the UAC prompt was cancelled.
    /// </summary>
    public static bool BeginUpdate()
    {
        if (!UpdateAllowed) return false;
        string staged = Path.Combine(AppPaths.UpdateDir, "PCMonitor.exe");
        if (!File.Exists(staged)) return false;
        try
        {
            var psi = new ProcessStartInfo(staged, $"--apply-update {Environment.ProcessId} \"{AppPaths.BaseDir.TrimEnd('\\')}\"") { UseShellExecute = true };
            if (!AppPaths.CanWrite(AppPaths.BaseDir) && !AppPaths.IsElevated) psi.Verb = "runas";
            Process.Start(psi);
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>
    /// An admin copy outside Program Files must not start a staged update: the staging folder is in LocalAppData, which any
    /// program can write to, so the "update" would inherit admin rights. Such a copy asks to be restarted without admin instead.
    /// </summary>
    public static bool UpdateAllowed => !AppPaths.IsElevated || AppPaths.IsProtectedInstall;

    /// <summary>`--apply-update pid "target dir"`: runs from the staged folder.</summary>
    public static void RunUpdate(string[] args)
    {
        int i = Array.IndexOf(args, "--apply-update");
        int.TryParse(i + 1 < args.Length ? args[i + 1] : "", out int pid);
        string target = i + 2 < args.Length ? args[i + 2] : "";
        try
        {
            if (target.Length == 0 || !File.Exists(Path.Combine(target, "PCMonitor.exe"))) throw new ArgumentException("No PC Monitor install at " + target);
            // An admin-only install only takes updates staged inside itself.
            if (AppPaths.IsUnder(target, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) && !AppPaths.IsUnder(AppPaths.BaseDir, target))
                throw new UnauthorizedAccessException("Updates for a Program Files install must be staged in its own update folder.");
            if (pid > 0) AppPaths.WaitForExit(pid, 15000);
            AppPaths.CopyFolder(AppPaths.BaseDir, target);
            Process.Start(new ProcessStartInfo(Path.Combine(target, "PCMonitor.exe"), "--handover --updated") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            SensorService.LogError("apply update", e);
            System.Windows.MessageBox.Show("The update couldn't be applied:\n" + e.Message, "PC Monitor");
        }
    }

    /// <summary>After an update the new copy removes the staging folder (it can't delete itself while running from it).</summary>
    public static void CleanStaged()
    {
        try
        {
            string staged = Path.Combine(AppPaths.UpdateDir, "PCMonitor.exe");
            if (File.Exists(staged) && !IsNewer(FileVer(staged), FileVer(AppPaths.Exe)))
            {
                Thread.Sleep(1500);
                Directory.Delete(AppPaths.UpdateDir, true);
            }
        }
        catch (Exception e) { SensorService.LogError("clean update", e); }
    }
}

/// <summary>
/// One-click PresentMon: downloads a fixed release from Intel's GitHub into the app's tools folder and only keeps it if
/// it matches that release's published SHA-256, or Windows confirms it carries a valid Intel code signature.
/// </summary>
public static class PresentMonDownload
{
    public const string Version = "2.6.0";
    /// <summary>The digest GitHub lists for PresentMon-2.6.0-x64.exe in the v2.6.0 release.</summary>
    public const string Sha256 = "b2a706bc6ad475749e3b7e3409263aa1e6906d45bdcf993f6dbc0f660188f1af";

    public static bool MatchesPinnedHash(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)).Equals(Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }
    public static string FileName => $"PresentMon-{Version}-x64.exe";
    public static string Url => $"https://github.com/GameTechDev/PresentMon/releases/download/v{Version}/{FileName}";

    public static async Task<string> DownloadAsync(CancellationToken ct = default)
    {
        string dir = AppPaths.ToolsDir;
        if (!AppPaths.CanWrite(dir)) throw new UnauthorizedAccessException("PC Monitor's folder isn't writable. Restart as admin first.");
        string tmp = Path.Combine(dir, FileName + ".download");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PCMonitor");
            using var resp = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentLength > 50_000_000) throw new InvalidDataException("Unexpected download size.");
            await using var fs = File.Create(tmp);
            await resp.Content.CopyToAsync(fs, ct);
        }
        if (!IsTrusted(tmp))
        {
            File.Delete(tmp);
            throw new InvalidDataException("The download didn't match Intel's published file, so it was deleted.");
        }
        string dest = Path.Combine(dir, FileName);
        File.Move(tmp, dest, true);
        return dest;
    }

    /// <summary>The pinned release file, or any file with a valid Authenticode signature (checked by Windows) from Intel Corporation.</summary>
    public static bool IsTrusted(string path)
    {
        if (MatchesPinnedHash(path)) return true;
        try
        {
            if (!Signature.Verify(path)) return false;
#pragma warning disable SYSLIB0057
            var cert = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return cert.Subject.Contains("O=Intel Corporation", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

/// <summary>
/// One-click PawnIO: downloads the official installer from PawnIO's own download link and only runs it if Windows accepts its
/// code signature and the signer is namazso, PawnIO's developer. The installer itself then asks for admin and installs the driver.
/// </summary>
public static class PawnIoSetup
{
    public const string Url = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    public static bool Installed => Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO") != null;

    /// <summary>A valid Authenticode signature (checked by Windows) whose certificate belongs to namazso.eu.</summary>
    public static bool IsTrusted(string path)
    {
        try
        {
            if (!Signature.Verify(path)) return false;
#pragma warning disable SYSLIB0057
            var cert = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return IsPawnIoSigner(cert.Subject);
        }
        catch { return false; }
    }

    public static bool IsPawnIoSigner(string subject)
    {
        var parts = subject.Split(',').Select(p => p.Trim()).ToList();
        return parts.Contains("CN=namazso.eu", StringComparer.OrdinalIgnoreCase) && parts.Contains("O=namazso", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Downloads, checks the signature and runs the installer. True once the PawnIO driver is installed.</summary>
    public static async Task<bool> InstallAsync(CancellationToken ct = default)
    {
        string dir = Path.Combine(Path.GetTempPath(), "PCMonitor-PawnIO-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "PawnIO_setup.exe");
        try
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("PCMonitor");
                using var resp = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentLength > 50_000_000) throw new InvalidDataException("Unexpected download size.");
                await using var fs = File.Create(file);
                await resp.Content.CopyToAsync(fs, ct);
            }
            // Keep the file open, read-only for everyone else, from the check until the installer has started, so it can't be swapped in between.
            using (var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!IsTrusted(file)) throw new InvalidDataException("The download isn't signed by PawnIO's developer, so it wasn't run.");
                var psi = new ProcessStartInfo(file) { UseShellExecute = true };
                if (!AppPaths.IsElevated) psi.Verb = "runas";
                using var p = Process.Start(psi)!;
                await p.WaitForExitAsync(ct);
            }
            // The service can appear a moment after the installer closes.
            for (int i = 0; i < 10 && !Installed; i++) await Task.Delay(500, ct);
            return Installed;
        }
        catch (Win32Exception) { return false; } // UAC prompt cancelled
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}

/// <summary>WinVerifyTrust: does Windows accept this file's code signature?</summary>
static class Signature
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WINTRUST_FILE_INFO { public uint cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    struct WINTRUST_DATA
    {
        public uint cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData; public uint dwUIChoice; public uint fdwRevocationChecks;
        public uint dwUnionChoice; public IntPtr pFile; public uint dwStateAction; public IntPtr hWVTStateData; public IntPtr pwszURLReference;
        public uint dwProvFlags; public uint dwUIContext; public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WINTRUST_DATA data);

    static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public static bool Verify(string path)
    {
        var fi = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fi, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,          // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1,       // WTD_CHOICE_FILE
                pFile = pFile,
                dwStateAction = 1,       // WTD_STATEACTION_VERIFY
            };
            int result = WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
            data.dwStateAction = 2;      // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
            return result == 0;
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
            Marshal.FreeHGlobal(pFile);
        }
    }
}
