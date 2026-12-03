using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.VisualBasic.FileIO;

namespace BmtExporter;

static class ResponseQa
{
    public static object Run(string output, string session, string archivedCsv)
    {
        Directory.CreateDirectory(output);
        Synthetic(output);
        var doc = JsonSerializer.Deserialize<MonitorDocument>(File.ReadAllText(session), Export.Json)!;
        var rows = ReadArchive(archivedCsv);
        var setup = (doc.Setup ?? new()) with { Statistic = SignalStatistic.Mean };
        doc = doc with { Setup = setup, Hidden = [], Response = new() { Placements = ResponseSetup.B2(doc.Rois.Regions) } };
        var result = Monitoring.Run(doc, new Testo890Reader());
        Require(result.Frames.Length == 80 && result.Outcomes.Length == 18 && rows.Count == 1440, "B2 archive extent");
        var metrics = new MonitorMetrics(doc, result);
        var archiveStart = result.Frames[metrics.Clock.Baseline].Source.Sha256;
        double error = 0, meanError = 0;
        int compared = 0;
        using (var independent = new StreamWriter(Path.Combine(output, "b2-independent-validation.csv")))
        {
            independent.WriteLine("frame,target_roi,reference_roi,archive_corrected_c,studio_corrected_c,error_c");
            for (int j = 0; j < doc.Rois.Regions.Length; j++)
                for (int i = 0; i < result.Frames.Length; i++)
                {
                    var roi = doc.Rois.Regions[j];
                    string hash = result.Frames[i].Source.Sha256;
                    double target = rows[(hash, roi.Id)];
                    meanError = Math.Max(meanError, Math.Abs(target - result.Frames[i].Regions[j].Mean));
                    if (metrics.CorrectionId(j) is not Guid reference) continue;
                    double expected = (target - rows[(archiveStart, roi.Id)]) - (rows[(hash, reference)] - rows[(archiveStart, reference)]);
                    double actual = metrics.Value(MonitorMetric.CorrectedChange, i, j)!.Value;
                    error = Math.Max(error, Math.Abs(actual - expected));
                    independent.WriteLine(string.Join(",", i + 1, roi.Id, reference, Monitoring.N(expected), Monitoring.N(actual), Monitoring.N(actual - expected)));
                    compared++;
                }
        }
        Require(compared == 960 && error < 1e-10 && meanError < 1e-10, "Archive parity");
        var rowsByHeight = ResponseFigures.Heights(doc, "Common Brick");
        Require(!rowsByHeight.Physical && rowsByHeight.Rows.Select(r => r.Height).SequenceEqual(new double[] { 1, 2, 3, 4, 5, 6 }), "B2 index ordering");
        Require(MonitorPlot.Series(doc, result, MonitorMetric.CorrectedChange, complete: true).Length == 12, "All mapped B2 curves");
        using (var writer = new StreamWriter(Path.Combine(output, "b2-monitoring.csv"))) Monitoring.Csv(writer, doc, result);
        File.WriteAllText(Path.Combine(output, "b2-configured-session.json"), JsonSerializer.Serialize(doc, Export.Json));
        MonitorExport.SavePng(Path.Combine(output, "b2-corrected-curves.png"),
            MonitorPlot.Draw(doc, result, MonitorMetric.CorrectedChange, complete: true));
        var serialized = JsonSerializer.Deserialize<MonitorDocument>(JsonSerializer.Serialize(doc, Export.Json), Export.Json)!;
        Require(serialized.Response.Placements.Count == 18 &&
            serialized.Response.Placements.All(pair => pair.Value == doc.Response.Placements[pair.Key]), "Mapping round trip");
        if (metrics.Clock.Elapsed(1).HasValue)
        {
            var fig = ResponseFigures.Map(doc, result, "Common Brick", MonitorMetric.CorrectedChange, null, []);
            fig.Save(Path.Combine(output, "b2-index-map"));
            ResponseFigures.Map(doc, result, "High-density Brick", MonitorMetric.CorrectedChange, null, [])
                .Save(Path.Combine(output, "b2-high-density-index-map"));
            ResponseExport.MapCsv(output, doc, result, null, "Common Brick", MonitorMetric.CorrectedChange);
            Require(fig.Bitmap(300).PixelWidth == 3750 &&
                XDocument.Load(Path.Combine(output, "b2-index-map.svg")).Root!.Name.LocalName == "svg", "PNG/SVG validation");
        }
        var rebound = doc with { Setup = setup with { BaselineFrameSha256 = result.Frames[4].Source.Sha256 } };
        Require(new MonitorMetrics(rebound, result).Value(MonitorMetric.CorrectedChange, 4, 0) == 0, "Selectable baseline");
        return new { passed = true, frames = 80, rois = 18, correctedComparisons = compared, maxCorrectedErrorC = error,
            maxOriginalMeanErrorC = meanError, timeSource = metrics.Clock.Source,
            appliedReconstructionSeconds = metrics.Clock.Source == "reconstructed_filename_order" ? setup.SamplingSeconds : null,
            minUsedIntervalSeconds = Enumerable.Range(1, result.Frames.Length - 1).Select(metrics.Clock.Interval).OfType<double>().DefaultIfEmpty().Min(),
            maxUsedIntervalSeconds = Enumerable.Range(1, result.Frames.Length - 1).Select(metrics.Clock.Interval).OfType<double>().DefaultIfEmpty().Max(),
            synthetic = "onset, peak, recovery, noise, smoothing, rate, polarity, irregular timing, gaps, persistence, height order and front fit" };
    }

