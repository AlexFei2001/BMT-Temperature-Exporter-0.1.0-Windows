using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace BmtExporter;

record HeightRow(int Roi, string Name, double Height);
record FrontPoint(string Roi, double Height, double Seconds, double? FittedHeight, double? Residual);
record FrontFit(string Status, string Model, double? TimeOriginSeconds, double? Intercept, double? Slope, double? R2,
    double? ApparentVelocityMetresPerSecond, FrontPoint[] Points);

sealed class ResponseFigure(int width, int height)
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private readonly DrawingVisual visual = new();
    private readonly XElement svg = new(Svg + "svg", new XAttribute("width", width), new XAttribute("height", height),
        new XAttribute("viewBox", $"0 0 {width} {height}"), new XAttribute("font-family", "Segoe UI, sans-serif"));
    private DrawingContext? context;
    private static string N(double n) => n.ToString("0.####", CultureInfo.InvariantCulture);

    public void Draw(Action<ResponseFigure> compose)
    {
        using var dc = visual.RenderOpen();
        context = dc;
        Box(0, 0, width, height, Colors.White);
        compose(this);
        context = null;
    }

    public void Box(double x, double y, double w, double h, Color fill)
    {
        context!.DrawRectangle(new SolidColorBrush(fill), null, new Rect(x, y, w, h));
        Add("rect", fill, ("x", x), ("y", y), ("width", w), ("height", h));
    }

    public void Dot(double x, double y, Color fill, double radius = 4)
    {
        context!.DrawEllipse(new SolidColorBrush(fill), new Pen(Brushes.White, .8), new Point(x, y), radius, radius);
        Add("circle", fill, ("cx", x), ("cy", y), ("r", radius));
    }

    public void Line(double x, double y, double x2, double y2, Color stroke)
    {
        context!.DrawLine(new Pen(new SolidColorBrush(stroke), 1.4), new Point(x, y), new Point(x2, y2));
        svg.Add(new XElement(Svg + "line", new XAttribute("stroke", Hex(stroke)), new XAttribute("stroke-width", "1.4"),
            new XAttribute("x1", N(x)), new XAttribute("y1", N(y)), new XAttribute("x2", N(x2)), new XAttribute("y2", N(y2))));
    }

    public void Text(string value, double x, double y, double size = 14)
    {
        context!.DrawText(new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size, Brushes.Black, 1), new Point(x, y - size));
        svg.Add(new XElement(Svg + "text", new XAttribute("x", N(x)), new XAttribute("y", N(y)), new XAttribute("font-size", N(size)), value));
    }

    private void Add(string name, Color color, params (string Name, double Value)[] props) => svg.Add(new XElement(Svg + name,
        new XAttribute("fill", Hex(color)), props.Select(p => new XAttribute(p.Name, N(p.Value)))));
    private static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    public BitmapSource Bitmap(double dpi = 96)
    {
        var image = new RenderTargetBitmap((int)Math.Ceiling(width * dpi / 96), (int)Math.Ceiling(height * dpi / 96),
            dpi, dpi, PixelFormats.Pbgra32);
        image.Render(visual); image.Freeze(); return image;
    }
    public void Save(string stem)
    {
        svg.Save(stem + ".svg");
        MonitorExport.SavePng(stem + ".png", Bitmap(300));
    }
}

static class ResponseFigures
{
    public static (HeightRow[] Rows, bool Physical) Heights(MonitorDocument doc, string group)
    {
        var inputs = doc.Response?.Placements ?? [];
        var selected = doc.Rois.Regions.Select((r, i) => (r, i))
            .Where(p => p.r is not null && inputs.TryGetValue(p.r.Id, out var item) && item.Group == group)
            .Select(p => (p.r, p.i, Place: inputs[p.r.Id])).ToArray();
        if (selected.Length == 0) throw new InvalidDataException("Choose a specimen group with height assignments.");
        bool physical = selected.All(p => p.Place.HeightMetres.HasValue);
        if (!physical && selected.Any(p => p.Place.HeightMetres.HasValue))
            throw new InvalidDataException("Provide physical heights for every ROI in the group, or use order indices throughout.");
        var rows = selected.Select(p => new HeightRow(p.i, p.r.Name, physical ? p.Place.HeightMetres!.Value :
            p.Place.Order ?? throw new InvalidDataException("Every ROI in this group needs a height order."))).OrderBy(r => r.Height).ToArray();
        if (rows.Any(r => !double.IsFinite(r.Height)) || rows.Select(r => r.Height).Distinct().Count() != rows.Length)
            throw new InvalidDataException("Height coordinates must be finite and distinct within a specimen.");
        return (rows, physical);
    }

