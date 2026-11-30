using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace PCMonitor;

/// <summary>Monitor brightness/contrast over DDC/CI (the monitor's own settings, like its buttons).</summary>
public static class Ddc
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Desc; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    delegate bool EnumProc(IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, EnumProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX mi);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMon, out uint n);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMon, uint n, [Out] PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint n, PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, uint v);
    [DllImport("dxva2.dll")] static extern bool GetMonitorContrast(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorContrast(IntPtr h, uint v);

    static IntPtr HMonitorFor(string device)
    {
        IntPtr found = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi) && string.Equals(mi.szDevice, device, StringComparison.OrdinalIgnoreCase)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    static T? With<T>(string device, Func<IntPtr, T?> f)
    {
        var hm = HMonitorFor(device);
        if (hm == IntPtr.Zero || !GetNumberOfPhysicalMonitorsFromHMONITOR(hm, out uint n) || n == 0) return default;
        var arr = new PHYSICAL_MONITOR[n];
        if (!GetPhysicalMonitorsFromHMONITOR(hm, n, arr)) return default;
        try { return f(arr[0].Handle); }
        finally { DestroyPhysicalMonitors(n, arr); }
    }

    /// <summary>(brightness, contrast) as (min, current, max); null when the monitor doesn't answer DDC/CI. Slow: call off the UI thread.</summary>
    public static ((int min, int cur, int max)? bright, (int min, int cur, int max)? contrast) Read(string device) =>
        With(device, h =>
        {
            (int, int, int)? b = GetMonitorBrightness(h, out uint a, out uint c, out uint m) ? ((int)a, (int)c, (int)m) : null;
            (int, int, int)? k = GetMonitorContrast(h, out uint a2, out uint c2, out uint m2) ? ((int)a2, (int)c2, (int)m2) : null;
            return (b, k);
        });

    public static bool SetBrightness(string device, int v) => With(device, h => SetMonitorBrightness(h, (uint)v));
    public static bool SetContrast(string device, int v) => With(device, h => SetMonitorContrast(h, (uint)v));
}
