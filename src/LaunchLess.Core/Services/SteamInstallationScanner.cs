using System.Globalization;
using System.Text.RegularExpressions;
using LaunchLess.Core.Platform;

namespace LaunchLess.Desktop.Services;

public sealed record SteamInstalledGame(string AppId, string Title, string InstallDirectory);

public static partial class SteamInstallationScanner
{
    private static readonly object CacheGate = new();
    private static IReadOnlyDictionary<string, string> _snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private static string? _snapshotRoot;
    private static DateTimeOffset _snapshotAtUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromSeconds(20);
    private static Func<string?> _locateSteamRoot = () => null;

    internal static void SetRootLocator(Func<string?> locate)
    {
        _locateSteamRoot = locate;
        InvalidateCache();
    }

    public static IReadOnlyDictionary<string, string> Scan(string? steamRoot = null)
    {
        if (steamRoot is not null) return ScanCore(steamRoot);
        var root = _locateSteamRoot();
        string normalizedRoot;
        try { normalizedRoot = string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        { return ScanCore(root); }
        lock (CacheGate)
        {
            if (string.Equals(normalizedRoot, _snapshotRoot, FileSystemPaths.Comparison)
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
        steamRoot ??= _locateSteamRoot();
        if (string.IsNullOrWhiteSpace(steamRoot)) return null;
        try
        {
            var path = Path.Combine(Path.GetFullPath(steamRoot), "config", "avatarcache", steamId + ".png");
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) { return null; }
    }

    private static IReadOnlyDictionary<string, string> ScanCore(string? steamRoot) =>
        ReadInstalledGames(steamRoot ?? _locateSteamRoot())
            .ToDictionary(game => game.AppId, game => game.InstallDirectory, StringComparer.Ordinal);

    public static IReadOnlyList<SteamInstalledGame> ReadInstalledGames(string? steamRoot)
    {
        if (string.IsNullOrWhiteSpace(steamRoot)) return [];

        var installed = new Dictionary<string, SteamInstalledGame>(StringComparer.Ordinal);
        foreach (var root in ReadLibraryRoots(steamRoot))
        {
            var apps = Path.Combine(root, "steamapps");
            if (!Directory.Exists(apps)) continue;
            try
            {
                foreach (var manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
                {
                    try
                    {
                        var fields = ReadFields(File.ReadAllText(manifest));
                        var id = fields.GetValueOrDefault("appid");
                        if (!uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0
                            || !uint.TryParse(fields.GetValueOrDefault("StateFlags"), NumberStyles.None, CultureInfo.InvariantCulture, out var flags)
                            || (flags & 4) == 0) continue;
                        var directory = fields.GetValueOrDefault("installdir");
                        if (string.IsNullOrWhiteSpace(directory) || directory != Path.GetFileName(directory)
                            || directory is "." or ".." || directory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                        var path = Path.Combine(apps, "common", directory);
                        var title = fields.GetValueOrDefault("name");
                        if (Directory.Exists(path))
                        {
                            var key = appId.ToString(CultureInfo.InvariantCulture);
                            installed[key] = new(key, string.IsNullOrWhiteSpace(title) ? directory : title, path);
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }

        return installed.Values.ToArray();
    }

    internal static IReadOnlyCollection<string> ReadLibraryRoots(string steamRoot)
    {
        var roots = new HashSet<string>(FileSystemPaths.Comparer);
        try
        {
            roots.Add(Path.GetFullPath(steamRoot));
            var libraries = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(libraries))
            {
                foreach (Match match in LibraryPathPattern().Matches(File.ReadAllText(libraries)))
                {
                    var path = UnescapeToken(match.Groups[1].Value);
                    if (Path.IsPathFullyQualified(path)) roots.Add(Path.GetFullPath(path));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }

        return roots;
    }

    private const string QuotedToken = """
        "((?:\\["\\]|[^"\\]|\\(?!["\\]))*)"
        """;

    [GeneratedRegex("\"path\"\\s+" + QuotedToken, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LibraryPathPattern();

    [GeneratedRegex("\"(appid|StateFlags|installdir|name)\"\\s+" + QuotedToken,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ManifestFieldPattern();

    [GeneratedRegex(@"\\([""\\])")]
    private static partial Regex EscapedTokenCharacter();

    private static string UnescapeToken(string value) => EscapedTokenCharacter().Replace(value, "$1");

    private static Dictionary<string, string> ReadFields(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ManifestFieldPattern().Matches(text))
            fields.TryAdd(match.Groups[1].Value, UnescapeToken(match.Groups[2].Value));

        return fields;
    }
}
