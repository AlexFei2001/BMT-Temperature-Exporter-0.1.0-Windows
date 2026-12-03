using Microsoft.Win32;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace BmtExporter;

sealed class ResponseWindow : Window
{
    private sealed record Choice(Guid? Id, string Name);
    private sealed class Row(Region roi, ResponsePlacement? saved)
    {
        public Guid Id => roi.Id;
        public string Name => roi.Name;
        public Guid? Reference { get; set; } = saved?.Reference;
        public string Group { get; set; } = saved?.Group ?? "";
        public int? Order { get; set; } = saved?.Order;
        public double? Height { get; set; } = saved?.HeightMetres;
    }

    public ResponseSetup Output { get; private set; }
    public ResponseWindow(MonitorDocument doc)
    {
        Output = doc.Response ?? new();
        Title = "Thermal response configuration"; Width = 990; Height = 680;
        var root = new DockPanel { Margin = new Thickness(10) };
        var bottom = new StackPanel();
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var buttons = new WrapPanel();
        bottom.Children.Add(status); bottom.Children.Add(buttons);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        var tabs = new TabControl(); root.Children.Add(tabs); Content = root;
        var grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            ItemsSource = Rows(Output.Placements) };
        Row[] Rows(Dictionary<Guid, ResponsePlacement> saved) => doc.Rois.Regions.Where(r => r is not null)
            .Select(r => new Row(r, saved.GetValueOrDefault(r.Id))).ToArray();
        grid.Columns.Add(new DataGridTextColumn { Header = "Target ROI", Binding = new Binding(nameof(Row.Name)), IsReadOnly = true });
        grid.Columns.Add(new DataGridComboBoxColumn { Header = "Correction reference", Width = 225,
            ItemsSource = new[] { new Choice(null, "None") }.Concat(doc.Rois.Regions.Select(r => new Choice(r.Id, r.ToString()))).ToArray(),
            DisplayMemberPath = nameof(Choice.Name), SelectedValuePath = nameof(Choice.Id),
            SelectedValueBinding = new Binding(nameof(Row.Reference)) { Mode = BindingMode.TwoWay } });
        GridColumn("Material or specimen", nameof(Row.Group), 185);
        GridColumn("Height order", nameof(Row.Order), 100);
        GridColumn("Height (m)", nameof(Row.Height), 100);
        void GridColumn(string header, string field, int width) => grid.Columns.Add(new DataGridTextColumn
            { Header = header, Binding = new Binding(field), Width = width });
        var geometry = new DockPanel();
        var template = new WrapPanel();
        RegionEditor.Add(template, "Apply B2 H1–H6 template", () => Safe(() =>
        {
            grid.ItemsSource = Rows(ResponseSetup.B2(doc.Rois.Regions));
            status.Text = "Matched same-height marble references. Height order is H1–H6, independent of physical distance.";
        }));
        template.Children.Add(new TextBlock { Text = "Temperature baseline comes from Analysis settings → Time & baseline.",
            Margin = new Thickness(8) });
        DockPanel.SetDock(template, Dock.Top); geometry.Children.Add(template); geometry.Children.Add(grid);
        tabs.Items.Add(new TabItem { Header = "ROI references and heights", Content = geometry });

