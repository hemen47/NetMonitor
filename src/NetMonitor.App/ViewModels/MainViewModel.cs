using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.Data.Sqlite;
using NetMonitor.App.Services;
using NetMonitor.Core;
using SkiaSharp;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// Everything the main window shows. The window binds to these properties (MVVM pattern):
/// this class holds no UI elements, only data and commands.
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    private const int LivePoints = 60; // seconds shown in the live chart

    private const int PieSlices = 8; // biggest apps get a slice, the rest are "Other"
    private static readonly TimeSpan LiveRatesMaxAge = TimeSpan.FromSeconds(4);

    // Download and upload keep the same two colors everywhere (cards, charts, table).
    private static readonly SKColor DownloadColor = new(0x4C, 0xC9, 0xF0); // cyan
    private static readonly SKColor UploadColor = new(0xF7, 0xB2, 0x67);   // apricot
    private static readonly SKColor LabelColor = new(0x9C, 0xA3, 0xAF);    // gray, readable on dark and light
    private static readonly SKColor GridColor = new(0x9C, 0xA3, 0xAF, 0x22);

    // Donut slices: kept away from the download/upload colors so they are not confused.
    private static readonly SKColor[] SliceColors =
    [
        new(0x8B, 0x9C, 0xF7), // periwinkle
        new(0x5D, 0xD3, 0xB6), // jade
        new(0xF2, 0x9C, 0xB8), // rose
        new(0xE9, 0xC4, 0x6A), // saffron
        new(0xC4, 0x9B, 0xF2), // lilac
        new(0xA3, 0xD9, 0x77), // lime
        new(0x7F, 0xA7, 0xC9), // steel
        new(0xD9, 0xA2, 0x7E), // tan
    ];
    private static readonly SKColor OtherSliceColor = new(0x5B, 0x61, 0x70);

    private readonly LiveSpeedMonitor _speed = new();
    private readonly IconCache _icons = new();
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly ObservableCollection<double> _liveDown = new(Enumerable.Repeat(0.0, LivePoints));
    private readonly ObservableCollection<double> _liveUp = new(Enumerable.Repeat(0.0, LivePoints));
    private bool _suspendRefresh;

    /// <summary>Raised every second with the current download/upload speed (bytes/s).</summary>
    public event Action<double, double>? LiveSpeedUpdated;

    public MainViewModel()
    {
        _startWithWindows = StartupManager.IsEnabled();

        LiveSeries =
        [
            MakeLine("Download", _liveDown, DownloadColor, 0),
            MakeLine("Upload", _liveUp, UploadColor, 0),
        ];
        LiveXAxes = [new Axis { IsVisible = false }];
        LiveYAxes =
        [
            new Axis
            {
                MinLimit = 0,
                LabelsPaint = new SolidColorPaint(LabelColor),
                SeparatorsPaint = new SolidColorPaint(GridColor),
                TextSize = 11,
                Labeler = v => ByteFormat.FormatRate(v),
            },
        ];

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _liveTimer.Tick += (_, _) => UpdateLive();
        _liveTimer.Start();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _refreshTimer.Tick += (_, _) => AutoRefresh();
        _refreshTimer.Start();

        Refresh();
    }

    // ---------------------------------------------------------------- live section

    [ObservableProperty] private string _downloadSpeed = "0 B/s";
    [ObservableProperty] private string _uploadSpeed = "0 B/s";
    [ObservableProperty] private string _todayDownload = "—";
    [ObservableProperty] private string _todayUpload = "—";
    [ObservableProperty] private bool _collectorRunning;
    [ObservableProperty] private string _collectorStatus = "Checking collector…";
    [ObservableProperty] private string _peakSpeed = "—";
    [ObservableProperty] private int _activeApps;

    public ISeries[] LiveSeries { get; }
    public Axis[] LiveXAxes { get; }
    public Axis[] LiveYAxes { get; }

    private void UpdateLive()
    {
        var (down, up) = _speed.Sample();
        DownloadSpeed = ByteFormat.FormatRate(down);
        UploadSpeed = ByteFormat.FormatRate(up);

        _liveDown.RemoveAt(0);
        _liveDown.Add(down);
        _liveUp.RemoveAt(0);
        _liveUp.Add(up);
        PeakSpeed = ByteFormat.FormatRate(Math.Max(_liveDown.Max(), _liveUp.Max()));

        UpdateAppRates();
        LiveSpeedUpdated?.Invoke(down, up);
    }

    /// <summary>
    /// Copies the per-app speed from the collector's live file into the table rows.
    /// Only rows that change raise an update, and the table only draws visible rows.
    /// </summary>
    private void UpdateAppRates()
    {
        var rates = LiveRates.Read(LiveRatesMaxAge);
        foreach (var app in Apps)
        {
            if (rates.TryGetValue(app.Path, out var rate))
            {
                app.LiveDown = rate.ReceivedPerSecond;
                app.LiveUp = rate.SentPerSecond;
            }
            else
            {
                app.LiveDown = 0;
                app.LiveUp = 0;
            }
        }
        ActiveApps = rates.Count;
    }

    // ---------------------------------------------------------------- settings

    [ObservableProperty] private bool _startWithWindows;

    partial void OnStartWithWindowsChanged(bool value) => StartupManager.SetEnabled(value);

    // ---------------------------------------------------------------- report section

    [ObservableProperty] private DateTime? _fromDate = DateTime.Today;
    [ObservableProperty] private DateTime? _toDate = DateTime.Today;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedApp))]
    private AppUsageItem? _selectedApp;

    public bool HasSelectedApp => SelectedApp is not null;
    [ObservableProperty] private string _chartTitle = "All applications";
    [ObservableProperty] private string _rangeDownload = "—";
    [ObservableProperty] private string _rangeUpload = "—";
    [ObservableProperty] private string _rangeTotal = "—";
    [ObservableProperty] private string _rangeLabel = "Today";
    [ObservableProperty] private ISeries[] _reportSeries = [];
    [ObservableProperty] private ISeries[] _pieSeries = [];
    [ObservableProperty] private IReadOnlyList<PieSliceItem> _pieLegend = [];
    [ObservableProperty] private Axis[] _reportXAxes = [new Axis()];
    [ObservableProperty] private Axis[] _reportYAxes = [new Axis()];

    public ObservableCollection<AppUsageItem> Apps { get; } = new();

    public SolidColorPaint LegendTextPaint { get; } = new(LabelColor);

    partial void OnFromDateChanged(DateTime? value) => RefreshIfAllowed();
    partial void OnToDateChanged(DateTime? value) => RefreshIfAllowed();
    partial void OnSelectedAppChanged(AppUsageItem? value)
    {
        if (!_suspendRefresh)
            RefreshChart();
    }

    [RelayCommand]
    private void ShowToday() => SetRange(DateTime.Today, DateTime.Today);

    [RelayCommand]
    private void ShowLast7Days() => SetRange(DateTime.Today.AddDays(-6), DateTime.Today);

    [RelayCommand]
    private void ShowLast30Days() => SetRange(DateTime.Today.AddDays(-29), DateTime.Today);

    [RelayCommand]
    private void ShowThisMonth() => SetRange(new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1), DateTime.Today);

    [RelayCommand]
    private void ClearAppFilter() => SelectedApp = null;

    [RelayCommand]
    private void Refresh()
    {
        UpdateCollectorStatus();
        UpdateToday();
        RefreshApps();
        RefreshChart();
    }

    private void SetRange(DateTime from, DateTime to)
    {
        _suspendRefresh = true;
        FromDate = from;
        ToDate = to;
        _suspendRefresh = false;
        Refresh();
    }

    private void RefreshIfAllowed()
    {
        if (!_suspendRefresh)
            Refresh();
    }

    /// <summary>Every 30 s: update status, and the report if it includes today.</summary>
    private void AutoRefresh()
    {
        if (ToDate is null || ToDate.Value.Date >= DateTime.Today)
            Refresh();
        else
        {
            UpdateCollectorStatus();
            UpdateToday();
        }
    }

    /// <summary>Selected range as local times: start of "From" day to end of "To" day.</summary>
    private (DateTime From, DateTime To) GetRange()
    {
        var from = (FromDate ?? DateTime.Today).Date;
        var to = (ToDate ?? DateTime.Today).Date.AddDays(1);
        if (to <= from)
            to = from.AddDays(1);
        return (from, to);
    }

    private void RefreshApps()
    {
        var keepSelection = SelectedApp?.AppId;
        var (from, to) = GetRange();
        var totals = Query(db => db.GetAppTotals(from, to)) ?? [];
        long largest = totals.Count > 0 ? totals.Max(t => t.Total) : 0;

        // Rebuilding the list resets the table selection: keep the same app selected,
        // without redrawing the chart for each intermediate change.
        _suspendRefresh = true;
        Apps.Clear();
        for (int i = 0; i < totals.Count; i++)
        {
            var brush = i < PieSlices && totals[i].Total > 0 ? ToBrush(SliceColors[i]) : null;
            Apps.Add(new AppUsageItem(totals[i], _icons.Get(totals[i].Path), largest, brush));
        }
        SelectedApp = Apps.FirstOrDefault(a => a.AppId == keepSelection);
        _suspendRefresh = false;
        UpdateAppRates();

        long down = totals.Sum(t => t.BytesReceived);
        long up = totals.Sum(t => t.BytesSent);
        RangeDownload = ByteFormat.Format(down);
        RangeUpload = ByteFormat.Format(up);
        RangeTotal = ByteFormat.Format(down + up);
        RangeLabel = DescribeRange(from, to);

        BuildPie(totals, down + up);
    }

    /// <summary>Donut chart: one slice per big app, the rest grouped as "Other".</summary>
    private void BuildPie(IReadOnlyList<AppUsage> totals, long grandTotal)
    {
        var slices = new List<(string Name, long Bytes, SKColor Color)>();
        for (int i = 0; i < Math.Min(PieSlices, totals.Count); i++)
            if (totals[i].Total > 0)
                slices.Add((totals[i].Name, totals[i].Total, SliceColors[i]));
        long other = totals.Skip(PieSlices).Sum(t => t.Total);
        if (other > 0)
            slices.Add(("Other", other, OtherSliceColor));

        PieSeries = slices.Select(s => (ISeries)new PieSeries<double>
        {
            Name = s.Name,
            Values = [s.Bytes],
            Fill = new SolidColorPaint(s.Color),
            Stroke = null,
            InnerRadius = 62,
            Pushout = 0,
            HoverPushout = 6,
            ToolTipLabelFormatter = _ => ByteFormat.Format(s.Bytes),
        }).ToArray();

        PieLegend = slices.Select(s => new PieSliceItem(
            s.Name,
            ByteFormat.Format(s.Bytes),
            grandTotal > 0 ? $"{100.0 * s.Bytes / grandTotal:0.#}%" : "",
            ToBrush(s.Color))).ToList();
    }

    private static string DescribeRange(DateTime from, DateTime to)
    {
        var last = to.AddDays(-1);
        if (from == DateTime.Today && last == DateTime.Today)
            return "Today";
        if (from == last)
            return from.ToString("ddd, MMM d");
        return $"{from:MMM d} – {last:MMM d}";
    }

    private static SolidColorBrush ToBrush(SKColor c)
    {
        var brush = new SolidColorBrush(Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
        brush.Freeze();
        return brush;
    }

    /// <summary>Smooth line with a fill that fades out toward the bottom.</summary>
    private static LineSeries<double> MakeLine(string name, IReadOnlyCollection<double> values, SKColor color, double geometrySize) => new()
    {
        Name = name,
        Values = values,
        GeometrySize = geometrySize,
        GeometryStroke = new SolidColorPaint(color, 2),
        GeometryFill = new SolidColorPaint(color),
        LineSmoothness = 0.35, // higher values overshoot below zero between sharp peaks
        Stroke = new SolidColorPaint(color, 2.5f),
        Fill = new LinearGradientPaint(
            [color.WithAlpha(110), color.WithAlpha(0)],
            new SKPoint(0.5f, 0),
            new SKPoint(0.5f, 1)),
    };

    private void RefreshChart()
    {
        var (from, to) = GetRange();
        // Up to two days: one bar per hour. Longer: one bar per day.
        var bucket = (to - from).TotalDays <= 2 ? BucketSize.Hour : BucketSize.Day;
        var points = Query(db => db.GetSeries(from, to, bucket, SelectedApp?.AppId)) ?? [];

        long max = points.Count > 0 ? points.Max(p => Math.Max(p.BytesReceived, p.BytesSent)) : 0;
        var (divisor, unit) = ByteFormat.PickUnit(max);

        ChartTitle = SelectedApp is null ? "All applications" : SelectedApp.Name;
        // Both lines share one chart: download drawn first so upload (usually smaller) stays on top.
        double geometry = points.Count <= 31 ? 6 : 0;
        var downLine = MakeLine("Download", points.Select(p => Math.Round(p.BytesReceived / divisor, 2)).ToArray(), DownloadColor, geometry);
        var upLine = MakeLine("Upload", points.Select(p => Math.Round(p.BytesSent / divisor, 2)).ToArray(), UploadColor, geometry);
        downLine.YToolTipLabelFormatter = p => $"{p.Model:0.##} {unit}";
        upLine.YToolTipLabelFormatter = p => $"{p.Model:0.##} {unit}";
        ReportSeries = [downLine, upLine];

        string format = bucket == BucketSize.Hour
            ? ((to - from).TotalDays > 1 ? "ddd HH:00" : "HH:00")
            : "MMM d";
        ReportXAxes =
        [
            new Axis
            {
                Labels = points.Select(p => p.LocalStart.ToString(format)).ToArray(),
                LabelsPaint = new SolidColorPaint(LabelColor),
                TextSize = 12,
                LabelsRotation = points.Count > 16 ? -45 : 0,
                SeparatorsPaint = null,
            },
        ];
        ReportYAxes =
        [
            new Axis
            {
                Name = unit,
                NamePaint = new SolidColorPaint(LabelColor),
                LabelsPaint = new SolidColorPaint(LabelColor),
                SeparatorsPaint = new SolidColorPaint(GridColor),
                TextSize = 12,
                NameTextSize = 12,
                MinLimit = 0,
            },
        ];
    }

    private void UpdateToday()
    {
        var totals = Query(db => db.GetAppTotals(DateTime.Today, DateTime.Today.AddDays(1)));
        TodayDownload = totals is null ? "—" : ByteFormat.Format(totals.Sum(t => t.BytesReceived));
        TodayUpload = totals is null ? "—" : ByteFormat.Format(totals.Sum(t => t.BytesSent));
    }

    private void UpdateCollectorStatus()
    {
        var heartbeat = Query(db => db.GetHeartbeatUtc());
        // The collector writes every 15 s; allow some slack.
        CollectorRunning = heartbeat is not null && DateTime.UtcNow - heartbeat.Value < TimeSpan.FromSeconds(90);
        CollectorStatus = CollectorRunning
            ? "Collector running"
            : heartbeat is null
                ? "Collector not running yet. Reinstall NetMonitor, or restart Windows."
                : $"Collector stopped. Last data {heartbeat.Value.ToLocalTime():g}.";
    }

    /// <summary>Runs a query on a short-lived connection. Returns default if the database is missing or busy.</summary>
    private static T? Query<T>(Func<UsageDatabase, T> query)
    {
        try
        {
            using var db = UsageDatabase.TryOpenForReading();
            return db is null ? default : query(db);
        }
        catch (SqliteException)
        {
            return default;
        }
    }

    public void Dispose()
    {
        _liveTimer.Stop();
        _refreshTimer.Stop();
    }
}
