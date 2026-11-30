using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace PCMonitor;

/// <summary>A 270-degree ring gauge with a big value in the middle.</summary>
public sealed class RingGauge : FrameworkElement
{
    protected override AutomationPeer OnCreateAutomationPeer() => new NamedPeer(this, () => $"{Caption} gauge: {Text}");

    public static readonly DependencyProperty ValueProperty = Reg(nameof(Value), 0.0);
    /// <summary>A short line under the value, e.g. "needs admin" when a reading is locked.</summary>
    public static readonly DependencyProperty NoteProperty = Reg(nameof(Note), "");
    /// <summary>For temperatures: segments are coloured cool → warm → hot by where they sit on the scale. 0 = one colour (RingBrush).</summary>
    public static readonly DependencyProperty RampWarmProperty = Reg(nameof(RampWarm), 0.0);
    public static readonly DependencyProperty RampHotProperty = Reg(nameof(RampHot), 0.0);
    public static readonly DependencyProperty NoteBrushProperty = Reg<Brush>(nameof(NoteBrush), Brushes.Orange);
    public static readonly DependencyProperty MaximumProperty = Reg(nameof(Maximum), 100.0);
    public static readonly DependencyProperty TextProperty = Reg(nameof(Text), "--");
    public static readonly DependencyProperty CaptionProperty = Reg(nameof(Caption), "");
    public static readonly DependencyProperty RingBrushProperty = Reg<Brush>(nameof(RingBrush), Brushes.DeepSkyBlue);
    public static readonly DependencyProperty TrackBrushProperty = Reg<Brush>(nameof(TrackBrush), Brushes.Gray);
    public static readonly DependencyProperty ForegroundProperty = Reg<Brush>(nameof(Foreground), Brushes.White);
    public static readonly DependencyProperty CaptionBrushProperty = Reg<Brush>(nameof(CaptionBrush), Brushes.Gray);

