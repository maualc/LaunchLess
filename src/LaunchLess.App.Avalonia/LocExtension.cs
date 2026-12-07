using System.ComponentModel;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }
    public LocExtension(string key) => Key = key;

    public string Key { get; set; } = "";
    public string? Fallback { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        Loc.Bind(Key, Fallback);
}

internal sealed class LocTextProxy : INotifyPropertyChanged
{
    private readonly string _key;
    private readonly string? _fallback;

    public LocTextProxy(string key, string? fallback)
    {
        _key = key;
        _fallback = fallback;
    }

    public string Value => Loc.T(_key, _fallback);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RaiseChanged()
    {
        if (PropertyChanged is null) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value))));
        }
    }
}

public static class Loc
{
    private static readonly object ListenerGate = new();
    private static readonly List<WeakReference<LocTextProxy>> Proxies = [];

    static Loc()
    {
        LocalizationService.LanguageChanged += (_, _) => NotifyLanguageChanged();
    }

    private static readonly IReadOnlyDictionary<string, (string En, string Es)> LinuxUiStrings =
        new Dictionary<string, (string En, string Es)>(StringComparer.Ordinal)
        {
            ["UiSearchLibrary"] = ("Search library", "Buscar en la biblioteca"),
            ["UiConsole"] = ("Console", "Consola"),
            ["UiDesktop"] = ("Desktop", "Escritorio"),
            ["UiRefresh"] = ("Refresh", "Actualizar"),
            ["UiSidebar"] = ("Sidebar", "Panel lateral"),
            ["UiViewList"] = ("View: List", "Vista: Lista"),
            ["UiViewGrid"] = ("View: Grid", "Vista: Cuadrícula"),
            ["UiViewTable"] = ("View: Table", "Vista: Tabla"),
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
            ["UiAll"] = ("All", "Todos"),
            ["UiFavorites"] = ("Favorites", "Favoritos"),
            ["UiInstalled"] = ("Installed", "Instalados"),
            ["UiUnplayed"] = ("Unplayed", "Sin jugar"),
            ["UiRecentlyPlayed"] = ("Recently played", "Jugados recientemente"),
            ["UiHidden"] = ("Hidden", "Ocultos"),
            ["UiStores"] = ("Stores", "Tiendas"),
            ["UiCollections"] = ("Collections", "Colecciones"),
            ["UiHubs"] = ("Hubs", "Centros"),
            ["UiConsoleShell"] = ("Console Shell", "Consola"),
            ["UiBrowser"] = ("Browser", "Navegador"),
            ["UiStorefronts"] = ("Storefronts", "Tiendas web"),
            ["UiSteamChat"] = ("Steam Chat", "Chat de Steam"),
            ["UiGameGroups"] = ("Groups / Duplicates", "Grupos / Duplicados"),
            ["UiSyncNow"] = ("Sync now", "Sincronizar"),
            ["UiSyncIdle"] = ("Sync ready", "Sincronización lista"),
            ["UiSyncRunning"] = ("Syncing…", "Sincronizando…"),
            ["UiSyncPausedGame"] = ("Sync paused (in game)", "Sincronización en pausa (jugando)"),
            ["UiSyncOffline"] = ("Sync offline", "Sin conexión"),
            ["UiSortBy"] = ("Sort", "Ordenar"),
            ["UiGroupBy"] = ("Group", "Agrupar"),
            ["UiSortTitle"] = ("Title", "Título"),
            ["UiSortPlaytime"] = ("Playtime", "Tiempo jugado"),
            ["UiSortLastPlayed"] = ("Last played", "Última partida"),
            ["UiSortRecentlyAdded"] = ("Recently added", "Añadidos recientemente"),
            ["UiSortReleaseDate"] = ("Release date", "Fecha de lanzamiento"),
            ["UiSortRating"] = ("Rating", "Valoración"),
            ["UiSortHltbMain"] = ("HLTB Main", "HLTB Principal"),
            ["UiGroupNone"] = ("No grouping", "Sin agrupar"),
            ["UiGroupStore"] = ("Store", "Tienda"),
            ["UiGroupCompletion"] = ("Completion status", "Estado de progreso"),
            ["UiGroupGenre"] = ("Genre", "Género"),
            ["UiGroupInstalled"] = ("Installed / Not installed", "Instalado / No instalado"),
            ["UiColTitle"] = ("Title", "Título"),
            ["UiColStore"] = ("Store", "Tienda"),
            ["UiColStatus"] = ("Status", "Estado"),
            ["UiColPlaytime"] = ("Playtime", "Horas"),
            ["UiColLastPlayed"] = ("Last played", "Última partida"),
            ["UiColHltb"] = ("HLTB", "HLTB"),
            ["UiColRating"] = ("Rating", "Nota"),
            ["UiColInstall"] = ("Install / Size", "Instalación / Tamaño"),
            ["UiPlay"] = ("Play", "Jugar"),
            ["UiInstall"] = ("Install", "Instalar"),
            ["UiUninstall"] = ("Uninstall", "Desinstalar"),
            ["UiCompatibility"] = ("Compatibility", "Compatibilidad"),
            ["UiVideo"] = ("Video", "Vídeo"),
            ["UiBackUpSaves"] = ("Back up saves", "Copia de partidas"),
            ["UiCloudSaves"] = ("Cloud saves", "Partidas en la nube"),
            ["UiAchievements"] = ("Achievements", "Logros"),
            ["UiGameNews"] = ("Game news", "Noticias del juego"),
            ["UiFavorite"] = ("Add favorite", "Añadir a favoritos"),
            ["UiRemoveFavorite"] = ("Remove favorite", "Quitar de favoritos"),
            ["UiEditGame"] = ("Edit game", "Editar juego"),
            ["UiOpenStorePage"] = ("Open store page", "Abrir página de tienda"),
            ["UiRefreshMetadata"] = ("Refresh metadata & images", "Actualizar metadatos e imágenes"),
            ["UiManageGroup"] = ("Manage game group / duplicates", "Gestionar grupo / duplicados"),
            ["UiOpenInstallFolder"] = ("Open install folder", "Abrir carpeta de instalación"),
            ["UiHideGame"] = ("Hide game", "Ocultar juego"),
            ["UiUnhideGame"] = ("Unhide game", "Mostrar juego"),
            ["UiAddToCollection"] = ("Add to collection", "Añadir a colección"),
            ["UiDescription"] = ("Description", "Descripción"),
            ["UiMediaGallery"] = ("Screenshots & Trailers", "Capturas y tráileres"),
            ["UiHltbSection"] = ("HowLongToBeat", "HowLongToBeat"),
            ["UiRefreshHltb"] = ("Lookup HLTB", "Consultar HLTB"),
            ["UiPcGamingWikiSection"] = ("PCGamingWiki", "PCGamingWiki"),
            ["UiOpenWiki"] = ("Open wiki", "Abrir wiki"),
            ["UiQuickEditSection"] = ("Notes, Status & Rating", "Notas, estado y valoración"),
            ["UiCompletionStatus"] = ("Completion status", "Estado"),
            ["UiUserRating"] = ("Your rating", "Tu valoración"),
            ["UiTags"] = ("Tags", "Etiquetas"),
            ["UiPersonalNotes"] = ("Personal notes", "Notas personales"),
            ["UiNotesPlaceholder"] = ("Write personal notes, tips, or checklists (auto-saved)…", "Escribe notas personales, trucos o recordatorios (se guarda automáticamente)…"),
            ["UiTagsPlaceholder"] = ("Comma-separated tags (press Enter to save)", "Etiquetas separadas por comas (pulsa Enter para guardar)"),
            ["UiSaved"] = ("Saved", "Guardado"),
            ["UiNoGameSelected"] = ("No game selected", "Ningún juego seleccionado"),
            ["UiMusic"] = ("♪ Music", "♪ Música"),
            ["UiClose"] = ("Close", "Cerrar"),
            ["UiCancel"] = ("Cancel", "Cancelar"),
            ["UiSave"] = ("Save", "Guardar"),
            ["UiRemove"] = ("Remove", "Quitar"),
            ["UiBrowse"] = ("Browse…", "Examinar…"),
            ["UiSearch"] = ("Search", "Buscar"),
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
            ["UiManageStoreConnections"] = ("Manage Store Connections & RetroAchievements", "Gestionar conexiones de tiendas y RetroAchievements"),
            // Game Group Manager
            ["UiGroupsTitle"] = ("Game groups & duplicates", "Grupos de juegos y duplicados"),
            ["UiGroupsSubtitle"] = ("Review probable duplicate titles across stores, merge or split copies, and pick your primary copy.",
                "Revisa posibles títulos duplicados entre tiendas, fusiona o separa copias y elige tu copia principal."),
            ["UiGroupsTabSuggestions"] = ("Duplicate suggestions", "Sugerencias de duplicados"),
            ["UiGroupsTabMerge"] = ("Merge games", "Fusionar juegos"),
            ["UiGroupsTabSplit"] = ("Split copies", "Separar copias"),
            ["UiGroupsTabCopies"] = ("Primary copy & copies", "Copia principal y copias"),
            ["UiGroupsMergeKeepFirst"] = ("Merge (keep first)", "Fusionar (conservar primero)"),
            ["UiGroupsMergeKeepSecond"] = ("Merge (keep second)", "Fusionar (conservar segundo)"),
            ["UiGroupsMergeSelected"] = ("Merge selected games", "Fusionar juegos seleccionados"),
            ["UiGroupsSplitSelected"] = ("Split selected copies", "Separar copias seleccionadas"),
            ["UiGroupsSetPrimary"] = ("Set as preferred / primary copy", "Establecer como copia principal"),
            ["UiGroupsRetireCopy"] = ("Retire copy", "Retirar copia"),
            ["UiGroupsRestoreCopy"] = ("Restore copy", "Restaurar copia"),
            // Add Game Window
            ["UiAddGameTitle"] = ("Add local or native Linux game", "Añadir juego local o nativo de Linux"),
            ["UiAddGameSearchSteam"] = ("Search Steam Store (autofill metadata & art)", "Buscar en Steam (autocompletar metadatos y portadas)"),
            ["UiAddGameSearchSteamPlaceholder"] = ("Type a game title to search Steam Store…", "Escribe el nombre de un juego para buscar en Steam…"),
            ["UiAddGameSteamAppId"] = ("Steam AppID (optional)", "Steam AppID (opcional)"),
            ["UiAddGameScanDesktop"] = ("Scan .desktop games", "Escanear juegos .desktop"),
            ["UiAddGameTitleLabel"] = ("Title", "Título"),
            ["UiAddGameExecutableLabel"] = ("Executable", "Ejecutable"),
            ["UiAddGameArgsLabel"] = ("Arguments", "Argumentos"),
            ["UiAddGameWorkDirLabel"] = ("Working directory", "Carpeta de trabajo"),
            ["UiAddGameTagsLabel"] = ("Tags", "Etiquetas"),
            ["UiAddGameDescriptionLabel"] = ("Description (optional)", "Descripción (opcional)"),
            ["UiAddGameButton"] = ("Add game", "Añadir juego"),
            // Metadata Sources Window
            ["UiMetadataTitle"] = ("Metadata sources, credentials & batch manager", "Fuentes de metadatos, credenciales y lotes"),
            ["UiMetadataTabPriorities"] = ("Source priorities", "Prioridades de fuentes"),
            ["UiMetadataTabProviders"] = ("Providers & credentials", "Proveedores y credenciales"),
            ["UiMetadataTabBatch"] = ("Batch & Search", "Lotes y búsqueda"),
            ["UiMetadataRunArtBatch"] = ("Run Metadata & Artwork Batch", "Ejecutar lote de metadatos y portadas"),
            ["UiMetadataPreviewFill"] = ("Preview batch (fill empty)", "Previsualizar lote (rellenar vacíos)"),
            ["UiMetadataPreviewAll"] = ("Preview batch (update all)", "Previsualizar lote (actualizar todo)"),
            ["UiMetadataApplyPreview"] = ("Apply preview", "Aplicar vista previa"),
            ["UiMetadataUndoBatch"] = ("Undo last batch", "Deshacer último lote"),
            ["UiMetadataResumeBatch"] = ("Resume pending batch", "Reanudar lote pendiente"),
            ["UiMetadataSearchProviders"] = ("Search providers", "Buscar en proveedores"),
            ["UiMetadataPreviewCandidate"] = ("Preview selected candidate", "Previsualizar candidato")
        };

