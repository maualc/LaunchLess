using System.Globalization;

namespace LaunchLess.Desktop.Services;

internal enum AppearanceThemeMode
{
    Dark,
    Light
}

/// <summary>
/// A named colour theme: the nine surface and text colours the interface paints with (in the order used by
/// the appearance palette: canvas, sidebar, surface, raised, line, text, muted, hover, selected) and its accent.
/// Choosing a theme stores <c>theme:&lt;id&gt;</c> as the surface and accent palette, so it reuses the existing preferences.
/// <paramref name="Backdrop"/> is the default wallpaper or generated backdrop style the theme proposes.
/// </summary>
internal sealed record AppearanceTheme(
    string Id,
    string Name,
    string[] Surface,
    string Accent,
    string Backdrop = "black-stars",
    AppearanceThemeMode Mode = AppearanceThemeMode.Dark)
{
    public string Key => AppearanceThemeCatalog.Prefix + Id;
    public bool IsLight => Mode == AppearanceThemeMode.Light;
    public string Selection => Surface[8];
    public string Muted => Surface[6];
}

internal static class AppearanceThemeCatalog
{
    public const string Prefix = "theme:";
    private static volatile IReadOnlyList<AppearanceTheme> _pluginThemes = [];

    // The colour values and theme wallpapers come from the published palettes and Omarchy; see Assets/Themes/THIRD_PARTY.md.
    private static readonly IReadOnlyList<AppearanceTheme> BuiltIn =
    [
        new("catppuccin", "Catppuccin", ["#11111B", "#181825", "#1E1E2E", "#313244", "#45475A", "#CDD6F4", "#A6ADC8", "#3A3B4F", "#494B61"], "#89B4FA", "wallpaper-catppuccin-waves", AppearanceThemeMode.Dark),
        new("nord", "Nord", ["#242933", "#2A303B", "#2E3440", "#3B4252", "#4C566A", "#ECEFF4", "#B8C1D1", "#434C5E", "#505B70"], "#88C0D0", "wallpaper-nord-black-moon", AppearanceThemeMode.Dark),
        new("gruvbox", "Gruvbox", ["#1D2021", "#202324", "#282828", "#3C3836", "#665C54", "#EBDBB2", "#B7A890", "#45403D", "#504945"], "#FABD2F", "wallpaper-gruvbox-the-backwater", AppearanceThemeMode.Dark),
        new("tokyo-night", "Tokyo Night", ["#16161E", "#1A1B26", "#1F2335", "#292E42", "#414868", "#C0CAF5", "#9AA5CE", "#2F3549", "#3B4261"], "#7AA2F7", "wallpaper-tokyo-night-liftoff", AppearanceThemeMode.Dark),
        new("rose-pine", "Rosé Pine", ["#14121F", "#191724", "#1F1D2E", "#26233A", "#524F67", "#E0DEF4", "#908CAA", "#2D2A42", "#403D52"], "#C4A7E7", "wallpaper-rose-pine-funky-shapes", AppearanceThemeMode.Dark),
        new("kanagawa", "Kanagawa", ["#16161D", "#181820", "#1F1F28", "#2A2A37", "#54546D", "#DCD7BA", "#A6A38C", "#363646", "#43435A"], "#7E9CD8", "wallpaper-kanagawa", AppearanceThemeMode.Dark),
        new("everforest", "Everforest", ["#232A2E", "#272E33", "#2D353B", "#343F44", "#4F585E", "#D3C6AA", "#A8B3AA", "#3D484D", "#475258"], "#A7C080", "wallpaper-everforest-tree-tops", AppearanceThemeMode.Dark),
        new("ethereal", "Ethereal", ["#030610", "#040816", "#060B1E", "#171928", "#494045", "#FFCEAD", "#C9B8A6", "#262431", "#353039"], "#7D82D9", "wallpaper-ethereal-cosmic", AppearanceThemeMode.Dark),
        new("hackerman", "Hackerman", ["#06060C", "#080910", "#0B0C16", "#1A1C26", "#444B55", "#DDF7FF", "#B5C5DB", "#262B34", "#333942"], "#82FB9C", "wallpaper-hackerman-synth-scape", AppearanceThemeMode.Dark),
        new("matte-black", "Matte Black", ["#090909", "#0D0D0D", "#121212", "#1E1E1E", "#404040", "#BEBEBE", "#8A8A8D", "#282828", "#333333"], "#E68E0D", "wallpaper-matte-black-ship-at-sea", AppearanceThemeMode.Dark),
        new("osaka-jade", "Osaka Jade", ["#090F0D", "#0C1512", "#111C18", "#212A23", "#4F5342", "#F7E8B2", "#D6D5BC", "#2F372C", "#3D4335"], "#509475", "wallpaper-osaka-jade-glowing-city", AppearanceThemeMode.Dark),
        new("retro-82", "Retro 82", ["#020C17", "#031222", "#05182E", "#162637", "#464D50", "#F6DCAC", "#A7C9C6", "#24313E", "#333D46"], "#FAA968", "wallpaper-retro-82-gateway", AppearanceThemeMode.Dark),
        new("ristretto", "Ristretto", ["#181414", "#211B1B", "#2C2525", "#393232", "#5E5656", "#E6D9DB", "#C3B7B8", "#443C3D", "#4F4748"], "#F38D70", "wallpaper-ristretto-color-curves", AppearanceThemeMode.Dark),
        new("vantablack", "Vantablack", ["#000000", "#050505", "#090909", "#141414", "#454545", "#FFFFFF", "#ECECEC", "#212121", "#303030"], "#8D8D8D", "wallpaper-vantablack-twisted-stairs", AppearanceThemeMode.Dark),
        new("glacier", "Glaciar", ["#0B1216", "#101B21", "#16242D", "#25333C", "#515E66", "#F2FCFF", "#D6E2EE", "#334048", "#404D55"], "#8BC9EB", "wallpaper-lumon-united-in-severance", AppearanceThemeMode.Dark),
        new("miasma", "Miasma", ["#121212", "#191919", "#222222", "#2D2D2C", "#4D4D48", "#C2C2B0", "#98988A", "#373734", "#40403D"], "#78824B", "wallpaper-miasma-crowned", AppearanceThemeMode.Dark),
        new("solitude", "Solitude", ["#080A0B", "#0C0E10", "#101315", "#1D2022", "#424546", "#CACCCC", "#CBC2BE", "#282B2D", "#333638"], "#798186", "wallpaper-solitude-ether", AppearanceThemeMode.Dark),
        new("last-horizon", "Last Horizon", ["#060606", "#090809", "#0C0B0C", "#1D1C1D", "#4C4C4D", "#FAFCFB", "#CFD3CD", "#2B2A2B", "#393939"], "#B59790", "wallpaper-last-horizon-new-horizons", AppearanceThemeMode.Dark),
        new("catppuccin-latte", "Catppuccin Latte", ["#EFF1F5", "#E6E9EF", "#FFFFFF", "#DCE0E8", "#B6BCCB", "#3C3F56", "#555870", "#D0D4DF", "#C3C8D6"], "#1E66F5", "wallpaper-catppuccin-latte-color-fade", AppearanceThemeMode.Light),
        new("flexoki-light", "Flexoki Light", ["#FFFCF0", "#F2F0E5", "#FFFFFF", "#E6E4D9", "#C9C7BC", "#100F0F", "#545350", "#DBD9CE", "#CECDC3"], "#205EA6", "wallpaper-flexoki-light-orb", AppearanceThemeMode.Light),
        new("rose-pine-dawn", "Rosé Pine Dawn", ["#FAF4ED", "#F2E9E1", "#FFFAF3", "#E4DFDE", "#C6C1C5", "#4B4668", "#595575", "#EAE1D8", "#DDD5CF"], "#7A6394", "wallpaper-lupine-cherry-blossom-white", AppearanceThemeMode.Light),
        new("white", "Blanco neutro", ["#F7F7F7", "#EFEFEF", "#FFFFFF", "#E6E6E6", "#C5C5C5", "#141414", "#525252", "#DCDCDC", "#CFCFCF"], "#1F1F1F", "wallpaper-white-1", AppearanceThemeMode.Light)
    ];

