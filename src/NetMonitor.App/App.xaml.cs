using System;
using System.Linq;
using System.Threading;
using System.Windows;
using NetMonitor.App.Services;
using NetMonitor.App.ViewModels;
using Wpf.Ui.Appearance;

namespace NetMonitor.App;

/// <summary>
/// Startup: one instance only, create the window and tray icon.
/// "--minimized" (used by the Windows startup entry) starts in the tray.
/// </summary>
public partial class App : Application
{
    private const string MutexName = @"Local\NetMonitorApp";
    private const string ShowEventName = @"Local\NetMonitorApp.Show";

    private Mutex? _singleInstance;
    private EventWaitHandle? _showEvent;
    private MainViewModel? _viewModel;
    private MainWindow? _window;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Used by the installer and uninstaller: change "Start with Windows" for this user, then quit.
        if (e.Args.Contains("--enable-startup", StringComparer.OrdinalIgnoreCase) ||
            e.Args.Contains("--disable-startup", StringComparer.OrdinalIgnoreCase))
        {
            StartupManager.SetEnabled(e.Args.Contains("--enable-startup", StringComparer.OrdinalIgnoreCase));
            Shutdown();
            return;
        }

        _singleInstance = new Mutex(true, MutexName, out bool isFirstInstance);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!isFirstInstance)
        {
            // Already running: ask that instance to show its window, then quit.
            _showEvent.Set();
            Shutdown();
            return;
        }

        ApplicationThemeManager.ApplySystemTheme();

        _viewModel = new MainViewModel();
        _window = new MainWindow(_viewModel);
        _tray = new TrayIcon(ShowWindow, ExitApplication);
        _viewModel.LiveSpeedUpdated += (down, up) => _tray.SetSpeeds(down, up);

        // Wait for "show" requests from other instances.
        var showEvent = _showEvent;
        var listener = new Thread(() =>
        {
            while (showEvent.WaitOne())
                Dispatcher.BeginInvoke(new Action(ShowWindow));
        }) { IsBackground = true, Name = "ShowListener" };
        listener.Start();

        if (!e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
            ShowWindow();
    }

    private void ShowWindow()
    {
        if (_window is null)
            return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
        _viewModel?.RefreshCommand.Execute(null);
    }

    private void ExitApplication()
    {
        if (_window is not null)
        {
            _window.AllowClose = true;
            _window.Close();
        }
        _tray?.Dispose();
        _viewModel?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
