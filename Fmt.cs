using System.Globalization;
using LibreHardwareMonitor.Hardware;

namespace PCMonitor;

public static class Fmt
{
    const string Dash = "--";

    /// <summary>Show temperatures in Fahrenheit. Readings, history and thresholds stay in Celsius.</summary>
    public static bool Fahrenheit;
    public static float Conv(float c) => Fahrenheit ? c * 9 / 5 + 32 : c;
    public static string Unit => Fahrenheit ? "°F" : "°C";
    public static string Temp(float? v) => v is float f ? $"{Conv(f):0} {Unit}" : Dash;
    /// <summary>Short form for tight spots: 72°.</summary>
    public static string Deg(float? v) => v is float f ? $"{Conv(f):0}°" : Dash;
    public static string Pct(float? v) => v is float f ? $"{f:0}%" : Dash;
    public static string Watts(float? v) => v is float f ? $"{f:0.0} W" : Dash;
    public static string Rpm(float? v) => v is float f ? $"{f:N0} RPM" : Dash;
    public static string Ghz(float? mhz) => mhz is float f ? (f >= 1000 ? $"{f / 1000:0.00} GHz" : $"{f:0} MHz") : Dash;
    public static string Mhz(float? mhz) => mhz is float f ? $"{f:N0} MHz" : Dash;

    public static string Rate(float? bytesPerSec)
    {
        if (bytesPerSec is not float b) return Dash;
        if (b < 1024) return $"{b:0} B/s";
        if (b < 1024 * 1024) return $"{b / 1024:0.0} KB/s";
        if (b < 1024 * 1024 * 1024) return $"{b / 1024 / 1024:0.00} MB/s";
        return $"{b / 1024 / 1024 / 1024:0.00} GB/s";
    }

    public static string Bytes(double b)
    {
        if (b < 1024) return $"{b:0} B";
        if (b < 1024 * 1024) return $"{b / 1024:0} KB";
        if (b < 1024L * 1024 * 1024) return $"{b / 1024 / 1024:0} MB";
        if (b < 1024L * 1024 * 1024 * 1024) return $"{b / 1024 / 1024 / 1024:0.0} GB";
        return $"{b / 1024 / 1024 / 1024 / 1024:0.00} TB";
    }

    public static string Gb(float? gb) => gb is float g ? (g >= 1024 ? $"{g / 1024:0.00} TB" : $"{g:N0} GB") : Dash;
    public static string Ms(float? ms) => ms is float m ? $"{m:0} ms" : Dash;

    /// <summary>Formats any LibreHardwareMonitor sensor value with its unit.</summary>
    public static string Sensor(SensorType t, float? v)
    {
        if (v is not float f) return Dash;
        return t switch
        {
            SensorType.Temperature => $"{Conv(f):0.0} {Unit}",
            SensorType.Load or SensorType.Control or SensorType.Level or SensorType.Humidity => $"{f:0.0} %",
            SensorType.Clock => $"{f:N0} MHz",
            SensorType.Power => $"{f:0.0} W",
            SensorType.Voltage => $"{f:0.000} V",
            SensorType.Current => $"{f:0.00} A",
            SensorType.Fan => $"{f:N0} RPM",
            SensorType.Flow => $"{f:0.0} L/h",
            // Most Data sensors are GB; some (GPU memory in newer library builds) are raw bytes.
            SensorType.Data => f > 1e7f ? Bytes(f) : $"{f:0.00} GB",
            SensorType.Factor => f.ToString("N0", CultureInfo.CurrentCulture),
            SensorType.Throughput => Rate(f),
            SensorType.Frequency => $"{f:N0} Hz",
            SensorType.Energy => $"{f:N0} mWh",
            SensorType.TimeSpan => $"{f:N0} s",
            _ => f.ToString("0.###", CultureInfo.CurrentCulture),
        };
    }
}
