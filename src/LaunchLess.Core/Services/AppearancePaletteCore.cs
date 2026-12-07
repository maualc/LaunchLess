using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services;

/// <summary>
/// A user-defined colour palette: nine surface/text roles (in <see cref="AppearancePaletteCore.SurfaceRoles"/> order)
/// and one accent colour, stored with the profile as <c>user:&lt;id&gt;</c>.
/// </summary>
public sealed record UserPalette(string Id, string Name, string[] Surface, string Accent)
{
    public string Key => AppearancePaletteCore.UserPrefix + Id;
}

/// <summary>Resolved semantic hex colours ready to paint either WPF or Avalonia resources.</summary>
public sealed record ResolvedAppearancePalette(
    string SurfaceKey,
    string AccentKey,
    bool IsLight,
    bool HighContrast,
    string Backdrop,
    IReadOnlyDictionary<string, string> Brushes);

/// <summary>Cross-platform palette normalization, persistence, and colour derivation shared by Windows and Linux.</summary>
public static partial class AppearancePaletteCore
{
    public const string SurfaceKey = "appearance.surfacePalette";
    public const string AccentKey = "appearance.accentPalette";
    public const string UserPalettesKey = "appearance.userPalettes";
    public const string HighContrastKey = "desktop.accessibility.highContrast";
    public const string UserPrefix = "user:";
    public const int MaximumUserPalettes = 24;

    public static IReadOnlyList<string> SurfaceRoles { get; } =
        ["CanvasBrush", "SidebarBrush", "SurfaceBrush", "RaisedBrush", "LineBrush", "TextBrush", "MutedBrush", "HoverBrush", "SelectedBrush"];

    public static string NormalizeSurface(string? value, IReadOnlyList<UserPalette> userPalettes) =>
        value is "oled" or "soft" or "midnight" or "warm" ? value
        : AppearanceThemeCatalog.Find(value) is { } theme ? theme.Key
        : FindUser(value, userPalettes) is { } user ? user.Key : "charcoal";

    public static string NormalizeAccent(string? value, IReadOnlyList<UserPalette> userPalettes) =>
        value is "blue" or "violet" or "green" or "amber" or "red" or "windows" ? value
        : AppearanceThemeCatalog.Find(value) is { } theme ? theme.Key
        : FindUser(value, userPalettes) is { } user ? user.Key : "neutral";

    public static UserPalette? FindUser(string? key, IReadOnlyList<UserPalette> userPalettes) =>
        key is not null && key.StartsWith(UserPrefix, StringComparison.Ordinal)
            ? userPalettes.FirstOrDefault(palette => palette.Key == key)
            : null;

    internal static AppearanceTheme? ActiveTheme(string? surface, string? accent) =>
        AppearanceThemeCatalog.Find(surface) is { } theme && AppearanceThemeCatalog.Find(accent) == theme ? theme : null;

    public static string[] SurfaceColors(string? surface, IReadOnlyList<UserPalette> userPalettes)
    {
        var key = NormalizeSurface(surface, userPalettes);
        return (FindUser(key, userPalettes)?.Surface ?? AppearanceThemeCatalog.Find(key)?.Surface ?? key switch
        {
            "oled" => new[] { "#000000", "#050505", "#0E0E0E", "#171717", "#393939", "#F5F5F5", "#BDBDBD", "#292929", "#373737" },
            "soft" => new[] { "#202020", "#191919", "#262626", "#303030", "#505050", "#F5F5F5", "#C2C2C2", "#3A3A3A", "#474747" },
            "midnight" => new[] { "#0C1420", "#101A28", "#172334", "#202E40", "#3B4A5E", "#F2F5FA", "#B7C3D2", "#29384A", "#36465A" },
            "warm" => new[] { "#171310", "#1D1814", "#28221D", "#342C25", "#51453A", "#F5F1EC", "#C8BEB3", "#40362E", "#50443A" },
            _ => new[] { "#101010", "#151515", "#1D1D1D", "#282828", "#454545", "#F2F2F2", "#B3B3B3", "#333333", "#3D3D3D" }
        }).ToArray();
    }

    public static string AccentColor(string? accent, IReadOnlyList<UserPalette> userPalettes, Func<string>? systemAccentHex = null)
    {
        var key = NormalizeAccent(accent, userPalettes);
        return FindUser(key, userPalettes)?.Accent ?? AppearanceThemeCatalog.Find(key)?.Accent ?? key switch
        {
            "blue" => "#78B7FF",
            "violet" => "#BEA0FF",
            "green" => "#81D6A1",
            "amber" => "#F2C66D",
            "red" => "#FF9299",
            "windows" => NormalizeHex(systemAccentHex?.Invoke()) ?? "#78B7FF",
            _ => "#E6E6E6"
        };
    }

    public static bool IsLightSurface(string? surface, IReadOnlyList<UserPalette> userPalettes) =>
        IsLightColors(SurfaceColors(surface, userPalettes));

    public static bool IsLightColors(IReadOnlyList<string> colors) =>
        colors.Count > 0 && NormalizeHex(colors[0]) is { } hex && AppearanceThemeCatalog.IsLightColor(hex);

