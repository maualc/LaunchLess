using System.Windows;
using System.Windows.Media;

namespace LauncherLess.Desktop.Services;

/// <summary>Applies the user's saved native application palette to WPF resources.</summary>
internal static class AppearancePaletteService
{
    public const string SurfaceKey = "appearance.surfacePalette";
    public const string AccentKey = "appearance.accentPalette";
    public static event EventHandler? Changed;

    public static string SurfacePalette { get; private set; } = "charcoal";
    public static string AccentPalette { get; private set; } = "neutral";
    public static bool HighContrast { get; private set; }

    public static async Task LoadAsync(Infrastructure.LibraryStore store)
    {
        SurfacePalette = NormalizeSurface(await store.GetPreferenceAsync(SurfaceKey));
        AccentPalette = NormalizeAccent(await store.GetPreferenceAsync(AccentKey));
        HighContrast = string.Equals(await store.GetPreferenceAsync("desktop.accessibility.highContrast"), "true", StringComparison.OrdinalIgnoreCase);
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
    }

    public static string NormalizeSurface(string? value) => value is "oled" or "soft" or "midnight" or "warm" ? value
        : AppearanceThemeCatalog.Find(value) is { } theme ? theme.Key : "charcoal";
    public static string NormalizeAccent(string? value) => value is "blue" or "violet" or "green" or "amber" or "red" or "windows" ? value
        : AppearanceThemeCatalog.Find(value) is { } theme ? theme.Key : "neutral";

    /// <summary>The theme both the surface and the accent come from, or null when they are not the same theme.</summary>
    public static AppearanceTheme? ActiveTheme(string? surface, string? accent) =>
        AppearanceThemeCatalog.Find(surface) is { } theme && AppearanceThemeCatalog.Find(accent) == theme ? theme : null;

    public static async Task SetSurfaceAsync(Infrastructure.LibraryStore store, string value)
    {
        var normalized = NormalizeSurface(value);
        await store.SetPreferenceAsync(SurfaceKey, normalized);
        SurfacePalette = normalized;
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static async Task SetAccentAsync(Infrastructure.LibraryStore store, string value)
    {
        var normalized = NormalizeAccent(value);
        await store.SetPreferenceAsync(AccentKey, normalized);
        AccentPalette = normalized;
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static async Task SetHighContrastAsync(Infrastructure.LibraryStore store, bool enabled)
    {
        await store.SetPreferenceAsync("desktop.accessibility.highContrast", enabled ? "true" : "false");
        HighContrast = enabled;
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyInMemory(string surface, string accent, bool highContrast)
    {
        SurfacePalette = NormalizeSurface(surface);
        AccentPalette = NormalizeAccent(accent);
        HighContrast = highContrast;
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Refresh()
    {
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Apply(ResourceDictionary resources, bool highContrast, string? surfacePalette = null, string? accentPalette = null)
    {
        var surfaceKey = NormalizeSurface(surfacePalette ?? SurfacePalette);
        var colors = AppearanceThemeCatalog.Find(surfaceKey)?.Surface ?? surfaceKey switch
        {
            "oled" => new[] { "#000000", "#050505", "#0E0E0E", "#171717", "#393939", "#F5F5F5", "#BDBDBD", "#292929", "#373737" },
            "soft" => new[] { "#202020", "#191919", "#262626", "#303030", "#505050", "#F5F5F5", "#C2C2C2", "#3A3A3A", "#474747" },
            "midnight" => new[] { "#0C1420", "#101A28", "#172334", "#202E40", "#3B4A5E", "#F2F5FA", "#B7C3D2", "#29384A", "#36465A" },
            "warm" => new[] { "#171310", "#1D1814", "#28221D", "#342C25", "#51453A", "#F5F1EC", "#C8BEB3", "#40362E", "#50443A" },
            _ => new[] { "#101010", "#151515", "#1D1D1D", "#282828", "#454545", "#F2F2F2", "#B3B3B3", "#333333", "#3D3D3D" }
        };
        var accentKey = NormalizeAccent(accentPalette ?? AccentPalette);
        var accent = AppearanceThemeCatalog.Find(accentKey)?.Accent ?? accentKey switch
        {
            "blue" => "#78B7FF", "violet" => "#BEA0FF", "green" => "#81D6A1",
            "amber" => "#F2C66D", "red" => "#FF9299",
            "windows" => ColorToHex(SystemParameters.WindowGlassColor), _ => "#E6E6E6"
        };
        var accentText = ContrastText(accent);
        var selected = new Dictionary<string, string>
        {
            ["CanvasBrush"] = colors[0], ["SidebarBrush"] = colors[1], ["SurfaceBrush"] = colors[2],
            ["DetailSurfaceBrush"] = colors[2], ["RaisedBrush"] = colors[3], ["LineBrush"] = colors[4],
            ["TextBrush"] = colors[5], ["MutedBrush"] = colors[6], ["HoverBrush"] = colors[7],
            ["SelectedBrush"] = colors[8], ["AccentBrush"] = accent, ["AccentTextBrush"] = accentText,
            ["PlayBrush"] = "#E6E6E6", ["PlayTextBrush"] = "#101010", ["ErrorBrush"] = "#D0D0D0",
            ["DownloadReadBrush"] = colors[6], ["DownloadWriteBrush"] = "#777777"
        };
        if (highContrast)
        {
            selected["CanvasBrush"] = selected["SidebarBrush"] = selected["SurfaceBrush"] = selected["DetailSurfaceBrush"] = "#000000";
            selected["RaisedBrush"] = "#111111"; selected["LineBrush"] = selected["TextBrush"] = selected["MutedBrush"] = selected["AccentBrush"] = "#FFFFFF";
            selected["AccentTextBrush"] = selected["PlayTextBrush"] = "#000000"; selected["PlayBrush"] = "#FFFFFF";
        }
        foreach (var (key, value) in selected)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
            brush.Freeze();
            resources[key] = brush;
        }
        // the generated background the theme proposes, for a Console background that follows the theme
        resources[Presentation.ConsoleAmbientBackground.ThemeStyleResourceKey] =
            AppearanceThemeCatalog.Find(surfaceKey)?.Backdrop ?? Presentation.ConsoleAmbientBackground.DefaultStyle;
    }

    private static string ColorToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static string ContrastText(string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        var luminance = .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
        return luminance >= .179 ? "#101010" : "#FFFFFF";
    }

    private static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
}
