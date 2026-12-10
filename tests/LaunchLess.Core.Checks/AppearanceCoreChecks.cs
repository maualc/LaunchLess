using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

internal static partial class Program
{
    private static void RunAppearanceCoreChecks()
    {
        Check(AppearanceThemeCatalog.Light.Count == 4, "Shared catalog defines 4 light themes.");
        foreach (var theme in AppearanceThemeCatalog.All)
        {
            var contrast = AppearanceThemeCatalog.ContrastRatio(theme.Surface[5], theme.Surface[0]);
            Check(contrast >= 4.5, $"Theme {theme.Id} maintains WCAG AA contrast ({contrast:F2}).");
        }

        var lightCustom = AppearancePaletteCore.BuildCustomPalette("c1", "Day", "#F4F6FA", "#2563EB");
        Check(AppearancePaletteCore.IsValid(lightCustom) && AppearancePaletteCore.IsLightColors(lightCustom.Surface),
            "Custom light palette builds valid 9-role surface array.");
        var serialized = AppearancePaletteCore.SerializeUserPalettes([lightCustom]);
        var reparsed = AppearancePaletteCore.ParseUserPalettes(serialized);
        Check(reparsed.Count == 1 && reparsed[0].Id == "c1", "Custom palette round-trips through JSON.");

        Check(ConsoleBackgroundCatalogCore.GeneratedMotifs.Count == 6, "Six generated motifs are registered.");
        Check(ConsoleBackgroundCatalogCore.ResolveStyle(ConsoleBackgroundCatalogCore.ThemeDefaultStyle, "wallpaper-kanagawa") == "wallpaper-kanagawa",
            "Theme-default background resolves to active theme backdrop.");

        // BGRA32 adaptive contrast check (bright vs dark, dark vs light polarity)
        var bright = new byte[16 * 16 * 4];
        var dark = new byte[16 * 16 * 4];
        for (var i = 0; i < 16 * 16; i++)
        {
            bright[i * 4] = bright[i * 4 + 1] = bright[i * 4 + 2] = 245; bright[i * 4 + 3] = 255;
            dark[i * 4] = dark[i * 4 + 1] = dark[i * 4 + 2] = 15; dark[i * 4 + 3] = 255;
        }
        var bDark = AdaptiveContrastCore.MeasureBgra32(bright, 16, 16, 64, isLight: false);
        var dDark = AdaptiveContrastCore.MeasureBgra32(dark, 16, 16, 64, isLight: false);
        var bLight = AdaptiveContrastCore.MeasureBgra32(bright, 16, 16, 64, isLight: true);
        var dLight = AdaptiveContrastCore.MeasureBgra32(dark, 16, 16, 64, isLight: true);
        Check(bDark.RecommendedScrimOpacity > dDark.RecommendedScrimOpacity && dLight.RecommendedScrimOpacity > bLight.RecommendedScrimOpacity,
            "Adaptive contrast computes correct polarity for both dark and light themes.");

        var crop = AvatarCropMetadata.FromCropBounds(-50, -25, 300, 300, 200);
        Check(!crop.IsIdentity && crop.Width > 0.6 && crop.Width < 0.7, "AvatarCropMetadata normalizes viewport crop bounds.");
    }
}
