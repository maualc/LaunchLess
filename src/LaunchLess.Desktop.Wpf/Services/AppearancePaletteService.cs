using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace LaunchLess.Desktop.Services;

/// <summary>Applies the user's saved native application palette to WPF resources.</summary>
internal static partial class AppearancePaletteService
{
    public const string SurfaceKey = AppearancePaletteCore.SurfaceKey;
    public const string AccentKey = AppearancePaletteCore.AccentKey;
    public const string UserPalettesKey = AppearancePaletteCore.UserPalettesKey;
    public const string UserPrefix = AppearancePaletteCore.UserPrefix;
    public const int MaximumUserPalettes = AppearancePaletteCore.MaximumUserPalettes;
    public static event EventHandler? Changed;

    /// <summary>The resource each surface colour paints, in the order the palettes list them.</summary>
    public static IReadOnlyList<string> SurfaceRoles => AppearancePaletteCore.SurfaceRoles;

    public static string SurfacePalette { get; private set; } = "charcoal";
    public static string AccentPalette { get; private set; } = "neutral";
    public static bool HighContrast { get; private set; }
    public static IReadOnlyList<UserPalette> UserPalettes { get; private set; } = [];

    public static async Task LoadAsync(Infrastructure.LibraryStore store)
    {
        UserPalettes = ParseUserPalettes(await store.GetPreferenceAsync(UserPalettesKey));
        SurfacePalette = NormalizeSurface(await store.GetPreferenceAsync(SurfaceKey));
        AccentPalette = NormalizeAccent(await store.GetPreferenceAsync(AccentKey));
        HighContrast = string.Equals(await store.GetPreferenceAsync("desktop.accessibility.highContrast"), "true", StringComparison.OrdinalIgnoreCase);
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
    }

    public static void LoadFromPreferences(IReadOnlyDictionary<string, string> preferences)
    {
        UserPalettes = ParseUserPalettes(preferences.GetValueOrDefault(UserPalettesKey));
        SurfacePalette = NormalizeSurface(preferences.GetValueOrDefault(SurfaceKey));
        AccentPalette = NormalizeAccent(preferences.GetValueOrDefault(AccentKey));
        HighContrast = string.Equals(preferences.GetValueOrDefault("desktop.accessibility.highContrast"), "true", StringComparison.OrdinalIgnoreCase);
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
    }

    public static string NormalizeSurface(string? value) => NormalizeSurface(value, UserPalettes);
    public static string NormalizeAccent(string? value) => NormalizeAccent(value, UserPalettes);

    public static string NormalizeSurface(string? value, IReadOnlyList<UserPalette> userPalettes) =>
        value is "oled" or "soft" or "midnight" or "warm" ? value
        : AppearanceThemeCatalog.Find(value) is { } theme ? theme.Key
        : FindUser(value, userPalettes) is { } user ? user.Key : "charcoal";

    public static string NormalizeAccent(string? value, IReadOnlyList<UserPalette> userPalettes) =>
        value is "blue" or "violet" or "green" or "amber" or "red" or "windows" ? value
        : AppearanceThemeCatalog.Find(value) is { } theme ? theme.Key
        : FindUser(value, userPalettes) is { } user ? user.Key : "neutral";

    public static UserPalette? FindUser(string? key, IReadOnlyList<UserPalette>? userPalettes = null) =>
        key is not null && key.StartsWith(UserPrefix, StringComparison.Ordinal)
            ? (userPalettes ?? UserPalettes).FirstOrDefault(palette => palette.Key == key)
            : null;

    /// <summary>The theme both the surface and the accent come from, or null when they are not the same theme.</summary>
    public static AppearanceTheme? ActiveTheme(string? surface, string? accent) =>
        AppearanceThemeCatalog.Find(surface) is { } theme && AppearanceThemeCatalog.Find(accent) == theme ? theme : null;

