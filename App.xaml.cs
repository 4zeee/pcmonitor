using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Threading;
using System.Windows;

namespace PCMonitor;

public partial class App : Application
{
    const string MutexName = @"Local\PCMonitor.SingleInstance";
    const string ActivateName = @"Local\PCMonitor.Activate";

    // Theme brushes must exist before App.xaml's styles look them up, and must not be frozen: see Theme.Install.
    public App() { Theme.Install(Resources); }

    static Mutex? _single;
    static EventWaitHandle? _activate;
    /// <summary>A "show the window" request arrived before the window had loaded (started from the tray task by a shortcut).</summary>
    public static bool ShowPending;

    protected override void OnStartup(StartupEventArgs e)
    {
        var cfg = AppSettings.Load();
        int ti = Array.IndexOf(e.Args, "--theme");
        if (ti >= 0 && ti + 1 < e.Args.Length) Theme.Forced = e.Args[ti + 1];
        Theme.Apply(cfg.Theme, cfg.Accent);
        int st = Array.IndexOf(e.Args, "--selftest");
        if (st >= 0 && st + 1 < e.Args.Length) { int fails = SelfTest.Run(e.Args[st + 1]); Environment.ExitCode = fails == 0 ? 0 : 1; Shutdown(Environment.ExitCode); return; }

        if (Array.IndexOf(e.Args, "--install") >= 0) { Installer.RunInstall(e.Args); Shutdown(); return; }
        // Release tooling: `--gen-signing-key path` once, then `--sign file keyfile` for every release (see publish.ps1).
        int gk = Array.IndexOf(e.Args, "--gen-signing-key");
        int sg = Array.IndexOf(e.Args, "--sign");
        if (gk >= 0 || sg >= 0)
        {
            try
            {
                if (gk >= 0 && gk + 1 < e.Args.Length) UpdateSigning.GenerateKey(e.Args[gk + 1]);
                else if (sg >= 0 && sg + 2 < e.Args.Length) UpdateSigning.Sign(e.Args[sg + 1], e.Args[sg + 2]);
                else throw new ArgumentException("usage: --gen-signing-key path | --sign file keyfile");
                Environment.ExitCode = 0;
            }
            catch (Exception ex) { SensorService.LogError("signing", ex); Environment.ExitCode = 1; }
            Shutdown(Environment.ExitCode);
            return;
        }
        if (Array.IndexOf(e.Args, "--apply-update") >= 0) { Installer.RunUpdate(e.Args); Shutdown(); return; }
        if (Array.IndexOf(e.Args, "--updated") >= 0) System.Threading.Tasks.Task.Run(Installer.CleanStaged);

        if (Array.IndexOf(e.Args, "--screenshot") >= 0 || Array.IndexOf(e.Args, "--dump") >= 0) { base.OnStartup(e); return; }

        // "Restart as admin" passes --handover so the new copy waits for the old one to exit.
        var wait = Array.IndexOf(e.Args, "--handover") >= 0 ? TimeSpan.FromSeconds(6) : TimeSpan.Zero;
        bool owned = false;
        try
        {
            _single = new Mutex(false, MutexName);
            try { owned = _single.WaitOne(wait); }
            catch (AbandonedMutexException) { owned = true; }
        }
        catch (UnauthorizedAccessException) { /* held by an elevated copy */ }

        // Opened from a shortcut without admin, but the startup task runs this same exe as admin: start it through the task
        // (no UAC prompt) and hand over to it, so the icon opens the app with every sensor.
        if (owned && !AppPaths.IsElevated && wait == TimeSpan.Zero && Array.IndexOf(e.Args, "--tray") < 0 && AdminTaskForThisExe())
        {
            _single!.ReleaseMutex();
            if (StartupTask.StartNow() && SignalRunning(TimeSpan.FromSeconds(10))) { Shutdown(); return; }
            try { owned = _single.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
        }

        if (!owned)
        {
            // Already running (probably hidden in the tray): ask that copy to show its window.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ActivateName);
                ev.Set();
            }
            catch (Exception ignored) { SensorService.LogIgnored("App.xaml.cs:55", ignored); }
            Shutdown();
            return;
        }

        // Let a copy at a lower integrity level (non-admin launch) signal this one too.
        _activate = CreateActivateEvent();
        var listen = _activate;
        var t = new Thread(() =>
        {
            while (listen.WaitOne())
                Dispatcher.InvokeAsync(() =>
                {
                    if (MainWindow is MainWindow { IsLoaded: true } w) w.ShowFromTray();
                    else ShowPending = true;
                });
        }) { IsBackground = true, Name = "activate-listener" };
        t.Start();

        base.OnStartup(e);
    }

    static bool AdminTaskForThisExe()
    {
        try
        {
            return StartupTask.Query() is { elevated: true } t
                && string.Equals(System.IO.Path.GetFullPath(t.exe), System.IO.Path.GetFullPath(AppPaths.Exe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.IOException) { return false; }
    }

    /// <summary>Waits for the running copy's activate event and signals it.</summary>
    static bool SignalRunning(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            try { using var ev = EventWaitHandle.OpenExisting(ActivateName); ev.Set(); return true; }
            catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(150); }
            catch (UnauthorizedAccessException) { Thread.Sleep(150); }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr sd, IntPtr size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeWaitHandle CreateEvent(ref SECURITY_ATTRIBUTES sa, bool manualReset, bool initialState, string name);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);

    /// <summary>
    /// Named event the second launch signals to bring this copy's window up. The DACL lets this user
    /// SYNCHRONIZE | EVENT_MODIFY_STATE, and the medium mandatory label (no-write-up) lets a
    /// non-elevated launch signal it when this copy runs elevated from the startup task.
    /// </summary>
    static EventWaitHandle CreateActivateEvent()
    {
        try
        {
            string sid = WindowsIdentity.GetCurrent().User!.Value;
            string sddl = $"D:(A;;0x100002;;;{sid})(A;;GA;;;SY)(A;;GA;;;BA)S:(ML;;NW;;;ME)";
            if (ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out IntPtr sd, IntPtr.Zero))
            {
                try
                {
                    var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
                    var handle = CreateEvent(ref sa, false, false, ActivateName);
                    if (!handle.IsInvalid) return new EventWaitHandle(false, EventResetMode.AutoReset) { SafeWaitHandle = handle };
                }
                finally { LocalFree(sd); }
            }
        }
        catch (Exception ignored) { SensorService.LogIgnored("App.xaml.cs:104", ignored); }
        return new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName);
    }
}