    static DependencyProperty Reg<T>(string name, T def) =>
        DependencyProperty.Register(name, typeof(T), typeof(RingGauge), new FrameworkPropertyMetadata(def, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }
    public double RampWarm { get => (double)GetValue(RampWarmProperty); set => SetValue(RampWarmProperty, value); }
    public double RampHot { get => (double)GetValue(RampHotProperty); set => SetValue(RampHotProperty, value); }

    Color RampColor(double v)
    {
        Color cool = Theme.C("Cool"), warn = Theme.C("Warn"), hot = Theme.C("Hot");
        double warm = RampWarm > 0 ? RampWarm : RampHot * 0.85;
        if (v <= warm * 0.8) return cool;
        if (v <= warm) return Mix(cool, warn, (v - warm * 0.8) / (warm * 0.2));
        if (v <= RampHot) return Mix(warn, hot, (v - warm) / Math.Max(1, RampHot - warm));
        return hot;
    }

    static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }
    public Brush NoteBrush { get => (Brush)GetValue(NoteBrushProperty); set => SetValue(NoteBrushProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    public Brush RingBrush { get => (Brush)GetValue(RingBrushProperty); set => SetValue(RingBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public Brush CaptionBrush { get => (Brush)GetValue(CaptionBrushProperty); set => SetValue(CaptionBrushProperty, value); }

    // Theme brushes can't be dependency-property defaults (they aren't frozen), so set them per instance.
    public RingGauge() { TrackBrush = Theme.B("Track"); Foreground = Theme.B("Fg"); CaptionBrush = Theme.B("Sub"); }

    const double Start = 135, Sweep = 270;
    static readonly FontFamily MonoFace = new("Cascadia Mono, Consolas");

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size < 10) return;
        double thick = Math.Max(4, size * 0.08);
        double r = size / 2 - thick / 2 - size * 0.06;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);

        // Segmented ring, drawn one segment at a time so each lit segment can take its own colour.
        const int segments = 36;
        double segAngle = Sweep / segments;
        bool unknown = string.IsNullOrEmpty(Text) || Text == "--";
        if (unknown) dc.PushOpacity(0.5);
        double frac = unknown || Maximum <= 0 ? 0 : Math.Clamp(Value / Maximum, 0, 1);
        int lit = frac <= 0.002 ? 0 : Math.Max(1, (int)Math.Round(frac * segments));
        var track = new Pen(TrackBrush, thick);
        for (int i = 0; i < segments; i++)
        {
            Pen pen = track;
            if (i < lit)
            {
                var col = RampHot > 0 ? RampColor(Maximum * (i + 0.5) / segments) : (RingBrush as SolidColorBrush)?.Color ?? Colors.DeepSkyBlue;
                if (i == lit - 1) col = Mix(col, Colors.White, 0.22); // the newest segment reads as the needle
                var b = new SolidColorBrush(col); b.Freeze();
                pen = new Pen(b, thick);
            }
            Arc(dc, c, r, Start + i * segAngle, segAngle * 0.7, pen);
        }

        // Outer scale: a tick every 10 %, longer at 0, 50 and 100 %.
        double outer = r + thick / 2 + size * 0.02;
        var tickPen = new Pen(CaptionBrush, Math.Max(1, size * 0.006)) { };
        for (int i = 0; i <= 10; i++)
        {
            double deg = Start + Sweep * i / 10;
            double len = i % 5 == 0 ? size * 0.035 : size * 0.018;
            dc.PushOpacity(i % 5 == 0 ? 0.7 : 0.25);
            dc.DrawLine(tickPen, P(c, outer, deg), P(c, outer + len, deg));
            dc.Pop();
        }

        if (unknown) dc.Pop();
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new Typeface(MonoFace, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var big = new FormattedText(Text ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size * 0.2, unknown ? CaptionBrush : Foreground, dip);
        dc.DrawText(big, new Point(c.X - big.Width / 2, c.Y - big.Height / 2 - size * 0.03));

        if (!string.IsNullOrEmpty(Caption))
        {
            var capFace = new Typeface(MonoFace, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var cap = new FormattedText(Caption, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, capFace, Math.Max(10, size * 0.085), CaptionBrush, dip);
            dc.DrawText(cap, new Point(c.X - cap.Width / 2, c.Y + size * 0.30));
        }
        if (!string.IsNullOrEmpty(Note) && size >= 110)
        {
            var noteFace = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var note = new FormattedText(Note, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, noteFace, Math.Max(10.5, size * 0.07), NoteBrush, dip);
            dc.DrawText(note, new Point(c.X - note.Width / 2, c.Y + size * 0.12));
        }
    }

    static Point P(Point c, double r, double deg)
    {
        double a = deg * Math.PI / 180;
        return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
    }

    static void Arc(DrawingContext dc, Point c, double r, double start, double sweep, Pen pen)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(P(c, r, start), false, false);
            ctx.ArcTo(P(c, r, start + sweep), new Size(r, r), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        dc.DrawGeometry(null, pen, g);
    }
}

/// <summary>Rolling line chart with one or more series sharing a Y axis.</summary>
public sealed class Sparkline : FrameworkElement
{
    protected override AutomationPeer OnCreateAutomationPeer() => new NamedPeer(this, () => System.Windows.Automation.AutomationProperties.GetName(this) is { Length: > 0 } n ? n : "Chart of the last 90 seconds");

    sealed class Series
    {
        public readonly double[] Buf;
        public int Count, Head;
        public Brush Stroke = Brushes.White;
        public bool Fill;
        public Series(int cap) => Buf = new double[cap];
    }

    readonly List<Series> _series = new();
    public int Capacity { get; set; } = 90;
    /// <summary>Fixed top of the Y axis; when null the chart scales to the data.</summary>
    public double? FixedMax { get; set; }
    /// <summary>Smallest Y range when auto-scaling, so a flat line near zero doesn't fill the chart.</summary>
    public double MinRange { get; set; } = 1;
    public Brush GridBrush { get; set; } = Theme.B("ChartGrid");

    public int AddSeries(Color color, bool fill = true)
    {
        _series.Add(new Series(Capacity) { Stroke = new SolidColorBrush(color), Fill = fill });
        return _series.Count - 1;
    }

    public void Push(int series, double? value)
    {
        var s = _series[series];
        s.Buf[s.Head] = value ?? double.NaN;
        s.Head = (s.Head + 1) % s.Buf.Length;
        if (s.Count < s.Buf.Length) s.Count++;
    }

    public void Refresh() => InvalidateVisual();

    IEnumerable<double> Values(Series s)
    {
        for (int i = 0; i < s.Count; i++)
            yield return s.Buf[(s.Head - s.Count + i + s.Buf.Length) % s.Buf.Length];
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;

        var gridPen = new Pen(GridBrush, 1) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };
        for (int i = 1; i <= 3; i++)
        {
            double y = Math.Round(h * i / 4) + 0.5;
            dc.DrawLine(gridPen, new Point(0, y), new Point(w, y));
        }

        double max = FixedMax ?? 0;
        if (FixedMax == null)
        {
            foreach (var s in _series)
                foreach (var v in Values(s))
                    if (!double.IsNaN(v)) max = Math.Max(max, v);
            max = Math.Max(MinRange, max * 1.15);
        }
        if (max <= 0) return;

        double step = w / (Capacity - 1);
        foreach (var s in _series)
        {
            if (s.Count < 2) continue;
            var pts = new List<Point>();
            int i = 0;
            int offset = Capacity - s.Count;
            foreach (var v in Values(s))
            {
                if (!double.IsNaN(v))
                    pts.Add(new Point((offset + i) * step, h - Math.Clamp(v / max, 0, 1) * (h - 2) - 1));
                i++;
            }
            if (pts.Count < 2) continue;

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(pts[0], false, false);
                ctx.PolyLineTo(pts.GetRange(1, pts.Count - 1), true, true);
            }
            line.Freeze();

            if (s.Fill && s.Stroke is SolidColorBrush sb)
            {
                var area = new StreamGeometry();
                using (var ctx = area.Open())
                {
                    ctx.BeginFigure(new Point(pts[0].X, h), true, true);
                    ctx.PolyLineTo(pts, true, true);
                    ctx.LineTo(new Point(pts[^1].X, h), true, true);
                }
                area.Freeze();
                var fill = new LinearGradientBrush(Color.FromArgb(0x40, sb.Color.R, sb.Color.G, sb.Color.B),
                                                   Color.FromArgb(0x00, sb.Color.R, sb.Color.G, sb.Color.B), 90);
                dc.DrawGeometry(fill, null, area);
            }
            dc.DrawGeometry(null, new Pen(s.Stroke, s.Fill ? 1.75 : 1.25) { LineJoin = PenLineJoin.Round }, line);
            // Live head: a dot on the newest reading.
            dc.DrawEllipse(s.Stroke, null, pts[^1], 2.5, 2.5);
        }
    }
}

/// <summary>Time-axis line chart for the History tab: gaps where the app wasn't running, axis labels, hover readout.</summary>
public sealed class HistoryChart : FrameworkElement
{
    protected override AutomationPeer OnCreateAutomationPeer() => new NamedPeer(this, () => System.Windows.Automation.AutomationProperties.GetName(this) is { Length: > 0 } n ? n : "History chart");

