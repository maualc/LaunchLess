using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Loads, previews, applies, and persists the active profile's appearance palette across Avalonia windows
/// (both dark and light themes plus custom user palettes).
/// </summary>
internal static class AvaloniaAppearanceService
{
    public static string SurfacePalette { get; private set; } = "charcoal";
    public static string AccentPalette { get; private set; } = "neutral";
    public static bool HighContrast { get; private set; }
    public static IReadOnlyList<UserPalette> UserPalettes { get; private set; } = [];
    public static ResolvedAppearancePalette Current { get; private set; } =
        AppearancePaletteCore.Resolve("charcoal", "neutral", [], false);

    public static event EventHandler? Changed;

    public static async Task LoadAsync(LibraryStore store, CancellationToken ct = default)
    {
        UserPalettes = AppearancePaletteCore.ParseUserPalettes(
            await store.GetPreferenceAsync(AppearancePaletteCore.UserPalettesKey, ct));
        SurfacePalette = AppearancePaletteCore.NormalizeSurface(
            await store.GetPreferenceAsync(AppearancePaletteCore.SurfaceKey, ct), UserPalettes);
        AccentPalette = AppearancePaletteCore.NormalizeAccent(
            await store.GetPreferenceAsync(AppearancePaletteCore.AccentKey, ct), UserPalettes);
        HighContrast = string.Equals(
            await store.GetPreferenceAsync(AppearancePaletteCore.HighContrastKey, ct),
            "true", StringComparison.OrdinalIgnoreCase);

        Current = AppearancePaletteCore.Resolve(SurfacePalette, AccentPalette, UserPalettes, HighContrast);
        ApplyToApplication(Current);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void LoadFromPreferences(IReadOnlyDictionary<string, string> preferences)
    {
        UserPalettes = AppearancePaletteCore.ParseUserPalettes(
            preferences.GetValueOrDefault(AppearancePaletteCore.UserPalettesKey));
        SurfacePalette = AppearancePaletteCore.NormalizeSurface(
            preferences.GetValueOrDefault(AppearancePaletteCore.SurfaceKey), UserPalettes);
        AccentPalette = AppearancePaletteCore.NormalizeAccent(
            preferences.GetValueOrDefault(AppearancePaletteCore.AccentKey), UserPalettes);
        HighContrast = string.Equals(
            preferences.GetValueOrDefault(AppearancePaletteCore.HighContrastKey),
            "true", StringComparison.OrdinalIgnoreCase);

        Current = AppearancePaletteCore.Resolve(SurfacePalette, AccentPalette, UserPalettes, HighContrast);
        ApplyToApplication(Current);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyInMemory(string surface, string accent, bool highContrast, IReadOnlyList<UserPalette>? userPalettes = null)
    {
        if (userPalettes is not null) UserPalettes = userPalettes;
        SurfacePalette = AppearancePaletteCore.NormalizeSurface(surface, UserPalettes);
        AccentPalette = AppearancePaletteCore.NormalizeAccent(accent, UserPalettes);
        HighContrast = highContrast;
        Current = AppearancePaletteCore.Resolve(SurfacePalette, AccentPalette, UserPalettes, HighContrast);
        ApplyToApplication(Current);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static async Task SetPaletteAsync(LibraryStore store, string surface, string accent, CancellationToken ct = default)
    {
        var normalizedSurface = AppearancePaletteCore.NormalizeSurface(surface, UserPalettes);
        var normalizedAccent = AppearancePaletteCore.NormalizeAccent(accent, UserPalettes);
        await store.SetPreferenceAsync(AppearancePaletteCore.SurfaceKey, normalizedSurface, ct);
        await store.SetPreferenceAsync(AppearancePaletteCore.AccentKey, normalizedAccent, ct);
        SurfacePalette = normalizedSurface;
        AccentPalette = normalizedAccent;
        Current = AppearancePaletteCore.Resolve(SurfacePalette, AccentPalette, UserPalettes, HighContrast);
        ApplyToApplication(Current);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static async Task SaveUserPalettesAsync(LibraryStore store, IReadOnlyList<UserPalette> palettes, CancellationToken ct = default)
    {
        var valid = palettes.Where(AppearancePaletteCore.IsValid).Take(AppearancePaletteCore.MaximumUserPalettes).ToArray();
        await store.SetPreferenceAsync(AppearancePaletteCore.UserPalettesKey, AppearancePaletteCore.SerializeUserPalettes(valid), ct);
        UserPalettes = valid;
        SurfacePalette = AppearancePaletteCore.NormalizeSurface(SurfacePalette, UserPalettes);
        AccentPalette = AppearancePaletteCore.NormalizeAccent(AccentPalette, UserPalettes);
        Current = AppearancePaletteCore.Resolve(SurfacePalette, AccentPalette, UserPalettes, HighContrast);
        ApplyToApplication(Current);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyExplicitPreview(IReadOnlyList<string> surfaceColors, string accentHex)
    {
        if (surfaceColors.Count < AppearancePaletteCore.SurfaceRoles.Count)
            return;
        var resolved = AppearancePaletteCore.ResolveExplicit(
            SurfacePalette,
            AccentPalette,
            surfaceColors,
            accentHex,
            HighContrast);
        ApplyToApplication(resolved);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Refresh()
    {
        Current = AppearancePaletteCore.Resolve(SurfacePalette, AccentPalette, UserPalettes, HighContrast);
        ApplyToApplication(Current);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void SetHighContrast(bool enabled)
    {
        HighContrast = enabled;
        Refresh();
    }

    public static void ApplyToApplication(ResolvedAppearancePalette palette)
    {
        Current = palette;
        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = palette.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        ApplyResources(app.Resources, palette);
    }

    public static void ApplyToWindow(Window window, ResolvedAppearancePalette? palette = null)
    {
        var active = palette ?? Current;
        window.RequestedThemeVariant = active.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        ApplyResources(window.Resources, active);
        window.Background = Brush(active, "CanvasBrush");
        window.Foreground = Brush(active, "TextBrush");
    }

    public static void ApplyResources(IResourceDictionary resources, ResolvedAppearancePalette palette)
    {
        foreach (var (key, hex) in palette.Brushes)
        {
            if (Color.TryParse(hex, out var color))
                resources[key] = new SolidColorBrush(color);
        }
        resources["IsLightTheme"] = palette.IsLight;
        resources[ConsoleBackgroundCatalogCore.ThemeStyleResourceKey] = palette.Backdrop;
        resources["ScrimOverlayBrush"] = new SolidColorBrush(palette.IsLight
            ? Color.FromArgb(215, 240, 242, 246)
            : Color.FromArgb(223, 16, 18, 23));
        resources["DownloadNetworkBrush"] = new SolidColorBrush(Color.Parse(palette.IsLight ? "#1D4ED8" : "#81A9FF"));
        resources["DownloadReadBrush"] = new SolidColorBrush(Color.Parse(palette.IsLight ? "#15803D" : "#8ED9B2"));
        resources["DownloadWriteBrush"] = new SolidColorBrush(Color.Parse(palette.IsLight ? "#B45309" : "#FFCA80"));
        if (Color.TryParse(palette.Brushes["AccentBrush"], out var accent))
            resources["SystemAccentColor"] = accent;

        // Propagate active palette brushes into Avalonia FluentTheme tokens so standard controls
        // (Button, TextBox, ComboBox, ListBox, TabItem, CheckBox) never render illegible text.
        var textBrush = Brush(palette, "TextBrush", palette.IsLight ? "#141414" : "#F2F2F2");
        var mutedBrush = Brush(palette, "MutedBrush", palette.IsLight ? "#555555" : "#B3B3B3");
        var surfaceBrush = Brush(palette, "SurfaceBrush", palette.IsLight ? "#EFEFEF" : "#1D1D1D");
        var raisedBrush = Brush(palette, "RaisedBrush", palette.IsLight ? "#E4E4E4" : "#282828");
        var hoverBrush = Brush(palette, "HoverBrush", palette.IsLight ? "#D8D8D8" : "#333333");
        var selectedBrush = Brush(palette, "SelectedBrush", palette.IsLight ? "#CCCCCC" : "#3D3D3D");
        var lineBrush = Brush(palette, "LineBrush", palette.IsLight ? "#C6C6C6" : "#454545");
        var accentBrush = Brush(palette, "AccentBrush", palette.IsLight ? "#1F1F1F" : "#E6E6E6");

        resources["SystemControlForegroundBaseHighBrush"] = textBrush;
        resources["SystemControlForegroundBaseMediumBrush"] = mutedBrush;
        resources["SystemControlForegroundBaseMediumHighBrush"] = textBrush;
        resources["SystemControlBackgroundAltHighBrush"] = surfaceBrush;
        resources["SystemControlBackgroundChromeMediumLowBrush"] = raisedBrush;

        resources["TextControlBackground"] = raisedBrush;
        resources["TextControlBackgroundPointerOver"] = hoverBrush;
        resources["TextControlBackgroundFocused"] = raisedBrush;
        resources["TextControlForeground"] = textBrush;
        resources["TextControlForegroundPointerOver"] = textBrush;
        resources["TextControlForegroundFocused"] = textBrush;
        resources["TextControlPlaceholderForeground"] = mutedBrush;
        resources["TextControlPlaceholderForegroundPointerOver"] = mutedBrush;
        resources["TextControlPlaceholderForegroundFocused"] = mutedBrush;
        resources["TextControlBorderBrush"] = lineBrush;
        resources["TextControlBorderBrushPointerOver"] = lineBrush;
        resources["TextControlBorderBrushFocused"] = accentBrush;

        resources["ComboBoxBackground"] = raisedBrush;
        resources["ComboBoxBackgroundPointerOver"] = hoverBrush;
        resources["ComboBoxBackgroundPressed"] = selectedBrush;
        resources["ComboBoxDropDownBackground"] = raisedBrush;
        resources["ComboBoxForeground"] = textBrush;
        resources["ComboBoxForegroundPointerOver"] = textBrush;
        resources["ComboBoxForegroundPressed"] = textBrush;
        resources["ComboBoxBorderBrush"] = lineBrush;
        resources["ComboBoxBorderBrushPointerOver"] = accentBrush;

        resources["ButtonBackground"] = raisedBrush;
        resources["ButtonBackgroundPointerOver"] = hoverBrush;
        resources["ButtonBackgroundPressed"] = selectedBrush;
        resources["ButtonForeground"] = textBrush;
        resources["ButtonForegroundPointerOver"] = textBrush;
        resources["ButtonForegroundPressed"] = textBrush;
        resources["ButtonBorderBrush"] = lineBrush;
        resources["ButtonBorderBrushPointerOver"] = lineBrush;

        resources["TabItemHeaderForegroundUnselected"] = mutedBrush;
        resources["TabItemHeaderForegroundUnselectedPointerOver"] = textBrush;
        resources["TabItemHeaderForegroundSelected"] = textBrush;
        resources["TabItemHeaderForegroundSelectedPointerOver"] = textBrush;
    }

    private static readonly object BrushCacheGate = new();
    private static readonly Dictionary<uint, SolidColorBrush> ColorBrushCache = new();
    private static ResolvedAppearancePalette? _cachedPaletteRef;
    private static Dictionary<string, SolidColorBrush> _currentPaletteBrushes = new(StringComparer.Ordinal);

    public static SolidColorBrush Brush(ResolvedAppearancePalette palette, string key, string fallbackHex = "#14161A")
    {
        lock (BrushCacheGate)
        {
            if (ReferenceEquals(palette, _cachedPaletteRef)
                && _currentPaletteBrushes.TryGetValue(key, out var hit))
            {
                return hit;
            }
        }

        var color = ParseColor(palette.Brushes.GetValueOrDefault(key, fallbackHex), fallbackHex);
        var brush = GetCachedBrush(color);

        lock (BrushCacheGate)
        {
            if (!ReferenceEquals(_cachedPaletteRef, Current))
            {
                _cachedPaletteRef = Current;
                _currentPaletteBrushes = new Dictionary<string, SolidColorBrush>(StringComparer.Ordinal);
            }
            if (ReferenceEquals(palette, _cachedPaletteRef))
                _currentPaletteBrushes[key] = brush;
        }
        return brush;
    }

    public static SolidColorBrush GetCachedBrush(Color color)
    {
        var argb = color.ToUInt32();
        lock (BrushCacheGate)
        {
            if (ColorBrushCache.TryGetValue(argb, out var existing))
                return existing;
            if (ColorBrushCache.Count >= 512)
                ColorBrushCache.Clear();
            var created = new SolidColorBrush(color);
            ColorBrushCache[argb] = created;
            return created;
        }
    }

    public static Color ParseColor(string? hex, string fallbackHex = "#14161A")
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var parsed))
            return parsed;
        return Color.Parse(fallbackHex);
    }
}
