using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using NetMonitor.Core;

namespace NetMonitor.App.ViewModels;

/// <summary>One row of the per-application table.</summary>
public sealed partial class AppUsageItem : ObservableObject
{
    public AppUsageItem(AppUsage usage, ImageSource? icon, long largestTotal, Brush? sliceBrush)
    {
        Name = usage.Name;
        Path = usage.Path;
        Icon = icon;
        Update(usage, largestTotal, sliceBrush);
    }

    /// <summary>Sets new totals in place, so the table keeps its selection and scroll position.</summary>
    public void Update(AppUsage usage, long largestTotal, Brush? sliceBrush)
    {
        AppId = usage.AppId;
        BytesReceived = usage.BytesReceived;
        BytesSent = usage.BytesSent;
        Share = largestTotal > 0 ? 100.0 * usage.Total / largestTotal : 0;
        SliceBrush = sliceBrush;
    }

    /// <summary>Database id of the app; 0 if the collector has not saved it yet.</summary>
    public long AppId { get; private set; }
    public string Name { get; }
    public string Path { get; }
    public ImageSource? Icon { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadText), nameof(Total), nameof(TotalText))]
    private long _bytesReceived;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UploadText), nameof(Total), nameof(TotalText))]
    private long _bytesSent;

    public long Total => BytesSent + BytesReceived;

    /// <summary>0–100, relative to the biggest app, for the bar in the table.</summary>
    [ObservableProperty] private double _share;

    /// <summary>Color of this app's slice in the donut chart; null when it is grouped in "Other".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BarBrush))]
    private Brush? _sliceBrush;

    /// <summary>Bar color in the table: the slice color, or gray for apps in "Other".</summary>
    public Brush BarBrush => SliceBrush ?? OtherBrush;

    private static readonly Brush OtherBrush = CreateOtherBrush();

    private static Brush CreateOtherBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x5B, 0x61, 0x70));
        brush.Freeze();
        return brush;
    }

    public string DownloadText => ByteFormat.Format(BytesReceived);
    public string UploadText => ByteFormat.Format(BytesSent);
    public string TotalText => ByteFormat.Format(Total);

    // ---------------------------------------------------------------- live speed (updated every half second)

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveDownText), nameof(IsActive))]
    private double _liveDown;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveUpText), nameof(IsActive))]
    private double _liveUp;

    public string LiveDownText => LiveDown >= 1 ? ByteFormat.FormatRate(LiveDown) : "—";
    public string LiveUpText => LiveUp >= 1 ? ByteFormat.FormatRate(LiveUp) : "—";

    /// <summary>True while the app is sending or receiving data.</summary>
    public bool IsActive => LiveDown >= 1 || LiveUp >= 1;
}

/// <summary>One entry of the donut chart's legend.</summary>
public sealed record PieSliceItem(string Name, string AmountText, string PercentText, Brush Brush);