    public static ResponseFigure Map(MonitorDocument doc, MonitorResult result, string group, MonitorMetric metric,
        MonitorPhase? phase, ResponseScan[] scans)
    {
        var (rows, physical) = Heights(doc, group);
        var m = new MonitorMetrics(doc, result);
        var timed = Enumerable.Range(0, result.Frames.Length).Where(i =>
            m.Clock.Elapsed(i).HasValue && (phase is null || phase.Contains(m.Clock.Elapsed(i)))).ToArray();
        if (timed.Length < 2) throw new InvalidDataException("The selected phase needs at least two usable elapsed times.");
        double[] x = timed.Select(i => m.Clock.Elapsed(i)!.Value).ToArray();
        double[] y = rows.Select(r => r.Height).ToArray();
        var data = rows.Select(row => timed.Select(i => m.Value(metric, i, row.Roi)).ToArray()).ToArray();
        if (!data.SelectMany(row => row).Any(v => v is double n && double.IsFinite(n)))
            throw new InvalidDataException("No values for this metric in the selected group and phase.");
        var values = Enumerable.Range(0, doc.Rois.Regions.Length)
            .Where(j => !string.IsNullOrWhiteSpace(m.Placement(j)?.Group))
            .SelectMany(j => timed.Select(i => m.Value(metric, i, j))).OfType<double>().Where(double.IsFinite).ToArray();
        var intervals = Enumerable.Range(1, x.Length - 1).Select(i => x[i] - x[i - 1]).Order().ToArray();
        double nominal = intervals[(intervals.Length - 1) / 2];
        double hpad = y.Length == 1 ? .5 : (y[^1] - y[0]) / (2 * (y.Length - 1));
        double low = values.Min(), high = values.Max();
        if (MonitorMetrics.ZeroLine(metric)) { high = Math.Max(.001, Math.Max(Math.Abs(low), Math.Abs(high))); low = -high; }
        else if (low == high) { low -= .025; high += .025; }
        double X(double t) => 215 + 830 * (t - x[0] + nominal / 2) / (x[^1] - x[0] + nominal);
        double Y(double h) => 540 - 420 * (h - y[0] + hpad) / (y[^1] - y[0] + 2 * hpad);
        var lookup = timed.Select((frame, i) => (frame, i)).ToDictionary(p => p.frame, p => p.i);
        var fig = new ResponseFigure(1200, 650);
        fig.Draw(f =>
        {
            f.Text($"{group} · {m.Title(metric).Split('|')[0].Trim()}", 25, 34, 24);
            f.Text($"{phase?.Name ?? "Entire experiment"} · {m.Clock.Source.Replace('_', ' ')} · Grey: missing or unsampled", 25, 63);
            f.Text(physical ? "Height (m)" : "Height order", 25, 105);
            f.Box(215, 120, 830, 420, Colors.Gainsboro);
            for (int r = 0; r < rows.Length; r++)
            {
                double lower = r == 0 ? y[0] - hpad : (y[r - 1] + y[r]) / 2;
                double upper = r == rows.Length - 1 ? y[^1] + hpad : (y[r + 1] + y[r]) / 2;
                f.Text($"{rows[r].Name} [{y[r]:G5}]", 20, Y(y[r]) + 4, 12);
                for (int c = 0; c < timed.Length; c++)
                {
                    if (data[r][c] is not double value || !double.IsFinite(value)) continue;
                    double before = c > 0 && timed[c] == timed[c - 1] + 1 && m.Clock.Interval(timed[c]).HasValue
                        ? Math.Min(nominal, x[c] - x[c - 1]) : nominal * .5;
                    double after = c + 1 < timed.Length && timed[c + 1] == timed[c] + 1 && m.Clock.Interval(timed[c + 1]).HasValue
                        ? Math.Min(nominal, x[c + 1] - x[c]) : nominal * .5;
                    double left = X(x[c] - before / 2), right = X(x[c] + after / 2);
                    f.Box(left, Y(upper), right - left, Y(lower) - Y(upper), Ramp((value - low) / (high - low), MonitorMetrics.ZeroLine(metric)));
                }
                foreach (var e in scans.Where(s => s.RoiIndex == rows[r].Roi).SelectMany(s => s.Events))
                {
                    Mark(e.Onset, Colors.Black, 5); Mark(e.Peak, Colors.Goldenrod, 4);
                    if (e.Recovery is int recovery) Mark(recovery, Colors.SeaGreen, 4);
                    void Mark(int frame, Color color, double radius)
                    {
                        if (lookup.TryGetValue(frame, out int c)) f.Dot(X(x[c]), Y(y[r]), color, radius);
                    }
                }
            }
            for (int i = 0; i <= 5; i++)
            {
                double t = x[0] + (x[^1] - x[0]) * i / 5;
                f.Line(X(t), 540, X(t), 546, Colors.Black);
                f.Text(t == 0 ? "0 min" : (t / 60).ToString("0.##", CultureInfo.InvariantCulture), X(t) - 13, 566);
            }
            f.Text("Elapsed time (min)", 570, 598, 16);
            f.Text("Shared scale", 1066, 106, 12);
            for (int i = 0; i < 80; i++) f.Box(1070, 120 + 5.25 * i, 20, 5.25, Ramp(1 - i / 79d, MonitorMetrics.ZeroLine(metric)));
            f.Text($"{high:0.###}", 1097, 132); f.Text($"{low:0.###}", 1097, 540);
            if (MonitorMetrics.ZeroLine(metric)) f.Text("0 °C", 1097, 335);
            if (scans.SelectMany(s => s.Events).Any()) f.Text("Markers: black onset · gold peak · green recovery", 215, 625);
        });
        return fig;
    }

