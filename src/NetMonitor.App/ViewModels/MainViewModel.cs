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
///
/// Two views share the table, donut and "over time" chart:
///   - range view: totals from the database for the selected days;
///   - session view: what each app moved since "Record" was pressed, from the collector's live totals.
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>How often the speed readings, the live chart and a recording update.</summary>
    private static readonly TimeSpan LiveInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(5);
    /// <summary>The live chart gets one point per second (the average of two ticks): 300 points, cheap to draw.</summary>
    private static readonly TimeSpan LiveChartStep = TimeSpan.FromSeconds(1);
    // +1 so the minute labels land on whole minutes: -5:00 ... now.
    private static readonly int LivePoints = (int)(LiveWindow / LiveChartStep) + 1;
    private static readonly int TicksPerChartPoint = (int)(LiveChartStep / LiveInterval);

    /// <summary>While recording, the table updates every tick; donut and chart every few ticks.</summary>
    private const int SessionChartEveryTicks = 4;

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

    /// <summary>Bar sizes a recording can use, in seconds; the smallest that keeps the bar count low wins.</summary>
    private static readonly int[] SessionBucketSeconds = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600];
    private const int SessionMaxBars = 120;

    private readonly LiveSpeedMonitor _speed = new();
    private readonly IconCache _icons = new();
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly ObservableCollection<double> _liveDown = new(Enumerable.Repeat(0.0, LivePoints));
    private readonly ObservableCollection<double> _liveUp = new(Enumerable.Repeat(0.0, LivePoints));
    private bool _suspendRefresh;
    private double _pendingDown, _pendingUp;
    private int _pendingTicks;

    /// <summary>Raised every tick with the current download/upload speed (bytes/s).</summary>
    public event Action<double, double>? LiveSpeedUpdated;

    public MainViewModel()
    {
        _startWithWindows = StartupManager.IsEnabled();

        LiveSeries =
        [
            MakeLine("Download", _liveDown, DownloadColor),
            MakeLine("Upload", _liveUp, UploadColor),
        ];
        LiveXAxes =
        [
            new Axis
            {
                LabelsPaint = new SolidColorPaint(LabelColor),
                TextSize = 11,
                SeparatorsPaint = null,
                MinStep = 60 / LiveChartStep.TotalSeconds, // a label every minute
                ForceStepToMin = true,
                Labeler = v => FormatAgo((LivePoints - 1 - v) * LiveChartStep.TotalSeconds),
                MinZoomDelta = 10, // 10 seconds
            },
        ];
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

        _liveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = LiveInterval };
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
    [ObservableProperty] private bool _collectorRunning;
    [ObservableProperty] private string _collectorStatus = "Checking collector…";
    [ObservableProperty] private string _peakSpeed = "—";
    [ObservableProperty] private int _activeApps;

    public ISeries[] LiveSeries { get; }
    public Axis[] LiveXAxes { get; }
    public Axis[] LiveYAxes { get; }
    public string LiveTitle => $"Last {LiveWindow.TotalMinutes:0} minutes";

    private void UpdateLive()
    {
        var (down, up) = _speed.Sample();
        DownloadSpeed = ByteFormat.FormatRate(down);
        UploadSpeed = ByteFormat.FormatRate(up);

        _pendingDown += down;
        _pendingUp += up;
        if (++_pendingTicks >= TicksPerChartPoint)
        {
            _liveDown.RemoveAt(0);
            _liveDown.Add(_pendingDown / _pendingTicks);
            _liveUp.RemoveAt(0);
            _liveUp.Add(_pendingUp / _pendingTicks);
            _pendingDown = _pendingUp = 0;
            _pendingTicks = 0;
            PeakSpeed = ByteFormat.FormatRate(Math.Max(_liveDown.Max(), _liveUp.Max()));
        }

        var rates = LiveRates.Read(LiveRatesMaxAge);
        if (_session is not null && IsRecording)
            RecordTick(rates);
        UpdateAppRates(rates);
        LiveSpeedUpdated?.Invoke(down, up);
    }

    /// <summary>
    /// Copies the per-app speed from the collector's live file into the table rows.
    /// Only rows that change raise an update, and the table only draws visible rows.
    /// </summary>
    private void UpdateAppRates(Dictionary<string, AppRate> rates)
    {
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
        // Apps that moved data in the last few seconds: a half-second sample alone flickers to zero.
        var now = DateTime.UtcNow;
        foreach (var rate in rates.Values)
            if (rate.IsActive)
                _lastActive[rate.Path] = now;
        foreach (var path in _lastActive.Where(kv => now - kv.Value > ActiveWindow).Select(kv => kv.Key).ToList())
            _lastActive.Remove(path);
        ActiveApps = _lastActive.Count;
    }

    private static readonly TimeSpan ActiveWindow = TimeSpan.FromSeconds(3);
    private readonly Dictionary<string, DateTime> _lastActive = new(StringComparer.OrdinalIgnoreCase);

    [RelayCommand]
    private void ResetLiveZoom() => ResetZoom(LiveXAxes);

    [RelayCommand]
    private void ResetReportZoom() => ResetZoom(ReportXAxes);

    private static void ResetZoom(Axis[] axes)
    {
        foreach (var axis in axes)
        {
            axis.MinLimit = null;
            axis.MaxLimit = null;
        }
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

    /// <summary>Bar size choices for the "over time" chart.</summary>
    public IReadOnlyList<string> BarSizes { get; } = ["Auto", "15 minutes", "Hour", "Day"];
    [ObservableProperty] private string _selectedBarSize = "Auto";

    public ObservableCollection<AppUsageItem> Apps { get; } = new();

    public SolidColorPaint LegendTextPaint { get; } = new(LabelColor);

    partial void OnFromDateChanged(DateTime? value) => RefreshIfAllowed();
    partial void OnToDateChanged(DateTime? value) => RefreshIfAllowed();
    partial void OnSelectedBarSizeChanged(string value)
    {
        if (!_suspendRefresh && !IsSessionView)
            RefreshChart();
    }

    partial void OnSelectedAppChanged(AppUsageItem? value)
    {
        if (_suspendRefresh)
            return;
        if (IsSessionView)
            RefreshSessionChart();
        else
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
        if (IsSessionView)
        {
            RefreshSessionView();
            return;
        }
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
        if (!IsSessionView && (ToDate is null || ToDate.Value.Date >= DateTime.Today))
            Refresh();
        else
            UpdateCollectorStatus();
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
        var (from, to) = GetRange();
        var totals = Query(db => db.GetAppTotals(from, to)) ?? [];
        ShowTotals(totals, DescribeRange(from, to));
        UpdateAppRates(LiveRates.Read(LiveRatesMaxAge));
    }

    /// <summary>Fills the table, the donut and the totals strip from per-app totals (biggest first).</summary>
    private void ShowTotals(IReadOnlyList<AppUsage> totals, string label)
    {
        SyncApps(totals);

        long down = totals.Sum(t => t.BytesReceived);
        long up = totals.Sum(t => t.BytesSent);
        RangeDownload = ByteFormat.Format(down);
        RangeUpload = ByteFormat.Format(up);
        RangeTotal = ByteFormat.Format(down + up);
        RangeLabel = label;

        BuildPie(totals, down + up);
    }

    /// <summary>
    /// Makes the table rows match <paramref name="totals"/>: existing rows are updated in place and
    /// moved, so the selection and scroll position survive the frequent updates of a recording.
    /// </summary>
    private void SyncApps(IReadOnlyList<AppUsage> totals)
    {
        long largest = totals.Count > 0 ? totals.Max(t => t.Total) : 0;
        var existing = Apps.ToDictionary(a => a.Path, StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(totals.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);

        _suspendRefresh = true;
        var selected = SelectedApp;
        for (int i = Apps.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Apps[i].Path))
                Apps.RemoveAt(i);

        for (int i = 0; i < totals.Count; i++)
        {
            var brush = i < PieSlices && totals[i].Total > 0 ? ToBrush(SliceColors[i]) : null;
            if (existing.TryGetValue(totals[i].Path, out var item))
            {
                item.Update(totals[i], largest, brush);
                int at = Apps.IndexOf(item);
                if (at != i)
                    Apps.Move(at, i);
            }
            else
            {
                Apps.Insert(i, new AppUsageItem(totals[i], _icons.Get(totals[i].Path), largest, brush));
            }
        }
        SelectedApp = selected is not null && wanted.Contains(selected.Path) ? selected : null;
        _suspendRefresh = false;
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

    /// <summary>Live chart line: straight segments and a flat fill, cheap to redraw every second.</summary>
    private static LineSeries<double> MakeLine(string name, IReadOnlyCollection<double> values, SKColor color) => new()
    {
        Name = name,
        Values = values,
        GeometrySize = 0,
        GeometryStroke = null,
        GeometryFill = null,
        LineSmoothness = 0,
        Stroke = new SolidColorPaint(color, 1.6f),
        Fill = new SolidColorPaint(color.WithAlpha(40)),
        AnimationsSpeed = TimeSpan.Zero,
    };

    /// <summary>Download and upload bars side by side, one pair per bucket.</summary>
    private void ShowBars(IReadOnlyList<UsagePoint> points, IReadOnlyList<string> labels, string title)
    {
        long max = points.Count > 0 ? points.Max(p => Math.Max(p.BytesReceived, p.BytesSent)) : 0;
        var (divisor, unit) = ByteFormat.PickUnit(max);
        ChartTitle = title;

        ColumnSeries<double> Bars(string name, Func<UsagePoint, long> pick, SKColor color) => new()
        {
            Name = name,
            Values = points.Select(p => Math.Round(pick(p) / divisor, 2)).ToArray(),
            Fill = new SolidColorPaint(color),
            Stroke = null,
            Rx = 2,
            Ry = 2,
            MaxBarWidth = 22,
            Padding = 1,
            YToolTipLabelFormatter = p => $"{p.Model:0.##} {unit}",
        };
        ReportSeries = [Bars("Download", p => p.BytesReceived, DownloadColor), Bars("Upload", p => p.BytesSent, UploadColor)];

        ReportXAxes =
        [
            new Axis
            {
                Labels = labels.ToArray(),
                LabelsPaint = new SolidColorPaint(LabelColor),
                TextSize = 12,
                LabelsRotation = points.Count > 16 ? -45 : 0,
                SeparatorsPaint = null,
                MinZoomDelta = 3,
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

    private void RefreshChart()
    {
        var (from, to) = GetRange();
        var bucket = SelectedBarSize switch
        {
            "15 minutes" => BucketSize.FifteenMinutes,
            "Hour" => BucketSize.Hour,
            "Day" => BucketSize.Day,
            // Auto: one day by the hour, up to a month by the day.
            _ => (to - from).TotalDays <= 2 ? BucketSize.Hour : BucketSize.Day,
        };
        var points = Query(db => db.GetSeries(from, to, bucket, SelectedApp?.AppId)) ?? [];

        string format = bucket switch
        {
            BucketSize.Day => "MMM d",
            _ when (to - from).TotalDays > 1 => "ddd HH:mm",
            _ => "HH:mm",
        };
        ShowBars(points, points.Select(p => p.LocalStart.ToString(format)).ToList(),
            SelectedApp is null ? "All applications" : SelectedApp.Name);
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

    private static string FormatAgo(double seconds)
    {
        if (seconds < 0.5)
            return "now";
        var span = TimeSpan.FromSeconds(Math.Round(seconds));
        return span.TotalMinutes >= 1 ? $"-{(int)span.TotalMinutes}:{span.Seconds:00}" : $"-{span.Seconds}s";
    }

    private static string FormatDuration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes}:{span.Seconds:00}";

    // ---------------------------------------------------------------- record mode

    /// <summary>A recording: bytes per app since Start, from the collector's running totals.</summary>
    private sealed class Session
    {
        public DateTime StartUtc;
        public DateTime? EndUtc;
        /// <summary>Last running totals seen per app; null until the first reading after Start.</summary>
        public Dictionary<string, (long Sent, long Received)>? Last;
        public readonly Dictionary<string, (long Sent, long Received)> Totals = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Bytes per app per second since start (key = whole seconds since StartUtc).</summary>
        public readonly SortedDictionary<long, Dictionary<string, (long Sent, long Received)>> BySecond = new();
        public int Ticks;

        public TimeSpan Elapsed => (EndUtc ?? DateTime.UtcNow) - StartUtc;
    }

    private Session? _session;
    private Dictionary<string, (long Id, string Name)> _appNames = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionView), nameof(CanRecord), nameof(IsRangeView))]
    private bool _isRecording;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionView), nameof(CanRecord), nameof(IsRangeView))]
    private bool _hasStoppedSession;

    [ObservableProperty] private string _sessionText = "";

    /// <summary>True while the table, donut and chart show a recording instead of the date range.</summary>
    public bool IsSessionView => IsRecording || HasStoppedSession;
    public bool IsRangeView => !IsSessionView;
    public bool CanRecord => !IsRecording;

    [RelayCommand]
    private void StartRecording()
    {
        _session = new Session { StartUtc = DateTime.UtcNow };
        _appNames = Query(db => db.GetApps()) ?? new(StringComparer.OrdinalIgnoreCase);
        HasStoppedSession = false;
        IsRecording = true;
        SessionText = "Recording 0:00";
        // Empty view until the first reading arrives (half a second).
        _suspendRefresh = true;
        SelectedApp = null;
        _suspendRefresh = false;
        RefreshSessionView();
    }

    [RelayCommand]
    private void StopRecording()
    {
        if (_session is null)
            return;
        _session.EndUtc = DateTime.UtcNow;
        IsRecording = false;
        HasStoppedSession = true;
        SessionText = $"Recorded {FormatDuration(_session.Elapsed)}, " +
                      $"{_session.StartUtc.ToLocalTime():HH:mm:ss} – {_session.EndUtc.Value.ToLocalTime():HH:mm:ss}";
        RefreshSessionView();
    }

    /// <summary>Leaves the recording and goes back to the date range.</summary>
    [RelayCommand]
    private void CloseSession()
    {
        if (IsRecording)
            return;
        _session = null;
        HasStoppedSession = false;
        Refresh();
    }

    /// <summary>Adds what each app moved since the previous tick.</summary>
    private void RecordTick(Dictionary<string, AppRate> rates)
    {
        var session = _session!;
        var now = rates.Values.Select(r => (r.Path, Sent: r.TotalSent, Received: r.TotalReceived))
            .ToDictionary(r => r.Path, r => (r.Sent, r.Received), StringComparer.OrdinalIgnoreCase);
        if (now.Count == 0)
            return; // collector not running, or file busy this tick

        if (session.Last is not null)
        {
            long second = (long)(DateTime.UtcNow - session.StartUtc).TotalSeconds;
            foreach (var (path, current) in now)
            {
                session.Last.TryGetValue(path, out var previous);
                // The collector restarted (totals went back to zero): count from zero again.
                long sent = current.Sent >= previous.Sent ? current.Sent - previous.Sent : current.Sent;
                long received = current.Received >= previous.Received ? current.Received - previous.Received : current.Received;
                if (sent == 0 && received == 0)
                    continue;

                session.Totals.TryGetValue(path, out var total);
                session.Totals[path] = (total.Sent + sent, total.Received + received);

                if (!session.BySecond.TryGetValue(second, out var bucket))
                    session.BySecond[second] = bucket = new(StringComparer.OrdinalIgnoreCase);
                bucket.TryGetValue(path, out var inBucket);
                bucket[path] = (inBucket.Sent + sent, inBucket.Received + received);
            }
        }
        session.Last = now;

        SessionText = $"Recording {FormatDuration(session.Elapsed)}";
        session.Ticks++;
        if (session.Ticks % SessionChartEveryTicks == 1)
            RefreshSessionView();
        else
            ShowSessionTable();
    }

    private void RefreshSessionView()
    {
        ShowSessionTotals();
        RefreshSessionChart();
    }

    private void ShowSessionTotals()
    {
        if (_session is not null)
            ShowTotals(SessionUsage(), IsRecording ? "this recording" : "recording");
    }

    /// <summary>Between the slower donut/chart updates: only the table rows.</summary>
    private void ShowSessionTable()
    {
        if (_session is not null)
            SyncApps(SessionUsage());
    }

    private List<AppUsage> SessionUsage() => _session!.Totals
        .Select(kv => ToUsage(kv.Key, kv.Value.Sent, kv.Value.Received))
        .OrderByDescending(u => u.Total)
        .ToList();

    private AppUsage ToUsage(string path, long sent, long received)
    {
        if (!_appNames.TryGetValue(path, out var app))
        {
            // New since the recording started: ask the database once more for its name.
            _appNames = Query(db => db.GetApps()) ?? _appNames;
            if (!_appNames.TryGetValue(path, out app))
                app = (0, System.IO.Path.GetFileNameWithoutExtension(path));
            _appNames[path] = app;
        }
        return new AppUsage(app.Id, app.Name, path, sent, received);
    }

    /// <summary>Bars for the recording; the bar size grows with its length.</summary>
    private void RefreshSessionChart()
    {
        if (_session is null)
            return;
        double seconds = Math.Max(1, _session.Elapsed.TotalSeconds);
        int step = SessionBucketSeconds.FirstOrDefault(s => seconds / s <= SessionMaxBars, SessionBucketSeconds[^1]);
        int bars = (int)Math.Ceiling(seconds / step);

        var sent = new long[bars];
        var received = new long[bars];
        string? path = SelectedApp?.Path;
        foreach (var (second, apps) in _session.BySecond)
        {
            int bar = (int)Math.Min(bars - 1, second / step);
            foreach (var (app, bytes) in apps)
            {
                if (path is not null && !string.Equals(app, path, StringComparison.OrdinalIgnoreCase))
                    continue;
                sent[bar] += bytes.Sent;
                received[bar] += bytes.Received;
            }
        }

        var startLocal = _session.StartUtc.ToLocalTime();
        var points = Enumerable.Range(0, bars)
            .Select(i => new UsagePoint(startLocal.AddSeconds(i * step), sent[i], received[i])).ToList();
        var labels = Enumerable.Range(0, bars).Select(i => FormatDuration(TimeSpan.FromSeconds(i * step))).ToList();
        ShowBars(points, labels, (SelectedApp?.Name ?? "All applications") + $" · {FormatStep(step)} bars");
    }

    private static string FormatStep(int seconds) => seconds < 60 ? $"{seconds} s" : $"{seconds / 60} min";

    public void Dispose()
    {
        _liveTimer.Stop();
        _refreshTimer.Stop();
    }
}
