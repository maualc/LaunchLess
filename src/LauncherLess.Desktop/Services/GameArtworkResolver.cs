using Microsoft.Win32;
using System.Globalization;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services;

public static class GameArtworkResolver
{
    public static string? EpicCover(GameCopy copy) => copy.Store is "Epic" or "GOG" or "Amazon" ? Existing(copy.CoverCachePath) ?? copy.CoverUrl : null;
    public static string? EpicBackground(GameCopy copy) => copy.Store == "Epic" ? Existing(copy.BackgroundCachePath) ?? copy.BackgroundUrl : null;
    private static string? Existing(string? path) => path is not null && File.Exists(path) ? path : null;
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
