using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.SaveGames;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows;
using System.Windows.Threading;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel : INotifyPropertyChanged
{
    private readonly LibraryStore _store;
    private readonly GameLaunchService _launcher;
    private readonly GameSessionNotifications _sessionNotifications;
    private readonly LudusaviToolService _ludusaviTools;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _saveBackupConfirmedLaunches = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _saveBackupShutdown = new();
    private readonly SteamIntegrationService _steam;
    private readonly SteamCredentialStore _steamCredentials;
    private readonly SteamWebSessionStore _steamWebSessions;
    private readonly AchievementSyncService _achievementSync;
    internal AchievementSyncService AchievementSync => _achievementSync;
    internal Services.Plugins.PluginRuntimeCoordinator? Plugins { get; set; }
    private readonly IAchievementReadService _achievementRead;
    private readonly RetroAchievementsAchievementProvider _retroAchievements;
    private readonly Services.Emulation.RetroAchievementsHashIndexService _raHashIndex;
    private readonly Services.Emulation.RomScannerService _romScanner;
    private readonly Services.Emulation.EmulatorDetectorService _emulatorDetector = new();
    private readonly AchievementIconCache _achievementIcons;
    private IReadOnlyList<Game> _libraryGames = Array.Empty<Game>();
    private IReadOnlyDictionary<string, HashSet<long>> _collectionMemberships = new Dictionary<string, HashSet<long>>();
    private int _refreshGeneration;
    private bool _applyingLibrary;
    private bool _suppressPreferenceWrites;
    private bool _disposed;
    private string _selectedContentLanguage = LocalizationService.CurrentCode;
    private int _galleryColumns = 1;
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _achievementCancellation;
    private CancellationTokenSource? _achievementSyncCancellation;
    private CancellationTokenSource? _achievementQueueCancellation;
    private string _searchText = string.Empty;
    private string _selectedFilter = "all";
    private string _selectedCollection = LibraryStore.AllCollectionsId;
    private string _statusMessage = LocalizationService.Translate("Tu biblioteca se guarda en este equipo.");
    private string _coverSizePreference = "medium";
    private string _densityPreference = "comfortable";
    private bool _showRecent = true;
    private bool _showShelf = true;
    private bool _showStats = true;
    private bool _showCardTitles = true;
    private bool _showCardStores = true;
    private bool _showCardPlaytime;
    private bool _showInstalledBadge = true;
    private bool _showFavoriteBadge = true;
    private string _coverImageFit = "contain";
    private bool _showDetailPlaytime = true;
    private bool _showDetailLastPlayed = true;
    private bool _showDetailAchievements = true;
    private string _heroDimming = "standard";
    private Game? _selectedGame;
    private GameCopy? _selectedCopy;
    private ProfileData _profile = new(0, 0, 0, 0, [], [], []);
    private string _steamProfileId = string.Empty;
    private bool _isSteamConnected;
    private bool _steamApiKeyConfigured;
    private bool _isSteamLibraryConnected;
    private bool _steamNeedsReconnect;
    private string _steamConnectionStatus = "Sin conexión";
    private int _selectedPageIndex;
    private bool _isLoading;
    private bool _isLibraryHome = true;
    private string _libraryViewMode = "grid";
    private string _selectedSort = "alphabetical";
    private bool _sortDescending;
    private string _selectedAchievementStatus = "Selecciona una copia para ver sus logros.";
    private string _selectedAchievementAccountLabel = "";
    private bool _selectedAchievementCatalogComplete;
    private bool _selectedAchievementProgressComplete;
    private IReadOnlyList<AchievementAward> _selectedAchievementAwards = [];
    private string _selectedAchievementFilter = "all";
    private string _selectedAchievementSearchText = "";
    private string _selectedAchievementSort = "status";
    private string _achievementQueueStatus = "";
    private bool _isAchievementQueueBusy;
    private bool _isRetroAchievementsConnected;
    private string _retroAchievementsUserName = "";
    private string _retroAchievementsStatus = "RetroAchievementsNotConnected";
    private string _retroAchievementsMode = AchievementMode.Softcore;
    private AchievementTitleHistoryItem? _selectedAchievementTitleHistoryItem;
    private string _selectedAchievementTitleStatus = "RetroAchievementsSelectTitleHint";
    private int _achievementTitleViewGeneration;

    public MainViewModel(
        LibraryStore store,
        GameLaunchService launcher,
        SteamIntegrationService steam,
        SteamCredentialStore steamCredentials,
        string databasePath,
        OffersCatalogService? offersCatalogService = null)
    {
        _store = store;
        _launcher = launcher;
        BulkEditor = new LibraryBulkEditService(store);
        BulkEditor.HistoryChanged += (_, _) => NotifyBulkHistoryChanged();
        GameSaveSnapshots = new GameSaveSnapshotService(store, _launcher.IsGameSessionActive);
        LudusaviTools = new LudusaviToolService(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, _launcher.IsGameSessionActive);
        _ludusaviTools = LudusaviTools;
        Audio = new AudioPlaybackCoordinator(store);
        YouTubeTrailers = new YouTubeTrailerService(store, Audio);
        GameLaunchStarting += Audio_GameLaunchStarting;
        _launcher.LaunchChanged += Audio.HandleGameLaunchChanged;
        _launcher.LaunchChanged += GameSaveLaunchChanged;
        MediaPolicy = new MediaPolicyService(store);
        MediaJobs = new MediaWorkQueue(MediaPolicy, () => _launcher.HasActiveGameSession);
        var dataRoot = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        var igdbCredentials = new Services.Metadata.IgdbCredentialStore(store);
        _ownedIgdbEnrichment = new Services.Metadata.IgdbEnrichmentService(
            store,
            new Services.Metadata.IgdbMetadataProvider(igdbCredentials),
            new Services.Metadata.MetadataImageStore(dataRoot),
            igdbCredentials,
            mediaPolicy: MediaPolicy,
            ownsProvider: true,
            ownsImageStore: true);
        IgdbEnrichment = _ownedIgdbEnrichment;
        _launcher.SessionChanged += LauncherSessionChanged;
        _sessionNotifications = new GameSessionNotifications(store, _launcher, Notifications);
        _sessionNotifications.Attach();
        _launcher.TrackingFailed += LauncherTrackingFailed;
        _launcher.ToolWarningsRaised += (gameTitle, warnings) =>
        {
            var summary = string.Join(" · ", warnings);
            StatusMessage = $"{gameTitle}: {summary}";
            Notifications.Enqueue(new InAppNotification(
                $"launch-tools-warning:{gameTitle}",
                InAppNotificationKind.Warning,
                gameTitle,
                summary), DateTimeOffset.UtcNow);
        };
        _steam = steam;
        _steamCredentials = steamCredentials;
        _steamWebSessions = new SteamWebSessionStore(store);
        _offersService = offersCatalogService;
        if (_offersService is not null)
        {
            _offersService.FeedUpdated += ForwardOffersFeedUpdate;
            _offersService.RefreshProgressChanged += ForwardOffersRefreshProgress;
        }
        _achievementIcons = new AchievementIconCache(Path.Combine(Path.GetDirectoryName(databasePath)!, "Media", "Achievements"));
        DatabaseLocation = databasePath;
        InitializeEpic();
        CloudSaveSync = new Services.SaveGames.Cloud.CloudSaveSyncCoordinator(_store, GameSaveSnapshots, _epicSessions, _launcher.IsGameSessionActive);
        InitializeDownloadCommands();
        var achievementProviders = AchievementProviderCompositionRoot.Create(_store, _steam, _steamCredentials,
            _steamWebSessions, () => SteamProfileId, EpicApi, _epicSessions, _achievementIcons,
            ct => ReadGogAchievementAccessAsync is { } reader ? reader(ct) : Task.FromResult<Services.Friends.GogWebAccess?>(null),
            ct => ReadEaAchievementAccessAsync is { } reader ? reader(ct) : Task.FromResult<Services.Friends.EaWebAccess?>(null),
            ct => ReadUbisoftAchievementSessionAsync is { } reader ? reader(ct) : Task.FromResult<Services.AccountLibraries.UbisoftWebSession?>(null),
            (session, ct) => SaveUbisoftAchievementSessionAsync is { } saver ? saver(session, ct) : Task.CompletedTask,
            ct => InvalidateUbisoftAchievementSessionAsync is { } invalidator ? invalidator(ct) : Task.CompletedTask,
            ct => ReadXboxAchievementSessionAsync is { } reader ? reader(ct) : Task.FromResult<Services.Friends.XboxSession?>(null),
            ct => InvalidateXboxAchievementSessionAsync is { } invalidator ? invalidator(ct) : Task.CompletedTask);
        _achievementSync = achievementProviders.SyncService;
        _achievementRead = achievementProviders.ReadService;
        _retroAchievements = achievementProviders.RetroAchievements;
        _raHashIndex = new Services.Emulation.RetroAchievementsHashIndexService(
            _store,
            achievementProviders.RetroAchievementsApi,
            achievementProviders.RetroAchievementsCredentials);
        _romScanner = new Services.Emulation.RomScannerService(
            _store,
            new Services.Emulation.RomHashCalculator(),
            _raHashIndex);
        NavigateCommand = new RelayCommand<int>(page => { SelectedPageIndex = Math.Clamp(page, 0, DesktopEmulationPageIndex); if (page == 0) IsLibraryHome = true; });
        ShowLibraryHomeCommand = new RelayCommand(() => { SelectedPageIndex = 0; IsLibraryHome = true; });
        SelectLibraryGameCommand = new RelayCommand<Game>(game =>
        {
            if (game is null) return;
            SelectedGame = game;
            IsLibraryHome = false;
            SelectedPageIndex = 0;
            _ = LoadSelectedAchievementsAsync();
        });
        AddGameCommand = new RelayCommand(() => AddGameRequested?.Invoke(this, EventArgs.Empty));
        EditGameCommand = new RelayCommand(
            () => EditGameRequested?.Invoke(this, EventArgs.Empty),
            () => SelectedGame is not null);
        DeleteGameCommand = new RelayCommand(
            () => DeleteGameRequested?.Invoke(this, EventArgs.Empty),
            () => CanDeleteSelectedGame);
        LaunchGameCommand = new AsyncRelayCommand(LaunchSelectedAsync, CanLaunchSelectedAction, ReportAsyncCommandFailure);
        ToggleFavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync, () => SelectedGame is not null, ReportAsyncCommandFailure);
        ToggleHiddenCommand = new AsyncRelayCommand(ToggleHiddenAsync, () => SelectedGame is not null, ReportAsyncCommandFailure);
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => !IsLoading);
        SyncAchievementsCommand = new AsyncRelayCommand(SyncSelectedAchievementsAsync, () => CanSyncSelectedCopy);
        SyncAllAchievementsCommand = new AsyncRelayCommand(SyncAllAchievementsAsync, () => CanSyncAllAchievements && !IsAchievementQueueBusy);
        DisconnectRetroAchievementsCommand = new AsyncRelayCommand(DisconnectRetroAchievementsAsync,
            () => IsRetroAchievementsConnected);
        BindAchievementTitleToSelectedGameCommand = new AsyncRelayCommand(BindAchievementTitleToSelectedGameAsync,
            () => SelectedGame is not null && SelectedAchievementTitleHistoryItem is not null);
        ManageGroupsCommand = new RelayCommand(() => ManageGroupsRequested?.Invoke(this, EventArgs.Empty), () => SelectedGame is not null);
        InitializeOffers();
        InitializeQuickWins(databasePath);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? AddGameRequested;
    public event EventHandler? EditGameRequested;
    public event EventHandler? DeleteGameRequested;
    public event EventHandler? ManageGroupsRequested;
    public event Action<string>? CoverSizeChanged;
    public event Action<string>? DensityChanged;
    public event Action<OfferFeedSnapshot>? OffersFeedUpdated;
    public event Action<OfferRefreshProgress>? OffersRefreshProgressChanged;
    public event EventHandler? GameLaunchStarting;
    public event EventHandler<ActionWarningEventArgs>? ActionWarningRequested;
    public GameLaunchService GameLauncher => _launcher;
    public bool CanResumeSelectedGame => SelectedGame is { } selected
        && _launcher.GetPausedLaunches().Any(launch => launch.GameId == selected.Id);
    internal void RefreshQuickResumeAvailability() => OnPropertyChanged(nameof(CanResumeSelectedGame));
    public GameSaveSnapshotService GameSaveSnapshots { get; }
    public LudusaviToolService LudusaviTools { get; }
    public Services.SaveGames.Cloud.CloudSaveSyncCoordinator CloudSaveSync { get; }
    public Func<Game, CloudSaveComparison, Task<CloudSaveResolution>>? ResolveCloudSaveConflictAsync { get; set; }

    private void GameSaveLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (snapshot.State is GameLaunchState.GameObserved or GameLaunchState.WindowAvailable or GameLaunchState.Running)
        {
            _saveBackupConfirmedLaunches.TryAdd(snapshot.LaunchId, 0);
            return;
        }
        if (snapshot.State == GameLaunchState.Ended && _saveBackupConfirmedLaunches.TryRemove(snapshot.LaunchId, out _))
        {
            _ = BackupGameSavesAfterSessionAsync(snapshot.GameId);
            return;
        }
        if (snapshot.IsTerminal) _saveBackupConfirmedLaunches.TryRemove(snapshot.LaunchId, out _);
    }

    private async Task RunPreLaunchCloudSaveSyncIfEnabledAsync(Game game, GameCopy copy)
    {
        var resolver = ResolveCloudSaveConflictAsync ?? ResolveCloudSaveConflictOnDesktopAsync;
        var result = await CloudSaveSync.RunAutomaticBeforeLaunchAsync(game, copy, resolver, _saveBackupShutdown.Token);
        if (result is not null && !string.IsNullOrWhiteSpace(result.Summary))
            StatusMessage = result.Summary;
    }

    private static Task<CloudSaveResolution> ResolveCloudSaveConflictOnDesktopAsync(Game game, CloudSaveComparison comparison)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return Task.FromResult(CloudSaveResolution.Skip);
        return dispatcher.InvokeAsync(() =>
        {
            var windows = Application.Current?.Windows.OfType<Window>().Where(w => w.IsVisible).ToArray() ?? [];
            var owner = windows.FirstOrDefault(w => w.IsActive)
                ?? (Application.Current?.MainWindow is { IsVisible: true } main ? main : null)
                ?? windows.FirstOrDefault();
            if (owner is null) return CloudSaveResolution.Skip;
            var dialog = new GameSaveConflictWindow(owner, game.Title, comparison);
            dialog.ShowDialog();
            return dialog.Resolution;
        }).Task;
    }

    private async Task BackupGameSavesAfterSessionAsync(long gameId)
    {
        try { await GameSaveSnapshots.CreateAfterSessionEndAsync(gameId, _saveBackupShutdown.Token); }
        catch (OperationCanceledException) when (_saveBackupShutdown.IsCancellationRequested) { return; }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainViewModel", "MainViewModel suppressed exception", diagnosticError); }

        try
        {
            var game = FindLibraryGame(gameId);
            if (game is not null)
                await CloudSaveSync.RunAutomaticAfterSessionAsync(game, _saveBackupShutdown.Token);
        }
        catch (OperationCanceledException) when (_saveBackupShutdown.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainViewModel", "Cloud save post-session sync failed", diagnosticError); }
    }
    public AudioPlaybackCoordinator Audio { get; }

    // The cards and notices both windows show. The sound choice is the active profile's; see RefreshNotificationPreferencesAsync.
    public InAppNotificationCenter Notifications { get; } = new();
    public bool NotificationSoundEnabled { get; private set; } = true;

    public async Task RefreshNotificationPreferencesAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _store.GetPreferenceAsync(NotificationPreferences.Sound, cancellationToken);
        NotificationSoundEnabled = NotificationPreferences.IsOn(stored);
    }
    public YouTubeTrailerService YouTubeTrailers { get; }

    private void Audio_GameLaunchStarting(object? sender, EventArgs e) => Audio.BeginGameLaunch();

    private void ForwardOffersFeedUpdate(OfferFeedSnapshot feed) => OffersFeedUpdated?.Invoke(feed);
    private void ForwardOffersRefreshProgress(OfferRefreshProgress progress) => OffersRefreshProgressChanged?.Invoke(progress);

    public ObservableCollection<Game> Games { get; } = new ResettableObservableCollection<Game>();
    internal IReadOnlyList<Game> AllLibraryGames => _libraryGames;
    public ObservableCollection<LibraryGridRow> GalleryRows { get; } = new ResettableObservableCollection<LibraryGridRow>();
    public ObservableCollection<Game> DesktopSidebarGames { get; } = new ResettableObservableCollection<Game>();
    public ObservableCollection<object> DesktopSidebarEntries { get; } = new ResettableObservableCollection<object>();
    public ObservableCollection<Game> DesktopQuickLaunchGames { get; } = new ResettableObservableCollection<Game>();
    public const string SteamSourceFilter = "__source_steam";
    public const string EpicSourceFilter = "__source_epic";
    public const string GogSourceFilter = "__source_gog";
    public const string EaSourceFilter = "__source_ea";
    public const string UbisoftSourceFilter = "__source_ubisoft";
    public const string RockstarSourceFilter = "__source_rockstar";
    public const string AmazonSourceFilter = "__source_amazon";
    public const string BattleNetSourceFilter = "__source_battlenet";
    public const string XboxSourceFilter = "__source_xbox";
    public const string ItchSourceFilter = "__source_itch";
    private const string AllFilterId = "all";
    private const string FavoritesFilterId = "favorites";
    private const string RecentFilterId = "recent";
    private const string HiddenFilterId = "hidden";
    private const string InstalledFilterId = "installed";
    public int GalleryColumns => _galleryColumns;
    public ObservableCollection<ActivityGameSummary> RecentlyPlayed { get; } = new ResettableObservableCollection<ActivityGameSummary>();
    public ObservableCollection<Game> LibraryRecentlyPlayed { get; } = new ResettableObservableCollection<Game>();
    public ObservableCollection<ActivityGameSummary> MostPlayed { get; } = new ResettableObservableCollection<ActivityGameSummary>();
    public ObservableCollection<ActivityBar> ActivityWeeks { get; } = new ResettableObservableCollection<ActivityBar>();
    public ObservableCollection<GameAchievement> SelectedAchievements { get; } = new ResettableObservableCollection<GameAchievement>();
    private int _desktopAchievementPreviewCount = 4;
    public int DesktopAchievementPreviewCount
    {
        get => _desktopAchievementPreviewCount;
        set
        {
            if (_desktopAchievementPreviewCount == value) return;
            _desktopAchievementPreviewCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DesktopAchievementPreview));
        }
    }

    public IReadOnlyList<GameAchievement> DesktopAchievementPreview =>
        SelectedAchievements
            .OrderByDescending(item => item.IsUnlocked)
            .ThenByDescending(item => item.UnlockedAtUtc)
            .Take(DesktopAchievementPreviewCount)
            .ToArray();
    public bool HasSelectedAchievements => SelectedAchievements.Count > 0;
    public string DesktopAchievementSeeAllLabel => SelectedAchievements.Count > 0
        ? LocalizationService.FormatKey("DesktopGameSeeAllAchievementsCount", SelectedAchievements.Count)
        : LocalizationService.TranslateKey("DesktopGameSeeAllAchievementsShort");
    public ObservableCollection<GameAchievement> VisibleAchievements { get; } = new ResettableObservableCollection<GameAchievement>();
    public ObservableCollection<AchievementTitleHistoryItem> AchievementTitleHistory { get; } = new ResettableObservableCollection<AchievementTitleHistoryItem>();
    public ObservableCollection<GameAchievement> SelectedAchievementTitleAchievements { get; } = new ResettableObservableCollection<GameAchievement>();
    public AchievementTitleHistoryItem? SelectedAchievementTitleHistoryItem
    {
        get => _selectedAchievementTitleHistoryItem;
        set
        {
            if (Equals(_selectedAchievementTitleHistoryItem, value)) return;
            _selectedAchievementTitleHistoryItem = value;
            OnPropertyChanged();
            BindAchievementTitleToSelectedGameCommand.NotifyCanExecuteChanged();
            _ = LoadSelectedAchievementTitleAsync(value);
        }
    }
    public string SelectedAchievementTitleStatus
    {
        get => LocalizationService.Translate(_selectedAchievementTitleStatus);
        private set { if (_selectedAchievementTitleStatus == value) return; _selectedAchievementTitleStatus = value; OnPropertyChanged(); }
    }
    public Game? FindLibraryGame(long gameId) => _libraryGames.FirstOrDefault(game => game.Id == gameId);

    public ObservableCollection<LocalizedOption> CollectionFilters { get; } = new ResettableObservableCollection<LocalizedOption>
    {
        new(LibraryStore.AllCollectionsId, LocalizationService.Translate("Todas las colecciones"))
    };
    public ObservableCollection<ConnectionCardViewModel> ConnectionCards { get; } = CreateConnectionCards();
    private static ObservableCollection<ConnectionCardViewModel> CreateConnectionCards()
    {
        return new(LaunchLess.Desktop.Services.Storefronts.ConnectionProviderRegistry.All
            .OrderBy(provider => provider.Id switch
            {
                "Steam" => 0,
                "Epic" => 1,
                "GOG" => 2,
                "Xbox" => 3,
                "Ubisoft" => 4,
                "BattleNet" => 5,
                "EA" => 6,
                "Itch" => 7,
                "Rockstar" => 8,
                "Amazon" => 9,
                _ => int.MaxValue
            })
            .Select(provider => new ConnectionCardViewModel(provider.Id, provider.Name, provider.LogoAsset, provider.Capabilities)));
    }
    private double _connectionCardWidth = 560;
    public double ConnectionCardWidth { get => _connectionCardWidth; set { if (Math.Abs(_connectionCardWidth - value) < 1) return; _connectionCardWidth = value; OnPropertyChanged(); } }
    private int _connectionToolColumns = 2;
    public int ConnectionToolColumns { get => _connectionToolColumns; set { if (_connectionToolColumns == value) return; _connectionToolColumns = value; OnPropertyChanged(); } }
    private void RefreshConnectionActionLocks()
    {
        foreach (var card in ConnectionCards)
            card.IsOperationBlocked = IsLoading || card.Provider == "Epic" && IsEpicBusy;
    }

    public IReadOnlyList<LocalizedOption> Filters { get; private set; } = CreateFilterOptions();
    private static IReadOnlyList<LocalizedOption> CreateFilterOptions() =>
    [
        new("all", LocalizationService.Translate("Todos")),
        new("recent", LocalizationService.Translate("Recientes")),
        new("favorites", LocalizationService.Translate("Favoritos")),
        new("installed", LocalizationService.Translate("Instalados")),
        new(CompletionStatusFilterPrefix + GameCompletionStatus.PlanToPlay, GameCompletionStatus.TranslateLabel(GameCompletionStatus.PlanToPlay)),
        new(CompletionStatusFilterPrefix + GameCompletionStatus.Playing, GameCompletionStatus.TranslateLabel(GameCompletionStatus.Playing)),
        new(CompletionStatusFilterPrefix + GameCompletionStatus.OnHold, GameCompletionStatus.TranslateLabel(GameCompletionStatus.OnHold)),
        new(CompletionStatusFilterPrefix + GameCompletionStatus.Beaten, GameCompletionStatus.TranslateLabel(GameCompletionStatus.Beaten)),
        new(CompletionStatusFilterPrefix + GameCompletionStatus.Completed, GameCompletionStatus.TranslateLabel(GameCompletionStatus.Completed)),
        new(CompletionStatusFilterPrefix + GameCompletionStatus.Abandoned, GameCompletionStatus.TranslateLabel(GameCompletionStatus.Abandoned)),
        new("hidden", LocalizationService.Translate("Ocultos"))
    ];
    public IReadOnlyList<LocalizedOption> SortOptions { get; private set; } = Options(("alphabetical", "Orden alfabético"), ("recent", "Jugados recientemente"), ("playtime", "Tiempo jugado"));
    public IReadOnlyList<LocalizedOption> CoverSizeOptions { get; private set; } = Options(("small", "Pequeño"), ("medium", "Mediano"), ("large", "Grande"));
    public IReadOnlyList<LocalizedOption> DensityOptions { get; private set; } = Options(("compact", "Compacta"), ("comfortable", "Cómoda"));
    public IReadOnlyList<LocalizedOption> CoverImageFitOptions { get; private set; } = Options(("contain", "Imagen completa"), ("cover", "Rellenar el marco"));
    public IReadOnlyList<string> SyncIntervalOptions { get; } = ["1", "4", "12", "24"];
    public IReadOnlyList<LocalizedOption> AchievementFilters { get; private set; } = Options(("all", "Todos"), ("unlocked", "Conseguidos"), ("pending", "Pendientes"), ("secret", "Secretos"));
    public IReadOnlyList<LocalizedOption> AchievementSortOptions { get; private set; } = Options(("status", "Por estado"), ("recent", "Fecha reciente"), ("name", "Nombre"));
    public string DatabaseLocation { get; }
    public string ApplicationVersion => "v" + LaunchLess.Desktop.Services.ProductIdentity.VersionLabel;
    public MediaPolicyService MediaPolicy { get; }
    public MediaWorkQueue MediaJobs { get; }

    public ProfileData Profile
    {
        get => _profile;
        private set
        {
            _profile = value;
            OnPropertyChanged();
            NotifyProfileInsightsChanged();
        }
    }

    public Game? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (_applyingLibrary && value is null) return;
            if (ReferenceEquals(_selectedGame, value))
            {
                return;
            }

            var sameGameIdentity = _selectedGame?.Id == value?.Id
                && string.Equals(_selectedGame?.Title, value?.Title, StringComparison.Ordinal);
            var preserveCopyId = _selectedGame?.Id == value?.Id ? _selectedCopy?.Id : null;
            _selectedGame = value;
            if (!sameGameIdentity || !string.IsNullOrWhiteSpace(value?.LogoSource))
            {
                _selectedGameResolvedLogoPath = null;
            }
            _selectedGameLogoFailed = false;
            Audio.SelectGame(value?.Id);
            YouTubeTrailers.SelectGame(value?.Id);
            _selectedHeroArtworkCandidateIndex = 0;
            if (value is not null && !IsLoading && !_applyingLibrary)
            {
                IsLibraryHome = false;
            }
            OnPropertyChanged();
            NotifySelectedHeroArtworkChanged();
            OnPropertyChanged(nameof(SelectedGameSourcesLabel));
            OnPropertyChanged(nameof(SelectedGamePlaytimeLabel));
            OnPropertyChanged(nameof(SelectedGameLastPlayedLabel));
            OnPropertyChanged(nameof(SelectedGameTagsLabel));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(HasSteamCopy));
            OnPropertyChanged(nameof(CanDeleteSelectedGame));
            BindAchievementTitleToSelectedGameCommand.NotifyCanExecuteChanged();
            (EditGameCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (DeleteGameCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (LaunchGameCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (ToggleFavoriteCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (ToggleHiddenCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(FavoriteLabel));
            OnPropertyChanged(nameof(HiddenLabel));
            (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            SelectedGameCopy = value?.Copies.FirstOrDefault(copy => copy.Id == preserveCopyId) ?? value?.Copies.FirstOrDefault();
            QueueSelectedDownloadCommand.NotifyCanExecuteChanged();
            RepairSelectedDownloadCommand.NotifyCanExecuteChanged();
            OnSelectedGameChanged(value);
            _ = LoadSelectedQuickWinDetailsAsync(value);
        }
    }

    public GameCopy? SelectedGameCopy
    {
        get => _selectedCopy;
        set
        {
            if (Equals(_selectedCopy, value))
            {
                return;
            }

            var previousCopy = _selectedCopy;
            _selectedCopy = value;
            _selectedHeroArtworkCandidateIndex = 0;
            OnPropertyChanged();
            NotifyDesktopWikiDetailsChanged();
            OnPropertyChanged(nameof(SelectedCopyStatus));
            OnPropertyChanged(nameof(SelectedGamePlaytimeLabel));
            OnPropertyChanged(nameof(SelectedGameLastPlayedLabel));
            OnPropertyChanged(nameof(SelectedLaunchLabel));
            OnPropertyChanged(nameof(SelectedLaunchToolTip));
            OnPropertyChanged(nameof(IsEpicInstallAction));
            OnPropertyChanged(nameof(IsSteamInstallAction));
            OnPropertyChanged(nameof(IsLauncherOpenAction));
            NotifySelectedHeroArtworkChanged();
            OnPropertyChanged(nameof(SelectedCopyPlaytimeStatus));
            OnPropertyChanged(nameof(CanSyncSelectedCopy));
            OnPropertyChanged(nameof(SelectedAchievementProviderLabel));
            (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            QueueSelectedDownloadCommand.NotifyCanExecuteChanged();
            RepairSelectedDownloadCommand.NotifyCanExecuteChanged();
            (LaunchGameCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            if (!IsLibraryHome && previousCopy?.Id != value?.Id)
            {
                _ = LoadSelectedAchievementsAsync();
                if (previousCopy is not null && value is not null && previousCopy.GameId == value.GameId
                    && (previousCopy.Store is "Itch" or "Xbox" || value.Store is "Itch" or "Xbox"))
                    OnSelectedGameChanged(SelectedGame);
            }
        }
    }

    public string SelectedCopyStatus => LocalizationService.Translate(SelectedGameCopy?.StatusLabel ?? "Sin una copia disponible");
    public string SelectedGameSourcesLabel => SelectedGame?.SourcesLabel ?? "";
    public string SelectedGamePlaytimeLabel => SelectedGameCopy?.PlaytimeLabel ?? SelectedGame?.PlaytimeLabel ?? "";
    public string SelectedGameLastPlayedLabel => SelectedGameCopy?.LastPlayedLabel ?? SelectedGame?.LastPlayedLabel ?? "";
    public string SelectedGameTagsLabel => string.IsNullOrWhiteSpace(SelectedGame?.Tags) ? LocalizationService.Translate("Sin etiquetas") : SelectedGame.Tags;
    public bool HasSteamCopy => SelectedGame?.HasSteamCopy == true;
    public bool CanDeleteSelectedGame => SelectedGame?.IsUserAdded == true;
    public bool CanSyncSelectedCopy => SelectedGameCopy?.Store switch
    {
        "Steam" => IsSteamConnected,
        "Epic" => IsEpicConnected,
        "GOG" => IsGogConnected,
        "EA" => IsEaConnected,
        "Ubisoft" => IsUbisoftConnected,
        "Xbox" => IsXboxConnected,
        "Emulador" => IsRetroAchievementsConnected,
        _ => false
    };
    public string SelectedAchievementProviderLabel => SelectedGameCopy?.Store switch
    {
        "Steam" => LocalizationService.Translate("Sincronizar Steam"),
        "Epic" => LocalizationService.Translate("Sincronizar Epic"),
        "GOG" => LocalizationService.Translate("Sincronizar GOG"),
        "EA" => LocalizationService.Translate("Sincronizar EA"),
        "Ubisoft" => LocalizationService.Translate("Sincronizar Ubisoft"),
        "Xbox" => LocalizationService.Translate("Sincronizar Xbox"),
        "Emulador" => LocalizationService.Translate("Sincronizar RetroAchievements"),
        _ => LocalizationService.Translate("Sincronizar logros")
    };
    public string SelectedAchievementStatus
    {
        get => LocalizationService.Translate(_selectedAchievementStatus);
        private set
        {
            if (_selectedAchievementStatus == value) return;
            _selectedAchievementStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(SelectedAchievementCountLabel));
        }
    }
    public string SelectedAchievementAccountLabel => string.IsNullOrWhiteSpace(_selectedAchievementAccountLabel)
        ? "" : LocalizationService.Format("Perfil: {0}", _selectedAchievementAccountLabel);
    public string SelectedAchievementFilter
    {
        get => _selectedAchievementFilter;
        set { if (string.IsNullOrWhiteSpace(value)) return; var id = ResolveOption(value, AchievementFilters, "all"); if (_selectedAchievementFilter == id) return; _selectedAchievementFilter = id; OnPropertyChanged(); ApplyAchievementFilters(); }
    }
    public string SelectedAchievementSearchText
    {
        get => _selectedAchievementSearchText;
        set { if (_selectedAchievementSearchText == value) return; _selectedAchievementSearchText = value; OnPropertyChanged(); ApplyAchievementFilters(); }
    }
    public string SelectedAchievementSort
    {
        get => _selectedAchievementSort;
        set { if (string.IsNullOrWhiteSpace(value)) return; var id = ResolveOption(value, AchievementSortOptions, "status"); if (_selectedAchievementSort == id) return; _selectedAchievementSort = id; OnPropertyChanged(); ApplyAchievementFilters(); }
    }

    public string SteamProfileId
    {
        get => _steamProfileId;
        set
        {
            if (_steamProfileId == value)
            {
                return;
            }

            _steamProfileId = value;
            OnPropertyChanged();
        }
    }

    public bool SteamApiKeyConfigured
    {
        get => _steamApiKeyConfigured;
        private set { if (_steamApiKeyConfigured == value) return; _steamApiKeyConfigured = value; OnPropertyChanged(); }
    }

    public bool IsSteamConnected
    {
        get => _isSteamConnected;
        private set
        {
            _isSteamConnected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSyncAllAchievements));
            OnPropertyChanged(nameof(CanSyncSelectedCopy));
            (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        }
    }

    public bool IsSteamLibraryConnected
    {
        get => _isSteamLibraryConnected;
        private set { if (_isSteamLibraryConnected == value) return; _isSteamLibraryConnected = value; OnPropertyChanged(); }
    }

    public bool SteamNeedsReconnect
    {
        get => _steamNeedsReconnect;
        private set { if (_steamNeedsReconnect == value) return; _steamNeedsReconnect = value; OnPropertyChanged(); }
    }

    public string SteamConnectionStatus
    {
        get => LocalizationService.Translate(_steamConnectionStatus);
        private set { if (_steamConnectionStatus == value) return; _steamConnectionStatus = value; OnPropertyChanged(); }
    }

    public int SelectedAchievementsUnlocked => SelectedAchievements.Count(achievement => achievement.IsVerified && achievement.IsUnlocked);
    public string SelectedAchievementCountLabel => SelectedAchievements.Count == 0
        ? SelectedAchievementStatus
        : SelectedAchievements.All(item => !item.IsVerified)
            ? LocalizationService.Format("{0} logros antiguos · sin verificar", SelectedAchievements.Count)
            : HasVerifiedAchievementProgress
                ? LocalizationService.Format("{0} de {1} desbloqueados", SelectedAchievementsUnlocked, SelectedAchievements.Count)
                : SelectedAchievements.Count(item => item.IsVerified && item.State != AchievementState.Unknown) == 0
                    ? LocalizationService.Format("{0} logros en el catálogo · progreso desconocido", SelectedAchievements.Count)
                    : LocalizationService.Format("{0} de {1} desbloqueados · progreso incompleto", SelectedAchievementsUnlocked, SelectedAchievements.Count);
    public double SelectedAchievementProgress => HasVerifiedAchievementProgress
        ? (double)SelectedAchievementsUnlocked / SelectedAchievements.Count
        : 0;
    public bool SelectedAchievementCatalogComplete => _selectedAchievementCatalogComplete;
    public IReadOnlyList<AchievementAward> SelectedAchievementAwards => _selectedAchievementAwards;
    public string SelectedOfficialAwardLabel => string.Join(" · ", _selectedAchievementAwards
        .GroupBy(award => award.AwardType, StringComparer.OrdinalIgnoreCase)
        .Select(group => LocalizationService.Format("Premio oficial de Epic · {0} × {1}", TranslateOfficialAward(group.Key), group.Count())));

    private static string TranslateOfficialAward(string awardType) => awardType.ToUpperInvariant() switch
    {
        "PLATINUM" => LocalizationService.Translate("Platino"),
        "GOLD" => LocalizationService.Translate("Oro"),
        "SILVER" => LocalizationService.Translate("Plata"),
        "BRONZE" => LocalizationService.Translate("Bronce"),
        _ => awardType
    };
    public bool HasVerifiedAchievementProgress => _selectedAchievementCatalogComplete && _selectedAchievementProgressComplete
        && SelectedAchievements.Count > 0
        && SelectedAchievements.All(item => item.IsVerified && item.State != AchievementState.Unknown);
    public string SelectedAchievementProgressLabel => HasVerifiedAchievementProgress
        ? LocalizationService.Format("{0} completado", SelectedAchievementProgress.ToString("P0", CultureInfo.CurrentCulture))
        : SelectedAchievements.Count > 0 ? LocalizationService.Translate("Progreso incompleto") : "";
    public string SelectedPlatinumLabel => HasVerifiedAchievementProgress
        && SelectedAchievementProgress >= 1
        ? LocalizationService.Translate("Completado al 100 %")
        : string.Empty;

    public string FavoriteLabel => LocalizationService.Translate(SelectedGame?.IsFavorite == true ? "Quitar de favoritos" : "Añadir a favoritos");
    public string HiddenLabel => LocalizationService.Translate(SelectedGame?.IsHidden == true ? "Mostrar en biblioteca" : "Ocultar juego");

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value)
            {
                return;
            }

            _searchText = value;
            IsLibraryHome = true;
            OnPropertyChanged();
            ScheduleSearch();
        }
    }

    public string SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var id = ResolveOption(value, Filters, AllFilterId);
            if (_selectedFilter == id)
            {
                return;
            }

            _selectedFilter = id;
            IsLibraryHome = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedFilterLabel));
            ScheduleSearch();
        }
    }
    public string SelectedFilterLabel => OptionLabel(Filters, _selectedFilter, "Todos");

    public string SelectedCollection
    {
        get => _selectedCollection;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var id = NormalizeCollectionOption(value);
            if (_applyingLibrary || string.IsNullOrWhiteSpace(id) || _selectedCollection == id)
            {
                return;
            }

            _selectedCollection = id;
            IsLibraryHome = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedCollectionOption));
            ScheduleSearch();
        }
    }

    public LocalizedOption? SelectedCollectionOption
    {
        get => CollectionFilters.FirstOrDefault(option =>
            string.Equals(option.Id, _selectedCollection, StringComparison.Ordinal));
        set
        {
            if (_applyingLibrary || value is null) return;
            SelectedCollection = value.Id;
        }
    }

    public string CoverSizePreference { get => _coverSizePreference; set { if (string.IsNullOrWhiteSpace(value)) return; var id = ResolveOption(value, CoverSizeOptions, "medium"); if (_coverSizePreference == id) return; _coverSizePreference = id; OnPropertyChanged(); CoverSizeChanged?.Invoke(id); _ = SaveSettingAsync("library.coverSize", id); } }
    public string DensityPreference { get => _densityPreference; set { if (string.IsNullOrWhiteSpace(value)) return; var id = ResolveOption(value, DensityOptions, "comfortable"); if (_densityPreference == id) return; _densityPreference = id; OnPropertyChanged(); DensityChanged?.Invoke(id); _ = SaveSettingAsync("library.density", id); } }
    public bool ShowRecent { get => _showRecent; set { if (_showRecent == value) return; _showRecent = value; OnPropertyChanged(); _ = SaveSettingAsync("library.showRecent", value ? "true" : "false"); } }
    public bool ShowShelf { get => _showShelf; set { if (_showShelf == value) return; _showShelf = value; OnPropertyChanged(); _ = SaveSettingAsync("library.showShelf", value ? "true" : "false"); } }
    public bool ShowStats { get => _showStats; set { if (_showStats == value) return; _showStats = value; OnPropertyChanged(); _ = SaveSettingAsync("library.showStats", value ? "true" : "false"); } }
    public bool ShowCardTitles { get => _showCardTitles; set { if (_showCardTitles == value) return; _showCardTitles = value; OnPropertyChanged(); _ = SaveSettingAsync("library.cards.showTitles", value ? "true" : "false"); } }
    public bool ShowCardStores { get => _showCardStores; set { if (_showCardStores == value) return; _showCardStores = value; OnPropertyChanged(); _ = SaveSettingAsync("library.cards.showStores", value ? "true" : "false"); } }
    public bool ShowCardPlaytime { get => _showCardPlaytime; set { if (_showCardPlaytime == value) return; _showCardPlaytime = value; OnPropertyChanged(); _ = SaveSettingAsync("library.cards.showPlaytime", value ? "true" : "false"); } }
    public bool ShowInstalledBadge { get => _showInstalledBadge; set { if (_showInstalledBadge == value) return; _showInstalledBadge = value; OnPropertyChanged(); _ = SaveSettingAsync("library.cards.showInstalled", value ? "true" : "false"); } }
    public bool ShowFavoriteBadge { get => _showFavoriteBadge; set { if (_showFavoriteBadge == value) return; _showFavoriteBadge = value; OnPropertyChanged(); _ = SaveSettingAsync("library.cards.showFavorite", value ? "true" : "false"); } }
    public string CoverImageFit { get => _coverImageFit; set { var id = value == "cover" ? "cover" : "contain"; if (_coverImageFit == id) return; _coverImageFit = id; OnPropertyChanged(); OnPropertyChanged(nameof(CoverImageStretch)); _ = SaveSettingAsync("library.cards.imageFit", id); } }
    public Stretch CoverImageStretch => CoverImageFit == "cover" ? Stretch.UniformToFill : Stretch.Uniform;
    public IReadOnlyList<LocalizedOption> HeroDimmingOptions { get; private set; } = Options(("soft", "Suave"), ("standard", "Estándar"), ("intense", "Intenso"));
    public string HeroDimming { get => _heroDimming; set { var id = value is "soft" or "intense" ? value : "standard"; if (_heroDimming == id) return; _heroDimming = id; OnPropertyChanged(); OnPropertyChanged(nameof(HeroScrimBrush)); _ = SaveSettingAsync("gameDetails.heroDimming", id); } }
    public Brush HeroScrimBrush
    {
        get
        {
            var stops = HeroDimming switch
            {
                "soft" => new GradientStopCollection { new(Color.FromArgb(8, 0, 0, 0), 0), new(Color.FromArgb(24, 0, 0, 0), .4), new(Color.FromArgb(220, 21, 21, 21), 1) },
                "intense" => new GradientStopCollection { new(Color.FromArgb(45, 0, 0, 0), 0), new(Color.FromArgb(85, 0, 0, 0), .4), new(Color.FromArgb(255, 21, 21, 21), 1) },
                _ => new GradientStopCollection { new(Color.FromArgb(16, 0, 0, 0), 0), new(Color.FromArgb(48, 0, 0, 0), .4), new(Color.FromArgb(242, 21, 21, 21), 1) }
            };
            var brush = new LinearGradientBrush(stops, new Point(0, 0), new Point(0, 1));
            brush.Freeze();
            return brush;
        }
    }
    public bool ShowDetailPlaytime { get => _showDetailPlaytime; set { if (_showDetailPlaytime == value) return; _showDetailPlaytime = value; OnPropertyChanged(); _ = SaveSettingAsync("gameDetails.showPlaytime", value ? "true" : "false"); } }
    public bool ShowDetailLastPlayed { get => _showDetailLastPlayed; set { if (_showDetailLastPlayed == value) return; _showDetailLastPlayed = value; OnPropertyChanged(); _ = SaveSettingAsync("gameDetails.showLastPlayed", value ? "true" : "false"); } }
    public bool ShowDetailAchievements { get => _showDetailAchievements; set { if (_showDetailAchievements == value) return; _showDetailAchievements = value; OnPropertyChanged(); _ = SaveSettingAsync("gameDetails.showAchievements", value ? "true" : "false"); } }

    public string StatusMessage
    {
        get => LocalizationService.Translate(_statusMessage);
        private set
        {
            if (_statusMessage == value) return;
            _statusMessage = value;
            OnPropertyChanged();
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            _isLoading = value;
            OnPropertyChanged();
            RefreshConnectionActionLocks();
            RefreshCommand?.NotifyCanExecuteChanged();
        }
    }

    public const int DesktopEmulationPageIndex = 10;

    public int SelectedPageIndex
    {
        get => _selectedPageIndex;
        set
        {
            _selectedPageIndex = value;
            OnPropertyChanged();
        }
    }

    public RelayCommand<int> NavigateCommand { get; }
    public RelayCommand ShowLibraryHomeCommand { get; }
    public RelayCommand<Game> SelectLibraryGameCommand { get; }

    public bool IsLibraryHome
    {
        get => _isLibraryHome;
        set
        {
            if (_isLibraryHome == value) return;
            _isLibraryHome = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsLibraryHomeGalleryOrList));
            OnPropertyChanged(nameof(IsLibraryHomeTable));
        }
    }

    public bool IsLibraryHomeGalleryOrList => _isLibraryHome && !IsLibraryTableView;
    public bool IsLibraryHomeTable => _isLibraryHome && IsLibraryTableView;

    public string SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var id = ResolveOption(value, SortOptions, "alphabetical");
            var naturalDesc = id is "recent" or "playtime";
            if (_selectedSort == id && _sortDescending == naturalDesc) return;
            _selectedSort = id;
            _sortDescending = naturalDesc;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveSortKey));
            OnPropertyChanged(nameof(SortDescending));
            _ = SaveSettingAsync("library.defaultSort", id);
            ScheduleSearch();
        }
    }

    public bool IsLibraryListView
    {
        get => string.Equals(_libraryViewMode, "list", StringComparison.Ordinal);
        set
        {
            if (value) SetLibraryViewMode("list");
            else if (IsLibraryListView) SetLibraryViewMode("grid");
            else OnPropertyChanged();
        }
    }

    public bool IsLibraryGridView
    {
        get => string.Equals(_libraryViewMode, "grid", StringComparison.Ordinal);
        set
        {
            if (value) SetLibraryViewMode("grid");
            else OnPropertyChanged();
        }
    }

    public bool IsLibraryTableView
    {
        get => string.Equals(_libraryViewMode, "table", StringComparison.Ordinal);
        set
        {
            if (value) SetLibraryViewMode("table");
            else if (IsLibraryTableView) SetLibraryViewMode("grid");
            else OnPropertyChanged();
        }
    }

    private void SetLibraryViewMode(string mode)
    {
        var normalized = mode is "list" or "table" ? mode : "grid";
        if (string.Equals(_libraryViewMode, normalized, StringComparison.Ordinal)) return;
        _libraryViewMode = normalized;
        OnPropertyChanged(nameof(IsLibraryGridView));
        OnPropertyChanged(nameof(IsLibraryListView));
        OnPropertyChanged(nameof(IsLibraryTableView));
        OnPropertyChanged(nameof(IsLibraryHomeGalleryOrList));
        OnPropertyChanged(nameof(IsLibraryHomeTable));
        _ = SaveSettingAsync("library.viewMode", normalized);
    }

    public RelayCommand AddGameCommand { get; }
    public RelayCommand EditGameCommand { get; }
    public RelayCommand DeleteGameCommand { get; }
    public RelayCommand ManageGroupsCommand { get; }
    public AsyncRelayCommand LaunchGameCommand { get; }
    public AsyncRelayCommand ToggleFavoriteCommand { get; }
    public AsyncRelayCommand ToggleHiddenCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SyncAchievementsCommand { get; }
    public AsyncRelayCommand SyncAllAchievementsCommand { get; }
    public AsyncRelayCommand DisconnectRetroAchievementsCommand { get; }
    public AsyncRelayCommand BindAchievementTitleToSelectedGameCommand { get; }
    public IAchievementReadService AchievementReads => _achievementRead;
    public Services.Emulation.RomScannerService RomScanner => _romScanner;
    public Services.Emulation.RetroAchievementsHashIndexService RetroAchievementsHashIndex => _raHashIndex;
    public Services.Emulation.EmulatorDetectorService EmulatorDetector => _emulatorDetector;
    public bool IsRetroAchievementsConnected
    {
        get => _isRetroAchievementsConnected;
        private set
        {
            if (_isRetroAchievementsConnected == value) return;
            _isRetroAchievementsConnected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSyncAllAchievements));
            OnPropertyChanged(nameof(CanSyncSelectedCopy));
            (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (DisconnectRetroAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        }
    }
    public string RetroAchievementsUserName { get => _retroAchievementsUserName; private set { _retroAchievementsUserName = value; OnPropertyChanged(); } }
    public string RetroAchievementsStatus { get => LocalizationService.Translate(_retroAchievementsStatus); private set { _retroAchievementsStatus = value; OnPropertyChanged(); } }
    public string RetroAchievementsMode
    {
        get => _retroAchievementsMode;
        set
        {
            var selected = value is AchievementMode.Hardcore ? AchievementMode.Hardcore : AchievementMode.Softcore;
            if (_retroAchievementsMode == selected) return;
            _retroAchievementsMode = selected;
            OnPropertyChanged();
            ClearPreparedAchievementViews();
            _ = SaveSettingAsync("achievements.retroachievements.mode", selected);
            _ = RefreshAchievementTitleHistoryAsync();
            if (SelectedGameCopy?.Store == "Emulador") _ = LoadSelectedAchievementsAsync();
        }
    }
    public bool IsAchievementQueueBusy
    {
        get => _isAchievementQueueBusy;
        private set { if (_isAchievementQueueBusy == value) return; _isAchievementQueueBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsAchievementQueueIdle)); (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged(); }
    }
    public bool IsAchievementQueueIdle => !IsAchievementQueueBusy;
    public bool CanSyncAllAchievements => IsSteamConnected || IsEpicConnected || IsGogConnected || IsEaConnected || IsUbisoftConnected || IsXboxConnected || IsRetroAchievementsConnected;
    public string AchievementQueueStatus
    {
        get => LocalizationService.Translate(_achievementQueueStatus);
        private set { if (_achievementQueueStatus == value) return; _achievementQueueStatus = value; OnPropertyChanged(); }
    }

    public Task LoadAsync(CancellationToken cancellationToken = default) => LoadCoreAsync(cancellationToken, false, null);
    internal Task LoadForStartupAsync(CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
        => LoadCoreAsync(cancellationToken, true, prefetchedPreferences);
    private async Task LoadCoreAsync(CancellationToken cancellationToken, bool deferSecondary, IReadOnlyDictionary<string, string>? prefetchedPreferences)
    {
        IsLoading = true;
        try
        {
            if (prefetchedPreferences is null)
            {
                await Task.Run(() => _store.InitializeAsync(cancellationToken), cancellationToken);
                prefetchedPreferences = await Task.Run(() => _store.GetAllPreferencesAsync(cancellationToken), cancellationToken);
            }
            string? Pref(string key) => prefetchedPreferences.GetValueOrDefault(key);

            try { await Audio.LoadAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainViewModel", "MainViewModel suppressed exception", diagnosticError); }
            if (!deferSecondary) await LoadOffersAsync(cancellationToken, prefetchedPreferences);
            _coverSizePreference = ResolveOption(Pref("library.coverSize") ?? _coverSizePreference, CoverSizeOptions, "medium");
            _densityPreference = ResolveOption(Pref("library.density") ?? _densityPreference, DensityOptions, "comfortable");
            _selectedSort = ResolveOption(Pref("library.defaultSort") ?? _selectedSort, SortOptions, "alphabetical");
            _sortDescending = _selectedSort is "recent" or "playtime";
            var storedViewMode = Pref("library.viewMode");
            _libraryViewMode = string.Equals(storedViewMode, "list", StringComparison.OrdinalIgnoreCase) ? "list"
                : string.Equals(storedViewMode, "table", StringComparison.OrdinalIgnoreCase) ? "table"
                : "grid";
            _showRecent = !string.Equals(Pref("library.showRecent"), "false", StringComparison.OrdinalIgnoreCase);
            _showShelf = !string.Equals(Pref("library.showShelf"), "false", StringComparison.OrdinalIgnoreCase);
            _showStats = !string.Equals(Pref("library.showStats"), "false", StringComparison.OrdinalIgnoreCase);
            _showCardTitles = !string.Equals(Pref("library.cards.showTitles"), "false", StringComparison.OrdinalIgnoreCase);
            _showCardStores = !string.Equals(Pref("library.cards.showStores"), "false", StringComparison.OrdinalIgnoreCase);
            _showCardPlaytime = string.Equals(Pref("library.cards.showPlaytime"), "true", StringComparison.OrdinalIgnoreCase);
            _showInstalledBadge = !string.Equals(Pref("library.cards.showInstalled"), "false", StringComparison.OrdinalIgnoreCase);
            _showFavoriteBadge = !string.Equals(Pref("library.cards.showFavorite"), "false", StringComparison.OrdinalIgnoreCase);
            _coverImageFit = Pref("library.cards.imageFit") == "cover" ? "cover" : "contain";
            _showDetailPlaytime = !string.Equals(Pref("gameDetails.showPlaytime"), "false", StringComparison.OrdinalIgnoreCase);
            _showDetailLastPlayed = !string.Equals(Pref("gameDetails.showLastPlayed"), "false", StringComparison.OrdinalIgnoreCase);
            _showDetailAchievements = !string.Equals(Pref("gameDetails.showAchievements"), "false", StringComparison.OrdinalIgnoreCase);
            _heroDimming = Pref("gameDetails.heroDimming") switch { "soft" => "soft", "intense" => "intense", _ => "standard" };
            LoadActivityPeriod(Pref("profile.activityPeriod"));
            OnPropertyChanged(nameof(CoverSizePreference));
            OnPropertyChanged(nameof(DensityPreference)); OnPropertyChanged(nameof(SelectedSort)); OnPropertyChanged(nameof(ActiveSortKey)); OnPropertyChanged(nameof(SortDescending)); OnPropertyChanged(nameof(IsLibraryListView)); OnPropertyChanged(nameof(IsLibraryGridView)); OnPropertyChanged(nameof(IsLibraryTableView)); OnPropertyChanged(nameof(IsLibraryHomeGalleryOrList)); OnPropertyChanged(nameof(IsLibraryHomeTable)); OnPropertyChanged(nameof(ShowRecent));
            OnPropertyChanged(nameof(ShowShelf)); OnPropertyChanged(nameof(ShowStats));
            OnPropertyChanged(nameof(ShowCardTitles)); OnPropertyChanged(nameof(ShowCardStores)); OnPropertyChanged(nameof(ShowCardPlaytime));
            OnPropertyChanged(nameof(ShowInstalledBadge)); OnPropertyChanged(nameof(ShowFavoriteBadge));
            OnPropertyChanged(nameof(CoverImageFit)); OnPropertyChanged(nameof(CoverImageStretch));
            OnPropertyChanged(nameof(ShowDetailPlaytime)); OnPropertyChanged(nameof(ShowDetailLastPlayed)); OnPropertyChanged(nameof(ShowDetailAchievements));
            OnPropertyChanged(nameof(HeroDimming)); OnPropertyChanged(nameof(HeroScrimBrush));
            CoverSizeChanged?.Invoke(CoverSizePreference); DensityChanged?.Invoke(DensityPreference);

            if (!deferSecondary) await LoadStartupConnectionsAsync(cancellationToken, prefetchedPreferences);
            if (!await RefreshCoreAsync(cancellationToken, preserveGallery: false, throwOnFailure: deferSecondary, prefetchedPreferences))
            {
                return;
            }
            await HltbIndex.LoadAsync(cancellationToken);
            ApplyHltbIndexToLibraryGames();
            await ReloadQuickFilterPresetsAsync(cancellationToken);

            if (!deferSecondary && HasNewsFeeds) _ = RefreshNewsAsync();

            StatusMessage = Profile.GamesTotal == 0
                ? "Añade un juego para empezar a construir tu biblioteca."
                : LocalizationService.Format("{0} juegos guardados en este equipo.", Profile.GamesTotal);
        }
        catch (Exception exception)
        {
            if (deferSecondary) throw;
            StatusMessage = LocalizationService.Format("No se pudo abrir la biblioteca: {0}", LocalizationService.Translate(exception.Message));
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal async Task CompleteStartupServicesAsync(CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        await EnsureOffersLoadedAsync(cancellationToken, prefetchedPreferences);
        var libraryChanged = await LoadStartupConnectionsAsync(cancellationToken, prefetchedPreferences);
        if (libraryChanged) await RefreshAsync(cancellationToken);
    }

    private async Task<bool> LoadStartupConnectionsAsync(CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        await LoadSteamConnectionStateAsync(cancellationToken);
        var raMode = prefetchedPreferences is not null
            ? prefetchedPreferences.GetValueOrDefault("achievements.retroachievements.mode")
            : await _store.GetPreferenceAsync("achievements.retroachievements.mode", cancellationToken);
        _retroAchievementsMode = raMode is AchievementMode.Hardcore ? AchievementMode.Hardcore : AchievementMode.Softcore;
        OnPropertyChanged(nameof(RetroAchievementsMode));
        await LoadRetroAchievementsConnectionStateAsync(cancellationToken, refreshHistory: false);
        await RefreshAchievementTitleHistoryAsync(cancellationToken);
        if (prefetchedPreferences is null)
            LoadActivityPeriod(await _store.GetPreferenceAsync("profile.activityPeriod", cancellationToken));
        await LoadEpicConnectionAsync(cancellationToken);
        var importedEpic = IsEpicConnected ? await ImportEpicRecentGamesAsync(cancellationToken) : 0;
        await LoadAccountLibrariesAsync(cancellationToken);
        await RefreshConnectionCardsAsync(cancellationToken);
        try { await LoadNewsConfigurationAsync(cancellationToken); }
        catch { SetNewsStatus("NewsRefreshFailed"); }
        return importedEpic > 0;
    }

    public Task<bool> RefreshAsync(CancellationToken cancellationToken = default, bool preserveGallery = false, bool throwOnFailure = false)
        => RefreshCoreAsync(cancellationToken, preserveGallery, throwOnFailure, null);

    private async Task<bool> RefreshCoreAsync(
        CancellationToken cancellationToken,
        bool preserveGallery,
        bool throwOnFailure,
        IReadOnlyDictionary<string, string>? prefetchedPreferences)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            return await dispatcher.InvokeAsync(() => RefreshCoreAsync(cancellationToken, preserveGallery, throwOnFailure, prefetchedPreferences)).Task.Unwrap();
        var generation = Interlocked.Increment(ref _refreshGeneration);
        IsLoading = true;
        try
        {
            var snapshot = await Task.Run(async () =>
            {
                async Task<string?> ReadPrefAsync(string key) =>
                    prefetchedPreferences is not null
                        ? prefetchedPreferences.GetValueOrDefault(key)
                        : await _store.GetPreferenceAsync(key, cancellationToken);

                var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, cancellationToken);
                var collections = await _store.GetCollectionsAsync(cancellationToken);
                var resumeDaysText = await ReadPrefAsync(ActivityResumeAfterDaysKey);
                var resumeDays = ParseActivityResumeAfterDays(resumeDaysText);
                var activeProfile = await _store.GetActiveLocalProfileAsync(cancellationToken);
                var profile = await _store.GetProfileAsync(cancellationToken, resumeDays);
                var localActivity = await _store.GetLocalGameActivityAsync(cancellationToken);
                var memberships = await _store.GetCollectionMembershipsAsync(cancellationToken);
                var groups = await _store.GetSidebarCollectionsAsync(cancellationToken);
                var collapsed = await ReadPrefAsync("library.collapsedGroups");
                var sidebarOrder = await ReadPrefAsync("library.sidebarOrder");
                var sidebarGroupNames = await ReadPrefAsync("library.sidebarGroupNames");
                var hiddenSidebarGroups = await ReadPrefAsync("library.hiddenSidebarGroups");
                return (Games: games.ToArray(), Collections: collections, ActiveProfile: activeProfile, Profile: profile, LocalActivity: localActivity,
                    ResumeDays: resumeDays, Memberships: memberships, Groups: groups, Collapsed: collapsed,
                    SidebarOrder: sidebarOrder, SidebarGroupNames: sidebarGroupNames, HiddenSidebarGroups: hiddenSidebarGroups);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || generation != _refreshGeneration) return false;
            _libraryGames = snapshot.Games;
            LocalGameActivityById = snapshot.LocalActivity;
            OnPropertyChanged(nameof(LocalGameActivityById));
        OnPropertyChanged(nameof(SelectedGameLocalActivity));
        OnPropertyChanged(nameof(SelectedGameLocalActivityLabel));
        OnPropertyChanged(nameof(SelectedGameStorePlaytimeLabel));
            ApplyActivityResumeAfterDays(snapshot.ResumeDays);
            var visibleLibraryGames = _libraryGames.Where(game => !game.IsHidden).ToArray();
            Replace(DesktopSidebarGames, visibleLibraryGames
                .OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase));
            Replace(DesktopQuickLaunchGames, visibleLibraryGames
                .Where(game => game.LastPlayedAtUtc is not null)
                .OrderByDescending(game => game.LastPlayedAtUtc)
                .Take(5));
            if (_activeQuickPreset is not null)
            {
                _controllerPresetGames = LibraryFilterEngine.EvaluateAll(
                    snapshot.Games,
                    [],
                    activePreset: _activeQuickPreset,
                    collectionMembershipsById: snapshot.Groups.ToDictionary(g => g.Id, g => g.GameIds is HashSet<long> hs ? hs : new HashSet<long>(g.GameIds)),
                    controllerPreferences: _cachedControllerPreferences,
                    includePartialControllerSupport: _cachedIncludePartialController,
                    isConsole: false,
                    consoleCompatibleOnly: false).FilteredGames;
            }
            else if (_controllerPreset is not null)
                _controllerPresetGames = await new ControllerLibraryService(_store).LoadAsync(await _store.GetPreferenceAsync("controller.partial") != "false", _controllerPreset, compatibleOnly: false);
            _collectionMemberships = snapshot.Memberships;
            _sidebarCollections = snapshot.Groups;
            LoadCollapsedGroups(snapshot.Collapsed);
            LoadSidebarOrder(snapshot.SidebarOrder);
            LoadSidebarGroupCustomization(snapshot.SidebarGroupNames, snapshot.HiddenSidebarGroups);
            RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());
            _activeLocalProfile = snapshot.ActiveProfile;
            Profile = snapshot.Profile;
            _applyingLibrary = true;
            try
            {
                var collections = new (string Id, string Label)[]
                {
                    (LibraryStore.AllCollectionsId, LocalizationService.Translate("Todas las colecciones")),
                    (SteamSourceFilter, LocalizationService.Translate("Steam")),
                    (EpicSourceFilter, LocalizationService.Translate("Epic Games")),
                    (GogSourceFilter, LocalizationService.Translate("GOG")),
                    (EaSourceFilter, LocalizationService.Translate("EA")),
                    (UbisoftSourceFilter, LocalizationService.Translate("Ubisoft Connect")),
                    (RockstarSourceFilter, LocalizationService.Translate("Rockstar")),
                    (AmazonSourceFilter, LocalizationService.Translate("Amazon Games")),
                    (BattleNetSourceFilter, LocalizationService.Translate("Battle.net")),
                    (XboxSourceFilter, LocalizationService.Translate("Xbox")),
                    (ItchSourceFilter, LocalizationService.Translate("itch.io"))
                }.Concat(snapshot.Collections.Select(name => (name, name))).ToArray();
                SyncCollectionFilters(collections);
                OnPropertyChanged(nameof(SelectedCollection));
                OnPropertyChanged(nameof(SelectedCollectionOption));
            }
            finally { _applyingLibrary = false; }
            Replace(RecentlyPlayed, Profile.RecentlyPlayed);
            Replace(MostPlayed, Profile.MostPlayed);
            await RefreshActivityAsync(cancellationToken);
            Replace(LibraryRecentlyPlayed, _libraryGames.Where(game => !game.IsHidden && game.LastPlayedAtUtc is not null)
                .OrderByDescending(game => game.LastPlayedAtUtc).Take(6));
            ApplyLibraryFilters();
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateDescription));
            OnPropertyChanged(nameof(AllLibraryGames));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            if (!_disposed && generation == _refreshGeneration) StatusMessage = LocalizationService.Format("No se pudo actualizar la biblioteca: {0}", LocalizationService.Translate(exception.Message));
            if (throwOnFailure) throw;
            return false;
        }
        finally { if (!_disposed && generation == _refreshGeneration) IsLoading = false; }
    }

    private void ApplyLibraryFilters()
    {
        if (_disposed) return;
        var selectedId = SelectedGame?.Id;
        var query = SearchText.Trim();
        IEnumerable<Game> games = (_controllerPresetGames ?? _libraryGames).Where(game => _controllerPreset?.Hidden == true || SelectedFilter == HiddenFilterId ? game.IsHidden : !game.IsHidden);
        if (SelectedFilter == FavoritesFilterId) games = games.Where(game => game.IsFavorite);
        if (SelectedFilter == InstalledFilterId) games = games.Where(game => game.IsInstalled);
        if (SelectedFilter.StartsWith(CompletionStatusFilterPrefix, StringComparison.Ordinal))
        {
            var requiredStatus = GameCompletionStatus.Normalize(SelectedFilter[CompletionStatusFilterPrefix.Length..]);
            games = games.Where(game => string.Equals(game.CompletionStatus, requiredStatus, StringComparison.Ordinal));
        }
        if (SelectedFilter == RecentFilterId) games = games.Where(game => game.LastPlayedAtUtc.HasValue)
            .OrderByDescending(game => game.LastPlayedAtUtc).Take(20);
        if (SelectedCollection == SteamSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Steam"));
        else if (SelectedCollection == EpicSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Epic"));
        else if (SelectedCollection == GogSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "GOG"));
        else if (SelectedCollection == EaSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "EA"));
        else if (SelectedCollection == UbisoftSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Ubisoft"));
        else if (SelectedCollection == RockstarSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Rockstar"));
        else if (SelectedCollection == AmazonSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Amazon"));
        else if (SelectedCollection == BattleNetSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "BattleNet"));
        else if (SelectedCollection == XboxSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Xbox"));
        else if (SelectedCollection == ItchSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Itch"));
        else if (SelectedCollection != LibraryStore.AllCollectionsId)
            games = games.Where(game => _collectionMemberships.TryGetValue(SelectedCollection, out var ids) && ids.Contains(game.Id));
        if (query.Length > 0)
            games = games.Where(game => game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Platform.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Tags.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Collections.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        games = ApplyLibrarySort(games);
        var filtered = games.ToArray();
        _applyingLibrary = true;
        try
        {
            Replace(Games, filtered);
            SelectedGame = filtered.FirstOrDefault(game => game.Id == selectedId) ?? filtered.FirstOrDefault();
            UpdateGalleryRows();
        }
        finally { _applyingLibrary = false; }
        LibrarySelection.PruneToVisible(filtered);
        RefreshQuickFilterChips();
        if (filtered.Length == 0) IsLibraryHome = true;
        OnPropertyChanged(nameof(HasGames));
        OnPropertyChanged(nameof(HasSelection));
        StatusMessage = filtered.Length == 0 ? "No hay juegos que coincidan. Prueba otros filtros." : LocalizationService.Format("{0} juegos · los cambios se guardan en este equipo.", filtered.Length);
    }

    public void SetGalleryColumns(int columns)
    {
        columns = Math.Clamp(columns, 1, 64);
        if (_galleryColumns == columns) return;
        _galleryColumns = columns;
        OnPropertyChanged(nameof(GalleryColumns));
        UpdateGalleryRows();
    }

    public void ApplyDefaultSettingsInMemory()
    {
        _suppressPreferenceWrites = true;
        try
        {
            CoverSizePreference = "medium";
            DensityPreference = "comfortable";
            SelectedSort = "alphabetical";
            IsLibraryGridView = true;
            ShowRecent = ShowShelf = ShowStats = true;
            ShowCardTitles = ShowCardStores = ShowInstalledBadge = ShowFavoriteBadge = true;
            ShowCardPlaytime = false;
            CoverImageFit = "contain";
            ShowDetailPlaytime = ShowDetailLastPlayed = ShowDetailAchievements = true;
            HeroDimming = "standard";
            EpicOnlyInstalled = false;
        }
        finally { _suppressPreferenceWrites = false; }
    }

    private void UpdateGalleryRows()
    {
        Replace(GalleryRows, Games
            .Chunk(_galleryColumns)
            .Select(row => new LibraryGridRow(row)));
    }

    public bool HasGames => Games.Count > 0;
    public bool HasSelection => SelectedGame is not null;
    public string EmptyStateTitle => LocalizationService.Translate(Profile.GamesTotal == 0 ? "Aquí empieza tu biblioteca" : "No hay juegos que coincidan");
    public string EmptyStateDescription => Profile.GamesTotal == 0
        ? LocalizationService.Translate("Connect a store to start your library, or add games manually.")
        : LocalizationService.Translate("Prueba otros filtros o añade un juego a tu biblioteca.");


    public void RefreshLocalizedPresentation()
    {
        if (!_disposed && _selectedContentLanguage != LocalizationService.CurrentCode)
        {
            _selectedContentLanguage = LocalizationService.CurrentCode;
            if (SelectedGameCopy is not null) _ = LoadSelectedAchievementsAsync();
            if (SelectedGame is not null) OnSelectedGameChanged(SelectedGame);
        }
        RefreshOptionLabels(Filters, CreateFilterOptions());
        RefreshQuickWinLocalizedOptions();
        RefreshOptionLabels(SortOptions, Options(("alphabetical", "Orden alfabético"), ("recent", "Jugados recientemente"), ("playtime", "Tiempo jugado")));
        RefreshOptionLabels(CoverSizeOptions, Options(("small", "Pequeño"), ("medium", "Mediano"), ("large", "Grande")));
        RefreshOptionLabels(DensityOptions, Options(("compact", "Compacta"), ("comfortable", "Cómoda")));
        RefreshOptionLabels(CoverImageFitOptions, Options(("contain", "Imagen completa"), ("cover", "Rellenar el marco")));
        RefreshOptionLabels(HeroDimmingOptions, Options(("soft", "Suave"), ("standard", "Estándar"), ("intense", "Intenso")));
        RefreshOptionLabels(AchievementFilters, Options(("all", "Todos"), ("unlocked", "Conseguidos"), ("pending", "Pendientes"), ("secret", "Secretos")));
        RefreshOptionLabels(AchievementSortOptions, Options(("status", "Por estado"), ("recent", "Fecha reciente"), ("name", "Nombre")));

        OnPropertyChanged(string.Empty);
        OnPropertyChanged(nameof(Filters));
        OnPropertyChanged(nameof(SortOptions));
        OnPropertyChanged(nameof(CoverSizeOptions));
        OnPropertyChanged(nameof(DensityOptions));
        OnPropertyChanged(nameof(CoverImageFitOptions));
        OnPropertyChanged(nameof(HeroDimmingOptions));
        OnPropertyChanged(nameof(AchievementFilters));
        OnPropertyChanged(nameof(AchievementSortOptions));
        OnPropertyChanged(nameof(SelectedGameSourcesLabel));
        OnPropertyChanged(nameof(SelectedGamePlaytimeLabel));
        OnPropertyChanged(nameof(SelectedGameLastPlayedLabel));
            OnPropertyChanged(nameof(SelectedGameLocalActivity));
            OnPropertyChanged(nameof(SelectedGameLocalActivityLabel));
            OnPropertyChanged(nameof(SelectedGameStorePlaytimeLabel));
        OnPropertyChanged(nameof(SelectedGameTagsLabel));
        OnPropertyChanged(nameof(SelectedLaunchLabel));
        OnPropertyChanged(nameof(SelectedLaunchToolTip));
        OnPropertyChanged(nameof(ActivityPeriodOptions));
        OnPropertyChanged(nameof(SelectedActivityPeriod));
        OnPropertyChanged(nameof(SelectedActivityPeriodId));
        OnPropertyChanged(nameof(SelectedCopyStatus));
        OnPropertyChanged(nameof(SelectedCopyPlaytimeStatus));
        OnPropertyChanged(nameof(SelectedMetadataDescription));
        NotifyDesktopGameDetailsChanged();
        var collectionLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LibraryStore.AllCollectionsId] = "Todas las colecciones",
            [SteamSourceFilter] = "Steam", [EpicSourceFilter] = "Epic Games",
            [GogSourceFilter] = "GOG", [EaSourceFilter] = "EA", [UbisoftSourceFilter] = "Ubisoft Connect", [RockstarSourceFilter] = "Rockstar", [AmazonSourceFilter] = "Amazon Games", [BattleNetSourceFilter] = "Battle.net", [XboxSourceFilter] = "Xbox", [ItchSourceFilter] = "itch.io"
        };
        foreach (var option in CollectionFilters)
            if (collectionLabels.TryGetValue(option.Id, out var source))
                option.RefreshLabel(LocalizationService.Translate(source));
        foreach (var option in ActivityPeriodOptions)
            option.RefreshLabel(ActivityPeriodLabel(Enum.Parse<ActivityPeriod>(option.Id)));
        foreach (var option in ActivityResumeAfterDaysOptions)
            option.RefreshLabel(LocalizationService.FormatKey("ActivityResumeDays", int.Parse(option.Id, CultureInfo.InvariantCulture)));
        OnPropertyChanged(nameof(NewsStatus));

        OnPropertyChanged(nameof(SelectedCollection));
        if (Games is ResettableObservableCollection<Game> games) games.Refresh();
        if (GalleryRows is ResettableObservableCollection<LibraryGridRow> galleryRows) galleryRows.Refresh();
        if (RecentlyPlayed is ResettableObservableCollection<ActivityGameSummary> recentlyPlayed) recentlyPlayed.Refresh();
        if (LibraryRecentlyPlayed is ResettableObservableCollection<Game> libraryRecentlyPlayed) libraryRecentlyPlayed.Refresh();
        if (MostPlayed is ResettableObservableCollection<ActivityGameSummary> mostPlayed) mostPlayed.Refresh();
        if (NewsArticles is ResettableObservableCollection<NewsArticle> newsArticles) newsArticles.Refresh();
        if (ActivityWeeks is ResettableObservableCollection<ActivityBar> activity) activity.Refresh();
        if (SelectedAchievements is ResettableObservableCollection<GameAchievement> achievements) achievements.Refresh();
        if (VisibleAchievements is ResettableObservableCollection<GameAchievement> visibleAchievements) visibleAchievements.Refresh();
        CollectionViewSource.GetDefaultView(RecentlyPlayed).Refresh();
        CollectionViewSource.GetDefaultView(LibraryRecentlyPlayed).Refresh();
        CollectionViewSource.GetDefaultView(MostPlayed).Refresh();
        CollectionViewSource.GetDefaultView(ActivityWeeks).Refresh();
        CollectionViewSource.GetDefaultView(DownloadJobs).Refresh();
        if (OfferListings is ResettableObservableCollection<OfferListing> offerListings) offerListings.Refresh();
        if (FeaturedOfferListings is ResettableObservableCollection<OfferListing> featuredOffers) featuredOffers.Refresh();
        PopularOfferShelf?.RefreshLocalization(); HighDiscountOfferShelf?.RefreshLocalization(); FreeOfferShelf?.RefreshLocalization();
        RefreshOfferLocalization();
        foreach (var job in DownloadJobs) job.RefreshLocalization();
        if (SelectedGame is not null) { OnPropertyChanged(nameof(SelectedGame)); OnPropertyChanged(nameof(SelectedGameCopy)); }
        OnPropertyChanged(nameof(Profile));
        NotifyProfileInsightsChanged();
        OnPropertyChanged(nameof(OfferKindFilters)); OnPropertyChanged(nameof(OfferStoreFilters)); OnPropertyChanged(nameof(OfferCountries));
        // WPF may clear ComboBox selection while localized item sources are replaced.
        // Reapply stable IDs after the binding engine has processed those replacements.
        ScheduleLocalizedOptionSelectionRefresh();
        OnPropertyChanged(nameof(OfferCatalogHeading)); OnPropertyChanged(nameof(OfferEmptyState));
        OnPropertyChanged(nameof(OffersStatus)); OnPropertyChanged(nameof(DownloadStatus));
        OnPropertyChanged(nameof(EpicStateLabel)); OnPropertyChanged(nameof(EpicStatus)); OnPropertyChanged(nameof(EpicLastSyncLabel));
        OnPropertyChanged(nameof(GogConnectionStatus)); OnPropertyChanged(nameof(ControllerOfferFeedStatus));
        OnPropertyChanged(nameof(SteamConnectionStatus)); OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(SelectedAchievementStatus)); OnPropertyChanged(nameof(AchievementQueueStatus));
        OnPropertyChanged(nameof(RetroAchievementsStatus)); OnPropertyChanged(nameof(SelectedAchievementTitleStatus));
        foreach (var card in ConnectionCards) card.RefreshLocalization();
        RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());
    }

    public void SetStatusMessage(string message) => StatusMessage = message;

    private void ScheduleLocalizedOptionSelectionRefresh()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            ReapplyLocalizedOptionSelections();
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(ReapplyLocalizedOptionSelections));
    }

    private void ReapplyLocalizedOptionSelections()
    {
        OnPropertyChanged(nameof(SelectedFilter));
        OnPropertyChanged(nameof(SelectedCollection));
        OnPropertyChanged(nameof(SelectedCollectionOption));
        OnPropertyChanged(nameof(SelectedSort));
        OnPropertyChanged(nameof(CoverSizePreference));
        OnPropertyChanged(nameof(DensityPreference));
        OnPropertyChanged(nameof(CoverImageFit));
        OnPropertyChanged(nameof(SelectedAchievementFilter));
        OnPropertyChanged(nameof(SelectedAchievementSort));
        OnPropertyChanged(nameof(SelectedActivityPeriodId));
        OnPropertyChanged(nameof(SelectedOfferCountry));
        OnPropertyChanged(nameof(SelectedOfferKind));
        OnPropertyChanged(nameof(SelectedOfferStore));
        OnPropertyChanged(nameof(SelectedOfferStoreOption));
    }

    public async Task SaveGameAsync(
        GameDraft draft,
        long? id = null,
        CancellationToken cancellationToken = default,
        SteamStoreMetadata? steamMetadata = null,
        SteamAutofillMedia? steamMedia = null)
    {
        try
        {
            var savedGameId = await _store.SaveGameAsync(draft, id, cancellationToken);
            if (steamMetadata is not null)
            {
                await _store.SaveSteamStoreMetadataAsync(savedGameId, steamMetadata, cancellationToken, requireSteamCopy: false);
            }
            if ((steamMedia ?? (steamMetadata is { } selected
                ? new SteamAutofillMedia(selected.AppId, null, null, null, null) : null)) is { } selectedMedia)
            {
                await _store.SaveSteamMetadataMediaAsync(savedGameId, selectedMedia, cancellationToken, explicitMatch: true);
            }
            SearchText = string.Empty;
            SelectedFilter = "Todos";
            SelectedCollection = LibraryStore.AllCollectionsId;
            await RefreshAsync(cancellationToken);
            SelectedGame = Games.FirstOrDefault(game => game.Id == savedGameId)
                ?? Games.FirstOrDefault(game => string.Equals(game.Title, draft.Title.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? SelectedGame;
            StatusMessage = id is null
                ? LocalizationService.Format("{0} se añadió a tu biblioteca.", draft.Title.Trim())
                : LocalizationService.Format("{0} se ha actualizado.", draft.Title.Trim());
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
            throw;
        }
    }

    public async Task DeleteUserAddedGameAsync(Game game, CancellationToken cancellationToken = default)
    {
        var wasSelected = SelectedGame?.Id == game.Id;
        await _store.DeleteUserAddedGameAsync(game.Id, cancellationToken);
        if (wasSelected)
        {
            SelectedGame = null;
            IsLibraryHome = true;
        }
        await RefreshAsync(cancellationToken, preserveGallery: !wasSelected);
        if (wasSelected)
        {
            IsLibraryHome = true;
        }
        StatusMessage = LocalizationService.FormatKey("DeleteUserGameSuccess", game.Title);
    }

    public async Task RefreshAfterGroupChangeAsync(CancellationToken ct = default)
    {
        var selectedId = SelectedGame?.Id;
        await RefreshAsync(ct);
        if (selectedId is { } id) SelectedGame = Games.FirstOrDefault(game => game.Id == id) ?? Games.FirstOrDefault();
        IsLibraryHome = SelectedGame is null;
    }


    private async Task LaunchSelectedAsync()
    {
        try
        {
            if (SelectedGame is not { } game || SelectedGameCopy is not { } copy)
            {
                var message = LocalizationService.Translate("No available copy");
                StatusMessage = message;
                ActionWarningRequested?.Invoke(this, new(LocalizationService.TranslateKey("ExternalClientLaunchUnavailableTitle"), message));
                return;
            }

            var capability = _gameActions.GetActionCapability(copy);
            if (!capability.Available)
            {
                var reason = LocalizationService.Translate(capability.Reason.Length > 0 ? capability.Reason : "This action is not available.");
                StatusMessage = reason;
                ActionWarningRequested?.Invoke(this, new(
                    LocalizationService.TranslateKey("ExternalClientLaunchUnavailableTitle"),
                    reason,
                    capability.MissingClientStore));
                return;
            }

            switch (capability.ActionId)
            {
                case "install.managed":
                    RequestDownload(game, copy, copy.IsInstalled ? "Update" : "Install");
                    StatusMessage = LocalizationService.Format("Se ha añadido {0} a la preparación de descarga.", game.Title);
                    return;
                case "install.client":
                    await _gameActions.RequestInstallAsync(copy);
                    StatusMessage = LocalizationService.Format("Se ha enviado {0} a {1}.", game.Title, copy.DisplayLabel);
                    return;
                case "open.store":
                    await _gameActions.OpenStorePageAsync(copy);
                    StatusMessage = LocalizationService.Translate("Se ha abierto la tienda para revisar esta copia.");
                    return;
                case "launch.managed":
                    await RunPreLaunchCloudSaveSyncIfEnabledAsync(game, copy);
                    GameLaunchStarting?.Invoke(this, EventArgs.Empty);
                    await LaunchManagedCopyAsync(game, copy);
                    StatusMessage = LocalizationService.Format("Se ha solicitado el inicio de {0}. La sesión se registrará al detectar el juego.", game.Title);
                    return;
                case "launch.local":
                case "launch.client":
                case "open.client":
                    await RunPreLaunchCloudSaveSyncIfEnabledAsync(game, copy);
                    GameLaunchStarting?.Invoke(this, EventArgs.Empty);
                    await _launcher.LaunchAsync(game, copy);
                    StatusMessage = copy.Store switch
                    {
                        "Steam" => LocalizationService.Format("Se ha enviado {0} a Steam. Sus horas se actualizarán al sincronizar la biblioteca.", game.Title),
                        "Epic" => LocalizationService.Format("Se ha enviado {0} a Epic Games. Sus horas se actualizan al sincronizar Epic.", game.Title),
                        "Rockstar" => LocalizationService.Format("Se ha enviado {0} al launcher de Rockstar Games.", game.Title),
                        "Xbox" => LocalizationService.Format("Se ha iniciado {0} a través de Xbox.", game.Title),
                        "Itch" => LocalizationService.Format("Se ha iniciado {0} desde itch.io.", game.Title),
                        "GOG" when capability.ActionId == "open.client" => LocalizationService.Translate("Se ha abierto GOG Galaxy para revisar este juego."),
                        _ => LocalizationService.Format("Se ha iniciado {0}. Registraré la sesión mientras siga abierto.", game.Title)
                    };
                    return;
                default:
                    var fallback = LocalizationService.Translate(capability.Reason.Length > 0 ? capability.Reason : "This action is not available.");
                    StatusMessage = fallback;
                    ActionWarningRequested?.Invoke(this, new(
                        LocalizationService.TranslateKey("ExternalClientLaunchUnavailableTitle"),
                        fallback,
                        capability.MissingClientStore));
                    return;
            }
        }
        catch (Exception exception)
        {
            var reason = LocalizationService.Translate(exception.Message);
            StatusMessage = LocalizationService.Format("No se pudo iniciar el juego: {0}", reason);
            ActionWarningRequested?.Invoke(this, new(
                LocalizationService.TranslateKey("ExternalClientLaunchUnavailableTitle"),
                reason,
                ExternalClientAvailability.InferMissingClientStore(SelectedGameCopy, exception)));
        }
    }

    private async Task ToggleFavoriteAsync()
    {
        await ToggleFavoriteForGameAsync(SelectedGame);
    }

    public async Task<bool> ToggleFavoriteForGameAsync(Game? game)
    {
        if (game is null) return false;
        var isFavorite = !game.IsFavorite;
        try { await _store.SetFavoriteAsync(game.Id, isFavorite); }
        catch (Exception error)
        {
            StatusMessage = LocalizationService.Format("Could not save this change: {0}", LocalizationService.Translate(error.Message));
            return false;
        }

        var mayAffectActiveFilter = _selectedFilter == FavoritesFilterId || _controllerPreset?.Favorites == true;
        PatchGamesInMemory(
            new Dictionary<long, Func<Game, Game>> { [game.Id] = item => item with { IsFavorite = isFavorite } },
            mayAffectActiveFilter,
            refreshProfileCounts: true);
        return true;
    }

    private async Task ToggleHiddenAsync()
    {
        var selected = SelectedGame;
        if (selected is null) return;
        var isHidden = !selected.IsHidden;
        try { await _store.SetHiddenAsync(selected.Id, isHidden); }
        catch (Exception error)
        {
            StatusMessage = LocalizationService.Format("Could not save this change: {0}", LocalizationService.Translate(error.Message));
            return;
        }

        PatchGamesInMemory(
            new Dictionary<long, Func<Game, Game>> { [selected.Id] = item => item with { IsHidden = isHidden } },
            mayAffectActiveFilter: true,
            refreshProfileCounts: true);
        IsLibraryHome = true;
    }

    internal void PatchGamesInMemory(
        IReadOnlyDictionary<long, Func<Game, Game>> transforms,
        bool mayAffectActiveFilter,
        bool refreshProfileCounts = false,
        IReadOnlyDictionary<string, HashSet<long>>? updatedCollectionMemberships = null,
        IReadOnlyList<SidebarCollection>? updatedSidebarCollections = null)
    {
        if (_disposed || transforms.Count == 0 && updatedCollectionMemberships is null && updatedSidebarCollections is null) return;

        var sidebarRelevantChange = updatedCollectionMemberships is not null || updatedSidebarCollections is not null;
        var hiddenChanged = false;
        var updatedById = new Dictionary<long, Game>(transforms.Count);

        if (_libraryGames.Count > 0 && transforms.Count > 0)
        {
            var nextLibrary = _libraryGames.ToArray();
            for (var index = 0; index < nextLibrary.Length; index++)
            {
                var current = nextLibrary[index];
                if (!transforms.TryGetValue(current.Id, out var transform)) continue;
                var next = transform(current).WithCachedArtworkState();
                nextLibrary[index] = next;
                updatedById[next.Id] = next;
                if (current.IsHidden != next.IsHidden) hiddenChanged = true;
                if (current.IsHidden != next.IsHidden
                    || current.IsFavorite != next.IsFavorite
                    || !string.Equals(current.Title, next.Title, StringComparison.Ordinal)
                    || !string.Equals(current.Collections, next.Collections, StringComparison.Ordinal))
                    sidebarRelevantChange = true;
            }
            _libraryGames = nextLibrary;
        }

        if (_controllerPresetGames is { Count: > 0 } && updatedById.Count > 0)
        {
            var nextPreset = _controllerPresetGames.ToArray();
            for (var index = 0; index < nextPreset.Length; index++)
            {
                if (updatedById.TryGetValue(nextPreset[index].Id, out var patched))
                    nextPreset[index] = patched;
            }
            _controllerPresetGames = nextPreset;
        }

        if (updatedCollectionMemberships is not null)
        {
            _collectionMemberships = updatedCollectionMemberships;
            var collections = new (string Id, string Label)[]
            {
                (LibraryStore.AllCollectionsId, LocalizationService.Translate("Todas las colecciones")),
                (SteamSourceFilter, LocalizationService.Translate("Steam")),
                (EpicSourceFilter, LocalizationService.Translate("Epic Games")),
                (GogSourceFilter, LocalizationService.Translate("GOG")),
                (EaSourceFilter, LocalizationService.Translate("EA")),
                (UbisoftSourceFilter, LocalizationService.Translate("Ubisoft Connect")),
                (RockstarSourceFilter, LocalizationService.Translate("Rockstar")),
                (AmazonSourceFilter, LocalizationService.Translate("Amazon Games")),
                (BattleNetSourceFilter, LocalizationService.Translate("Battle.net")),
                (XboxSourceFilter, LocalizationService.Translate("Xbox")),
                (ItchSourceFilter, LocalizationService.Translate("itch.io"))
            }.Concat((updatedSidebarCollections ?? _sidebarCollections).Select(item => (item.Name, item.Name))).ToArray();
            _applyingLibrary = true;
            try { SyncCollectionFilters(collections); }
            finally { _applyingLibrary = false; }
        }
        if (updatedSidebarCollections is not null) _sidebarCollections = updatedSidebarCollections;

        if (updatedById.Count > 0)
        {
            if (hiddenChanged)
            {
                var visibleLibraryGames = _libraryGames.Where(item => !item.IsHidden).ToArray();
                Replace(DesktopSidebarGames, visibleLibraryGames.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase));
                Replace(DesktopQuickLaunchGames, visibleLibraryGames.Where(item => item.LastPlayedAtUtc is not null).OrderByDescending(item => item.LastPlayedAtUtc).Take(5));
                Replace(LibraryRecentlyPlayed, visibleLibraryGames.Where(item => item.LastPlayedAtUtc is not null).OrderByDescending(item => item.LastPlayedAtUtc).Take(6));
            }
            else
            {
                PatchCollectionInPlace(DesktopSidebarGames, updatedById);
                PatchCollectionInPlace(DesktopQuickLaunchGames, updatedById);
                PatchCollectionInPlace(LibraryRecentlyPlayed, updatedById);
            }
        }

        if (sidebarRelevantChange)
            RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());

        if (refreshProfileCounts)
        {
            var visible = _libraryGames.Where(item => !item.IsHidden).ToArray();
            Profile = Profile with
            {
                FavoriteGamesCount = visible.Count(item => item.IsFavorite),
                CollectionsCount = _sidebarCollections.Count
            };
        }

        if (mayAffectActiveFilter)
        {
            ApplyLibraryFilters();
        }
        else if (updatedById.Count > 0)
        {
            _applyingLibrary = true;
            try
            {
                PatchCollectionInPlace(Games, updatedById);
                if (SelectedGame is { } currentSelected && updatedById.TryGetValue(currentSelected.Id, out var updatedSelected))
                    SelectedGame = updatedSelected;
                UpdateGalleryRows();
            }
            finally { _applyingLibrary = false; }
        }

        OnPropertyChanged(nameof(AllLibraryGames));
    }

    private static void PatchCollectionInPlace(ObservableCollection<Game> target, IReadOnlyDictionary<long, Game> updatedById)
    {
        for (var index = 0; index < target.Count; index++)
        {
            if (updatedById.TryGetValue(target[index].Id, out var patched))
                target[index] = patched;
        }
    }

    private void ReportAsyncCommandFailure(Exception error) =>
        StatusMessage = LocalizationService.Format("Could not complete this action: {0}", LocalizationService.Translate(error.Message));

    private void LauncherSessionChanged()
    {
        MediaJobs.NotifyGameSessionChanged();
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (_disposed || dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            if (!_disposed) await RefreshAsync(preserveGallery: true);
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void LauncherTrackingFailed()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (_disposed || dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(new Action(() => StatusMessage = "No se pudo completar el registro de la sesión. Se conserva el último tiempo guardado."));
    }

    public Task StopSessionTrackingAsync() => _launcher.StopTrackingAsync();

    private async Task SaveSettingAsync(string key, string value)
    {
        if (_suppressPreferenceWrites) return;
        try { await _store.SetPreferenceAsync(key, value); }
        catch { StatusMessage = "No se pudo guardar uno de los ajustes."; }
    }

    private void ScheduleSearch()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        var token = _searchCancellation.Token;
        _ = SearchAfterDelayAsync(token);
    }

    private void ResetLibraryFilters()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;

        _searchText = string.Empty;
        _selectedFilter = AllFilterId;
        _selectedCollection = LibraryStore.AllCollectionsId;
        OnPropertyChanged(nameof(SearchText));
        OnPropertyChanged(nameof(SelectedFilter));
        OnPropertyChanged(nameof(SelectedFilterLabel));
        OnPropertyChanged(nameof(SelectedCollection));
        OnPropertyChanged(nameof(SelectedCollectionOption));
    }

    private async Task SearchAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(150, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ApplyLibraryFilters();
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Friends?.Dispose();
        GameLaunchStarting -= Audio_GameLaunchStarting;
        _launcher.LaunchChanged -= Audio.HandleGameLaunchChanged;
        _launcher.LaunchChanged -= GameSaveLaunchChanged;
        _saveBackupShutdown.Cancel();
        _saveBackupShutdown.Dispose();
        _ludusaviTools.Dispose();
        YouTubeTrailers.Dispose();
        Audio.Dispose();
        DisposeQuickWins();
        DisposeDiscovery();
        MediaJobs.CancelAllNetworkWork();
        _ = MediaJobs.DisposeAsync().AsTask();
        _offerSearchCancellation?.Cancel();
        _offerSearchCancellation?.Dispose();
        _offerSearchCancellation = null;
        _offerCountryChange?.Cancel();
        _offerFilterSaveCancellation?.Cancel();
        _offerFilterSaveCancellation?.Dispose();
        _offerFilterSaveCancellation = null;
        DisposeMetadataSelection();
        _sessionNotifications.Detach();
        _launcher.SessionChanged -= LauncherSessionChanged;
        _launcher.TrackingFailed -= LauncherTrackingFailed;
        _ = _launcher.StopTrackingAsync();
        Interlocked.Increment(ref _refreshGeneration);
        _epicCancellation?.Cancel();
        _epicSync.Dispose();
        _epicSessions.Dispose();
        EpicApi.Dispose();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
        _achievementCancellation?.Cancel();
        _achievementCancellation?.Dispose();
        _achievementCancellation = null;
        _standaloneAchievementPreparation?.Cancel();
        _achievementSyncCancellation?.Cancel();
        _achievementSyncCancellation?.Dispose();
        _achievementSyncCancellation = null;
        _achievementQueueCancellation?.Cancel();
        _achievementQueueCancellation?.Dispose();
        _achievementQueueCancellation = null;
        _achievementIcons.Dispose();
        _downloads.JobChanged -= Downloads_JobChanged;
        _downloads.JobRemoved -= Downloads_JobRemoved;
        _downloads.QueueSettingsChanged -= Downloads_QueueSettingsChanged;
        StopDownloadTelemetry();
        _ = _downloads.DisposeAsync();
        if (_offersService is not null)
        {
            _offersService.FeedUpdated -= ForwardOffersFeedUpdate;
            _offersService.RefreshProgressChanged -= ForwardOffersRefreshProgress;
            _offersService.Dispose();
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        var snapshot = values.ToArray();
        if (target.SequenceEqual(snapshot)) return;
        if (target is ResettableObservableCollection<T> resettable) { resettable.ReplaceWith(snapshot); return; }
        target.Clear();
        foreach (var value in snapshot)
        {
            target.Add(value);
        }
    }

    private void SyncCollectionFilters(IReadOnlyList<(string Id, string Label)> desired)
    {
        var unique = new List<(string Id, string Label)>(desired.Count);
        var desiredIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in desired)
            if (desiredIds.Add(entry.Id)) unique.Add(entry);

        // Move selection away before removing its option so WPF never sees an orphaned SelectedItem.
        if (!desiredIds.Contains(_selectedCollection))
        {
            _selectedCollection = LibraryStore.AllCollectionsId;
            OnPropertyChanged(nameof(SelectedCollection));
            OnPropertyChanged(nameof(SelectedCollectionOption));
        }

        for (var i = CollectionFilters.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(CollectionFilters[i].Id))
                CollectionFilters.RemoveAt(i);
        }

        for (var targetIndex = 0; targetIndex < unique.Count; targetIndex++)
        {
            var (id, label) = unique[targetIndex];
            var existingIndex = -1;
            for (var i = targetIndex; i < CollectionFilters.Count; i++)
            {
                if (string.Equals(CollectionFilters[i].Id, id, StringComparison.Ordinal))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                CollectionFilters[existingIndex].RefreshLabel(label);
                if (existingIndex != targetIndex)
                    CollectionFilters.Move(existingIndex, targetIndex);
            }
            else
            {
                CollectionFilters.Insert(targetIndex, new LocalizedOption(id, label));
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static void RefreshOptionLabels(IReadOnlyList<LocalizedOption> options, IReadOnlyList<LocalizedOption> translated)
    {
        foreach (var option in options)
            option.RefreshLabel(translated.First(value => value.Id == option.Id).Label);
    }

    private static IReadOnlyList<LocalizedOption> Options(params (string Id, string Source)[] values) =>
        values.Select(value => new LocalizedOption(value.Id, LocalizationService.Translate(value.Source))).ToArray();

    private static readonly IReadOnlyDictionary<string, string> LegacyOptionIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Todos"] = "all", ["Favoritos"] = "favorites", ["Ocultos"] = "hidden",
        ["Orden alfabético"] = "alphabetical", ["Jugados recientemente"] = "recent", ["Tiempo jugado"] = "playtime",
        ["Pequeño"] = "small", ["Mediano"] = "medium", ["Grande"] = "large",
        ["Compacta"] = "compact", ["Cómoda"] = "comfortable",
        ["Conseguidos"] = "unlocked", ["Pendientes"] = "pending", ["Secretos"] = "secret",
        ["Por estado"] = "status", ["Fecha reciente"] = "recent", ["Nombre"] = "name"
    };

    private static string ResolveOption(string? value, IReadOnlyList<LocalizedOption> options, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var option = options.FirstOrDefault(item =>
            string.Equals(item.Id, value, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Label, value, StringComparison.OrdinalIgnoreCase));
        if (option is not null) return option.Id;
        if (LegacyOptionIds.TryGetValue(value, out var legacyId) && options.Any(item => item.Id == legacyId)) return legacyId;
        return fallback;
    }

    private static string OptionLabel(IReadOnlyList<LocalizedOption> options, string id, string fallback) =>
        options.FirstOrDefault(item => item.Id == id)?.Label ?? LocalizationService.Translate(fallback);

    private static string NormalizeCollectionOption(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return LibraryStore.AllCollectionsId;
        if (string.Equals(value, LibraryStore.AllCollectionsId, StringComparison.Ordinal)) return value;
        var fixedOptions = new (string Id, string Source)[]
        {
            (LibraryStore.AllCollectionsId, "Todas las colecciones"),
            (SteamSourceFilter, "Origen: Steam"), (EpicSourceFilter, "Origen: Epic Games"),
            (GogSourceFilter, "Origen: GOG"), (EaSourceFilter, "Origen: EA"), (UbisoftSourceFilter, "Origen: Ubisoft Connect"), (RockstarSourceFilter, "Origen: Rockstar"), (AmazonSourceFilter, "Origen: Amazon Games"), (BattleNetSourceFilter, "Origen: Battle.net"), (XboxSourceFilter, "Origen: Xbox"), (ItchSourceFilter, "Origen: itch.io")
        };
        foreach (var option in fixedOptions)
            if (string.Equals(value, option.Id, StringComparison.Ordinal)
                || string.Equals(value, option.Source, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, LocalizationService.Translate(option.Source), StringComparison.OrdinalIgnoreCase))
                return option.Id;
        return value;
    }
}

public sealed class ActionWarningEventArgs(string title, string message, string? missingClientStore = null) : EventArgs
{
    public string Title { get; } = title;
    public string Message { get; } = message;
    public string? MissingClientStore { get; } = missingClientStore;
}
