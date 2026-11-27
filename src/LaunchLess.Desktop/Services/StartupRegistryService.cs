using Microsoft.Win32;

namespace LaunchLess.Desktop.Services;

public static class StartupRegistryService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LaunchLess";
    private const string LegacyValueName = "LauncherLess";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        if (key?.GetValue(ValueName) is string value && value.Contains("LaunchLess", StringComparison.OrdinalIgnoreCase))
            return true;
        return key?.GetValue(LegacyValueName) is string legacy && legacy.Contains("LauncherLess", StringComparison.OrdinalIgnoreCase);
    }

    public static void SetEnabled(bool enabled, bool startInTray)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (key is null) throw new InvalidOperationException("Windows no permitió actualizar el inicio automático.");
        key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        if (!enabled) { key.DeleteValue(ValueName, throwOnMissingValue: false); return; }
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("No se pudo localizar el ejecutable de LaunchLess.");
        key.SetValue(ValueName, $"\"{executable}\"{(startInTray ? " --tray" : "")}");
    }

    /// <summary>Migrates a pre-rename Windows startup entry from LauncherLess to LaunchLess without losing --tray.</summary>
    public static void MigrateLegacyEntryIfNeeded()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return;
            if (key.GetValue(LegacyValueName) is not string legacy) return;
            if (key.GetValue(ValueName) is null
                && legacy.Contains("LauncherLess", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                var startInTray = legacy.Contains("--tray", StringComparison.OrdinalIgnoreCase);
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"{(startInTray ? " --tray" : "")}");
            }
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
        }
    }
}
