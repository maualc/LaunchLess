using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static void RunConsoleCustomizationChecks()
    {
        var original = new ControllerAppearancePreferences(
            false, "charcoal", "neutral", "white", "game", "ambient", "black-stars",
            "normal", "normal", "normal", "", "1", "0", "0", true, false, true,
            "frame", "accent", true, "[\"Inicio\",\"Biblioteca\"]");
        var draft = new ControllerAppearanceDraft(original);
        draft.Update(value => value with
        {
            LocalBackgroundPath = "C:\\art\\background.png",
            BackgroundMode = "local",
            BackgroundShading = "strong",
            ReducedMotion = true,
            FocusTransition = false,
            NavigationOrder = "[\"Biblioteca\",\"Inicio\"]"
        });
        Check(draft.IsDirty && draft.Current.BackgroundMode == "local"
            && draft.Current.LocalBackgroundPath.EndsWith("background.png", StringComparison.Ordinal)
            && !draft.Current.FocusTransition,
            "El borrador conserva una vista previa de todos los campos modificados");
        var saved = draft.Current.ToPreferences();
        Check(saved["controller.background.localImage"].EndsWith("background.png", StringComparison.Ordinal)
            && saved["controller.background.shading"] == "strong"
            && saved["controller.reducedMotion"] == "true"
            && saved[ConsoleAccessibilitySettings.FocusTransitionKey] == "false"
            && saved[ControllerAppearancePreferences.NavigationOrderPreference] == "[\"Biblioteca\",\"Inicio\"]",
            "La persistencia incluye fondo, sombreado, movimiento, transición de foco y orden de navegación");
        draft.Cancel();
        Check(!draft.IsDirty && draft.Current == original,
            "Cancelar restaura el conjunto completo de valores del borrador");

        const string firstId = "00000000000000000000000000000001";
        const string secondId = "00000000000000000000000000000002";
        const string thirdId = "00000000000000000000000000000003";
        var recentGames = new[]
        {
            CreateGame(1, "Primero", firstId),
            CreateGame(2, "Segundo", secondId),
            CreateGame(3, "Tercero", thirdId)
        };
        var reordered = ControllerHomeLayoutService.OrderForHome(recentGames, ControllerHomeLayoutService.SerializePinnedGameIds([thirdId, firstId]), 2);
        Check(reordered.Select(game => game.Id).SequenceEqual([3L, 1L]),
            "Inicio antepone los juegos fijados respetando el orden del perfil");
        var parsed = ControllerHomeLayoutService.ReadPinnedGameIds($"[\"{firstId}\",\"bad\",\"{firstId}\",\"{secondId}\"]");
        Check(parsed.SequenceEqual([firstId, secondId]), "La lista fijada descarta IDs corruptos y duplicados");
        var toggled = ControllerHomeLayoutService.TogglePinned(parsed, firstId);
        Check(toggled.SequenceEqual([secondId]), "Alternar un juego fijado lo retira de la lista");
        var moved = ControllerHomeLayoutService.MovePinned([firstId, secondId, thirdId], thirdId, -1);
        Check(moved.SequenceEqual([firstId, thirdId, secondId]), "Los juegos fijados se pueden reordenar sin perder elementos");

        var available = new[] { "Inicio", "Biblioteca", "Ajustes" };
        var normalized = ControllerNavigationOrder.Normalize("[\"Biblioteca\",\"Desconocido\",\"Biblioteca\"]", available);
        Check(normalized.SequenceEqual(["Biblioteca", "Inicio", "Ajustes"]),
            "El orden de navegación elimina pantallas no disponibles y completa las omitidas");
        Check(ControllerNavigationOrder.Move(normalized, "Ajustes", -1).SequenceEqual(["Biblioteca", "Ajustes", "Inicio"]),
            "Las pantallas de navegación se pueden mover en ambas direcciones");

        Check(ProfilePreferencePolicy.IsProfilePreference(ControllerHomeLayoutService.PinnedGamesPreference)
            && ProfilePreferencePolicy.IsProfilePreference(ControllerAppearancePreferences.NavigationOrderPreference)
            && ProfilePreferencePolicy.IsProfilePreference(ConsoleAccessibilitySettings.FocusTransitionKey),
            "Los juegos fijados, la transición del foco y el orden de pantallas pertenecen al perfil local");
        CheckAppearanceThemes();
    }

    private static void CheckAppearanceThemes()
    {
        var themes = AppearanceThemeCatalog.All;
        Check(themes.Count >= 18 && themes.All(theme => LauncherLess.Desktop.Presentation.ConsoleWallpapers.IsWallpaperStyle(theme.Backdrop))
            && themes.Select(theme => theme.Id).Distinct(StringComparer.Ordinal).Count() == themes.Count
            && themes.All(theme => theme.Surface.Length == 9 && theme.Key == "theme:" + theme.Id),
            "El catálogo de temas tiene identificadores únicos y las nueve superficies de cada uno");
        foreach (var theme in themes)
        {
            var surface = theme.Surface;
            Check(Enumerable.Range(0, 4).All(index => AppearanceThemeCatalog.ContrastRatio(surface[5], surface[index]) >= 4.5)
                && AppearanceThemeCatalog.ContrastRatio(surface[5], surface[8]) >= 4.5,
                $"{theme.Name}: el texto se lee sobre todas las superficies");
            Check(AppearanceThemeCatalog.ContrastRatio(surface[6], surface[2]) >= 4.5 && AppearanceThemeCatalog.ContrastRatio(surface[6], surface[3]) >= 4.5,
                $"{theme.Name}: el texto atenuado conserva el contraste");
            Check(AppearanceThemeCatalog.ContrastRatio(theme.Accent, surface[2]) >= 3 && AppearanceThemeCatalog.ContrastRatio(theme.Accent, surface[3]) >= 3,
                $"{theme.Name}: el color de énfasis se distingue de las superficies");
            Check(AppearanceThemeCatalog.ContrastRatio(surface[4], surface[2]) >= 1.5,
                $"{theme.Name}: las líneas se ven sobre la superficie");
        }

        Check(AppearancePaletteService.NormalizeSurface("theme:nord") == "theme:nord"
            && AppearancePaletteService.NormalizeAccent("THEME:NORD") == "theme:nord"
            && AppearancePaletteService.NormalizeSurface("theme:desconocido") == "charcoal"
            && AppearancePaletteService.NormalizeAccent("theme:desconocido") == "neutral"
            && AppearancePaletteService.NormalizeSurface("oled") == "oled",
            "Las preferencias de tema se normalizan sin perder las paletas anteriores");
        Check(AppearancePaletteService.ActiveTheme("theme:nord", "theme:nord")?.Id == "nord"
            && AppearancePaletteService.ActiveTheme("theme:nord", "blue") is null
            && AppearancePaletteService.ActiveTheme("charcoal", "neutral") is null,
            "Un tema solo está activo cuando superficie y énfasis vienen de él");

        var resources = new System.Windows.ResourceDictionary();
        AppearancePaletteService.Apply(resources, false, "theme:nord", "theme:nord");
        var nord = AppearanceThemeCatalog.Find("theme:nord")!;
        Check(((System.Windows.Media.SolidColorBrush)resources["SurfaceBrush"]).Color == (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(nord.Surface[2])
            && ((System.Windows.Media.SolidColorBrush)resources["AccentBrush"]).Color == (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(nord.Accent),
            "Aplicar un tema pinta las superficies y el énfasis con sus colores");
        var highContrast = new System.Windows.ResourceDictionary();
        AppearancePaletteService.Apply(highContrast, true, "theme:nord", "theme:nord");
        Check(((System.Windows.Media.SolidColorBrush)highContrast["CanvasBrush"]).Color == System.Windows.Media.Colors.Black,
            "El alto contraste manda sobre el tema elegido");
        var plain = new System.Windows.ResourceDictionary();
        AppearancePaletteService.Apply(plain, false, "charcoal", "neutral");
        Check(((System.Windows.Media.SolidColorBrush)plain["CanvasBrush"]).Color == (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#101010"),
            "La paleta predeterminada no cambia");
        Check(ProfilePreferencePolicy.IsProfilePreference("controller.appearance.surface")
            && ProfilePreferencePolicy.IsProfilePreference(AppearancePaletteService.SurfaceKey),
            "El tema elegido pertenece al perfil local");
        CheckThemeBackdrops();
    }

    private static byte[] RenderBackdrop(string style, string theme)
    {
        var host = new System.Windows.Controls.Grid { Width = 640, Height = 360 };
        AppearancePaletteService.Apply(host.Resources, false, theme, theme);
        var backdrop = new LauncherLess.Desktop.Presentation.ConsoleAmbientBackground { StyleId = style, Width = 640, Height = 360 };
        host.Children.Add(backdrop);
        host.Measure(new System.Windows.Size(640, 360));
        host.Arrange(new System.Windows.Rect(0, 0, 640, 360));
        host.UpdateLayout();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(640, 360, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(host);
        var pixels = new byte[640 * 360 * 4];
        bitmap.CopyPixels(pixels, 640 * 4, 0);
        backdrop.Dispose();
        if (Environment.GetEnvironmentVariable("LL_TILE_SHOTS") is { Length: > 0 } folder)
        {
            System.IO.Directory.CreateDirectory(folder);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var output = System.IO.File.Create(System.IO.Path.Combine(folder, $"backdrop-{style}-{theme.Replace(':', '-')}.png"));
            encoder.Save(output);
        }
        return pixels;
    }

    private static void CheckThemeBackdrops()
    {
        var removedStyles = new[] { "theme-gradient", "theme-dots", "theme-grid", "theme-lines", "theme-glow", "theme-otro" };
        Check(LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.NormalizeStyle("theme-default") == "theme-default"
            && removedStyles.All(style => LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.NormalizeStyle(style) == LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.DefaultStyle),
            "El fondo del tema se reconoce y los antiguos fondos generados vuelven al predeterminado");
        var nordDefault = RenderBackdrop("theme-default", "theme:nord");
        var nordWallpaper = RenderBackdrop("wallpaper-nord-black-moon", "theme:nord");
        var gruvboxDefault = RenderBackdrop("theme-default", "theme:gruvbox");
        var gruvboxWallpaper = RenderBackdrop("wallpaper-gruvbox-the-backwater", "theme:gruvbox");
        Check(nordDefault.Any(value => value != 0), "El fondo del tema pinta la imagen de Omarchy");
        Check(nordDefault.SequenceEqual(nordWallpaper) && gruvboxDefault.SequenceEqual(gruvboxWallpaper) && !nordDefault.SequenceEqual(gruvboxDefault),
            "El fondo del tema dibuja el fondo de Omarchy que propone cada tema y cambia con él");
        Check(LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.ResolveStyle("theme-default", null) == "black-stars"
            && LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.ResolveStyle("theme-default", "theme-default") == "black-stars"
            && LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.ResolveStyle("blue-waves", "wallpaper-nord-black-moon") == "blue-waves",
            "Sin tema con nombre, el fondo del tema es el predeterminado");
        Check(LauncherLess.Desktop.Presentation.ConsoleWallpapers.All.Count >= 70
            && LauncherLess.Desktop.Presentation.ConsoleWallpapers.All.All(id =>
            {
                var style = "wallpaper-" + id;
                var name = LauncherLess.Desktop.Presentation.ConsoleWallpapers.Name(style);
                var image = LauncherLess.Desktop.Presentation.ConsoleWallpapers.Image(style, 200);
                return LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.NormalizeStyle(style) == style
                    && !string.IsNullOrWhiteSpace(name)
                    && !string.Equals(name, LauncherLess.Desktop.Presentation.ConsoleWallpapers.ResourceKey(style), StringComparison.Ordinal)
                    && image is { PixelWidth: > 0, PixelHeight: > 0 };
            })
            && LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.NormalizeStyle("wallpaper-otro") == LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.DefaultStyle
            && LauncherLess.Desktop.Presentation.ConsoleWallpapers.Featured.Count == 6,
            "Todos los fondos de Omarchy se reconocen, cargan imagen y tienen nombre localizado");
        CheckProfileLook();
    }

    private static void CheckProfileLook()
    {
        var empty = LauncherLess.Desktop.ProfileLook.FromPreferences(_ => null);
        Check(empty.Theme == LauncherLess.Desktop.ProfileLook.DefaultTheme && empty.Kind == "ambient" && empty.GameArt && empty.Style == "black-stars"
            && empty.ScreensMode == "game", "Un perfil sin ajustes empieza con la paleta y el fondo predeterminados");
        Check(empty.ToPreferences(empty, newProfile: false).Count == 0, "Guardar sin cambios no escribe ajustes");
        var stored = new Dictionary<string, string>
        {
            ["controller.appearance.linked"] = "false", ["controller.appearance.surface"] = "theme:nord",
            ["controller.appearance.accent"] = "theme:nord", ["controller.background"] = "wallpaper-nord-black-moon",
            ["controller.background.mode"] = "ambient", ["controller.background.homeMode"] = "local",
            ["controller.background.localImage"] = @"C:\fondo.png"
        };
        var nord = LauncherLess.Desktop.ProfileLook.FromPreferences(key => stored.GetValueOrDefault(key));
        Check(nord.Theme == "theme:nord" && nord.Kind == "local" && !nord.GameArt && nord.LocalPath == @"C:\fondo.png" && nord.Style == "wallpaper-nord-black-moon",
            "La apariencia guardada de un perfil se lee como tema, fondo y arte de Inicio");
        var custom = LauncherLess.Desktop.ProfileLook.FromPreferences(key => key switch
        {
            "controller.appearance.linked" => "false", "controller.appearance.surface" => "oled", "controller.appearance.accent" => "blue", _ => null
        });
        Check(custom.IsCustomTheme && custom.Palettes == ("oled", "blue") && custom.ToPreferences(custom, false).Count == 0,
            "Una combinación propia de superficie y énfasis se conserva si no se elige otra paleta");
        var changed = nord with { Theme = "theme:gruvbox", Kind = "solid", GameArt = true };
        var values = changed.ToPreferences(nord, newProfile: false);
        Check(values["controller.appearance.surface"] == "theme:gruvbox" && values["controller.appearance.accent"] == "theme:gruvbox"
            && values["controller.appearance.linked"] == "false" && values["controller.background.mode"] == "game"
            && values["controller.appearance.iconColor"] == "accent" && values["controller.focusColor"] == "accent"
            && values["controller.background.homeMode"] == "game" && !values.ContainsKey("controller.background")
            && !values.ContainsKey("controller.background.localImage"),
            "Al editar solo se guardan la paleta y el fondo que cambian, y elegir la imagen del juego la pone en todas las pantallas");
        var chosen = (nord with { GameArt = false }).ToPreferences(nord with { GameArt = true }, newProfile: false);
        Check(chosen["controller.background.mode"] == "local" && chosen["controller.background.homeMode"] == "local",
            "Elegir el fondo elegido para un juego seleccionado lo pone en Inicio y en el resto de pantallas");
        // the profile of the report: the game's art on the screens, the background on Home. The art is the base, so it reads as
        // chosen and saving puts it on Home too
        var mixed = LauncherLess.Desktop.ProfileLook.FromPreferences(key => key switch
        {
            "controller.background.mode" => "game", "controller.background.homeMode" => "ambient", "controller.background" => "black-stars", _ => null
        });
        var resaved = mixed.ToPreferences(mixed, newProfile: false);
        Check(mixed.GameArt && mixed.Mixed && resaved["controller.background.mode"] == "game" && resaved["controller.background.homeMode"] == "game",
            "Un perfil con la imagen del juego solo en algunas pantallas la muestra elegida y al guardar la pone en todas");
        // a profile with the chosen background everywhere: a new background alone replaces it everywhere and keeps the choice
        var everywhere = LauncherLess.Desktop.ProfileLook.FromPreferences(key => key switch
        {
            "controller.background.mode" => "ambient", "controller.background.homeMode" => "ambient", _ => null
        });
        var restyled = (everywhere with { Kind = "solid" }).ToPreferences(everywhere, newProfile: false);
        Check(!everywhere.GameArt && !everywhere.Mixed && restyled["controller.background.mode"] == "solid" && restyled["controller.background.homeMode"] == "solid",
            "Cambiar solo el fondo lo cambia en todas las pantallas que lo muestran");
        var fresh = LauncherLess.Desktop.ProfileLook.NewProfile.ToPreferences(LauncherLess.Desktop.ProfileLook.NewProfile, newProfile: true);
        Check(!fresh.ContainsKey("controller.appearance.surface") && fresh["controller.background"] == "theme-default"
            && fresh["controller.background.mode"] == "game" && fresh["controller.background.homeMode"] == "game",
            "Un perfil nuevo guarda su fondo como base, mantiene el arte de los juegos y sigue la paleta predeterminada si no elige otra");
        var resources = new System.Windows.ResourceDictionary();
        AppearancePaletteService.Apply(resources, false, "theme:retro-82", "theme:retro-82");
        Check((string)resources[LauncherLess.Desktop.Presentation.ConsoleAmbientBackground.ThemeStyleResourceKey] == "wallpaper-retro-82-gateway",
            "Cada tema publica el fondo que propone");
        var steamRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LauncherLessSteam-" + Guid.NewGuid().ToString("N"));
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(steamRoot, "config", "avatarcache"));
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(steamRoot, "config", "avatarcache", "76561198000000001.png"), [1]);
            Check(SteamInstallationScanner.AccountAvatarCache("76561198000000001", steamRoot) is { } cached && cached.EndsWith("76561198000000001.png", StringComparison.Ordinal)
                && SteamInstallationScanner.AccountAvatarCache("76561198000000002", steamRoot) is null
                && SteamInstallationScanner.AccountAvatarCache(@"..\config", steamRoot) is null,
                "El avatar de la cuenta de Steam se lee de la caché del cliente y solo con un SteamID válido");
        }
        finally { System.IO.Directory.Delete(steamRoot, recursive: true); }
    }

    private static Game CreateGame(long id, string title, string stableId) =>
        new(id, title, "Windows", "", "", "", null, "", false, false, 0, null, "") { StableId = stableId };
}