    private static Color Ramp(double t, bool diverging)
    {
        t = Math.Clamp(t, 0, 1);
        Color a = Color.FromRgb(32, 75, 135), b = Color.FromRgb(174, 48, 47);
        if (diverging && t < .5) { b = Colors.White; t *= 2; }
        else if (diverging) { a = Colors.White; t = (t - .5) * 2; }
        else { a = Color.FromRgb(17, 26, 62); b = Color.FromRgb(255, 208, 100); }
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    public static FrontFit Front(MonitorDocument doc, MonitorResult result, string group, MonitorPhase? phase,
        ResponseScan[] scans, bool squareRoot)
    {
        var (rows, physical) = Heights(doc, group);
        var clock = new MonitorMetrics(doc, result).Clock;
        var candidates = rows.Select(row => (Row: row, Events: scans.FirstOrDefault(s => s.RoiIndex == row.Roi)?.Events ?? [])).ToArray();
        var selected = candidates.Where(c => c.Events.Length == 1).ToArray();
        var points = selected.Select(c => new FrontPoint(c.Row.Name, c.Row.Height, clock.Elapsed(c.Events[0].Onset)!.Value, null, null)).ToArray();
        string model = squareRoot ? "height = intercept + slope × sqrt(elapsed seconds since phase start)"
            : "height = intercept + slope × elapsed seconds since origin";
        double? origin = squareRoot ? phase?.StartSeconds : phase?.StartSeconds ?? 0;
        FrontFit No(string why) => new(why, model, origin, null, null, null, null, points);
        if (candidates.Any(c => c.Events.Length > 1)) return No("Ambiguous: more than one event at a height.");
        if (points.Length < 3) return No("Insufficient: need single events at three or more heights.");
        if (selected.Select(c => c.Events[0].Direction).Distinct().Count() != 1) return No("Ambiguous: mixed response polarity.");
        var differences = points.Zip(points.Skip(1), (a, b) => b.Seconds - a.Seconds).ToArray();
        if (!(differences.All(d => d > 0) || differences.All(d => d < 0)))
            return No("Ambiguous: onset times are simultaneous or do not follow a consistent vertical order.");
        if (origin is not double start || points.Any(p => p.Seconds < start)) return No("Select a phase with a known start for the square-root model.");
        var x = points.Select(p => squareRoot ? Math.Sqrt(p.Seconds - start) : p.Seconds - start).ToArray();
        double mx = x.Average(), my = points.Average(p => p.Height);
        double sxx = x.Sum(v => (v - mx) * (v - mx));
        double syy = points.Sum(p => (p.Height - my) * (p.Height - my));
        if (!(sxx > 0) || !(syy > 0)) return No("Insufficient time or height variation.");
        double slope = points.Select((p, i) => (p.Height - my) * (x[i] - mx)).Sum() / sxx;
        double intercept = my - slope * mx;
        var fitted = points.Select((p, i) => p with { FittedHeight = intercept + slope * x[i],
            Residual = p.Height - (intercept + slope * x[i]) }).ToArray();
        double r2 = 1 - fitted.Sum(p => p.Residual!.Value * p.Residual.Value) / syy;
        return new($"Consistent {(slope > 0 ? "upward" : "downward")} sequence", model, origin, intercept, slope, r2,
            physical && !squareRoot && result.UsesCameraTime ? slope : null, fitted);
    }

    public static ResponseFigure FrontPlot(string group, FrontFit fit, bool physical)
    {
        var fig = new ResponseFigure(1000, 590);
        fig.Draw(f =>
        {
            f.Text($"{group} · Apparent thermal-front propagation", 25, 34, 24);
            f.Text(fit.Status + (fit.R2 is double r ? $" · R² {r:F3}" : ""), 25, 65);
            f.Text(fit.Model, 25, 88);
            f.Text(physical ? "Height (m)" : "Height order", 25, 115);
            f.Text("Elapsed onset time (min)", 360, 554);
            if (fit.Points.Length == 0) return;
            double xmin = fit.Points.Min(p => p.Seconds), xmax = fit.Points.Max(p => p.Seconds);
            double[] ys = fit.Points.SelectMany(p => new[] { p.Height, p.FittedHeight ?? p.Height }).ToArray();
            double ymin = ys.Min(), ymax = ys.Max();
            double X(double t) => 105 + 760 * (t - xmin) / Math.Max(1, xmax - xmin);
            double Y(double h) => 490 - 345 * (h - ymin) / Math.Max(.000001, ymax - ymin);
            for (int k = 0; k <= 5; k++)
            {
                double t = xmin + (xmax - xmin) * k / 5, h = ymin + (ymax - ymin) * k / 5;
                f.Line(X(t), 490, X(t), 498, Colors.Black); f.Text($"{t / 60:0.##}", X(t) - 15, 520);
                f.Line(96, Y(h), 865, Y(h), Colors.Gainsboro); f.Text($"{h:0.###}", 25, Y(h) + 4);
            }
            if (fit.Intercept is double a && fit.Slope is double b && fit.TimeOriginSeconds is double origin)
            {
                double Value(double t) => a + b * (fit.Model.Contains("sqrt") ? Math.Sqrt(t - origin) : t - origin);
                for (int k = 1; k <= 60; k++)
                {
                    double before = xmin + (xmax - xmin) * (k - 1) / 60, after = xmin + (xmax - xmin) * k / 60;
                    f.Line(X(before), Y(Value(before)), X(after), Y(Value(after)), Colors.IndianRed);
                }
            }
            foreach (var p in fit.Points) { f.Dot(X(p.Seconds), Y(p.Height), Colors.SteelBlue); f.Text(p.Roi, X(p.Seconds) + 7, Y(p.Height) - 5, 12); }
            if (fit.ApparentVelocityMetresPerSecond is double v) f.Text($"Apparent velocity: {v:G5} m/s", 25, 580);
        });
        return fig;
    }
}
