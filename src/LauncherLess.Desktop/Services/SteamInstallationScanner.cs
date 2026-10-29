using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

public static class SteamInstallationScanner
{
    public static IReadOnlyDictionary<string, string> Scan(string? steamRoot = null)
    {
        var installed = new Dictionary<string, string>();
        try
        {
            if (steamRoot is null)
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                steamRoot = key?.GetValue("SteamPath") as string;
            }
            if (string.IsNullOrWhiteSpace(steamRoot)) return installed;
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(steamRoot) };
            var libraries = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(libraries))
                foreach (Match match in Regex.Matches(File.ReadAllText(libraries), "\"path\"\\s+\"([^\"]+)\""))
                    roots.Add(Path.GetFullPath(match.Groups[1].Value.Replace(@"\\", @"\")));
            foreach (var root in roots)
            {
                var apps = Path.Combine(root, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
                {
                    try
                    {
                        var text = File.ReadAllText(manifest);
                        var id = Value(text, "appid"); var directory = Value(text, "installdir");
                        if (!uint.TryParse(Value(text, "StateFlags"), out var flags) || (flags & 4) == 0) continue;
                        if (!uint.TryParse(id, out _) || string.IsNullOrWhiteSpace(directory) || directory != Path.GetFileName(directory) || directory is "." or ".." || directory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                        var path = Path.GetFullPath(Path.Combine(apps, "common", directory));
                        if (Directory.Exists(path)) installed[id] = path;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }
        return installed;
    }
    private static string Value(string text, string key) => Regex.Match(text, "\"" + key + "\"\\s+\"([^\"]*)\"").Groups[1].Value;
}
