using Microsoft.Win32;

namespace LaunchLess.Platform.Windows;

public static class WindowsSteamInstallation
{
    public static string? ReadRegisteredRoot()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue("SteamPath") as string;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    public static string? FindArtworkRoot()
    {
        var path = ReadRegisteredRoot();
        if (Directory.Exists(path)) return path;
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        return Directory.Exists(standard) ? standard : null;
    }
}
