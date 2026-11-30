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

public sealed class BenchResult
{
    public DateTime When { get; set; }
    public string App { get; set; } = "";
    public double Seconds { get; set; }
    public int Frames { get; set; }
    public float Avg { get; set; }
    public float Low1 { get; set; }
    public float Low01 { get; set; }
    public float WorstMs { get; set; }
    public int Stutters { get; set; }
    /// <summary>Every frame time of the run (Documents\PCMonitor\Benchmarks); empty for runs before 3.3.</summary>
    public string Csv { get; set; } = "";
}

/// <summary>Benchmark maths and the per-run frame-time CSV.</summary>
public static class BenchMath
{
    /// <summary>Hitches in a run, with the same rule as the live counter (moving median of the last 60 frames).</summary>
    public static int Stutters(IReadOnlyList<float> frames)
    {
        var win = new Queue<float>();
        int n = 0;
        foreach (var ms in frames)
        {
            if (win.Count >= 20)
            {
                var a = win.OrderBy(x => x).ToArray();
                if (FpsMonitor.IsStutter(ms, a[a.Length / 2])) n++;
            }
            win.Enqueue(ms);
            if (win.Count > 60) win.Dequeue();
        }
        return n;
    }

    /// <summary>FPS at evenly spaced percentiles, slowest frames first (point 0 = the worst frame).</summary>
    public static List<float> PercentileCurve(IReadOnlyCollection<float> frames, int points)
    {
        var sorted = frames.Where(f => f > 0).OrderByDescending(f => f).ToArray();
        var res = new List<float>();
        if (sorted.Length == 0) return res;
        for (int i = 0; i < points; i++)
        {
            int idx = (int)Math.Min(sorted.Length - 1, (long)i * sorted.Length / points);
            res.Add(1000f / sorted[idx]);
        }
        return res;
    }

    /// <summary>At most <paramref name="max"/> points, keeping the slowest frame of each group so spikes stay visible.</summary>
    public static List<float> Downsample(List<float> frames, int max)
    {
        if (frames.Count <= max) return frames;
        var res = new List<float>(max);
        double step = frames.Count / (double)max;
        for (int i = 0; i < max; i++)
        {
            int a = (int)(i * step), b = Math.Min(frames.Count, (int)((i + 1) * step));
            float worst = 0;
            for (int k = a; k < b; k++) worst = Math.Max(worst, frames[k]);
            res.Add(worst);
        }
        return res;
    }

    public static void SaveCsv(string path, IReadOnlyList<float> frames)
    {
        var sb = new StringBuilder("frame,ms\n");
        for (int i = 0; i < frames.Count; i++) sb.Append(i + 1).Append(',').Append(frames[i].ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
        File.WriteAllText(path, sb.ToString());
    }

    public static List<float> LoadCsv(string path)
    {
        var res = new List<float>();
        try
        {
            if (!File.Exists(path)) return res;
            foreach (var line in File.ReadLines(path).Skip(1))
            {
                int c = line.IndexOf(',');
                if (c > 0 && float.TryParse(line[(c + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out float ms) && ms > 0) res.Add(ms);
            }
        }
        catch (Exception ignored) { SensorService.LogIgnored("BenchMath.LoadCsv", ignored); }
        return res;
    }
}