    private static Dictionary<(string, Guid), double> ReadArchive(string path)
    {
        using var parser = new TextFieldParser(path) { Delimiters = [","] };
        string[] header = parser.ReadFields()!;
        int hash = Array.IndexOf(header, "source_sha256"), id = Array.IndexOf(header, "roi_id"), mean = Array.IndexOf(header, "mean_c");
        var values = new Dictionary<(string, Guid), double>();
        while (!parser.EndOfData)
        {
            string[] row = parser.ReadFields()!;
            values.Add((row[hash], Guid.Parse(row[id])), double.Parse(row[mean], CultureInfo.InvariantCulture));
        }
        return values;
    }

    private static void Synthetic(string output)
    {
        ResponseSample[] Samples(double?[] signal, double?[]? seconds = null) =>
            signal.Select((v, i) => new ResponseSample(i, seconds is null ? 10 * i : seconds[i], v, i > 0)).ToArray();
        var input = Samples([0, .02, -.02, -.8, -1.4, -1.6, -.4, -.05, 0], [0, 7, 17, 26, 42, 48, 61, 69, 82]);
        var options = new DetectionOptions { Threshold = .6, RecoveryBand = .1, PersistenceSamples = 2,
            PersistenceSeconds = 12, Polarity = ResponsePolarity.Cooling };
        var e = ThermalDetection.Scan(0, input, options).Events.Single();
        Require(e.Onset == 3 && e.Peak == 5 && e.Recovery == 7 && e.Deviation == -1.6, "Irregular onset / peak / recovery");
        Require(ThermalDetection.Scan(0, input, options with { Threshold = 1.5 }).Events.Length == 0, "Threshold stability");
        Require(ThermalDetection.Scan(0, input, options with { Polarity = ResponsePolarity.Heating }).Events.Length == 0, "Polarity");
        Require(ThermalDetection.Scan(0, input, options with { Method = DetectionMethod.BaselineNoise, NoiseSamples = 3 })
            .Events.Single().Onset == 3, "Noise-adjusted onset");
        Require(ThermalDetection.Scan(0, Samples([0, .02, -.01, .05, -.04]), options with
            { Method = DetectionMethod.BaselineNoise, NoiseSamples = 3 }).Events.Length == 0, "Noise-only sequence");
        Require(ThermalDetection.Scan(0, input, options with { SmoothSamples = 2 }).Events.Single().Onset == 4, "Trailing smoothing");
        Require(ThermalDetection.Scan(0, input, options with { Method = DetectionMethod.RatePerMinute,
            Threshold = 1.5 }).Events.Single().Onset == 3, "Rate detector using measured spacing");
        var gap = input.Select((s, i) => i == 6 ? s with { Seconds = null } : s).ToArray();
        Require(ThermalDetection.Scan(0, gap, options).Events.Single().Recovery is null, "Unknown recovery after missing time");
        var missing = Samples([0, 0, null, -1, -2, -2, 0]);
        Require(ThermalDetection.Scan(0, missing, options).Events.Length == 0, "No inferred onset across missing data");

        var rois = Enumerable.Range(1, 3).Select(i => new Region(Guid.NewGuid(), $"H{i}", RegionKind.Point, [new(0, 0)])).ToArray();
        var origin = new DateTime(2026, 11, 20, 12, 0, 0);
        var sources = Enumerable.Range(0, 5).Select(i => new SessionFrame($"{i}.bmt", $"synthetic-{i}", origin.AddSeconds(10 * i))).ToArray();
        var doc = new MonitorDocument(1, sources, new(1, sources[0].Sha256, 1, 1, rois), null, null)
        {
            Response = new() { Placements = rois.Select((r, i) => (r.Id, i)).ToDictionary(p => p.Id,
                p => new ResponsePlacement(null, "group", 3 - p.i, (p.i + 1) * .1)) }
        };
        var result = new MonitorResult(true, sources.Select(s => new FrameStats(s,
            [new(1, 20, 20, 20, 0), new(1, 20, 20, 20, 0), new(1, 20, 20, 20, 0)], null, "")).ToArray(),
            [], [new(5, 1, ""), new(5, 1, ""), new(5, 1, "")]);
        ResponseScan[] scans = [.. rois.Select((_, i) => new ResponseScan(i, "Detected",
            [new(i, i + 1, i + 1, null, -1, -1, .6, 0, "Unresolved recovery")]))];
        var fit = ResponseFigures.Front(doc, result, "group", null, scans, false);
        Require(Math.Abs(fit.ApparentVelocityMetresPerSecond!.Value - .01) < 1e-12 && fit.R2 == 1, "Physical linear-front fit");
        ResponseFigures.FrontPlot("Synthetic fixture", fit, true).Save(Path.Combine(output, "synthetic-apparent-front"));
        Require(ResponseFigures.Front(doc, result, "group", new("Heating", 0, null), scans, true).Slope is not null,
            "Square-root fit with phase origin");
        var ambiguous = scans.Select((s, i) => i == 1 ? s with { Events = [s.Events[0] with { Onset = 1 }] } : s).ToArray();
        Require(ResponseFigures.Front(doc, result, "group", null, ambiguous, false).Slope is null, "Reject simultaneous onsets");
        var withDetector = doc with { Response = doc.Response with { Detection = options with { Metric = MonitorMetric.Mean } } };
        var bounded = withDetector with { Setup = new() { Events = [new(0, "Heating"), new(20, "Cooling")] } };
        Require(ThermalDetection.Run(bounded, result, null).All(s => s.Status.Contains("select a named")) &&
            ThermalDetection.Run(bounded, result, new("Heating", 0, 20)).All(s => s.Events.Length == 0),
            "Phase selection stops cross-condition detection");
        string fixtures = Directory.CreateDirectory(Path.Combine(output, "synthetic-events")).FullName;
        var recovered = scans.Select((s, i) => i == 0 ? s with
            { Events = [s.Events[0] with { Recovery = 4, Status = "Recovered" }] } : s).ToArray();
        ResponseExport.Events(fixtures, withDetector, result, null, recovered);
        Require(File.ReadAllLines(Path.Combine(fixtures, "thermal-events.csv"))[1].Contains(",10,10,40,30,"),
            "Event CSV times and duration");
        MonitorExport.SavePng(Path.Combine(fixtures, "annotated-chart.png"),
            MonitorPlot.Draw(withDetector, result, responses: recovered, shadeResponses: true));
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