        var detector = new StackPanel { Margin = new Thickness(8) };
        tabs.Items.Add(new TabItem { Header = "Event detection", Content = new ScrollViewer { Content = detector } });
        var o = Output.Detection ?? new DetectionOptions();
        var active = new CheckBox { Content = "Enable thermal event detection", IsChecked = Output.Detection is not null };
        detector.Children.Add(active);
        var signal = Drop("Signal", ResponseSetup.Signals, o.Metric);
        var method = Drop("Detection method", Enum.GetValues<DetectionMethod>(), o.Method);
        var polarity = Drop("Response polarity", Enum.GetValues<ResponsePolarity>(), o.Polarity);
        var threshold = Field("Minimum threshold (°C, or °C/min in rate mode)", o.Threshold);
        var band = Field("Baseline recovery band, ± °C", o.RecoveryBand);
        var noise = Field("Noise mode: initial baseline observations", o.NoiseSamples);
        var multiplier = Field("Noise mode: baseline SD multiplier", o.NoiseMultiplier);
        var smooth = Field("Trailing smoothing observations (1 = raw)", o.SmoothSamples);
        var count = Field("Minimum consecutive threshold observations", o.PersistenceSamples);
        var duration = Field("Minimum threshold persistence in seconds", o.PersistenceSeconds);
        detector.Children.Add(new TextBlock { Text = "Use Analysis settings to enter known heating, water or drying boundaries and maximum frame gap. " +
            "Select a phase for detection when boundaries are defined. A detected response is thermal evidence.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) });
        ComboBox Drop<T>(string label, T[] values, T selected) => AddField(label,
            new ComboBox { ItemsSource = values, SelectedItem = selected, Width = 260 });
        TextBox Field(string label, double value) => AddField(label,
            new TextBox { Width = 100, Text = value.ToString("R", CultureInfo.InvariantCulture) });
        T AddField<T>(string label, T control) where T : Control
        {
            var line = new WrapPanel { Margin = new Thickness(0, 3, 0, 3) };
            line.Children.Add(new TextBlock { Text = label, Width = 350 }); line.Children.Add(control);
            detector.Children.Add(line); return control;
        }
        double Read(TextBox field, double min, bool inclusive = false)
        {
            if (!MonitorSetup.Number(field.Text, out double value) || (inclusive ? value < min : value <= min))
                throw new InvalidDataException("Check the detector values. Use decimal points and positive thresholds.");
            return value;
        }
        int Count(TextBox field, int min) => int.TryParse(field.Text, out int value) && value >= min
            ? value : throw new InvalidDataException("Observation counts must be whole numbers.");
        void Safe(Action action) { try { action(); } catch (Exception ex) { status.Text = ex.Message; } }
        RegionEditor.Add(buttons, "Apply response settings", () => Safe(() =>
        {
            if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true))
                throw new InvalidDataException("Check the ROI reference and height fields.");
            var rows = ((Row[])grid.ItemsSource).Where(r => r.Reference.HasValue || !string.IsNullOrWhiteSpace(r.Group)).ToArray();
            if (rows.Any(r => r.Reference == r.Id))
                throw new InvalidDataException("Choose a different ROI as the correction reference.");
            var map = rows.ToDictionary(r => r.Id, r => new ResponsePlacement(r.Reference, r.Group.Trim(), r.Order, r.Height));
            var updated = new ResponseSetup { Placements = map };
            foreach (string group in map.Values.Select(p => p.Group).Where(g => g.Length > 0).Distinct())
                ResponseFigures.Heights(doc with { Response = updated }, group);
            DetectionOptions? options = active.IsChecked == true ? new DetectionOptions
            {
                Metric = (MonitorMetric)signal.SelectedItem, Method = (DetectionMethod)method.SelectedItem,
                Polarity = (ResponsePolarity)polarity.SelectedItem, Threshold = Read(threshold, 0), RecoveryBand = Read(band, 0),
                NoiseMultiplier = Read(multiplier, 0), NoiseSamples = Count(noise, 3), SmoothSamples = Count(smooth, 1),
                PersistenceSamples = Count(count, 1), PersistenceSeconds = Read(duration, 0, inclusive: true)
            } : null;
            Output = updated with { Detection = options };
            DialogResult = true;
        }));
        RegionEditor.Add(buttons, "Cancel", () => DialogResult = false);
    }
}

