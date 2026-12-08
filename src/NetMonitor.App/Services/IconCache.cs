using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetMonitor.App.Services;

/// <summary>Loads the icon of an .exe once and keeps it for the app list.</summary>
public sealed class IconCache
{
    private readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.OrdinalIgnoreCase);

    public ImageSource? Get(string path)
    {
        if (_icons.TryGetValue(path, out var icon))
            return icon;

        icon = null;
        if (File.Exists(path))
        {
            try
            {
                using var native = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (native is not null)
                {
                    var source = Imaging.CreateBitmapSourceFromHIcon(
                        native.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    icon = source;
                }
            }
            catch (Exception)
            {
                // No icon or no access: the list shows a blank space.
            }
        }
        _icons[path] = icon;
        return icon;
    }
}
