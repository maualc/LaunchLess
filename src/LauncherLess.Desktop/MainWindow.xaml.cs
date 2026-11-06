using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Connectivity;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Win32;
using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Navigation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public partial class MainWindow : Window
{
    private const double MaxConnectionContentWidth = 1200;
    private const double TwoColumnConnectionBreakpoint = 1000;
    private readonly MainViewModel _viewModel;
    private readonly SteamWebApiClient _steamApi;
    private readonly LibraryStore _store;
    private readonly StorageInventoryService _storageInventoryService = new();
    private CancellationTokenSource? _storageRefreshCancellation;
    private bool _closingSessions;
    private bool _sessionsStopped;
    private bool _allowExit;
    private bool _loadingSettings;
    private bool _synchronizingLanguageSelection;
    private bool _profileIconReady;
    private bool _desktopSidebarCollapsed;
    private string _desktopSidebarContentMode = "all";
    private bool _closeToTrayOnWindowClose = true;
    private ConsoleAccessibilitySettings _consoleAccessibilitySettings = new();
    private readonly Dictionary<string, string> _downloadNotificationStates = new(StringComparer.Ordinal);
    private readonly object _downloadNotificationGate = new();
    public Task Initialization { get; private set; } = Task.CompletedTask;
    private readonly CancellationTokenSource _exitCancellation = new();
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly SyncCoordinator _syncCoordinator;
    private readonly DispatcherTimer _syncTimer;
    private readonly DispatcherTimer _offerCarouselTimer;
    private readonly Stopwatch _offerCarouselElapsed = new();
    private static readonly TimeSpan OfferCarouselDuration = TimeSpan.FromSeconds(8);
    private bool _offerHeroMouseWithin;
    private bool _offerHeroKeyboardFocusWithin;
    private readonly LibraryBackupService _backupService;
    private readonly IsThereAnyDealCredentialStore _offersCredentials;
    private readonly OffersCatalogService _offersService;
    private readonly LibraryOperationGate _libraryOperationGate = new();
    private readonly StoreAuthenticationCoordinator _storeAuthenticationCoordinator = new();
    private Forms.ToolStripMenuItem? _syncPauseMenuItem;

    public System.Collections.ObjectModel.ObservableCollection<StorageDriveSummary> StorageDrives { get; } = [];

    public MainWindow() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db"))
    {
    }

    public MainWindow(string databasePath) : this(databasePath, new LibraryStore(databasePath))
    {
    }

    internal MainWindow(string databasePath, LibraryStore initializedStore)
    {
        InitializeComponent();
        InitializeDesktopWindowBounds();
        var store = _store = initializedStore;
        _backupService = new LibraryBackupService(store);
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
            new EpicPromotionsOffersProvider());
        _offerPriceWatch = new OfferPriceWatchService(store, _offersCache, _offersCredentials, new IsThereAnyDealOffersProvider());
        _viewModel = new MainViewModel(store, new GameLaunchService(store), steam, steamCredentials, databasePath, offersService);
        _viewModel.DownloadJobChanged += Downloads_JobChanged;
        InitializeStorefronts();
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        _viewModel.OffersFeedUpdated += feed => _ = Dispatcher.BeginInvoke(new Action(() => _viewModel.ApplyOffersFeed(feed)));
        _viewModel.OfferEditorialViewAllRequested += OfferEditorialViewAllRequested;
        _viewModel.AddGameRequested += AddGameRequested;
        _viewModel.DownloadSetupRequested += ViewModel_DownloadSetupRequested;
        _viewModel.DownloadScheduleRequested += ViewModel_DownloadScheduleRequested;
        _viewModel.GogAuthenticationRequested += ViewModel_GogAuthenticationRequested;
        _viewModel.EditGameRequested += EditGameRequested;
        _viewModel.ManageGroupsRequested += ManageGroupsRequested;
        _viewModel.ThemeChanged += ApplyTheme;
        _viewModel.AccentChanged += ApplyAccent;
        _viewModel.CoverSizeChanged += ApplyCoverSize;
        _viewModel.DensityChanged += ApplyDensity;
        _syncCoordinator = new SyncCoordinator(store,
            provider => (provider == "Steam" ? _viewModel.IsSteamLibraryConnected : _viewModel.IsEpicConnected),
            (provider, ct) => provider == "Steam" ? _viewModel.SyncSteamInBackgroundAsync(ct) : _viewModel.SyncEpicInBackgroundAsync(ct),
            (provider, full, ct) => _viewModel.SyncAchievementsInBackgroundAsync(provider, full, ct),
            new WindowsConnectivityMonitor(),
            syncOffers: async ct =>
            {
                var result = await _viewModel.RefreshOffersInBackgroundAsync(ct);
                await Dispatcher.InvokeAsync(() => _viewModel.ApplyOffersFeed(result.Feed));
                await CheckOfferPricesAndNotifyAsync(ct);
                return result.Feed.Offers.Count;
            },
            offersNeedContinuation: ct => _offersService.HasPendingCatalogsAsync(
                _viewModel.CurrentOfferCountry, _viewModel.CurrentOfferStoreIds, ct),
            canSyncAchievements: provider => (provider == "Steam" ? _viewModel.IsSteamConnected : _viewModel.IsEpicConnected));
        _viewModel.OffersManuallyRefreshed += items => _ = RecordManualOfferRefreshAsync(items);
        _trayIcon = CreateTrayIcon();
        _syncCoordinator.ReconnectRequired += provider => _ = ShowReconnectNotificationAsync(provider);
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
        _offerCarouselTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _offerCarouselTimer.Tick += (_, _) =>
        {
            var elapsed = _offerCarouselElapsed.Elapsed;
            _viewModel.SetFeaturedRotationProgressPercent(elapsed.TotalMilliseconds / OfferCarouselDuration.TotalMilliseconds * 100d);
            if (elapsed < OfferCarouselDuration) return;
            _offerCarouselTimer.Stop();
            _offerCarouselElapsed.Reset();
            _viewModel.MoveFeaturedOffer(1);
        };
        _viewModel.PropertyChanged += OffersViewModel_PropertyChanged;
        DataContext = _viewModel;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.F11) { OpenControllerMode(); e.Handled = true; } };
        InitializeLibraryPresentation();
        Loaded += Window_Loaded;
        Activated += Window_Activated;
        Deactivated += Window_Deactivated;
        SizeChanged += Window_SizeChanged;
        Closing += Window_Closing;
        Closed += async (_, _) =>
        {
            _exitCancellation.Cancel();
            _controllerWindow?.Close();
            _storefrontView.Dispose();
            _syncTimer.Stop();
            _offerCarouselTimer.Stop();
            _offerCarouselElapsed.Stop();
            _syncCoordinator.StatusChanged -= SyncCoordinator_StatusChanged;
            LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
            _viewModel.OfferEditorialViewAllRequested -= OfferEditorialViewAllRequested;
            _viewModel.DownloadJobChanged -= Downloads_JobChanged;
            _viewModel.DownloadSetupRequested -= ViewModel_DownloadSetupRequested;
            _viewModel.DownloadScheduleRequested -= ViewModel_DownloadScheduleRequested;
            _viewModel.GogAuthenticationRequested -= ViewModel_GogAuthenticationRequested;
            _viewModel.PropertyChanged -= OffersViewModel_PropertyChanged;
            await _viewModel.Downloads.DisposeAsync();
            await _syncCoordinator.DisposeAsync();
            _storefrontSessions.Dispose();
            _offerPriceWatch.Dispose();
            _exitCancellation.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            Microsoft.Win32.SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
            Microsoft.Win32.SystemEvents.TimeChanged -= SystemEvents_TimeChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
            _viewModel.Dispose();
            _steamApi.Dispose();
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        Microsoft.Win32.SystemEvents.TimeChanged += SystemEvents_TimeChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        Application.Current.SessionEnding += (_, _) => _allowExit = true;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try { await (Initialization = InitializeWindowAsync()); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { StartupDiagnostics.ReportFailure(error); }
    }

    private async Task InitializeWindowAsync()
    {
        var ct = _exitCancellation.Token;
        _viewModel.SetIsThereAnyDealApiKeyConfigured(_offersCredentials.IsConfigured);
        await _viewModel.LoadAsync();
        await LoadDesktopSidebarStateAsync(ct);
        _profileIconReady = true;
        await LauncherLess.Desktop.Presentation.ProfileAvatarIcon.RefreshAsync(DesktopProfileIcon, _store);
        ct.ThrowIfCancellationRequested();
        await _viewModel.InitializeDownloadsAsync(ct);
        ct.ThrowIfCancellationRequested();
        await _storefrontSessions.InitializeAsync(ct);
        if (_viewModel.OffersAutoRefreshEnabled) _ = BootstrapMissingOfferSourcesAsync();
        await DeliverPendingOfferNotificationsAsync(ct);
        await LoadSettingsControlsAsync();
        ct.ThrowIfCancellationRequested();
        _syncTimer.Start();
        UpdateOffersHeroLayout();
        UpdateOfferCarouselTimer();
        UpdateSyncPresentation(_syncCoordinator.Status);
        _ = _syncCoordinator.TickAsync();
        if (await _store.GetPreferenceAsync("controller.startup") == "true" && IsVisible) OpenControllerMode();
    }

    private async void ViewModel_DownloadSetupRequested(object? sender, DownloadSetupRequestedEventArgs e)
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
            MessageBox.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("Descargas"), MessageBoxButton.OK, MessageBoxImage.Warning);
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
            MessageBox.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("Schedule download"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ViewModel_GogAuthenticationRequested(object? sender, EventArgs e)
    {
        await ConnectGogDownloadsInteractivelyAsync();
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
            MessageBox.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("Conectar cuenta GOG"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private async Task BootstrapMissingOfferSourcesAsync()
    {
        try
        {
            if (!await _offersService.HasMissingStoreSourceCacheAsync(
                    _viewModel.CurrentOfferCountry, _viewModel.CurrentOfferStoreIds, _exitCancellation.Token)) return;
            var result = await _viewModel.RefreshOffersInBackgroundAsync(_exitCancellation.Token);
            await Dispatcher.InvokeAsync(() => _viewModel.ApplyOffersFeed(result.Feed));
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private async Task LoadSettingsControlsAsync()
    {
        _loadingSettings = true;
        try
        {
            _syncCoordinator.IsPaused = string.Equals(await _store.GetPreferenceAsync("sync.paused"), "true", StringComparison.OrdinalIgnoreCase);
            SyncPauseToggle.IsChecked = _syncCoordinator.IsPaused;
            if (_syncPauseMenuItem is { } pauseMenu)
            {
                pauseMenu.Checked = _syncCoordinator.IsPaused;
                pauseMenu.Text = LocalizationService.Translate(_syncCoordinator.IsPaused ? "Reanudar sincronización automática" : "Pausar sincronización automática");
            }
            AutoSyncToggle.IsChecked = !string.Equals(await _store.GetPreferenceAsync("sync.enabled"), "false", StringComparison.OrdinalIgnoreCase);
            SyncIntervalCombo.SelectedItem = await _store.GetPreferenceAsync("sync.intervalHours") ?? "4";
            var savedLanguage = await _store.GetPreferenceAsync(LocalizationService.PreferenceKey);
            LanguageCombo.SelectedValue = LocalizationService.NormalizeCode(savedLanguage ?? LocalizationService.CurrentCode);
            StartWithWindowsToggle.IsChecked = StartupRegistryService.IsEnabled();
            StartInTrayToggle.IsChecked = string.Equals(await _store.GetPreferenceAsync("startup.tray"), "true", StringComparison.OrdinalIgnoreCase);
            _closeToTrayOnWindowClose = !string.Equals(await _store.GetPreferenceAsync("startup.closeToTray"), "false", StringComparison.OrdinalIgnoreCase);
            CloseToTrayToggle.IsChecked = _closeToTrayOnWindowClose;
            var sidebarContentMode = await _store.GetPreferenceAsync("desktop.sidebarContent");
            _desktopSidebarContentMode = string.Equals(sidebarContentMode, "quick", StringComparison.OrdinalIgnoreCase) ? "quick" : "all";
            DesktopSidebarContentModeCombo.SelectedValue = _desktopSidebarContentMode;
            SetDesktopSidebarContentMode(_desktopSidebarContentMode);

            InstallFolderInput.Text = await _store.GetPreferenceAsync("downloads.installRoot")
                ?? Services.Downloads.DownloadQueueManager.DefaultInstallRoot;
            GogContentLanguageCombo.ItemsSource = DownloadContentLanguage.SupportedCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray();
            GogContentLanguageCombo.SelectedItem = DownloadContentLanguage.RequireSupported(
                await _store.GetPreferenceAsync("downloads.language") ?? DownloadContentLanguage.DefaultCode);

            ConsoleStartupToggle.IsChecked = string.Equals(await _store.GetPreferenceAsync("controller.startup"), "true", StringComparison.OrdinalIgnoreCase);
            var labels = await _store.GetPreferenceAsync("controller.labels");
            SelectComboItemByTag(ControllerLabelsCombo, string.IsNullOrWhiteSpace(labels) ? "automatic" : labels);
            _consoleAccessibilitySettings = await ConsoleAccessibilitySettings.LoadAsync(_store);
            SelectComboItemByTag(NavigationRepeatCombo, ConsoleAccessibilitySettings.RepeatValue(_consoleAccessibilitySettings.NavigationRepeat));
            SelectComboItemByTag(ConsoleTextScaleCombo, _consoleAccessibilitySettings.TextScale.ToString(CultureInfo.InvariantCulture));
            SelectComboItemByTag(ConsoleFocusStyleCombo, ConsoleAccessibilitySettings.FocusStyleValue(_consoleAccessibilitySettings.FocusStyle));
            SelectComboItemByTag(ConsoleFocusColorCombo, ConsoleAccessibilitySettings.FocusColorValue(_consoleAccessibilitySettings.FocusColor));
            ConsoleBoldTextToggle.IsChecked = _consoleAccessibilitySettings.BoldText;
            ConsoleHighContrastToggle.IsChecked = _consoleAccessibilitySettings.HighContrast;
            ConsoleStrongFocusToggle.IsChecked = _consoleAccessibilitySettings.StrongFocus;
            ConsoleFocusCoverZoomToggle.IsChecked = _consoleAccessibilitySettings.FocusCoverZoom;
            ConsoleAnimateBackgroundToggle.IsChecked = _consoleAccessibilitySettings.AnimateBackground;
            ConsoleReducedMotionToggle.IsChecked = string.Equals(await _store.GetPreferenceAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);

            NotifyReconnectToggle.IsChecked = await ReadBooleanPreferenceAsync("notifications.reconnect", true);
            NotifyPriceAlertsToggle.IsChecked = await ReadBooleanPreferenceAsync("notifications.priceAlerts", true);
            NotifyDownloadsCompletedToggle.IsChecked = await ReadBooleanPreferenceAsync("notifications.downloadCompleted", true);
            NotifyDownloadsFailedToggle.IsChecked = await ReadBooleanPreferenceAsync("notifications.downloadFailed", true);
            lock (_downloadNotificationGate)
            {
                foreach (var job in _viewModel.Downloads.Jobs)
                    _downloadNotificationStates[job.Id] = job.State;
            }
            SettingsCategoryList.SelectedIndex = 0;
            UpdateSettingsCategoryPage();
        }
        finally { _loadingSettings = false; }
    }

    private void SettingsCategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSettingsCategoryPage();

    private void UpdateSettingsCategoryPage()
    {
        if (SettingsCategoryPages is null || SettingsCategoryList?.SelectedItem is not ListBoxItem { Tag: string selectedTag }) return;
        foreach (var page in SettingsCategoryPages.Children.OfType<FrameworkElement>())
            page.Visibility = string.Equals(page.Tag as string, selectedTag, StringComparison.Ordinal)
                ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll?.ScrollToTop();
        if (selectedTag == "storage") _ = RefreshStorageInventoryAsync();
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

    private async Task<bool> ReadBooleanPreferenceAsync(string key, bool defaultValue)
    {
        var value = await _store.GetPreferenceAsync(key);
        return value is null ? defaultValue : string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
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
        if (_syncPauseMenuItem is { } pauseMenu)
        {
            pauseMenu.Checked = _syncCoordinator.IsPaused;
            pauseMenu.Text = LocalizationService.Translate(_syncCoordinator.IsPaused
                ? "Reanudar sincronización automática" : "Pausar sincronización automática");
        }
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
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = LocalizationService.Translate("Choose the default folder for managed installs."),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        try
        {
            if (Directory.Exists(InstallFolderInput.Text)) dialog.SelectedPath = InstallFolderInput.Text;
            if (dialog.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;
            var selectedPath = Path.GetFullPath(dialog.SelectedPath);
            InstallFolderInput.Text = selectedPath;
            await SaveSettingPreferenceAsync("downloads.installRoot", selectedPath);
            await RefreshStorageInventoryAsync();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, LocalizationService.Translate("Could not change folder"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task RefreshStorageInventoryAsync()
    {
        _storageRefreshCancellation?.Cancel();
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _storageRefreshCancellation = refresh;
        StorageScanProgress.Visibility = Visibility.Visible;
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
            nameof(ConsoleFocusCoverZoomToggle) => ConsoleAccessibilitySettings.FocusCoverZoomKey,
            nameof(ConsoleAnimateBackgroundToggle) => ConsoleAccessibilitySettings.AnimateBackgroundKey,
            nameof(ConsoleReducedMotionToggle) => "controller.reducedMotion",
            _ => null
        };
        if (key is null) return;
        _consoleAccessibilitySettings = checkBox.Name switch
        {
            nameof(ConsoleBoldTextToggle) => _consoleAccessibilitySettings with { BoldText = value },
            nameof(ConsoleHighContrastToggle) => _consoleAccessibilitySettings with { HighContrast = value },
            nameof(ConsoleStrongFocusToggle) => _consoleAccessibilitySettings with { StrongFocus = value },
            nameof(ConsoleFocusCoverZoomToggle) => _consoleAccessibilitySettings with { FocusCoverZoom = value },
            nameof(ConsoleAnimateBackgroundToggle) => _consoleAccessibilitySettings with { AnimateBackground = value },
            _ => _consoleAccessibilitySettings
        };
        await SaveSettingPreferenceAsync(key, value ? "true" : "false");
    }

    private async void NotificationToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not CheckBox checkBox) return;
        var key = checkBox.Name switch
        {
            nameof(NotifyReconnectToggle) => "notifications.reconnect",
            nameof(NotifyPriceAlertsToggle) => "notifications.priceAlerts",
            nameof(NotifyDownloadsCompletedToggle) => "notifications.downloadCompleted",
            nameof(NotifyDownloadsFailedToggle) => "notifications.downloadFailed",
            _ => null
        };
        if (key is not null) await SaveSettingPreferenceAsync(key, checkBox.IsChecked == true ? "true" : "false");
    }

    private async Task ShowReconnectNotificationAsync(string provider)
    {
        if (!await ReadBooleanPreferenceAsync("notifications.reconnect", true) || _exitCancellation.IsCancellationRequested) return;
        await Dispatcher.InvokeAsync(() => _trayIcon.ShowBalloonTip(5000,
            LocalizationService.Translate("Vuelve a conectar tu cuenta"),
            LocalizationService.Format("La sincronización de {0} necesita que conectes la cuenta.", provider),
            Forms.ToolTipIcon.Warning));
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
        await Dispatcher.InvokeAsync(() => _trayIcon.ShowBalloonTip(6000,
            LocalizationService.Translate(completed ? "Download finished" : "Download failed"),
            LocalizationService.Format(completed ? "Download finished: {0}" : "Download failed: {0}", title),
            completed ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Error));
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowExit && _sessionsStopped) return;
        e.Cancel = true;
        if (!_allowExit && _closeToTrayOnWindowClose) { Hide(); UpdateOfferCarouselTimer(); return; }
        _allowExit = true;
        if (_closingSessions) return;
        _closingSessions = true;
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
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

    private async void Window_Activated(object? sender, EventArgs e)
    {
        UpdateOfferCarouselTimer();
        if (StorefrontsTab.IsSelected)
        {
            _storefrontView.ActivatePresentation();
            _ = _storefrontView.EnsureInitialPageAsync();
        }
        if (_viewModel.IsEpicConnected && !_exitCancellation.IsCancellationRequested)
        {
            var imported = await _viewModel.ImportEpicRecentGamesAsync(_exitCancellation.Token);
            if (imported > 0) await _viewModel.RefreshAsync(_exitCancellation.Token);
        }
        if (_profileIconReady) await LauncherLess.Desktop.Presentation.ProfileAvatarIcon.RefreshAsync(DesktopProfileIcon, _store);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        UpdateOfferCarouselTimer();
        var storefrontPopupIsActive = Application.Current.Windows.OfType<Window>()
            .Any(window => window != this && window.Owner == this && window.IsVisible && window.IsActive);
        if (!storefrontPopupIsActive) _storefrontView.Deactivate();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOffersHeroLayout();

    private void MainPages_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _viewModel is null || _offerCarouselTimer is null) return;
        if (!ReferenceEquals(e.OriginalSource, MainPages)) return;
        if (!StorefrontsTab.IsSelected && _storefrontView is not null)
            _storefrontView.ReleaseBrowserViews();
        if (OffersTab.IsSelected) _viewModel.RefreshOfferExpiry();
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
        }
        if (e.PropertyName is nameof(MainViewModel.SelectedFeaturedOffer)
            or nameof(MainViewModel.HasFeaturedOffers) or nameof(MainViewModel.CanMoveFeaturedOffers))
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateFeaturedSideItemLayout();
                UpdateOfferCarouselTimer();
            }));
    }

    private void UpdateOffersHeroLayout()
    {
        if (!IsInitialized) return;
        var compact = ActualWidth < 1280;
        var compactToolbar = ActualWidth < 1320;
        OffersHeader.RowDefinitions[1].Height = compactToolbar ? GridLength.Auto : new GridLength(0);
        Grid.SetRow(OffersToolbar, compactToolbar ? 1 : 0);
        Grid.SetColumn(OffersToolbar, compactToolbar ? 0 : 2);
        Grid.SetColumnSpan(OffersToolbar, compactToolbar ? 5 : 1);
        OffersToolbar.Margin = compactToolbar ? new Thickness(0, 8, 0, 0) : new Thickness(0, 0, 10, 0);
        Grid.SetRow(OffersKindFilter, compactToolbar ? 1 : 0);
        Grid.SetColumn(OffersKindFilter, compactToolbar ? 5 : 4);
        OffersHero.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(224);
        HeroSelectorPanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        OffersHeroCompactSelector.Height = compact ? 78 : 0;
        OffersHeroCompactSelector.Margin = compact ? new Thickness(0, 0, 0, 24) : new Thickness(0);
        OffersHero.Height = Math.Clamp(ActualHeight * (compact ? 0.41 : 0.45), compact ? 325 : 350, 430);
        UpdateFeaturedSideItemLayout();
        UpdateOfferEditorialLayout();
        UpdateOfferCarouselTimer();
    }

    private void HeroSelectorPanel_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateFeaturedSideItemLayout(e.NewSize.Height);

    private void HeroSelectorPanel_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => e.Handled = true;

    private void UpdateFeaturedSideItemLayout(double? measuredPanelHeight = null)
    {
        if (!IsInitialized) return;

        var count = _viewModel.FeaturedOfferListings.Count;
        if (count == 0) return;

        const double selectorVerticalPadding = 24; // panel padding, ListBox inset and display-scaling slack
        const double itemVerticalChrome = 10; // item margin, template padding and border
        var panelHeight = measuredPanelHeight is > 0 ? measuredPanelHeight.Value : OffersHero.Height;
        var availableHeight = Math.Max(0, panelHeight - selectorVerticalPadding);
        _viewModel.SetFeaturedSideItemHeight(availableHeight / count - itemVerticalChrome);
    }

    private void OffersContentScroller_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOfferEditorialLayout();

    private void OffersContentScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, OffersContentScroller) && e.ViewportWidthChange != 0)
            UpdateOfferEditorialLayout();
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
        var mayRotate = IsVisible && IsActive && OffersTab.IsSelected && _viewModel.CanMoveFeaturedOffers
            && !_offerHeroMouseWithin && !_offerHeroKeyboardFocusWithin && SystemParameters.ClientAreaAnimation;
        if (mayRotate)
        {
            if (!_offerCarouselTimer.IsEnabled)
            {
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
        menu.Items.Add(LocalizationService.Translate("Abrir LauncherLess"), null, (_, _) => BringToFront());
        menu.Items.Add(LocalizationService.Translate("Sincronizar ahora"), null, async (_, _) => await _syncCoordinator.SyncNowAsync());
        _syncStatusMenuItem = new Forms.ToolStripMenuItem(LocalizationService.Translate("Sincronización lista")) { Enabled = false };
        menu.Items.Add(_syncStatusMenuItem);
        _cancelPendingSyncMenuItem = new Forms.ToolStripMenuItem(LocalizationService.Translate("Cancelar sincronización pendiente")) { Enabled = false };
        _cancelPendingSyncMenuItem.Click += (_, _) => _syncCoordinator.CancelPendingManualSync();
        menu.Items.Add(_cancelPendingSyncMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var pause = new Forms.ToolStripMenuItem(LocalizationService.Translate("Pausar sincronización automática")) { CheckOnClick = true };
        _syncPauseMenuItem = pause;
        pause.CheckedChanged += async (_, _) =>
        {
            if (_syncCoordinator.IsPaused == pause.Checked) return;
            _syncCoordinator.IsPaused = pause.Checked;
            await _store.SetPreferenceAsync("sync.paused", pause.Checked ? "true" : "false");
            pause.Text = LocalizationService.Translate(pause.Checked ? "Reanudar sincronización automática" : "Pausar sincronización automática");
        };
        menu.Items.Add(pause);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(LocalizationService.Translate("Salir"), null, async (_, _) => await ExitFromTrayAsync());
        var icon = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = LocalizationService.Translate("LauncherLess está en ejecución"), ContextMenuStrip = menu, Visible = true };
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
        if (e.Category is Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_viewModel.ThemePreference == "system") ApplyTheme("system");
                UpdateOfferCarouselTimer();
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
            MessageBox.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo guardar el idioma"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => LocalizationService_LanguageChanged(sender, e)));
            return;
        }

        _viewModel.RefreshLocalizedPresentation();
        _storefrontView.RefreshLocalization();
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
        catch (Exception error) { MessageBox.Show(this, error.Message, "No se pudo cambiar el inicio de Windows", MessageBoxButton.OK, MessageBoxImage.Warning); StartWithWindowsToggle.IsChecked = StartupRegistryService.IsEnabled(); }
        await _store.SetPreferenceAsync("startup.enabled", StartWithWindowsToggle.IsChecked == true ? "true" : "false");
    }

    private async void StartInTrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        await _store.SetPreferenceAsync("startup.tray", StartInTrayToggle.IsChecked == true ? "true" : "false");
        if (StartWithWindowsToggle.IsChecked == true)
            try { StartupRegistryService.SetEnabled(true, StartInTrayToggle.IsChecked == true); }
            catch (Exception error) { MessageBox.Show(this, error.Message, "No se pudo actualizar el inicio de Windows", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, LocalizationService.Translate("Restaurar el tema, el color, la biblioteca y la sincronización automática a sus valores iniciales?"), LocalizationService.Translate("Restaurar ajustes"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _loadingSettings = true;
        _viewModel.ThemePreference = "dark";
        _viewModel.AccentPreference = "steam";
        _viewModel.CustomAccentHex = "#66C0F4";
        _viewModel.CoverSizePreference = "medium";
        _viewModel.DensityPreference = "comfortable";
        _viewModel.SelectedSort = "alphabetical";
        _viewModel.ShowRecent = _viewModel.ShowShelf = _viewModel.ShowStats = true;
        DesktopSidebarContentModeCombo.SelectedValue = "all";
        SetDesktopSidebarContentMode("all");
        AutoSyncToggle.IsChecked = true; SyncIntervalCombo.SelectedItem = "4";
        StartWithWindowsToggle.IsChecked = false; StartInTrayToggle.IsChecked = false;
        CloseToTrayToggle.IsChecked = true; _closeToTrayOnWindowClose = true;
        _syncCoordinator.IsPaused = false;
        SyncPauseToggle.IsChecked = false;
        if (_syncPauseMenuItem is { } pauseMenu) { pauseMenu.Checked = false; pauseMenu.Text = LocalizationService.Translate("Pausar sincronización automática"); }
        ConsoleStartupToggle.IsChecked = false;
        _consoleAccessibilitySettings = new ConsoleAccessibilitySettings();
        SelectComboItemByTag(ControllerLabelsCombo, "automatic");
        SelectComboItemByTag(NavigationRepeatCombo, "normal");
        SelectComboItemByTag(ConsoleTextScaleCombo, "100");
        SelectComboItemByTag(ConsoleFocusStyleCombo, "frame");
        SelectComboItemByTag(ConsoleFocusColorCombo, "blue");
        ConsoleBoldTextToggle.IsChecked = false;
        ConsoleHighContrastToggle.IsChecked = false;
        ConsoleStrongFocusToggle.IsChecked = false;
        ConsoleReducedMotionToggle.IsChecked = false;
        ConsoleFocusCoverZoomToggle.IsChecked = true;
        ConsoleAnimateBackgroundToggle.IsChecked = true;
        NotifyReconnectToggle.IsChecked = true;
        NotifyPriceAlertsToggle.IsChecked = true;
        NotifyDownloadsCompletedToggle.IsChecked = true;
        NotifyDownloadsFailedToggle.IsChecked = true;
        InstallFolderInput.Text = Services.Downloads.DownloadQueueManager.DefaultInstallRoot;
        GogContentLanguageCombo.SelectedItem = DownloadContentLanguage.DefaultCode;
        _viewModel.EpicOnlyInstalled = false;
        _loadingSettings = false;
        try { StartupRegistryService.SetEnabled(false, false); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "No se pudo cambiar el inicio de Windows", MessageBoxButton.OK, MessageBoxImage.Warning); }
        await _store.SetPreferenceAsync("sync.enabled", "true");
        await _store.SetPreferenceAsync("sync.intervalHours", "4");
        await _store.SetPreferenceAsync("sync.paused", "false");
        await _store.SetPreferenceAsync("startup.enabled", "false");
        await _store.SetPreferenceAsync("startup.tray", "false");
        await _store.SetPreferenceAsync("startup.closeToTray", "true");
        await _store.SetPreferenceAsync("desktop.sidebarContent", "all");
        await _store.SetPreferenceAsync("controller.startup", "false");
        await _store.SetPreferenceAsync("controller.labels", "automatic");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.TextScaleKey, "100");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.BoldTextKey, "false");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.HighContrastKey, "false");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.StrongFocusKey, "false");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.FocusCoverZoomKey, "true");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.AnimateBackgroundKey, "true");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.NavigationRepeatKey, "normal");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.FocusStyleKey, "frame");
        await _store.SetPreferenceAsync(ConsoleAccessibilitySettings.FocusColorKey, "blue");
        await _store.SetPreferenceAsync("controller.reducedMotion", "false");
        await _store.SetPreferenceAsync("notifications.reconnect", "true");
        await _store.SetPreferenceAsync("notifications.priceAlerts", "true");
        await _store.SetPreferenceAsync("notifications.downloadCompleted", "true");
        await _store.SetPreferenceAsync("notifications.downloadFailed", "true");
        await _store.SetPreferenceAsync("downloads.installRoot", Services.Downloads.DownloadQueueManager.DefaultInstallRoot);
        await _store.SetPreferenceAsync("downloads.language", DownloadContentLanguage.DefaultCode);
        await _viewModel.Downloads.SetQueuePausedAsync(false);
        await _viewModel.Downloads.SetMaxDownloadBytesPerSecondAsync(0);
        if (SettingsCategoryList.SelectedItem is ListBoxItem { Tag: "storage" })
            await RefreshStorageInventoryAsync();
        _viewModel.SetStatusMessage("Se restauraron los ajustes predeterminados.");
    }

    private async void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "LauncherLess backup (*.llbackup)|*.llbackup", DefaultExt = ".llbackup", AddExtension = true, FileName = $"LauncherLess-{DateTime.Now:yyyy-MM-dd}.llbackup" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await using var maintenance = await EnterBackupMaintenanceAsync(_exitCancellation.Token);
            await _backupService.ExportAsync(dialog.FileName);
            _viewModel.SetStatusMessage("Copia de seguridad exportada. Incluye juegos, sesiones, logros, preferencias e imágenes personalizadas manuales; las cuentas deben volver a conectarse al restaurarla.");
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { MessageBox.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo exportar la copia"), MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "LauncherLess backup (*.llbackup)|*.llbackup", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var preview = await _backupService.InspectAsync(dialog.FileName);
            if (_exitCancellation.IsCancellationRequested) return;
            var details = LocalizationService.Format("Copia {0} · {1}\n{2} juegos · {3} copias · {4} sesiones · {5} logros · esquema {6}.\n\nSí: reemplazar la biblioteca actual.\nNo: combinarla con la biblioteca actual.\nCancelar: no cambiar nada.",
                preview.ApplicationVersion, preview.CreatedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                preview.Games.ToString("N0", CultureInfo.CurrentCulture), preview.Copies.ToString("N0", CultureInfo.CurrentCulture),
                preview.Sessions.ToString("N0", CultureInfo.CurrentCulture), preview.Achievements.ToString("N0", CultureInfo.CurrentCulture), preview.SchemaVersion);
            var choice = MessageBox.Show(this, details, LocalizationService.Translate("Restaurar copia de seguridad"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel) return;
            if (choice == MessageBoxResult.No)
            {
                var merge = await _backupService.InspectMergeAsync(dialog.FileName);
                if (_exitCancellation.IsCancellationRequested) return;
                if (merge.GroupingConflicts > 0)
                {
                    MessageBox.Show(this, LocalizationService.Format("La copia contiene {0} juego(s) cuyas copias corresponden a varios grupos de esta biblioteca. No se han cambiado datos; separa o agrupa esas copias y vuelve a revisar el respaldo.", merge.GroupingConflicts), LocalizationService.Translate("Hay grupos incompatibles"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var conflictExamples = merge.ExampleTitleConflicts.Count == 0 ? "" : "\n\n" + LocalizationService.Format("Títulos distintos:\n{0}", string.Join("\n", merge.ExampleTitleConflicts));
                var mergeDetails = LocalizationService.Format("Juegos nuevos: {0} · coincidentes: {1}\nConflictos de título: {2} · de portada: {3}\nConflictos manuales de metadatos e imágenes: {4}\nSesiones nuevas: {5}\n\nSe conservarán títulos, portadas y grupos actuales en los juegos coincidentes. Se unirán etiquetas, colecciones y favoritos; las horas de tienda tomarán la observación más reciente.{6}\n\n¿Combinar esta copia?",
                    merge.NewGames.ToString("N0", CultureInfo.CurrentCulture), merge.MatchingGames.ToString("N0", CultureInfo.CurrentCulture),
                    merge.TitleConflicts.ToString("N0", CultureInfo.CurrentCulture), merge.CoverConflicts.ToString("N0", CultureInfo.CurrentCulture),
                    merge.MetadataConflicts.ToString("N0", CultureInfo.CurrentCulture), merge.NewSessions.ToString("N0", CultureInfo.CurrentCulture), conflictExamples);
                if (MessageBox.Show(this, mergeDetails, LocalizationService.Translate("Vista previa de la combinación"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            }
            await _viewModel.StopDownloadsForLibraryMaintenanceAsync();
            try
            {
                await using var maintenance = await EnterBackupMaintenanceAsync(_exitCancellation.Token);
                if (choice == MessageBoxResult.Yes)
                {
                    await _backupService.RestoreReplaceAsync(dialog.FileName);
                    await _viewModel.InvalidateEpicSessionAfterLibraryReplaceAsync(CancellationToken.None);
                }
                else await _backupService.RestoreMergeAsync(dialog.FileName);
                await _viewModel.LoadAsync();
                await LoadSettingsControlsAsync();
                _viewModel.SetStatusMessage(choice == MessageBoxResult.Yes
                    ? "Biblioteca restaurada. Las cuentas están desconectadas; vuelve a conectarlas y verifica las rutas instaladas. Se creó una copia automática anterior a la restauración."
                    : "Biblioteca combinada. Se conservaron tus cuentas y agrupaciones actuales; se creó una copia automática anterior al cambio.");
            }
            finally { await _viewModel.RestartDownloadsAfterLibraryMaintenanceAsync(CancellationToken.None); }
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { MessageBox.Show(this, error.Message, "No se pudo restaurar la copia", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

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
        try { await _store.SetPreferenceAsync("desktop.sidebarCollapsed", collapsed ? "true" : "false", _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage("No se pudo guardar el estado de la barra lateral."); }
    }

    private async Task LoadDesktopSidebarStateAsync(CancellationToken cancellationToken)
    {
        var collapsed = string.Equals(await _store.GetPreferenceAsync("desktop.sidebarCollapsed", cancellationToken), "true", StringComparison.OrdinalIgnoreCase);
        SetDesktopSidebarCollapsed(collapsed);
    }

    private void SetDesktopSidebarCollapsed(bool collapsed)
    {
        _desktopSidebarCollapsed = collapsed;
        DesktopSidebarColumn.Width = new GridLength(collapsed ? 64 : 240);
        DesktopSidebarToggleIcon.Data = System.Windows.Media.Geometry.Parse(collapsed ? "M9,4 L17,12 L9,20" : "M15,4 L7,12 L15,20");
        DesktopSidebarToggleLabel.Text = LocalizationService.Translate(collapsed ? "Expand navigation" : "Collapse navigation");
        System.Windows.Automation.AutomationProperties.SetName(DesktopSidebarToggleButton, DesktopSidebarToggleLabel.Text);

        (Button Button, TextBlock Label)[] items =
        [
            (DesktopSidebarToggleButton, DesktopSidebarToggleLabel), (DesktopLibraryButton, DesktopLibraryLabel), (DesktopOffersButton, DesktopOffersLabel),
            (DesktopStoresButton, DesktopStoresLabel), (DesktopConnectionsButton, DesktopConnectionsLabel),
            (DesktopConsoleButton, DesktopConsoleLabel), (DesktopAddGameButton, DesktopAddGameLabel)
        ];
        foreach (var (button, label) in items)
        {
            label.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            button.HorizontalContentAlignment = collapsed ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            button.Padding = collapsed ? new Thickness(0) : new Thickness(11, 0, 11, 0);
        }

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
            _viewModel.SetStatusMessage(LocalizationService.Translate("No available copy"));
            return;
        }
        _viewModel.SelectedGame = current;
        _viewModel.SelectedGameCopy = copy;
        await _viewModel.LaunchGameCommand.ExecuteAsync();
    }

    private void ClearOfferSearch_Click(object sender, RoutedEventArgs e)
    {
        OfferSearchInput.Clear();
        OfferSearchInput.Focus();
    }

    private void SearchLibrary_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        _viewModel.SelectedPageIndex = 0;
        _viewModel.IsLibraryHome = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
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

    private async void AddGameRequested(object? sender, EventArgs e)
    {
        var dialog = new AddGameWindow { Owner = this };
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

        var credentials = new LauncherLess.Desktop.Services.Metadata.IgdbCredentialStore(_store);
        using var provider = new LauncherLess.Desktop.Services.Metadata.IgdbMetadataProvider(credentials);
        using var images = new LauncherLess.Desktop.Services.Metadata.MetadataImageStore(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        var metadata = new LauncherLess.Desktop.Services.Metadata.GameMetadataService(_store, provider, images, _libraryOperationGate, credentials, _exitCancellation.Token);
        var editedId = _viewModel.SelectedGame.Id;
        var dialog = new GameEditorWindow(_store, _viewModel.SelectedGame, metadata, _libraryOperationGate) { Owner = this };
        dialog.ShowDialog();
        await _viewModel.RefreshAsync(preserveGallery: true);
        if (dialog.OrganizeCopiesRequested)
        {
            new GameGroupManagerWindow(_store, editedId, _libraryOperationGate) { Owner = this }.ShowDialog();
            await _viewModel.ReloadDownloadQueueAsync(_exitCancellation.Token);
            await _viewModel.RefreshAfterGroupChangeAsync();
        }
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
            await _viewModel.SaveGameAsync(dialog.Draft!, dialog.GameId, _exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            MessageBox.Show(this, LocalizationService.Translate(exception.Message), LocalizationService.Translate("No se pudo guardar el juego"), MessageBoxButton.OK, MessageBoxImage.Warning);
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
            else if (provider == "GOG" && card.IsConnected)
            {
                await using var attempt = _storeAuthenticationCoordinator.TryBegin("GOG", _exitCancellation.Token)
                    ?? throw new InvalidOperationException("Ya hay una conexión de GOG en curso.");
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(attempt.Token);
                var dialog = new StoreAccountWindow("GOG", autoImport: true) { Owner = this };
                dialog.ProgressChanged += message => UpdateConnectionProgress(card, message);
                if (dialog.ShowDialog() == true && dialog.Result is { } snapshot)
                {
                    await _viewModel.ImportAccountLibraryAsync(snapshot, attempt.Token, throwOnFailure: true);
                    card.OperationStatus = LocalizationService.Translate("Library synchronized.");
                }
                else if (dialog.RequiresReauthentication)
                {
                    _viewModel.MarkGogReconnectRequired();
                    card.OperationStatus = LocalizationService.Translate("Reconnect to GOG to update this library.");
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
                if (!connected && provider == "GOG" && _viewModel.GogLibraryNeedsReconnect)
                {
                    card.OperationStatus = LocalizationService.Translate("Reconnect to GOG to update this library.");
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

    private void UpdateConnectionProgress(ConnectionCardViewModel card, string status)
    {
        if (card.Provider != "GOG")
        {
            card.OperationStatus = status;
            card.HasOperationError = false;
            return;
        }
        if (status.StartsWith("ImportProgress:", StringComparison.Ordinal)
            && int.TryParse(status.AsSpan("ImportProgress:".Length), out var progress))
            card.OperationStatus = LocalizationService.Format("Importing the GOG library… {0}%", Math.Clamp(progress, 0, 100));
        else if (status.StartsWith("ImportRejected:AuthenticationRequired|", StringComparison.Ordinal)
            || status == "ReauthenticationRequired")
        {
            _viewModel.MarkGogReconnectRequired();
            card.OperationStatus = LocalizationService.Translate("Reconnect to GOG to update this library.");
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
            if (!changed && provider == "GOG" && _viewModel.GogLibraryNeedsReconnect)
            {
                card.OperationStatus = LocalizationService.Translate("Reconnect to GOG to update this library.");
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
    private async void DisconnectEpic_Click(object sender, RoutedEventArgs e)
    {
        try { await DisconnectStorefrontAccountAsync("Epic"); }
        catch { _viewModel.SetStatusMessage("No se pudo desconectar Epic. Vuelve a intentarlo."); }
    }

    private static void ApplyTheme(string theme)
    {
        var useLight = theme switch
        {
            "light" => true,
            "system" => IsWindowsLightTheme(),
            _ => false
        };

        var palette = useLight
            ? new Dictionary<string, string>
            {
                ["CanvasBrush"] = "#EDF1F6",
                ["SidebarBrush"] = "#E1E7EF",
                ["SurfaceBrush"] = "#FFFFFF",
                ["RaisedBrush"] = "#F6F8FB",
                ["LineBrush"] = "#BAC6D4",
                ["TextBrush"] = "#182B40",
                ["MutedBrush"] = "#50627A",
                ["AccentBrush"] = "#0B5F98",
                ["DownloadReadBrush"] = "#218052",
                ["DownloadWriteBrush"] = "#7351A8",
                ["AccentTextBrush"] = "#FFFFFF",
                ["PlayBrush"] = "#426F16",
                ["PlayTextBrush"] = "#FFFFFF",
                ["ErrorBrush"] = "#9A2424",
                ["HoverBrush"] = "#D6E2EE",
                ["SelectedBrush"] = "#C7DFF0"
            }
            : new Dictionary<string, string>
            {
                ["CanvasBrush"] = "#1B2838",
                ["SidebarBrush"] = "#171D25",
                ["SurfaceBrush"] = "#202B3B",
                ["RaisedBrush"] = "#2A3749",
                ["LineBrush"] = "#3C4B5F",
                ["TextBrush"] = "#E7ECF2",
                ["MutedBrush"] = "#ADBACA",
                ["AccentBrush"] = "#66C0F4",
                ["DownloadReadBrush"] = "#50C878",
                ["DownloadWriteBrush"] = "#C08AE8",
                ["AccentTextBrush"] = "#10283C",
                ["PlayBrush"] = "#4C8018",
                ["PlayTextBrush"] = "#FFFFFF",
                ["ErrorBrush"] = "#F28B82",
                ["HoverBrush"] = "#35465C",
                ["SelectedBrush"] = "#324D69"
            };

        foreach (var (key, color) in palette)
        {
            Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        }
    }

    private static void ApplyAccent(string value)
    {
        var custom = Application.Current.MainWindow is MainWindow window ? window._viewModel.CustomAccentHex : "#66C0F4";
        var hex = value switch
        {
            "steam" => "#66C0F4",
            "green" => "#83C55B",
            "violet" => "#B59CFF",
            "amber" => "#E8AB4A",
            "custom" => custom,
            _ => value
        };
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            Application.Current.Resources["AccentBrush"] = new SolidColorBrush(color);
            var luminance = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255d;
            Application.Current.Resources["AccentTextBrush"] = new SolidColorBrush(luminance > 0.56 ? Colors.Black : Colors.White);
        }
        catch (FormatException) { }
    }

    private static void ApplyCoverSize(string size)
    {
        var (width, height) = size switch { "small" => (120d, 180d), "large" => (190d, 285d), _ => (154d, 231d) };
        Application.Current.Resources["LibraryCoverWidth"] = width;
        Application.Current.Resources["LibraryCoverHeight"] = height;
        Application.Current.Resources["LibraryGridCoverWidth"] = size switch { "small" => 150d, "large" => 230d, _ => 190d };
    }

    private static void ApplyDensity(string density) =>
        Application.Current.Resources["LibraryRowPadding"] = density == "compact" ? new Thickness(3, 2, 3, 2) : new Thickness(7, 5, 7, 5);

    private static bool IsWindowsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 1;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