sealed class ResponseResultsWindow : Window
{
    public ResponseResultsWindow(MonitorDocument doc, MonitorResult result, MonitorPhase? phase, MonitorMetric initialMetric)
    {
        Title = $"Thermal response · {phase?.Name ?? "Entire experiment"}"; Width = 1170; Height = 760;
        var scans = ThermalDetection.Run(doc, result, phase);
        var groups = (doc.Response?.Placements ?? []).Values.Select(p => p.Group).Where(g => g.Length > 0).Distinct().Order().ToArray();
        var group = new ComboBox { ItemsSource = groups, SelectedIndex = 0, MinWidth = 140 };
        var metric = new ComboBox { ItemsSource = ResponseSetup.Signals,
            SelectedItem = ResponseSetup.Signals.Contains(initialMetric) ? initialMetric : MonitorMetric.Mean };
        var mode = new ComboBox { ItemsSource = new[] { "Height–time map", "Front · linear", "Front · square-root" }, SelectedIndex = 0 };
        var markers = new CheckBox { Content = "Map event markers", IsChecked = true, Margin = new Thickness(8) };
        var layout = new DockPanel { Margin = new Thickness(10) };
        var bar = new WrapPanel();
        foreach (var control in new Control[] { group, metric, mode, markers }) bar.Children.Add(control);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(bar, Dock.Top); layout.Children.Add(bar);
        DockPanel.SetDock(status, Dock.Bottom); layout.Children.Add(status);
        var plot = new Image { Stretch = System.Windows.Media.Stretch.Uniform };
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Figure", Content = plot });
        var metrics = new MonitorMetrics(doc, result);
        var events = scans.SelectMany(s => s.Events.Length == 0 ? new[] { $"{doc.Rois.Regions[s.RoiIndex]} · {s.Status}" } :
            s.Events.Select(e => $"{doc.Rois.Regions[s.RoiIndex]} · onset {metrics.Clock.Elapsed(e.Onset):G6} s · " +
                $"peak {metrics.Clock.Elapsed(e.Peak):G6} s · {e.Deviation:+0.###;-0.###} °C · {e.Status}")).ToArray();
        tabs.Items.Add(new TabItem { Header = "Detected events", Content = new ListBox { ItemsSource = events } });
        layout.Children.Add(tabs); Content = layout;
        ResponseFigure? figure = null;
        FrontFit? fit = null;
        void Refresh()
        {
            figure = null; fit = null; plot.Source = null;
            try
            {
                if (group.SelectedItem is not string specimen) { status.Text = "Assign specimen groups and heights in Response settings."; return; }
                if (mode.SelectedIndex == 0)
                    figure = ResponseFigures.Map(doc, result, specimen, (MonitorMetric)metric.SelectedItem, phase, markers.IsChecked == true ? scans : []);
                else
                {
                    fit = ResponseFigures.Front(doc, result, specimen, phase, scans, mode.SelectedIndex == 2);
                    figure = ResponseFigures.FrontPlot(specimen, fit, ResponseFigures.Heights(doc, specimen).Physical);
                }
                plot.Source = figure.Bitmap();
                status.Text = fit?.Status ?? "Heatmap cells show sampled ROI values on the original elapsed axis.";
            }
            catch (Exception ex) { status.Text = ex.Message; }
        }
        foreach (var box in new[] { group, metric, mode }) box.SelectionChanged += (_, _) => Refresh();
        markers.Checked += (_, _) => Refresh();
        markers.Unchecked += (_, _) => Refresh();
        RegionEditor.Add(bar, "Export response…", () =>
        {
            var picker = new OpenFolderDialog { Title = "Choose response export location" };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                string folder = Path.Combine(picker.FolderName, $"Thermal-response-{Guid.NewGuid():N}");
                Directory.CreateDirectory(folder);
                figure?.Save(Path.Combine(folder, mode.SelectedIndex == 0 ? "height-time" : "apparent-front"));
                ResponseExport.Events(folder, doc, result, phase, scans);
                if (mode.SelectedIndex == 0 && figure is not null && group.SelectedItem is string specimen)
                    ResponseExport.MapCsv(folder, doc, result, phase, specimen, (MonitorMetric)metric.SelectedItem);
                File.WriteAllText(Path.Combine(folder, "response-settings.json"), JsonSerializer.Serialize(new
                { doc.Response, doc.Setup, phase, group = group.SelectedItem, metric = metric.SelectedItem?.ToString(), fit }, Export.Json));
                if (fit is not null)
                    File.WriteAllLines(Path.Combine(folder, "front-fit.csv"), new[] { "roi,height,elapsed_seconds,fitted_height,residual" }
                        .Concat(fit.Points.Select(p => string.Join(",", Monitoring.Quote(p.Roi), Monitoring.N(p.Height),
                            Monitoring.N(p.Seconds), Monitoring.N(p.FittedHeight), Monitoring.N(p.Residual)))));
                status.Text = $"Export saved to {folder}";
            }
            catch (Exception ex) { status.Text = ex.Message; }
        });
        Refresh();
    }
}