    public static Binding Bind(string key, string? fallback = null)
    {
        var proxy = new LocTextProxy(key, fallback);
        lock (ListenerGate)
        {
            if (Proxies.Count > 256)
                Proxies.RemoveAll(r => !r.TryGetTarget(out _));
            Proxies.Add(new WeakReference<LocTextProxy>(proxy));
        }
        return new Binding(nameof(LocTextProxy.Value))
        {
            Source = proxy,
            Mode = BindingMode.OneWay
        };
    }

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

    public static string F(string key, string fallback, params object[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, T(key, fallback), args);

    public static void SetLanguage(string? languageCode)
    {
        _ = LocalizationService.SetLanguage(languageCode);
    }

    private static void NotifyLanguageChanged()
    {
        LocTextProxy[] live;
        lock (ListenerGate)
        {
            var remaining = new List<WeakReference<LocTextProxy>>(Proxies.Count);
            var targets = new List<LocTextProxy>(Proxies.Count);
            foreach (var weak in Proxies)
            {
                if (weak.TryGetTarget(out var target))
                {
                    remaining.Add(weak);
                    targets.Add(target);
                }
            }
            Proxies.Clear();
            Proxies.AddRange(remaining);
            live = targets.ToArray();
        }
        foreach (var proxy in live)
            proxy.RaiseChanged();
    }
}
