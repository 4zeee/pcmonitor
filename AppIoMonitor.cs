using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Forms = System.Windows.Forms;

namespace PCMonitor;

// ============================================================ per-app I/O

/// <summary>
/// Network and disk bytes per process from the kernel's own event tracing (ETW), the same source
/// Resource Monitor uses. Needs admin. Counts TCP and UDP (games mostly use UDP).
/// </summary>
public sealed class AppIoMonitor : IDisposable
{
    TraceEventSession? _session;
    readonly ConcurrentDictionary<int, long[]> _acc = new(); // pid -> [netDown, netUp, diskRead, diskWrite]
    Dictionary<int, long[]> _rates = new();
    long _lastTick = Environment.TickCount64;
    public string? Error { get; private set; }
    public bool Running => _session != null;

    public void Start()
    {
        if (_session != null) return;
        try
        {
            _session = new TraceEventSession("PCMonitorKernelIO") { StopOnDispose = true };
            _session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.DiskIO);
            var k = _session.Source.Kernel;
            void Add(int pid, int i, long n) { if (pid > 0 && n > 0) { var a = _acc.GetOrAdd(pid, _ => new long[4]); Interlocked.Add(ref a[i], n); } }
            k.TcpIpRecv += d => Add(d.ProcessID, 0, d.size); k.TcpIpRecvIPV6 += d => Add(d.ProcessID, 0, d.size);
            k.UdpIpRecv += d => Add(d.ProcessID, 0, d.size); k.UdpIpRecvIPV6 += d => Add(d.ProcessID, 0, d.size);
            k.TcpIpSend += d => Add(d.ProcessID, 1, d.size); k.TcpIpSendIPV6 += d => Add(d.ProcessID, 1, d.size);
            k.UdpIpSend += d => Add(d.ProcessID, 1, d.size); k.UdpIpSendIPV6 += d => Add(d.ProcessID, 1, d.size);
            k.DiskIORead += d => Add(d.ProcessID, 2, d.TransferSize);
            k.DiskIOWrite += d => Add(d.ProcessID, 3, d.TransferSize);
            var src = _session.Source;
            new Thread(() => { try { src.Process(); } catch (Exception e) { Error = e.Message; } }) { IsBackground = true, Name = "etw-io" }.Start();
            Error = null;
        }
        catch (Exception e) { Error = e is UnauthorizedAccessException ? "needs admin rights" : e.Message; Stop(); }
    }

    /// <summary>Bytes per second per pid since the last call.</summary>
    public Dictionary<int, long[]> Sample()
    {
        long now = Environment.TickCount64;
        double secs = Math.Max(0.5, (now - _lastTick) / 1000.0);
        _lastTick = now;
        var r = new Dictionary<int, long[]>();
        foreach (var (pid, a) in _acc)
        {
            var v = new long[4];
            for (int i = 0; i < 4; i++) v[i] = (long)(Interlocked.Exchange(ref a[i], 0) / secs);
            if (v.Any(x => x > 0)) r[pid] = v;
        }
        return _rates = r;
    }

    public void Stop() { try { _session?.Dispose(); } catch (Exception ignored) { SensorService.LogIgnored("MainWindow.BenchmarksAndUpdates.cs:77", ignored); } _session = null; }
    public void Dispose() => Stop();
}
