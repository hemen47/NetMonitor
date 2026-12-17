using Microsoft.Win32;

namespace NetMonitor.App.Services;

/// <summary>Small per-user settings of the window, kept in HKCU\Software\NetMonitor.</summary>
public static class UserSettings
{
    private const string Key = @"Software\NetMonitor";

    public static int GetInt(string name, int fallback)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return key?.GetValue(name) is int value ? value : fallback;
    }

    public static void SetInt(string name, int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }
}
