namespace LauncherLess.Desktop.Services;

/// <summary>A ready-made colour palette for the desktop: the surface and accent palettes it chooses together.</summary>
internal sealed record DesktopPalette(string Surface, string Accent, string Name, bool UserMade = false)
{
    public string Key => Surface + "|" + Accent;
}

/// <summary>
/// The palettes the desktop offers, as Console offers its themes: the desktop's own colours combined into palettes, the named
/// themes, and the palettes the user made in Settings.
/// </summary>
internal static class DesktopPaletteCatalog
{
    private static readonly (string Surface, string Accent, string Label)[] Builtin =
    [
        ("charcoal", "neutral", "Carbón"),
        ("oled", "neutral", "Negro"),
        ("soft", "neutral", "Gris oscuro"),
        ("midnight", "blue", "Azul noche"),
        ("warm", "amber", "Carbón cálido"),
        ("charcoal", "violet", "Violeta"),
        ("soft", "green", "Verde"),
        ("oled", "red", "Rojo"),
        ("charcoal", "windows", "Color de Windows")
    ];

    /// <summary>The ready-made palettes, the first being the default one.</summary>
    public static IReadOnlyList<DesktopPalette> Presets() =>
    [
        .. Builtin.Select(entry => new DesktopPalette(entry.Surface, entry.Accent, LocalizationService.Translate(entry.Label))),
        .. AppearanceThemeCatalog.All.Select(theme => new DesktopPalette(theme.Key, theme.Key, theme.Name))
    ];

    public static IReadOnlyList<DesktopPalette> UserMade(IReadOnlyList<UserPalette> palettes) =>
        palettes.Select(palette => new DesktopPalette(palette.Key, palette.Key, palette.Name, UserMade: true)).ToArray();

    /// <summary>The user's palettes first, then the ready-made ones.</summary>
    public static IReadOnlyList<DesktopPalette> All(IReadOnlyList<UserPalette> palettes) => [.. UserMade(palettes), .. Presets()];

    public static DesktopPalette Default => Presets()[0];
}
