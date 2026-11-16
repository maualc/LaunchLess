using System.Windows.Media;

namespace LauncherLess.Desktop.Services;

/// <summary>
/// A named colour theme: the nine surface and text colours the interface paints with (in the order used by
/// <see cref="AppearancePaletteService"/>: canvas, sidebar, surface, raised, line, text, muted, hover, selected) and its accent.
/// Choosing a theme stores <c>theme:&lt;id&gt;</c> as the surface and accent palette, so it reuses the existing preferences.
/// </summary>
internal sealed record AppearanceTheme(string Id, string Name, string[] Surface, string Accent)
{
    public string Key => AppearanceThemeCatalog.Prefix + Id;
}

internal static class AppearanceThemeCatalog
{
    public const string Prefix = "theme:";

    // The colour values come from the published palettes of the schemes named here; see Assets/Themes/THIRD_PARTY.md.
    public static IReadOnlyList<AppearanceTheme> All { get; } =
    [
        new("catppuccin", "Catppuccin", ["#11111B", "#181825", "#1E1E2E", "#313244", "#45475A", "#CDD6F4", "#A6ADC8", "#3A3B4F", "#494B61"], "#89B4FA"),
        new("nord", "Nord", ["#242933", "#2A303B", "#2E3440", "#3B4252", "#4C566A", "#ECEFF4", "#B8C1D1", "#434C5E", "#505B70"], "#88C0D0"),
        new("gruvbox", "Gruvbox", ["#1D2021", "#202324", "#282828", "#3C3836", "#665C54", "#EBDBB2", "#B7A890", "#45403D", "#504945"], "#FABD2F"),
        new("tokyo-night", "Tokyo Night", ["#16161E", "#1A1B26", "#1F2335", "#292E42", "#414868", "#C0CAF5", "#9AA5CE", "#2F3549", "#3B4261"], "#7AA2F7"),
        new("rose-pine", "Rosé Pine", ["#14121F", "#191724", "#1F1D2E", "#26233A", "#524F67", "#E0DEF4", "#908CAA", "#2D2A42", "#403D52"], "#C4A7E7"),
        new("kanagawa", "Kanagawa", ["#16161D", "#181820", "#1F1F28", "#2A2A37", "#54546D", "#DCD7BA", "#A6A38C", "#363646", "#43435A"], "#7E9CD8"),
        new("everforest", "Everforest", ["#232A2E", "#272E33", "#2D353B", "#343F44", "#4F585E", "#D3C6AA", "#A8B3AA", "#3D484D", "#475258"], "#A7C080")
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
