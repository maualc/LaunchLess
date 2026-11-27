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
    private readonly IAchievementReadService _achievementRead;
    private readonly RetroAchievementsAchievementProvider _retroAchievements;
    private readonly GuildWars2AchievementProvider _guildWars2;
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
    private bool _isInstalledScanBusy;
    private string _installedScanStatus = "";
    private bool _isLibraryHome = true;
    private bool _isLibraryListView;
    private string _selectedSort = "alphabetical";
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
    private string _retroAchievementsStatus = "Sin conexión";
    private string _retroAchievementsMode = AchievementMode.Softcore;
    private bool _isGuildWars2Connected;
    private string _guildWars2AccountName = "";
    private string _guildWars2Status = "Sin conexión";
    private AchievementTitleHistoryItem? _selectedAchievementTitleHistoryItem;
    private string _selectedAchievementTitleStatus = "Selecciona un título del historial para ver sus logros.";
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
        _launcher.SessionChanged += LauncherSessionChanged;
        _sessionNotifications = new GameSessionNotifications(store, _launcher, Notifications);
        _sessionNotifications.Attach();
        _launcher.TrackingFailed += LauncherTrackingFailed;
        _steam = steam;
        _steamCredentials = steamCredentials;
        _steamWebSessions = new SteamWebSessionStore(store);
        _offersService = offersCatalogService;
        if (_offersService is not null)
        {
            _offersService.FeedUpdated += ForwardOffersFeedUpdate;
            _offersService.RefreshProgressChanged += ForwardOffersRefreshProgress;
        }
        SidebarGames = CollectionViewSource.GetDefaultView(Games);
        SidebarGames.SortDescriptions.Add(new SortDescription(nameof(Game.IsFavorite), ListSortDirection.Descending));
        SidebarGames.SortDescriptions.Add(new SortDescription(nameof(Game.Title), ListSortDirection.Ascending));
        SidebarGames.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Game.SidebarGroup)));
        _achievementIcons = new AchievementIconCache(Path.Combine(Path.GetDirectoryName(databasePath)!, "Media", "Achievements"));
        DatabaseLocation = databasePath;
        InitializeEpic();
        InitializeDownloadCommands();
        var achievementProviders = AchievementProviderCompositionRoot.Create(_store, _steam, _steamCredentials,
            _steamWebSessions, () => SteamProfileId, EpicApi, _epicSessions, _achievementIcons,
            ct => ReadGogAchievementAccessAsync is { } reader ? reader(ct) : Task.FromResult<Services.Friends.GogWebAccess?>(null),
            ct => ReadEaAchievementAccessAsync is { } reader ? reader(ct) : Task.FromResult<Services.Friends.EaWebAccess?>(null),
            ct => ReadUbisoftAchievementSessionAsync is { } reader ? reader(ct) : Task.FromResult<Services.AccountLibraries.UbisoftWebSession?>(null));
        _achievementSync = achievementProviders.SyncService;
        _achievementRead = achievementProviders.ReadService;
        _retroAchievements = achievementProviders.RetroAchievements;
        _guildWars2 = achievementProviders.GuildWars2;
        NavigateCommand = new RelayCommand<int>(page => { SelectedPageIndex = Math.Clamp(page, 0, 9); if (page == 0) IsLibraryHome = true; });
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
        DisconnectGuildWars2Command = new AsyncRelayCommand(DisconnectGuildWars2Async,
            () => IsGuildWars2Connected);
        BindAchievementTitleToSelectedGameCommand = new AsyncRelayCommand(BindAchievementTitleToSelectedGameAsync,
            () => SelectedGame is not null && SelectedAchievementTitleHistoryItem is not null);
        ManageGroupsCommand = new RelayCommand(() => ManageGroupsRequested?.Invoke(this, EventArgs.Empty), () => SelectedGame is not null);
        InitializeOffers();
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
    public GameSaveSnapshotService GameSaveSnapshots { get; }
    public LudusaviToolService LudusaviTools { get; }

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

    private async Task BackupGameSavesAfterSessionAsync(long gameId)
    {
        try { await GameSaveSnapshots.CreateAfterSessionEndAsync(gameId, _saveBackupShutdown.Token); }
        catch (OperationCanceledException) when (_saveBackupShutdown.IsCancellationRequested) { }
        catch { }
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
    public ObservableCollection<LibraryGridRow> GalleryRows { get; } = new ResettableObservableCollection<LibraryGridRow>();
    public ObservableCollection<Game> DesktopSidebarGames { get; } = new ResettableObservableCollection<Game>();
    public ObservableCollection<object> DesktopSidebarEntries { get; } = new ResettableObservableCollection<object>();
    public ObservableCollection<Game> DesktopQuickLaunchGames { get; } = new ResettableObservableCollection<Game>();
    public ICollectionView SidebarGames { get; }
    public const string SteamSourceFilter = "__source_steam";
    public const string EpicSourceFilter = "__source_epic";
    public const string GogSourceFilter = "__source_gog";
    public const string EaSourceFilter = "__source_ea";
    public const string UbisoftSourceFilter = "__source_ubisoft";
    public const string RockstarSourceFilter = "__source_rockstar";
    public const string AmazonSourceFilter = "__source_amazon";
    public const string BattleNetSourceFilter = "__source_battlenet";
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
        get => _selectedAchievementTitleStatus;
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
                "Amazon" => 3,
                "BattleNet" => 4,
                "EA" => 5,
                "Ubisoft" => 6,
                "Rockstar" => 7,
                _ => int.MaxValue
            })
            .Select(provider => new ConnectionCardViewModel(provider.Id, provider.Name, provider.LogoAsset, provider.Capabilities)));
    }
    private double _connectionCardWidth = 560;
    public double ConnectionCardWidth { get => _connectionCardWidth; set { if (Math.Abs(_connectionCardWidth - value) < 1) return; _connectionCardWidth = value; OnPropertyChanged(); } }
    private int _connectionToolColumns = 2;
    public int ConnectionToolColumns { get => _connectionToolColumns; set { if (_connectionToolColumns == value) return; _connectionToolColumns = value; OnPropertyChanged(); } }
    public bool IsInstalledScanBusy { get => _isInstalledScanBusy; private set { if (_isInstalledScanBusy == value) return; _isInstalledScanBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanScanInstalledGames)); } }
    public bool CanScanInstalledGames => !IsLoading && !IsEpicBusy && !IsInstalledScanBusy;
    public string InstalledScanStatus { get => _installedScanStatus; private set { if (_installedScanStatus == value) return; _installedScanStatus = value; OnPropertyChanged(); } }
    private void RefreshConnectionActionLocks()
    {
        foreach (var card in ConnectionCards)
            card.IsOperationBlocked = IsLoading || card.Provider == "Epic" && IsEpicBusy;
    }

    public IReadOnlyList<LocalizedOption> Filters { get; private set; } = Options(("all", "Todos"), ("recent", "Recientes"), ("favorites", "Favoritos"), ("installed", "Instalados"), ("hidden", "Ocultos"));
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

            var previousCopyId = _selectedCopy?.Id;
            _selectedCopy = value;
            _selectedHeroArtworkCandidateIndex = 0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedCopyStatus));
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
            if (!IsLibraryHome && previousCopyId != value?.Id) _ = LoadSelectedAchievementsAsync();
        }
    }

    public string SelectedCopyStatus => LocalizationService.Translate(SelectedGameCopy?.StatusLabel ?? "Sin una copia disponible");
    public string SelectedGameSourcesLabel => SelectedGame?.SourcesLabel ?? "";
    public string SelectedGamePlaytimeLabel => SelectedGame?.PlaytimeLabel ?? "";
    public string SelectedGameLastPlayedLabel => SelectedGame?.LastPlayedLabel ?? "";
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
        _ => false
    };
    public string SelectedAchievementProviderLabel => SelectedGameCopy?.Store switch
    {
        "Steam" => LocalizationService.Translate("Sincronizar Steam"),
        "Epic" => LocalizationService.Translate("Sincronizar Epic"),
        "GOG" => LocalizationService.Translate("Sincronizar GOG"),
        "EA" => LocalizationService.Translate("Sincronizar EA"),
        "Ubisoft" => LocalizationService.Translate("Sincronizar Ubisoft"),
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
            OnPropertyChanged(nameof(CanScanInstalledGames));
            RefreshConnectionActionLocks();
            RefreshCommand?.NotifyCanExecuteChanged();
        }
    }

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
        set { _isLibraryHome = value; OnPropertyChanged(); }
    }

    public string SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var id = ResolveOption(value, SortOptions, "alphabetical");
            if (_selectedSort == id) return;
            _selectedSort = id;
            OnPropertyChanged();
            _ = SaveSettingAsync("library.defaultSort", id);
            ScheduleSearch();
        }
    }

    public bool IsLibraryListView
    {
        get => _isLibraryListView;
        set
        {
            if (_isLibraryListView == value) return;
            _isLibraryListView = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsLibraryGridView));
            _ = SaveSettingAsync("library.viewMode", value ? "list" : "grid");
        }
    }

    public bool IsLibraryGridView
    {
        get => !IsLibraryListView;
        set
        {
            if (value) IsLibraryListView = false;
            else OnPropertyChanged();
        }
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
    public AsyncRelayCommand DisconnectGuildWars2Command { get; }
    public AsyncRelayCommand BindAchievementTitleToSelectedGameCommand { get; }
    public IAchievementReadService AchievementReads => _achievementRead;
    public bool IsRetroAchievementsConnected
    {
        get => _isRetroAchievementsConnected;
        private set
        {
            if (_isRetroAchievementsConnected == value) return;
            _isRetroAchievementsConnected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSyncAllAchievements));
            (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (DisconnectRetroAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        }
    }
    public string RetroAchievementsUserName { get => _retroAchievementsUserName; private set { _retroAchievementsUserName = value; OnPropertyChanged(); } }
    public string RetroAchievementsStatus { get => _retroAchievementsStatus; private set { _retroAchievementsStatus = value; OnPropertyChanged(); } }
    public bool IsGuildWars2Connected
    {
        get => _isGuildWars2Connected;
        private set
        {
            if (_isGuildWars2Connected == value) return;
            _isGuildWars2Connected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSyncAllAchievements));
            (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (DisconnectGuildWars2Command as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        }
    }
    public string GuildWars2AccountName { get => _guildWars2AccountName; private set { _guildWars2AccountName = value; OnPropertyChanged(); } }
    public string GuildWars2Status { get => _guildWars2Status; private set { _guildWars2Status = value; OnPropertyChanged(); } }
    public string RetroAchievementsMode
    {
        get => _retroAchievementsMode;
        set
        {
            var selected = value is AchievementMode.Hardcore ? AchievementMode.Hardcore : AchievementMode.Softcore;
            if (_retroAchievementsMode == selected) return;
            _retroAchievementsMode = selected;
            OnPropertyChanged();
            _ = SaveSettingAsync("achievements.retroachievements.mode", selected);
            _ = RefreshAchievementTitleHistoryAsync();
        }
    }
    public bool IsAchievementQueueBusy
    {
        get => _isAchievementQueueBusy;
        private set { if (_isAchievementQueueBusy == value) return; _isAchievementQueueBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsAchievementQueueIdle)); (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged(); }
    }
    public bool IsAchievementQueueIdle => !IsAchievementQueueBusy;
    public bool CanSyncAllAchievements => IsSteamConnected || IsEpicConnected || IsGogConnected || IsEaConnected || IsUbisoftConnected || IsRetroAchievementsConnected || IsGuildWars2Connected;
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
            catch { }
            if (!deferSecondary) await LoadOffersAsync(cancellationToken, prefetchedPreferences);
            _coverSizePreference = ResolveOption(Pref("library.coverSize") ?? _coverSizePreference, CoverSizeOptions, "medium");
            _densityPreference = ResolveOption(Pref("library.density") ?? _densityPreference, DensityOptions, "comfortable");
            _selectedSort = ResolveOption(Pref("library.defaultSort") ?? _selectedSort, SortOptions, "alphabetical");
            _isLibraryListView = string.Equals(Pref("library.viewMode"), "list", StringComparison.OrdinalIgnoreCase);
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
            OnPropertyChanged(nameof(DensityPreference)); OnPropertyChanged(nameof(SelectedSort)); OnPropertyChanged(nameof(IsLibraryListView)); OnPropertyChanged(nameof(IsLibraryGridView)); OnPropertyChanged(nameof(ShowRecent));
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
        await LoadGuildWars2ConnectionStateAsync(cancellationToken, refreshHistory: false);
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
            if (_controllerPreset is not null)
                _controllerPresetGames = await new ControllerLibraryService(_store).LoadAsync(await _store.GetPreferenceAsync("controller.partial") != "false", _controllerPreset);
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
                    (BattleNetSourceFilter, LocalizationService.Translate("Battle.net"))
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
        else if (SelectedCollection != LibraryStore.AllCollectionsId)
            games = games.Where(game => _collectionMemberships.TryGetValue(SelectedCollection, out var ids) && ids.Contains(game.Id));
        if (query.Length > 0)
            games = games.Where(game => game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Platform.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Tags.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Collections.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        games = SelectedFilter == RecentFilterId ? games.OrderByDescending(game => game.LastPlayedAtUtc)
            : SelectedSort switch
        {
            "recent" => games.OrderByDescending(game => game.LastPlayedAtUtc).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
            "playtime" => games.OrderByDescending(game => game.PlaytimeSeconds).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
        };
        var filtered = games.ToArray();
        _applyingLibrary = true;
        try
        {
            Replace(Games, filtered);
            RebuildSidebarGroups(filtered);
            SelectedGame = filtered.FirstOrDefault(game => game.Id == selectedId) ?? filtered.FirstOrDefault();
            UpdateGalleryRows();
        }
        finally { _applyingLibrary = false; }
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
            IsLibraryListView = false;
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
        RefreshOptionLabels(Filters, Options(("all", "Todos"), ("recent", "Recientes"), ("favorites", "Favoritos"), ("installed", "Instalados"), ("hidden", "Ocultos")));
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
        OnPropertyChanged(nameof(SelectedMetadataGenres));
        OnPropertyChanged(nameof(SelectedMetadataRelease));
        OnPropertyChanged(nameof(SelectedMetadataCompanies));
        OnPropertyChanged(nameof(SelectedMetadataRatings));
        var collectionLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LibraryStore.AllCollectionsId] = "Todas las colecciones",
            [SteamSourceFilter] = "Steam", [EpicSourceFilter] = "Epic Games",
            [GogSourceFilter] = "GOG", [EaSourceFilter] = "EA", [UbisoftSourceFilter] = "Ubisoft Connect", [RockstarSourceFilter] = "Rockstar", [AmazonSourceFilter] = "Amazon Games", [BattleNetSourceFilter] = "Battle.net"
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
        foreach (var card in ConnectionCards) card.RefreshLocalization();
        (SidebarGames as ICollectionView)?.Refresh();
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

    private IProgress<int> SteamSyncProgress(Action<string>? reportToCard = null) => new Progress<int>(percent =>
    {
        var message = LocalizationService.Format("Syncing the Steam library: {0}%", Math.Clamp(percent, 0, 100));
        StatusMessage = message;
        reportToCard?.Invoke(message);
    });

    public async Task<int> SyncSteamLibraryAsync(string apiKey, string steamId, CancellationToken cancellationToken = default, Action<string>? reportToCard = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(apiKey)) apiKey = await _steamCredentials.GetApiKeyAsync(cancellationToken) ?? "";
            SteamIntegrationService.ValidateCredentials(apiKey, steamId);
            IsLoading = true;
            StatusMessage = LocalizationService.Translate("Syncing the Steam library.");
            SteamWebSessionCandidate? matchingWebSession = null;
            try { matchingWebSession = await _steamWebSessions.GetAsync(cancellationToken); }
            catch (System.Security.Cryptography.CryptographicException) { }
            SteamSyncReport report;
            if (matchingWebSession?.AccountId == steamId)
            {
                // Validate the replacement key before saving it; keep the family-capable session.
                await _steam.ReadApiLibraryAsync(apiKey, steamId, cancellationToken);
                report = await SyncSteamWebLibraryAsync(matchingWebSession, cancellationToken, SteamSyncProgress(reportToCard));
            }
            else report = await _steam.SyncLibraryAsync(apiKey, steamId, cancellationToken, SteamSyncProgress(reportToCard));
            await _store.RestoreRemovedImportsAsync("Steam", steamId, cancellationToken);
            await _steamCredentials.SaveAsync(apiKey, steamId, cancellationToken);
            await SetSteamReconnectRequiredAsync(false, cancellationToken);
            await LoadSteamConnectionStateAsync(cancellationToken);
            if (report.TotalGames > 0)
            {
                ResetLibraryFilters();
            }

            if (!await RefreshAsync(cancellationToken, throwOnFailure: true))
            {
                return report.TotalGames;
            }

            if (report.TotalGames > 0)
            {
                SelectedPageIndex = 0;
                StatusMessage = LocalizationService.Format("Steam sincronizado: {0} juegos · {1} añadidos · {2} copias agrupadas · {3} actualizados · {4} fichas completadas.", report.TotalGames, report.AddedGames, report.LinkedCopies, report.UpdatedGames, report.MetadataGamesUpdated);
                if (report.HasPendingMetadata) StatusMessage += " " + LocalizationService.Translate("Quedan fichas por completar en próximas sincronizaciones.");
            }
            else
            {
                StatusMessage = "Steam se conectó, pero no devolvió juegos. Comprueba que el perfil tenga los detalles del juego visibles.";
            }
            return report.TotalGames;
        }
        catch (ProviderConnectionRequiredException exception)
        {
            // A rejected replacement key must not invalidate the previously saved connection.
            StatusMessage = LocalizationService.Format("No se pudo sincronizar Steam: {0}", LocalizationService.Translate(exception.Message));
            throw;
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudo sincronizar Steam: {0}", LocalizationService.Translate(exception.Message));
            throw;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<SteamSyncReport> ActivateSteamWebSessionAsync(SteamWebSessionValidation validation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(validation);
        SteamIntegrationService.ValidateSteamId(validation.Candidate.AccountId);
        await _steamWebSessions.SaveAsync(validation, ct);
        await SetSteamReconnectRequiredAsync(false, ct);
        await LoadSteamConnectionStateAsync(ct);
        StatusMessage = LocalizationService.Format("Sesión web de Steam verificada. Conectado como {0}. Guardando biblioteca…", DisplaySteamAccount(validation.Candidate.DisplayName, validation.Candidate.AccountId));
        var report = await _steam.SaveLibrarySnapshotAsync(validation.Games, validation.Candidate.AccountId, ct);
        await _store.RestoreRemovedImportsAsync("Steam", validation.Candidate.AccountId, ct);
        return report;
    }

    public async Task<int> CompleteSteamWebImportAsync(SteamSyncReport report, CancellationToken ct = default, Action<string>? reportToCard = null)
    {
        var enriched = await _steam.EnrichLibraryMetadataAsync(report, ct, SteamSyncProgress(reportToCard));
        ResetLibraryFilters();
        await RefreshAsync(ct);
        if (enriched.TotalGames > 0) SelectedPageIndex = 0;
        SteamConnectionStatus = IsSteamLibraryConnected
            ? LocalizationService.Format("{0} · biblioteca actualizada: {1} juegos", SteamConnectionStatus, enriched.TotalGames)
            : SteamConnectionStatus;
        var webSession = await _steamWebSessions.GetAsync(ct);
        var achievementAccess = webSession?.AchievementsAvailable == true
            ? "Los logros se pueden sincronizar con la sesión de Steam Community."
            : "Para sincronizar logros, conecta Steam Community o configura una clave API.";
        StatusMessage = LocalizationService.Format("Steam sincronizado: {0} juegos · {1} añadidos · {2} copias agrupadas · {3} actualizados · {4} fichas completadas. {5}", enriched.TotalGames, enriched.AddedGames, enriched.LinkedCopies, enriched.UpdatedGames, enriched.MetadataGamesUpdated, LocalizationService.Translate(achievementAccess));
        if (enriched.HasPendingMetadata) StatusMessage += " " + LocalizationService.Translate("Quedan fichas por completar en próximas sincronizaciones.");
        return enriched.TotalGames;
    }

    public async Task<int> SyncSteamInBackgroundAsync(CancellationToken ct = default, Action<string>? reportToCard = null, bool restoreRemoved = false)
    {
        try
        {
            var activeMethod = await _steamWebSessions.GetActiveMethodAsync(ct);
            LaunchLess.Desktop.Services.Authentication.SteamWebSessionCandidate? webSession = null;
            if (string.IsNullOrWhiteSpace(activeMethod))
            {
                webSession = await _steamWebSessions.GetAsync(ct);
                if (webSession is not null) activeMethod = "web";
            }
            if (activeMethod == "web")
            {
                webSession ??= await _steamWebSessions.GetAsync(ct);
                if (webSession is null)
                    throw new ProviderConnectionRequiredException("La sesión web de Steam necesita reconexión. Vuelve a conectar Steam.");
                var webReport = await SyncSteamWebLibraryAsync(webSession, ct, SteamSyncProgress(reportToCard));
                await SetSteamReconnectRequiredAsync(false, ct);
                if (restoreRemoved) await _store.RestoreRemovedImportsAsync("Steam", webSession.AccountId, ct);
                await RefreshAsync(ct, throwOnFailure: true);
                return webReport.TotalGames;
            }

            var apiKey = await _steamCredentials.GetApiKeyAsync(ct);
            var steamId = await _steamCredentials.GetSteamIdAsync(ct);
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(steamId))
                throw new ProviderConnectionRequiredException("Vuelve a conectar Steam para actualizar la biblioteca.");
            SteamIntegrationService.ValidateCredentials(apiKey, steamId);
            var report = await _steam.SyncLibraryAsync(apiKey, steamId, ct, SteamSyncProgress(reportToCard));
            await SetSteamReconnectRequiredAsync(false, ct);
            if (restoreRemoved) await _store.RestoreRemovedImportsAsync("Steam", steamId, ct);
            await RefreshAsync(ct, throwOnFailure: true);
            return report.TotalGames;
        }
        catch (ProviderConnectionRequiredException)
        {
            IsSteamLibraryConnected = false;
            IsSteamConnected = false;
            await SetSteamReconnectRequiredAsync(true, ct);
            SteamConnectionStatus = "La sesión de Steam necesita reconexión. La biblioteca guardada se conserva.";
            throw;
        }
    }

    public async Task<int> SyncSteamMetadataAsync(CancellationToken ct = default)
    {
        var report = await _steam.EnrichLibraryMetadataAsync(new SteamSyncReport(0, 0, 0, 0), ct, batchSize: 30);
        if (report.MetadataGamesUpdated > 0) await RefreshAsync(ct, preserveGallery: true, throwOnFailure: true);
        return report.MetadataGamesUpdated;
    }

    public async Task<int> SyncAchievementsInBackgroundAsync(string provider, bool full, CancellationToken ct = default)
    {
        if (!_achievementSync.Registry.IsAvailable(provider))
            throw new InvalidOperationException(LocalizationService.Format("{0} aún no tiene un conector de logros habilitado.", provider));
        if (provider is "RetroAchievements" or "GuildWars2")
        {
            if (provider == "RetroAchievements" && !IsRetroAchievementsConnected
                || provider == "GuildWars2" && !IsGuildWars2Connected)
                throw new InvalidOperationException($"Conecta {provider} para sincronizar su historial.");
            var mode = provider == "RetroAchievements" ? RetroAchievementsMode : AchievementMode.Default;
            var titleSummary = await _achievementSync.SyncAllTitlesAsync(provider, mode,
                ct: ct, forceRefresh: full);
            await RefreshAchievementTitleHistoryAsync(ct);
            await RefreshAsync(ct, preserveGallery: true, throwOnFailure: true);
            if (titleSummary.Failed > 0)
                throw new AchievementProviderException(titleSummary.FailureKind ?? AchievementSyncFailureKind.Unknown,
                    LocalizationService.Format("No se pudieron actualizar los logros de {0} juegos. Los datos guardados se conservan.", titleSummary.Failed));
            return titleSummary.Updated;
        }
        var candidates = await _store.GetAchievementSyncCandidatesAsync(ct);
        if (!full)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            candidates = candidates.Where(copy => copy.GameAddedAtUtc >= cutoff || copy.LastPlayedAtUtc >= cutoff).ToArray();
        }
        var matching = candidates.Where(copy => copy.Store == provider).ToArray();
        var summary = await _achievementSync.SyncAllAsync(matching, ct: ct, forceRefresh: full);
        await RefreshAsync(ct, preserveGallery: true, throwOnFailure: true);
        if (SelectedGameCopy is { } selected) await LoadSelectedAchievementsAsync();
        if (summary.Failed > 0)
            throw new AchievementProviderException(summary.FailureKind ?? AchievementSyncFailureKind.Unknown,
                LocalizationService.Format("No se pudieron actualizar los logros de {0} juegos. Los datos guardados se conservan.", summary.Failed));
        return summary.Updated;
    }

    public async Task ScanInstalledStoreGamesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            IsInstalledScanBusy = true;
            IsLoading = true;
            StatusMessage = LocalizationService.Translate("Searching for installed games from Epic, GOG, Battle.net, EA, Ubisoft Connect, and Rockstar…");
            InstalledScanStatus = StatusMessage;
            var epicScan=await Task.Run(()=>new Services.Epic.EpicInstalledGameScanner().Scan(),cancellationToken);
            var steamInstallations = await Task.Run(() => Services.SteamInstallationScanner.Scan().Values.ToArray(), cancellationToken);
            var gogGames = await Task.Run(InstalledStoreScanner.ScanGogGames, cancellationToken);
            var otherStoreInstallations = epicScan.Games.Select(game => game.WorkingDirectory)
                .Concat(gogGames.Select(game => game.WorkingDirectory)).Concat(steamInstallations).ToArray();
            var importedGames=epicScan.Games.Concat(gogGames)
                .Concat(await Task.Run(() => new Services.AccountLibraries.EaInstalledGameScanner().Scan(otherStoreInstallations), cancellationToken))
                .Concat(await Task.Run(() => new Services.AccountLibraries.UbisoftInstalledGameScanner().Scan(otherStoreInstallations), cancellationToken))
                .Concat(await Task.Run(() => new Services.AccountLibraries.BattleNetInstalledGameScanner().Scan(otherStoreInstallations), cancellationToken))
                .Concat(await Task.Run(() => new Services.AccountLibraries.InstalledLauncherScanner().Scan(otherStoreInstallations), cancellationToken))
                .GroupBy(g=>$"{g.Store}:{g.ExternalId}",StringComparer.OrdinalIgnoreCase).Select(g=>g.First()).ToArray();
            await _store.ReconcileEpicInstallationsAsync(epicScan,cancellationToken);
            if (importedGames.Length == 0)
            {
                await RefreshAsync(cancellationToken);
                StatusMessage = LocalizationService.Translate("No Epic, GOG, Battle.net, EA, Ubisoft Connect, or Rockstar installations were found on this computer.");
                InstalledScanStatus = StatusMessage;
                return;
            }

            var report = await _store.UpsertInstalledGamesAsync(importedGames, cancellationToken);
            await RefreshAsync(cancellationToken);
            StatusMessage = LocalizationService.Format("Tiendas: {0} instalaciones · {1} juegos añadidos · {2} copias agrupadas · {3} actualizadas.", report.TotalGames, report.AddedGames, report.LinkedCopies, report.UpdatedCopies);
            InstalledScanStatus = StatusMessage;
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudieron importar las instalaciones: {0}", LocalizationService.Translate(exception.Message));
            InstalledScanStatus = StatusMessage;
        }
        finally
        {
            IsInstalledScanBusy = false;
            IsLoading = false;
        }
    }

    public async Task DisconnectSteamAsync(CancellationToken cancellationToken = default)
    {
        await _store.DisconnectAchievementProviderAsync("Steam", cancellationToken);
        await _steamWebSessions.RemoveAllAsync(cancellationToken);
        await LoadSteamConnectionStateAsync(cancellationToken);
        await LoadSelectedAchievementsAsync();
        StatusMessage = "Steam desconectado. Los juegos, horas y logros importados siguen en la biblioteca local.";
    }

    public async Task<bool> ConnectRetroAchievementsAsync(string userName, string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            RetroAchievementsStatus = "Escribe el nombre de usuario que aparece en tu perfil de RetroAchievements.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            RetroAchievementsStatus = "Pega la Web API key de la sección Keys de tu panel de usuario.";
            return false;
        }

        RetroAchievementsStatus = "Validando la cuenta de RetroAchievements…";
        try
        {
            var account = await _retroAchievements.ConnectAsync(userName, apiKey, ct);
            IsRetroAchievementsConnected = true;
            RetroAchievementsUserName = account.DisplayName;
            RetroAchievementsStatus = $"Conectada como {account.DisplayName}.";
            await RefreshAchievementTitleHistoryAsync(ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            RetroAchievementsStatus = exception.Message;
            return false;
        }
    }

    private async Task DisconnectRetroAchievementsAsync()
    {
        await _retroAchievements.DisconnectAsync(CancellationToken.None);
        IsRetroAchievementsConnected = false;
        RetroAchievementsUserName = "";
        RetroAchievementsStatus = "RetroAchievements desconectado. El historial local se conserva.";
        await RefreshAchievementTitleHistoryAsync();
    }

    private async Task LoadRetroAchievementsConnectionStateAsync(CancellationToken ct, bool refreshHistory = true)
    {
        try
        {
            var account = await _retroAchievements.GetSavedAccountAsync(ct);
            IsRetroAchievementsConnected = account is not null;
            RetroAchievementsUserName = account?.DisplayName ?? "";
            RetroAchievementsStatus = account is null ? "Sin conexión" : $"Conectada como {account.DisplayName}.";
            if (refreshHistory) await RefreshAchievementTitleHistoryAsync(ct);
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
        {
            IsRetroAchievementsConnected = false;
            RetroAchievementsStatus = "La clave guardada no se pudo leer. Reconecta RetroAchievements.";
        }
    }

    private async Task RefreshAchievementTitleHistoryAsync(CancellationToken ct = default)
    {
        var previous = SelectedAchievementTitleHistoryItem;
        var retroTitles = await _achievementRead.GetTitleHistoryAsync("RetroAchievements", RetroAchievementsMode, ct);
        var guildWarsTitles = await _achievementRead.GetTitleHistoryAsync("GuildWars2", AchievementMode.Default, ct);
        var titles = retroTitles.Concat(guildWarsTitles).OrderByDescending(item => item.LastObservedAtUtc).ToArray();
        Replace(AchievementTitleHistory, titles);
        SelectedAchievementTitleHistoryItem = previous is null ? titles.FirstOrDefault()
            : titles.FirstOrDefault(item => item.Provider == previous.Provider && item.ExternalTitleId == previous.ExternalTitleId
                && item.PlatformVariant == previous.PlatformVariant && item.AccountId == previous.AccountId) ?? titles.FirstOrDefault();
    }

    private async Task BindAchievementTitleToSelectedGameAsync()
    {
        if (SelectedGame is not { } game || SelectedAchievementTitleHistoryItem is not { } title) return;
        try
        {
            await _store.BindAchievementTitleAsync(title.Provider, title.ExternalTitleId, title.PlatformVariant,
                game.Id, null, "UserConfirmed");
            StatusMessage = $"{title.Title} vinculado a {game.Title}.";
            await RefreshAchievementTitleHistoryAsync();
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudo vincular el título de logros: {0}", exception.Message);
        }
    }

    private async Task LoadSelectedAchievementTitleAsync(AchievementTitleHistoryItem? item)
    {
        var generation = Interlocked.Increment(ref _achievementTitleViewGeneration);
        if (item is null)
        {
            Replace(SelectedAchievementTitleAchievements, Array.Empty<GameAchievement>());
            SelectedAchievementTitleStatus = "Selecciona un título del historial para ver sus logros.";
            return;
        }
        try
        {
            var mode = item.Provider == "RetroAchievements" ? RetroAchievementsMode : AchievementMode.Default;
            var view = await _achievementRead.GetTitleViewAsync(item.Provider, item.ExternalTitleId, item.PlatformVariant, mode);
            if (generation != Volatile.Read(ref _achievementTitleViewGeneration)) return;
            Replace(SelectedAchievementTitleAchievements, view.Achievements);
            SelectedAchievementTitleStatus = view.Status;
        }
        catch (Exception exception)
        {
            if (generation != Volatile.Read(ref _achievementTitleViewGeneration)) return;
            Replace(SelectedAchievementTitleAchievements, Array.Empty<GameAchievement>());
            SelectedAchievementTitleStatus = exception.Message;
        }
    }

    public async Task ConnectGuildWars2Async(string apiKey, CancellationToken ct = default)
    {
        GuildWars2Status = "Validando la clave de Guild Wars 2…";
        try
        {
            var account = await _guildWars2.ConnectAsync(apiKey, ct);
            IsGuildWars2Connected = true;
            GuildWars2AccountName = account.DisplayName;
            GuildWars2Status = $"Conectada como {account.DisplayName}.";
            await RefreshAchievementTitleHistoryAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) { GuildWars2Status = exception.Message; }
    }

    private async Task DisconnectGuildWars2Async()
    {
        await _guildWars2.DisconnectAsync(CancellationToken.None);
        IsGuildWars2Connected = false;
        GuildWars2AccountName = "";
        GuildWars2Status = "Guild Wars 2 desconectado. El historial local se conserva.";
        await RefreshAchievementTitleHistoryAsync();
    }

    private async Task LoadGuildWars2ConnectionStateAsync(CancellationToken ct, bool refreshHistory = true)
    {
        try
        {
            var account = await _guildWars2.GetSavedAccountAsync(ct);
            IsGuildWars2Connected = account is not null;
            GuildWars2AccountName = account?.DisplayName ?? "";
            GuildWars2Status = account is null ? "Sin conexión" : $"Conectada como {account.DisplayName}.";
            if (refreshHistory) await RefreshAchievementTitleHistoryAsync(ct);
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
        {
            IsGuildWars2Connected = false;
            GuildWars2Status = "La clave guardada no se pudo leer. Reconecta Guild Wars 2.";
        }
    }

    private async Task LoadSteamConnectionStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            SteamNeedsReconnect = await _store.GetPreferenceAsync("steam.libraryAuth.needsReconnect", cancellationToken) == "true";
            SteamProfileId = await _steamCredentials.GetSteamIdAsync(cancellationToken) ?? string.Empty;
            var apiKeyUnavailable = false;
            string? apiKey;
            try { apiKey = await _steamCredentials.GetApiKeyAsync(cancellationToken); }
            catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
            { apiKey = null; apiKeyUnavailable = true; }
            var hasApiCredentials = !string.IsNullOrWhiteSpace(SteamProfileId) && !string.IsNullOrWhiteSpace(apiKey);
            SteamApiKeyConfigured = hasApiCredentials;
            var activeMethod = await _steamWebSessions.GetActiveMethodAsync(cancellationToken);
            var webSessionUnavailable = false;
            LaunchLess.Desktop.Services.Authentication.SteamWebSessionCandidate? webSession;
            try { webSession = await _steamWebSessions.GetAsync(cancellationToken); }
            catch (System.Security.Cryptography.CryptographicException) { webSession = null; webSessionUnavailable = true; }
            if (activeMethod == "api" && webSession?.AccountId == SteamProfileId)
            {
                // Older builds switched away from the family-capable session when saving a key.
                activeMethod = "web";
                await _store.SetPreferenceAsync("steam.libraryAuth.method", activeMethod, cancellationToken);
            }
            if (string.IsNullOrWhiteSpace(activeMethod))
            {
                activeMethod = webSession is not null ? "web" : hasApiCredentials ? "api" : null;
                if (activeMethod is not null) await _store.SetPreferenceAsync("steam.libraryAuth.method", activeMethod, cancellationToken);
            }
            IsSteamLibraryConnected = activeMethod switch
            {
                "web" => webSession is not null,
                "api" => hasApiCredentials,
                _ => false
            } && !SteamNeedsReconnect;
            if (string.IsNullOrWhiteSpace(SteamProfileId) && webSession is not null) SteamProfileId = webSession.AccountId;
            var matchingApiCredentials = hasApiCredentials && webSession is not null
                && string.Equals(SteamProfileId, webSession.AccountId, StringComparison.Ordinal);
            IsSteamConnected = activeMethod switch
            {
                "web" => webSession?.AchievementsAvailable == true || matchingApiCredentials,
                "api" => hasApiCredentials,
                _ => hasApiCredentials || webSession?.AchievementsAvailable == true
            } && !SteamNeedsReconnect;
            SteamConnectionStatus = activeMethod == "web" && webSession is not null
                ? LocalizationService.Format("Biblioteca conectada como {0} · {1}", DisplaySteamAccount(webSession.DisplayName, webSession.AccountId),
                    LocalizationService.Translate(webSession.AchievementsAvailable || matchingApiCredentials ? "logros disponibles" : "logros requieren clave API o reconexión"))
                : IsSteamConnected ? LocalizationService.Format("Clave API conectada · SteamID {0}", SteamProfileId)
                : activeMethod == "web" || webSessionUnavailable ? "La sesión web de Steam necesita reconexión. Los datos guardados se conservan."
                : apiKeyUnavailable ? "La clave API de Steam no se pudo descifrar. Vuelve a conectarla desde las opciones avanzadas."
                : "Sin conexión";
        }
        catch (Exception)
        {
            IsSteamConnected = false;
            IsSteamLibraryConnected = false;
            SteamApiKeyConfigured = false;
            SteamNeedsReconnect = true;
            SteamConnectionStatus = "La conexión de Steam necesita reconexión. Los juegos guardados se conservan.";
            StatusMessage = "No se pudo leer la conexión guardada de Steam. Vuelve a conectar la cuenta; los juegos locales se conservan.";
        }
    }

    private async Task SetSteamReconnectRequiredAsync(bool required, CancellationToken ct = default)
    {
        SteamNeedsReconnect = required;
        if (required) await _store.SetPreferenceAsync("steam.libraryAuth.needsReconnect", "true", ct);
        else await _store.DeletePreferencesAsync(["steam.libraryAuth.needsReconnect"], ct);
    }

    private static string DisplaySteamAccount(string displayName, string accountId) =>
        string.IsNullOrWhiteSpace(displayName) ? $"SteamID {accountId}" : displayName;

    private async Task SyncSelectedAchievementsAsync()
    {
        var copy = SelectedGameCopy;
        if (SelectedGame is null || copy is null || !CanSyncSelectedCopy)
        {
            StatusMessage = "Conecta la tienda de la copia seleccionada para sincronizar sus logros.";
            return;
        }

        _achievementSyncCancellation?.Cancel();
        _achievementSyncCancellation?.Dispose();
        var syncCancellation = new CancellationTokenSource();
        _achievementSyncCancellation = syncCancellation;
        try
        {
            StatusMessage = LocalizationService.Translate("Sincronizando bibliotecas y logros…") + " (0%)";
            var summary = await _achievementSync.SyncAsync(copy, syncCancellation.Token);
            if (SelectedGameCopy?.Id == copy.Id)
            {
                await LoadSelectedAchievementsAsync();
            }
            Profile = await Task.Run(() => _store.GetProfileAsync());
            StatusMessage = summary.Status switch
            {
                "Unsupported" => LocalizationService.Format("{0} no publica logros para este juego.", copy.Store),
                "NotExposed" or "PrivateOrUnavailable" => LocalizationService.Format("{0} no expone el progreso de esta cuenta para este juego.", copy.Store),
                "Private" => "Steam mantiene privados los detalles de juegos de esta cuenta. Revisa su configuración de privacidad antes de sincronizar los logros.",
                "AuthenticationRequired" => LocalizationService.Format("Vuelve a conectar {0} para consultar el progreso.", copy.Store),
                _ when summary.ProgressComplete => LocalizationService.Format("Logros de {0} actualizados: {1} desbloqueados de {2}.", copy.Store, summary.Unlocked, summary.Definitions),
                _ => LocalizationService.Format("{0} devolvió datos parciales. Se conservó el progreso completo anterior.", copy.Store)
            };
        }
        catch (OperationCanceledException) when (syncCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = LocalizationService.Format("No se pudieron sincronizar los logros: {0}", LocalizationService.Translate(exception.Message));
        }
        finally
        {
            if (ReferenceEquals(_achievementSyncCancellation, syncCancellation)) _achievementSyncCancellation = null;
            syncCancellation.Dispose();
        }
    }

    private async Task SyncAllAchievementsAsync()
    {
        _achievementQueueCancellation?.Cancel();
        _achievementQueueCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _achievementQueueCancellation = cancellation;
        IsAchievementQueueBusy = true;
        AchievementQueueStatus = "Preparando logros…";
        try
        {
            var candidates = (await _store.GetAchievementSyncCandidatesAsync(cancellation.Token)).ToArray();
            candidates = candidates.Where(copy => _achievementSync.Registry.IsAvailable(copy.Store)).ToArray();
            var includeRetroAchievements = IsRetroAchievementsConnected
                && _achievementSync.Registry.IsAvailable("RetroAchievements");
            var includeGuildWars2 = IsGuildWars2Connected
                && _achievementSync.Registry.IsAvailable("GuildWars2");
            if (candidates.Length == 0 && !includeRetroAchievements && !includeGuildWars2)
            {
                AchievementQueueStatus = "Conecta una fuente de logros o sincroniza una biblioteca compatible antes de importar logros.";
                return;
            }
            var progress = new Progress<AchievementSyncQueueProgress>(update =>
                AchievementQueueStatus = LocalizationService.Format("{0}/{1} · {2} · {3}", update.Finished, update.Total, update.Item, LocalizationService.Translate(update.Outcome)) + $" ({(update.Total == 0 ? 100 : update.Finished * 100 / update.Total)}%)");
            var result = candidates.Length == 0
                ? new AchievementBatchSummary(0, 0, 0, 0, 0, 0)
                : await _achievementSync.SyncAllAsync(candidates, progress, cancellation.Token, forceRefresh: true);
            if (includeRetroAchievements)
            {
                var retro = await _achievementSync.SyncAllTitlesAsync("RetroAchievements", RetroAchievementsMode,
                    progress, cancellation.Token, forceRefresh: true);
                result = new(result.Total + retro.Total, result.Updated + retro.Updated, result.Cached + retro.Cached,
                    result.Unsupported + retro.Unsupported, result.NotExposed + retro.NotExposed, result.Failed + retro.Failed);
                await RefreshAchievementTitleHistoryAsync(cancellation.Token);
            }
            if (includeGuildWars2)
            {
                var guildWars = await _achievementSync.SyncAllTitlesAsync("GuildWars2", AchievementMode.Default,
                    progress, cancellation.Token, forceRefresh: true);
                result = new(result.Total + guildWars.Total, result.Updated + guildWars.Updated, result.Cached + guildWars.Cached,
                    result.Unsupported + guildWars.Unsupported, result.NotExposed + guildWars.NotExposed, result.Failed + guildWars.Failed);
                await RefreshAchievementTitleHistoryAsync(cancellation.Token);
            }
            Profile = await Task.Run(() => _store.GetProfileAsync(cancellation.Token), cancellation.Token);
            AchievementQueueStatus = LocalizationService.Format("Terminada · {0} actualizados · {1} en caché · {2} sin logros · {3} progreso privado/no expuesto · {4} errores.", result.Updated, result.Cached, result.Unsupported, result.NotExposed, result.Failed);
            StatusMessage = AchievementQueueStatus;
            if (SelectedGameCopy is { } selected) await LoadSelectedAchievementsAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            AchievementQueueStatus = "Sincronización cancelada. Se conservan los juegos ya actualizados.";
        }
        catch (Exception exception)
        {
            AchievementQueueStatus = LocalizationService.Format("No se pudo completar la sincronización: {0}", LocalizationService.Translate(exception.Message));
        }
        finally
        {
            if (ReferenceEquals(_achievementQueueCancellation, cancellation)) _achievementQueueCancellation = null;
            cancellation.Dispose();
            IsAchievementQueueBusy = false;
        }
    }

    public void CancelAchievementQueue() => _achievementQueueCancellation?.Cancel();

    public Task ReloadSelectedAchievementCacheAsync() => LoadSelectedAchievementsAsync();

    private async Task LoadSelectedAchievementsAsync()
    {
        _achievementCancellation?.Cancel();
        _achievementCancellation?.Dispose();
        _achievementCancellation = new CancellationTokenSource();
        var cancellationToken = _achievementCancellation.Token;
        var gameCopy = SelectedGameCopy;
        var locale = LocalizationService.CurrentCode;
        AchievementCopyView? preparedView = null;
        if (gameCopy is not null) TryGetPreparedAchievementView(gameCopy, locale, out preparedView);
        if (preparedView is not null)
        {
            ApplySelectedAchievementView(gameCopy!, locale, preparedView);
            NotifyAchievementSummary();
            ApplyAchievementFilters();
        }
        else if (_displayedAchievementCopyId != gameCopy?.Id || _displayedAchievementLocale != locale)
        {
            Replace(SelectedAchievements, []);
            Replace(VisibleAchievements, []);
            OnPropertyChanged(nameof(DesktopAchievementPreview));
            _selectedAchievementCatalogComplete = false;
            _selectedAchievementProgressComplete = false;
            _selectedAchievementAwards = [];
            _selectedAchievementAccountLabel = "";
            OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
            NotifyAchievementSummary();
            if (gameCopy is not null) SelectedAchievementStatus = LocalizationService.Format("Cargando logros de {0}…", gameCopy.DisplayLabel);
        }
        try
        {
            if (gameCopy is null)
            {
                Replace(SelectedAchievements, []);
                _selectedAchievementAccountLabel = "";
                OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
                SelectedAchievementStatus = "Selecciona una copia para ver sus logros.";
            }
            else if (gameCopy.Store == "Amazon")
            {
                SelectedAchievementStatus = "Los logros de Amazon Games no están disponibles.";
            }
            else
            {
                var view = await Task.Run(() => _achievementRead.GetCopyViewAsync(gameCopy.Id, ct: cancellationToken), cancellationToken);
                if (cancellationToken.IsCancellationRequested || SelectedGameCopy?.Id != gameCopy.Id || locale != LocalizationService.CurrentCode) return;
                RememberAchievementView(gameCopy, locale, view);
                ApplySelectedAchievementView(gameCopy, locale, view);
                if (!DeferAchievementPreparation) _ = PrepareSelectedAchievementsAfterIdleAsync(gameCopy, cancellationToken);
            }
            NotifyAchievementSummary();
            ApplyAchievementFilters();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _selectedAchievementCatalogComplete = false;
            _selectedAchievementProgressComplete = false;
            _selectedAchievementAwards = [];
            NotifyAchievementSummary();
            SelectedAchievementStatus = "No se pudieron cargar los logros guardados.";
            StatusMessage = LocalizationService.Format("No se pudieron cargar los logros: {0}", LocalizationService.Translate(exception.Message));
        }
    }

    private void NotifyAchievementSummary()
    {
        OnPropertyChanged(nameof(SelectedAchievementsUnlocked));
        OnPropertyChanged(nameof(SelectedAchievementCountLabel));
        OnPropertyChanged(nameof(SelectedAchievementProgress));
        OnPropertyChanged(nameof(SelectedAchievementCatalogComplete));
        OnPropertyChanged(nameof(HasVerifiedAchievementProgress));
        OnPropertyChanged(nameof(SelectedAchievementProgressLabel));
        OnPropertyChanged(nameof(SelectedPlatinumLabel));
        OnPropertyChanged(nameof(SelectedAchievementAwards));
        OnPropertyChanged(nameof(SelectedOfficialAwardLabel));
        OnPropertyChanged(nameof(DesktopAchievementPreview));
        OnPropertyChanged(nameof(HasSelectedAchievements));
        OnPropertyChanged(nameof(DesktopAchievementSeeAllLabel));
    }

    private void ApplyAchievementFilters()
    {
        IEnumerable<GameAchievement> filtered = SelectedAchievements;
        filtered = SelectedAchievementFilter switch
        {
            "unlocked" => filtered.Where(item => item.IsUnlocked),
            "pending" => filtered.Where(item => item.IsVerified && item.State == AchievementState.Locked),
            "secret" => filtered.Where(item => item.IsSecret),
            _ => filtered
        };
        var query = SelectedAchievementSearchText.Trim();
        if (query.Length > 0)
            filtered = filtered.Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || item.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        filtered = SelectedAchievementSort switch
        {
            "recent" => filtered.OrderByDescending(item => item.UnlockedAtUtc).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            "name" => filtered.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => filtered.OrderByDescending(item => item.IsUnlocked).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        Replace(VisibleAchievements, filtered);
        OnPropertyChanged(nameof(DesktopAchievementPreview));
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
                    GameLaunchStarting?.Invoke(this, EventArgs.Empty);
                    await LaunchManagedCopyAsync(game, copy);
                    StatusMessage = LocalizationService.Format("Se ha solicitado el inicio de {0}. La sesión se registrará al detectar el juego.", game.Title);
                    return;
                case "launch.local":
                case "launch.client":
                case "open.client":
                    GameLaunchStarting?.Invoke(this, EventArgs.Empty);
                    await _launcher.LaunchAsync(game, copy);
                    StatusMessage = copy.Store switch
                    {
                        "Steam" => LocalizationService.Format("Se ha enviado {0} a Steam. Sus horas se actualizarán al sincronizar la biblioteca.", game.Title),
                        "Epic" => LocalizationService.Format("Se ha enviado {0} a Epic Games. Sus horas se actualizan al sincronizar Epic.", game.Title),
                        "Rockstar" => LocalizationService.Format("Se ha enviado {0} al launcher de Rockstar Games.", game.Title),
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

        var preserveHomeSelection = IsLibraryHome && SelectedGame?.Id == game.Id;
        ApplyCommittedGameUpdate(game with { IsFavorite = isFavorite }, updateSelectedGame: !preserveHomeSelection);
        try
        {
            if (!await RefreshAsync())
                StatusMessage = LocalizationService.Translate("The favorite was saved, but the library view could not refresh. Refresh the library to see the latest data.");
        }
        catch (Exception)
        {
            StatusMessage = LocalizationService.Translate("The favorite was saved, but the library view could not refresh. Refresh the library to see the latest data.");
        }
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

        ApplyCommittedGameUpdate(selected with { IsHidden = isHidden });
        try
        {
            if (!await RefreshAsync())
                StatusMessage = LocalizationService.Translate("The hidden status was saved, but the library view could not refresh. Refresh the library to see the latest data.");
            IsLibraryHome = true;
        }
        catch (Exception)
        {
            StatusMessage = LocalizationService.Translate("The hidden status was saved, but the library view could not refresh. Refresh the library to see the latest data.");
        }
    }

    private void ApplyCommittedGameUpdate(Game updated, bool updateSelectedGame = true)
    {
        var index = Games.ToList().FindIndex(game => game.Id == updated.Id);
        if (index >= 0) Games[index] = updated;
        if (updateSelectedGame && SelectedGame?.Id == updated.Id) SelectedGame = updated;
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
        DisposeDiscovery();
        MediaJobs.CancelAllNetworkWork();
        _ = MediaJobs.DisposeAsync().AsTask();
        _offerSearchCancellation?.Cancel();
        _offerSearchCancellation?.Dispose();
        _offerSearchCancellation = null;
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
            (GogSourceFilter, "Origen: GOG"), (EaSourceFilter, "Origen: EA"), (UbisoftSourceFilter, "Origen: Ubisoft Connect"), (RockstarSourceFilter, "Origen: Rockstar"), (AmazonSourceFilter, "Origen: Amazon Games"), (BattleNetSourceFilter, "Origen: Battle.net")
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
