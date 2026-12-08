using System;
using NetMonitor.Core;
using Forms = System.Windows.Forms;

namespace NetMonitor.App.Services;

/// <summary>Notification-area (tray) icon with live speed tooltip and Open/Exit menu.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;

    public TrayIcon(Action open, Action exit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NetMonitor", null, (_, _) => open());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        _icon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "NetMonitor",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                open();
        };
    }

    public void SetSpeeds(double download, double upload)
    {
        // Tooltip text is limited to 127 characters.
        _icon.Text = $"NetMonitor\n↓ {ByteFormat.FormatRate(download)}   ↑ {ByteFormat.FormatRate(upload)}";
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
