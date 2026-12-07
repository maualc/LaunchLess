using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }
    public LocExtension(string key) => Key = key;

    public string Key { get; set; } = "";
    public string? Fallback { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        Loc.T(Key, Fallback);
}

public static class Loc
{
    private static readonly IReadOnlyDictionary<string, (string En, string Es)> LinuxUiStrings =
        new Dictionary<string, (string En, string Es)>(StringComparer.Ordinal)
        {
            ["UiSearchLibrary"] = ("Search library", "Buscar en la biblioteca"),
            ["UiConsole"] = ("Console", "Consola"),
            ["UiRefresh"] = ("Refresh", "Actualizar"),
            ["UiSidebar"] = ("Sidebar", "Panel lateral"),
            ["UiViewList"] = ("View: List", "Vista: Lista"),
            ["UiFilters"] = ("Filters", "Filtros"),
            ["UiBulkEdit"] = ("Bulk edit", "Edición masiva"),
            ["UiSurpriseMe"] = ("Surprise me", "Sorpréndeme"),
            ["UiAddLocalGame"] = ("Add local game", "Añadir juego local"),
            ["UiImportRoms"] = ("Import ROMs", "Importar ROMs"),
            ["UiEmulation"] = ("Emulation", "Emulación"),
            ["UiMetadata"] = ("Metadata", "Metadatos"),
            ["UiImportDiagnostics"] = ("Import / Diagnostics", "Importar / Diagnóstico"),
            ["UiConnections"] = ("Connections", "Conexiones"),
            ["UiConnectionsSubtitle"] = ("Manage connected storefronts, local Linux launchers, itch.io, and RetroAchievements.",
                "Gestiona tiendas conectadas, lanzadores locales de Linux, itch.io y RetroAchievements."),
            ["UiDownloads"] = ("Downloads", "Descargas"),
            ["UiProfiles"] = ("Profiles", "Perfiles"),
            ["UiFriendsAchievements"] = ("Friends & Achievements", "Amigos y logros"),
            ["UiActivity"] = ("Activity", "Actividad"),
            ["UiNews"] = ("News", "Noticias"),
            ["UiOffers"] = ("Offers", "Ofertas"),
            ["UiOffersTitle"] = ("Offers and wishlist", "Ofertas y lista de deseados"),
            ["UiOffersSearch"] = ("Search offers", "Buscar ofertas"),
            ["UiOffersCountry"] = ("Country", "País"),
            ["UiOffersAddWishlist"] = ("Add to wishlist", "Añadir a deseados"),
            ["UiOffersRemoveWishlist"] = ("Remove from wishlist", "Quitar de deseados"),
            ["UiOffersOpenStore"] = ("Open store page", "Abrir tienda"),
            ["UiOffersAllStores"] = ("All stores", "Todas las tiendas"),
            ["UiOffersCurrencyAuto"] = ("Currency: Auto", "Moneda: Auto"),
            ["UiPlugins"] = ("Plugins", "Plugins"),
            ["UiCaptures"] = ("Captures", "Capturas"),
            ["UiSettings"] = ("Settings", "Ajustes"),
            ["UiKeyboard"] = ("Keyboard", "Teclado"),
            ["UiQuickMenu"] = ("Quick menu", "Menú rápido"),
            ["UiTray"] = ("Tray", "Bandeja"),
            ["UiUpdates"] = ("Updates", "Actualizaciones"),
            ["UiLibrary"] = ("Library", "Biblioteca"),
            ["UiAllGames"] = ("All games", "Todos los juegos"),
            ["UiFavorites"] = ("Favorites", "Favoritos"),
            ["UiInstalled"] = ("Installed", "Instalados"),
            ["UiStores"] = ("Stores", "Tiendas"),
            ["UiClose"] = ("Close", "Cerrar"),
            ["UiBrowse"] = ("Browse", "Examinar"),
            ["UiInstallGame"] = ("Install game", "Instalar juego"),
            ["UiManageInstallation"] = ("Manage installation", "Gestionar instalación"),
            ["UiInstallFolder"] = ("Installation folder", "Carpeta de instalación"),
            ["UiAddToDownloads"] = ("Add to downloads", "Añadir a descargas"),
            ["UiDlcSection"] = ("Downloadable content (DLC)", "Contenido descargable (DLC)"),
            ["UiDlcBaseOnly"] = ("Base game only (skip DLCs)", "Solo juego base (sin DLCs)"),
            ["UiDlcAllOwned"] = ("Include all owned DLCs", "Incluir todos los DLCs en propiedad"),
            ["UiDlcSelectedOnly"] = ("Choose specific DLCs", "Elegir DLCs concretos"),
            ["UiDlcSelectAll"] = ("Select all", "Seleccionar todos"),
            ["UiDlcClear"] = ("Base only", "Solo base"),
            ["UiDlcCustomIdsPlaceholder"] = ("Optional DLC IDs (comma-separated)", "IDs de DLC opcionales (separados por comas)"),
            ["UiPauseGame"] = ("Pause game", "Pausar juego"),
            ["UiSystemVolume"] = ("System volume", "Volumen del sistema"),
            ["UiMute"] = ("Mute", "Silenciar"),
            ["UiAudioOutput"] = ("Audio output", "Salida de audio"),
            ["UiSetOutput"] = ("Set output", "Aplicar salida"),
            ["UiConsoleMusic"] = ("Console music", "Música de consola"),
            ["UiPowerProfile"] = ("Power profile", "Perfil de energía"),
            ["UiApply"] = ("Apply", "Aplicar"),
            ["UiDisplayBrightness"] = ("Display brightness", "Brillo de pantalla"),
            ["UiApplyBrightness"] = ("Apply brightness", "Aplicar brillo"),
            ["UiChangeTheme"] = ("Change theme", "Cambiar tema"),
            ["UiReturnToDesktop"] = ("Return to Desktop", "Volver al escritorio"),
            ["UiExitLaunchLess"] = ("Exit LaunchLess", "Salir de LaunchLess"),
            ["UiConnectionsAndStorefronts"] = ("Connections & Storefronts", "Conexiones y tiendas"),
            ["UiManageStoreConnections"] = ("Manage Store Connections & RetroAchievements", "Gestionar conexiones de tiendas y RetroAchievements")
        };

    public static string T(string key, string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return fallback ?? "";
        var translated = LocalizationService.TranslateKey(key);
        if (!string.IsNullOrWhiteSpace(translated) && !string.Equals(translated, key, StringComparison.Ordinal))
            return translated;
        if (LinuxUiStrings.TryGetValue(key, out var entry))
            return string.Equals(LocalizationService.CurrentCode, "es-ES", StringComparison.OrdinalIgnoreCase)
                ? entry.Es
                : entry.En;
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            var fallbackTranslated = LocalizationService.Translate(fallback);
            if (!string.IsNullOrWhiteSpace(fallbackTranslated)) return fallbackTranslated;
        }
        return fallback ?? key;
    }

    public static void SetLanguage(string? languageCode)
    {
        _ = LocalizationService.SetLanguage(languageCode);
    }
}
