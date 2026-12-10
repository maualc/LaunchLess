using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop.Services;

public sealed class SettingsResetService(LibraryStore store)
{
    public static IReadOnlyDictionary<string, string> DefaultPreferences { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [AppearancePaletteService.SurfaceKey] = "charcoal",
        [AppearancePaletteService.AccentKey] = "neutral",
        ["desktop.accessibility.highContrast"] = "false",
        ["desktop.accessibility.textScale"] = "100",
        ["desktop.accessibility.boldText"] = "false",
        ["desktop.accessibility.strongFocus"] = "false",
        ["startup.enabled"] = "false",
        ["startup.tray"] = "false",
        ["startup.closeToTray"] = "true",
        ["sync.enabled"] = "true",
        ["sync.intervalHours"] = "4",
        ["sync.paused"] = "false",
        ["desktop.sidebarContent"] = "all",
        ["desktop.sidebarCollapsed"] = "false",
        ["library.homeStart"] = "home",
        ["library.viewOnOpen"] = "remember",
        ["library.rememberFilters"] = "false",
        ["library.rememberSearch"] = "false",
        ["library.lastFilter"] = "all",
        ["library.lastCollection"] = LibraryStore.AllCollectionsId,
        ["library.lastSearch"] = "",
        ["library.coverSize"] = "medium",
        ["library.density"] = "comfortable",
        ["library.defaultSort"] = "alphabetical",
        ["library.viewMode"] = "grid",
        ["library.showRecent"] = "true",
        ["library.showShelf"] = "true",
        ["library.showStats"] = "true",
        ["library.cards.showTitles"] = "true",
        ["library.cards.showStores"] = "true",
        ["library.cards.showPlaytime"] = "false",
        ["library.cards.showInstalled"] = "true",
        ["library.cards.showFavorite"] = "true",
        ["library.cards.imageFit"] = "contain",
        ["library.presentation.active"] = "actual",
        ["library.presentation.saved"] = "[]",
        ["gameDetails.showPlaytime"] = "true",
        ["gameDetails.showLastPlayed"] = "true",
        ["gameDetails.showAchievements"] = "true",
        ["gameDetails.heroDimming"] = "standard",
        ["epic.onlyInstalled"] = "false",
        ["controller.startup"] = "false",
        ["controller.appearance.linked"] = "true",
        ["controller.appearance.surface"] = "charcoal",
        ["controller.appearance.accent"] = "neutral",
        ["controller.appearance.iconColor"] = "white",
        ["controller.library.gridSize"] = "balanced",
        ["controller.background.mode"] = "game",
        ["controller.background.homeMode"] = "game",
        ["controller.background"] = ConsoleAmbientBackground.DefaultStyle,
        ["controller.background.intensity"] = "normal",
        ["controller.background.particles"] = "normal",
        ["controller.background.shading"] = "normal",
        ["controller.background.localImage"] = "",
        ["controller.background.localZoom"] = "1",
        ["controller.background.localX"] = "0",
        ["controller.background.localY"] = "0",
        ["controller.navigation.order"] = "[\"Inicio\",\"Biblioteca\",\"Logros\",\"Ofertas\",\"Tiendas\",\"Descargas\",\"Capturas\",\"Navegador\",\"Perfil\",\"Ajustes\"]",
        ["controller.home.pinnedGames"] = "[]",
        ["controller.labels"] = "automatic",
        [ConsoleAccessibilitySettings.TextScaleKey] = "100",
        [ConsoleAccessibilitySettings.BoldTextKey] = "false",
        [ConsoleAccessibilitySettings.HighContrastKey] = "false",
        [ConsoleAccessibilitySettings.StrongFocusKey] = "false",
        [ConsoleAccessibilitySettings.FocusCoverZoomKey] = "true",
        [ConsoleAccessibilitySettings.AnimateBackgroundKey] = "true",
        [ConsoleAccessibilitySettings.EntryAnimationKey] = "true",
        [ConsoleAccessibilitySettings.NavigationRepeatKey] = "normal",
        [ConsoleAccessibilitySettings.FocusStyleKey] = "frame",
        [ConsoleAccessibilitySettings.FocusColorKey] = "accent",
        [ConsoleAccessibilitySettings.FocusTransitionKey] = "true",
        ["controller.reducedMotion"] = "false",
        [GameLaunchService.AudioReadinessPreference] = "true",
        [LaunchWindowBehaviorPolicy.PreferenceKey] = LaunchWindowBehaviorPolicy.DefaultPreferenceValue,
        [DisplayProfileService.ConsoleMonitorPreferenceKey] = DisplayProfileService.AutoMonitorValue,
        [DisplayProfileService.AutoHdrPreferenceKey] = DisplayProfileService.DefaultAutoHdrValue,
        [PerformanceHudSettings.EnabledPreferenceKey] = "false",
        [PerformanceHudSettings.PositionPreferenceKey] = "topRight",
        [PerformanceHudSettings.DetailPreferenceKey] = "compact",
        [ExternalClientAutoCloseSettings.EnabledPreference] = "false",
        [ExternalClientAutoCloseSettings.DelaySecondsPreference] = "15",
        [ExternalClientAutoCloseSettings.OnlyIfStartedPreference] = "true",
        [ExternalClientAutoCloseSettings.StoresPreference] = ExternalClientAutoCloseSettings.DefaultStoresCsv,
        [AppUpdateService.CheckOnStartupPreference] = "true",
        [GameOverlayShortcut.EnabledPreference] = "true",
        [GameOverlayShortcut.ShortcutPreference] = GameOverlayShortcut.Default.PreferenceValue,
        ["notifications.sessionSummary"] = "true",
        ["notifications.sound"] = "true",
        ["notifications.reconnect"] = "true",
        ["notifications.priceAlerts"] = "true",
        ["notifications.downloadCompleted"] = "true",
        ["notifications.downloadFailed"] = "true",
        ["downloads.installRoot"] = Downloads.DownloadQueueManager.DefaultInstallRoot,
        ["downloads.language"] = Models.DownloadContentLanguage.DefaultCode,
        ["downloads.queuePaused"] = "false",
        ["downloads.speedLimitBytesPerSecond"] = "0"
    };

    public Task ResetAsync(CancellationToken cancellationToken = default)
    {
        var defaults = new Dictionary<string, string>(DefaultPreferences, StringComparer.Ordinal)
        {
            [MediaStorageSettings.RootPreference] = MediaStorageSettings.DefaultRoot(store)
        };
        foreach (var (key, value) in MediaPolicyService.DefaultPreferences) defaults[key] = value;
        return store.SetPreferencesAsync(defaults, cancellationToken);
    }
}
