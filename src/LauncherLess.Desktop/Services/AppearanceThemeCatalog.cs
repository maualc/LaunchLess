using System.Windows.Media;

namespace LauncherLess.Desktop.Services;

/// <summary>
/// A named colour theme: the nine surface and text colours the interface paints with (in the order used by
/// <see cref="AppearancePaletteService"/>: canvas, sidebar, surface, raised, line, text, muted, hover, selected) and its accent.
/// Choosing a theme stores <c>theme:&lt;id&gt;</c> as the surface and accent palette, so it reuses the existing preferences.
/// <paramref name="Backdrop"/> is the generated background the theme proposes (one of the theme styles of the Console background).
/// </summary>
internal sealed record AppearanceTheme(string Id, string Name, string[] Surface, string Accent, string Backdrop = "theme-gradient")
{
    public string Key => AppearanceThemeCatalog.Prefix + Id;
}

internal static class AppearanceThemeCatalog
{
    public const string Prefix = "theme:";

    // The colour values come from the published palettes of the schemes named here; see Assets/Themes/THIRD_PARTY.md.
    public static IReadOnlyList<AppearanceTheme> All { get; } =
    [
        new("catppuccin", "Catppuccin", ["#11111B", "#181825", "#1E1E2E", "#313244", "#45475A", "#CDD6F4", "#A6ADC8", "#3A3B4F", "#494B61"], "#89B4FA", "theme-dots"),
        new("nord", "Nord", ["#242933", "#2A303B", "#2E3440", "#3B4252", "#4C566A", "#ECEFF4", "#B8C1D1", "#434C5E", "#505B70"], "#88C0D0", "theme-gradient"),
        new("gruvbox", "Gruvbox", ["#1D2021", "#202324", "#282828", "#3C3836", "#665C54", "#EBDBB2", "#B7A890", "#45403D", "#504945"], "#FABD2F", "theme-grid"),
        new("tokyo-night", "Tokyo Night", ["#16161E", "#1A1B26", "#1F2335", "#292E42", "#414868", "#C0CAF5", "#9AA5CE", "#2F3549", "#3B4261"], "#7AA2F7", "theme-glow"),
        new("rose-pine", "Rosé Pine", ["#14121F", "#191724", "#1F1D2E", "#26233A", "#524F67", "#E0DEF4", "#908CAA", "#2D2A42", "#403D52"], "#C4A7E7", "theme-lines"),
        new("kanagawa", "Kanagawa", ["#16161D", "#181820", "#1F1F28", "#2A2A37", "#54546D", "#DCD7BA", "#A6A38C", "#363646", "#43435A"], "#7E9CD8", "theme-gradient"),
        new("everforest", "Everforest", ["#232A2E", "#272E33", "#2D353B", "#343F44", "#4F585E", "#D3C6AA", "#A8B3AA", "#3D484D", "#475258"], "#A7C080", "theme-dots"),
        new("ethereal", "Ethereal", ["#030610", "#040816", "#060B1E", "#171928", "#494045", "#FFCEAD", "#C9B8A6", "#262431", "#353039"], "#7D82D9", "theme-glow"),
        new("hackerman", "Hackerman", ["#06060C", "#080910", "#0B0C16", "#1A1C26", "#444B55", "#DDF7FF", "#B5C5DB", "#262B34", "#333942"], "#82FB9C", "theme-grid"),
        new("matte-black", "Matte Black", ["#090909", "#0D0D0D", "#121212", "#1E1E1E", "#404040", "#BEBEBE", "#8A8A8D", "#282828", "#333333"], "#E68E0D", "theme-gradient"),
        new("osaka-jade", "Osaka Jade", ["#090F0D", "#0C1512", "#111C18", "#212A23", "#4F5342", "#F7E8B2", "#D6D5BC", "#2F372C", "#3D4335"], "#509475", "theme-lines"),
        new("retro-82", "Retro 82", ["#020C17", "#031222", "#05182E", "#162637", "#464D50", "#F6DCAC", "#A7C9C6", "#24313E", "#333D46"], "#FAA968", "theme-grid"),
        new("ristretto", "Ristretto", ["#181414", "#211B1B", "#2C2525", "#393232", "#5E5656", "#E6D9DB", "#C3B7B8", "#443C3D", "#4F4748"], "#F38D70", "theme-glow"),
        new("vantablack", "Vantablack", ["#000000", "#050505", "#090909", "#141414", "#454545", "#FFFFFF", "#ECECEC", "#212121", "#303030"], "#8D8D8D", "theme-dots"),
        new("glacier", "Glaciar", ["#0B1216", "#101B21", "#16242D", "#25333C", "#515E66", "#F2FCFF", "#D6E2EE", "#334048", "#404D55"], "#8BC9EB", "theme-gradient"),
        new("miasma", "Miasma", ["#121212", "#191919", "#222222", "#2D2D2C", "#4D4D48", "#C2C2B0", "#98988A", "#373734", "#40403D"], "#78824B", "theme-lines"),
        new("solitude", "Solitude", ["#080A0B", "#0C0E10", "#101315", "#1D2022", "#424546", "#CACCCC", "#CBC2BE", "#282B2D", "#333638"], "#798186", "theme-dots"),
        new("last-horizon", "Last Horizon", ["#060606", "#090809", "#0C0B0C", "#1D1C1D", "#4C4C4D", "#FAFCFB", "#CFD3CD", "#2B2A2B", "#393939"], "#B59790", "theme-glow")
    ];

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

    private static double Luminance(string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        return .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
    }

    private static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
}
