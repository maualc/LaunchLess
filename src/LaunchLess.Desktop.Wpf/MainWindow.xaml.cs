using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Connectivity;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
using Microsoft.Win32;
using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;
using System.Globalization;
using System.Windows.Navigation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public partial class MainWindow : Window
{
    private const double MaxConnectionContentWidth = 1200;
    private const double TwoColumnConnectionBreakpoint = 1000;
    private readonly MainViewModel _viewModel;
    private readonly CollectionContainer _libraryGameRows = new();
    internal ScrollViewer LibraryHomeScroll
    {
        get
        {
            LibraryHomeItems.ApplyTemplate();
            return (ScrollViewer)LibraryHomeItems.Template.FindName("LibraryHomeScroll", LibraryHomeItems);
        }
    }
    private readonly SteamWebApiClient _steamApi;
    private readonly LibraryStore _store;
    private readonly TaskbarJumpListService _taskbarJumpList;
    private readonly StorageInventoryService _storageInventoryService = new();
    private CancellationTokenSource? _storageRefreshCancellation;
    private CancellationTokenSource? _mediaRelocationCancellation;
    private bool _closingSessions;
    private bool _sessionsStopped;
    private bool _allowExit;
    private bool _sessionEnding;
    private bool _loadingSettings;
    private bool _resettingSettings;
    private bool _applyingLibraryPresentation;
    private bool _libraryPresentationSettingsReady;
    private int _desktopTextScale = 100;
    private bool _desktopBoldText;
    private bool _desktopStrongFocus;
    private bool _loadingDesktopAccessibility;
    private string _libraryHomeStart = "home";
    private string _libraryViewOnOpen = "remember";
    private bool _rememberLibraryFilters;
    private bool _rememberLibrarySearch;
    private readonly List<LibraryPresentationPreset> _savedLibraryPresentations = [];
    private bool _synchronizingLanguageSelection;
    private bool _profileIconReady;
    private bool _profilePickerOpen;
    private bool _desktopSidebarCollapsed;
    private string _desktopSidebarContentMode = "all";
    private bool _closeToTrayOnWindowClose = true;
    private ConsoleAccessibilitySettings _consoleAccessibilitySettings = new();
    private readonly Dictionary<string, string> _downloadNotificationStates = new(StringComparer.Ordinal);
    private readonly object _downloadNotificationGate = new();
    public Task Initialization { get; private set; } = Task.CompletedTask;
    private readonly TaskCompletionSource _startupReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task StartupReady => _startupReady.Task;
    private readonly TaskCompletionSource _startupPresentationDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The desktop can be shown once its local startup work is complete.
    private readonly TaskCompletionSource _desktopLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task DesktopLoaded => _desktopLoaded.Task;
    internal bool DeferStartupPresentation { get; set; }
    internal bool StartInConsole { get; private set; }
    private readonly CancellationTokenSource _exitCancellation = new();
    private readonly Forms.NotifyIcon _trayIcon;
    private Forms.ContextMenuStrip? _trayContextMenu;
    private readonly List<System.Drawing.Image> _trayMenuImages = [];
    private readonly SyncCoordinator _syncCoordinator;
    private readonly DispatcherTimer _syncTimer;
    public static readonly DependencyProperty FeaturedCarouselProgressProperty = DependencyProperty.Register(
        nameof(FeaturedCarouselProgress), typeof(double), typeof(MainWindow), new PropertyMetadata(0d));

    public double FeaturedCarouselProgress
    {
        get => (double)GetValue(FeaturedCarouselProgressProperty);
        set => SetValue(FeaturedCarouselProgressProperty, value);
    }

    private readonly DispatcherTimer _offerCarouselTimer;
    private readonly Stopwatch _offerCarouselElapsed = new();
    internal static readonly TimeSpan OfferCarouselDuration = TimeSpan.FromSeconds(12);
    private bool _offerHeroMouseWithin;
    private bool _offerHeroKeyboardFocusWithin;
    private readonly LibraryBackupService _backupService;
    private readonly SettingsResetService _settingsResetService;
    private readonly IsThereAnyDealCredentialStore _offersCredentials;
    private readonly OffersCatalogService _offersService;
    private readonly LibraryOperationGate _libraryOperationGate = new();
    private readonly StoreAuthenticationCoordinator _storeAuthenticationCoordinator = new();
    private CancellationTokenSource? _coverPreloadCancellation;

    public System.Collections.ObjectModel.ObservableCollection<StorageDriveSummary> StorageDrives { get; } = [];

    public MainWindow() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LaunchLess", "library.db"))
    {
    }

    public MainWindow(string databasePath) : this(databasePath, new LibraryStore(databasePath))
    {
    }

    internal MainWindow(string databasePath, LibraryStore initializedStore)
    {
        LaunchLess.Desktop.Resources.SharedMainWindowStyles.EnsureRegistered();
        InitializeComponent();
        AttachSubViews();
        SystemParameters.StaticPropertyChanged += SystemParameters_StaticPropertyChanged;
        InitializeDesktopWindowBounds();
        var store = _store = initializedStore;
        _backupService = new LibraryBackupService(store);
        _settingsResetService = new SettingsResetService(store);
        _steamApi = new SteamWebApiClient();
        var steam = new SteamIntegrationService(store, _steamApi);
        var steamCredentials = new SteamCredentialStore(store);
        var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        _offersCredentials = new IsThereAnyDealCredentialStore(AppDataPaths.MachineRuntimeFor(dataDirectory));
        _offersCache = new OffersCacheStore(Path.Combine(dataDirectory, "offers.db"));
        var offersService = _offersService = new OffersCatalogService(
            _offersCache,
            _offersCredentials,
            new GamerPowerOffersProvider(),
            new IsThereAnyDealOffersProvider(),
            new GogOffersProvider(),
            new PartnerCatalogOffersProvider("gmg"),
            new PartnerCatalogOffersProvider("humble"),
            new SteamStoreOffersProvider(),
            new EpicStoreOffersProvider(),
            new EpicPromotionsOffersProvider(),
            new XboxStoreOffersProvider(),
            new XboxGamePassOffersProvider(),
            new PlayStationStoreOffersProvider(),
            new SteamComingSoonOffersProvider());
        _offerPriceWatch = new OfferPriceWatchService(store, _offersCache, _offersCredentials, new IsThereAnyDealOffersProvider());
        _viewModel = new MainViewModel(store, new GameLaunchService(store), steam, steamCredentials, databasePath, offersService);
        InitializeFriends();
        InitializeGameLaunchPresentation();
        InitializeGameOverlay();
        InitializeQuickWinHandlers();
        InitializeNotifications();
        _viewModel.MediaPolicy.Changed += MediaPolicy_Changed;
        _viewModel.MediaJobs.JobsChanged += MediaJobs_JobsChanged;
        _viewModel.PropertyChanged += NewsFeedConfigurationChanged;
        _taskbarJumpList = new TaskbarJumpListService();
        _viewModel.DesktopQuickLaunchGames.CollectionChanged += DesktopQuickLaunchGames_CollectionChanged;
        _viewModel.DownloadJobChanged += Downloads_JobChanged;
        InitializeStorefronts();
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        AppearancePaletteService.Changed += AppearancePalette_Changed;
        _viewModel.OffersFeedUpdated += feed => _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_exitCancellation.IsCancellationRequested) _ = _viewModel.ApplyOffersFeedAsync(feed, _exitCancellation.Token);
        }));
        _viewModel.OffersRefreshProgressChanged += progress => _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_exitCancellation.IsCancellationRequested) _viewModel.UpdateOffersRefreshProgress(progress);
        }));
        _viewModel.OfferEditorialViewAllRequested += OfferEditorialViewAllRequested;
        _viewModel.AddGameRequested += AddGameRequested;
        _viewModel.DownloadSetupRequested += ViewModel_DownloadSetupRequested;
        _viewModel.DownloadScheduleRequested += ViewModel_DownloadScheduleRequested;
        _viewModel.EditGameRequested += EditGameRequested;
        _viewModel.DeleteGameRequested += DeleteGameRequested;
        _viewModel.ManageGroupsRequested += ManageGroupsRequested;
        _viewModel.CoverSizeChanged += CoverSizePreferenceChanged;
        _viewModel.DensityChanged += ApplyDensity;
        _viewModel.RenewSteamSessionAsync = (session, ct) => new LaunchLess.Desktop.Services.Authentication.SavedStoreSessionReader(
            () => new System.Windows.Interop.WindowInteropHelper(this).Handle, AppDataPaths.WebProfilesFor(dataDirectory)).RenewSteamAsync(session, _steamApi, ct);
        _viewModel.ReadGogAchievementAccessAsync = ReadGogFriendsAccessAsync;
        _viewModel.ReadEaAchievementAccessAsync = ReadEaFriendsAccessAsync;
        _viewModel.ReadUbisoftAchievementSessionAsync = ReadUbisoftFriendsSessionAsync;
        _viewModel.SaveUbisoftAchievementSessionAsync = SaveUbisoftSessionAsync;
        _viewModel.InvalidateUbisoftAchievementSessionAsync = InvalidateUbisoftSessionAsync;
        _viewModel.ReadXboxAchievementSessionAsync = ReadXboxAchievementSessionAsync;
        _viewModel.InvalidateXboxAchievementSessionAsync = InvalidateXboxSessionCacheAsync;
        _syncCoordinator = new SyncCoordinator(store,
            provider =>
            {
                if (Models.Game.IsPluginStore(provider))
                    return _plugins?.HasLibraryProvider(provider["plugin:".Length..]) == true;
                return Dispatcher.CheckAccess()
                    ? _viewModel.ConnectionCards.Any(card => card.Provider == provider && card.CanSyncLibrary)
                    : Dispatcher.Invoke(() => _viewModel.ConnectionCards.Any(card => card.Provider == provider && card.CanSyncLibrary));
            },
            (provider, ct) => OnSyncDispatcherAsync(() => SyncProviderLibraryAsync(provider, ct)),
            (provider, full, ct) => OnSyncDispatcherAsync(() => _viewModel.SyncAchievementsInBackgroundAsync(provider, full, ct)),
            new WindowsConnectivityMonitor(),
            syncOffers: async ct =>
            {
                var result = await _viewModel.RefreshOffersInBackgroundAsync(ct);
                await Dispatcher.InvokeAsync(() => _viewModel.ApplyOffersFeedAsync(result.Feed, ct)).Task.Unwrap();
                await CheckOfferPricesAndNotifyAsync(ct);
                return result.Feed.Offers.Count;
            },
            offersNeedContinuation: ct => _offersService.HasPendingCatalogsAsync(
                _viewModel.CurrentOfferCountry, _viewModel.CurrentOfferStoreIds, ct),
            canSyncAchievements: provider => Dispatcher.CheckAccess()
                ? CanSyncAchievementProvider(provider)
                : Dispatcher.Invoke(() => CanSyncAchievementProvider(provider)),
            syncSteamMetadata: ct => OnSyncDispatcherAsync(() => _viewModel.SyncSteamMetadataAsync(ct)));
        _viewModel.OffersManuallyRefreshed += items => _ = RecordManualOfferRefreshAsync(items);
        _trayIcon = CreateTrayIcon();
        _syncCoordinator.ReconnectRequired += provider => _ = ShowReconnectNotificationAsync(provider);
        _syncCoordinator.SyncFailed += SyncCoordinator_SyncFailed;
        _syncCoordinator.StatusChanged += SyncCoordinator_StatusChanged;
        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _syncTimer.Tick += async (_, _) =>
        {
            if (OffersTab.IsSelected)
            {
                _viewModel.RefreshOfferExpiry(force: true);
                UpdateOfferCarouselTimer();
            }
            await _syncCoordinator.TickAsync();
        };
        _offerCarouselTimer = new DispatcherTimer();
        _offerCarouselTimer.Tick += (_, _) =>
        {
            _offerCarouselTimer.Stop();
            _offerCarouselElapsed.Reset();
            ResetOfferCarouselProgress(0d);
            _viewModel.MoveFeaturedOffer(1);
        };
        _viewModel.PropertyChanged += OffersViewModel_PropertyChanged;
        _viewModel.PropertyChanged += LibraryPresentation_PropertyChanged;
        DataContext = _viewModel;
        LibraryHomeItems.Items.Clear();
        LibraryHomeItems.ItemsSource = new CompositeCollection { LibraryHomeHeader, _libraryGameRows };
        UpdateLibraryGameRows();
        InitializeMediaGallery();
        InitializeDesktopNews();
        InitializeDesktopEmulation();
        InitializeGameHoverPreview();
        InitializeFriendHoverPreview();
        InitializeOfferPagePreloading();
        InitializeFeaturedPreviewTransitions();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Tab or Key.Up or Key.Down or Key.Left or Key.Right)
                _desktopKeyboardNavigationActive = true;
            else if (e.Key is Key.System or Key.LWin or Key.RWin && !_desktopKeyboardNavigationActive)
                ClearNonTextDesktopFocus();
            if (e.Key == Key.F11) { OpenControllerMode(); e.Handled = true; return; }
            if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control) { OpenCommandPalette(); e.Handled = true; return; }
            if (HandleLibraryKeyboardShortcut(e)) e.Handled = true;
        };
        AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => _desktopKeyboardNavigationActive = false), handledEventsToo: true);
        AddHandler(UIElement.PreviewMouseUpEvent, new MouseButtonEventHandler(MainWindow_PreviewMouseUpForFocus), handledEventsToo: true);
        InitializeLibraryPresentation();
        InitializeLibraryTable();
        Loaded += Window_Loaded;
        Activated += Window_Activated;
        Deactivated += Window_Deactivated;
        SizeChanged += Window_SizeChanged;
        StateChanged += Window_StateChanged;
        Closing += Window_Closing;
        InitializeTrayMemory();
        SessionEndingCancelEventHandler sessionEndingHandler = (_, _) =>
        {
            _allowExit = true;
            _sessionEnding = true;
        };
        if (Application.Current is { } currentApp) currentApp.SessionEnding += sessionEndingHandler;
        Closed += async (_, _) =>
        {
            try
            {
                DisposeTrayMemory();
                if (Application.Current is { } app) app.SessionEnding -= sessionEndingHandler;
                SystemParameters.StaticPropertyChanged -= SystemParameters_StaticPropertyChanged;
                _exitCancellation.Cancel();
                _coverPreloadCancellation?.Cancel();
                _coverPreloadCancellation?.Dispose();
                _coverPreloadCancellation = null;
                _controllerWindow?.Close();
                _storefrontView.Dispose();
                DesktopSpeedTestView.Dispose();
                _syncTimer.Stop();
                foreach (var card in _viewModel.ConnectionCards) card.CancelOperationStatusAutoClear();
                _offerCarouselTimer.Stop();
                _offerCarouselElapsed.Stop();
                ResetOfferCarouselProgress(0d);
                CancelFeaturedOfferMedia();
                DisposeFeaturedPreviewTransitions();
                DisposeOfferPagePreloading();
                _featuredSteamStore.Dispose();
                _syncCoordinator.StatusChanged -= SyncCoordinator_StatusChanged;
                LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
                AppearancePaletteService.Changed -= AppearancePalette_Changed;
                _viewModel.DesktopQuickLaunchGames.CollectionChanged -= DesktopQuickLaunchGames_CollectionChanged;
                _viewModel.OfferEditorialViewAllRequested -= OfferEditorialViewAllRequested;
                _viewModel.DownloadJobChanged -= Downloads_JobChanged;
                _viewModel.DownloadSetupRequested -= ViewModel_DownloadSetupRequested;
                _viewModel.DownloadScheduleRequested -= ViewModel_DownloadScheduleRequested;
                _viewModel.DeleteGameRequested -= DeleteGameRequested;
                _viewModel.PropertyChanged -= OffersViewModel_PropertyChanged;
                _viewModel.PropertyChanged -= LibraryPresentation_PropertyChanged;
                _viewModel.PropertyChanged -= DesktopEmulationLibraryChanged;
                _viewModel.PropertyChanged -= NewsFeedConfigurationChanged;
                DisposeGameHoverPreview();
                DisposeFriendHoverPreview();
                DisposeLibraryTable();
                DisposeDesktopNews();
                DisposeMediaGallery();
                _viewModel.MediaPolicy.Changed -= MediaPolicy_Changed;
                _viewModel.MediaJobs.JobsChanged -= MediaJobs_JobsChanged;
                await _viewModel.Downloads.DisposeAsync();
                await _syncCoordinator.DisposeAsync();
                _storefrontSessions.Dispose();
                _offerPriceWatch.Dispose();
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayContextMenu?.Dispose();
                DisposeTrayContextMenuImages();
                Microsoft.Win32.SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
                Microsoft.Win32.SystemEvents.TimeChanged -= SystemEvents_TimeChanged;
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
                await _viewModel.MediaJobs.DisposeAsync();
                _viewModel.Dispose();
                _steamApi.Dispose();
            }
            finally
            {
                _exitCancellation.Dispose();
                _closedCompletion.TrySetResult();
            }
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        Microsoft.Win32.SystemEvents.TimeChanged += SystemEvents_TimeChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try { await (Initialization = InitializeWindowAsync()); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested)
        {
            if (!_startupReady.TrySetCanceled() && DeferStartupPresentation && !StartInConsole)
                _desktopLoaded.TrySetCanceled();
        }
        catch (Exception error)
        {
            if (!_startupReady.TrySetException(error) && DeferStartupPresentation && !StartInConsole)
                _desktopLoaded.TrySetException(error);
            if (!DeferStartupPresentation) StartupDiagnostics.ReportFailure(error);
        }
    }

    private static readonly TimeSpan DesktopStartupFriendsWaitBudget = TimeSpan.FromMilliseconds(1500);

    private async Task InitializeWindowAsync()
    {
        var ct = _exitCancellation.Token;
        _viewModel.SetIsThereAnyDealApiKeyConfigured(_offersCredentials.IsConfigured);
        await Task.Run(() => _store.InitializeAsync(ct), ct);
        var startupPreferences = await Task.Run(() => _store.GetAllPreferencesAsync(ct), ct);
        LoadDiscordPresence(startupPreferences);
        LoadQuickResume(startupPreferences);
        InitializePortablePresentation();
        StartInConsole = OpenInConsole ?? string.Equals(startupPreferences.GetValueOrDefault("controller.startup"), "true", StringComparison.OrdinalIgnoreCase);
        _closeToTrayOnWindowClose = !string.Equals(startupPreferences.GetValueOrDefault("startup.closeToTray"), "false", StringComparison.OrdinalIgnoreCase);
        SetGameOverlaySettings(
            !string.Equals(startupPreferences.GetValueOrDefault(GameOverlayShortcut.EnabledPreference), "false", StringComparison.OrdinalIgnoreCase),
            GameOverlayShortcut.Parse(startupPreferences.GetValueOrDefault(GameOverlayShortcut.ShortcutPreference)));
        _launchWindowBehavior = LaunchWindowBehaviorPolicy.Parse(startupPreferences.GetValueOrDefault(LaunchWindowBehaviorPolicy.PreferenceKey));
        _autoHdrMode = DisplayProfileService.ParseAutoHdrMode(startupPreferences.GetValueOrDefault(DisplayProfileService.AutoHdrPreferenceKey));
        _consoleDisplayMonitor = startupPreferences.GetValueOrDefault(DisplayProfileService.ConsoleMonitorPreferenceKey) ?? DisplayProfileService.AutoMonitorValue;
        ApplyPerformanceHudSettingsToUiAndOverlay(PerformanceHudSettings.FromPreferences(startupPreferences));
        // Chosen from the profile picker or direct loading screen, the desktop stays cloaked until its visible first frame is ready.
        var loadBeforePresenting = DeferStartupPresentation && !StartInConsole;

        // Start friends immediately so network/provider reads overlap with library load and first-frame chrome.
        var startupFriendsTask = loadBeforePresenting
            ? StartFriendsAsync(ct, waitForInitialRefresh: true, DesktopStartupFriendsWaitBudget, startupPreferences)
            : null;

        await _viewModel.LoadForStartupAsync(ct, startupPreferences);
        await InitializePluginsAsync(ct);
        AppearancePaletteService.LoadFromPreferences(startupPreferences);
        await LoadDesktopAccessibilitySettingsAsync(startupPreferences);
        await LoadDesktopSidebarStateAsync(ct, startupPreferences);
        await ApplyLibraryStartupPreferencesAsync(startupPreferences);
        _profileIconReady = true;
        await RefreshProfileAvatarsAsync();
        ct.ThrowIfCancellationRequested();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, ct);
        _startupReady.TrySetResult();
        _plugins?.MarkStartupCompleted();
        if (!DeferStartupPresentation && StartInConsole && IsVisible) OpenControllerMode(playEntryAnimation: false);

        if (!loadBeforePresenting)
        {
            if (DeferStartupPresentation) await _startupPresentationDelivered.Task.WaitAsync(ct);
            if (_controllerWindow is { } initialController) await initialController.FirstHomeReady.WaitAsync(ct);
            // Let the presentation settle before starting services that are not needed for its first frame.
            await Task.Delay(1200, ct);
        }

        // Restore local state for the pages the user can open as soon as the desktop appears.
        await _viewModel.InitializeDownloadsAsync(ct);
        ct.ThrowIfCancellationRequested();
        await LoadSettingsControlsAsync(startupPreferences, chromeAlreadyLoaded: true);
        ct.ThrowIfCancellationRequested();
        await _storefrontSessions.InitializeAsync(ct);
        if (!loadBeforePresenting)
            await StartFriendsAsync(ct, waitForInitialRefresh: false, prefetchedPreferences: startupPreferences);
        await _viewModel.CompleteStartupServicesAsync(ct, startupPreferences);
        if (startupFriendsTask is not null) await startupFriendsTask;
        ct.ThrowIfCancellationRequested();
        EnableTaskbarJumpListRefresh();
        UpdateOffersHeroLayout();
        UpdateSyncPresentation(_syncCoordinator.Status);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
        _desktopLoaded.TrySetResult();
        if (loadBeforePresenting) await _startupPresentationDelivered.Task.WaitAsync(ct);

        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
        if (_viewModel.HasNewsFeeds) _ = _viewModel.RefreshNewsAsync(ct);
        if (_viewModel.OffersAutoRefreshEnabled) _ = BootstrapOfferCatalogAsync();
        StartSteamArtworkTimer();
        _ = PreloadFavoriteGameDetailsAsync(ct);
        await DeliverPendingOfferNotificationsAsync(ct);
        ct.ThrowIfCancellationRequested();
        _syncTimer.Start();
        UpdateOfferCarouselTimer();
        _ = CheckUpdatesOnStartupIfEnabledAsync();
        _ = _syncCoordinator.TickAsync();
        RequestTrayMemoryTrim();
    }

    private async void ViewModel_DownloadSetupRequested(object? sender, DownloadSetupRequestedEventArgs e)
        => await AppDiagnosticsLog.RunSafelyAsync(() => ShowDownloadSetupAsync(e), "Downloads", _viewModel.SetStatusMessage, _exitCancellation.Token);

    internal async Task OpenDownloadSelectionAsync()
    {
        try
        {
            var selector = new DownloadSelectionWindow(_viewModel.DesktopSidebarGames) { Owner = this };
            if (selector.ShowDialog() != true) return;
            foreach (var (game, copy) in selector.SelectedCopies)
            {
                if (_exitCancellation.IsCancellationRequested) return;
                await ShowDownloadSetupAsync(new DownloadSetupRequestedEventArgs(game, copy, copy.IsInstalled ? "Update" : "Install"));
            }
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message));
        }
    }

    private async Task ShowDownloadSetupAsync(DownloadSetupRequestedEventArgs e)
    {
        try
        {
            if (e.Copy.Store == "GOG" && !_viewModel.IsGogDownloadConnected && !await ConnectGogDownloadsInteractivelyAsync()) return;
            var root = e.Copy.IsInstalled ? e.Copy.WorkingDirectory
                : await _store.GetPreferenceAsync("downloads.installRoot") ?? Services.Downloads.DownloadQueueManager.DefaultInstallRoot;
            var language = await _store.GetPreferenceAsync("downloads.language") ?? DownloadContentLanguage.DefaultCode;
            var setup = new DownloadSetupWindow(e.Game, e.Copy, root, language, e.Operation,
                _viewModel.Downloads.MaxDownloadBytesPerSecond,
                _viewModel.GetQueuedVolumeReservedBytes) { Owner = this };
            CancellationTokenSource? estimateCancellation = null;
            var estimateRevision = 0;
            async Task RefreshEstimateAsync()
            {
                var revision = ++estimateRevision;
                var currentLanguage = setup.SelectedLanguage;
                var next = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
                var previous = estimateCancellation;
                estimateCancellation = next;
                previous?.Cancel();
                setup.SetContentInspection(null);
                try
                {
                    var inspection = await _viewModel.InspectDownloadContentAsync(e.Copy, currentLanguage, next.Token);
                    if (revision == estimateRevision && string.Equals(currentLanguage, setup.SelectedLanguage, StringComparison.OrdinalIgnoreCase))
                        setup.SetContentInspection(inspection);
                }
                catch (OperationCanceledException) when (next.IsCancellationRequested) { }
                catch (Exception) when (!_exitCancellation.IsCancellationRequested)
                {
                    if (revision == estimateRevision) setup.SetContentInspection(DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown()));
                }
                finally
                {
                    if (ReferenceEquals(estimateCancellation, next)) estimateCancellation = null;
                    next.Dispose();
                }
            }
            setup.ContentLanguageChanged += async (_, _) => await RefreshEstimateAsync();
            setup.Loaded += async (_, _) =>
            {
                await RefreshEstimateAsync();
            };
            try
            {
                if (setup.ShowDialog() != true) return;
                await _store.SetPreferenceAsync("downloads.installRoot", e.Copy.IsInstalled ? root : setup.InstallLocation);
                if (e.Copy.Store == "GOG") await _store.SetPreferenceAsync("downloads.language", setup.SelectedLanguage);
                await _viewModel.EnqueueDownloadAsync(e.Copy, e.Game.Title, setup.InstallLocation, setup.SelectedLanguage,
                    setup.SelectedOperation, setup.Estimate, _exitCancellation.Token, setup.SelectedPriority, setup.ScheduledForUtc,
                    setup.DlcSelectionMode, setup.SelectedDlcIds);
            }
            finally { estimateCancellation?.Cancel(); }
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("Descargas"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async void ViewModel_DownloadScheduleRequested(object? sender, DownloadScheduleRequestedEventArgs e)
    {
        var job = _viewModel.DownloadJobs.FirstOrDefault(candidate => candidate.Id == e.JobId);
        if (job is null) return;
        var dialog = new DownloadScheduleWindow(job.ScheduledForUtc) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try { await _viewModel.Downloads.ScheduleAsync(job.Id, dialog.ScheduledForUtc, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("Schedule download"),
                AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async Task<bool> ConnectGogDownloadsInteractivelyAsync()
    {
        var window = new GogAuthenticationWindow();
        PrepareAuthDialog(window, "GOG");
        if (window.ShowDialog() != true || string.IsNullOrWhiteSpace(window.AuthorizationCode)) return false;
        try
        {
            await _viewModel.ConnectGogDownloadsAsync(window.AuthorizationCode, _exitCancellation.Token);
            return true;
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("Conectar cuenta GOG"), AppDialogButtons.OK, AppDialogKind.Warning);
            return false;
        }
    }

    private async Task BootstrapOfferCatalogAsync()
    {
        try
        {
            if (!_viewModel.ControllerOfferFeedIsStale && !await _offersService.HasMissingStoreSourceCacheAsync(
                    _viewModel.CurrentOfferCountry, _viewModel.CurrentOfferStoreIds, _exitCancellation.Token)) return;
            await _viewModel.RefreshStartupOffersAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow", "MainWindow suppressed exception", diagnosticError); }
    }


    private async Task ShowReconnectNotificationAsync(string provider)
    {
        if (!await ReadBooleanPreferenceAsync("notifications.reconnect", true) || _exitCancellation.IsCancellationRequested) return;
        await Dispatcher.InvokeAsync(() => ShowAppNotice(
            LocalizationService.Translate("Vuelve a conectar tu cuenta"),
            LocalizationService.Format("La sincronización de {0} necesita que conectes la cuenta.", provider),
            Forms.ToolTipIcon.Warning, 5000));
    }

    private void Downloads_JobChanged(DownloadJob job)
    {
        string? previous;
        lock (_downloadNotificationGate)
        {
            _downloadNotificationStates.TryGetValue(job.Id, out previous);
            _downloadNotificationStates[job.Id] = job.State;
        }
        if (previous is null || previous == job.State) return;
        if (job.State == "Completed" && previous is "Queued" or "Downloading" or "SetupPending")
            _ = ShowDownloadNotificationAsync(job.Title, completed: true);
        else if (job.State == "Failed" && previous is "Queued" or "Downloading" or "Paused" or "SetupPending")
            _ = ShowDownloadNotificationAsync(job.Title, completed: false);
    }

    private async Task ShowDownloadNotificationAsync(string title, bool completed)
    {
        var key = completed ? "notifications.downloadCompleted" : "notifications.downloadFailed";
        if (!await ReadBooleanPreferenceAsync(key, true) || _exitCancellation.IsCancellationRequested) return;
        await Dispatcher.InvokeAsync(() => ShowAppNotice(
            LocalizationService.Translate(completed ? "Download finished" : "Download failed"),
            LocalizationService.Format(completed ? "Download finished: {0}" : "Download failed: {0}", title),
            completed ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Error, 6000));
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowExit && _sessionsStopped) return;
        e.Cancel = true;
        if (!_allowExit && _closeToTrayOnWindowClose)
        {
            CloseGameHoverPreview();
            StopDesktopMediaStageTrailer();
            ClearDesktopDescription();
            Hide();
            UpdateOfferCarouselTimer();
            return;
        }
        _allowExit = true;
        if (_closingSessions) return;
        _closingSessions = true;
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var stopTask = StopSessionsAsync();
                if (_sessionEnding)
                    await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(3)));
                else
                    await stopTask;
                _sessionsStopped = true;
                Close();
                Application.Current.Shutdown();
            }
            catch
            {
                if (_sessionEnding)
                {
                    _sessionsStopped = true;
                    Close();
                    Application.Current.Shutdown();
                    return;
                }
                _closingSessions = false;
                _viewModel.SetStatusMessage("No se pudo cerrar la sincronización de forma segura. Vuelve a intentarlo.");
            }
        }));
    }

    // Stops everything this session runs (synchronization, play tracking, downloads) so that nothing keeps writing to its library.
    private async Task StopSessionsAsync()
    {
        _viewModel.GameLauncher.ReleaseAndStopPauses();
        await SaveLibraryStartupStateAsync();
        try { _exitCancellation.Cancel(); }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow", "MainWindow suppressed exception", diagnosticError); }
        await DisposePluginsAsync();
        _viewModel.CancelEpicSync();
        _syncTimer.Stop();
        _offerCarouselTimer.Stop();
        _offerCarouselElapsed.Stop();
        ResetOfferCarouselProgress(GetOfferCarouselProgress());
        await _syncCoordinator.StopAsync();
        if (_discordPresence is not null) await _discordPresence.DisposeAsync();
        await using var libraryDrain = await _libraryOperationGate.EnterAsync();
        await _viewModel.StopSessionTrackingAsync();
        await _viewModel.Downloads.DisposeAsync();
        _sessionsStopped = true;
    }

    private async void Window_Activated(object? sender, EventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            UpdateOfferCarouselTimer();
            if (StorefrontsTab.IsSelected)
            {
                _storefrontView.ActivatePresentation();
                _ = _storefrontView.EnsureInitialPageAsync();
            }
            // The loader already imported recent games and applied this profile's avatars and preferences.
            if (_firstPreparedDesktopActivation)
            {
                _firstPreparedDesktopActivation = false;
                return;
            }
            _ = RefreshNotificationSettingsIfProfileChangedAsync();
            if (_viewModel.IsEpicConnected && !_exitCancellation.IsCancellationRequested)
            {
                var imported = await _viewModel.ImportEpicRecentGamesAsync(_exitCancellation.Token);
                if (imported > 0) await _viewModel.RefreshAsync(_exitCancellation.Token);
            }
            if (_profileIconReady) await RefreshProfileAvatarsAsync();
        }, "WindowActivation", cancellationToken: _exitCancellation.Token);

    private async Task RefreshProfileAvatarsAsync()
    {
        await LaunchLess.Desktop.Presentation.ProfileAvatarIcon.RefreshAsync(DesktopProfileIcon, _store);
        await LaunchLess.Desktop.Presentation.ProfileAvatarIcon.RefreshHeroAsync(ProfileHeroAvatarHost, _store, size: 86);
    }

    internal async void OpenLocalProfiles_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => OpenLocalProfilesWindowAsync(editActiveProfile: false), "Profiles", _viewModel.SetStatusMessage, _exitCancellation.Token);

    internal async void EditActiveProfile_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(OpenInlineProfileEditorAsync, "ProfileEditor", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private async Task OpenLocalProfilesWindowAsync(bool editActiveProfile)
    {
        if (_profilePickerOpen) return;
        _profilePickerOpen = true;
        var application = Application.Current;
        Hide();
        MainWindow? next = null;
        try
        {
            var picker = new StartupProfileWindow(_store, this, editActiveProfile: editActiveProfile);
            // another profile opens its own session (library, connections, settings) behind the picker
            if (_store.Profiles is not null)
                picker.PrepareDestinationAsync = async (profileId, cancellationToken) =>
                    next = await App.PrepareProfileSessionAsync(this, profileId, console: false, cancellationToken);
            application.MainWindow = picker;
            picker.ShowDialog();
            if (next is not null)
            {
                await App.CompleteProfileSwitchAsync(this, next);
                return;
            }
            if (await LeaveRemovedProfileAsync(console: false)) return;
            if (_store.Profiles is null && picker.ProfileChanged && !_exitCancellation.IsCancellationRequested)
                await ReloadActiveProfileContextAsync();
            else if (picker.OpenProfileEdited && !_exitCancellation.IsCancellationRequested)
            {
                await _viewModel.RefreshActiveProfileIdentityAsync(_exitCancellation.Token);
                if (_profileIconReady) await RefreshProfileAvatarsAsync();
            }
        }
        finally
        {
            if (next is null && !_allowExit) application.MainWindow = this;
            if (next is null && !_exitCancellation.IsCancellationRequested && !_allowExit)
            {
                if (!IsVisible) Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
            }
            _profilePickerOpen = false;
        }
    }

    private async Task ReloadActiveProfileContextAsync()
    {
        var ct = _exitCancellation.Token;
        _viewModel.SelectedGameCopy = null;
        _viewModel.SelectedGame = null;
        await AppearancePaletteService.LoadAsync(_store);
        await _viewModel.LoadAsync(ct);
        await LoadDesktopSidebarStateAsync(ct);
        await LoadSettingsControlsAsync();
        if (_profileIconReady) await RefreshProfileAvatarsAsync();
    }

    private bool _desktopKeyboardNavigationActive;

    private void MainWindow_PreviewMouseUpForFocus(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) is null)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_desktopKeyboardNavigationActive && Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase)
                ClearNonTextDesktopFocus();
        }));
    }

    private void ClearNonTextDesktopFocus()
    {
        if (Keyboard.FocusedElement is not DependencyObject focused) return;
        if (focused is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox) return;
        if (FocusManager.GetFocusScope(focused) is { } scope && ReferenceEquals(FocusManager.GetFocusedElement(scope), focused))
            FocusManager.SetFocusedElement(scope, null);
        if (ReferenceEquals(FocusManager.GetFocusedElement(this), focused))
            FocusManager.SetFocusedElement(this, null);
        Keyboard.ClearFocus();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        ClearNonTextDesktopFocus();
        UpdateOfferCarouselTimer();
        var storefrontPopupIsActive = Application.Current.Windows.OfType<Window>()
            .Any(window => window != this && window.Owner == this && window.IsVisible && window.IsActive);
        if (!storefrontPopupIsActive) _storefrontView.Deactivate();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (OffersTab.IsSelected) UpdateOffersHeroLayout();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        UpdateAudioAnimations();
        UpdateOfferCarouselTimer();
        if (WindowState == WindowState.Minimized)
        {
            CloseGameHoverPreview();
            StopDesktopMediaStageTrailer();
            ClearDesktopDescription();
        }
        else if (IsVisible)
        {
            SyncDesktopDescriptionVisibility();
            QueueDesktopMediaStageRefresh();
        }
    }

    private void MainPages_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _viewModel is null || _offerCarouselTimer is null) return;
        if (!ReferenceEquals(e.OriginalSource, MainPages)) return;
        CloseGameHoverPreview();
        if (_viewModel.SelectedPageIndex != 0) StopDesktopMediaStageTrailer();
        else QueueDesktopMediaStageRefresh();
        if (_viewModel.SelectedPageIndex == 1 && !_exitCancellation.IsCancellationRequested)
        {
            _ = _viewModel.RefreshActiveProfileIdentityAsync(_exitCancellation.Token);
            if (_profileIconReady) _ = RefreshProfileAvatarsAsync();
        }
        if (!StorefrontsTab.IsSelected && _storefrontView is not null)
            _storefrontView.ReleaseBrowserViews();
        if (OffersTab.IsSelected)
        {
            _ = _viewModel.EnsureOffersLoadedAsync(_exitCancellation.Token);
            _viewModel.RefreshOfferExpiry();
            UpdateOffersHeroLayout();
        }
        ScheduleOfferAdjacentPagePreload();
        if (StorefrontsTab.IsSelected && _storefrontView is not null)
        {
            _storefrontView.ActivatePresentation();
            _ = _storefrontView.EnsureInitialPageAsync();
        }
        if (_viewModel.SelectedPageIndex == 3) UpdateConnectionCardLayout();
        if (_desktopEmulationTab?.IsSelected == true) _ = RefreshDesktopEmulationOverviewAsync();
        UpdateOfferCarouselTimer();
    }

    internal void OffersHero_MouseEnter(object sender, MouseEventArgs e)
    {
        _offerHeroMouseWithin = true;
        UpdateOfferCarouselTimer();
    }

    internal void OffersHero_MouseLeave(object sender, MouseEventArgs e)
    {
        _offerHeroMouseWithin = false;
        UpdateOfferCarouselTimer();
    }

    internal void OffersHero_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _offerHeroKeyboardFocusWithin = true;
        UpdateOfferCarouselTimer();
    }

    internal void OffersHero_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is DependencyObject next && OffersFeaturedCarousel.IsAncestorOf(next)) return;
        _offerHeroKeyboardFocusWithin = false;
        UpdateOfferCarouselTimer();
    }

    private void OfferEditorialViewAllRequested(string kind)
    {
        _viewModel.OfferSearchText = string.Empty;
        _viewModel.SelectedOfferKind = kind;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => OffersCatalogHeading.BringIntoView()));
    }

    private void OffersViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedFeaturedOffer))
        {
            _offerCarouselTimer.Stop();
            _offerCarouselElapsed.Reset();
            ResetOfferCarouselProgress(0d);
            RefreshFeaturedOfferMedia();
            UpdateOfferCarouselTimer();
        }
        if (e.PropertyName == nameof(MainViewModel.HasFeaturedOffers))
            UpdateOffersHeroLayout();
        if (e.PropertyName == nameof(MainViewModel.OfferStoreShelves))
        {
            SyncOfferStoreShelfSubscriptions();
            ScheduleOfferAdjacentPagePreload();
        }
        if (e.PropertyName is nameof(MainViewModel.HasEditorialContent)
            or nameof(MainViewModel.IsOfferListView)
            or nameof(MainViewModel.IsOfferWishlistOpen))
        {
            ScheduleOfferAdjacentPagePreload();
        }
    }

    private void UpdateOffersHeroLayout()
    {
        if (!IsInitialized || _viewModel is null) return;
        var width = OffersContentScroller.ViewportWidth > 0 ? OffersContentScroller.ViewportWidth : OffersContentScroller.ActualWidth;
        if (width > 0)
        {
            width = Math.Min(width, OffersFeaturedCarousel.MaxWidth);
            var sidebar = Math.Clamp(width * 0.288, 226, 345);
            var gutter = _viewModel.CanMoveFeaturedOffers ? Math.Clamp((width - 540) * 0.13, 34, 108) : 0;
            FeaturedPreviousColumn.Width = FeaturedNextColumn.Width = new GridLength(gutter);
            FeaturedDetailsColumn.Width = new GridLength(sidebar);
            var showSideArt = gutter >= 55;
            FeaturedPreviousArtwork.Visibility = FeaturedNextArtwork.Visibility = showSideArt ? Visibility.Visible : Visibility.Collapsed;
            FeaturedPreviousButton.VerticalAlignment = FeaturedNextButton.VerticalAlignment = showSideArt ? VerticalAlignment.Stretch : VerticalAlignment.Center;
            FeaturedPreviousButton.Height = FeaturedNextButton.Height = showSideArt ? double.NaN : 68;
            OffersHero.Height = Math.Clamp((width - sidebar - 2 * gutter) * 0.57, 310, 492);
        }

        UpdateOfferEditorialLayout();
        UpdateOfferCarouselTimer();
    }

    internal void OffersContentScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateOffersHeroLayout();
        ScheduleOfferAdjacentPagePreload(throttled: true);
    }

    internal void OffersContentScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, OffersContentScroller)) return;
        if (e.ViewportWidthChange != 0) UpdateOffersHeroLayout();
        if (e.VerticalChange != 0) UpdateOfferCarouselTimer();
        if (e.VerticalChange != 0 || e.ViewportHeightChange != 0) ScheduleOfferAdjacentPagePreload(throttled: true);
    }

    private void UpdateOfferEditorialLayout()
    {
        if (!IsInitialized || _viewModel is null) return;
        var contentWidth = OffersContentScroller.ViewportWidth > 0
            ? OffersContentScroller.ViewportWidth
            : OffersContentScroller.ActualWidth;
        var compactCardsWidth = contentWidth - 268;
        if (compactCardsWidth <= 0) return;

        const double cardMaximumWidth = 258;
        const double cardRightMargin = 9;
        var columns = Math.Clamp((int)Math.Floor((compactCardsWidth + cardRightMargin) / (cardMaximumWidth + cardRightMargin)), 3, 5);
        _viewModel.SetOfferEditorialLayout(columns);
    }

    private double GetOfferCarouselProgress() =>
        Math.Clamp(_offerCarouselElapsed.Elapsed.TotalMilliseconds / OfferCarouselDuration.TotalMilliseconds, 0d, 1d);

    private void ResetOfferCarouselProgress(double value = 0d)
    {
        BeginAnimation(FeaturedCarouselProgressProperty, null);
        FeaturedCarouselProgress = Math.Clamp(value, 0d, 1d);
    }

    private void UpdateOfferCarouselTimer()
    {
        if (!IsInitialized || _offerCarouselTimer is null || _viewModel is null) return;
        var mayRotate = IsVisible && IsActive && OffersFeaturedCarousel.IsVisible && _viewModel.CanMoveFeaturedOffers
            && OffersContentScroller.VerticalOffset < 24 && !_offerHeroMouseWithin && !_offerHeroKeyboardFocusWithin && SystemParameters.ClientAreaAnimation;
        if (mayRotate)
        {
            if (!_offerCarouselTimer.IsEnabled)
            {
                var remaining = OfferCarouselDuration - _offerCarouselElapsed.Elapsed;
                var startProgress = GetOfferCarouselProgress();
                _offerCarouselTimer.Interval = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
                _offerCarouselElapsed.Start();
                _offerCarouselTimer.Start();
                if (remaining > TimeSpan.Zero)
                    BeginAnimation(FeaturedCarouselProgressProperty, new System.Windows.Media.Animation.DoubleAnimation(startProgress, 1d, remaining));
                else
                    ResetOfferCarouselProgress(1d);
            }
        }
        else
        {
            _offerCarouselTimer.Stop();
            _offerCarouselElapsed.Stop();
            var fallback = !SystemParameters.ClientAreaAnimation || !_viewModel.CanMoveFeaturedOffers
                ? 1d
                : GetOfferCarouselProgress();
            ResetOfferCarouselProgress(fallback);
        }
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        _trayContextMenu = menu;
        menu.ShowImageMargin = true;
        menu.ImageScalingSize = new System.Drawing.Size(32, 32);
        RefreshTrayContextMenu();
        var icon = new Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application, Text = "LaunchLess", ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => BringToFront();
        return icon;
    }

    private void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private Task ExitFromTrayAsync()
    {
        _allowExit = true;
        Close();
        return Task.CompletedTask;
    }

    private void SystemEvents_PowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _viewModel.Downloads.NotifySystemTimeChanged();
                _syncCoordinator.RefreshConnectivity();
                _ = _syncCoordinator.TickAsync();
            }));
    }

    private void SystemEvents_TimeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            TimeZoneInfo.ClearCachedData();
            _viewModel.Downloads.NotifySystemTimeChanged();
        }));
    }

    private void SystemEvents_UserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.Locale)
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TimeZoneInfo.ClearCachedData();
                _viewModel.Downloads.NotifySystemTimeChanged();
            }));
    }

    internal async void AutoSyncToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_loadingSettings)
            await AppDiagnosticsLog.RunSafelyAsync(() => _store.SetPreferenceAsync("sync.enabled", AutoSyncToggle.IsChecked == true ? "true" : "false"), "Settings");
    }

    internal async void SyncIntervalCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_loadingSettings && SyncIntervalCombo.SelectedItem is string hours)
            await AppDiagnosticsLog.RunSafelyAsync(() => _store.SetPreferenceAsync("sync.intervalHours", hours), "Settings");
    }

    internal async void DesktopSidebarContentMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || DesktopSidebarContentModeCombo.SelectedValue is not string mode) return;
        SetDesktopSidebarContentMode(mode);
        try { await _store.SetPreferenceAsync("desktop.sidebarContent", _desktopSidebarContentMode, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage("No se pudo guardar uno de los ajustes."); }
    }

    internal async void LanguageCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || _synchronizingLanguageSelection || LanguageCombo.SelectedValue is not string code) return;
        var previousCode = LocalizationService.CurrentCode;
        LocalizationService.SetLanguage(code);
        try
        {
            await _store.SetPreferenceAsync(LocalizationService.PreferenceKey, LocalizationService.CurrentCode);
        }
        catch (Exception error)
        {
            LocalizationService.SetLanguage(previousCode);
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo guardar el idioma"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => LocalizationService_LanguageChanged(sender, e)));
            return;
        }

        RefreshTaskbarJumpList();
        _viewModel.RefreshLocalizedPresentation();
        if (_desktopEmulationTab?.IsSelected == true) _ = RefreshDesktopEmulationOverviewAsync();
        if (_discordPresence is not null) UpdateDiscordPresenceStatus(_discordPresence.Status);
        RefreshQuickResumeSettingsDescription();
        InitializePortablePresentation();
        RenderDesktopPluginsPanel();
        RefreshFeaturedOfferMedia();
        _storefrontView.RefreshLocalization();
        DesktopSpeedTestView?.RefreshLocalization();
        UpdateOverlayShortcutButton();
        UpdateQuickFiltersToggleAccessibility();
        if (NewsFeedSettingsPanel.IsVisible) RefreshDesktopNewsFeeds();
        if (IsLoaded) RefreshMediaJobsPresentation();
        if (IsLoaded && SettingsCategoryList.SelectedItem is ListBoxItem { Tag: "media" })
        {
            _ = RefreshMediaInventoryAsync();
            UpdateYouTubeKeyStatus();
            _ = UpdateYouTubeConsentStatusAsync();
        }
        if (IsLoaded) SetDesktopSidebarCollapsed(_desktopSidebarCollapsed);
        if (LanguageCombo.SelectedValue as string == LocalizationService.CurrentCode) return;

        _synchronizingLanguageSelection = true;
        try { LanguageCombo.SelectedValue = LocalizationService.CurrentCode; }
        finally { _synchronizingLanguageSelection = false; }
    }

    internal async void StartWithWindowsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || AppDataPaths.IsPortable) return;
        try { StartupRegistryService.SetEnabled(StartWithWindowsToggle.IsChecked == true, StartInTrayToggle.IsChecked == true); }
        catch (Exception error) { DialogService.Show(this, error.Message, "No se pudo cambiar el inicio de Windows", AppDialogButtons.OK, AppDialogKind.Warning); StartWithWindowsToggle.IsChecked = StartupRegistryService.IsEnabled(); }
        await _store.SetPreferenceAsync("startup.enabled", StartWithWindowsToggle.IsChecked == true ? "true" : "false");
    }

    internal async void StartInTrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || AppDataPaths.IsPortable) return;
        await _store.SetPreferenceAsync("startup.tray", StartInTrayToggle.IsChecked == true ? "true" : "false");
        if (StartWithWindowsToggle.IsChecked == true)
            try { StartupRegistryService.SetEnabled(true, StartInTrayToggle.IsChecked == true); }
            catch (Exception error) { DialogService.Show(this, error.Message, "No se pudo actualizar el inicio de Windows", AppDialogButtons.OK, AppDialogKind.Warning); }
    }


    private void OpenRepository_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(ProductIdentity.RepositoryUrl) { UseShellExecute = true });

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ClearLibrarySearch_Click(object sender, RoutedEventArgs e)
    {
        LibrarySearchInput.Clear();
        LibrarySearchInput.Focus();
    }

    private async void DesktopSidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        var collapsed = !_desktopSidebarCollapsed;
        SetDesktopSidebarCollapsed(collapsed);
        await AppDiagnosticsLog.RunSafelyAsync(() => SaveDesktopSidebarCollapsedAsync(collapsed), "DesktopSidebar");
    }

    private async Task SaveDesktopSidebarCollapsedAsync(bool collapsed)
    {
        try { await _store.SetPreferenceAsync("desktop.sidebarCollapsed", collapsed ? "true" : "false", _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage("No se pudo guardar el estado de la barra lateral."); }
    }

    // Dragging the edge of the sidebar switches it between its two widths, never in between: a short pull to the left collapses
    // it, a short pull to the right expands it.
    private const double DesktopSidebarCollapsedWidth = 64, DesktopSidebarExpandedWidth = 240, DesktopSidebarDragThreshold = 24;
    private double _desktopSidebarDragStartX;
    private bool _desktopSidebarDragStartCollapsed;

    private void DesktopSidebarResize_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        CloseGameHoverPreview();
        _desktopSidebarDragStartX = Mouse.GetPosition(this).X;
        _desktopSidebarDragStartCollapsed = _desktopSidebarCollapsed;
    }

    private void DesktopSidebarResize_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        // measured on the window, not on the edge, which jumps when the sidebar switches; going back undoes it
        var pull = Mouse.GetPosition(this).X - _desktopSidebarDragStartX;
        var collapse = DesktopSidebarDragCollapses(_desktopSidebarDragStartCollapsed, pull);
        if (collapse != _desktopSidebarCollapsed) SetDesktopSidebarCollapsed(collapse);
    }

    internal static bool DesktopSidebarDragCollapses(bool startCollapsed, double pull) =>
        startCollapsed ? pull < DesktopSidebarDragThreshold : pull <= -DesktopSidebarDragThreshold;

    private async void DesktopSidebarResize_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_desktopSidebarCollapsed != _desktopSidebarDragStartCollapsed) await SaveDesktopSidebarCollapsedAsync(_desktopSidebarCollapsed);
        }, "Sidebar", cancellationToken: _exitCancellation.Token);

    private async Task LoadDesktopSidebarStateAsync(
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        var collapsedValue = prefetchedPreferences is not null
            ? prefetchedPreferences.GetValueOrDefault("desktop.sidebarCollapsed")
            : await _store.GetPreferenceAsync("desktop.sidebarCollapsed", cancellationToken);
        SetDesktopSidebarCollapsed(string.Equals(collapsedValue, "true", StringComparison.OrdinalIgnoreCase));

        var contentModeValue = prefetchedPreferences is not null
            ? prefetchedPreferences.GetValueOrDefault("desktop.sidebarContent")
            : await _store.GetPreferenceAsync("desktop.sidebarContent", cancellationToken);
        _desktopSidebarContentMode = string.Equals(contentModeValue, "quick", StringComparison.OrdinalIgnoreCase) ? "quick" : "all";
        SetDesktopSidebarContentMode(_desktopSidebarContentMode);
    }

    private void SetDesktopSidebarCollapsed(bool collapsed)
    {
        _desktopSidebarCollapsed = collapsed;
        DesktopMorePopup.IsOpen = false;
        DesktopSidebarColumn.Width = new GridLength(collapsed ? DesktopSidebarCollapsedWidth : DesktopSidebarExpandedWidth);
        DesktopSidebarToggleIcon.Data = System.Windows.Media.Geometry.Parse(collapsed ? "M9,4 L17,12 L9,20" : "M15,4 L7,12 L15,20");
        DesktopSidebarToggleLabel.Text = LocalizationService.Translate(collapsed ? "Expand navigation" : "Collapse navigation");
        System.Windows.Automation.AutomationProperties.SetName(DesktopSidebarToggleButton, DesktopSidebarToggleLabel.Text);

        var items = new List<(Button Button, TextBlock Label)>
        {
            (DesktopSidebarToggleButton, DesktopSidebarToggleLabel), (DesktopLibraryButton, DesktopLibraryLabel), (DesktopOffersButton, DesktopOffersLabel),
            (DesktopStoresButton, DesktopStoresLabel), (DesktopConnectionsButton, DesktopConnectionsLabel), (DesktopEmulationButton, DesktopEmulationLabel),
            (DesktopConsoleButton, DesktopConsoleLabel), (DesktopMoreButton, DesktopMoreLabel), (DesktopAddGameButton, DesktopAddGameLabel)
        };
        foreach (var (button, label) in items)
        {
            label.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            button.HorizontalContentAlignment = collapsed ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            button.Padding = collapsed ? new Thickness(0) : new Thickness(11, 0, 11, 0);
        }
        DesktopMoreChevron.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;

        DesktopDownloadsLabel.Visibility = Visibility.Collapsed;
        DesktopDownloadsButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        DesktopDownloadsButton.Padding = new Thickness(0);
        DesktopDownloadsButton.Width = collapsed ? double.NaN : 48;

        Grid.SetRow(DesktopSidebarSeparator, 0);
        Grid.SetRow(DesktopSidebarToggleButton, 1);
        Grid.SetColumn(DesktopSidebarToggleButton, 0);
        Grid.SetColumnSpan(DesktopSidebarToggleButton, 3);
        Grid.SetRow(DesktopAddGameButton, 2);
        Grid.SetColumn(DesktopAddGameButton, collapsed ? 0 : 2);
        Grid.SetColumnSpan(DesktopAddGameButton, collapsed ? 3 : 1);
        Grid.SetRow(DesktopDownloadsButton, collapsed ? 3 : 2);
        Grid.SetColumn(DesktopDownloadsButton, 0);
        Grid.SetColumnSpan(DesktopDownloadsButton, collapsed ? 3 : 1);
        DesktopSidebarActionSeparator.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SetDesktopSidebarContentMode(_desktopSidebarContentMode);
    }

    private void SetDesktopSidebarContentMode(string? mode)
    {
        _desktopSidebarContentMode = string.Equals(mode, "quick", StringComparison.OrdinalIgnoreCase) ? "quick" : "all";
        var visible = !_desktopSidebarCollapsed;
        DesktopSidebarAllGamesPanel.Visibility = visible && _desktopSidebarContentMode == "all" ? Visibility.Visible : Visibility.Collapsed;
        DesktopSidebarQuickLaunchPanel.Visibility = visible && _desktopSidebarContentMode == "quick" ? Visibility.Visible : Visibility.Collapsed;
        DesktopSidebarCollapsedRecentPanel.Visibility = _desktopSidebarCollapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void DesktopQuickLaunch_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            e.Handled = true;
            if (sender is not FrameworkElement { DataContext: Game game }) return;
            var current = _viewModel.FindLibraryGame(game.Id);
            var copy = current?.Copies
                .OrderByDescending(candidate => candidate.IsInstalled)
                .ThenByDescending(candidate => candidate.LastPlayedAtUtc)
                .FirstOrDefault();
            if (current is null || copy is null)
            {
                var message = LocalizationService.Translate("No available copy");
                _viewModel.SetStatusMessage(message);
                ShowClientOrActionWarning(LocalizationService.TranslateKey("ExternalClientLaunchUnavailableTitle"), message);
                return;
            }
            _viewModel.SelectedGame = current;
            _viewModel.SelectedGameCopy = copy;
            await _viewModel.LaunchGameCommand.ExecuteAsync();
        }, "QuickLaunch", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private void SearchLibrary_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (OffersTab.IsSelected)
        {
            var search = _viewModel.IsOfferWishlistOpen ? OfferWishlistSearchInput : OfferSearchInput;
            search.Focus();
            search.SelectAll();
            return;
        }
        _viewModel.SelectedPageIndex = 0;
        _viewModel.IsLibraryHome = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            LibraryHomeScroll.ScrollToTop();
            LibraryHomeItems.UpdateLayout();
            LibrarySearchInput.Focus();
            LibrarySearchInput.SelectAll();
        }));
    }

    private void RecentGamesScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not System.Windows.Controls.ScrollViewer recent) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && recent.ScrollableWidth > 0)
            recent.ScrollToHorizontalOffset(recent.HorizontalOffset - e.Delta);
        else
            LibraryHomeScroll.ScrollToVerticalOffset(LibraryHomeScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private void UpdateLibraryGameRows()
    {
        _libraryGameRows.Collection = !_viewModel.ShowShelf ? null
            : _viewModel.IsLibraryListView ? _viewModel.Games : _viewModel.GalleryRows;
        ScheduleLibraryCoverPreload();
    }

    private void LibraryHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        const double titleSpacing = 18;
        const double minimumInlineToolbarWidth = 460;
        var minimumInlineHeaderWidth = !_desktopSidebarCollapsed && _desktopFriendsExpanded
            ? LibraryHomeTitle.ActualWidth + titleSpacing + minimumInlineToolbarWidth
            : 940;
        var compact = LibraryHeader.ActualWidth < minimumInlineHeaderWidth;
        Grid.SetColumnSpan(LibraryHomeTitle, compact ? 2 : 1);
        LibraryHomeTitle.Margin = compact ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, titleSpacing, 0);
        Grid.SetRow(LibrarySearchToolbar, compact ? 1 : 0);
        Grid.SetColumn(LibrarySearchToolbar, compact ? 0 : 1);
        Grid.SetColumnSpan(LibrarySearchToolbar, compact ? 2 : 1);
    }

    private void LibraryHomeScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        if (e.ViewportWidthChange != 0) UpdateLibraryGridColumns(e.ViewportWidth);
        if (e.VerticalChange != 0 || e.ViewportHeightChange != 0 || e.ExtentHeightChange != 0)
            ScheduleLibraryCoverPreload(e.OriginalSource as ScrollViewer);
    }

    private void ScheduleLibraryCoverPreload(ScrollViewer? scroll = null)
    {
        if (!_viewModel.IsLibraryHome || _viewModel.Games.Count == 0 || _exitCancellation.IsCancellationRequested) return;
        _coverPreloadCancellation?.Cancel();
        _coverPreloadCancellation?.Dispose();
        var cts = _coverPreloadCancellation = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);

        var games = _viewModel.Games;
        var decodeWidth = _viewModel.IsLibraryListView ? 160 : 480;
        var startIndex = 0;
        if (scroll is { ScrollableHeight: > 0 } && games.Count > 24)
        {
            var ratio = Math.Clamp(scroll.VerticalOffset / Math.Max(1d, scroll.ScrollableHeight), 0d, 1d);
            startIndex = Math.Max(0, (int)Math.Floor(ratio * Math.Max(0, games.Count - 24)));
        }

        var items = new List<(string? Path, int Width)>(24);
        var limit = Math.Min(games.Count, startIndex + 24);
        for (var i = startIndex; i < limit; i++)
        {
            var artwork = games[i].ArtworkSource;
            if (!string.IsNullOrWhiteSpace(artwork)) items.Add((artwork, decodeWidth));
        }
        if (items.Count == 0) return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!cts.IsCancellationRequested)
                _ = PreparedImageCache.PreloadBatchAsync(items, cts.Token);
        }));
    }

    private void UpdateLibraryGridColumns(double width = 0)
    {
        if (width <= 0) width = LibraryHomeItems.Template.FindName("LibraryHomeScroll", LibraryHomeItems) is ScrollViewer scroll ? scroll.ViewportWidth : 0;
        width -= 40; // Horizontal padding on each library row.
        if (width <= 0 || Application.Current.Resources["LibraryGridCoverWidth"] is not double minimumWidth) return;
        var columns = JustifiedCoverPanel.CalculateColumnCount(width, minimumWidth, JustifiedCoverPanel.DefaultItemSpacing);
        _viewModel.SetGalleryColumns(columns);
    }

    private void CoverSizePreferenceChanged(string size)
    {
        ApplyCoverSize(size);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdateLibraryGridColumns()));
    }

    private async void AddGameRequested(object? sender, EventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var dialog = new AddGameWindow(dataRoot: Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Draft is null)
            {
                return;
            }

            await SaveFromDialogAsync(dialog);
        }, "AddGame", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private async void EditGameRequested(object? sender, EventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_viewModel.SelectedGame is null)
            {
                return;
            }

            var credentials = new LaunchLess.Desktop.Services.Metadata.IgdbCredentialStore(_store);
            using var provider = new LaunchLess.Desktop.Services.Metadata.IgdbMetadataProvider(credentials);
            using var images = new LaunchLess.Desktop.Services.Metadata.MetadataImageStore(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
            var metadata = new LaunchLess.Desktop.Services.Metadata.GameMetadataService(_store, provider, images, _libraryOperationGate, credentials, _exitCancellation.Token);
            using var retroHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(18) };
            ConfigureMetadataSources(metadata, retroHttp);
            var editedId = _viewModel.SelectedGame.Id;
            var dialog = new GameEditorWindow(_store, _viewModel.SelectedGame, metadata, _libraryOperationGate, _viewModel.MediaJobs, _viewModel.RetroAchievementsHashIndex) { Owner = this };
            dialog.ShowDialog();
            _viewModel.ResetIgdbCredentialsCache();
            await _viewModel.RefreshAsync(preserveGallery: true);
            if (dialog.OrganizeCopiesRequested)
            {
                new GameGroupManagerWindow(_store, editedId, _libraryOperationGate) { Owner = this }.ShowDialog();
                await _viewModel.ReloadDownloadQueueAsync(_exitCancellation.Token);
                await _viewModel.RefreshAfterGroupChangeAsync();
            }
        }, "EditGame", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private async void DeleteGameRequested(object? sender, EventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_viewModel.SelectedGame is not { } game) return;
            await DeleteUserAddedGameFromUiAsync(game.Id);
        }, "DeleteGame", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private async void CreateSidebarCategory_Click(object sender, RoutedEventArgs e)
    {
        var hiddenCategories = _viewModel.HiddenDefaultSidebarCategories;
        if (hiddenCategories.Count > 0 && sender is FrameworkElement target)
        {
            var menu = new ContextMenu { Padding = new Thickness(1) };
            var create = new MenuItem
            {
                Header = LocalizationService.Translate("Create category"),
                Icon = CreateLibraryContextMenuIcon("Nueva pestaña")
            };
            create.Click += async (_, _) => await CreateSidebarCategoryAsync();
            menu.Items.Add(create);
            menu.Items.Add(new Separator());
            foreach (var hidden in hiddenCategories)
            {
                var restore = new MenuItem
                {
                    Header = $"{LocalizationService.Translate("Mostrar")} {hidden.Name}",
                    Icon = CreateLibraryContextMenuIcon("Mostrar")
                };
                restore.Click += async (_, _) =>
                {
                    try { await _viewModel.RestoreSidebarGroupAsync(hidden.Key); }
                    catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
                };
                menu.Items.Add(restore);
            }
            ApplyCompactSidebarMenuItemStyle(menu);
            target.ContextMenu = menu;
            menu.PlacementTarget = target;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            return;
        }
        await CreateSidebarCategoryAsync();
    }

    private async Task CreateSidebarCategoryAsync()
    {
        var dialog = new CreateCategoryWindow(_store) { Owner = this };
        if (dialog.ShowDialog() == true)
            await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
    }

    private async void ManageGroupsRequested(object? sender, EventArgs e)
    {
        var dialog = new GameGroupManagerWindow(_store, operationGate: _libraryOperationGate) { Owner = this };
        dialog.ShowDialog();
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            await _viewModel.ReloadDownloadQueueAsync(_exitCancellation.Token);
            await _viewModel.RefreshAfterGroupChangeAsync();
        }, "GameGroups", _viewModel.SetStatusMessage, _exitCancellation.Token);
    }

    private async Task SaveFromDialogAsync(AddGameWindow dialog)
    {
        try
        {
            await using var library = await _libraryOperationGate.EnterAsync(_exitCancellation.Token);
            await _viewModel.SaveGameAsync(dialog.Draft!, dialog.GameId, _exitCancellation.Token, dialog.SelectedSteamMetadata, dialog.SelectedSteamMedia);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            DialogService.Show(this, LocalizationService.Translate(exception.Message), LocalizationService.Translate("No se pudo guardar el juego"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }


    private static void ApplyCoverSize(string size)
    {
        var (width, height) = size switch { "small" => (120d, 180d), "large" => (190d, 285d), _ => (154d, 231d) };
        Application.Current.Resources["LibraryCoverWidth"] = width;
        Application.Current.Resources["LibraryCoverHeight"] = height;
        Application.Current.Resources["LibraryGridCoverWidth"] = size switch { "small" => 150d, "large" => 230d, _ => 190d };
    }

    private static void ApplyDensity(string density)
    {
        var compact = density == "compact";
        var resources = Application.Current.Resources;
        resources["LibraryRowPadding"] = compact ? new Thickness(4, 1, 4, 1) : new Thickness(6, 3, 6, 3);
        resources["DesktopSidebarGameMinHeight"] = compact ? 32d : 40d;
        resources["DesktopSidebarArtworkWidth"] = compact ? 20d : 24d;
        resources["DesktopSidebarArtworkHeight"] = compact ? 28d : 34d;
        resources["DesktopSidebarArtworkColumnWidth"] = new GridLength(compact ? 27 : 31);
        resources["DesktopSidebarCategoryMargin"] = compact ? new Thickness(0, 3, 0, 1) : new Thickness(0, 7, 0, 2);
    }

}
