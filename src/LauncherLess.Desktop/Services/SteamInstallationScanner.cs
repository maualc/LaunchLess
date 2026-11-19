using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

public static class SteamInstallationScanner
{
    private static readonly object CacheGate = new();
    private static IReadOnlyDictionary<string, string> _snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private static string? _snapshotRoot;
    private static DateTimeOffset _snapshotAtUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromSeconds(20);

    public static IReadOnlyDictionary<string, string> Scan(string? steamRoot = null)
    {
        if (steamRoot is not null) return ScanCore(steamRoot);
        var root = ResolveSteamRoot();
        string normalizedRoot;
        try { normalizedRoot = string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        { return ScanCore(root); }
        lock (CacheGate)
        {
            if (string.Equals(normalizedRoot, _snapshotRoot, StringComparison.OrdinalIgnoreCase)
                && DateTimeOffset.UtcNow - _snapshotAtUtc < SnapshotLifetime)
                return _snapshot.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            _snapshot = ScanCore(root);
            _snapshotRoot = normalizedRoot;
            _snapshotAtUtc = DateTimeOffset.UtcNow;
            return _snapshot.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void InvalidateCache()
    {
        lock (CacheGate) _snapshotAtUtc = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// The picture of a Steam account as the Steam client keeps it on this PC (<c>config/avatarcache/&lt;steamid&gt;.png</c>), or null.
    /// </summary>
    public static string? AccountAvatarCache(string? steamId, string? steamRoot = null)
    {
        if (string.IsNullOrWhiteSpace(steamId) || steamId.Length > 20 || !steamId.All(char.IsAsciiDigit)) return null;
        steamRoot ??= ResolveSteamRoot();
        if (string.IsNullOrWhiteSpace(steamRoot)) return null;
        try
        {
            var path = Path.Combine(Path.GetFullPath(steamRoot), "config", "avatarcache", steamId + ".png");
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) { return null; }
    }

    private static string? ResolveSteamRoot()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue("SteamPath") as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { return null; }
    }

    private static IReadOnlyDictionary<string, string> ScanCore(string? steamRoot)
    {
        var installed = new Dictionary<string, string>();
        try
        {
            if (steamRoot is null)
                steamRoot = ResolveSteamRoot();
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
