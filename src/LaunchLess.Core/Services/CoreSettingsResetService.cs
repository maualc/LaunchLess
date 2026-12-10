using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop.Services;

/// <summary>
/// Logical preference categories that can be reset individually or together via <see cref="CoreSettingsResetService"/>.
/// </summary>
public enum SettingsResetCategory
{
    Appearance,
    Library,
    Console,
    Audio,
    Downloads,
    Sync,
    Offers,
    Media,
    News,
    Friends,
    OverlayAndHud,
    Notifications,
    Emulation,
    Plugins,
    GeneralAndLaunch
}

/// <summary>
/// Describes a single resettable preference key, its default value, and its category.
/// </summary>
public sealed record SettingsResetEntry(
    string Key,
    string DefaultValue,
    SettingsResetCategory Category,
    bool DeleteOnReset = false);

/// <summary>
/// Cross-platform settings reset catalog covering all LaunchLess user preferences (100+ keys)
/// across Appearance, Library, Console, Audio, Downloads, Sync, Offers, Media, News, Friends,
/// Overlay/HUD, Notifications, Emulation, Plugins, and General/Launch settings.
/// Never touches user games, play sessions, provider accounts, or stored credentials.
/// </summary>
public static class CoreSettingsResetService
{
    private const string DefaultConsoleNavOrder =
        "[\"Inicio\",\"Biblioteca\",\"Logros\",\"Ofertas\",\"Tiendas\",\"Descargas\",\"Capturas\",\"Navegador\",\"Perfil\",\"Ajustes\"]";

    public static IReadOnlyList<SettingsResetEntry> Catalog { get; } = BuildCatalog();

    public static IReadOnlyDictionary<string, string> DefaultPreferences { get; } =
        Catalog
            .Where(e => !e.DeleteOnReset)
            .ToDictionary(e => e.Key, e => e.DefaultValue, StringComparer.Ordinal);

    public static IReadOnlyList<SettingsResetEntry> GetEntriesForCategory(SettingsResetCategory category) =>
        Catalog.Where(e => e.Category == category).ToArray();

