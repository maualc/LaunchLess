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
            ["UiSyncQueued"] = ("Sync queued", "Sincronización en cola"),
            ["UiSyncDone"] = ("Sync complete", "Sincronización completada"),
            ["UiSyncError"] = ("Sync failed", "Error de sincronización"),
            ["UiSyncSkipped"] = ("Sync did not run. Check connection and account.", "No se pudo sincronizar. Comprueba la conexión y la cuenta."),
            ["UiSyncReconnect"] = ("Sign in again.", "Vuelve a iniciar sesión."),
            ["UiConnecting"] = ("Connecting…", "Conectando…"),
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
            // Sidebar Categories
            ["UiCreateCategory"] = ("Create category", "Crear categoría"),
            ["UiNewCategory"] = ("New category", "Nueva categoría"),
            ["UiRenameCategory"] = ("Rename category", "Renombrar categoría"),
            ["UiDeleteCategory"] = ("Delete category", "Eliminar categoría"),
            ["UiCategoryName"] = ("Category name", "Nombre de la categoría"),
            ["UiSaveChanges"] = ("Save changes", "Guardar cambios"),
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
            ["UiMetadataPreviewCandidate"] = ("Preview selected candidate", "Previsualizar candidato"),
            // Appearance & 10-role Palette Editor
            ["UiAppearanceTab"] = ("Appearance & Palettes", "Apariencia y paletas"),
            ["UiPaletteAutoDerive"] = ("Auto-derive surfaces from Canvas", "Derivar superficies desde el fondo"),
            ["UiPaletteAutoDerivedStatus"] = ("Derived readable surfaces from the current Canvas colour (preview).", "Superficies legibles derivadas del color de fondo actual (vista previa)."),
            ["UiPaletteOpenWizard"] = ("Open full Theme & Background Wizard…", "Abrir asistente completo de tema y fondo…"),
            ["UiPalettePresetCharcoal"] = ("Charcoal", "Carbón"),
            ["UiPalettePresetOled"] = ("OLED Black", "Negro OLED"),
            ["UiPalettePresetSoft"] = ("Soft Dark", "Gris oscuro"),
            ["UiPalettePresetMidnight"] = ("Midnight Blue", "Azul noche"),
            ["UiPalettePresetWarm"] = ("Warm Ember", "Carbón cálido"),
            ["UiPaletteNameRequired"] = ("Enter a palette name between 1 and 32 characters.", "Escribe un nombre de paleta de 1 a 32 caracteres."),
            ["UiPaletteSaveFailed"] = ("Could not save palette: {0}", "No se pudo guardar la paleta: {0}"),
            // Settings Tabs
            ["UiSettingsTabGeneral"] = ("General & Profiles", "General y perfiles"),
            ["UiSettingsTabDisplay"] = ("Display Profiles", "Perfiles de pantalla"),
            ["UiSettingsTabCompat"] = ("Proton, CEF & Linux", "Proton, CEF y Linux"),
            ["UiSettingsTabDownloads"] = ("Downloads, Storage & Network", "Descargas, almacenamiento y red"),
            ["UiSettingsTabSync"] = ("Auto-Sync", "Sincronización"),
            ["UiSettingsTabOffers"] = ("Offers & Prices", "Ofertas y precios"),
            ["UiSettingsTabMedia"] = ("Media & Cache", "Medios y caché"),
            ["UiSettingsTabSocialOverlay"] = ("Friends, Overlay & HUD", "Amigos, overlay y HUD"),
            ["UiSettingsTabPluginsStorage"] = ("Plugins & Storage", "Plugins y discos"),
            ["UiSettingsTabAudioPortable"] = ("Audio & Portable", "Audio y modo portátil"),
            ["UiSettingsTabSecurity"] = ("Security & Backups", "Seguridad y copias"),
            // Settings General & Accessibility
            ["UiSettingsLanguageHeading"] = ("Language (applies live)", "Idioma (se aplica al instante)"),
            ["UiSettingsAutostart"] = ("Start LaunchLess on login (Portal / XDG Autostart)", "Iniciar LaunchLess al iniciar sesión (Portal / XDG Autostart)"),
            ["UiSettingsTrayMinimize"] = ("Minimize to system tray on close (StatusNotifierItem + low memory trim)", "Minimizar a la bandeja del sistema al cerrar (StatusNotifierItem + bajo consumo)"),
            ["UiSettingsProfilePicker"] = ("Show profile picker on startup (when multiple profiles exist)", "Mostrar selector de perfil al iniciar (si hay varios perfiles)"),
            ["UiSettingsAccessibilityHeading"] = ("Accessibility", "Accesibilidad"),
            ["UiSettingsHighContrast"] = ("High contrast interface", "Interfaz de alto contraste"),
            ["UiSettingsReducedMotion"] = ("Reduce motion and transitions", "Reducir movimiento y transiciones"),
            ["UiSettingsTextScale"] = ("Text scale: {0}%", "Escala de texto: {0}%"),
            ["UiSettingsMediaBgHeading"] = ("Steam ID & Console Background Media", "Steam ID y fondo de Consola"),
            ["UiSettingsClearBackgrounds"] = ("Clear backgrounds", "Limpiar fondos"),
            ["UiSettingsSaveGeneral"] = ("Save general settings", "Guardar ajustes generales"),
            ["UiSettingsProfilesHeading"] = ("Local profiles (non-active profiles can be deleted safely)", "Perfiles locales (los perfiles inactivos se pueden eliminar con seguridad)"),
            ["UiSettingsDeleteProfile"] = ("Delete selected profile", "Eliminar perfil seleccionado"),
            ["UiSettingsLanguageApplied"] = ("Language applied live ({0}).", "Idioma aplicado al instante ({0})."),
            ["UiSettingsResetHeading"] = ("Settings Reset (games, saves & credentials are never deleted)", "Restablecer ajustes (nunca borra juegos, partidas ni credenciales)"),
            ["UiSettingsResetCategory"] = ("Reset selected category", "Restablecer categoría seleccionada"),
            ["UiSettingsResetAll"] = ("Complete settings reset ({0} preferences)", "Restablecer todos los ajustes ({0} preferencias)"),
            // Settings Display Profiles
            ["UiSettingsDisplayConnectedHeading"] = ("Connected displays (Hyprland / KDE KScreen / xrandr)", "Pantallas conectadas (Hyprland / KDE KScreen / xrandr)"),
            ["UiSettingsDetectDisplays"] = ("Detect displays", "Detectar pantallas"),
            ["UiSettingsDisplayModeHeading"] = ("Mode configuration & capture", "Configuración de modo y captura"),
            ["UiSettingsApplyModeNow"] = ("Apply mode now", "Aplicar modo ahora"),
            ["UiSettingsSaveDisplayProfile"] = ("Save profile", "Guardar perfil"),
            ["UiSettingsRevertBaseline"] = ("Revert to baseline", "Restaurar modo inicial"),
            ["UiSettingsSavedDisplaysHeading"] = ("Saved display profiles (for Console / per-game)", "Perfiles de pantalla guardados (Consola / por juego)"),
            ["UiSettingsApplyDisplayProfile"] = ("Apply selected profile", "Aplicar perfil seleccionado"),
            ["UiSettingsDeleteDisplayProfile"] = ("Delete profile", "Eliminar perfil"),
            // Settings Proton, CEF & Linux
            ["UiSettingsDefaultProtonHeading"] = ("Default Proton runtime", "Versión de Proton predeterminada"),
            ["UiSettingsSetDefaultProton"] = ("Set default Proton", "Establecer Proton predeterminado"),
            ["UiSettingsDeleteProton"] = ("Delete selected managed Proton", "Eliminar Proton gestionado"),
            ["UiSettingsGeProtonHeading"] = ("GE-Proton manager (GloriousEggroll · SHA-512 verified)", "Gestor de GE-Proton (GloriousEggroll · verificado con SHA-512)"),
            ["UiSettingsListGeProton"] = ("List GE-Proton releases", "Listar versiones de GE-Proton"),
            ["UiSettingsInstallGeProton"] = ("Install selected / latest GE-Proton", "Instalar GE-Proton seleccionado / último"),
            ["UiSettingsUmuHeading"] = ("umu-launcher runtime", "Entorno umu-launcher"),
            ["UiSettingsInstallUmu"] = ("Install verified umu-launcher", "Instalar umu-launcher verificado"),
            ["UiSettingsCefHeading"] = ("Embedded Browser (CEF OSR runtime)", "Navegador integrado (entorno CEF OSR)"),
            ["UiSettingsCefInstall"] = ("Install / Update CEF OSR runtime", "Instalar / actualizar entorno CEF OSR"),
            ["UiSettingsCefClearCache"] = ("Clear CEF browser cache", "Vaciar caché del navegador CEF"),
            ["UiSettingsCefRemove"] = ("Remove managed CEF runtime", "Eliminar entorno CEF gestionado"),
            ["UiSettingsWrappersHeading"] = ("Global wrappers & availability", "Envoltorios globales y disponibilidad"),
            ["UiSettingsWrapperGameMode"] = ("Enable GameMode by default", "Activar GameMode por defecto"),
            ["UiSettingsWrapperMangoHud"] = ("Enable MangoHud by default", "Activar MangoHud por defecto"),
            ["UiSettingsWrapperGamescope"] = ("Enable Gamescope by default", "Activar Gamescope por defecto"),
            ["UiSettingsWrapperDgpu"] = ("Prefer dedicated GPU (NVIDIA Optimus / AMD PRIME)", "Preferir GPU dedicada (NVIDIA Optimus / AMD PRIME)"),
            ["UiSettingsSaveWrappers"] = ("Save global wrapper defaults", "Guardar envoltorios predeterminados"),
            ["UiSettingsCheckFlatpakRom"] = ("Check Flatpak ROM / disk permissions", "Comprobar permisos Flatpak de ROMs / discos"),
            ["UiSettingsHidrawHeading"] = ("Controller udev / hidraw diagnostics", "Diagnóstico udev / hidraw de mandos"),
            // Settings Downloads, Storage & Network
            ["UiSettingsSpeedLimitHeading"] = ("Global download speed limit (MB/s, 0 = unlimited)", "Límite global de velocidad de descarga (MB/s, 0 = ilimitado)"),
            ["UiSettingsApplySpeedLimit"] = ("Apply speed limit", "Aplicar límite de velocidad"),
            ["UiSettingsMountedStorageHeading"] = ("Mounted storage", "Almacenamiento montado"),
            ["UiSettingsDiskInventoryHeading"] = ("Disk & Media Inventory", "Inventario de disco y medios"),
            ["UiSettingsScanDiskUsage"] = ("Scan disk usage", "Analizar uso de disco"),
            ["UiSettingsClearArtworkCache"] = ("Clear artwork & thumbnail caches", "Vaciar caché de portadas y miniaturas"),
            ["UiSettingsClearCefCacheShort"] = ("Clear CEF cache", "Vaciar caché CEF"),
            ["UiSettingsSpeedTestHeading"] = ("Internet Speed Test", "Prueba de velocidad de Internet"),
            ["UiSettingsRunSpeedTest"] = ("Run internet speed test", "Iniciar prueba de velocidad"),
            ["UiSettingsStopSpeedTest"] = ("Stop test", "Detener prueba"),
            // Settings Audio & Portable
            ["UiSettingsAudioPlaybackHeading"] = ("Audio playback", "Reproducción de audio"),
            ["UiSettingsUiSounds"] = ("Enable low-latency UI sounds (SDL3 Audio / libmpv)", "Activar sonidos de interfaz de baja latencia (SDL3 Audio / libmpv)"),
            ["UiSettingsSaveAudio"] = ("Save audio settings", "Guardar ajustes de audio"),
            ["UiSettingsPortableHeading"] = ("Portable mode & paths", "Modo portátil y rutas"),
            ["UiSettingsPortableExportHeading"] = ("Portable Library Export (sanitized SQLite snapshot + preferences)", "Exportación portátil de biblioteca (instantánea SQLite saneada + preferencias)"),
            ["UiSettingsPortableExportDesc"] = ("Creates a clean, self-contained portable copy or .zip archive with a live SQLite backup, stripping machine-bound tokens and transient lock/cache files.",
                "Crea una copia portátil independiente o un archivo .zip con respaldo SQLite en vivo, eliminando tokens ligados al equipo y archivos temporales."),
            ["UiSettingsPortableIncludeMedia"] = ("Include media cache (covers, artwork & thumbnails)", "Incluir caché multimedia (portadas, arte y miniaturas)"),
            ["UiSettingsPortableIncludePlugins"] = ("Include plugin manifests (excludes plugin secrets)", "Incluir manifiestos de plugins (sin secretos de plugins)"),
            ["UiSettingsPortableIncludeSaves"] = ("Include game save backups", "Incluir copias de partidas guardadas"),
            ["UiSettingsExportPortableFolder"] = ("Export Portable Copy (Folder)…", "Exportar copia portátil (carpeta)…"),
            ["UiSettingsExportPortableZip"] = ("Export Portable Archive (.zip)…", "Exportar archivo portátil (.zip)…"),
            // Settings Security & Backups
            ["UiSettingsSecretsHeading"] = ("Secret storage & Keyring migration", "Almacenamiento seguro y migración al llavero"),
            ["UiSettingsMigrateSecrets"] = ("Migrate stored secrets to system keyring", "Migrar secretos guardados al llavero del sistema"),
            ["UiSettingsBackupHeading"] = ("Library Backup & Restore (.llbackup)", "Copia de seguridad y restauración (.llbackup)"),
            ["UiSettingsExportBackup"] = ("Export full backup (.llbackup)", "Exportar copia completa (.llbackup)"),
            ["UiSettingsRestoreReplace"] = ("Restore from .llbackup (Replace)", "Restaurar desde .llbackup (Reemplazar)"),
            ["UiSettingsRestoreMerge"] = ("Merge from .llbackup", "Fusionar desde .llbackup"),
            ["UiSettingsExchangeHeading"] = ("Library Exchange & Diagnostics", "Intercambio de biblioteca y diagnóstico"),
            ["UiSettingsExportJson"] = ("Export LaunchLess JSON", "Exportar JSON de LaunchLess"),
            ["UiSettingsImportJson"] = ("Import LaunchLess JSON", "Importar JSON de LaunchLess"),
            ["UiSettingsImportPlaynite"] = ("Import Playnite (.zip)", "Importar Playnite (.zip)"),
            ["UiSettingsExportDiagnostics"] = ("Export sanitized diagnostics", "Exportar diagnóstico saneado"),
            // Settings Sync, Offers, Media, Social/Overlay, Plugins
            ["UiSettingsSyncHeading"] = ("Background synchronization", "Sincronización en segundo plano"),
            ["UiSettingsSyncEnabled"] = ("Enable automatic background synchronization", "Activar sincronización automática en segundo plano"),
            ["UiSettingsSyncPaused"] = ("Pause all automatic sync temporarily", "Pausar temporalmente toda la sincronización automática"),
            ["UiSettingsSyncPauseDuringGame"] = ("Pause automatic sync while a game is running", "Pausar la sincronización automática mientras juegas"),
            ["UiSettingsSyncCadenceHeading"] = ("Sync cadence (minutes, 15–1440)", "Intervalo de sincronización (minutos, 15–1440)"),
            ["UiSettingsSyncMeteredHeading"] = ("Metered & offline connectivity behavior", "Comportamiento en redes medidas y sin conexión"),
            ["UiSettingsSyncOfflineMode"] = ("Prefer offline mode (skip background network probes)", "Preferir modo sin conexión (omitir comprobaciones de red en segundo plano)"),
            ["UiSettingsSaveSync"] = ("Save sync settings", "Guardar ajustes de sincronización"),
            ["UiSettingsOffersRegionHeading"] = ("Currency & Storefront Region", "Moneda y región de tiendas"),
            ["UiSettingsOffersCurrency"] = ("Default currency", "Moneda predeterminada"),
            ["UiSettingsOffersCountry"] = ("Default country", "País predeterminado"),
            ["UiSettingsOffersStoresHeading"] = ("Enabled offer stores", "Tiendas de ofertas activas"),
            ["UiSettingsOffersRefreshHeading"] = ("Auto-refresh interval (minutes, 30–1440)", "Intervalo de actualización automática (minutos, 30–1440)"),
            ["UiSettingsOffersPriceAlerts"] = ("Enable target-price drop alert notifications", "Activar alertas cuando un juego baje del precio objetivo"),
            ["UiSettingsSaveOffers"] = ("Save offers & price watch settings", "Guardar ajustes de ofertas y precios"),
            ["UiSettingsMediaImagesHeading"] = ("Covers & Screenshots policy", "Política de portadas y capturas"),
            ["UiSettingsMediaImagesStream"] = ("Stream remote covers & screenshots", "Cargar portadas y capturas en línea"),
            ["UiSettingsMediaImagesDownload"] = ("Persist covers & screenshots locally", "Guardar portadas y capturas en local"),
            ["UiSettingsMediaTrailersHeading"] = ("Trailers policy", "Política de tráileres"),
            ["UiSettingsMediaTrailersStream"] = ("Stream remote trailers", "Reproducir tráileres en línea"),
            ["UiSettingsMediaTrailersDownload"] = ("Cache trailers persistently", "Guardar tráileres en caché local"),
            ["UiSettingsMediaMusicHeading"] = ("Music policy", "Política de música"),
            ["UiSettingsMediaMusicStream"] = ("Stream remote music previews", "Reproducir avances musicales en línea"),
            ["UiSettingsMediaMusicDownload"] = ("Cache music persistently", "Guardar música en caché local"),
            ["UiSettingsMediaPauseHeavy"] = ("Pause heavy media downloads while a game is running", "Pausar descargas multimedia pesadas mientras juegas"),
            ["UiSettingsSaveMedia"] = ("Save media policy", "Guardar política multimedia"),
            ["UiSettingsMediaInventoryHeading"] = ("Profile Media Cache Inventory", "Inventario de caché multimedia del perfil"),
            ["UiSettingsMediaRecalc"] = ("Recalculate cache size", "Recalcular tamaño de caché"),
            ["UiSettingsMediaClear"] = ("Clear Media Cache", "Vaciar caché multimedia"),
            ["UiSettingsMediaRelocateHeading"] = ("Relocate Media Cache Folder", "Cambiar carpeta de caché multimedia"),
            ["UiSettingsMediaApplyRoot"] = ("Relocate media cache path", "Aplicar nueva carpeta de caché"),
            ["UiSettingsMediaDefaultRoot"] = ("Use default path", "Usar carpeta predeterminada"),
            ["UiSettingsFriendsHeading"] = ("Friends Presence", "Presencia de amigos"),
            ["UiSettingsFriendsRefresh"] = ("Refresh interval (minutes):", "Intervalo de actualización (minutos):"),
            ["UiSettingsFriendsNotifyPlaying"] = ("Show toast notification when a friend starts playing", "Mostrar notificación cuando un amigo empiece a jugar"),
            ["UiSettingsOverlayHotkeyHeading"] = ("In-Game Overlay & Hotkey", "Overlay en juego y atajo de teclado"),
            ["UiSettingsOverlayEnabled"] = ("Enable in-game overlay", "Activar overlay dentro del juego"),
            ["UiSettingsHudDefaultsHeading"] = ("Performance HUD Defaults", "Valores predeterminados del HUD de rendimiento"),
            ["UiSettingsHudEnabled"] = ("Enable Performance HUD by default", "Activar el HUD de rendimiento por defecto"),
            ["UiSettingsNotifHeading"] = ("Notifications", "Notificaciones"),
            ["UiSettingsNotifSound"] = ("Play notification sounds", "Reproducir sonidos de notificación"),
            ["UiSettingsNotifSessionSummary"] = ("Show play-session summary card when a game closes", "Mostrar resumen de la sesión al cerrar un juego"),
            ["UiSettingsNotifReconnect"] = ("Notify when a store account needs reconnection", "Avisar cuando una cuenta de tienda necesite reconexión"),
            ["UiSettingsNotifDownloadComplete"] = ("Notify when downloads complete", "Avisar al completar descargas"),
            ["UiSettingsNotifDownloadFailed"] = ("Notify when downloads fail", "Avisar si falla una descarga"),
            ["UiSettingsNotifDuration"] = ("Toast duration (seconds, 2–20):", "Duración de avisos (segundos, 2–20):"),
            ["UiSettingsSaveSocial"] = ("Save friends, overlay & notification settings", "Guardar ajustes de amigos, overlay y notificaciones"),
            ["UiSettingsPluginsHeading"] = ("Installed Plugins & Host Status", "Plugins instalados y estado del host"),
            ["UiSettingsPluginsAutoStart"] = ("Start out-of-process PluginHost automatically when enabled plugins exist", "Iniciar PluginHost automáticamente si hay plugins activados"),
            ["UiSettingsPluginsAllowNetwork"] = ("Allow granted network permissions for verified plugins", "Permitir acceso de red concedido a plugins verificados"),
            ["UiSettingsSavePlugins"] = ("Save plugin host settings", "Guardar ajustes de plugins"),
            ["UiSettingsMultiDiskHeading"] = ("Multi-Disk Storage Inventory (Drives & Installed Games)", "Inventario multidisco (unidades y juegos instalados)"),
            ["UiSettingsRefreshPluginsStorage"] = ("Refresh plugins & multi-disk inventory", "Actualizar plugins e inventario de discos"),
            // Live Performance HUD
            ["UiHudNativeToggle"] = ("Native floating HUD", "HUD flotante nativo"),
            ["UiHudNativeOn"] = ("Floating HUD On", "HUD flotante activado"),
            ["UiHudNativeOff"] = ("Floating HUD Off", "HUD flotante desactivado"),
            ["UiHudPositionTopLeft"] = ("Top-Left", "Arriba a la izquierda"),
            ["UiHudPositionTopRight"] = ("Top-Right", "Arriba a la derecha"),
            ["UiHudPositionBottomLeft"] = ("Bottom-Left", "Abajo a la izquierda"),
            ["UiHudPositionBottomRight"] = ("Bottom-Right", "Abajo a la derecha"),
            ["UiHudDetailCompact"] = ("Compact", "Compacto"),
            ["UiHudDetailFull"] = ("Full", "Completo"),
            ["UiHudDetailCompactDesc"] = ("Compact (FPS & frame time)", "Compacto (FPS y tiempo de fotograma)"),
            ["UiHudDetailFullDesc"] = ("Full (FPS, CPU, GPU, RAM & temps)", "Completo (FPS, CPU, GPU, RAM y temperaturas)"),
            ["UiHudAppliedLive"] = ("Performance HUD updated live.", "HUD de rendimiento actualizado al instante."),
            ["UiHudSavedNextLaunch"] = ("HUD settings saved.", "Ajustes del HUD guardados."),
            ["UiHudSaveButton"] = ("Save HUD", "Guardar HUD"),
            ["UiHudMangoLabel"] = ("Performance HUD / MangoHud", "HUD de rendimiento / MangoHud"),
            // Game Overlay
            ["UiOverlayTitle"] = ("LaunchLess Game Overlay", "Overlay de juego LaunchLess"),
            ["UiOverlayTitleGame"] = ("Game Overlay · {0}", "Overlay de juego · {0}"),
            ["UiOverlayTabSession"] = ("Session & Audio", "Sesión y audio"),
            ["UiOverlayTabNotes"] = ("Notes & Checklists", "Notas y listas"),
            ["UiOverlayTabAchievements"] = ("Achievements", "Logros"),
            ["UiOverlayTabTimer"] = ("Timer & Alarm", "Temporizador y alarma"),
            ["UiOverlayTabFriends"] = ("Friends & Chat", "Amigos y chat"),
            ["UiOverlayTabBrowser"] = ("Browser & Guides", "Navegador y guías"),
            ["UiOverlayTabRetroArch"] = ("RetroArch", "RetroArch"),
            ["UiOverlayReturnToGame"] = ("Return to game", "Volver al juego"),
            ["UiOverlayCompactHud"] = ("Compact Pinned HUD", "HUD compacto fijado"),
            ["UiOverlayExpandDock"] = ("Expand Panel Dock", "Expandir panel"),
            ["UiOverlayQuickScreenshot"] = ("Quick screenshot", "Captura rápida"),
            ["UiOverlayForceQuit"] = ("Force quit game safely", "Forzar cierre seguro"),
            ["UiOverlayPauseGame"] = ("Pause game (Quick Resume)", "Pausar juego (Quick Resume)"),
            ["UiOverlayResumeGame"] = ("Resume game", "Reanudar juego"),
            ["UiOverlayPauseBlocked"] = ("Pause Blocked ({0})", "Pausa bloqueada ({0})"),
            ["UiOverlayRefreshStreams"] = ("Refresh game audio streams", "Actualizar canales de audio"),
            ["UiOverlayNativeHudCard"] = ("Native Performance HUD (Live)", "HUD de rendimiento nativo (en vivo)"),
            ["UiOverlayQuickResumeCard"] = ("Multi-Game Quick Resume & Anti-Cheat Filter", "Quick Resume multijuego y filtro antitrampas"),
            ["UiOverlayAudioMixerCard"] = ("Per-game PipeWire / PulseAudio Mixer", "Mezclador por juego (PipeWire / PulseAudio)"),
            ["UiOverlayHotkeyCard"] = ("Overlay Shortcut Hotkey", "Atajo de teclado del overlay"),
            // QuickMenu
            ["UiQuickMenuGameOverlay"] = ("Game overlay", "Overlay de juego"),
            ["UiQuickMenuSuspend"] = ("Suspend", "Suspender"),
            ["UiQuickMenuRestart"] = ("Restart", "Reiniciar"),
            ["UiQuickMenuShutDown"] = ("Shut down", "Apagar"),
            ["UiQuickMenuContinue"] = ("Continue", "Continuar"),
            ["UiQuickMenuConfirmSuspend"] = ("Suspend this device?", "¿Suspender este equipo?"),
            ["UiQuickMenuConfirmPower"] = ("{0} this device? Save work in any open applications first.", "¿{0} este equipo? Guarda antes tu trabajo en las aplicaciones abiertas."),
            ["UiQuickMenuResumeGame"] = ("Resume game", "Reanudar juego"),
            // Updater, External Game & Tray / Notifications
            ["UiUpdaterTitle"] = ("Application Updates", "Actualizaciones de la aplicación"),
            ["UiUpdaterCheckNow"] = ("Check for updates", "Buscar actualizaciones"),
            ["UiUpdaterUpToDate"] = ("LaunchLess is up to date.", "LaunchLess está actualizado."),
            ["UiUpdaterAvailable"] = ("Update available: {0}", "Actualización disponible: {0}"),
            ["UiUpdaterDownloadInstall"] = ("Download & install", "Descargar e instalar"),
            ["UiUpdaterInstalling"] = ("Installing update…", "Instalando actualización…"),
            ["UiUpdaterRestartToApply"] = ("Restart LaunchLess to finish updating.", "Reinicia LaunchLess para completar la actualización."),
            ["UiUpdaterCheckFailed"] = ("Could not check for updates: {0}", "No se pudieron comprobar actualizaciones: {0}"),
            ["UiExternalGameBadge"] = ("External game", "Juego externo"),
            ["UiExternalGameRunning"] = ("Running externally · {0}", "En ejecución externa · {0}"),
            ["UiExternalGameTracking"] = ("Tracking external game session", "Registrando sesión de juego externo"),
            ["UiTrayOpenDesktop"] = ("Open LaunchLess (Desktop)", "Abrir LaunchLess (Escritorio)"),
            ["UiTrayOpenConsole"] = ("Open Console Mode", "Abrir modo Consola"),
            ["UiTrayQuickMenu"] = ("Quick Menu", "Menú rápido"),
            ["UiTrayCheckUpdates"] = ("Check for Updates", "Buscar actualizaciones"),
            ["UiTrayQuit"] = ("Quit LaunchLess", "Salir de LaunchLess"),
            ["UiNotifSessionSummary"] = ("Session finished · {0}", "Sesión finalizada · {0}"),
            ["UiNotifDownloadComplete"] = ("Download complete: {0}", "Descarga completada: {0}"),
            ["UiNotifDownloadFailed"] = ("Download failed: {0}", "Descarga fallida: {0}"),
            ["UiNotifFriendPlaying"] = ("{0} is now playing {1}", "{0} está jugando a {1}")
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
