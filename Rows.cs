using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PCMonitor;

public abstract class Notifier : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T v, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, v)) return;
        field = v;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class SensorRow : Notifier
{
    public bool IsHeader { get; init; }
    public string Id { get; init; } = "";
    public string Hardware { get; init; } = "";
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    string _value = "", _min = "", _max = "";
    public string Value { get => _value; set => Set(ref _value, value, nameof(Value)); }
    public string Min { get => _min; set => Set(ref _min, value, nameof(Min)); }
    public string Max { get => _max; set => Set(ref _max, value, nameof(Max)); }
}

public sealed class ProcRow : Notifier
{
    string _name = "", _pid = "", _cpu = "", _mem = "", _gpu = "", _vram = "";
    Brush _cpuBrush = Brushes.White, _gpuBrush = Brushes.White;
    public string Name { get => _name; set => Set(ref _name, value, nameof(Name)); }
    public string Pid { get => _pid; set => Set(ref _pid, value, nameof(Pid)); }
    public string Cpu { get => _cpu; set => Set(ref _cpu, value, nameof(Cpu)); }
    public string Mem { get => _mem; set => Set(ref _mem, value, nameof(Mem)); }
    public string Gpu { get => _gpu; set => Set(ref _gpu, value, nameof(Gpu)); }
    public string Vram { get => _vram; set => Set(ref _vram, value, nameof(Vram)); }
    public Brush CpuBrush { get => _cpuBrush; set => Set(ref _cpuBrush, value, nameof(CpuBrush)); }
    public Brush GpuBrush { get => _gpuBrush; set => Set(ref _gpuBrush, value, nameof(GpuBrush)); }
}
