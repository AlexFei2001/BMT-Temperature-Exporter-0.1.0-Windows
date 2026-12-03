using System.IO;
using System.Text.RegularExpressions;

namespace BmtExporter;

record ResponsePlacement(Guid? Reference, string Group, int? Order, double? HeightMetres);
enum DetectionMethod { Change, RatePerMinute, BaselineNoise }
enum ResponsePolarity { Either, Cooling, Heating }

record DetectionOptions
{
    public MonitorMetric Metric { get; init; } = MonitorMetric.CorrectedChange;
    public DetectionMethod Method { get; init; }
    public ResponsePolarity Polarity { get; init; }
    public double Threshold { get; init; } = .5;
    public double RecoveryBand { get; init; } = .15;
    public double NoiseMultiplier { get; init; } = 3;
    public int NoiseSamples { get; init; } = 5;
    public int SmoothSamples { get; init; } = 1;
    public int PersistenceSamples { get; init; } = 2;
    public double PersistenceSeconds { get; init; }
}

record ResponseSetup
{
    public Dictionary<Guid, ResponsePlacement> Placements { get; init; } = [];
    public DetectionOptions? Detection { get; init; }

    public static readonly MonitorMetric[] Signals = [MonitorMetric.Mean, MonitorMetric.InitialChange,
        MonitorMetric.LocalContrast, MonitorMetric.CorrectedChange];

    public static Dictionary<Guid, ResponsePlacement> B2(Region[] rois)
    {
        var matches = new Dictionary<(string Group, int Order), Guid>();
        foreach (var roi in rois)
        {
            string key = new(roi.Name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            var m = Regex.Match(key, "^(brick|commonbrick|marble|marbel|highdensitybrick)h([1-6])$");
            if (!m.Success) continue;
            string group = m.Groups[1].Value switch
            {
                "marble" or "marbel" => "Marble", "highdensitybrick" => "High-density Brick", _ => "Common Brick"
            };
            if (!matches.TryAdd((group, int.Parse(m.Groups[2].Value)), roi.Id))
                throw new InvalidDataException("B2 mapping is ambiguous: duplicate material/height names.");
        }
        if (matches.Count != 18 || matches.Values.Distinct().Count() != 18 || matches.ContainsValue(Guid.Empty))
            throw new InvalidDataException("B2 template requires distinct Brick, Marble and High-density Brick ROIs at H1–H6.");
        return matches.ToDictionary(p => p.Value, p => new ResponsePlacement(
            p.Key.Group == "Marble" ? null : matches[("Marble", p.Key.Order)], p.Key.Group, p.Key.Order, null));
    }
}

record ThermalEvent(int RoiIndex, int Onset, int Peak, int? Recovery, int Direction, double Deviation,
    double Threshold, double Baseline, string Status);
record ResponseScan(int RoiIndex, string Status, ThermalEvent[] Events);
record ResponseSample(int Index, double? Seconds, double? Value, bool Continuous);

static class ThermalDetection
{
    public static ResponseScan[] Run(MonitorDocument doc, MonitorResult result, MonitorPhase? phase)
    {
        if (doc.Response?.Detection is not DetectionOptions options) return [];
        if (phase?.StartSeconds is null && (doc.Setup?.Events?.Length ?? 0) > 0)
            return Enumerable.Range(0, doc.Rois.Regions.Length)
                .Select(j => new ResponseScan(j, "Unresolved: select a named experimental phase.", [])).ToArray();
        var metrics = new MonitorMetrics(doc, result);
        return Enumerable.Range(0, doc.Rois.Regions.Length).Select(j =>
        {
            var samples = Enumerable.Range(0, result.Frames.Length)
                .Where(i => phase is null || phase.Contains(metrics.Clock.Elapsed(i)))
                .Select(i => new ResponseSample(i, metrics.Clock.Elapsed(i), metrics.Value(options.Metric, i, j),
                    metrics.Clock.Interval(i).HasValue)).ToArray();
            return Scan(j, samples, options);
        }).ToArray();
    }