static class ResponseExport
{
    public static void MapCsv(string folder, MonitorDocument doc, MonitorResult result, MonitorPhase? phase,
        string specimen, MonitorMetric metric)
    {
        var (rows, physical) = ResponseFigures.Heights(doc, specimen);
        var m = new MonitorMetrics(doc, result);
        using var csv = new StreamWriter(Path.Combine(folder, "height-time.csv"), false, new System.Text.UTF8Encoding(true));
        csv.WriteLine("roi_id,roi_name,height,height_unit,frame_sha256,elapsed_s,metric,value_c");
        foreach (var row in rows)
            for (int i = 0; i < result.Frames.Length; i++)
                if (phase is null || phase.Contains(m.Clock.Elapsed(i)))
                    csv.WriteLine(string.Join(",", doc.Rois.Regions[row.Roi].Id.ToString(), Monitoring.Quote(row.Name),
                        Monitoring.N(row.Height), physical ? "m" : "index", result.Frames[i].Source.Sha256,
                        Monitoring.N(m.Clock.Elapsed(i)), metric.ToString(), Monitoring.N(m.Value(metric, i, row.Roi))));
    }

    public static void Events(string folder, MonitorDocument doc, MonitorResult result, MonitorPhase? phase, ResponseScan[] scans)
    {
        if (doc.Response?.Detection is not DetectionOptions options) return;
        var clock = new MonitorMetrics(doc, result).Clock;
        using var csv = new StreamWriter(Path.Combine(folder, "thermal-events.csv"), false, new System.Text.UTF8Encoding(true));
        csv.WriteLine("roi_id,roi_name,phase,status,polarity,onset_elapsed_s,peak_elapsed_s,recovery_elapsed_s,duration_s,peak_signed_deviation_c,event_baseline_c,effective_threshold,threshold_unit,method,signal,time_source");
        foreach (var scan in scans)
            foreach (var evt in scan.Events.Cast<ThermalEvent?>().DefaultIfEmpty())
            {
                var roi = doc.Rois.Regions[scan.RoiIndex];
                double? onset = evt is null ? null : clock.Elapsed(evt.Onset);
                double? recovery = evt?.Recovery is int i ? clock.Elapsed(i) : null;
                csv.WriteLine(string.Join(",", roi?.Id.ToString() ?? "", Monitoring.Quote(roi?.Name ?? ""),
                    Monitoring.Quote(phase?.Name ?? "Entire experiment"), Monitoring.Quote(evt?.Status ?? scan.Status),
                    evt is null ? "" : evt.Direction > 0 ? "heating" : "cooling", Monitoring.N(onset),
                    Monitoring.N(evt is null ? null : clock.Elapsed(evt.Peak)), Monitoring.N(recovery), Monitoring.N(recovery - onset),
                    Monitoring.N(evt?.Deviation), Monitoring.N(evt?.Baseline), Monitoring.N(evt?.Threshold),
                    options.Method == DetectionMethod.RatePerMinute ? "C/min" : "C", options.Method.ToString(),
                    options.Metric.ToString(), clock.Source));
            }
    }
}
