using System.ComponentModel;
using NetMonitor.App.ViewModels;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace NetMonitor.App;

public partial class MainWindow : FluentWindow
{
    public MainWindow(MainViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        // Follow Windows light/dark mode changes while running.
        SystemThemeWatcher.Watch(this);
    }

    /// <summary>False: the close button hides the window to the tray. True: really close (Exit).</summary>
    public bool AllowClose { get; set; }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