    public sealed class Line
    {
        public string Name = "";
        public string Unit = "";
        public Color Color;
        public List<(DateTime t, double v)> Points = new();
    }

    public List<Line> Lines { get; } = new();
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public double? FixedMax { get; set; }
    public Brush TextBrush { get; set; } = Theme.B("Sub");
    public Brush GridBrush { get; set; } = Theme.B("ChartGrid");
    public string EmptyText { get; set; } = "No history yet for this range.";

    double? _hoverX;

    public HistoryChart()
    {
        MouseMove += (_, e) => { _hoverX = e.GetPosition(this).X; InvalidateVisual(); };
        MouseLeave += (_, _) => { _hoverX = null; InvalidateVisual(); };
    }

    public void Refresh() => InvalidateVisual();

    const double Left = 44, Bottom = 22, Top = 6, Right = 8;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // so the whole area gets mouse events
        if (w < 80 || h < 60 || To <= From) return;
        double pw = w - Left - Right, ph = h - Top - Bottom;
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new Typeface("Segoe UI");
        var mono = new Typeface(Theme.Mono, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var monoBold = new Typeface(Theme.Mono, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        FormattedText T(string s, Brush? b = null, double size = 11, Typeface? tf = null) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf ?? face, size, b ?? TextBrush, dip);

        double max = FixedMax ?? Math.Max(1, Lines.SelectMany(l => l.Points).Select(p => p.v).DefaultIfEmpty(0).Max() * 1.1);
        max = NiceCeil(max);
        var gridPen = new Pen(GridBrush, 1) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };
        for (int i = 0; i <= 4; i++)
        {
            double y = Math.Round(Top + ph * i / 4) + 0.5;
            dc.DrawLine(gridPen, new Point(Left, y), new Point(w - Right, y));
            var lbl = T(Fmt0(max * (4 - i) / 4), null, 11, mono);
            dc.DrawText(lbl, new Point(Left - 6 - lbl.Width, y - lbl.Height / 2));
        }

        double span = (To - From).TotalSeconds;
        double X(DateTime t) => Left + (t - From).TotalSeconds / span * pw;
        double Y(double v) => Top + ph - Math.Clamp(v / max, 0, 1) * ph;

