namespace LaunchLess.Desktop.Services;

/// <summary>
/// Cross-platform catalog of Console background preference keys, theme-reactive generated motifs,
/// bundled wallpapers, and built-in avatar seeds shared by Windows and Linux.
/// </summary>
public static class ConsoleBackgroundCatalogCore
{
    public const string PreferenceKey = "controller.background";
    public const string ImagePreferenceKey = "controller.background.image";
    public const string ShadingPreferenceKey = "controller.background.shading";
    public const string GameArtPreferenceKey = "controller.background.gameArt";
    public const string SteamVideoPreferenceKey = "controller.background.steamVideo";
    public const string DefaultStyle = "black-stars";
    public const string ThemeDefaultStyle = "theme-default";
    public const string ThemeStyleResourceKey = "ConsoleThemeBackdropStyle";
    public const string WallpaperPrefix = "wallpaper-";

    public const string MotifGradient = "motif-gradient";
    public const string MotifDots = "motif-dots";
    public const string MotifGrid = "motif-grid";
    public const string MotifDiagonals = "motif-diagonals";
    public const string MotifWaves = "motif-waves";
    public const string MotifGlow = "motif-glow";

    public static IReadOnlyList<string> GeneratedMotifs { get; } =
    [
        MotifGradient,
        MotifDots,
        MotifGrid,
        MotifDiagonals,
        MotifWaves,
        MotifGlow
    ];

    public static IReadOnlyList<string> FeaturedWallpapers { get; } =
    [
        "kanagawa",
        "tokyo-night-liftoff",
        "nord-black-moon",
        "ethereal-cosmic",
        "osaka-jade-glowing-city",
        "matte-black-ship-at-sea"
    ];

    public static IReadOnlyList<string> AllWallpapers { get; } =
    [
        .. FeaturedWallpapers,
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

    public const string BuiltInAvatarStyle = "lorelei";
    public static IReadOnlyList<string> BuiltInAvatarSeeds { get; } = ["atlas", "comet", "luna", "nova", "orbit", "vega"];

    private static readonly HashSet<string> AllWallpaperIds = new(AllWallpapers, StringComparer.Ordinal);

    public static bool IsGeneratedMotif(string? style) =>
        style is MotifGradient or MotifDots or MotifGrid or MotifDiagonals or MotifWaves or MotifGlow;

    public static string MotifResourceKey(string style) => style switch
    {
        MotifGradient => "ConsoleBackdropThemeGradient",
        MotifDots => "ConsoleBackdropThemeDots",
        MotifGrid => "ConsoleBackdropThemeGrid",
        MotifDiagonals => "ConsoleBackdropThemeDiagonals",
        MotifWaves => "ConsoleBackdropThemeWaves",
        MotifGlow => "ConsoleBackdropThemeGlow",
        _ => "ConsoleBackdropThemeGradient"
    };

    public static string WallpaperStyle(string id) => WallpaperPrefix + id;

    public static bool IsWallpaperStyle(string? style) =>
        style is not null && style.StartsWith(WallpaperPrefix, StringComparison.Ordinal)
        && AllWallpaperIds.Contains(style[WallpaperPrefix.Length..]);

    public static string WallpaperResourceKey(string styleOrId)
    {
        var id = styleOrId.StartsWith(WallpaperPrefix, StringComparison.Ordinal) ? styleOrId[WallpaperPrefix.Length..] : styleOrId;
        return "ConsoleWallpaper" + string.Concat(
            id.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    public static string WallpaperName(string style) => LocalizationService.TranslateKey(WallpaperResourceKey(style));

    public static string NormalizeStyle(string? value) =>
        value is "black-waves" or "blue-waves" or "pink-waves" or "red-waves" or "black-stars" or ThemeDefaultStyle
        || IsGeneratedMotif(value)
        || IsWallpaperStyle(value)
            ? value!
            : DefaultStyle;

    public static string ResolveStyle(string? style, string? themeStyle) =>
        NormalizeStyle(style) is var normalized && normalized == ThemeDefaultStyle
            ? NormalizeStyle(themeStyle) is var proposed && proposed != ThemeDefaultStyle ? proposed : DefaultStyle
            : normalized;

    public static string NormalizeShading(string? value) => value is "none" or "soft" or "strong" ? value : "normal";
}