    public static ResponseScan Scan(int roi, ResponseSample[] samples, DetectionOptions options)
    {
        if (!ResponseSetup.Signals.Contains(options.Metric) || !Enum.IsDefined(options.Method) || !Enum.IsDefined(options.Polarity) ||
            !(options.Threshold > 0) || !double.IsFinite(options.Threshold) || !(options.RecoveryBand > 0) ||
            !double.IsFinite(options.RecoveryBand) || options.SmoothSamples < 1 || options.PersistenceSamples < 1 ||
            !double.IsFinite(options.PersistenceSeconds) || options.PersistenceSeconds < 0 ||
            (options.Method == DetectionMethod.BaselineNoise && (options.NoiseSamples < 3 ||
                !(options.NoiseMultiplier > 0) || !double.IsFinite(options.NoiseMultiplier))))
            return new(roi, "Unresolved: invalid detector settings.", []);

        static bool Valid(ResponseSample sample) => sample.Seconds is double x && double.IsFinite(x) &&
            sample.Value is double y && double.IsFinite(y);
        bool Adjacent(int i) => i > 0 && Valid(samples[i - 1]) && Valid(samples[i]) &&
            samples[i].Index == samples[i - 1].Index + 1 && samples[i].Continuous &&
            samples[i].Seconds > samples[i - 1].Seconds;
        int n = options.Method == DetectionMethod.BaselineNoise ? options.NoiseSamples : 1;
        if (samples.Length <= n || !Valid(samples[0]) || Enumerable.Range(1, n - 1).Any(i => !Adjacent(i)))
            return new(roi, "Unresolved: insufficient contiguous baseline observations with temperature and time.", []);
        var baselineValues = samples.Take(n).Select(s => s.Value!.Value).ToArray();
        double baseline = baselineValues.Average();
        double threshold = options.Method == DetectionMethod.BaselineNoise
            ? Math.Max(options.Threshold, options.NoiseMultiplier *
                Math.Sqrt(baselineValues.Sum(v => (v - baseline) * (v - baseline)) / (n - 1))) : options.Threshold;
        if (options.Method != DetectionMethod.RatePerMinute && options.RecoveryBand >= threshold)
            return new(roi, "Unresolved: recovery band must be narrower than the effective change threshold.", []);

        var found = new List<ThermalEvent>();
        var tail = new Queue<double>();
        double total = 0, prior = 0, peakValue = 0;
        int candidate = -1, onset = -1, peak = -1, sign = 0, usable = 0;
        bool armed = false, interrupted = false;
        void Record(int? recovery, string status) => found.Add(new(roi, samples[onset].Index,
            samples[peak].Index, recovery is int end ? samples[end].Index : null, sign, peakValue, threshold, baseline, status));
        for (int i = 0; i < samples.Length; i++)
        {
            bool adjacent = Adjacent(i);
            if (!adjacent)
            {
                if (onset >= 0) Record(null, "Unresolved recovery: missing sample or time gap");
                if (i > 0) interrupted = true;
                tail.Clear(); total = 0; onset = candidate = -1; armed = false;
            }
            if (!Valid(samples[i])) continue;
            double current = samples[i].Value!.Value;
            tail.Enqueue(current); total += current;
            if (tail.Count > options.SmoothSamples) total -= tail.Dequeue();
            double smoothed = total / tail.Count, deviation = smoothed - baseline;
            double rate = adjacent ? (smoothed - prior) * 60 / (samples[i].Seconds!.Value - samples[i - 1].Seconds!.Value) : 0;
            prior = smoothed;
            if (Math.Abs(deviation) <= options.RecoveryBand) armed = true;
            if (i < n || !adjacent) continue;
            usable++;
            if (onset >= 0)
            {
                if (sign * deviation > sign * peakValue) { peakValue = deviation; peak = i; }
                if (Math.Abs(deviation) <= options.RecoveryBand)
                { Record(i, "Recovered"); onset = candidate = -1; }
                else if (sign * deviation < -options.RecoveryBand)
                { Record(null, "Unresolved recovery: crossed baseline band between observations"); onset = candidate = -1; armed = false; }
                continue;
            }
            double trigger = options.Method == DetectionMethod.RatePerMinute ? rate : deviation;
            int direction = trigger >= threshold ? 1 : trigger <= -threshold ? -1 : 0;
            if (!armed || direction == 0 || direction * deviation <= options.RecoveryBand ||
                (options.Polarity == ResponsePolarity.Cooling && direction > 0) ||
                (options.Polarity == ResponsePolarity.Heating && direction < 0))
            { candidate = -1; continue; }
            if (candidate < 0 || direction != sign) { candidate = peak = i; sign = direction; peakValue = deviation; }
            if (sign * deviation > sign * peakValue) { peakValue = deviation; peak = i; }
            if (i - candidate + 1 >= options.PersistenceSamples &&
                samples[i].Seconds - samples[candidate].Seconds >= options.PersistenceSeconds)
            { onset = candidate; armed = false; }
        }
        if (onset >= 0) Record(null, "Unresolved recovery: phase or sequence ended");
        return new(roi, found.Count > 0 ? "Detected" :
            usable < Math.Max(1, options.PersistenceSamples) || interrupted || candidate >= 0
                ? "Unresolved: incomplete timing, signal or persistence" : "Not detected", found.ToArray());
    }
}