        string timeFmt = span > 2 * 86400 ? "ddd HH:mm" : "HH:mm";
        for (int i = 0; i <= 5; i++)
        {
            var t = From.AddSeconds(span * i / 5);
            var lbl = T(t.ToString(timeFmt, CultureInfo.CurrentCulture));
            double x = Math.Clamp(Left + pw * i / 5 - lbl.Width / 2, 0, w - lbl.Width);
            dc.DrawText(lbl, new Point(x, h - Bottom + 5));
        }

        if (!Lines.Any(l => l.Points.Count > 1))
        {
            var e = T(EmptyText, null, 13);
            dc.DrawText(e, new Point(Left + (pw - e.Width) / 2, Top + (ph - e.Height) / 2));
            return;
        }

        // A gap longer than a minute means the app wasn't running: break the line there.
        var gap = TimeSpan.FromSeconds(Math.Max(60, span / pw * 3));
        foreach (var l in Lines)
        {
            if (l.Points.Count < 2) continue;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                bool open = false;
                DateTime prev = DateTime.MinValue;
                foreach (var (t, v) in l.Points)
                {
                    var p = new Point(X(t), Y(v));
                    if (!open || t - prev > gap) { ctx.BeginFigure(p, false, false); open = true; }
                    else ctx.LineTo(p, true, true);
                    prev = t;
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(l.Color), 1.5) { LineJoin = PenLineJoin.Round }, geo);
        }

        // Hover readout
        if (_hoverX is double hx && hx >= Left && hx <= w - Right)
        {
            var t = From.AddSeconds((hx - Left) / pw * span);
            dc.DrawLine(new Pen(Theme.B("ChartCursor"), 1), new Point(hx, Top), new Point(hx, Top + ph));
            var rows = new List<FormattedText> { T(t.ToString(span > 86400 ? "ddd d MMM HH:mm" : "HH:mm:ss", CultureInfo.CurrentCulture), Theme.B("Fg"), 11.5) };
            foreach (var l in Lines)
            {
                if (l.Points.Count == 0) continue;
                var near = Nearest(l.Points, t);
                if (Math.Abs((near.t - t).TotalSeconds) > gap.TotalSeconds) continue;
                rows.Add(T($"{l.Name}  {near.v:0.#}{l.Unit}", new SolidColorBrush(l.Color), 11.5, monoBold));
                dc.DrawEllipse(new SolidColorBrush(l.Color), null, new Point(X(near.t), Y(near.v)), 3, 3);
            }
            double bw = rows.Max(r => r.Width) + 20, bh = rows.Sum(r => r.Height) + 14 + 2;
            double bx = hx + 12 + bw > w ? hx - 12 - bw : hx + 12;
            dc.DrawRoundedRectangle(Theme.B("TipBg"), new Pen(Theme.B("CardBorder"), 1), new Rect(bx, Top + 4, bw, bh), 4, 4);
            double yy = Top + 11;
            for (int i = 0; i < rows.Count; i++)
            {
                dc.DrawText(rows[i], new Point(bx + 10, yy));
                yy += rows[i].Height + (i == 0 ? 2 : 0); // a little air under the time
            }
        }
    }

    static (DateTime t, double v) Nearest(List<(DateTime t, double v)> pts, DateTime t)
    {
        int lo = 0, hi = pts.Count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (pts[mid].t < t) lo = mid; else hi = mid;
        }
        return Math.Abs((pts[lo].t - t).Ticks) < Math.Abs((pts[hi].t - t).Ticks) ? pts[lo] : pts[hi];
    }

    static double NiceCeil(double v)
    {
        if (v <= 0) return 1;
        double mag = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (var m in new[] { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 })
            if (m * mag >= v) return m * mag;
        return 10 * mag;
    }

    static string Fmt0(double v) => v >= 100 ? v.ToString("0") : v >= 10 ? v.ToString("0.#") : v.ToString("0.##");
}

/// <summary>
/// Screen readers see custom-drawn controls as nothing at all; this peer gives them a name (for example
/// "CPU temperature gauge: 58°") so Narrator and NVDA can read the dashboard.
/// </summary>
/// <summary>The Segoe Fluent Icons glyph shown before a sidebar entry.</summary>
public static class NavIcon
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached("Glyph", typeof(string), typeof(NavIcon), new PropertyMetadata(""));
    public static string GetGlyph(DependencyObject o) => (string)o.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject o, string v) => o.SetValue(GlyphProperty, v);
}

public sealed class NamedPeer : FrameworkElementAutomationPeer
{
    readonly Func<string> _name;
    public NamedPeer(FrameworkElement owner, Func<string> name) : base(owner) { _name = name; }
    protected override string GetNameCore() => _name();
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    protected override bool IsContentElementCore() => true;
}
