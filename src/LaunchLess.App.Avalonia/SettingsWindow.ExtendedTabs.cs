using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using LaunchLess.App.Avalonia.Overlay;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.App.Avalonia;

public sealed partial class SettingsWindow
{
    private static readonly (string Key, string Label)[] OfferStoreDefinitions =
    [
        ("steam", "Steam"),
        ("epic", "Epic Games Store"),
        ("gog", "GOG"),
        ("gmg", "Green Man Gaming"),
        ("humble", "Humble Store"),
        ("xbox", "Xbox Store"),
        ("playstation", "PlayStation Store")
    ];

    private static readonly string[] OfferCurrencyCodes = ["AUTO", "USD", "EUR", "GBP", "CAD", "AUD", "BRL", "MXN"];
    private static readonly string[] OfferCountryCodes = ["US", "ES", "GB", "DE", "FR", "CA", "AU", "BR", "MX"];

    private static readonly (string Value, string Label)[] MeteredBehaviors =
    [
        ("allow", "Allow background sync on all connections"),
        ("wifi_only", "Defer background sync on metered connections"),
        ("manual", "Manual sync only (never auto-sync)")
    ];

    private static readonly (MediaNetworkMode Mode, string Label)[] MediaNetworkModeChoices =
    [
        (MediaNetworkMode.OnSelection, "On selection (automatic)"),
        (MediaNetworkMode.Manual, "Manual request only"),
        (MediaNetworkMode.Off, "Off (local cache only)")
    ];

    private static readonly (PerformanceHudPosition Position, string Label)[] HudPositionChoices =
    [
        (PerformanceHudPosition.TopLeft, "Top-Left"),
        (PerformanceHudPosition.TopRight, "Top-Right"),
        (PerformanceHudPosition.BottomLeft, "Bottom-Left"),
        (PerformanceHudPosition.BottomRight, "Bottom-Right")
    ];

    private static readonly (PerformanceHudDetail Detail, string Label)[] HudDetailChoices =
    [
        (PerformanceHudDetail.Compact, "Compact (FPS & frame time)"),
        (PerformanceHudDetail.Full, "Full (FPS, CPU, GPU, RAM & temps)")
    ];

    private static readonly (SettingsResetCategory Category, string Label)[] ResetCategoryChoices =
    [
        (SettingsResetCategory.Appearance, "Appearance & Accessibility"),
        (SettingsResetCategory.GeneralAndLaunch, "General, Startup & Linux Wrappers"),
        (SettingsResetCategory.Library, "Library View & Cards"),
        (SettingsResetCategory.Console, "Console / Big Picture"),
        (SettingsResetCategory.Audio, "Audio"),
        (SettingsResetCategory.Downloads, "Downloads"),
        (SettingsResetCategory.Sync, "Auto-Sync & Connectivity"),
        (SettingsResetCategory.Offers, "Offers & Price Watch"),
        (SettingsResetCategory.Media, "Media Policy & Cache Path"),
        (SettingsResetCategory.News, "News Feeds"),
        (SettingsResetCategory.Friends, "Friends Presence"),
        (SettingsResetCategory.OverlayAndHud, "Overlay Hotkey & Performance HUD"),
        (SettingsResetCategory.Notifications, "Notifications"),
        (SettingsResetCategory.Emulation, "Emulation"),
        (SettingsResetCategory.Plugins, "Plugins")
    ];

    // Extended Tabs
    private TabItem _syncTab = null!;
    private TabItem _offersTab = null!;
    private TabItem _mediaTab = null!;
    private TabItem _socialOverlayTab = null!;
    private TabItem _pluginsStorageTab = null!;

    // Auto-Sync & Connectivity controls
    private CheckBox _syncEnabledBox = null!;
    private CheckBox _syncPausedBox = null!;
    private CheckBox _syncPauseDuringGameBox = null!;
    private CheckBox _syncOfflineModeBox = null!;
    private TextBox _syncCadenceMinutesBox = null!;
    private ComboBox _syncMeteredBox = null!;

    // Offers & Price Watch controls
    private ComboBox _offerCurrencyBox = null!;
    private ComboBox _offerCountryBox = null!;
    private TextBox _offerRefreshMinutesBox = null!;
    private CheckBox _offerPriceAlertsBox = null!;
    private readonly Dictionary<string, CheckBox> _offerStoreBoxes = new(StringComparer.OrdinalIgnoreCase);

    // Media Policy & Cache Inventory controls
    private ComboBox _mediaImagesModeBox = null!;
    private CheckBox _mediaImagesStreamBox = null!;
    private CheckBox _mediaImagesDownloadBox = null!;
    private ComboBox _mediaTrailersModeBox = null!;
    private CheckBox _mediaTrailersStreamBox = null!;
    private CheckBox _mediaTrailersDownloadBox = null!;
    private ComboBox _mediaMusicModeBox = null!;
    private CheckBox _mediaMusicStreamBox = null!;
    private CheckBox _mediaMusicDownloadBox = null!;
    private CheckBox _mediaPauseHeavyBox = null!;
    private TextBlock _mediaCacheUsageText = null!;
    private TextBox _mediaRootPathBox = null!;

    // Friends, Overlay & Notifications controls
    private TextBox _friendsRefreshMinutesBox = null!;
    private CheckBox _friendsNotifyPlayingBox = null!;
    private CheckBox _overlayEnabledBox = null!;
    private OverlayHotkeyPicker _overlayHotkeyPicker = null!;
    private CheckBox _hudEnabledBox = null!;
    private ComboBox _hudPositionBox = null!;
    private ComboBox _hudDetailBox = null!;
    private CheckBox _notifSoundBox = null!;
    private CheckBox _notifSessionSummaryBox = null!;
    private CheckBox _notifReconnectBox = null!;
    private CheckBox _notifDownloadCompleteBox = null!;
    private CheckBox _notifDownloadFailedBox = null!;
    private TextBox _notifDurationBox = null!;

    // Plugins & Multi-Disk Storage Inventory controls
    private TextBlock _pluginsHostSummaryText = null!;
    private CheckBox _pluginsAutoStartBox = null!;
    private CheckBox _pluginsAllowNetworkBox = null!;
    private ListBox _pluginsSummaryList = null!;
    private ListBox _multiDiskInventoryList = null!;

    // Complete Reset & Portable Export controls
    private ComboBox _resetCategoryBox = null!;
    private CheckBox _portableIncludeMediaBox = null!;
    private CheckBox _portableIncludePluginsBox = null!;
    private CheckBox _portableIncludeSavesBox = null!;
    private Button _exportPortableFolderBtn = null!;
    private Button _exportPortableZipBtn = null!;