    public static IReadOnlyList<AppearanceTheme> All => _pluginThemes.Count == 0
        ? BuiltIn
        : [.. BuiltIn, .. _pluginThemes];

    public static IReadOnlyList<AppearanceTheme> Dark => All.Where(t => !t.IsLight).ToArray();
    public static IReadOnlyList<AppearanceTheme> Light => All.Where(t => t.IsLight).ToArray();

    internal static void SetPluginThemes(IReadOnlyList<AppearanceTheme> themes)
    {
        var builtInIds = BuiltIn.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pluginThemes = themes
            .Where(t => !builtInIds.Contains(t.Id))
            .DistinctBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsThemeKey(string? value) => value is not null && value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Finds a theme by its stored key (<c>theme:nord</c>); anything else, including built-in palettes, gives null.</summary>
    public static AppearanceTheme? Find(string? key) => IsThemeKey(key)
        ? All.FirstOrDefault(theme => string.Equals(theme.Key, key, StringComparison.OrdinalIgnoreCase))
        : null;

    /// <summary>WCAG contrast ratio between two <c>#RRGGBB</c> colours.</summary>
    public static double ContrastRatio(string first, string second)
    {
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    /// <summary>True when a <c>#RRGGBB</c> colour has high relative luminance (light theme canvas).</summary>
    public static bool IsLightColor(string value) => Luminance(value) >= 0.45;

    internal static double Luminance(string value)
    {
        var rgb = int.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return .2126 * Linear((rgb >> 16 & 255) / 255d) + .7152 * Linear((rgb >> 8 & 255) / 255d) + .0722 * Linear((rgb & 255) / 255d);
    }

    private static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
}
