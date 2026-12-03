using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Globalization;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public static class GameArtworkResolver
{
    private const int MaxCachedSteamAssets = 8192;
    private static readonly ConcurrentDictionary<string, string?> SteamAssetCache = new(StringComparer.OrdinalIgnoreCase);

    public static void InvalidateCache() => SteamAssetCache.Clear();

    private static string? GetOrCacheSteamAsset(string cacheKey, Func<string?> resolve)
    {
        if (SteamAssetCache.TryGetValue(cacheKey, out var cached)) return cached;
        if (SteamAssetCache.Count >= MaxCachedSteamAssets) SteamAssetCache.Clear();
        var value = resolve();
        SteamAssetCache[cacheKey] = value;
        return value;
    }

    public static string? StoreCover(GameCopy copy) => copy.Store switch
    {
        "Epic" or "Amazon" or "Xbox" or "Itch" or "Emulador" => Existing(copy.CoverCachePath) ?? copy.CoverUrl,
        "GOG" => Existing(copy.CoverCachePath) ?? ValidGogAsset(copy.CoverUrl),
        "BattleNet" when !copy.IsRetired => Existing(copy.CoverCachePath) ?? copy.CoverUrl ?? AccountLibraries.BattleNetArtwork.Find(copy.ExternalId)?.Cover,
        _ => null
    };

    public static string? StoreBackground(GameCopy copy) => copy.Store switch
    {
        "Epic" or "Xbox" => Existing(copy.BackgroundCachePath) ?? copy.BackgroundUrl,
        "GOG" => Existing(copy.BackgroundCachePath) ?? ValidGogAsset(copy.BackgroundUrl),
        "BattleNet" when !copy.IsRetired => Existing(copy.BackgroundCachePath) ?? copy.BackgroundUrl ?? AccountLibraries.BattleNetArtwork.Find(copy.ExternalId)?.Background,
        _ => null
    };

    public static string? BattleNetLogo(GameCopy copy) => copy is { Store: "BattleNet", IsRetired: false }
        ? AccountLibraries.BattleNetArtwork.Find(copy.ExternalId)?.Logo : null;

    internal static bool IsExtensionlessGogAssetUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.IdnHost.Equals("gog-statics.com", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".gog-statics.com", StringComparison.OrdinalIgnoreCase))
        && string.IsNullOrEmpty(Path.GetExtension(uri.AbsolutePath));

    private static string? ValidGogAsset(string? url) =>
        string.IsNullOrWhiteSpace(url) || IsExtensionlessGogAssetUrl(url) ? null : url;

    private static string? Existing(string? path) => path is not null && File.Exists(path) ? path : null;
    private static readonly Lazy<string?> SteamDirectory = new(FindSteamDirectory);

    public static string? SteamLibraryHero(string? appId) =>
        uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0
            ? GetOrCacheSteamAsset("hero:" + id.ToString(CultureInfo.InvariantCulture),
                () => FindSteamLibraryAsset(appId, ["library_hero", "hero", "library_header", "header"]))
            : null;

    public static string? SteamLibraryLogo(string? appId) =>
        uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0
            ? GetOrCacheSteamAsset("logo:" + id.ToString(CultureInfo.InvariantCulture),
                () => FindSteamLibraryAsset(appId, ["logo", "library_logo"], pngOnly: true))
            : null;

    private static string? FindSteamLibraryAsset(string? appId, IReadOnlyList<string> namePrefixes, bool pngOnly = false)
    {
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0
            || SteamDirectory.Value is not { } root) return null;
        var directory = Path.Combine(root, "appcache", "librarycache", id.ToString(CultureInfo.InvariantCulture));
        if (!Directory.Exists(directory)) return null;
        try
        {
            var allowedExtensions = pngOnly ? new HashSet<string>([".png"], StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>([".png", ".jpg", ".jpeg"], StringComparer.OrdinalIgnoreCase);
            var directories = new[] { directory }.Concat(Directory.EnumerateDirectories(directory)
                .Where(path => !FileAttributesOf(path).HasFlag(FileAttributes.ReparsePoint)));
            var files = directories.SelectMany(path => Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly))
                .Where(path => allowedExtensions.Contains(Path.GetExtension(path)))
                .Where(path => !FileAttributesOf(path).HasFlag(FileAttributes.ReparsePoint))
                .Select(path => (Path: path, Name: Path.GetFileNameWithoutExtension(path)))
                .ToArray();
            foreach (var prefix in namePrefixes)
            {
                var match = files.Where(file => file.Name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                        || file.Name.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase)
                        || file.Name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase)
                        || file.Name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(file => file.Name.Contains("2x", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(file => file.Name.Length)
                    .Select(file => file.Path)
                    .FirstOrDefault();
                if (match is not null) return match;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }

    private static FileAttributes FileAttributesOf(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return FileAttributes.ReparsePoint; }
    }

    public static string? ForSteamApp(string? appId, string asset)
    {
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        var idText = id.ToString(CultureInfo.InvariantCulture);
        return GetOrCacheSteamAsset($"app:{idText}:{asset}", () =>
        {
            if (SteamDirectory.Value is { } root)
            {
                var local = FindSteamLibraryAsset(appId, [Path.GetFileNameWithoutExtension(asset)]);
                if (local is not null) return local;
                var cached = Path.Combine(root, "appcache", "librarycache", idText, asset);
                if (File.Exists(cached))
                {
                    return cached;
                }
            }

            return $"https://cdn.akamai.steamstatic.com/steam/apps/{id}/{asset}";
        });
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