    private Control BuildSettingsResetSection()
    {
        _resetCategoryBox = new ComboBox
        {
            ItemsSource = ResetCategoryChoices.Select(c => c.Label).ToArray(),
            SelectedIndex = 0,
            MinWidth = 260
        };

        var resetCategoryBtn = LocButton("UiSettingsResetCategory", "Reset selected category");
        resetCategoryBtn.Click += async (_, _) => await ResetSelectedCategoryAsync();

        var resetAllBtn = new Button
        {
            Content = Loc.F("UiSettingsResetAll", "Complete settings reset ({0} preferences)", CoreSettingsResetService.Catalog.Count)
        };
        _localizationUpdaters.Add(() =>
            resetAllBtn.Content = Loc.F("UiSettingsResetAll", "Complete settings reset ({0} preferences)", CoreSettingsResetService.Catalog.Count));
        resetAllBtn.Click += async (_, _) => await ResetAllPreferencesAsync();

        return new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                LocHeading("UiSettingsResetHeading", "Settings Reset (games, saves & credentials are never deleted)"),
                new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _resetCategoryBox, resetCategoryBtn, resetAllBtn } }
            }
        };
    }

    private Control BuildPortableExportSection()
    {
        _portableIncludeMediaBox = LocCheck("UiSettingsPortableIncludeMedia", "Include media cache (covers, artwork & thumbnails)", isChecked: true);
        _portableIncludePluginsBox = LocCheck("UiSettingsPortableIncludePlugins", "Include plugin manifests (excludes plugin secrets)", isChecked: true);
        _portableIncludeSavesBox = LocCheck("UiSettingsPortableIncludeSaves", "Include game save backups", isChecked: false);

        _exportPortableFolderBtn = LocButton("UiSettingsExportPortableFolder", "Export Portable Copy (Folder)…", accent: true);
        _exportPortableFolderBtn.Click += async (_, _) => await ExportPortableFolderAsync();

        _exportPortableZipBtn = LocButton("UiSettingsExportPortableZip", "Export Portable Archive (.zip)…", accent: true);
        _exportPortableZipBtn.Click += async (_, _) => await ExportPortableZipAsync();

        return new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                LocHeading("UiSettingsPortableExportHeading", "Portable Library Export (sanitized SQLite snapshot + preferences)"),
                LocText("UiSettingsPortableExportDesc",
                    "Creates a clean, self-contained portable copy or .zip archive with a live SQLite backup, stripping machine-bound tokens and transient lock/cache files.",
                    wrap: true,
                    opacity: 0.82),
                _portableIncludeMediaBox,
                _portableIncludePluginsBox,
                _portableIncludeSavesBox,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _exportPortableFolderBtn, _exportPortableZipBtn } }
            }
        };
    }

    private void InitializeExtendedTabs()
    {
        BuildSyncTab();
        BuildOffersTab();
        BuildMediaTab();
        BuildSocialOverlayTab();
        BuildPluginsStorageTab();
    }

    // ==================== 7. Auto-Sync & Connectivity ====================

    private void BuildSyncTab()
    {
        _syncEnabledBox = LocCheck("UiSettingsSyncEnabled", "Enable automatic background synchronization");
        _syncPausedBox = LocCheck("UiSettingsSyncPaused", "Pause all automatic sync temporarily");
        _syncPauseDuringGameBox = LocCheck("UiSettingsSyncPauseDuringGame", "Pause automatic sync while a game is running");
        _syncOfflineModeBox = LocCheck("UiSettingsSyncOfflineMode", "Prefer offline mode (skip background network probes)");
        _syncCadenceMinutesBox = new TextBox { Width = 140, PlaceholderText = "240" };
        _syncMeteredBox = new ComboBox
        {
            ItemsSource = MeteredBehaviors.Select(m => m.Label).ToArray(),
            MinWidth = 320
        };

        var saveSyncBtn = LocButton("UiSettingsSaveSync", "Save sync settings", accent: true);
        saveSyncBtn.Click += async (_, _) => await SaveSyncSettingsAsync();

        _syncTab = LocTab("UiSettingsTabSync", "Auto-Sync", new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    LocHeading("UiSettingsSyncHeading", "Background synchronization"),
                    _syncEnabledBox,
                    _syncPausedBox,
                    _syncPauseDuringGameBox,
                    LocHeading("UiSettingsSyncCadenceHeading", "Sync cadence (minutes, 15–1440)", new Thickness(0, 6, 0, 0)),
                    _syncCadenceMinutesBox,
                    LocHeading("UiSettingsSyncMeteredHeading", "Metered & offline connectivity behavior", new Thickness(0, 6, 0, 0)),
                    _syncMeteredBox,
                    _syncOfflineModeBox,
                    saveSyncBtn
                }
            }
        });
    }

    // ==================== 8. Offers & Price Watch ====================

    private void BuildOffersTab()
    {
        _offerCurrencyBox = new ComboBox { ItemsSource = OfferCurrencyCodes, MinWidth = 140 };
        _offerCountryBox = new ComboBox { ItemsSource = OfferCountryCodes, MinWidth = 140 };
        _offerRefreshMinutesBox = new TextBox { Width = 140, PlaceholderText = "240" };
        _offerPriceAlertsBox = LocCheck("UiSettingsOffersPriceAlerts", "Enable target-price drop alert notifications");

        var storesWrap = new WrapPanel { ItemSpacing = 14, LineSpacing = 6 };
        _offerStoreBoxes.Clear();
        foreach (var (key, label) in OfferStoreDefinitions)
        {
            var cb = new CheckBox { Content = label, IsChecked = true };
            _offerStoreBoxes[key] = cb;
            storesWrap.Children.Add(cb);
        }

        var saveOffersBtn = LocButton("UiSettingsSaveOffers", "Save offers & price watch settings", accent: true);
        saveOffersBtn.Click += async (_, _) => await SaveOffersSettingsAsync();

        _offersTab = LocTab("UiSettingsTabOffers", "Offers & Prices", new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    LocHeading("UiSettingsOffersRegionHeading", "Currency & Storefront Region"),
                    new WrapPanel
                    {
                        ItemSpacing = 12,
                        LineSpacing = 8,
                        Children =
                        {
                            new StackPanel { Spacing = 4, Children = { LocText("UiSettingsOffersCurrency", "Default currency"), _offerCurrencyBox } },
                            new StackPanel { Spacing = 4, Children = { LocText("UiSettingsOffersCountry", "Default country"), _offerCountryBox } }
                        }
                    },
                    LocHeading("UiSettingsOffersStoresHeading", "Enabled offer stores", new Thickness(0, 6, 0, 0)),
                    storesWrap,
                    LocHeading("UiSettingsOffersRefreshHeading", "Auto-refresh interval (minutes, 30–1440)", new Thickness(0, 6, 0, 0)),
                    _offerRefreshMinutesBox,
                    _offerPriceAlertsBox,
                    saveOffersBtn
                }
            }
        });
    }

    // ==================== 9. Media Policy & Cache Inventory ====================

    private void BuildMediaTab()
    {
        var modeLabels = MediaNetworkModeChoices.Select(c => c.Label).ToArray();
        _mediaImagesModeBox = new ComboBox { ItemsSource = modeLabels, MinWidth = 220 };
        _mediaImagesStreamBox = LocCheck("UiSettingsMediaImagesStream", "Stream remote covers & screenshots");
        _mediaImagesDownloadBox = LocCheck("UiSettingsMediaImagesDownload", "Persist covers & screenshots locally");

        _mediaTrailersModeBox = new ComboBox { ItemsSource = modeLabels, MinWidth = 220 };
        _mediaTrailersStreamBox = LocCheck("UiSettingsMediaTrailersStream", "Stream remote trailers");
        _mediaTrailersDownloadBox = LocCheck("UiSettingsMediaTrailersDownload", "Cache trailers persistently");

        _mediaMusicModeBox = new ComboBox { ItemsSource = modeLabels, MinWidth = 220 };
        _mediaMusicStreamBox = LocCheck("UiSettingsMediaMusicStream", "Stream remote music previews");
        _mediaMusicDownloadBox = LocCheck("UiSettingsMediaMusicDownload", "Cache music persistently");

        _mediaPauseHeavyBox = LocCheck("UiSettingsMediaPauseHeavy", "Pause heavy media downloads while a game is running");

        var saveMediaBtn = LocButton("UiSettingsSaveMedia", "Save media policy", accent: true);
        saveMediaBtn.Click += async (_, _) => await SaveMediaPolicyAsync();

        _mediaCacheUsageText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.88 };
        _mediaRootPathBox = new TextBox { PlaceholderText = "Custom media cache root folder" };
        var browseMediaRootBtn = LocButton("UiBrowse", "Browse…");
        browseMediaRootBtn.Click += async (_, _) => await BrowseMediaRootAsync();
        var applyMediaRootBtn = LocButton("UiSettingsMediaApplyRoot", "Relocate media cache path");
        applyMediaRootBtn.Click += async (_, _) => await SaveMediaRootPathAsync();
        var resetMediaRootBtn = LocButton("UiSettingsMediaDefaultRoot", "Use default path");
        resetMediaRootBtn.Click += async (_, _) => await ResetMediaRootPathAsync();
        var refreshMediaUsageBtn = LocButton("UiSettingsMediaRecalc", "Recalculate cache size");
        refreshMediaUsageBtn.Click += async (_, _) => await RefreshMediaCacheUsageAsync();
        var clearMediaCacheBtn = LocButton("UiSettingsMediaClear", "Clear Media Cache");
        clearMediaCacheBtn.Click += async (_, _) => await ClearProfileMediaCacheAsync();

        var rootRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        rootRow.Children.Add(_mediaRootPathBox);
        Grid.SetColumn(browseMediaRootBtn, 1);
        rootRow.Children.Add(browseMediaRootBtn);

        _mediaTab = LocTab("UiSettingsTabMedia", "Media & Cache", new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    LocHeading("UiSettingsMediaImagesHeading", "Covers & Screenshots policy"),
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 6, Children = { _mediaImagesModeBox, _mediaImagesStreamBox, _mediaImagesDownloadBox } },
                    LocHeading("UiSettingsMediaTrailersHeading", "Trailers policy", new Thickness(0, 4, 0, 0)),
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 6, Children = { _mediaTrailersModeBox, _mediaTrailersStreamBox, _mediaTrailersDownloadBox } },
                    LocHeading("UiSettingsMediaMusicHeading", "Music policy", new Thickness(0, 4, 0, 0)),
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 6, Children = { _mediaMusicModeBox, _mediaMusicStreamBox, _mediaMusicDownloadBox } },
                    _mediaPauseHeavyBox,
                    saveMediaBtn,
                    LocHeading("UiSettingsMediaInventoryHeading", "Profile Media Cache Inventory", new Thickness(0, 8, 0, 0)),
                    _mediaCacheUsageText,
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { refreshMediaUsageBtn, clearMediaCacheBtn } },
                    LocHeading("UiSettingsMediaRelocateHeading", "Relocate Media Cache Folder", new Thickness(0, 6, 0, 0)),
                    rootRow,
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { applyMediaRootBtn, resetMediaRootBtn } }
                }
            }
        });
    }

    // ==================== 10. Friends, Overlay & Notifications ====================

    private void BuildSocialOverlayTab()
    {
        _friendsRefreshMinutesBox = new TextBox { Width = 140, PlaceholderText = "10" };
        _friendsNotifyPlayingBox = LocCheck("UiSettingsFriendsNotifyPlaying", "Show toast notification when a friend starts playing");

        _overlayEnabledBox = LocCheck("UiSettingsOverlayEnabled", "Enable in-game overlay");
        _overlayHotkeyPicker = new OverlayHotkeyPicker(_store, compact: false);
        _overlayHotkeyPicker.HotkeyChanged += _ => SettingsChanged?.Invoke();
        _overlayHotkeyPicker.StatusChanged += msg => { if (!_closed) _status.Text = msg; };

        _hudEnabledBox = LocCheck("UiSettingsHudEnabled", "Enable Performance HUD by default");
        _hudPositionBox = new ComboBox { ItemsSource = GetLocalizedHudPositionLabels(), MinWidth = 180 };
        _hudDetailBox = new ComboBox { ItemsSource = GetLocalizedHudDetailLabels(), MinWidth = 240 };

        _notifSoundBox = LocCheck("UiSettingsNotifSound", "Play notification sounds");
        _notifSessionSummaryBox = LocCheck("UiSettingsNotifSessionSummary", "Show play-session summary card when a game closes");
        _notifReconnectBox = LocCheck("UiSettingsNotifReconnect", "Notify when a store account needs reconnection");
        _notifDownloadCompleteBox = LocCheck("UiSettingsNotifDownloadComplete", "Notify when downloads complete");
        _notifDownloadFailedBox = LocCheck("UiSettingsNotifDownloadFailed", "Notify when downloads fail");
        _notifDurationBox = new TextBox { Width = 120, PlaceholderText = "6" };

        var saveSocialBtn = LocButton("UiSettingsSaveSocial", "Save friends, overlay & notification settings", accent: true);
        saveSocialBtn.Click += async (_, _) => await SaveSocialOverlaySettingsAsync();

        _socialOverlayTab = LocTab("UiSettingsTabSocialOverlay", "Friends, Overlay & HUD", new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    LocHeading("UiSettingsFriendsHeading", "Friends Presence"),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { LocText("UiSettingsFriendsRefresh", "Refresh interval (minutes):", verticalAlignment: VerticalAlignment.Center), _friendsRefreshMinutesBox } },
                    _friendsNotifyPlayingBox,
                    LocHeading("UiSettingsOverlayHotkeyHeading", "In-Game Overlay & Hotkey", new Thickness(0, 6, 0, 0)),
                    _overlayEnabledBox,
                    _overlayHotkeyPicker,
                    LocHeading("UiSettingsHudDefaultsHeading", "Performance HUD Defaults", new Thickness(0, 6, 0, 0)),
                    _hudEnabledBox,
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 8, Children = { _hudPositionBox, _hudDetailBox } },
                    LocHeading("UiSettingsNotifHeading", "Notifications", new Thickness(0, 6, 0, 0)),
                    _notifSoundBox,
                    _notifSessionSummaryBox,
                    _notifReconnectBox,
                    _notifDownloadCompleteBox,
                    _notifDownloadFailedBox,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { LocText("UiSettingsNotifDuration", "Toast duration (seconds, 2–20):", verticalAlignment: VerticalAlignment.Center), _notifDurationBox } },
                    saveSocialBtn
                }
            }
        });
    }

    // ==================== 11. Plugins & Multi-Disk Storage Inventory ====================

    private void BuildPluginsStorageTab()
    {
        _pluginsHostSummaryText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.88 };
        _pluginsAutoStartBox = LocCheck("UiSettingsPluginsAutoStart", "Start out-of-process PluginHost automatically when enabled plugins exist");
        _pluginsAllowNetworkBox = LocCheck("UiSettingsPluginsAllowNetwork", "Allow granted network permissions for verified plugins");
        _pluginsSummaryList = new ListBox { MaxHeight = 140 };
        _pluginsSummaryList[!ListBox.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();

        var savePluginsBtn = LocButton("UiSettingsSavePlugins", "Save plugin host settings", accent: true);
        savePluginsBtn.Click += async (_, _) => await SavePluginSettingsAsync();

        _multiDiskInventoryList = new ListBox { MaxHeight = 200 };
        _multiDiskInventoryList[!ListBox.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        var refreshStorageBtn = LocButton("UiSettingsRefreshPluginsStorage", "Refresh plugins & multi-disk inventory");
        refreshStorageBtn.Click += async (_, _) => await RefreshPluginsAndStorageAsync();

        _pluginsStorageTab = LocTab("UiSettingsTabPluginsStorage", "Plugins & Storage", new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    LocHeading("UiSettingsPluginsHeading", "Installed Plugins & Host Status"),
                    _pluginsHostSummaryText,
                    _pluginsAutoStartBox,
                    _pluginsAllowNetworkBox,
                    savePluginsBtn,
                    _pluginsSummaryList,
                    LocHeading("UiSettingsMultiDiskHeading", "Multi-Disk Storage Inventory (Drives & Installed Games)", new Thickness(0, 8, 0, 0)),
                    _multiDiskInventoryList,
                    refreshStorageBtn
                }
            }
        });
    }

    // ==================== State Loading & Localization ====================

    private static string[] GetLocalizedHudPositionLabels() =>
    [
        Loc.T("UiHudPositionTopLeft", "Top-Left"),
        Loc.T("UiHudPositionTopRight", "Top-Right"),
        Loc.T("UiHudPositionBottomLeft", "Bottom-Left"),
        Loc.T("UiHudPositionBottomRight", "Bottom-Right")
    ];

    private static string[] GetLocalizedHudDetailLabels() =>
    [
        Loc.T("UiHudDetailCompactDesc", "Compact (FPS & frame time)"),
        Loc.T("UiHudDetailFullDesc", "Full (FPS, CPU, GPU, RAM & temps)")
    ];

    private void ApplyExtendedTabsLocalization()
    {
        if (_hudPositionBox is not null)
        {
            var posIdx = _hudPositionBox.SelectedIndex;
            _hudPositionBox.ItemsSource = GetLocalizedHudPositionLabels();
            if (posIdx >= 0) _hudPositionBox.SelectedIndex = Math.Clamp(posIdx, 0, HudPositionChoices.Length - 1);
        }
        if (_hudDetailBox is not null)
        {
            var detIdx = _hudDetailBox.SelectedIndex;
            _hudDetailBox.ItemsSource = GetLocalizedHudDetailLabels();
            if (detIdx >= 0) _hudDetailBox.SelectedIndex = Math.Clamp(detIdx, 0, HudDetailChoices.Length - 1);
        }
    }

    private async Task LoadExtendedTabsStateAsync()
    {
        var ct = _closing.Token;

        // 1. Sync
        _syncEnabledBox.IsChecked = !string.Equals(await _store.GetPreferenceAsync("sync.enabled", ct), "false", StringComparison.OrdinalIgnoreCase);
        _syncPausedBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("sync.paused", ct), "true", StringComparison.OrdinalIgnoreCase);
        _syncPauseDuringGameBox.IsChecked = !string.Equals(await _store.GetPreferenceAsync("sync.pauseDuringGame", ct), "false", StringComparison.OrdinalIgnoreCase);
        _syncOfflineModeBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("sync.offlineMode", ct), "true", StringComparison.OrdinalIgnoreCase);

        var cadenceRaw = await _store.GetPreferenceAsync("sync.cadenceMinutes", ct);
        if (!int.TryParse(cadenceRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cadenceMins) || cadenceMins < 15)
        {
            var hoursRaw = await _store.GetPreferenceAsync("sync.intervalHours", ct);
            cadenceMins = int.TryParse(hoursRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hrs) && hrs > 0
                ? hrs * 60
                : 240;
        }
        _syncCadenceMinutesBox.Text = Math.Clamp(cadenceMins, 15, 1440).ToString(CultureInfo.InvariantCulture);

        var meteredVal = await _store.GetPreferenceAsync("sync.meteredBehavior", ct) ?? "allow";
        var meteredIdx = Array.FindIndex(MeteredBehaviors, m => m.Value.Equals(meteredVal, StringComparison.OrdinalIgnoreCase));
        _syncMeteredBox.SelectedIndex = meteredIdx >= 0 ? meteredIdx : 0;

        // 2. Offers
        var currency = await _store.GetPreferenceAsync("offers.currency", ct) ?? "AUTO";
        var currIdx = Array.FindIndex(OfferCurrencyCodes, c => c.Equals(currency, StringComparison.OrdinalIgnoreCase));
        _offerCurrencyBox.SelectedIndex = currIdx >= 0 ? currIdx : 0;

        var country = await _store.GetPreferenceAsync("offers.country", ct) ?? "US";
        var countryIdx = Array.FindIndex(OfferCountryCodes, c => c.Equals(country, StringComparison.OrdinalIgnoreCase));
        _offerCountryBox.SelectedIndex = countryIdx >= 0 ? countryIdx : 0;

        var enabledStoresRaw = await _store.GetPreferenceAsync("offers.stores.enabled", ct);
        var enabledStores = string.IsNullOrWhiteSpace(enabledStoresRaw)
            ? new HashSet<string>(OfferStoreDefinitions.Select(d => d.Key), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(enabledStoresRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, cb) in _offerStoreBoxes)
            cb.IsChecked = enabledStores.Contains(key);

        var offerRefreshRaw = await _store.GetPreferenceAsync("offers.autoRefreshMinutes", ct);
        var offerRefreshMins = int.TryParse(offerRefreshRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var orm) ? Math.Clamp(orm, 30, 1440) : 240;
        _offerRefreshMinutesBox.Text = offerRefreshMins.ToString(CultureInfo.InvariantCulture);
        _offerPriceAlertsBox.IsChecked = NotificationPreferences.IsOn(await _store.GetPreferenceAsync(NotificationPreferences.PriceAlerts, ct));

        // 3. Media Policy & Cache
        var mediaPolicy = await new MediaPolicyService(_store).LoadAsync(ct);
        ApplyMediaPolicyToControls(mediaPolicy);
        var activeMediaRoot = await _store.GetPreferenceAsync(MediaStorageLocation.RootPreference, ct);
        _mediaRootPathBox.Text = string.IsNullOrWhiteSpace(activeMediaRoot)
            ? MediaStorageLocation.DefaultRoot(_store.DatabasePath)
            : activeMediaRoot;
        await RefreshMediaCacheUsageAsync();

        // 4. Friends, Overlay & Notifications
        var friendsMinsRaw = await _store.GetPreferenceAsync("friends.presenceRefreshMinutes", ct);
        var friendsMins = int.TryParse(friendsMinsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fm) ? Math.Clamp(fm, 1, 120) : 10;
        _friendsRefreshMinutesBox.Text = friendsMins.ToString(CultureInfo.InvariantCulture);
        _friendsNotifyPlayingBox.IsChecked = !string.Equals(await _store.GetPreferenceAsync("friends.notifyPlaying", ct), "false", StringComparison.OrdinalIgnoreCase);

        _overlayEnabledBox.IsChecked = !string.Equals(await _store.GetPreferenceAsync("gameOverlay.enabled", ct), "false", StringComparison.OrdinalIgnoreCase);
        await _overlayHotkeyPicker.LoadAsync(ct);

        var allPrefs = await _store.GetAllPreferencesAsync(ct);
        var hud = PerformanceHudSettings.FromPreferences(allPrefs);
        _hudEnabledBox.IsChecked = hud.Enabled;
        _hudPositionBox.SelectedIndex = Math.Max(0, Array.FindIndex(HudPositionChoices, p => p.Position == hud.Position));
        _hudDetailBox.SelectedIndex = Math.Max(0, Array.FindIndex(HudDetailChoices, d => d.Detail == hud.Detail));

        _notifSoundBox.IsChecked = NotificationPreferences.IsOn(allPrefs.GetValueOrDefault(NotificationPreferences.Sound));
        _notifSessionSummaryBox.IsChecked = NotificationPreferences.IsOn(allPrefs.GetValueOrDefault(NotificationPreferences.SessionSummary));
        _notifReconnectBox.IsChecked = NotificationPreferences.IsOn(allPrefs.GetValueOrDefault(NotificationPreferences.Reconnect));
        _notifDownloadCompleteBox.IsChecked = NotificationPreferences.IsOn(allPrefs.GetValueOrDefault(NotificationPreferences.DownloadCompleted));
        _notifDownloadFailedBox.IsChecked = NotificationPreferences.IsOn(allPrefs.GetValueOrDefault(NotificationPreferences.DownloadFailed));
        var notifSecs = int.TryParse(allPrefs.GetValueOrDefault("notifications.durationSeconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ns) ? Math.Clamp(ns, 2, 20) : 6;
        _notifDurationBox.Text = notifSecs.ToString(CultureInfo.InvariantCulture);

        // 5. Plugins & Multi-Disk Storage
        _pluginsAutoStartBox.IsChecked = !string.Equals(allPrefs.GetValueOrDefault("plugins.autoStartHost"), "false", StringComparison.OrdinalIgnoreCase);
        _pluginsAllowNetworkBox.IsChecked = string.Equals(allPrefs.GetValueOrDefault("plugins.allowNetworkByDefault"), "true", StringComparison.OrdinalIgnoreCase);
        await RefreshPluginsAndStorageAsync();
    }

    // ==================== Save Handlers ====================

    private async Task SaveSyncSettingsAsync()
    {
        if (!int.TryParse(_syncCadenceMinutesBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mins) || mins < 15 || mins > 1440)
        {
            _status.Text = "Enter a valid sync cadence between 15 and 1440 minutes.";
            return;
        }
        var meteredIdx = Math.Clamp(_syncMeteredBox.SelectedIndex, 0, MeteredBehaviors.Length - 1);
        var intervalHours = Math.Max(1, (int)Math.Round(mins / 60.0));
        await _store.SetPreferencesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sync.enabled"] = _syncEnabledBox.IsChecked == true ? "true" : "false",
            ["sync.paused"] = _syncPausedBox.IsChecked == true ? "true" : "false",
            ["sync.pauseDuringGame"] = _syncPauseDuringGameBox.IsChecked == true ? "true" : "false",
            ["sync.offlineMode"] = _syncOfflineModeBox.IsChecked == true ? "true" : "false",
            ["sync.cadenceMinutes"] = mins.ToString(CultureInfo.InvariantCulture),
            ["sync.intervalHours"] = intervalHours.ToString(CultureInfo.InvariantCulture),
            ["sync.meteredBehavior"] = MeteredBehaviors[meteredIdx].Value
        }, _closing.Token);
        _status.Text = "Auto-sync and connectivity settings saved.";
        SettingsChanged?.Invoke();
    }

    private async Task SaveOffersSettingsAsync()
    {
        if (!int.TryParse(_offerRefreshMinutesBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mins) || mins < 30 || mins > 1440)
        {
            _status.Text = "Enter a valid offers refresh interval between 30 and 1440 minutes.";
            return;
        }
        var currency = OfferCurrencyCodes[Math.Clamp(_offerCurrencyBox.SelectedIndex, 0, OfferCurrencyCodes.Length - 1)];
        var country = OfferCountryCodes[Math.Clamp(_offerCountryBox.SelectedIndex, 0, OfferCountryCodes.Length - 1)];
        var enabledStores = string.Join(',', _offerStoreBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key));

        await _store.SetPreferencesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["offers.currency"] = currency,
            ["offers.country"] = country,
            ["offers.stores.enabled"] = enabledStores,
            ["offers.autoRefreshMinutes"] = mins.ToString(CultureInfo.InvariantCulture),
            [NotificationPreferences.PriceAlerts] = _offerPriceAlertsBox.IsChecked == true ? "true" : "false"
        }, _closing.Token);
        _status.Text = "Offers & price watch settings saved.";
        SettingsChanged?.Invoke();
    }

    private void ApplyMediaPolicyToControls(MediaSettingsSnapshot snapshot)
    {
        static int IndexOfMode(MediaNetworkMode mode) =>
            Math.Max(0, Array.FindIndex(MediaNetworkModeChoices, c => c.Mode == mode));

        _mediaImagesModeBox.SelectedIndex = IndexOfMode(snapshot.Images.NetworkMode);
        _mediaImagesStreamBox.IsChecked = snapshot.Images.AllowStreaming;
        _mediaImagesDownloadBox.IsChecked = snapshot.Images.AllowPersistentDownloads;

        _mediaTrailersModeBox.SelectedIndex = IndexOfMode(snapshot.Trailers.NetworkMode);
        _mediaTrailersStreamBox.IsChecked = snapshot.Trailers.AllowStreaming;
        _mediaTrailersDownloadBox.IsChecked = snapshot.Trailers.AllowPersistentDownloads;

        _mediaMusicModeBox.SelectedIndex = IndexOfMode(snapshot.Music.NetworkMode);
        _mediaMusicStreamBox.IsChecked = snapshot.Music.AllowStreaming;
        _mediaMusicDownloadBox.IsChecked = snapshot.Music.AllowPersistentDownloads;

        _mediaPauseHeavyBox.IsChecked = snapshot.PauseHeavyWorkWhileGameRuns;
    }

    private async Task SaveMediaPolicyAsync()
    {
        static MediaNetworkMode ModeAt(int index) =>
            MediaNetworkModeChoices[Math.Clamp(index, 0, MediaNetworkModeChoices.Length - 1)].Mode;

        var service = new MediaPolicyService(_store);
        await service.SetCategoryAsync(MediaContentCategory.Images,
            new MediaContentPolicy(ModeAt(_mediaImagesModeBox.SelectedIndex), _mediaImagesStreamBox.IsChecked == true, _mediaImagesDownloadBox.IsChecked == true),
            cancellationToken: _closing.Token);
        await service.SetCategoryAsync(MediaContentCategory.Trailers,
            new MediaContentPolicy(ModeAt(_mediaTrailersModeBox.SelectedIndex), _mediaTrailersStreamBox.IsChecked == true, _mediaTrailersDownloadBox.IsChecked == true),
            cancellationToken: _closing.Token);
        await service.SetCategoryAsync(MediaContentCategory.Music,
            new MediaContentPolicy(ModeAt(_mediaMusicModeBox.SelectedIndex), _mediaMusicStreamBox.IsChecked == true, _mediaMusicDownloadBox.IsChecked == true),
            cancellationToken: _closing.Token);
        await service.SetPauseHeavyWorkAsync(_mediaPauseHeavyBox.IsChecked == true, cancellationToken: _closing.Token);

        _status.Text = "Media policy saved.";
        SettingsChanged?.Invoke();
    }

    private async Task RefreshMediaCacheUsageAsync()
    {
        var profileRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
        var configuredRoot = await _store.GetPreferenceAsync(MediaStorageLocation.RootPreference, _closing.Token);
        var activeMediaDir = string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(profileRoot, "Media")
            : configuredRoot;

        var summary = await Task.Run(() =>
        {
            var mediaBytes = ComputeDirBytes(activeMediaDir);
            var coversBytes = ComputeDirBytes(Path.Combine(activeMediaDir, "Covers"));
            var metadataBytes = ComputeDirBytes(Path.Combine(activeMediaDir, "Metadata"));
            var trailersBytes = ComputeDirBytes(Path.Combine(activeMediaDir, "Trailers"))
                + ComputeDirBytes(Path.Combine(activeMediaDir, "Library"));
            var thumbsBytes = ComputeDirBytes(Path.Combine(_paths.CacheDirectory, "thumbnails"));
            var fileCount = 0;
            if (Directory.Exists(activeMediaDir))
            {
                try { fileCount = Directory.EnumerateFiles(activeMediaDir, "*", SearchOption.AllDirectories).Count(); }
                catch { }
            }
            return $"Active Media folder: {activeMediaDir}\n" +
                   $"Total profile Media cache: {FormatBytes(mediaBytes)} ({fileCount} files) · Thumbnails: {FormatBytes(thumbsBytes)}\n" +
                   $"Breakdown — Covers: {FormatBytes(coversBytes)} · Metadata: {FormatBytes(metadataBytes)} · Library/Trailers: {FormatBytes(trailersBytes)}";
        }, _closing.Token);

        if (!_closed) _mediaCacheUsageText.Text = summary;
    }

    private async Task ClearProfileMediaCacheAsync()
    {
        var profileRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
        var configuredRoot = await _store.GetPreferenceAsync(MediaStorageLocation.RootPreference, _closing.Token);
        var activeMediaDir = string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(profileRoot, "Media")
            : configuredRoot;

        if (!await ConfirmDialog.ShowAsync(
                HostWindow,
                "Clear Media Cache",
                $"Delete cached media files inside '{activeMediaDir}' and thumbnail caches? Your games, play sessions, and preferences will not be affected.",
                "Clear cache",
                "Cancel",
                isDestructive: true))
            return;

        try
        {
            long freed = 0;
            await Task.Run(() =>
            {
                foreach (var dir in new[] { activeMediaDir, Path.Combine(_paths.CacheDirectory, "thumbnails") })
                {
                    if (!Directory.Exists(dir)) continue;
                    freed += ComputeDirBytes(dir);
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }, _closing.Token);

            await RefreshMediaCacheUsageAsync();
            await RefreshDiskInventoryAsync();
            _status.Text = $"Cleared media cache ({FormatBytes(freed)} freed).";
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Failed to clear media cache: {ex.Message}"; }
    }

    private async Task BrowseMediaRootAsync()
    {
        var folders = await HostWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select media cache storage folder",
            AllowMultiple = false
        });
        var folder = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(folder))
            _mediaRootPathBox.Text = folder;
    }

    private async Task SaveMediaRootPathAsync()
    {
        var candidate = _mediaRootPathBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
        {
            _status.Text = "Enter or browse to a valid absolute folder path for the media cache.";
            return;
        }
        try
        {
            Directory.CreateDirectory(candidate);
            await _store.SetPreferenceAsync(MediaStorageLocation.RootPreference, Path.GetFullPath(candidate), _closing.Token);
            await RefreshMediaCacheUsageAsync();
            _status.Text = $"Media cache location updated to '{candidate}'.";
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Could not relocate media cache path: {ex.Message}"; }
    }

    private async Task ResetMediaRootPathAsync()
    {
        var defaultRoot = MediaStorageLocation.DefaultRoot(_store.DatabasePath);
        _mediaRootPathBox.Text = defaultRoot;
        await _store.SetPreferenceAsync(MediaStorageLocation.RootPreference, defaultRoot, _closing.Token);
        await RefreshMediaCacheUsageAsync();
        _status.Text = $"Media cache location reset to default: '{defaultRoot}'.";
        SettingsChanged?.Invoke();
    }

    private async Task SaveSocialOverlaySettingsAsync()
    {
        if (!int.TryParse(_friendsRefreshMinutesBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var friendsMins) || friendsMins < 1 || friendsMins > 120)
        {
            _status.Text = "Enter a friends presence refresh interval between 1 and 120 minutes.";
            return;
        }
        if (!int.TryParse(_notifDurationBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var notifSecs) || notifSecs < 2 || notifSecs > 20)
        {
            _status.Text = "Enter a notification duration between 2 and 20 seconds.";
            return;
        }

        var hudPos = HudPositionChoices[Math.Clamp(_hudPositionBox.SelectedIndex, 0, HudPositionChoices.Length - 1)].Position;
        var hudDetail = HudDetailChoices[Math.Clamp(_hudDetailBox.SelectedIndex, 0, HudDetailChoices.Length - 1)].Detail;

        await _store.SetPreferencesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["friends.presenceRefreshMinutes"] = friendsMins.ToString(CultureInfo.InvariantCulture),
            ["friends.notifyPlaying"] = _friendsNotifyPlayingBox.IsChecked == true ? "true" : "false",
            ["gameOverlay.enabled"] = _overlayEnabledBox.IsChecked == true ? "true" : "false",
            [PerformanceHudSettings.EnabledPreferenceKey] = _hudEnabledBox.IsChecked == true ? "true" : "false",
            [PerformanceHudSettings.PositionPreferenceKey] = PerformanceHudSettings.ToPreferenceValue(hudPos),
            [PerformanceHudSettings.DetailPreferenceKey] = PerformanceHudSettings.ToPreferenceValue(hudDetail),
            [NotificationPreferences.Sound] = _notifSoundBox.IsChecked == true ? "true" : "false",
            [NotificationPreferences.SessionSummary] = _notifSessionSummaryBox.IsChecked == true ? "true" : "false",
            [NotificationPreferences.Reconnect] = _notifReconnectBox.IsChecked == true ? "true" : "false",
            [NotificationPreferences.DownloadCompleted] = _notifDownloadCompleteBox.IsChecked == true ? "true" : "false",
            [NotificationPreferences.DownloadFailed] = _notifDownloadFailedBox.IsChecked == true ? "true" : "false",
            ["notifications.durationSeconds"] = notifSecs.ToString(CultureInfo.InvariantCulture)
        }, _closing.Token);

        _status.Text = $"Saved friends, overlay ({_overlayHotkeyPicker.CurrentHotkey}), HUD & notification settings.";
        SettingsChanged?.Invoke();
    }

    private async Task SavePluginSettingsAsync()
    {
        await _store.SetPreferencesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["plugins.autoStartHost"] = _pluginsAutoStartBox.IsChecked == true ? "true" : "false",
            ["plugins.allowNetworkByDefault"] = _pluginsAllowNetworkBox.IsChecked == true ? "true" : "false"
        }, _closing.Token);
        _status.Text = "Plugin host settings saved.";
        SettingsChanged?.Invoke();
    }

    private async Task RefreshPluginsAndStorageAsync()
    {
        var ct = _closing.Token;
        try
        {
            IReadOnlyList<StoredPluginState> plugins = [];
            try { plugins = await _store.GetPluginStatesAsync(ct); } catch { }

            var enabledCount = plugins.Count(p => p.IsEnabled);
            var readyCount = plugins.Count(p => p.HealthState == PluginHealthState.Ready);
            var pluginsDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!, "Plugins");
            if (!_closed)
            {
                _pluginsHostSummaryText.Text = plugins.Count == 0
                    ? $"No plugins installed · Plugins directory: {pluginsDir}"
                    : $"{plugins.Count} plugin(s) installed · {enabledCount} enabled · {readyCount} ready · Plugins dir: {pluginsDir}";
                _pluginsSummaryList.ItemsSource = plugins.Count == 0
                    ? new[] { "No installed plugins detected." }
                    : plugins.Select(p =>
                        $"{p.PluginId} v{p.InstalledVersion} · {(p.IsEnabled ? "Enabled" : "Disabled")} · Health: {p.HealthState}" +
                        (string.IsNullOrWhiteSpace(p.LastError) ? "" : $" · Last error: {p.LastError}")).ToArray();
            }
        }
        catch { }

        // Multi-Disk Storage Inventory (DriveInfo.GetDrives() + LinuxInstallations + installed games)
        try
        {
            IReadOnlyDictionary<long, LinuxManagedInstallation> linuxInstalls = new Dictionary<long, LinuxManagedInstallation>();
            try { linuxInstalls = await _store.GetLinuxInstallationsAsync(ct); } catch { }
            var installedGames = await _store.GetGamesAsync("", "installed", LibraryStore.AllCollectionsId, ct);

            var lines = await Task.Run(() =>
            {
                var installDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var inst in linuxInstalls.Values)
                {
                    if (!string.IsNullOrWhiteSpace(inst.InstallPath) && Directory.Exists(inst.InstallPath))
                        installDirs.Add(Path.GetFullPath(inst.InstallPath));
                }
                foreach (var game in installedGames)
                {
                    var dir = !string.IsNullOrWhiteSpace(game.WorkingDirectory) && Directory.Exists(game.WorkingDirectory)
                        ? game.WorkingDirectory
                        : (!string.IsNullOrWhiteSpace(game.ExecutablePath) ? Path.GetDirectoryName(game.ExecutablePath) : null);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                        installDirs.Add(Path.GetFullPath(dir));
                }

                var drives = DriveInfo.GetDrives()
                    .Where(IsRelevantStorageDrive)
                    .OrderByDescending(d => d.Name.Length)
                    .ToList();

                var perDriveGames = drives.ToDictionary(d => d.Name, _ => (Count: 0, Bytes: 0L), StringComparer.OrdinalIgnoreCase);
                foreach (var dir in installDirs)
                {
                    var match = drives.FirstOrDefault(d => dir.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase));
                    if (match is null) continue;
                    var current = perDriveGames[match.Name];
                    perDriveGames[match.Name] = (current.Count + 1, current.Bytes + ComputeDirBytes(dir));
                }

                var output = new List<string>();
                foreach (var drive in drives.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var total = drive.TotalSize;
                        var free = drive.AvailableFreeSpace;
                        var used = Math.Max(0, total - free);
                        var stats = perDriveGames[drive.Name];
                        var gamesText = stats.Count > 0
                            ? $" · {stats.Count} game(s) (~{FormatBytes(stats.Bytes)})"
                            : "";
                        output.Add($"{drive.Name} ({drive.DriveFormat}) · Used {FormatBytes(used)} / {FormatBytes(total)} · Free {FormatBytes(free)}{gamesText}");
                    }
                    catch { }
                }

                if (output.Count == 0)
                    output.Add("No mounted storage drives detected.");
                return output.ToArray();
            }, ct);

            if (!_closed) _multiDiskInventoryList.ItemsSource = lines;
        }
        catch { }
    }

    private static bool IsRelevantStorageDrive(DriveInfo drive)
    {
        try
        {
            if (!drive.IsReady || drive.TotalSize <= 0) return false;
            if (drive.DriveType is DriveType.Ram or DriveType.CDRom) return false;
            var fmt = drive.DriveFormat ?? "";
            if (fmt.Equals("squashfs", StringComparison.OrdinalIgnoreCase)
                || fmt.Equals("tmpfs", StringComparison.OrdinalIgnoreCase)
                || fmt.Equals("devtmpfs", StringComparison.OrdinalIgnoreCase)
                || fmt.Equals("overlay", StringComparison.OrdinalIgnoreCase)
                || fmt.Equals("proc", StringComparison.OrdinalIgnoreCase)
                || fmt.Equals("sysfs", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
        catch { return false; }
    }

    // ==================== Complete & Category Settings Reset ====================

    private async Task ResetSelectedCategoryAsync()
    {
        var idx = Math.Clamp(_resetCategoryBox.SelectedIndex, 0, ResetCategoryChoices.Length - 1);
        var (category, label) = ResetCategoryChoices[idx];
        var entryCount = CoreSettingsResetService.GetEntriesForCategory(category).Count;

        if (!await ConfirmDialog.ShowAsync(
                HostWindow,
                $"Reset {label}",
                $"Reset {entryCount} preference(s) in '{label}' back to their defaults? Your games, play sessions, saves, and accounts will not be touched.",
                "Reset category",
                "Cancel",
                isDestructive: true))
            return;

        try
        {
            var count = await CoreSettingsResetService.ResetCategoryAsync(_store, category, _closing.Token);
            _status.Text = $"Reset {count} preference(s) in '{label}' to defaults.";
            await LoadStateAsync();
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Category reset failed: {ex.Message}"; }
    }

    private async Task ResetAllPreferencesAsync()
    {
        var totalKeys = CoreSettingsResetService.Catalog.Count;
        if (!await ConfirmDialog.ShowAsync(
                HostWindow,
                "Complete settings reset",
                $"Reset all {totalKeys} LaunchLess preferences (Appearance, Library, Console, Audio, Downloads, Sync, Offers, Media, News, Friends, Overlay/HUD, Notifications, Emulation, Plugins & Linux wrappers) to defaults?\n\nYour games, play sessions, saves, and signed-in accounts will NOT be deleted.",
                "Reset all settings",
                "Cancel",
                isDestructive: true))
            return;

        try
        {
            var count = await CoreSettingsResetService.ResetAllAsync(_store, _closing.Token);
            _status.Text = $"Complete settings reset finished ({count} preferences restored to defaults).";
            await LoadStateAsync();
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Complete settings reset failed: {ex.Message}"; }
    }

    // ==================== Portable Copy Export (Folder / ZIP) ====================

    private PortableCopyOptions BuildPortableCopyOptions() => new(
        IncludeMediaCache: _portableIncludeMediaBox.IsChecked == true,
        IncludePluginManifests: _portableIncludePluginsBox.IsChecked == true,
        IncludeSaveBackups: _portableIncludeSavesBox.IsChecked == true,
        SanitizeCredentials: true);

    private async Task ExportPortableFolderAsync()
    {
        var folders = await HostWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select destination parent folder for LaunchLess Portable copy",
            AllowMultiple = false
        });
        var parent = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(parent)) return;

        var destFolder = Path.Combine(parent, $"LaunchLess-Portable-{DateTime.Now:yyyyMMdd-HHmm}");
        var sourceRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
        var options = BuildPortableCopyOptions();

        SetPortableExportButtonsEnabled(false);
        try
        {
            var progress = new Progress<string>(msg => { if (!_closed) _status.Text = msg; });
            var result = await CorePortableLibraryCopy.CopyPortableFolderAsync(sourceRoot, destFolder, options, progress, _closing.Token);
            if (!_closed)
                _status.Text = $"Portable folder exported to {result.OutputPath} ({result.FilesCopied} files, {result.DatabasesSnapshotted} DB snapshot(s), {FormatBytes(result.TotalBytes)}).";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) _status.Text = $"Portable folder export failed: {ex.Message}"; }
        finally { if (!_closed) SetPortableExportButtonsEnabled(true); }
    }

    private async Task ExportPortableZipAsync()
    {
        var file = await HostWindow.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export LaunchLess Portable ZIP archive",
            SuggestedFileName = $"LaunchLess-Portable-{DateTime.Now:yyyyMMdd}.zip",
            DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("ZIP Archive") { Patterns = ["*.zip"] }]
        });
        var zipPath = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(zipPath)) return;

        var sourceRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
        var options = BuildPortableCopyOptions();

        SetPortableExportButtonsEnabled(false);
        try
        {
            var progress = new Progress<string>(msg => { if (!_closed) _status.Text = msg; });
            var result = await CorePortableLibraryCopy.CreatePortableZipAsync(sourceRoot, zipPath, options, progress, _closing.Token);
            if (!_closed)
                _status.Text = $"Portable ZIP exported to {result.OutputPath} ({result.FilesCopied} files, {result.DatabasesSnapshotted} DB snapshot(s), {FormatBytes(result.TotalBytes)}).";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) _status.Text = $"Portable ZIP export failed: {ex.Message}"; }
        finally { if (!_closed) SetPortableExportButtonsEnabled(true); }
    }

    private void SetPortableExportButtonsEnabled(bool enabled)
    {
        _exportPortableFolderBtn.IsEnabled = enabled;
        _exportPortableZipBtn.IsEnabled = enabled;
    }
}