    public static ResolvedAppearancePalette Resolve(
        string? surfacePalette,
        string? accentPalette,
        IReadOnlyList<UserPalette> userPalettes,
        bool highContrast,
        Func<string>? systemAccentHex = null)
    {
        var surfaceKey = NormalizeSurface(surfacePalette, userPalettes);
        var accentKey = NormalizeAccent(accentPalette, userPalettes);
        var colors = SurfaceColors(surfaceKey, userPalettes);
        var accent = AccentColor(accentKey, userPalettes, systemAccentHex);
        var backdrop = AppearanceThemeCatalog.Find(surfaceKey)?.Backdrop ?? ConsoleBackgroundCatalogCore.DefaultStyle;
        return ResolveExplicit(surfaceKey, accentKey, colors, accent, highContrast, backdrop);
    }

    public static ResolvedAppearancePalette ResolveExplicit(
        string surfaceKey,
        string accentKey,
        IReadOnlyList<string> colors,
        string accent,
        bool highContrast,
        string? backdrop = null)
    {
        var isLight = !highContrast && IsLightColors(colors);
        var accentText = ContrastText(accent);
        var selected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CanvasBrush"] = colors[0],
            ["SidebarBrush"] = colors[1],
            ["SurfaceBrush"] = colors[2],
            ["DetailSurfaceBrush"] = colors[2],
            ["RaisedBrush"] = colors[3],
            ["LineBrush"] = colors[4],
            ["TextBrush"] = colors[5],
            ["MutedBrush"] = colors[6],
            ["HoverBrush"] = colors[7],
            ["SelectedBrush"] = colors[8],
            ["AccentBrush"] = accent,
            ["AccentTextBrush"] = accentText,
            ["PlayBrush"] = isLight ? "#181818" : "#E6E6E6",
            ["PlayTextBrush"] = isLight ? "#FFFFFF" : "#101010",
            ["ErrorBrush"] = isLight ? "#B91C1C" : "#D0D0D0",
            ["DownloadReadBrush"] = colors[6],
            ["DownloadWriteBrush"] = isLight ? "#595959" : "#777777"
        };
        if (highContrast)
        {
            selected["CanvasBrush"] = selected["SidebarBrush"] = selected["SurfaceBrush"] = selected["DetailSurfaceBrush"] = "#000000";
            selected["RaisedBrush"] = "#111111";
            selected["LineBrush"] = selected["TextBrush"] = selected["MutedBrush"] = selected["AccentBrush"] = "#FFFFFF";
            selected["AccentTextBrush"] = selected["PlayTextBrush"] = "#000000";
            selected["PlayBrush"] = "#FFFFFF";
        }
        return new ResolvedAppearancePalette(
            surfaceKey,
            accentKey,
            isLight,
            highContrast,
            backdrop ?? ConsoleBackgroundCatalogCore.DefaultStyle,
            selected);
    }

    /// <summary>Builds a complete 9-role surface palette from a single canvas colour, ensuring readable contrast.</summary>
    public static UserPalette BuildCustomPalette(string id, string name, string canvasHex, string accentHex)
    {
        var canvas = NormalizeHex(canvasHex) ?? "#14161A";
        var accent = NormalizeHex(accentHex) ?? "#78B7FF";
        var isLight = AppearanceThemeCatalog.IsLightColor(canvas);
        var (r, g, b) = ParseRgb(canvas);

        string Shift(double amount)
        {
            var target = amount >= 0 ? 255.0 : 0.0;
            var factor = Math.Abs(amount);
            var nr = Math.Clamp((int)Math.Round(r + (target - r) * factor), 0, 255);
            var ng = Math.Clamp((int)Math.Round(g + (target - g) * factor), 0, 255);
            var nb = Math.Clamp((int)Math.Round(b + (target - b) * factor), 0, 255);
            return $"#{nr:X2}{ng:X2}{nb:X2}";
        }

        var surface = isLight
            ? new[]
            {
                canvas,
                Shift(-0.04),
                Shift(-0.07),
                Shift(-0.11),
                Shift(-0.22),
                "#181A1F",
                "#4B5263",
                Shift(-0.14),
                Shift(-0.19)
            }
            : new[]
            {
                canvas,
                Shift(0.03),
                Shift(0.07),
                Shift(0.12),
                Shift(0.24),
                "#F2F4F7",
                "#B4BED0",
                Shift(0.16),
                Shift(0.21)
            };

        return new UserPalette(id, name.Trim(), surface, accent);
    }

    public static string? NormalizeHex(string? value)
    {
        var text = (value ?? "").Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        return HexColor().IsMatch(text) ? text.ToUpperInvariant() : null;
    }

    public static (byte R, byte G, byte B) ParseRgb(string hex)
    {
        var normalized = NormalizeHex(hex) ?? "#101010";
        var r = byte.Parse(normalized.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var g = byte.Parse(normalized.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var b = byte.Parse(normalized.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (r, g, b);
    }

    public static string ContrastText(string hex)
    {
        var (r, g, b) = ParseRgb(hex);
        var luminance = .2126 * Linear(r / 255d) + .7152 * Linear(g / 255d) + .0722 * Linear(b / 255d);
        return luminance >= .179 ? "#101010" : "#FFFFFF";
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

    public static bool IsValid(UserPalette palette) =>
        PaletteId().IsMatch(palette.Id) && palette.Name.Trim().Length is >= 1 and <= 32
        && palette.Surface.Length == SurfaceRoles.Count && palette.Surface.All(color => NormalizeHex(color) == color)
        && NormalizeHex(palette.Accent) == palette.Accent;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    [GeneratedRegex("^[a-z0-9]{1,32}$")]
    private static partial Regex PaletteId();

    private static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
}
