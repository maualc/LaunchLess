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
    private const string RepositoryUrl = "https://github.com/maualc/LaunchLess";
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
    private bool _loadingSettings;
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
    private readonly DispatcherTimer _offerCarouselTimer;
    private readonly Stopwatch _offerCarouselElapsed = new();
    private static readonly TimeSpan OfferCarouselDuration = TimeSpan.FromSeconds(8);
    private bool _offerHeroMouseWithin;
    private bool _offerHeroKeyboardFocusWithin;
    private readonly LibraryBackupService _backupService;
    private readonly SettingsResetService _settingsResetService;
    private readonly IsThereAnyDealCredentialStore _offersCredentials;
    private readonly OffersCatalogService _offersService;
    private readonly LibraryOperationGate _libraryOperationGate = new();
    private readonly StoreAuthenticationCoordinator _storeAuthenticationCoordinator = new();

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
        InitializeComponent();
        SystemParameters.StaticPropertyChanged += SystemParameters_StaticPropertyChanged;
        InitializeDesktopWindowBounds();
        var store = _store = initializedStore;
        _backupService = new LibraryBackupService(store);
        _settingsResetService = new SettingsResetService(store);
        _steamApi = new SteamWebApiClient();
        var steam = new SteamIntegrationService(store, _steamApi);
        var steamCredentials = new SteamCredentialStore(store);
        var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        _offersCredentials = new IsThereAnyDealCredentialStore(dataDirectory);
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
            () => new System.Windows.Interop.WindowInteropHelper(this).Handle, Path.Combine(dataDirectory, "WebProfiles")).RenewSteamAsync(session, _steamApi, ct);
        _viewModel.ReadGogAchievementAccessAsync = ReadGogFriendsAccessAsync;
        _viewModel.ReadEaAchievementAccessAsync = ReadEaFriendsAccessAsync;
        _viewModel.ReadUbisoftAchievementSessionAsync = ReadUbisoftFriendsSessionAsync;
        _syncCoordinator = new SyncCoordinator(store,
            provider => Dispatcher.CheckAccess()
                ? _viewModel.ConnectionCards.Any(card => card.Provider == provider && card.IsConnected && !card.NeedsReconnect)
                : Dispatcher.Invoke(() => _viewModel.ConnectionCards.Any(card => card.Provider == provider && card.IsConnected && !card.NeedsReconnect)),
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
                _viewModel.RefreshOfferExpiry();
                UpdateOfferCarouselTimer();
            }
            await _syncCoordinator.TickAsync();
        };
        _offerCarouselTimer = new DispatcherTimer();
        _offerCarouselTimer.Tick += (_, _) =>
        {
            _offerCarouselTimer.Stop();
            _offerCarouselElapsed.Reset();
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
        InitializeGameHoverPreview();
        InitializeOfferPagePreloading();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.F11) { OpenControllerMode(); e.Handled = true; } };
        InitializeLibraryPresentation();
        Loaded += Window_Loaded;
        Activated += Window_Activated;
        Deactivated += Window_Deactivated;
        SizeChanged += Window_SizeChanged;
        StateChanged += Window_StateChanged;
        Closing += Window_Closing;
        InitializeTrayMemory();
        SessionEndingCancelEventHandler sessionEndingHandler = (_, _) => _allowExit = true;
        if (Application.Current is { } currentApp) currentApp.SessionEnding += sessionEndingHandler;
        Closed += async (_, _) =>
        {
            try
            {
                DisposeTrayMemory();
                if (Application.Current is { } app) app.SessionEnding -= sessionEndingHandler;
                SystemParameters.StaticPropertyChanged -= SystemParameters_StaticPropertyChanged;
                _exitCancellation.Cancel();
                _controllerWindow?.Close();
                _storefrontView.Dispose();
                DesktopSpeedTestView.Dispose();
                _syncTimer.Stop();
                foreach (var card in _viewModel.ConnectionCards) card.CancelOperationStatusAutoClear();
                _offerCarouselTimer.Stop();
                _offerCarouselElapsed.Stop();
                CancelFeaturedOfferMedia();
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
                _viewModel.PropertyChanged -= NewsFeedConfigurationChanged;
                DisposeGameHoverPreview();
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
        StartInConsole = OpenInConsole ?? string.Equals(startupPreferences.GetValueOrDefault("controller.startup"), "true", StringComparison.OrdinalIgnoreCase);
        _closeToTrayOnWindowClose = !string.Equals(startupPreferences.GetValueOrDefault("startup.closeToTray"), "false", StringComparison.OrdinalIgnoreCase);
        SetGameOverlaySettings(
            !string.Equals(startupPreferences.GetValueOrDefault(GameOverlayShortcut.EnabledPreference), "false", StringComparison.OrdinalIgnoreCase),
            GameOverlayShortcut.Parse(startupPreferences.GetValueOrDefault(GameOverlayShortcut.ShortcutPreference)));
        // Chosen from the profile picker or direct loading screen, the desktop stays cloaked until its visible first frame is ready.
        var loadBeforePresenting = DeferStartupPresentation && !StartInConsole;

        // Start friends immediately so network/provider reads overlap with library load and first-frame chrome.
        var startupFriendsTask = loadBeforePresenting
            ? StartFriendsAsync(ct, waitForInitialRefresh: true, DesktopStartupFriendsWaitBudget, startupPreferences)
            : null;

        await _viewModel.LoadForStartupAsync(ct, startupPreferences);
        AppearancePaletteService.LoadFromPreferences(startupPreferences);
        await LoadDesktopAccessibilitySettingsAsync(startupPreferences);
        await LoadDesktopSidebarStateAsync(ct, startupPreferences);
        await ApplyLibraryStartupPreferencesAsync(startupPreferences);
        _profileIconReady = true;
        await RefreshProfileAvatarsAsync();
        ct.ThrowIfCancellationRequested();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, ct);
        _startupReady.TrySetResult();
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
        _ = _syncCoordinator.TickAsync();
        RequestTrayMemoryTrim();
    }

    private async void ViewModel_DownloadSetupRequested(object? sender, DownloadSetupRequestedEventArgs e)
        => await ShowDownloadSetupAsync(e);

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
                _viewModel.Downloads.MaxDownloadBytesPerSecond) { Owner = this };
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
                setup.SetEstimatedSize(null);
                try
                {
                    var estimate = await _viewModel.EstimateDownloadSizeAsync(e.Copy, currentLanguage, next.Token);
                    if (revision == estimateRevision && string.Equals(currentLanguage, setup.SelectedLanguage, StringComparison.OrdinalIgnoreCase))
                        setup.SetEstimatedSize(estimate);
                }
                catch (OperationCanceledException) when (next.IsCancellationRequested) { }
                catch (Exception) when (!_exitCancellation.IsCancellationRequested)
                {
                    if (revision == estimateRevision) setup.SetEstimatedSize(DownloadSizeEstimate.Unknown());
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
                    setup.SelectedOperation, setup.Estimate, _exitCancellation.Token, setup.SelectedPriority, setup.ScheduledForUtc);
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
        var window = new GogAuthenticationWindow { Owner = this };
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
        catch (Exception) { }
    }

    private async Task LoadSettingsControlsAsync(
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null,
        bool chromeAlreadyLoaded = false)
    {
        _loadingSettings = true;
        try
        {
            async Task<string?> ReadPrefAsync(string key) =>
                prefetchedPreferences is not null
                    ? prefetchedPreferences.GetValueOrDefault(key)
                    : await _store.GetPreferenceAsync(key);

            async Task<bool> ReadBoolPrefAsync(string key, bool defaultValue)
            {
                var value = await ReadPrefAsync(key);
                return value is null ? defaultValue : string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }

            if (!chromeAlreadyLoaded) await AppearancePaletteService.LoadAsync(_store);
            RefreshAppearancePalettePanel();
            DesktopHighContrastToggle.IsChecked = AppearancePaletteService.HighContrast;
            if (!chromeAlreadyLoaded)
            {
                _desktopTextScale = int.TryParse(await ReadPrefAsync("desktop.accessibility.textScale"), out var desktopScale) && desktopScale is 125 or 150 ? desktopScale : 100;
                _desktopBoldText = await ReadBoolPrefAsync("desktop.accessibility.boldText", false);
                _desktopStrongFocus = await ReadBoolPrefAsync("desktop.accessibility.strongFocus", false);
                SelectComboItemByTag(DesktopTextScaleCombo, _desktopTextScale.ToString(CultureInfo.InvariantCulture));
                DesktopBoldTextToggle.IsChecked = _desktopBoldText;
                DesktopStrongFocusToggle.IsChecked = _desktopStrongFocus;
            }
            var savedPresentations = await ReadPrefAsync("library.presentation.saved");
            try
            {
                _savedLibraryPresentations.Clear();
                var loadedPresentations = JsonSerializer.Deserialize<List<LibraryPresentationPreset>>(savedPresentations ?? "[]") ?? [];
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in loadedPresentations)
                {
                    if (string.IsNullOrWhiteSpace(item.Id) || item.Name is null || item.Name.Trim().Length is < 1 or > 40
                        || !seenIds.Add(item.Id) || !seenNames.Add(item.Name.Trim())) continue;
                    _savedLibraryPresentations.Add(item with
                    {
                        Name = item.Name.Trim(),
                        CoverSize = item.CoverSize is "small" or "large" ? item.CoverSize : "medium",
                        Density = item.Density == "compact" ? "compact" : "comfortable",
                        ImageFit = item.ImageFit == "cover" ? "cover" : "contain"
                    });
                }
            }
            catch (JsonException) { _savedLibraryPresentations.Clear(); }
            SavedLibraryPresentationCombo.ItemsSource = null;
            SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
            var activePresentation = await ReadPrefAsync("library.presentation.active") ?? "actual";
            if (activePresentation.StartsWith("user:", StringComparison.Ordinal))
                SavedLibraryPresentationCombo.SelectedItem = _savedLibraryPresentations.FirstOrDefault(item => item.Id == activePresentation[5..]);
            else SelectComboItemByTag(LibraryPresentationPresetCombo, activePresentation);
            if (!chromeAlreadyLoaded)
            {
                var savedHomeStart = await ReadPrefAsync("library.homeStart");
                _libraryHomeStart = savedHomeStart is "recent" or "favorites" or "installed" or "all" ? savedHomeStart : "home";
                var savedViewOnOpen = await ReadPrefAsync("library.viewOnOpen");
                _libraryViewOnOpen = savedViewOnOpen is "grid" or "list" ? savedViewOnOpen : "remember";
                _rememberLibraryFilters = await ReadBoolPrefAsync("library.rememberFilters", false);
                _rememberLibrarySearch = await ReadBoolPrefAsync("library.rememberSearch", false);
            }
            SelectComboItemByTag(LibraryHomeStartCombo, _libraryHomeStart);
            SelectComboItemByTag(LibraryViewOnOpenCombo, _libraryViewOnOpen);
            LibraryRememberFiltersToggle.IsChecked = _rememberLibraryFilters;
            LibraryRememberSearchToggle.IsChecked = _rememberLibrarySearch;
            _syncCoordinator.IsPaused = string.Equals(await ReadPrefAsync("sync.paused"), "true", StringComparison.OrdinalIgnoreCase);
            SyncPauseToggle.IsChecked = _syncCoordinator.IsPaused;
            AutoSyncToggle.IsChecked = !string.Equals(await ReadPrefAsync("sync.enabled"), "false", StringComparison.OrdinalIgnoreCase);
            SyncIntervalCombo.SelectedItem = await ReadPrefAsync("sync.intervalHours") ?? "4";
            var savedLanguage = await ReadPrefAsync(LocalizationService.PreferenceKey);
            LanguageCombo.SelectedValue = LocalizationService.NormalizeCode(savedLanguage ?? LocalizationService.CurrentCode);
            StartWithWindowsToggle.IsChecked = StartupRegistryService.IsEnabled();
            StartInTrayToggle.IsChecked = string.Equals(await ReadPrefAsync("startup.tray"), "true", StringComparison.OrdinalIgnoreCase);
            _closeToTrayOnWindowClose = !string.Equals(await ReadPrefAsync("startup.closeToTray"), "false", StringComparison.OrdinalIgnoreCase);
            CloseToTrayToggle.IsChecked = _closeToTrayOnWindowClose;
            if (!chromeAlreadyLoaded)
            {
                var sidebarContentMode = await ReadPrefAsync("desktop.sidebarContent");
                _desktopSidebarContentMode = string.Equals(sidebarContentMode, "quick", StringComparison.OrdinalIgnoreCase) ? "quick" : "all";
                SetDesktopSidebarContentMode(_desktopSidebarContentMode);
            }
            DesktopSidebarContentModeCombo.SelectedValue = _desktopSidebarContentMode;

            InstallFolderInput.Text = await ReadPrefAsync("downloads.installRoot")
                ?? Services.Downloads.DownloadQueueManager.DefaultInstallRoot;
            MediaFolderInput.Text = await MediaStorageSettings.GetRootAsync(_store, _exitCancellation.Token);
            var mediaPolicy = await _viewModel.MediaPolicy.LoadAsync(_exitCancellation.Token);
            _viewModel.MediaJobs.SetPauseHeavyWorkWhileGameRuns(mediaPolicy.PauseHeavyWorkWhileGameRuns);
            RefreshMediaJobsPresentation();
            GogContentLanguageCombo.ItemsSource = DownloadContentLanguage.SupportedCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray();
            GogContentLanguageCombo.SelectedItem = DownloadContentLanguage.RequireSupported(
                await ReadPrefAsync("downloads.language") ?? DownloadContentLanguage.DefaultCode);

            ConsoleStartupToggle.IsChecked = string.Equals(await ReadPrefAsync("controller.startup"), "true", StringComparison.OrdinalIgnoreCase);
            var labels = await ReadPrefAsync("controller.labels");
            SelectComboItemByTag(ControllerLabelsCombo, string.IsNullOrWhiteSpace(labels) ? "automatic" : labels);
            _consoleAccessibilitySettings = await ConsoleAccessibilitySettings.LoadAsync(_store);
            SelectComboItemByTag(NavigationRepeatCombo, ConsoleAccessibilitySettings.RepeatValue(_consoleAccessibilitySettings.NavigationRepeat));
            SelectComboItemByTag(ConsoleTextScaleCombo, _consoleAccessibilitySettings.TextScale.ToString(CultureInfo.InvariantCulture));
            SelectComboItemByTag(ConsoleFocusStyleCombo, ConsoleAccessibilitySettings.FocusStyleValue(_consoleAccessibilitySettings.FocusStyle));
            SelectComboItemByTag(ConsoleFocusColorCombo, ConsoleAccessibilitySettings.FocusColorValue(_consoleAccessibilitySettings.FocusColor));
            ConsoleBoldTextToggle.IsChecked = _consoleAccessibilitySettings.BoldText;
            ConsoleHighContrastToggle.IsChecked = _consoleAccessibilitySettings.HighContrast;
            ConsoleStrongFocusToggle.IsChecked = _consoleAccessibilitySettings.StrongFocus;
            ConsoleFocusTransitionToggle.IsChecked = _consoleAccessibilitySettings.FocusTransition;
            ConsoleFocusCoverZoomToggle.IsChecked = _consoleAccessibilitySettings.FocusCoverZoom;
            ConsoleAnimateBackgroundToggle.IsChecked = _consoleAccessibilitySettings.AnimateBackground;
            ConsoleEntryAnimationToggle.IsChecked = _consoleAccessibilitySettings.EntryAnimation;
            ConsoleReducedMotionToggle.IsChecked = string.Equals(await ReadPrefAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);

            LaunchAudioReadinessToggle.IsChecked = await ReadBoolPrefAsync(GameLaunchService.AudioReadinessPreference, true);
            SetGameOverlaySettings(await ReadBoolPrefAsync(GameOverlayShortcut.EnabledPreference, true),
                GameOverlayShortcut.Parse(await ReadPrefAsync(GameOverlayShortcut.ShortcutPreference)));
            await LoadNotificationSettingsControlsAsync();
            lock (_downloadNotificationGate)
            {
                foreach (var job in _viewModel.Downloads.Jobs)
                    _downloadNotificationStates[job.Id] = job.State;
            }
            SettingsCategoryList.SelectedIndex = 0;
            UpdateSettingsCategoryPage();
            _libraryPresentationSettingsReady = true;
            if (!chromeAlreadyLoaded)
            {
                await ApplyLibraryStartupPreferencesAsync();
                ApplyDesktopAccessibility();
            }
        }
        finally { _loadingSettings = false; }
    }

    private void SettingsCategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSettingsCategoryPage();

    private void SystemParameters_StaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not ("HighContrast" or "WindowGlassColor")) return;
        Dispatcher.BeginInvoke(new Action(AppearancePaletteService.Refresh));
    }

    private void UpdateSettingsCategoryPage()
    {
        if (SettingsCategoryPages is null || SettingsCategoryList?.SelectedItem is not ListBoxItem { Tag: string selectedTag }) return;
        foreach (var page in SettingsCategoryPages.Children.OfType<FrameworkElement>())
            page.Visibility = string.Equals(page.Tag as string, selectedTag, StringComparison.Ordinal)
                ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll?.ScrollToTop();
        if (selectedTag != "speedtest") DesktopSpeedTestView?.CancelActiveTest();
        if (selectedTag == "storage") _ = RefreshStorageInventoryAsync();
        else if (selectedTag == "media") _ = RefreshMediaInventoryAsync();
    }

    private void MediaPolicy_Changed(MediaSettingsSnapshot settings) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (!IsLoaded) return;
        if (_mediaGalleryService is not null && settings.Images.NetworkMode == MediaNetworkMode.OnSelection)
            StartSteamArtworkTimer();
        RefreshFeaturedOfferMedia(force: true);
    }));

    private void MediaJobs_JobsChanged() => Dispatcher.BeginInvoke(new Action(RefreshMediaJobsPresentation));

    private void RefreshMediaJobsPresentation()
    {
        if (!IsLoaded) return;
        var jobs = _viewModel.MediaJobs.GetJobs();
        MediaJobsList.ItemsSource = jobs;
        MediaJobsEmptyText.Visibility = jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ClearMediaCache_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kindName } || !Enum.TryParse<GameMediaKind>(kindName, out var kind)) return;
        try
        {
            var service = new MediaStorageInventoryService(_store);
            var preview = await service.PreviewCleanupAsync(kind, _exitCancellation.Token);
            if (preview.AssetCount == 0)
            {
                _viewModel.SetStatusMessage(LocalizationService.TranslateKey("MediaCleanupNothing"));
                return;
            }
            var name = LocalizationService.TranslateKey(kind switch
            {
                GameMediaKind.PromotionalScreenshot => "MediaImagesTitle",
                GameMediaKind.Trailer => "MediaTrailersTitle",
                _ => "MediaMusicTitle"
            });
            var message = LocalizationService.FormatKey("MediaCleanupConfirm", name, preview.AssetCount,
                FormatMediaBytes(preview.BytesToFree), preview.ProtectedAssetsKept);
            if (!DialogService.Confirm(this, message, LocalizationService.TranslateKey("MediaCleanupTitle"),
                LocalizationService.TranslateKey("MediaCleanupAction"))) return;
            var result = await service.ClearCachedContentAsync(kind, _exitCancellation.Token);
            _viewModel.SetStatusMessage(LocalizationService.FormatKey("MediaCleanupResult", result.AssetsCleared,
                FormatMediaBytes(result.BytesFreed), result.FilesRetainedAfterError));
            await RefreshMediaInventoryAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.TranslateKey("MediaCleanupError"),
                AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async void RefreshMediaUsage_Click(object sender, RoutedEventArgs e) => await RefreshMediaInventoryAsync();

    private async void CancelMediaJob_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) await _viewModel.MediaJobs.CancelAsync(id, _exitCancellation.Token);
    }

    private async void RetryMediaJob_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        try { await _viewModel.MediaJobs.RetryAsync(id, _exitCancellation.Token); }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.TranslateKey("MediaSettingsSaveError"),
                AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async Task RefreshMediaInventoryAsync()
    {
        if (_exitCancellation.IsCancellationRequested || !IsLoaded) return;
        MediaStorageUsageText.Text = LocalizationService.TranslateKey("MediaStorageLoading");
        try
        {
            var usage = await new MediaStorageInventoryService(_store).GetUsageAsync(_exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested) return;
            var summary = LocalizationService.FormatKey("MediaStorageUsageSummary", usage.ActiveRoot,
                FormatMediaBytes(usage.ActiveRootUsedBytes), FormatMediaBytes(usage.ActiveRootLimitBytes),
                FormatMediaBytes(usage.ActiveRootAvailableBytes), FormatMediaBytes(usage.AllKnownRootsUsedBytes));
            var imageBytes = usage.Roots.Sum(root => root.OriginalBytesByKind.GetValueOrDefault(GameMediaKind.PromotionalScreenshot));
            var trailerBytes = usage.Roots.Sum(root => root.OriginalBytesByKind.GetValueOrDefault(GameMediaKind.Trailer));
            MediaStorageUsageText.Text = summary + Environment.NewLine + LocalizationService.FormatKey("MediaStorageUsageByType",
                FormatMediaBytes(imageBytes), FormatMediaBytes(trailerBytes));
            if (usage.InaccessibleRoots.Count > 0)
                MediaStorageUsageText.Text += Environment.NewLine + LocalizationService.FormatKey("MediaStorageInaccessible", usage.InaccessibleRoots.Count);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            MediaStorageUsageText.Text = LocalizationService.TranslateKey("MediaStorageUnavailable");
        }
    }

    private static string FormatMediaBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private static void SelectComboItemByTag(ComboBox comboBox, string tag)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (!string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase)) continue;
            comboBox.SelectedItem = item;
            return;
        }
    }

    private async void LibraryPresentationPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || LibraryPresentationPresetCombo.SelectedItem is not ComboBoxItem { Tag: string preset } || preset == "custom") return;
        _applyingLibraryPresentation = true;
        try
        {
            switch (preset)
            {
                case "minimalist":
                    _viewModel.CoverSizePreference = "large"; _viewModel.DensityPreference = "comfortable";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = false; _viewModel.ShowCardPlaytime = false;
                    _viewModel.ShowInstalledBadge = false; _viewModel.ShowFavoriteBadge = false; break;
                case "collector":
                    _viewModel.CoverSizePreference = "medium"; _viewModel.DensityPreference = "comfortable";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = true; _viewModel.ShowCardPlaytime = true;
                    _viewModel.ShowInstalledBadge = true; _viewModel.ShowFavoriteBadge = true; break;
                case "compact":
                    _viewModel.CoverSizePreference = "small"; _viewModel.DensityPreference = "compact";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = true; _viewModel.ShowCardPlaytime = false;
                    _viewModel.ShowInstalledBadge = true; _viewModel.ShowFavoriteBadge = true; break;
                default:
                    _viewModel.CoverSizePreference = "medium"; _viewModel.DensityPreference = "comfortable";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = true; _viewModel.ShowCardPlaytime = false;
                    _viewModel.ShowInstalledBadge = true; _viewModel.ShowFavoriteBadge = true; break;
            }
            await _store.SetPreferenceAsync("library.presentation.active", preset);
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); }
        finally { _applyingLibraryPresentation = false; }
    }

    private void LibraryPresentation_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsLibraryListView) or nameof(MainViewModel.ShowShelf)) UpdateLibraryGameRows();
        if (!_libraryPresentationSettingsReady || _loadingSettings || _applyingLibraryPresentation) return;
        if (e.PropertyName is not (nameof(MainViewModel.CoverSizePreference) or nameof(MainViewModel.DensityPreference) or nameof(MainViewModel.CoverImageFit)
            or nameof(MainViewModel.ShowCardTitles) or nameof(MainViewModel.ShowCardStores) or nameof(MainViewModel.ShowCardPlaytime)
            or nameof(MainViewModel.ShowInstalledBadge) or nameof(MainViewModel.ShowFavoriteBadge))) return;
        SelectComboItemByTag(LibraryPresentationPresetCombo, "custom");
        _ = _store.SetPreferenceAsync("library.presentation.active", "custom");
    }

    private async void LibraryPersistence_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        try
        {
            if (ReferenceEquals(sender, LibraryHomeStartCombo)
                && LibraryHomeStartCombo.SelectedItem is ComboBoxItem { Tag: string start })
            {
                _libraryHomeStart = start is "recent" or "favorites" or "installed" or "all" ? start : "home";
                await _store.SetPreferenceAsync("library.homeStart", _libraryHomeStart);
            }
            else if (ReferenceEquals(sender, LibraryViewOnOpenCombo)
                && LibraryViewOnOpenCombo.SelectedItem is ComboBoxItem { Tag: string view })
            {
                _libraryViewOnOpen = view is "grid" or "list" ? view : "remember";
                await _store.SetPreferenceAsync("library.viewOnOpen", _libraryViewOnOpen);
                if (_libraryViewOnOpen == "grid") _viewModel.IsLibraryListView = false;
                else if (_libraryViewOnOpen == "list") _viewModel.IsLibraryListView = true;
            }
            else if (ReferenceEquals(sender, LibraryRememberFiltersToggle))
            {
                _rememberLibraryFilters = LibraryRememberFiltersToggle.IsChecked == true;
                await _store.SetPreferenceAsync("library.rememberFilters", _rememberLibraryFilters ? "true" : "false");
            }
            else if (ReferenceEquals(sender, LibraryRememberSearchToggle))
            {
                _rememberLibrarySearch = LibraryRememberSearchToggle.IsChecked == true;
                await _store.SetPreferenceAsync("library.rememberSearch", _rememberLibrarySearch ? "true" : "false");
            }
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); }
    }

    private async void SavedLibraryPresentation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || SavedLibraryPresentationCombo.SelectedItem is not LibraryPresentationPreset preset) return;
        _applyingLibraryPresentation = true;
        try
        {
            _viewModel.CoverSizePreference = preset.CoverSize;
            _viewModel.DensityPreference = preset.Density;
            _viewModel.CoverImageFit = preset.ImageFit;
            _viewModel.ShowCardTitles = preset.ShowTitles;
            _viewModel.ShowCardStores = preset.ShowStores;
            _viewModel.ShowCardPlaytime = preset.ShowPlaytime;
            _viewModel.ShowInstalledBadge = preset.ShowInstalled;
            _viewModel.ShowFavoriteBadge = preset.ShowFavorite;
            SelectComboItemByTag(LibraryPresentationPresetCombo, "custom");
            await _store.SetPreferenceAsync("library.presentation.active", "user:" + preset.Id);
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); }
        finally { _applyingLibraryPresentation = false; }
    }

    private async void SaveLibraryPresentation_Click(object sender, RoutedEventArgs e)
    {
        var prompted = DialogService.PromptText(this, "Escribe un nombre para la presentación.", "Guardar presentación", LocalizationService.Translate("Mi presentación"), maxLength: 40);
        if (prompted is null) return;
        var name = prompted.Trim();
        if (name.Length is < 1 or > 40) { _viewModel.SetStatusMessage(LocalizationService.Translate("El nombre debe tener entre 1 y 40 caracteres.")); return; }
        if (_savedLibraryPresentations.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
        { _viewModel.SetStatusMessage(LocalizationService.Translate("Ya existe una presentación con ese nombre.")); return; }
        var preset = CaptureLibraryPresentation(Guid.NewGuid().ToString("N"), name);
        _savedLibraryPresentations.Add(preset);
        if (!await SaveLibraryPresentationsAsync()) { _savedLibraryPresentations.Remove(preset); return; }
        SavedLibraryPresentationCombo.ItemsSource = null;
        SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
        SavedLibraryPresentationCombo.SelectedItem = preset;
    }

    private async void RenameLibraryPresentation_Click(object sender, RoutedEventArgs e)
    {
        if (SavedLibraryPresentationCombo.SelectedItem is not LibraryPresentationPreset preset) return;
        var prompted = DialogService.PromptText(this, "Escribe un nombre para la presentación.", "Cambiar nombre", preset.Name, maxLength: 40);
        if (prompted is null) return;
        var name = prompted.Trim();
        if (name.Length is < 1 or > 40) { _viewModel.SetStatusMessage(LocalizationService.Translate("El nombre debe tener entre 1 y 40 caracteres.")); return; }
        if (_savedLibraryPresentations.Any(item => item.Id != preset.Id && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
        { _viewModel.SetStatusMessage(LocalizationService.Translate("Ya existe una presentación con ese nombre.")); return; }
        var index = _savedLibraryPresentations.FindIndex(item => item.Id == preset.Id);
        _savedLibraryPresentations[index] = preset with { Name = name };
        if (!await SaveLibraryPresentationsAsync()) { _savedLibraryPresentations[index] = preset; return; }
        SavedLibraryPresentationCombo.ItemsSource = null;
        SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
        SavedLibraryPresentationCombo.SelectedItem = _savedLibraryPresentations[index];
    }

    private async void DeleteLibraryPresentation_Click(object sender, RoutedEventArgs e)
    {
        if (SavedLibraryPresentationCombo.SelectedItem is not LibraryPresentationPreset preset) return;
        if (!DialogService.Confirm(this, LocalizationService.Format("¿Eliminar la presentación {0}?", preset.Name), "Eliminar presentación", "Eliminar")) return;
        var index = _savedLibraryPresentations.FindIndex(item => item.Id == preset.Id);
        _savedLibraryPresentations.RemoveAt(index);
        if (!await SaveLibraryPresentationsAsync()) { _savedLibraryPresentations.Insert(index, preset); return; }
        SavedLibraryPresentationCombo.ItemsSource = null;
        SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
        SavedLibraryPresentationCombo.SelectedItem = null;
        if (await _store.GetPreferenceAsync("library.presentation.active") == "user:" + preset.Id)
            await _store.SetPreferenceAsync("library.presentation.active", "custom");
    }

    private LibraryPresentationPreset CaptureLibraryPresentation(string id, string name) => new(
        id, name, _viewModel.CoverSizePreference, _viewModel.DensityPreference, _viewModel.CoverImageFit,
        _viewModel.ShowCardTitles, _viewModel.ShowCardStores, _viewModel.ShowCardPlaytime, _viewModel.ShowInstalledBadge, _viewModel.ShowFavoriteBadge);

    private async Task<bool> SaveLibraryPresentationsAsync()
    {
        try { await _store.SetPreferenceAsync("library.presentation.saved", JsonSerializer.Serialize(_savedLibraryPresentations)); return true; }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); return false; }
    }

    private async void DesktopHighContrast_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        try { await AppearancePaletteService.SetHighContrastAsync(_store, DesktopHighContrastToggle.IsChecked == true); }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message));
            DesktopHighContrastToggle.IsChecked = AppearancePaletteService.HighContrast;
        }
    }

    private async void DesktopAccessibility_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || _loadingDesktopAccessibility || !IsLoaded) return;
        string key;
        string value;
        if (ReferenceEquals(sender, DesktopTextScaleCombo))
        {
            if (DesktopTextScaleCombo.SelectedItem is not ComboBoxItem { Tag: string scaleValue }) return;
            _desktopTextScale = int.TryParse(scaleValue, out var parsed) && parsed is 125 or 150 ? parsed : 100;
            key = "desktop.accessibility.textScale";
            value = _desktopTextScale.ToString(CultureInfo.InvariantCulture);
        }
        else if (ReferenceEquals(sender, DesktopBoldTextToggle)) { _desktopBoldText = DesktopBoldTextToggle.IsChecked == true; key = "desktop.accessibility.boldText"; value = _desktopBoldText ? "true" : "false"; }
        else if (ReferenceEquals(sender, DesktopStrongFocusToggle)) { _desktopStrongFocus = DesktopStrongFocusToggle.IsChecked == true; key = "desktop.accessibility.strongFocus"; value = _desktopStrongFocus ? "true" : "false"; }
        else return;
        try
        {
            await _store.SetPreferenceAsync(key, value);
            ApplyDesktopAccessibility();
        }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message));
            await LoadDesktopAccessibilitySettingsAsync();
        }
    }

    private async Task LoadDesktopAccessibilitySettingsAsync(IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        _loadingDesktopAccessibility = true;
        try
        {
            async Task<string?> ReadPrefAsync(string key) =>
                prefetchedPreferences is not null
                    ? prefetchedPreferences.GetValueOrDefault(key)
                    : await _store.GetPreferenceAsync(key);

            _desktopTextScale = int.TryParse(await ReadPrefAsync("desktop.accessibility.textScale"), out var scale) && scale is 125 or 150 ? scale : 100;
            _desktopBoldText = string.Equals(await ReadPrefAsync("desktop.accessibility.boldText"), "true", StringComparison.OrdinalIgnoreCase);
            _desktopStrongFocus = string.Equals(await ReadPrefAsync("desktop.accessibility.strongFocus"), "true", StringComparison.OrdinalIgnoreCase);
            SelectComboItemByTag(DesktopTextScaleCombo, _desktopTextScale.ToString(CultureInfo.InvariantCulture));
            DesktopBoldTextToggle.IsChecked = _desktopBoldText;
            DesktopStrongFocusToggle.IsChecked = _desktopStrongFocus;
        }
        finally { _loadingDesktopAccessibility = false; }
        ApplyDesktopAccessibility();
    }

    private void ApplyDesktopAccessibility()
    {
        if (!IsInitialized) return;
        DesktopAccessibilityService.Apply(this, _desktopTextScale, _desktopBoldText, _desktopStrongFocus);
        UpdateOfferCarouselTimer();
    }

    private async Task<bool> ReadBooleanPreferenceAsync(string key, bool defaultValue)
    {
        var value = await _store.GetPreferenceAsync(key);
        return value is null ? defaultValue : string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ApplyLibraryStartupPreferencesAsync(IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        async Task<string?> ReadPrefAsync(string key) =>
            prefetchedPreferences is not null
                ? prefetchedPreferences.GetValueOrDefault(key)
                : await _store.GetPreferenceAsync(key);

        if (prefetchedPreferences is not null)
        {
            var savedHomeStart = prefetchedPreferences.GetValueOrDefault("library.homeStart");
            _libraryHomeStart = savedHomeStart is "recent" or "favorites" or "installed" or "all" ? savedHomeStart : "home";
            var savedViewOnOpen = prefetchedPreferences.GetValueOrDefault("library.viewOnOpen");
            _libraryViewOnOpen = savedViewOnOpen is "grid" or "list" ? savedViewOnOpen : "remember";
            _rememberLibraryFilters = string.Equals(prefetchedPreferences.GetValueOrDefault("library.rememberFilters"), "true", StringComparison.OrdinalIgnoreCase);
            _rememberLibrarySearch = string.Equals(prefetchedPreferences.GetValueOrDefault("library.rememberSearch"), "true", StringComparison.OrdinalIgnoreCase);
        }

        if (_libraryViewOnOpen == "grid") _viewModel.IsLibraryListView = false;
        else if (_libraryViewOnOpen == "list") _viewModel.IsLibraryListView = true;
        if (!_viewModel.IsLibraryHome) return;
        var destination = _libraryHomeStart switch { "recent" => "recent", "favorites" => "favorites", "installed" => "installed", "all" => "all", _ => "all" };
        _viewModel.SelectedFilter = destination;
        _viewModel.IsLibraryHome = true;
        if (_rememberLibraryFilters)
        {
            var savedFilter = await ReadPrefAsync("library.lastFilter");
            if (!_viewModel.IsLibraryHome) return;
            if (_viewModel.Filters.Any(option => option.Id == savedFilter)) _viewModel.SelectedFilter = savedFilter!;
            var savedCollection = await ReadPrefAsync("library.lastCollection");
            if (!_viewModel.IsLibraryHome) return;
            if (_viewModel.CollectionFilters.Any(option => option.Id == savedCollection)) _viewModel.SelectedCollection = savedCollection!;
        }
        if (_rememberLibrarySearch)
        {
            var savedSearch = await ReadPrefAsync("library.lastSearch") ?? string.Empty;
            if (!_viewModel.IsLibraryHome) return;
            _viewModel.SearchText = savedSearch;
        }
    }

    private async Task SaveLibraryStartupStateAsync()
    {
        if (_rememberLibraryFilters)
        {
            await _store.SetPreferenceAsync("library.lastFilter", _viewModel.SelectedFilter);
            await _store.SetPreferenceAsync("library.lastCollection", _viewModel.SelectedCollection);
        }
        if (_rememberLibrarySearch) await _store.SetPreferenceAsync("library.lastSearch", _viewModel.SearchText);
    }

    private async Task SaveSettingPreferenceAsync(string key, string value)
    {
        try { await _store.SetPreferenceAsync(key, value, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage("No se pudo guardar uno de los ajustes."); }
    }

    private async void CloseToTrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        _closeToTrayOnWindowClose = CloseToTrayToggle.IsChecked == true;
        await SaveSettingPreferenceAsync("startup.closeToTray", _closeToTrayOnWindowClose ? "true" : "false");
    }

    private async void SyncPauseToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        _syncCoordinator.IsPaused = SyncPauseToggle.IsChecked == true;
        await SaveSettingPreferenceAsync("sync.paused", _syncCoordinator.IsPaused ? "true" : "false");
    }

    private async void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _syncCoordinator.SyncNowAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo completar la sincronización: {0}", LocalizationService.Translate(error.Message)));
        }
    }

    private void ManageConnections_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedPageIndex = 3;

    private void OpenDownloads_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedPageIndex = 6;

    private async void ChangeInstallRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = LocalizationService.Translate("Choose the default folder for managed installs.")
        };
        try
        {
            if (Directory.Exists(InstallFolderInput.Text)) dialog.InitialDirectory = InstallFolderInput.Text;
            if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
            var selectedPath = Path.GetFullPath(dialog.FolderName);
            InstallFolderInput.Text = selectedPath;
            await SaveSettingPreferenceAsync("downloads.installRoot", selectedPath);
            await RefreshStorageInventoryAsync();
        }
        catch (Exception error)
        {
            DialogService.Show(this, error.Message, LocalizationService.Translate("Could not change folder"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async void ChangeMediaRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = MediaFolderDescription.Text
        };
        try
        {
            if (Directory.Exists(MediaFolderInput.Text)) dialog.InitialDirectory = MediaFolderInput.Text;
            if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
            await MediaStorageSettings.SetRootAsync(_store, dialog.FolderName, _exitCancellation.Token);
            MediaFolderInput.Text = await MediaStorageSettings.GetRootAsync(_store, _exitCancellation.Token);
            await RefreshMediaInventoryAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, error.Message, LocalizationService.Translate("Could not change folder"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async void CopyExistingMedia_Click(object sender, RoutedEventArgs e)
    {
        if (!DialogService.Confirm(this,
            "Se copiarán los medios gestionados disponibles a la carpeta seleccionada y se actualizarán sus referencias. Los archivos anteriores permanecerán para recuperación y la copia puede ocupar espacio adicional. ¿Continuar?",
            "Copiar medios existentes", "Copiar medios")) return;
        CopyExistingMediaButton.IsEnabled = false; ChangeMediaRootButton.IsEnabled = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _mediaRelocationCancellation = cancellation;
        CancelMediaCopyButton.Visibility = Visibility.Visible; CancelMediaCopyButton.IsEnabled = true;
        MediaRelocationStatus.Visibility = Visibility.Visible;
        MediaRelocationStatus.Text = LocalizationService.Translate("Copiando medios existentes…");
        try
        {
            _viewModel.MediaJobs.CancelAllNetworkWork();
            await using var lease = await EnterBackupMaintenanceAsync(cancellation.Token);
            var result = await new MediaRelocationService(_store).CopyExistingAsync(cancellation.Token);
            MediaRelocationStatus.Text = LocalizationService.Format("Copiados: {0} · Ya estaban en la carpeta: {1} · No disponibles: {2}",
                result.Copied, result.AlreadyInFolder, result.Unavailable);
            if (result.PreviousFolders.Count > 0)
                MediaRelocationStatus.Text += Environment.NewLine + LocalizationService.Translate("Archivos anteriores conservados en:")
                    + " " + string.Join("; ", result.PreviousFolders);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            MediaRelocationStatus.Text = LocalizationService.Translate("Copia cancelada; se conservan las referencias anteriores.");
        }
        catch (Exception error)
        {
            MediaRelocationStatus.Text = LocalizationService.Translate("No se pudieron copiar los medios; las referencias anteriores se conservan.");
            DialogService.Show(this, error.Message, LocalizationService.Translate("No se pudieron copiar los medios"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
        finally
        {
            _mediaRelocationCancellation = null;
            CancelMediaCopyButton.Visibility = Visibility.Collapsed;
            CopyExistingMediaButton.IsEnabled = true; ChangeMediaRootButton.IsEnabled = true;
        }
    }

    private void CancelMediaCopy_Click(object sender, RoutedEventArgs e)
    {
        CancelMediaCopyButton.IsEnabled = false;
        _mediaRelocationCancellation?.Cancel();
    }

    private async Task RefreshStorageInventoryAsync()
    {
        _storageRefreshCancellation?.Cancel();
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _storageRefreshCancellation = refresh;
        StorageScanProgress.Visibility = Visibility.Visible;
        LoadingRotation.SetIsActive(StorageRefreshIcon, true);
        StorageStatusText.Text = LocalizationService.Translate("Calculating installed game sizes…");
        StorageStatusText.Visibility = Visibility.Visible;

        try
        {
            var drives = await _storageInventoryService.ScanAsync(_store, InstallFolderInput.Text, refresh.Token);
            if (!ReferenceEquals(_storageRefreshCancellation, refresh)) return;

            StorageDrives.Clear();
            foreach (var drive in drives) StorageDrives.Add(drive);
            StorageDriveCombo.SelectedItem = drives.FirstOrDefault(drive => drive.IsDefault)
                ?? drives.FirstOrDefault(drive => drive.Games.Count > 0)
                ?? drives.FirstOrDefault();
            StorageStatusText.Text = drives.Count == 0
                ? LocalizationService.Translate("Unable to calculate storage for this drive.")
                : string.Empty;
            StorageStatusText.Visibility = drives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!ReferenceEquals(_storageRefreshCancellation, refresh)) return;
            StorageStatusText.Text = LocalizationService.Translate("Unable to calculate storage for this drive.");
            StorageStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(_storageRefreshCancellation, refresh))
            {
                _storageRefreshCancellation = null;
                StorageScanProgress.Visibility = Visibility.Collapsed;
                LoadingRotation.SetIsActive(StorageRefreshIcon, false);
                if (string.IsNullOrEmpty(StorageStatusText.Text)) StorageStatusText.Visibility = Visibility.Collapsed;
            }
            refresh.Dispose();
        }
    }

    private async void RefreshStorage_Click(object sender, RoutedEventArgs e) => await RefreshStorageInventoryAsync();

    private async void GogContentLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || GogContentLanguageCombo.SelectedItem is not string language) return;
        await SaveSettingPreferenceAsync("downloads.language", language);
    }

    private async void ConsoleStartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        await SaveSettingPreferenceAsync("controller.startup", ConsoleStartupToggle.IsChecked == true ? "true" : "false");
    }

    private async void ControllerSettingsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not ComboBox comboBox
            || comboBox.SelectedItem is not ComboBoxItem { Tag: not null } selected) return;
        var key = comboBox.Name switch
        {
            nameof(ControllerLabelsCombo) => "controller.labels",
            nameof(NavigationRepeatCombo) => ConsoleAccessibilitySettings.NavigationRepeatKey,
            _ => null
        };
        if (key is not null) await SaveSettingPreferenceAsync(key, selected.Tag.ToString() ?? "");
    }

    private async void ConsoleAccessibilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not ComboBox comboBox
            || comboBox.SelectedItem is not ComboBoxItem { Tag: not null } selected) return;
        var value = selected.Tag.ToString() ?? "";
        var key = comboBox.Name switch
        {
            nameof(ConsoleTextScaleCombo) => ConsoleAccessibilitySettings.TextScaleKey,
            nameof(ConsoleFocusStyleCombo) => ConsoleAccessibilitySettings.FocusStyleKey,
            nameof(ConsoleFocusColorCombo) => ConsoleAccessibilitySettings.FocusColorKey,
            _ => null
        };
        if (key is null) return;
        _consoleAccessibilitySettings = comboBox.Name switch
        {
            nameof(ConsoleTextScaleCombo) when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var scale)
                => _consoleAccessibilitySettings with { TextScale = ConsoleAccessibilitySettings.ParseTextScale(scale.ToString(CultureInfo.InvariantCulture)) },
            nameof(ConsoleFocusStyleCombo) => _consoleAccessibilitySettings with { FocusStyle = ConsoleAccessibilitySettings.ParseFocusStyle(value) },
            nameof(ConsoleFocusColorCombo) => _consoleAccessibilitySettings with { FocusColor = ConsoleAccessibilitySettings.ParseFocusColor(value) },
            _ => _consoleAccessibilitySettings
        };
        await SaveSettingPreferenceAsync(key, value);
    }

    private async void ConsoleAccessibilityToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not CheckBox checkBox) return;
        var value = checkBox.IsChecked == true;
        var key = checkBox.Name switch
        {
            nameof(ConsoleBoldTextToggle) => ConsoleAccessibilitySettings.BoldTextKey,
            nameof(ConsoleHighContrastToggle) => ConsoleAccessibilitySettings.HighContrastKey,
            nameof(ConsoleStrongFocusToggle) => ConsoleAccessibilitySettings.StrongFocusKey,
            nameof(ConsoleFocusTransitionToggle) => ConsoleAccessibilitySettings.FocusTransitionKey,
            nameof(ConsoleFocusCoverZoomToggle) => ConsoleAccessibilitySettings.FocusCoverZoomKey,
            nameof(ConsoleAnimateBackgroundToggle) => ConsoleAccessibilitySettings.AnimateBackgroundKey,
            nameof(ConsoleEntryAnimationToggle) => ConsoleAccessibilitySettings.EntryAnimationKey,
            nameof(ConsoleReducedMotionToggle) => "controller.reducedMotion",
            _ => null
        };
        if (key is null) return;
        _consoleAccessibilitySettings = checkBox.Name switch
        {
            nameof(ConsoleBoldTextToggle) => _consoleAccessibilitySettings with { BoldText = value },
            nameof(ConsoleHighContrastToggle) => _consoleAccessibilitySettings with { HighContrast = value },
            nameof(ConsoleStrongFocusToggle) => _consoleAccessibilitySettings with { StrongFocus = value },
            nameof(ConsoleFocusTransitionToggle) => _consoleAccessibilitySettings with { FocusTransition = value },
            nameof(ConsoleFocusCoverZoomToggle) => _consoleAccessibilitySettings with { FocusCoverZoom = value },
            nameof(ConsoleAnimateBackgroundToggle) => _consoleAccessibilitySettings with { AnimateBackground = value },
            nameof(ConsoleEntryAnimationToggle) => _consoleAccessibilitySettings with { EntryAnimation = value },
            _ => _consoleAccessibilitySettings
        };
        await SaveSettingPreferenceAsync(key, value ? "true" : "false");
    }

    private async void NotificationToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not CheckBox checkBox) return;
        var key = checkBox.Name switch
        {
            nameof(NotifySessionSummaryToggle) => NotificationPreferences.SessionSummary,
            nameof(NotifySoundToggle) => NotificationPreferences.Sound,
            nameof(NotifyReconnectToggle) => "notifications.reconnect",
            nameof(NotifyPriceAlertsToggle) => "notifications.priceAlerts",
            nameof(NotifyDownloadsCompletedToggle) => "notifications.downloadCompleted",
            nameof(NotifyDownloadsFailedToggle) => "notifications.downloadFailed",
            _ => null
        };
        if (key is null) return;
        await SaveSettingPreferenceAsync(key, checkBox.IsChecked == true ? "true" : "false");
        if (key == NotificationPreferences.Sound) await _viewModel.RefreshNotificationPreferencesAsync(_exitCancellation.Token);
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
                await StopSessionsAsync();
                Close();
                Application.Current.Shutdown();
            }
            catch
            {
                _closingSessions = false;
                _viewModel.SetStatusMessage("No se pudo cerrar la sincronización de forma segura. Vuelve a intentarlo.");
            }
        }));
    }

    // Stops everything this session runs (synchronization, play tracking, downloads) so that nothing keeps writing to its library.
    private async Task StopSessionsAsync()
    {
        await SaveLibraryStartupStateAsync();
        try { _exitCancellation.Cancel(); }
        catch { }
        _viewModel.CancelEpicSync();
        _syncTimer.Stop();
        _offerCarouselTimer.Stop();
        _offerCarouselElapsed.Stop();
        await _syncCoordinator.StopAsync();
        await using var libraryDrain = await _libraryOperationGate.EnterAsync();
        await _viewModel.StopSessionTrackingAsync();
        await _viewModel.Downloads.DisposeAsync();
        _sessionsStopped = true;
    }

    private async void Window_Activated(object? sender, EventArgs e)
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
    }

    private async Task RefreshProfileAvatarsAsync()
    {
        await LaunchLess.Desktop.Presentation.ProfileAvatarIcon.RefreshAsync(DesktopProfileIcon, _store);
        await LaunchLess.Desktop.Presentation.ProfileAvatarIcon.RefreshHeroAsync(ProfileHeroAvatarHost, _store, size: 86);
    }

    private async void OpenLocalProfiles_Click(object sender, RoutedEventArgs e) =>
        await OpenLocalProfilesWindowAsync(editActiveProfile: false);

    private async void EditActiveProfile_Click(object sender, RoutedEventArgs e) =>
        await OpenInlineProfileEditorAsync();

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

    private void Window_Deactivated(object? sender, EventArgs e)
    {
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
        UpdateOfferCarouselTimer();
    }

    private void OffersHero_MouseEnter(object sender, MouseEventArgs e)
    {
        _offerHeroMouseWithin = true;
        UpdateOfferCarouselTimer();
    }

    private void OffersHero_MouseLeave(object sender, MouseEventArgs e)
    {
        _offerHeroMouseWithin = false;
        UpdateOfferCarouselTimer();
    }

    private void OffersHero_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _offerHeroKeyboardFocusWithin = true;
        UpdateOfferCarouselTimer();
    }

    private void OffersHero_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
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

    private void OffersContentScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateOffersHeroLayout();
        ScheduleOfferAdjacentPagePreload(throttled: true);
    }

    private void OffersContentScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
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
                _offerCarouselTimer.Interval = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
                _offerCarouselElapsed.Start();
                _offerCarouselTimer.Start();
            }
        }
        else
        {
            _offerCarouselTimer.Stop();
            _offerCarouselElapsed.Stop();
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

    private async void AutoSyncToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_loadingSettings) await _store.SetPreferenceAsync("sync.enabled", AutoSyncToggle.IsChecked == true ? "true" : "false");
    }

    private async void SyncIntervalCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_loadingSettings && SyncIntervalCombo.SelectedItem is string hours) await _store.SetPreferenceAsync("sync.intervalHours", hours);
    }

    private async void DesktopSidebarContentMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || DesktopSidebarContentModeCombo.SelectedValue is not string mode) return;
        SetDesktopSidebarContentMode(mode);
        try { await _store.SetPreferenceAsync("desktop.sidebarContent", _desktopSidebarContentMode, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage("No se pudo guardar uno de los ajustes."); }
    }

    private async void LanguageCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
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
        RefreshFeaturedOfferMedia();
        _storefrontView.RefreshLocalization();
        DesktopSpeedTestView?.RefreshLocalization();
        UpdateOverlayShortcutButton();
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

    private async void StartWithWindowsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        try { StartupRegistryService.SetEnabled(StartWithWindowsToggle.IsChecked == true, StartInTrayToggle.IsChecked == true); }
        catch (Exception error) { DialogService.Show(this, error.Message, "No se pudo cambiar el inicio de Windows", AppDialogButtons.OK, AppDialogKind.Warning); StartWithWindowsToggle.IsChecked = StartupRegistryService.IsEnabled(); }
        await _store.SetPreferenceAsync("startup.enabled", StartWithWindowsToggle.IsChecked == true ? "true" : "false");
    }

    private async void StartInTrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        await _store.SetPreferenceAsync("startup.tray", StartInTrayToggle.IsChecked == true ? "true" : "false");
        if (StartWithWindowsToggle.IsChecked == true)
            try { StartupRegistryService.SetEnabled(true, StartInTrayToggle.IsChecked == true); }
            catch (Exception error) { DialogService.Show(this, error.Message, "No se pudo actualizar el inicio de Windows", AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    private async void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        var resetMessage = _savedLibraryPresentations.Count > 0
            ? "¿Restaurar todos los ajustes? También se eliminarán las presentaciones de biblioteca guardadas."
            : "¿Restaurar los ajustes predeterminados de la aplicación?";
        if (!DialogService.Confirm(this, LocalizationService.Translate(resetMessage), "Restaurar ajustes", "Restaurar ajustes")) return;

        try
        {
            await Task.Run(() => _settingsResetService.ResetAsync(_exitCancellation.Token), _exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage("No se restauraron los ajustes porque no se pudieron guardar de forma segura.");
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudieron restaurar los ajustes"), AppDialogButtons.OK, AppDialogKind.Warning);
            return;
        }

        try { await _viewModel.MediaPolicy.ReloadAsync(_viewModel.MediaJobs, _exitCancellation.Token); }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage("Los ajustes multimedia no se pudieron volver a cargar.");
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.TranslateKey("MediaSettingsSaveError"),
                AppDialogButtons.OK, AppDialogKind.Warning);
            return;
        }

        _loadingSettings = true;
        try
        {
            _viewModel.ApplyDefaultSettingsInMemory();
            _libraryHomeStart = "home"; _libraryViewOnOpen = "remember"; _rememberLibraryFilters = _rememberLibrarySearch = false;
            SelectComboItemByTag(LibraryHomeStartCombo, "home"); SelectComboItemByTag(LibraryViewOnOpenCombo, "remember");
            LibraryRememberFiltersToggle.IsChecked = false; LibraryRememberSearchToggle.IsChecked = false;
            SelectComboItemByTag(LibraryPresentationPresetCombo, "actual");
            AppearancePaletteService.ApplyInMemory("charcoal", "neutral", false);
            RefreshAppearancePalettePanel();
            DesktopHighContrastToggle.IsChecked = false;
            _desktopTextScale = 100; _desktopBoldText = _desktopStrongFocus = false;
            SelectComboItemByTag(DesktopTextScaleCombo, "100");
            DesktopBoldTextToggle.IsChecked = false; DesktopStrongFocusToggle.IsChecked = false;
            ApplyDesktopAccessibility();
            DesktopSidebarContentModeCombo.SelectedValue = "all";
            SetDesktopSidebarContentMode("all");
            SetDesktopSidebarCollapsed(false);
            AutoSyncToggle.IsChecked = true; SyncIntervalCombo.SelectedItem = "4";
            StartWithWindowsToggle.IsChecked = false; StartInTrayToggle.IsChecked = false;
            CloseToTrayToggle.IsChecked = true; _closeToTrayOnWindowClose = true;
            _syncCoordinator.IsPaused = false;
            SyncPauseToggle.IsChecked = false;
            ConsoleStartupToggle.IsChecked = false;
            _consoleAccessibilitySettings = new ConsoleAccessibilitySettings();
            SelectComboItemByTag(ControllerLabelsCombo, "automatic");
            SelectComboItemByTag(NavigationRepeatCombo, "normal");
            SelectComboItemByTag(ConsoleTextScaleCombo, "100");
            SelectComboItemByTag(ConsoleFocusStyleCombo, "frame");
            SelectComboItemByTag(ConsoleFocusColorCombo, "accent");
            ConsoleBoldTextToggle.IsChecked = false;
            ConsoleHighContrastToggle.IsChecked = false;
            ConsoleStrongFocusToggle.IsChecked = false;
            ConsoleFocusTransitionToggle.IsChecked = true;
            ConsoleReducedMotionToggle.IsChecked = false;
            ConsoleFocusCoverZoomToggle.IsChecked = true;
            ConsoleAnimateBackgroundToggle.IsChecked = true;
            ConsoleEntryAnimationToggle.IsChecked = true;
            LaunchAudioReadinessToggle.IsChecked = true;
            SetGameOverlaySettings(true, GameOverlayShortcut.Default);
            NotifySessionSummaryToggle.IsChecked = true;
            NotifySoundToggle.IsChecked = true;
            NotifyReconnectToggle.IsChecked = true;
            NotifyPriceAlertsToggle.IsChecked = true;
            NotifyDownloadsCompletedToggle.IsChecked = true;
            NotifyDownloadsFailedToggle.IsChecked = true;
            await _viewModel.RefreshNotificationPreferencesAsync(_exitCancellation.Token);
            InstallFolderInput.Text = Services.Downloads.DownloadQueueManager.DefaultInstallRoot;
            MediaFolderInput.Text = MediaStorageSettings.DefaultRoot(_store);
            GogContentLanguageCombo.SelectedItem = DownloadContentLanguage.DefaultCode;
            _savedLibraryPresentations.Clear();
            SavedLibraryPresentationCombo.ItemsSource = null;
        }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage("Los ajustes predeterminados se guardaron, pero la interfaz no pudo aplicarlos todos.");
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudieron aplicar todos los ajustes"), AppDialogButtons.OK, AppDialogKind.Warning);
            return;
        }
        finally { _loadingSettings = false; }

        var additionalErrors = new List<string>();
        try { StartupRegistryService.SetEnabled(false, false); }
        catch (Exception error)
        {
            additionalErrors.Add("No se pudo cambiar el inicio de Windows: " + error.Message);
            _loadingSettings = true;
            try
            {
                try { StartWithWindowsToggle.IsChecked = StartupRegistryService.IsEnabled(); }
                catch { StartWithWindowsToggle.IsChecked = null; }
            }
            finally { _loadingSettings = false; }
        }
        try
        {
            await _viewModel.Downloads.SetQueuePausedAsync(false, _exitCancellation.Token, persistPreference: false);
            await _viewModel.Downloads.SetMaxDownloadBytesPerSecondAsync(0, _exitCancellation.Token, persistPreference: false);
        }
        catch (Exception error) { additionalErrors.Add("No se pudo reanudar completamente la cola de descargas: " + error.Message); }
        if (SettingsCategoryList.SelectedItem is ListBoxItem { Tag: "storage" })
        {
            try { await RefreshStorageInventoryAsync(); }
            catch (Exception error) { additionalErrors.Add("No se pudo actualizar el inventario de almacenamiento: " + error.Message); }
        }
        else if (SettingsCategoryList.SelectedItem is ListBoxItem { Tag: "media" })
        {
            try { await RefreshMediaInventoryAsync(); }
            catch (Exception error) { additionalErrors.Add("No se pudo actualizar el inventario multimedia: " + error.Message); }
        }
        _viewModel.SetStatusMessage(additionalErrors.Count == 0
            ? "Se restauraron los ajustes predeterminados."
            : "Se guardaron los ajustes predeterminados con excepciones en una operación externa.");
        if (additionalErrors.Count > 0)
            DialogService.Show(this, string.Join(Environment.NewLine, additionalErrors), LocalizationService.Translate("Ajustes restaurados parcialmente"), AppDialogButtons.OK, AppDialogKind.Warning);
    }

    private async void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "LaunchLess backup (*.llbackup)|*.llbackup", DefaultExt = ".llbackup", AddExtension = true, FileName = $"LaunchLess-{DateTime.Now:yyyy-MM-dd}.llbackup" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await using var maintenance = await EnterBackupMaintenanceAsync(_exitCancellation.Token);
            await Task.Run(() => _backupService.ExportAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
            _viewModel.SetStatusMessage("Copia de seguridad exportada. Incluye juegos, sesiones, logros, preferencias e imágenes personalizadas manuales; las cuentas deben volver a conectarse al restaurarla.");
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo exportar la copia"), AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    private async void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "LaunchLess backup (*.llbackup)|*.llbackup", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var preview = await Task.Run(() => _backupService.InspectAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested) return;
            var details = LocalizationService.Format("Copia {0} · {1}\n{2} juegos · {3} copias · {4} sesiones · {5} logros · esquema {6}.\n\nElige si quieres reemplazar la biblioteca actual o combinarla con esta copia.",
                preview.ApplicationVersion, preview.CreatedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                preview.Games.ToString("N0", CultureInfo.CurrentCulture), preview.Copies.ToString("N0", CultureInfo.CurrentCulture),
                preview.Sessions.ToString("N0", CultureInfo.CurrentCulture), preview.Achievements.ToString("N0", CultureInfo.CurrentCulture), preview.SchemaVersion);
            var choice = DialogService.Show(this, details, LocalizationService.Translate("Restaurar copia de seguridad"), AppDialogButtons.ReplaceMergeCancel, AppDialogKind.Question);
            if (choice is not (AppDialogResult.Replace or AppDialogResult.Merge)) return;
            if (choice == AppDialogResult.Merge)
            {
                var merge = await Task.Run(() => _backupService.InspectMergeAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
                if (_exitCancellation.IsCancellationRequested) return;
                if (merge.GroupingConflicts > 0)
                {
                    DialogService.Show(this, LocalizationService.Format("La copia contiene {0} juego(s) cuyas copias corresponden a varios grupos de esta biblioteca. No se han cambiado datos; separa o agrupa esas copias y vuelve a revisar el respaldo.", merge.GroupingConflicts), LocalizationService.Translate("Hay grupos incompatibles"), AppDialogButtons.OK, AppDialogKind.Warning);
                    return;
                }
                var conflictExamples = merge.ExampleTitleConflicts.Count == 0 ? "" : "\n\n" + LocalizationService.Format("Títulos distintos:\n{0}", string.Join("\n", merge.ExampleTitleConflicts));
                var mergeDetails = LocalizationService.Format("Juegos nuevos: {0} · coincidentes: {1}\nConflictos de título: {2} · de portada: {3}\nConflictos manuales de metadatos e imágenes: {4}\nSesiones nuevas: {5}\n\nSe conservarán títulos, portadas y grupos actuales en los juegos coincidentes. Se unirán etiquetas, colecciones y favoritos; las horas de tienda tomarán la observación más reciente.{6}\n\n¿Combinar esta copia?",
                    merge.NewGames.ToString("N0", CultureInfo.CurrentCulture), merge.MatchingGames.ToString("N0", CultureInfo.CurrentCulture),
                    merge.TitleConflicts.ToString("N0", CultureInfo.CurrentCulture), merge.CoverConflicts.ToString("N0", CultureInfo.CurrentCulture),
                    merge.MetadataConflicts.ToString("N0", CultureInfo.CurrentCulture), merge.NewSessions.ToString("N0", CultureInfo.CurrentCulture), conflictExamples);
                if (!DialogService.Confirm(this, mergeDetails, "Vista previa de la combinación", "Combinar")) return;
            }
            await _viewModel.StopDownloadsForLibraryMaintenanceAsync();
            try
            {
                await using var maintenance = await EnterBackupMaintenanceAsync(_exitCancellation.Token);
                if (choice == AppDialogResult.Replace)
                {
                    await Task.Run(() => _backupService.RestoreReplaceAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
                    await _viewModel.InvalidateEpicSessionAfterLibraryReplaceAsync(CancellationToken.None);
                }
                else await Task.Run(() => _backupService.RestoreMergeAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
                await _viewModel.LoadAsync();
                await LoadSettingsControlsAsync();
                _viewModel.SetStatusMessage(choice == AppDialogResult.Replace
                    ? "Biblioteca restaurada. Las cuentas están desconectadas; vuelve a conectarlas y verifica las rutas instaladas. Se creó una copia automática anterior a la restauración."
                    : "Biblioteca combinada. Se conservaron tus cuentas y agrupaciones actuales; se creó una copia automática anterior al cambio.");
            }
            finally { await _viewModel.RestartDownloadsAfterLibraryMaintenanceAsync(CancellationToken.None); }
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { DialogService.Show(this, error.Message, "No se pudo restaurar la copia", AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    private void OpenRepository_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(RepositoryUrl) { UseShellExecute = true });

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
        await SaveDesktopSidebarCollapsedAsync(collapsed);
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

    private async void DesktopSidebarResize_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_desktopSidebarCollapsed != _desktopSidebarDragStartCollapsed) await SaveDesktopSidebarCollapsedAsync(_desktopSidebarCollapsed);
    }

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
            (DesktopStoresButton, DesktopStoresLabel), (DesktopConnectionsButton, DesktopConnectionsLabel),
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

    private async void DesktopQuickLaunch_Click(object sender, RoutedEventArgs e)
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
    }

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
        if (ReferenceEquals(sender, e.OriginalSource) && e.ViewportWidthChange != 0) UpdateLibraryGridColumns(e.ViewportWidth);
    }

    private void UpdateLibraryGridColumns(double width = 0)
    {
        if (width <= 0) width = LibraryHomeItems.Template.FindName("LibraryHomeScroll", LibraryHomeItems) is ScrollViewer scroll ? scroll.ViewportWidth : 0;
        width -= 40; // Horizontal padding on each library row.
        if (width <= 0 || Application.Current.Resources["LibraryGridCoverWidth"] is not double minimumWidth) return;
        var columns = Math.Max(1, (int)Math.Floor((width + 16) / (minimumWidth + 16)));
        _viewModel.SetGalleryColumns(columns);
    }

    private void CoverSizePreferenceChanged(string size)
    {
        ApplyCoverSize(size);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdateLibraryGridColumns()));
    }

    private async void AddGameRequested(object? sender, EventArgs e)
    {
        var dialog = new AddGameWindow(dataRoot: Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Draft is null)
        {
            return;
        }

        await SaveFromDialogAsync(dialog);
    }

    private async void EditGameRequested(object? sender, EventArgs e)
    {
        if (_viewModel.SelectedGame is null)
        {
            return;
        }

        var credentials = new LaunchLess.Desktop.Services.Metadata.IgdbCredentialStore(_store);
        using var provider = new LaunchLess.Desktop.Services.Metadata.IgdbMetadataProvider(credentials);
        using var images = new LaunchLess.Desktop.Services.Metadata.MetadataImageStore(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        var metadata = new LaunchLess.Desktop.Services.Metadata.GameMetadataService(_store, provider, images, _libraryOperationGate, credentials, _exitCancellation.Token);
        var editedId = _viewModel.SelectedGame.Id;
        var dialog = new GameEditorWindow(_store, _viewModel.SelectedGame, metadata, _libraryOperationGate, _viewModel.MediaJobs) { Owner = this };
        dialog.ShowDialog();
        await _viewModel.RefreshAsync(preserveGallery: true);
        if (dialog.OrganizeCopiesRequested)
        {
            new GameGroupManagerWindow(_store, editedId, _libraryOperationGate) { Owner = this }.ShowDialog();
            await _viewModel.ReloadDownloadQueueAsync(_exitCancellation.Token);
            await _viewModel.RefreshAfterGroupChangeAsync();
        }
    }

    private async void DeleteGameRequested(object? sender, EventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        await DeleteUserAddedGameFromUiAsync(game.Id);
    }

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
        await _viewModel.ReloadDownloadQueueAsync(_exitCancellation.Token);
        await _viewModel.RefreshAfterGroupChangeAsync();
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

    private async void SyncSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading || _viewModel.IsEpicBusy)
        {
            return;
        }

        var keyBox = FindDescendant<PasswordBox>(ConnectionsScroll);
        var card = _viewModel.ConnectionCards.First(item => item.Provider == "Steam");
        card.IsBusy = true;
        card.HasOperationError = false;
        card.OperationStatus = LocalizationService.Translate("Syncing the Steam library.");
        try
        {
            await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
            var imported = await _viewModel.SyncSteamLibraryAsync(keyBox?.Password ?? "", _viewModel.SteamProfileId.Trim(), _exitCancellation.Token,
                message => UpdateConnectionProgress(card, message));
            if (keyBox is not null) keyBox.Clear();
            if (_viewModel.IsSteamConnected) await _syncCoordinator.RecordManualLibrarySuccessAsync("Steam", imported);
            card.OperationStatus = LocalizationService.Translate("Syncing Steam achievements…");
            var achievements = await _viewModel.SyncAchievementsInBackgroundAsync("Steam", true, _exitCancellation.Token);
            await _syncCoordinator.RecordManualSyncSuccessAsync("achievements-weekly", "Steam", achievements,
                TimeSpan.FromDays(7), _exitCancellation.Token);
            card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games. Achievements updated for {1} games.", imported, achievements);
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            card.OperationStatus = LocalizationService.Translate(exception.Message);
            card.HasOperationError = true;
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    private void RemoveImportedGames_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string provider })
        {
            var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
            if (card.CanRunAction) card.ConfirmRemoval = true;
        }
    }

    private void CancelRemoveImportedGames_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string provider })
            _viewModel.ConnectionCards.First(item => item.Provider == provider).ConfirmRemoval = false;
    }

    private async void ConfirmRemoveImportedGames_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (!card.CanRunAction) return;
        card.ConfirmRemoval = false;
        card.IsBusy = true;
        card.HasOperationError = false;
        try
        {
            await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
            card.OperationStatus = LocalizationService.Format("Removing imported games… {0}%", 0);
            var progress = new Progress<int>(value => card.OperationStatus = LocalizationService.Format("Removing imported games… {0}%", value));
            var count = await Task.Run(() => _store.RetireImportedProviderCopiesAsync(provider, _exitCancellation.Token, progress));
            await _viewModel.RefreshAsync(_exitCancellation.Token);
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
            card.OperationStatus = LocalizationService.Format("Removed {0} imported games from the library.", count);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { card.OperationStatus = LocalizationService.Translate(error.Message); card.HasOperationError = true; }
        finally { card.IsBusy = false; }
    }

    private async void ConnectionPrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (!card.CanRunAction) return;
        card.IsBusy = true;
        card.HasOperationError = false;
        card.OperationStatus = LocalizationService.Translate(card.HasAccountLibraryCapability ? "Connecting…" : "Opening official client…");
        try
        {
            if (!card.HasAccountLibraryCapability && card.CanOpenClient)
            {
                await OpenOfficialStoreClientAsync(provider);
                card.OperationStatus = LocalizationService.Format("Opened the official {0} client. Scan installed games from Library.", card.Name);
            }
            else if (provider == "Steam" && card.IsConnected)
            {
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                var count = await _viewModel.SyncSteamInBackgroundAsync(_exitCancellation.Token,
                    message => UpdateConnectionProgress(card, message), restoreRemoved: true);
                await _syncCoordinator.RecordManualLibrarySuccessAsync("Steam", count, _exitCancellation.Token);
                card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", count);
            }
            else if (provider == "Epic" && card.IsConnected)
            {
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                var epicCount = await _viewModel.SyncEpicAsync(_exitCancellation.Token, connectionProgress: message => UpdateConnectionProgress(card, message), restoreRemoved: true);
                if (epicCount is { } count)
                {
                    await _syncCoordinator.RecordManualLibrarySuccessAsync("Epic", count, _exitCancellation.Token);
                }
                if (epicCount is { } successfulCount && !_viewModel.EpicLastOperationFailed)
                    card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", successfulCount);
                else
                {
                    card.OperationStatus = _viewModel.EpicStatus;
                    card.HasOperationError = _viewModel.EpicLastOperationFailed;
                }
            }
            else if (Services.AccountLibraries.StoreAccountLibraryReader.Supports(provider) && card.IsConnected)
            {
                await using var attempt = _storeAuthenticationCoordinator.TryBegin(provider, _exitCancellation.Token)
                    ?? throw new InvalidOperationException("Ya hay una conexión de esta tienda en curso.");
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(attempt.Token);
                var dialog = new StoreAccountWindow(provider, autoImport: true) { Owner = this };
                dialog.ProgressChanged += message => UpdateConnectionProgress(card, message);
                if (dialog.ShowDialog() == true && dialog.Result is { } snapshot)
                {
                    await _viewModel.ImportAccountLibraryAsync(snapshot, attempt.Token, throwOnFailure: true);
                    await _syncCoordinator.RecordManualLibrarySuccessAsync(provider, snapshot.Games.Count, attempt.Token);
                    card.OperationStatus = LocalizationService.Translate("Library synchronized.");
                }
                else if (dialog.RequiresReauthentication)
                {
                    await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, _exitCancellation.Token);
                    card.OperationStatus = ReconnectMessage(card);
                    card.HasOperationError = true;
                }
                else card.OperationStatus = LocalizationService.Translate("Sync cancelled.");
            }
            else if (provider == "Amazon" && card.IsConnected)
            {
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                card.OperationStatus = LocalizationService.Translate("Sincronizando la biblioteca de Amazon…");
                var count = await _viewModel.SyncAmazonLibraryAsync(_exitCancellation.Token);
                card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", count);
            }
            else
            {
                var connected = await ConnectProviderAsync(provider, progress: message => UpdateConnectionProgress(card, message));
                if (!connected && _viewModel.AccountLibraryNeedsReconnect(provider))
                {
                    card.OperationStatus = ReconnectMessage(card);
                    card.HasOperationError = true;
                }
                else if (!card.HasOperationError)
                    card.OperationStatus = LocalizationService.Translate(connected ? "Connection completed." : "Connection cancelled.");
            }
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            card.OperationStatus = LocalizationService.Translate(error.Message);
            card.HasOperationError = true;
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
        }
        finally { card.IsBusy = false; }
    }

    private static string ReconnectMessage(ConnectionCardViewModel card) => card.Provider == "GOG"
        ? LocalizationService.Translate("Reconnect to GOG to update this library.")
        : LocalizationService.Format("Reconnect to {0} to update this library.", card.Name);

    private void UpdateConnectionProgress(ConnectionCardViewModel card, string status)
    {
        if (!Services.AccountLibraries.StoreAccountLibraryReader.Supports(card.Provider))
        {
            card.OperationStatus = status;
            card.HasOperationError = false;
            return;
        }
        if (status.StartsWith("ImportProgress:", StringComparison.Ordinal)
            && int.TryParse(status.AsSpan("ImportProgress:".Length), out var progress))
            card.OperationStatus = card.Provider == "GOG"
                ? LocalizationService.Format("Importing the GOG library… {0}%", Math.Clamp(progress, 0, 100))
                : LocalizationService.Format("Importing the {0} library… {1}%", card.Name, Math.Clamp(progress, 0, 100));
        else if (status.StartsWith("ImportRejected:AuthenticationRequired|", StringComparison.Ordinal)
            || status == "ReauthenticationRequired")
        {
            if (card.Provider == "GOG") _viewModel.MarkGogReconnectRequired();
            card.OperationStatus = ReconnectMessage(card);
            card.HasOperationError = true;
        }
        else if (status.StartsWith("ImportRejected:", StringComparison.Ordinal) || status.StartsWith("ImportFailed|", StringComparison.Ordinal))
        {
            var separator = status.IndexOf('|');
            card.OperationStatus = separator >= 0 ? LocalizationService.Translate(status[(separator + 1)..]) : LocalizationService.Translate("La tienda no devolvió una biblioteca válida. Comprueba la sesión y vuelve a intentar; los juegos guardados se conservan.");
            card.HasOperationError = true;
        }
        else if (status is "ImportStarted" or "BrowserReady")
        {
        card.OperationStatus = LocalizationService.Translate("Connecting…");
            card.HasOperationError = false;
        }
        else if (status == "LibraryRead")
        {
            card.OperationStatus = LocalizationService.Translate("Library synchronized.");
            card.HasOperationError = false;
        }
        else if (status.StartsWith("ImportProgress:", StringComparison.Ordinal)) card.HasOperationError = false;
    }

    private async void ConnectionDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (card.IsBusy) return;
        card.IsBusy = true;
        card.HasOperationError = false;
        try
        {
            await DisconnectStorefrontAccountAsync(provider);
            card.OperationStatus = LocalizationService.Format("Disconnected from {0}. Your imported games are kept.", provider);
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (Exception error) { card.OperationStatus = LocalizationService.Translate(error.Message); card.HasOperationError = true; }
        finally { card.IsBusy = false; }
    }

    private async void ConnectGogDownloads_Click(object sender, RoutedEventArgs e) => await ConnectGogDownloadsInteractivelyAsync();

    private async void ChangeConnectionAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (card.IsBusy) return;
        card.IsBusy = true;
        card.HasOperationError = false;
        card.OperationStatus = LocalizationService.Translate("Connecting…");
        try
        {
            var changed = await ConnectProviderAsync(provider, changeAccount: true,
                progress: message => UpdateConnectionProgress(card, message));
            if (!changed && _viewModel.AccountLibraryNeedsReconnect(provider))
            {
                card.OperationStatus = ReconnectMessage(card);
                card.HasOperationError = true;
            }
            else if (!card.HasOperationError)
                card.OperationStatus = LocalizationService.Translate(changed ? "Connection completed." : "Connection cancelled.");
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            card.OperationStatus = LocalizationService.Translate(error.Message);
            card.HasOperationError = true;
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
        }
        finally { card.IsBusy = false; }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void ConnectionsScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateConnectionCardLayout();
    }

    private void ConnectionsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ConnectionsScroll) && e.ViewportWidthChange != 0)
            UpdateConnectionCardLayout();
    }

    private void UpdateConnectionCardLayout()
    {
        var viewportWidth = ConnectionsScroll.ViewportWidth > 0
            ? ConnectionsScroll.ViewportWidth
            : ConnectionsScroll.ActualWidth;
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0) return;

        var available = Math.Min(MaxConnectionContentWidth, viewportWidth);
        var columns = available >= TwoColumnConnectionBreakpoint ? 2 : 1;
        var cardMargin = (Thickness)FindResource("ConnectionCardMargin");
        var horizontalMargins = cardMargin.Left + cardMargin.Right;
        var cardWidth = (available - horizontalMargins * columns) / columns;
        _viewModel.ConnectionToolColumns = columns;
        _viewModel.ConnectionCardWidth = Math.Max(260, cardWidth);
    }

    private async void DisconnectSteam_Click(object sender, RoutedEventArgs e)
    {
        try { await DisconnectStorefrontAccountAsync("Steam"); }
        catch { _viewModel.SetStatusMessage("No se pudo desconectar Steam. Vuelve a intentarlo."); }
    }

    private async void ScanInstalledStores_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading || _viewModel.IsEpicBusy || _viewModel.IsInstalledScanBusy)
        {
            return;
        }

        await _viewModel.ScanInstalledStoreGamesAsync();
    }

    private void OpenSteamKeyPage_Click(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private async void ConnectEpic_Click(object sender, RoutedEventArgs e)
    {
        try { await ConnectProviderAsync("Epic"); }
        catch { _viewModel.SetStatusMessage("No se pudo abrir el acceso de Epic. Vuelve a intentarlo."); }
    }

    private async void ConnectSteamWeb_Click(object sender, RoutedEventArgs e)
    {
        try { await ConnectProviderAsync("Steam"); }
        catch { _viewModel.SetStatusMessage("No se pudo abrir el acceso de Steam. Vuelve a intentarlo."); }
    }
    private async void ConnectAccountStore_Click(object sender, RoutedEventArgs e)
    {
        try { if (sender is System.Windows.Controls.Button { Tag: string provider }) await ConnectProviderAsync(provider); }
        catch { _viewModel.SetStatusMessage("No se pudo abrir el acceso de la tienda. Vuelve a intentarlo."); }
    }

    private async void SyncEpic_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
            if (await _viewModel.SyncEpicAsync(_exitCancellation.Token) is { } imported) await _syncCoordinator.RecordManualLibrarySuccessAsync("Epic", imported);
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo sincronizar Epic: {0}", LocalizationService.Translate(error.Message))); }
    }
    private void CancelEpic_Click(object sender, RoutedEventArgs e) => _viewModel.CancelEpicSync();
    private void CancelAchievementQueue_Click(object sender, RoutedEventArgs e) => _viewModel.CancelAchievementQueue();

    private async void ConnectRetroAchievements_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await _viewModel.ConnectRetroAchievementsAsync(RetroAchievementsUserNameInput.Text, RetroAchievementsApiKeyInput.Password))
            {
                RetroAchievementsApiKeyInput.Clear();
                RetroAchievementsUserNameInput.Text = _viewModel.RetroAchievementsUserName;
            }
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }
    private void OpenRetroAchievementsKeyPage_Click(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch { _viewModel.SetStatusMessage("No se pudo abrir el panel de claves de RetroAchievements. Abre retroachievements.org e inicia sesión."); }
        e.Handled = true;
    }
    private async void ConnectGuildWars2_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.ConnectGuildWars2Async(GuildWars2ApiKeyInput.Password);
            GuildWars2ApiKeyInput.Clear();
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }
    private async void DisconnectEpic_Click(object sender, RoutedEventArgs e)
    {
        try { await DisconnectStorefrontAccountAsync("Epic"); }
        catch { _viewModel.SetStatusMessage("No se pudo desconectar Epic. Vuelve a intentarlo."); }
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