    /// <summary>The nine surface and text colours a surface palette paints with.</summary>
    public static string[] SurfaceColors(string? surface, IReadOnlyList<UserPalette>? userPalettes = null)
    {
        var palettes = userPalettes ?? UserPalettes;
        var key = NormalizeSurface(surface, palettes);
        return (FindUser(key, palettes)?.Surface ?? AppearanceThemeCatalog.Find(key)?.Surface ?? key switch
        {
            "oled" => new[] { "#000000", "#050505", "#0E0E0E", "#171717", "#393939", "#F5F5F5", "#BDBDBD", "#292929", "#373737" },
            "soft" => new[] { "#202020", "#191919", "#262626", "#303030", "#505050", "#F5F5F5", "#C2C2C2", "#3A3A3A", "#474747" },
            "midnight" => new[] { "#0C1420", "#101A28", "#172334", "#202E40", "#3B4A5E", "#F2F5FA", "#B7C3D2", "#29384A", "#36465A" },
            "warm" => new[] { "#171310", "#1D1814", "#28221D", "#342C25", "#51453A", "#F5F1EC", "#C8BEB3", "#40362E", "#50443A" },
            _ => new[] { "#101010", "#151515", "#1D1D1D", "#282828", "#454545", "#F2F2F2", "#B3B3B3", "#333333", "#3D3D3D" }
        }).ToArray();
    }

    /// <summary>The colour an accent palette paints with.</summary>
    public static string AccentColor(string? accent, IReadOnlyList<UserPalette>? userPalettes = null)
    {
        var palettes = userPalettes ?? UserPalettes;
        var key = NormalizeAccent(accent, palettes);
        return FindUser(key, palettes)?.Accent ?? AppearanceThemeCatalog.Find(key)?.Accent ?? key switch
        {
            "blue" => "#78B7FF", "violet" => "#BEA0FF", "green" => "#81D6A1",
            "amber" => "#F2C66D", "red" => "#FF9299",
            "windows" => ColorToHex(SystemParameters.WindowGlassColor), _ => "#E6E6E6"
        };
    }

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

