using Microsoft.Win32;

namespace LauncherLess.Desktop.Services;

public static class StartupRegistryService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LauncherLess";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        return key?.GetValue(ValueName) is string value && value.Contains("LauncherLess", StringComparison.OrdinalIgnoreCase);
    }

    public static void SetEnabled(bool enabled, bool startInTray)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (key is null) throw new InvalidOperationException("Windows no permitió actualizar el inicio automático.");
        if (!enabled) { key.DeleteValue(ValueName, throwOnMissingValue: false); return; }
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("No se pudo localizar el ejecutable de LauncherLess.");
        key.SetValue(ValueName, $"\"{executable}\"{(startInTray ? " --tray" : "")}");
    }
}
