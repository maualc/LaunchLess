using System.Collections.Concurrent;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// The pictures shipped with the app as Console backgrounds. Each one is a style of <see cref="ConsoleAmbientBackground"/>
/// (<c>wallpaper-&lt;id&gt;</c>), so it is stored, chosen and drawn like the generated backgrounds.
/// </summary>
internal static class ConsoleWallpapers
{
    public const string Prefix = "wallpaper-";

    /// <summary>The six shown first in the profile look, then the rest.</summary>
    public static IReadOnlyList<string> Featured { get; } =
    [
        "kanagawa",
        "tokyo-night-liftoff",
        "nord-black-moon",
        "ethereal-cosmic",
        "osaka-jade-glowing-city",
        "matte-black-ship-at-sea"
    ];

    public static IReadOnlyList<string> All { get; } =
    [
        .. Featured,
        "catppuccin-waves", "catppuccin-totoro", "catppuccin-blue-eye", "catppuccin-latte-color-fade",
        "ethereal-meadow", "ethereal-roadster-starlight",
        "everforest-tree-tops",
        "flexoki-light-orb",
        "gruvbox-the-backwater", "gruvbox-flower-basket", "gruvbox-village-square", "gruvbox-idyllic-procession", "gruvbox-leaves",
        "hackerman-synth-scape", "hackerman-geometric",
        "jade-horse-mountain-horses", "jade-horse-ink-horse", "jade-horse-carved-jade-horse",
        "last-horizon-new-horizons", "last-horizon-blink", "last-horizon-bokeh", "last-horizon-eyes-wide",
        "lumon-united-in-severance",
        "lupine-cherry-blossom-bokeh", "lupine-cherry-blossom-white", "lupine-pastel-clouds", "lupine-elegant-blue-wave", "lupine-abstract-wave",
        "matte-black-dark-waters", "matte-black-dot-hands",
        "miasma-crowned", "miasma-nature-of-fear",
        "nord-city-view", "nord-night-hawks",
        "osaka-jade-shaded-entrance", "osaka-jade-mountain-moon",
        "retro-82-gateway", "retro-82-in-the-groove", "retro-82-dusk-guardian", "retro-82-glassy-lines",
        "retro-82-zen-boat", "retro-82-abstract-pyramids", "retro-82-the-journey", "retro-82-glitter-glass",
        "ristretto-color-curves", "ristretto-launch", "ristretto-coffee-beans", "ristretto-industrial-moon",
        "rose-pine-funky-shapes", "rose-pine-dot-map",
        "solitude-ether", "solitude-on-pole", "solitude-wreckage", "solitude-climb", "solitude-eyed",
        "starship-starbase", "starship-flight14-dawn", "starship-engine-cluster", "starship-morning-pad",
        "tokyo-night-quattro", "tokyo-night-winding-road", "tokyo-night-swirl-buck", "tokyo-night-sunset-lake", "tokyo-night-sunset-palms",
        "vantablack-twisted-stairs", "vantablack-layers-deep", "vantablack-layers-stacked",
        "white-1", "white-2", "white-3"
    ];

    private static readonly HashSet<string> AllIds = new(All, StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string Id, int Width), BitmapSource> Cache = new();

    public static string Style(string id) => Prefix + id;

    public static bool IsWallpaperStyle(string? style) =>
        style is not null && style.StartsWith(Prefix, StringComparison.Ordinal) && AllIds.Contains(style[Prefix.Length..]);

    /// <summary>The localization resource key for a wallpaper id or style.</summary>
    public static string ResourceKey(string styleOrId)
    {
        var id = styleOrId.StartsWith(Prefix, StringComparison.Ordinal) ? styleOrId[Prefix.Length..] : styleOrId;
        return "ConsoleWallpaper" + string.Concat(
            id.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    /// <summary>The name shown for a wallpaper style, in the language of the app.</summary>
    public static string Name(string style) => LocalizationService.TranslateKey(ResourceKey(style));

    /// <summary>The picture of a wallpaper style decoded no larger than needed for <paramref name="width"/> pixels.</summary>
    public static BitmapSource? Image(string style, double width) =>
        IsWallpaperStyle(style) ? GetImage(style[Prefix.Length..], DecodeWidth(width)) : null;

    public static Task<BitmapSource?> ImageAsync(string style, double width)
    {
        if (!IsWallpaperStyle(style)) return Task.FromResult<BitmapSource?>(null);
        var id = style[Prefix.Length..];
        var decode = DecodeWidth(width);
        return Cache.TryGetValue((id, decode), out var cached)
            ? Task.FromResult<BitmapSource?>(cached)
            : Task.Run(() => GetImage(id, decode));
    }

    // Reuse a few decoded sizes across the cards, previews and full screen.
    private static int DecodeWidth(double width) => width <= 220 ? 220 : width <= 400 ? 360 : width <= 1300 ? 1280 : 0;

    private static BitmapSource? GetImage(string id, int decode)
    {
        if (Cache.TryGetValue((id, decode), out var cached)) return cached;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri($"pack://application:,,,/LaunchLess;component/Assets/Wallpapers/{id}.jpg", UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            // Bypass WPF's URI-only ImagingCache so decoding the same wallpaper at thumbnail width (220/360)
            // and full-screen width (1280/native) cannot reuse a WIC JPEG decoder with stale DCT LOD state.
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            if (decode > 0) image.DecodePixelWidth = decode;
            image.EndInit();
            image.Freeze();
            return Cache.GetOrAdd((id, decode), image);
        }
        catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException or FileFormatException) { return null; }
    }
}