    /// <summary>Chooses the surface and the accent together, as a palette does.</summary>
    public static async Task SetPaletteAsync(Infrastructure.LibraryStore store, string surface, string accent)
    {
        var normalizedSurface = NormalizeSurface(surface);
        var normalizedAccent = NormalizeAccent(accent);
        await store.SetPreferenceAsync(SurfaceKey, normalizedSurface);
        await store.SetPreferenceAsync(AccentKey, normalizedAccent);
        SurfacePalette = normalizedSurface;
        AccentPalette = normalizedAccent;
        Apply(Application.Current.Resources, HighContrast || SystemParameters.HighContrast);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Stores the palettes the user made; a chosen palette that is no longer there falls back to the default one.</summary>
    public static async Task SaveUserPalettesAsync(Infrastructure.LibraryStore store, IReadOnlyList<UserPalette> palettes)
    {
        var valid = palettes.Where(IsValid).Take(MaximumUserPalettes).ToArray();
        await store.SetPreferenceAsync(UserPalettesKey, SerializeUserPalettes(valid));
        UserPalettes = valid;
        var surface = NormalizeSurface(SurfacePalette);
        var accent = NormalizeAccent(AccentPalette);
        if (surface != SurfacePalette) await store.SetPreferenceAsync(SurfaceKey, surface);
        if (accent != AccentPalette) await store.SetPreferenceAsync(AccentKey, accent);
        SurfacePalette = surface;
        AccentPalette = accent;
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
        ApplyColors(resources, highContrast, SurfaceColors(surfaceKey), AccentColor(accentPalette ?? AccentPalette),
            AppearanceThemeCatalog.Find(surfaceKey)?.Backdrop);
    }

    /// <summary>True when the given surface palette is a light theme (canvas luminance above threshold).</summary>
    public static bool IsLightSurface(string? surface, IReadOnlyList<UserPalette>? userPalettes = null)
    {
        var colors = SurfaceColors(surface, userPalettes);
        return IsLightColors(colors);
    }

    /// <summary>True when the first colour (canvas) of a surface colour array is light.</summary>
    public static bool IsLightColors(IReadOnlyList<string> colors) =>
        colors.Count > 0 && NormalizeHex(colors[0]) is { } hex && AppearanceThemeCatalog.IsLightColor(hex);

    /// <summary>Paints the resources with explicit colours (a palette being edited, or one of another profile).</summary>
    public static void ApplyColors(ResourceDictionary resources, bool highContrast, IReadOnlyList<string> colors, string accent, string? backdrop = null)
    {
        var isLight = !highContrast && IsLightColors(colors);
        var accentText = ContrastText(accent);
        var selected = new Dictionary<string, string>
        {
            ["CanvasBrush"] = colors[0], ["SidebarBrush"] = colors[1], ["SurfaceBrush"] = colors[2],
            ["DetailSurfaceBrush"] = colors[2], ["RaisedBrush"] = colors[3], ["LineBrush"] = colors[4],
            ["TextBrush"] = colors[5], ["MutedBrush"] = colors[6], ["HoverBrush"] = colors[7],
            ["SelectedBrush"] = colors[8], ["AccentBrush"] = accent, ["AccentTextBrush"] = accentText,
            ["PlayBrush"] = isLight ? "#181818" : "#E6E6E6",
            ["PlayTextBrush"] = isLight ? "#FFFFFF" : "#101010",
            ["ErrorBrush"] = isLight ? "#B91C1C" : "#D0D0D0",
            ["DownloadReadBrush"] = colors[6],
            ["DownloadWriteBrush"] = isLight ? "#595959" : "#777777"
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
        resources["IsLightTheme"] = isLight;
        // the generated background the theme proposes, for a Console background that follows the theme
        resources[Presentation.ConsoleAmbientBackground.ThemeStyleResourceKey] = backdrop ?? Presentation.ConsoleAmbientBackground.DefaultStyle;
    }

    /// <summary>Reads <c>#RRGGBB</c> (or <c>RRGGBB</c>) in upper case, or null when it is not a colour.</summary>
    public static string? NormalizeHex(string? value)
    {
        var text = (value ?? "").Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        return HexColor().IsMatch(text) ? text.ToUpperInvariant() : null;
    }

    public static IReadOnlyList<UserPalette> ParseUserPalettes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            var result = new List<UserPalette>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : null;
                var name = item.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
                var accent = item.TryGetProperty("accent", out var accentValue) && accentValue.ValueKind == JsonValueKind.String ? NormalizeHex(accentValue.GetString()) : null;
                if (!item.TryGetProperty("surface", out var surfaceValue) || surfaceValue.ValueKind != JsonValueKind.Array) continue;
                var surface = surfaceValue.EnumerateArray()
                    .Select(color => color.ValueKind == JsonValueKind.String ? NormalizeHex(color.GetString()) : null).ToArray();
                if (id is null || name is null || accent is null || surface.Any(color => color is null)) continue;
                var palette = new UserPalette(id, name.Trim(), surface!, accent);
                if (IsValid(palette) && result.All(other => other.Id != id)) result.Add(palette);
                if (result.Count == MaximumUserPalettes) break;
            }
            return result;
        }
        catch (JsonException) { return []; }
    }

    public static string SerializeUserPalettes(IReadOnlyList<UserPalette> palettes) => JsonSerializer.Serialize(
        palettes.Select(palette => new { id = palette.Id, name = palette.Name, surface = palette.Surface, accent = palette.Accent }));

    private static bool IsValid(UserPalette palette) =>
        PaletteId().IsMatch(palette.Id) && palette.Name.Trim().Length is >= 1 and <= 32
        && palette.Surface.Length == SurfaceRoles.Count && palette.Surface.All(color => NormalizeHex(color) == color)
        && NormalizeHex(palette.Accent) == palette.Accent;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    [GeneratedRegex("^[a-z0-9]{1,32}$")]
    private static partial Regex PaletteId();

    private static string ColorToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static string ContrastText(string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        var luminance = .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
        return luminance >= .179 ? "#101010" : "#FFFFFF";
    }

    private static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
}
