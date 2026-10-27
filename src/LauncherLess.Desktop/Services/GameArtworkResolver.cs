using Microsoft.Win32;
using System.Globalization;

namespace LauncherLess.Desktop.Services;

public static class GameArtworkResolver
{
    private static readonly Lazy<string?> SteamDirectory = new(FindSteamDirectory);

    public static string? ForSteamApp(string? appId, string asset)
    {
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        if (SteamDirectory.Value is { } root)
        {
            var cached = Path.Combine(root, "appcache", "librarycache", id.ToString(CultureInfo.InvariantCulture), asset);
            if (File.Exists(cached))
            {
                return cached;
            }
        }

        return $"https://cdn.akamai.steamstatic.com/steam/apps/{id}/{asset}";
    }

    private static string? FindSteamDirectory()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string path && Directory.Exists(path))
            {
                return path;
            }
        }
        catch (System.Security.SecurityException)
        {
        }

        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        return Directory.Exists(standard) ? standard : null;
    }
}