    /// <summary>
    /// Resets all preferences belonging to <paramref name="category"/> to their defaults without
    /// modifying games, sessions, or credentials. Returns the number of preference keys reset.
    /// </summary>
    public static async Task<int> ResetCategoryAsync(
        LibraryStore store,
        SettingsResetCategory category,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var entries = GetEntriesForCategory(category);
        return await ApplyEntriesAsync(store, entries, includeMediaRoot: category == SettingsResetCategory.Media, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Resets every preference in <see cref="Catalog"/> to its default value without modifying
    /// games, sessions, or credentials. Returns the total number of preference keys reset.
    /// </summary>
    public static async Task<int> ResetAllAsync(LibraryStore store, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return await ApplyEntriesAsync(store, Catalog, includeMediaRoot: true, ct)
            .ConfigureAwait(false);
    }

    private static async Task<int> ApplyEntriesAsync(
        LibraryStore store,
        IReadOnlyList<SettingsResetEntry> entries,
        bool includeMediaRoot,
        CancellationToken ct)
    {
        var toSet = new Dictionary<string, string>(StringComparer.Ordinal);
        var toDelete = new List<string>();

        foreach (var entry in entries)
        {
            if (entry.DeleteOnReset)
                toDelete.Add(entry.Key);
            else
                toSet[entry.Key] = entry.DefaultValue;
        }

        if (includeMediaRoot)
            toSet[MediaStorageLocation.RootPreference] = MediaStorageLocation.DefaultRoot(store.DatabasePath);

        if (toSet.Count > 0)
            await store.SetPreferencesAsync(toSet, ct).ConfigureAwait(false);
        if (toDelete.Count > 0)
            await store.DeletePreferencesAsync(toDelete, ct).ConfigureAwait(false);

        return toSet.Count + toDelete.Count;
    }

    private static IReadOnlyList<SettingsResetEntry> BuildCatalog()
    {
        var list = new List<SettingsResetEntry>
        {
            // ==================== Appearance ====================
            new(AppearancePaletteCore.SurfaceKey, "charcoal", SettingsResetCategory.Appearance),
            new(AppearancePaletteCore.AccentKey, "neutral", SettingsResetCategory.Appearance),
            new("desktop.accessibility.highContrast", "false", SettingsResetCategory.Appearance),
            new("desktop.accessibility.textScale", "100", SettingsResetCategory.Appearance),
            new("desktop.accessibility.boldText", "false", SettingsResetCategory.Appearance),
            new("desktop.accessibility.strongFocus", "false", SettingsResetCategory.Appearance),
            new("desktop.sidebarContent", "all", SettingsResetCategory.Appearance),
            new("desktop.sidebarCollapsed", "false", SettingsResetCategory.Appearance),

            // ==================== General & Launch ====================
            new(LocalizationService.PreferenceKey, "en-US", SettingsResetCategory.GeneralAndLaunch, DeleteOnReset: true),
            new("startup.enabled", "false", SettingsResetCategory.GeneralAndLaunch),
            new("startup.tray", "false", SettingsResetCategory.GeneralAndLaunch),
            new("startup.closeToTray", "true", SettingsResetCategory.GeneralAndLaunch),
            new("startup.profilePicker", "false", SettingsResetCategory.GeneralAndLaunch),
            new("launch.audioReadiness", "true", SettingsResetCategory.GeneralAndLaunch),
            new("launch.windowBehavior", "minimize", SettingsResetCategory.GeneralAndLaunch),
            new("controller.monitor", "auto", SettingsResetCategory.GeneralAndLaunch),
            new("launch.autoHdrMode", "off", SettingsResetCategory.GeneralAndLaunch),
            new("launch.autoCloseClients.enabled", "false", SettingsResetCategory.GeneralAndLaunch),
            new("launch.autoCloseClients.delaySeconds", "15", SettingsResetCategory.GeneralAndLaunch),
            new("launch.autoCloseClients.onlyIfStarted", "true", SettingsResetCategory.GeneralAndLaunch),
            new("launch.autoCloseClients.stores", "Epic,EA,Ubisoft,BattleNet,Rockstar", SettingsResetCategory.GeneralAndLaunch),
            new(AppUpdateService.CheckOnStartupPreference, "true", SettingsResetCategory.GeneralAndLaunch),
            new("linux.wrappers.gamemode", "false", SettingsResetCategory.GeneralAndLaunch),
            new("linux.wrappers.mangohud", "false", SettingsResetCategory.GeneralAndLaunch),
            new("linux.wrappers.gamescope", "false", SettingsResetCategory.GeneralAndLaunch),
            new("linux.wrappers.dgpu", "false", SettingsResetCategory.GeneralAndLaunch),
            new("linux.proton.default", "", SettingsResetCategory.GeneralAndLaunch, DeleteOnReset: true),
            new("linux.display.profiles.v1", "[]", SettingsResetCategory.GeneralAndLaunch),

            // ==================== Library ====================
            new("library.homeStart", "home", SettingsResetCategory.Library),
            new("library.viewOnOpen", "remember", SettingsResetCategory.Library),
            new("library.rememberFilters", "false", SettingsResetCategory.Library),
            new("library.rememberSearch", "false", SettingsResetCategory.Library),
            new("library.lastFilter", "all", SettingsResetCategory.Library),
            new("library.lastCollection", LibraryStore.AllCollectionsId, SettingsResetCategory.Library),
            new("library.lastSearch", "", SettingsResetCategory.Library),
            new("library.coverSize", "medium", SettingsResetCategory.Library),
            new("library.density", "comfortable", SettingsResetCategory.Library),
            new("library.defaultSort", "alphabetical", SettingsResetCategory.Library),
            new("library.viewMode", "grid", SettingsResetCategory.Library),
            new("library.showRecent", "true", SettingsResetCategory.Library),
            new("library.showShelf", "true", SettingsResetCategory.Library),
            new("library.showStats", "true", SettingsResetCategory.Library),
            new("library.cards.showTitles", "true", SettingsResetCategory.Library),
            new("library.cards.showStores", "true", SettingsResetCategory.Library),
            new("library.cards.showPlaytime", "false", SettingsResetCategory.Library),
            new("library.cards.showInstalled", "true", SettingsResetCategory.Library),
            new("library.cards.showFavorite", "true", SettingsResetCategory.Library),
            new("library.cards.imageFit", "contain", SettingsResetCategory.Library),
            new("library.presentation.active", "actual", SettingsResetCategory.Library),
            new("library.presentation.saved", "[]", SettingsResetCategory.Library),
            new("gameDetails.showPlaytime", "true", SettingsResetCategory.Library),
            new("gameDetails.showLastPlayed", "true", SettingsResetCategory.Library),
            new("gameDetails.showAchievements", "true", SettingsResetCategory.Library),
            new("gameDetails.heroDimming", "standard", SettingsResetCategory.Library),
            new("epic.onlyInstalled", "false", SettingsResetCategory.Library),

            // ==================== Console ====================
            new("controller.startup", "false", SettingsResetCategory.Console),
            new("controller.appearance.linked", "true", SettingsResetCategory.Console),
            new("controller.appearance.surface", "charcoal", SettingsResetCategory.Console),
            new("controller.appearance.accent", "neutral", SettingsResetCategory.Console),
            new("controller.appearance.iconColor", "white", SettingsResetCategory.Console),
            new("controller.library.gridSize", "balanced", SettingsResetCategory.Console),
            new("controller.background.mode", "game", SettingsResetCategory.Console),
            new("controller.background.homeMode", "game", SettingsResetCategory.Console),
            new(ConsoleBackgroundCatalogCore.PreferenceKey, ConsoleBackgroundCatalogCore.DefaultStyle, SettingsResetCategory.Console),
            new("controller.background.intensity", "normal", SettingsResetCategory.Console),
            new("controller.background.particles", "normal", SettingsResetCategory.Console),
            new(ConsoleBackgroundCatalogCore.ShadingPreferenceKey, "normal", SettingsResetCategory.Console),
            new("controller.background.localImage", "", SettingsResetCategory.Console),
            new("controller.background.localVideo", "", SettingsResetCategory.Console),
            new("controller.background.localZoom", "1", SettingsResetCategory.Console),
            new("controller.background.localX", "0", SettingsResetCategory.Console),
            new("controller.background.localY", "0", SettingsResetCategory.Console),
            new("controller.navigation.order", DefaultConsoleNavOrder, SettingsResetCategory.Console),
            new("controller.home.pinnedGames", "[]", SettingsResetCategory.Console),
            new("controller.labels", "automatic", SettingsResetCategory.Console),
            new("controller.textScale", "100", SettingsResetCategory.Console),
            new("controller.boldText", "false", SettingsResetCategory.Console),
            new("controller.highContrast", "false", SettingsResetCategory.Console),
            new("controller.strongFocus", "false", SettingsResetCategory.Console),
            new("controller.focusCoverZoom", "true", SettingsResetCategory.Console),
            new("controller.animateBackground", "true", SettingsResetCategory.Console),
            new("controller.entryAnimation", "true", SettingsResetCategory.Console),
            new("controller.navigationRepeat", "normal", SettingsResetCategory.Console),
            new("controller.focusStyle", "frame", SettingsResetCategory.Console),
            new("controller.focusColor", "accent", SettingsResetCategory.Console),
            new("controller.focusTransition", "true", SettingsResetCategory.Console),
            new("controller.reducedMotion", "false", SettingsResetCategory.Console),

            // ==================== Audio ====================
            new("audio.desktop.enabled", "false", SettingsResetCategory.Audio),
            new("audio.ui.enabled", "true", SettingsResetCategory.Audio),
            new("audio.ambient.volume", "0.5", SettingsResetCategory.Audio),
            new("audio.ui.volume", "0.7", SettingsResetCategory.Audio),

            // ==================== Downloads ====================
            new("downloads.installRoot", "", SettingsResetCategory.Downloads, DeleteOnReset: true),
            new("downloads.language", "en", SettingsResetCategory.Downloads),
            new("downloads.queuePaused", "false", SettingsResetCategory.Downloads),
            new("downloads.speedLimitBytesPerSecond", "0", SettingsResetCategory.Downloads),
            new("downloads.maxSpeedBytesPerSecond", "0", SettingsResetCategory.Downloads),

            // ==================== Sync ====================
            new("sync.enabled", "true", SettingsResetCategory.Sync),
            new("sync.intervalHours", "4", SettingsResetCategory.Sync),
            new("sync.cadenceMinutes", "240", SettingsResetCategory.Sync),
            new("sync.paused", "false", SettingsResetCategory.Sync),
            new("sync.pauseDuringGame", "true", SettingsResetCategory.Sync),
            new("sync.meteredBehavior", "allow", SettingsResetCategory.Sync),
            new("sync.offlineMode", "false", SettingsResetCategory.Sync),

            // ==================== Offers ====================
            new("offers.currency", "AUTO", SettingsResetCategory.Offers),
            new("offers.country", "US", SettingsResetCategory.Offers),
            new("offers.stores.enabled", "steam,epic,gog,gmg,humble,xbox,playstation", SettingsResetCategory.Offers),
            new("offers.autoRefreshMinutes", "240", SettingsResetCategory.Offers),

            // ==================== News ====================
            new("news.autoRefresh", "true", SettingsResetCategory.News),
            new("news.refreshIntervalMinutes", "60", SettingsResetCategory.News),
            new("news.enabledFeeds", "all", SettingsResetCategory.News),

            // ==================== Friends ====================
            new("friends.presenceRefreshMinutes", "10", SettingsResetCategory.Friends),
            new("friends.notifyPlaying", "true", SettingsResetCategory.Friends),
            new("friends.showOffline", "true", SettingsResetCategory.Friends),

            // ==================== Overlay & Performance HUD ====================
            new("gameOverlay.enabled", "true", SettingsResetCategory.OverlayAndHud),
            new("gameOverlay.shortcut", "3:0", SettingsResetCategory.OverlayAndHud),
            new("overlay.hotkey", "Shift+Tab", SettingsResetCategory.OverlayAndHud),
            new(PerformanceHudSettings.EnabledPreferenceKey, "false", SettingsResetCategory.OverlayAndHud),
            new(PerformanceHudSettings.PositionPreferenceKey, "topRight", SettingsResetCategory.OverlayAndHud),
            new(PerformanceHudSettings.DetailPreferenceKey, "compact", SettingsResetCategory.OverlayAndHud),

            // ==================== Notifications ====================
            new(NotificationPreferences.SessionSummary, "true", SettingsResetCategory.Notifications),
            new(NotificationPreferences.Sound, "true", SettingsResetCategory.Notifications),
            new(NotificationPreferences.Reconnect, "true", SettingsResetCategory.Notifications),
            new(NotificationPreferences.PriceAlerts, "true", SettingsResetCategory.Notifications),
            new(NotificationPreferences.DownloadCompleted, "true", SettingsResetCategory.Notifications),
            new(NotificationPreferences.DownloadFailed, "true", SettingsResetCategory.Notifications),
            new("notifications.durationSeconds", "6", SettingsResetCategory.Notifications),

            // ==================== Emulation ====================
            new("emulation.autoScanRoms", "true", SettingsResetCategory.Emulation),
            new("emulation.preferFlatpak", "true", SettingsResetCategory.Emulation),
            new("achievements.retroachievements.mode", "Softcore", SettingsResetCategory.Emulation),

            // ==================== Plugins ====================
            new("plugins.autoStartHost", "true", SettingsResetCategory.Plugins),
            new("plugins.allowNetworkByDefault", "false", SettingsResetCategory.Plugins)
        };

        // ==================== Media (from MediaPolicyService) ====================
        foreach (var (key, value) in MediaPolicyService.DefaultPreferences)
            list.Add(new SettingsResetEntry(key, value, SettingsResetCategory.Media));

        return list;
    }
}
