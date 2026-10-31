using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Achievements;
using LauncherLess.Desktop.Services.Offers;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel : INotifyPropertyChanged
{
    private readonly LibraryStore _store;
    private readonly GameLaunchService _launcher;
    private readonly SteamIntegrationService _steam;
    private readonly SteamCredentialStore _steamCredentials;
    private readonly SteamWebSessionStore _steamWebSessions;
    private readonly AchievementSyncService _achievementSync;
    private readonly AchievementIconCache _achievementIcons;
    private IReadOnlyList<Game> _libraryGames = Array.Empty<Game>();
    private IReadOnlyDictionary<string, HashSet<long>> _collectionMemberships = new Dictionary<string, HashSet<long>>();
    private int _refreshGeneration;
    private bool _applyingLibrary;
    private bool _disposed;
    private int _galleryLimit = 32;
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _achievementCancellation;
    private CancellationTokenSource? _achievementSyncCancellation;
    private CancellationTokenSource? _achievementQueueCancellation;
    private string _searchText = string.Empty;
    private string _selectedFilter = "Todos";
    private string _selectedCollection = "Todas las colecciones";
    private string _statusMessage = "Tu biblioteca se guarda en este equipo.";
    private string _themePreference = "Oscuro";
    private string _accentPreference = "Steam";
    private string _customAccentHex = "#66C0F4";
    private string _coverSizePreference = "Mediano";
    private string _densityPreference = "Cómoda";
    private bool _showRecent = true;
    private bool _showShelf = true;
    private bool _showStats = true;
    private Game? _selectedGame;
    private GameCopy? _selectedCopy;
    private ProfileData _profile = new(0, 0, 0, 0, [], [], []);
    private string _steamProfileId = string.Empty;
    private bool _isSteamConnected;
    private bool _isSteamLibraryConnected;
    private string _steamConnectionStatus = "Sin conexión";
    private int _selectedPageIndex;
    private bool _isLoading;
    private bool _isLibraryHome = true;
    private string _selectedSort = "Orden alfabético";
    private string _selectedAchievementStatus = "Selecciona una copia para ver sus logros.";
    private string _selectedAchievementAccountLabel = "";
    private bool _selectedAchievementCatalogComplete;
    private bool _selectedAchievementProgressComplete;
    private IReadOnlyList<AchievementAward> _selectedAchievementAwards = [];
    private string _selectedAchievementFilter = "Todos";
    private string _selectedAchievementSearchText = "";
    private string _selectedAchievementSort = "Por estado";
    private string _achievementQueueStatus = "";
    private bool _isAchievementQueueBusy;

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
        _launcher.SessionChanged += LauncherSessionChanged;
        _launcher.TrackingFailed += LauncherTrackingFailed;
        _steam = steam;
        _steamCredentials = steamCredentials;
        _steamWebSessions = new SteamWebSessionStore(store);
        _offersService = offersCatalogService;
        if (_offersService is not null) _offersService.FeedUpdated += ForwardOffersFeedUpdate;
        SidebarGames = CollectionViewSource.GetDefaultView(Games);
        SidebarGames.SortDescriptions.Add(new SortDescription(nameof(Game.IsFavorite), ListSortDirection.Descending));
        SidebarGames.SortDescriptions.Add(new SortDescription(nameof(Game.Title), ListSortDirection.Ascending));
        SidebarGames.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Game.SidebarGroup)));
        _achievementIcons = new AchievementIconCache(Path.Combine(Path.GetDirectoryName(databasePath)!, "Media", "Achievements"));
        DatabaseLocation = databasePath;
        InitializeEpic();
        _achievementSync = new AchievementSyncService(_store,
        [
            new SteamAchievementProvider(_steam, _steamCredentials, _steamWebSessions,
                new SteamCommunityAchievementClient(), () => SteamProfileId),
            new EpicAchievementProvider(EpicApi, _epicSessions)
        ], _achievementIcons);
        NavigateCommand = new RelayCommand<int>(page => { SelectedPageIndex = Math.Clamp(page, 0, 5); if (page == 0) IsLibraryHome = true; });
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
        LaunchGameCommand = new AsyncRelayCommand(LaunchSelectedAsync, () => SelectedGame is not null);
        ToggleFavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync, () => SelectedGame is not null);
        ToggleHiddenCommand = new AsyncRelayCommand(ToggleHiddenAsync, () => SelectedGame is not null);
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => !IsLoading);
        SyncAchievementsCommand = new AsyncRelayCommand(SyncSelectedAchievementsAsync, () => CanSyncSelectedCopy);
        SyncAllAchievementsCommand = new AsyncRelayCommand(SyncAllAchievementsAsync, () => CanSyncAllAchievements && !IsAchievementQueueBusy);
        LoadMoreGamesCommand = new RelayCommand(() => { _galleryLimit += 32; UpdateGallery(); });
        ManageGroupsCommand = new RelayCommand(() => ManageGroupsRequested?.Invoke(this, EventArgs.Empty), () => SelectedGame is not null);
        InitializeOffers();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? AddGameRequested;
    public event EventHandler? EditGameRequested;
    public event EventHandler? ManageGroupsRequested;
    public event Action<string>? ThemeChanged;
    public event Action<string>? AccentChanged;
    public event Action<string>? CoverSizeChanged;
    public event Action<string>? DensityChanged;
    public event Action<OfferFeedSnapshot>? OffersFeedUpdated;

    private void ForwardOffersFeedUpdate(OfferFeedSnapshot feed) => OffersFeedUpdated?.Invoke(feed);

    public ObservableCollection<Game> Games { get; } = new ResettableObservableCollection<Game>();
    public ObservableCollection<Game> GalleryGames { get; } = new ResettableObservableCollection<Game>();
    public ICollectionView SidebarGames { get; }
    public const string SteamSourceFilter = "Origen: Steam";
    public const string EpicSourceFilter = "Origen: Epic Games";
    public const string GogSourceFilter = "Origen: GOG";
    public const string RockstarSourceFilter = "Origen: Rockstar";
    public RelayCommand LoadMoreGamesCommand { get; }
    public bool HasMoreGalleryGames => GalleryGames.Count < Games.Count;
    public ObservableCollection<Game> RecentlyPlayed { get; } = [];
    public ObservableCollection<Game> LibraryRecentlyPlayed { get; } = [];
    public ObservableCollection<Game> MostPlayed { get; } = [];
    public ObservableCollection<ActivityBar> ActivityWeeks { get; } = [];
    public ObservableCollection<GameAchievement> SelectedAchievements { get; } = [];
    public ObservableCollection<GameAchievement> VisibleAchievements { get; } = [];
    public ObservableCollection<string> CollectionFilters { get; } = new ResettableObservableCollection<string> { "Todas las colecciones" };
    public IReadOnlyList<string> Filters { get; } = ["Todos", "Favoritos", "Ocultos"];
    public IReadOnlyList<string> SortOptions { get; } = ["Orden alfabético", "Jugados recientemente", "Tiempo jugado"];
    public IReadOnlyList<string> ThemeOptions { get; } = ["Oscuro", "Claro", "Sistema"];
    public IReadOnlyList<string> AccentOptions { get; } = ["Steam", "Verde", "Violeta", "Ámbar", "Personalizado"];
    public IReadOnlyList<string> CoverSizeOptions { get; } = ["Pequeño", "Mediano", "Grande"];
    public IReadOnlyList<string> DensityOptions { get; } = ["Compacta", "Cómoda"];
    public IReadOnlyList<string> SyncIntervalOptions { get; } = ["1", "4", "12", "24"];
    public IReadOnlyList<string> AchievementFilters { get; } = ["Todos", "Conseguidos", "Pendientes", "Secretos"];
    public IReadOnlyList<string> AchievementSortOptions { get; } = ["Por estado", "Fecha reciente", "Nombre"];
    public string DatabaseLocation { get; }
    public string ApplicationVersion => "v" + (System.Reflection.Assembly.GetExecutingAssembly()
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "0.10.3");

    public ProfileData Profile
    {
        get => _profile;
        private set
        {
            _profile = value;
            OnPropertyChanged();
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

            var preserveCopyId = _selectedGame?.Id == value?.Id ? _selectedCopy?.Id : null;
            if (_selectedGame?.Id != value?.Id) SelectedGameTabIndex = 0;
            _selectedGame = value;
            if (value is not null && !IsLoading && !_applyingLibrary)
            {
                IsLibraryHome = false;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(HasSteamCopy));
            (EditGameCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (LaunchGameCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (ToggleFavoriteCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (ToggleHiddenCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(FavoriteLabel));
            OnPropertyChanged(nameof(HiddenLabel));
            (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            SelectedGameCopy = value?.Copies.FirstOrDefault(copy => copy.Id == preserveCopyId) ?? value?.Copies.FirstOrDefault();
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
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedCopyStatus));
            OnPropertyChanged(nameof(SelectedLaunchLabel));
            OnPropertyChanged(nameof(IsEpicInstallAction));
            OnPropertyChanged(nameof(IsSteamInstallAction));
            OnPropertyChanged(nameof(IsLauncherOpenAction));
            OnPropertyChanged(nameof(SelectedHeroArtwork));
            OnPropertyChanged(nameof(SelectedCopyPlaytimeStatus));
            OnPropertyChanged(nameof(CanSyncSelectedCopy));
            OnPropertyChanged(nameof(SelectedAchievementProviderLabel));
            (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            if (!IsLibraryHome && previousCopyId != value?.Id) _ = LoadSelectedAchievementsAsync();
        }
    }

    public string SelectedCopyStatus => SelectedGameCopy?.StatusLabel ?? "Sin una copia disponible";
    public bool HasSteamCopy => SelectedGame?.HasSteamCopy == true;
    public bool CanSyncSelectedCopy => SelectedGameCopy?.Store switch
    {
        "Steam" => IsSteamConnected && ProviderSessionCanSynchronize("Steam"),
        "Epic" => IsEpicConnected && ProviderSessionCanSynchronize("Epic"),
        _ => false
    };
    public string SelectedAchievementProviderLabel => SelectedGameCopy?.Store switch
    {
        "Steam" => "Sincronizar Steam",
        "Epic" => "Sincronizar Epic",
        _ => "Sincronizar logros"
    };
    public string SelectedAchievementStatus
    {
        get => _selectedAchievementStatus;
        private set
        {
            if (_selectedAchievementStatus == value) return;
            _selectedAchievementStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(SelectedAchievementCountLabel));
        }
    }
    public string SelectedAchievementAccountLabel => string.IsNullOrWhiteSpace(_selectedAchievementAccountLabel)
        ? "" : $"Perfil: {_selectedAchievementAccountLabel}";
    public string SelectedAchievementFilter
    {
        get => _selectedAchievementFilter;
        set { if (_selectedAchievementFilter == value) return; _selectedAchievementFilter = value; OnPropertyChanged(); ApplyAchievementFilters(); }
    }
    public string SelectedAchievementSearchText
    {
        get => _selectedAchievementSearchText;
        set { if (_selectedAchievementSearchText == value) return; _selectedAchievementSearchText = value; OnPropertyChanged(); ApplyAchievementFilters(); }
    }
    public string SelectedAchievementSort
    {
        get => _selectedAchievementSort;
        set { if (_selectedAchievementSort == value) return; _selectedAchievementSort = value; OnPropertyChanged(); ApplyAchievementFilters(); }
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

    public string SteamConnectionStatus
    {
        get => _steamConnectionStatus;
        private set { if (_steamConnectionStatus == value) return; _steamConnectionStatus = value; OnPropertyChanged(); }
    }

    public int SelectedAchievementsUnlocked => SelectedAchievements.Count(achievement => achievement.IsVerified && achievement.IsUnlocked);
    public string SelectedAchievementCountLabel => SelectedAchievements.Count == 0
        ? SelectedAchievementStatus
        : SelectedAchievements.All(item => !item.IsVerified)
            ? $"{SelectedAchievements.Count} logros antiguos · sin verificar"
            : HasVerifiedAchievementProgress
                ? $"{SelectedAchievementsUnlocked} de {SelectedAchievements.Count} desbloqueados"
                : SelectedAchievements.Count(item => item.IsVerified && item.State != AchievementState.Unknown) == 0
                    ? $"{SelectedAchievements.Count} logros en el catálogo · progreso desconocido"
                    : $"{SelectedAchievementsUnlocked} de {SelectedAchievements.Count} desbloqueados · progreso incompleto";
    public double SelectedAchievementProgress => HasVerifiedAchievementProgress
        ? (double)SelectedAchievementsUnlocked / SelectedAchievements.Count
        : 0;
    public bool SelectedAchievementCatalogComplete => _selectedAchievementCatalogComplete;
    public IReadOnlyList<AchievementAward> SelectedAchievementAwards => _selectedAchievementAwards;
    public string SelectedOfficialAwardLabel => string.Join(" · ", _selectedAchievementAwards
        .GroupBy(award => award.AwardType, StringComparer.OrdinalIgnoreCase)
        .Select(group => $"Premio oficial de Epic · {TranslateOfficialAward(group.Key)} × {group.Count()}"));

    private static string TranslateOfficialAward(string awardType) => awardType.ToUpperInvariant() switch
    {
        "PLATINUM" => "Platino",
        "GOLD" => "Oro",
        "SILVER" => "Plata",
        "BRONZE" => "Bronce",
        _ => awardType
    };
    public bool HasVerifiedAchievementProgress => _selectedAchievementCatalogComplete && _selectedAchievementProgressComplete
        && SelectedAchievements.Count > 0
        && SelectedAchievements.All(item => item.IsVerified && item.State != AchievementState.Unknown);
    public string SelectedAchievementProgressLabel => HasVerifiedAchievementProgress
        ? $"{SelectedAchievementProgress:P0} completado" : SelectedAchievements.Count > 0 ? "Progreso incompleto" : "";
    public string SelectedPlatinumLabel => HasVerifiedAchievementProgress
        && SelectedAchievementProgress >= 1
        ? "Completado al 100 %"
        : string.Empty;

    public string FavoriteLabel => SelectedGame?.IsFavorite == true ? "Quitar de favoritos" : "Añadir a favoritos";
    public string HiddenLabel => SelectedGame?.IsHidden == true ? "Mostrar en biblioteca" : "Ocultar juego";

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
            if (string.IsNullOrWhiteSpace(value) || _selectedFilter == value)
            {
                return;
            }

            _selectedFilter = value;
            IsLibraryHome = true;
            OnPropertyChanged();
            ScheduleSearch();
        }
    }

    public string SelectedCollection
    {
        get => _selectedCollection;
        set
        {
            if (_applyingLibrary || string.IsNullOrWhiteSpace(value) || _selectedCollection == value)
            {
                return;
            }

            _selectedCollection = value;
            IsLibraryHome = true;
            OnPropertyChanged();
            ScheduleSearch();
        }
    }

    public string ThemePreference
    {
        get => _themePreference;
        set
        {
            if (_themePreference == value)
            {
                return;
            }

            _themePreference = value;
            OnPropertyChanged();
            ThemeChanged?.Invoke(value);
            _ = SaveThemeAsync(value);
        }
    }

    public string AccentPreference { get => _accentPreference; set { if (_accentPreference == value) return; _accentPreference = value; OnPropertyChanged(); AccentChanged?.Invoke(value); _ = SaveSettingAsync("appearance.accent", value); } }
    public string CustomAccentHex { get => _customAccentHex; set { if (_customAccentHex == value) return; _customAccentHex = value; OnPropertyChanged(); if (AccentPreference == "Personalizado") AccentChanged?.Invoke(value); _ = SaveSettingAsync("appearance.customAccent", value); } }
    public string CoverSizePreference { get => _coverSizePreference; set { if (_coverSizePreference == value) return; _coverSizePreference = value; OnPropertyChanged(); CoverSizeChanged?.Invoke(value); _ = SaveSettingAsync("library.coverSize", value); } }
    public string DensityPreference { get => _densityPreference; set { if (_densityPreference == value) return; _densityPreference = value; OnPropertyChanged(); DensityChanged?.Invoke(value); _ = SaveSettingAsync("library.density", value); } }
    public bool ShowRecent { get => _showRecent; set { if (_showRecent == value) return; _showRecent = value; OnPropertyChanged(); _ = SaveSettingAsync("library.showRecent", value ? "true" : "false"); } }
    public bool ShowShelf { get => _showShelf; set { if (_showShelf == value) return; _showShelf = value; OnPropertyChanged(); _ = SaveSettingAsync("library.showShelf", value ? "true" : "false"); } }
    public bool ShowStats { get => _showStats; set { if (_showStats == value) return; _showStats = value; OnPropertyChanged(); _ = SaveSettingAsync("library.showStats", value ? "true" : "false"); } }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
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
            if (_selectedSort == value) return;
            _selectedSort = value;
            OnPropertyChanged();
            _ = SaveSettingAsync("library.defaultSort", value);
            ScheduleSearch();
        }
    }
    public RelayCommand AddGameCommand { get; }
    public RelayCommand EditGameCommand { get; }
    public RelayCommand ManageGroupsCommand { get; }
    public AsyncRelayCommand LaunchGameCommand { get; }
    public AsyncRelayCommand ToggleFavoriteCommand { get; }
    public AsyncRelayCommand ToggleHiddenCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SyncAchievementsCommand { get; }
    public AsyncRelayCommand SyncAllAchievementsCommand { get; }
    public bool IsAchievementQueueBusy
    {
        get => _isAchievementQueueBusy;
        private set { if (_isAchievementQueueBusy == value) return; _isAchievementQueueBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsAchievementQueueIdle)); (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged(); }
    }
    public bool IsAchievementQueueIdle => !IsAchievementQueueBusy;
    public bool CanSyncAllAchievements => IsSteamConnected && ProviderSessionCanSynchronize("Steam") || IsEpicConnected && ProviderSessionCanSynchronize("Epic");
    public string AchievementQueueStatus
    {
        get => _achievementQueueStatus;
        private set { if (_achievementQueueStatus == value) return; _achievementQueueStatus = value; OnPropertyChanged(); }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        IsLoading = true;
        try
        {
            await Task.Run(() => _store.InitializeAsync(cancellationToken), cancellationToken);
            await LoadOffersAsync(cancellationToken);
            var savedTheme = await _store.GetPreferenceAsync("appearance", cancellationToken);
            if (savedTheme is "Oscuro" or "Claro" or "Sistema")
            {
                _themePreference = savedTheme;
                OnPropertyChanged(nameof(ThemePreference));
                ThemeChanged?.Invoke(savedTheme);
            }

            var accent = await _store.GetPreferenceAsync("appearance.accent", cancellationToken);
            if (accent is "Steam" or "Verde" or "Violeta" or "Ámbar" or "Personalizado") _accentPreference = accent;
            _customAccentHex = await _store.GetPreferenceAsync("appearance.customAccent", cancellationToken) ?? _customAccentHex;
            _coverSizePreference = await _store.GetPreferenceAsync("library.coverSize", cancellationToken) ?? _coverSizePreference;
            _densityPreference = await _store.GetPreferenceAsync("library.density", cancellationToken) ?? _densityPreference;
            _selectedSort = await _store.GetPreferenceAsync("library.defaultSort", cancellationToken) ?? _selectedSort;
            _showRecent = !string.Equals(await _store.GetPreferenceAsync("library.showRecent", cancellationToken), "false", StringComparison.OrdinalIgnoreCase);
            _showShelf = !string.Equals(await _store.GetPreferenceAsync("library.showShelf", cancellationToken), "false", StringComparison.OrdinalIgnoreCase);
            _showStats = !string.Equals(await _store.GetPreferenceAsync("library.showStats", cancellationToken), "false", StringComparison.OrdinalIgnoreCase);
            OnPropertyChanged(nameof(AccentPreference)); OnPropertyChanged(nameof(CustomAccentHex)); OnPropertyChanged(nameof(CoverSizePreference));
            OnPropertyChanged(nameof(DensityPreference)); OnPropertyChanged(nameof(SelectedSort)); OnPropertyChanged(nameof(ShowRecent));
            OnPropertyChanged(nameof(ShowShelf)); OnPropertyChanged(nameof(ShowStats));
            AccentChanged?.Invoke(AccentPreference);
            CoverSizeChanged?.Invoke(CoverSizePreference); DensityChanged?.Invoke(DensityPreference);

            await LoadSteamConnectionStateAsync(cancellationToken);
            LoadActivityPeriod(await _store.GetPreferenceAsync("profile.activityPeriod", cancellationToken));
            await LoadEpicConnectionAsync(cancellationToken);
            await LoadAccountLibrariesAsync(cancellationToken);
            if (!await RefreshAsync(cancellationToken))
            {
                return;
            }

            StatusMessage = Profile.GamesTotal == 0
                ? "Añade un juego para empezar a construir tu biblioteca."
                : $"{Profile.GamesTotal} juegos guardados en este equipo.";
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo abrir la biblioteca: {exception.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default, bool preserveGallery = false)
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        IsLoading = true;
        try
        {
            var snapshot = await Task.Run(async () =>
            {
                var games = await _store.GetGamesAsync("", "includingHidden", "Todas las colecciones", cancellationToken);
                var collections = await _store.GetCollectionsAsync(cancellationToken);
                var profile = await _store.GetProfileAsync(cancellationToken);
                var memberships = await _store.GetCollectionMembershipsAsync(cancellationToken);
                var groups = await _store.GetSidebarCollectionsAsync(cancellationToken);
                var collapsed = await _store.GetPreferenceAsync("library.collapsedGroups", cancellationToken);
                return (Games: games.ToArray(), Collections: collections, Profile: profile, Memberships: memberships, Groups: groups, Collapsed: collapsed);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || generation != _refreshGeneration) return false;
            _libraryGames = snapshot.Games;
            if (_controllerPreset is not null)
                _controllerPresetGames = await new ControllerLibraryService(_store).LoadAsync(await _store.GetPreferenceAsync("controller.partial") != "false", _controllerPreset);
            _collectionMemberships = snapshot.Memberships;
            _sidebarCollections = snapshot.Groups;
            LoadCollapsedGroups(snapshot.Collapsed);
            Profile = snapshot.Profile;
            _applyingLibrary = true;
            try
            {
                var collections = new[] { "Todas las colecciones", SteamSourceFilter, EpicSourceFilter, GogSourceFilter, RockstarSourceFilter }.Concat(snapshot.Collections).Distinct().ToArray();
                if (!collections.Contains(SelectedCollection)) _selectedCollection = "Todas las colecciones";
                Replace(CollectionFilters, collections);
                OnPropertyChanged(nameof(SelectedCollection));
            }
            finally { _applyingLibrary = false; }
            Replace(RecentlyPlayed, Profile.RecentlyPlayed);
            Replace(MostPlayed, Profile.MostPlayed);
            await RefreshActivityAsync(cancellationToken);
            Replace(LibraryRecentlyPlayed, _libraryGames.Where(game => !game.IsHidden && game.LastPlayedAtUtc is not null)
                .OrderByDescending(game => game.LastPlayedAtUtc).Take(6));
            ApplyLibraryFilters(resetGallery: !preserveGallery);
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateDescription));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            if (!_disposed && generation == _refreshGeneration) StatusMessage = $"No se pudo actualizar la biblioteca: {exception.Message}";
            return false;
        }
        finally { if (!_disposed && generation == _refreshGeneration) IsLoading = false; }
    }

    private void ApplyLibraryFilters(bool resetGallery = true)
    {
        if (_disposed) return;
        var selectedId = SelectedGame?.Id;
        var query = SearchText.Trim();
        IEnumerable<Game> games = (_controllerPresetGames ?? _libraryGames).Where(game => _controllerPreset?.Hidden == true || SelectedFilter == "Ocultos" ? game.IsHidden : !game.IsHidden);
        if (SelectedFilter == "Favoritos") games = games.Where(game => game.IsFavorite);
        if (SelectedCollection == SteamSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Steam"));
        else if (SelectedCollection == EpicSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Epic"));
        else if (SelectedCollection == GogSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "GOG"));
        else if (SelectedCollection == RockstarSourceFilter)
            games = games.Where(game => game.Copies.Any(copy => copy.Store == "Rockstar"));
        else if (SelectedCollection != "Todas las colecciones")
            games = games.Where(game => _collectionMemberships.TryGetValue(SelectedCollection, out var ids) && ids.Contains(game.Id));
        if (query.Length > 0)
            games = games.Where(game => game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Platform.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Tags.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || game.Collections.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        games = SelectedSort switch
        {
            "Jugados recientemente" => games.OrderByDescending(game => game.LastPlayedAtUtc).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
            "Tiempo jugado" => games.OrderByDescending(game => game.PlaytimeSeconds).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
        };
        var filtered = games.ToArray();
        _applyingLibrary = true;
        try
        {
            Replace(Games, filtered);
            RebuildSidebarGroups(filtered);
            SelectedGame = filtered.FirstOrDefault(game => game.Id == selectedId) ?? filtered.FirstOrDefault();
            if (resetGallery) _galleryLimit = 32;
            UpdateGallery();
        }
        finally { _applyingLibrary = false; }
        if (filtered.Length == 0) IsLibraryHome = true;
        OnPropertyChanged(nameof(HasGames));
        OnPropertyChanged(nameof(HasSelection));
        StatusMessage = filtered.Length == 0 ? "No hay juegos que coincidan. Prueba otros filtros." : $"{filtered.Length} juegos · los cambios se guardan en este equipo.";
    }

    private void UpdateGallery()
    {
        Replace(GalleryGames, Games.Take(_galleryLimit));
        OnPropertyChanged(nameof(HasMoreGalleryGames));
    }

    public bool HasGames => Games.Count > 0;
    public bool HasSelection => SelectedGame is not null;
    public string EmptyStateTitle => Profile.GamesTotal == 0 ? "Aquí empieza tu biblioteca" : "No hay juegos que coincidan";
    public string EmptyStateDescription => Profile.GamesTotal == 0
        ? "Añade un ejecutable para empezar. Tus juegos y tus horas se quedarán guardados en este equipo."
        : "Prueba otros filtros o añade un juego a tu biblioteca.";

    public Func<string, bool> ProviderSessionCanSynchronize { get; set; } = _ => true;
    private void EnsureProviderSession(string provider)
    {
        if (!ProviderSessionCanSynchronize(provider)) throw new InvalidOperationException($"Valida la sesión web de {provider} en Tiendas antes de sincronizar.");
    }

    public void SetStatusMessage(string message) => StatusMessage = message;

    public async Task SaveGameAsync(GameDraft draft, long? id = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await _store.SaveGameAsync(draft, id, cancellationToken);
            SearchText = string.Empty;
            SelectedFilter = "Todos";
            SelectedCollection = "Todas las colecciones";
            await RefreshAsync(cancellationToken);
            SelectedGame = Games.FirstOrDefault(game => string.Equals(game.Title, draft.Title.Trim(), StringComparison.OrdinalIgnoreCase)) ?? SelectedGame;
            StatusMessage = id is null ? $"{draft.Title.Trim()} se añadió a tu biblioteca." : $"{draft.Title.Trim()} se ha actualizado.";
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
            throw;
        }
    }

    public async Task RefreshAfterGroupChangeAsync(CancellationToken ct = default)
    {
        var selectedId = SelectedGame?.Id;
        await RefreshAsync(ct);
        if (selectedId is { } id) SelectedGame = Games.FirstOrDefault(game => game.Id == id) ?? Games.FirstOrDefault();
        IsLibraryHome = SelectedGame is null;
    }

    public async Task<int> SyncSteamLibraryAsync(string apiKey, string steamId, CancellationToken cancellationToken = default)
    {
        EnsureProviderSession("Steam");
        try
        {
            SteamIntegrationService.ValidateCredentials(apiKey, steamId);
            IsLoading = true;
            StatusMessage = "Sincronizando biblioteca de Steam…";
            var report = await _steam.SyncLibraryAsync(apiKey, steamId, cancellationToken);
            await _steamCredentials.SaveAsync(apiKey, steamId, cancellationToken);
            await LoadSteamConnectionStateAsync(cancellationToken);
            if (report.TotalGames > 0)
            {
                ResetLibraryFilters();
            }

            if (!await RefreshAsync(cancellationToken))
            {
                return report.TotalGames;
            }

            if (report.TotalGames > 0)
            {
                SelectedPageIndex = 0;
                StatusMessage = $"Steam sincronizado: {report.TotalGames} juegos · {report.AddedGames} añadidos · {report.LinkedCopies} copias agrupadas · {report.UpdatedGames} actualizados · {report.MetadataGamesUpdated} fichas completadas.";
            }
            else
            {
                StatusMessage = "Steam se conectó, pero no devolvió juegos. Comprueba que el perfil tenga los detalles del juego visibles.";
            }
            return report.TotalGames;
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo sincronizar Steam: {exception.Message}";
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
        await LoadSteamConnectionStateAsync(ct);
        StatusMessage = $"Sesión web de Steam verificada. Conectado como {DisplaySteamAccount(validation.Candidate.DisplayName, validation.Candidate.AccountId)}. Guardando biblioteca…";
        var report = await _steam.SaveLibrarySnapshotAsync(validation.Games, validation.Candidate.AccountId, ct);
        return report;
    }

    public async Task<int> CompleteSteamWebImportAsync(SteamSyncReport report, CancellationToken ct = default)
    {
        var enriched = await _steam.EnrichLibraryMetadataAsync(report, ct);
        ResetLibraryFilters();
        await RefreshAsync(ct);
        if (enriched.TotalGames > 0) SelectedPageIndex = 0;
        SteamConnectionStatus = IsSteamLibraryConnected
            ? SteamConnectionStatus + $" · biblioteca actualizada: {enriched.TotalGames} juegos"
            : SteamConnectionStatus;
        var webSession = await _steamWebSessions.GetAsync(ct);
        var achievementAccess = webSession?.AchievementsAvailable == true
            ? "Los logros se pueden sincronizar con la sesión de Steam Community."
            : "Para sincronizar logros, conecta Steam Community o configura una clave API.";
        StatusMessage = $"Steam sincronizado: {enriched.TotalGames} juegos · {enriched.AddedGames} añadidos · {enriched.LinkedCopies} copias agrupadas · {enriched.UpdatedGames} actualizados · {enriched.MetadataGamesUpdated} fichas completadas. {achievementAccess}";
        return enriched.TotalGames;
    }

    public async Task<int> SyncSteamInBackgroundAsync(CancellationToken ct = default)
    {
        EnsureProviderSession("Steam");
        try
        {
            var activeMethod = await _steamWebSessions.GetActiveMethodAsync(ct);
            LauncherLess.Desktop.Services.Authentication.SteamWebSessionCandidate? webSession = null;
            if (string.IsNullOrWhiteSpace(activeMethod))
            {
                webSession = await _steamWebSessions.GetAsync(ct);
                if (webSession is not null) activeMethod = "web";
            }
            if (activeMethod == "web")
            {
                webSession ??= await _steamWebSessions.GetAsync(ct);
                if (webSession is null)
                    throw new InvalidOperationException("La sesión web de Steam necesita reconexión. Vuelve a conectar Steam.");
                var webReport = await _steam.SyncLibraryWithAccessTokenAsync(webSession.AuthorizationToken, webSession.AccountId, ct);
                await RefreshAsync(ct);
                return webReport.TotalGames;
            }

            var apiKey = await _steamCredentials.GetApiKeyAsync(ct);
            var steamId = await _steamCredentials.GetSteamIdAsync(ct);
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(steamId))
                throw new InvalidOperationException("Vuelve a conectar Steam para actualizar la biblioteca.");
            SteamIntegrationService.ValidateCredentials(apiKey, steamId);
            var report = await _steam.SyncLibraryAsync(apiKey, steamId, ct);
            await RefreshAsync(ct);
            return report.TotalGames;
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("vuelve a conectar", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("necesita reconexión", StringComparison.OrdinalIgnoreCase))
        {
            IsSteamLibraryConnected = false;
            SteamConnectionStatus = "La sesión de Steam necesita reconexión. La biblioteca guardada se conserva.";
            throw;
        }
    }

    public async Task<int> SyncAchievementsInBackgroundAsync(string provider, bool full, CancellationToken ct = default)
    {
        EnsureProviderSession(provider);
        if (provider == "Steam" && !IsSteamConnected || provider == "Epic" && !IsEpicConnected)
            throw new InvalidOperationException($"Vuelve a conectar {provider} para sincronizar los logros.");
        var candidates = await _store.GetAchievementSyncCandidatesAsync(ct);
        if (!full)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            candidates = candidates.Where(copy => copy.GameAddedAtUtc >= cutoff || copy.LastPlayedAtUtc >= cutoff).ToArray();
        }
        var matching = candidates.Where(copy => copy.Store == provider).ToArray();
        var updated = 0;
        foreach (var copy in matching)
        {
            ct.ThrowIfCancellationRequested();
            var result = await _achievementSync.SyncAsync(copy, ct, forceRefresh: full);
            if (result.Status != "Cached" && result.ProgressComplete) updated++;
        }
        await RefreshAsync(ct, preserveGallery: true);
        if (SelectedGameCopy is { } selected) await LoadSelectedAchievementsAsync();
        return updated;
    }

    public async Task ScanInstalledStoreGamesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            IsLoading = true;
            StatusMessage = "Buscando juegos instalados de Epic, GOG y Rockstar…";
            var epicScan=await Task.Run(()=>new Services.Epic.EpicInstalledGameScanner().Scan(),cancellationToken);
            var importedGames=epicScan.Games.Concat(await Task.Run(InstalledStoreScanner.ScanGogGames,cancellationToken))
                .Concat(await Task.Run(() => new Services.AccountLibraries.InstalledLauncherScanner().Scan(), cancellationToken))
                .GroupBy(g=>$"{g.Store}:{g.ExternalId}",StringComparer.OrdinalIgnoreCase).Select(g=>g.First()).ToArray();
            await _store.ReconcileEpicInstallationsAsync(epicScan,cancellationToken);
            if (importedGames.Length == 0)
            {
                await RefreshAsync(cancellationToken);
                StatusMessage = "No se encontraron instalaciones de Epic, GOG o Rockstar en este equipo.";
                return;
            }

            var report = await _store.UpsertInstalledGamesAsync(importedGames, cancellationToken);
            await RefreshAsync(cancellationToken);
            StatusMessage = $"Tiendas: {report.TotalGames} instalaciones · {report.AddedGames} juegos añadidos · {report.LinkedCopies} copias agrupadas · {report.UpdatedCopies} actualizadas.";
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudieron importar las instalaciones: {exception.Message}";
        }
        finally
        {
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

    private async Task LoadSteamConnectionStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            SteamProfileId = await _steamCredentials.GetSteamIdAsync(cancellationToken) ?? string.Empty;
            var apiKeyUnavailable = false;
            string? apiKey;
            try { apiKey = await _steamCredentials.GetApiKeyAsync(cancellationToken); }
            catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
            { apiKey = null; apiKeyUnavailable = true; }
            var hasApiCredentials = !string.IsNullOrWhiteSpace(SteamProfileId) && !string.IsNullOrWhiteSpace(apiKey);
            var activeMethod = await _steamWebSessions.GetActiveMethodAsync(cancellationToken);
            var webSessionUnavailable = false;
            LauncherLess.Desktop.Services.Authentication.SteamWebSessionCandidate? webSession;
            try { webSession = await _steamWebSessions.GetAsync(cancellationToken); }
            catch (System.Security.Cryptography.CryptographicException) { webSession = null; webSessionUnavailable = true; }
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
            };
            var matchingApiCredentials = hasApiCredentials && webSession is not null
                && string.Equals(SteamProfileId, webSession.AccountId, StringComparison.Ordinal);
            IsSteamConnected = activeMethod switch
            {
                "web" => webSession?.AchievementsAvailable == true || matchingApiCredentials,
                "api" => hasApiCredentials,
                _ => hasApiCredentials || webSession?.AchievementsAvailable == true
            };
            SteamConnectionStatus = activeMethod == "web" && webSession is not null
                ? $"Biblioteca conectada como {DisplaySteamAccount(webSession.DisplayName, webSession.AccountId)} · {(webSession.AchievementsAvailable || matchingApiCredentials ? "logros disponibles" : "logros requieren clave API o reconexión")}"
                : IsSteamConnected ? $"Clave API conectada · SteamID {SteamProfileId}"
                : activeMethod == "web" || webSessionUnavailable ? "La sesión web de Steam necesita reconexión. Los datos guardados se conservan."
                : apiKeyUnavailable ? "La clave API de Steam no se pudo descifrar. Vuelve a conectarla desde las opciones avanzadas."
                : "Sin conexión";
        }
        catch (Exception)
        {
            IsSteamConnected = false;
            IsSteamLibraryConnected = false;
            SteamConnectionStatus = "La conexión de Steam necesita reconexión. Los juegos guardados se conservan.";
            StatusMessage = "No se pudo leer la conexión guardada de Steam. Vuelve a conectar la cuenta; los juegos locales se conservan.";
        }
    }

    private static string DisplaySteamAccount(string displayName, string accountId) =>
        string.IsNullOrWhiteSpace(displayName) ? $"SteamID {accountId}" : displayName;

    private async Task SyncSelectedAchievementsAsync()
    {
        var copy = SelectedGameCopy;
        if (SelectedGame is null || copy is null || !CanSyncSelectedCopy)
        {
            StatusMessage = "Selecciona una copia de Steam o Epic para sincronizar sus logros.";
            return;
        }

        if (!ProviderSessionCanSynchronize(copy.Store)) { StatusMessage = "Valida la sesión web en Tiendas antes de sincronizar logros."; return; }
        _achievementSyncCancellation?.Cancel();
        _achievementSyncCancellation?.Dispose();
        var syncCancellation = new CancellationTokenSource();
        _achievementSyncCancellation = syncCancellation;
        try
        {
            var summary = await _achievementSync.SyncAsync(copy, syncCancellation.Token);
            if (SelectedGameCopy?.Id == copy.Id)
            {
                await LoadSelectedAchievementsAsync();
            }
            Profile = await Task.Run(() => _store.GetProfileAsync());
            StatusMessage = summary.Status switch
            {
                "Unsupported" => $"{copy.Store} no publica logros para este juego.",
                "NotExposed" or "PrivateOrUnavailable" => $"{copy.Store} no expone el progreso de esta cuenta para este juego.",
                "Private" => "Steam mantiene privados los detalles de juegos de esta cuenta. Revisa su configuración de privacidad antes de sincronizar los logros.",
                "AuthenticationRequired" => $"Vuelve a conectar {copy.Store} para consultar el progreso.",
                _ when summary.ProgressComplete => $"Logros de {copy.Store} actualizados: {summary.Unlocked} desbloqueados de {summary.Definitions}.",
                _ => $"{copy.Store} devolvió datos parciales. Se conservó el progreso completo anterior."
            };
        }
        catch (OperationCanceledException) when (syncCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudieron sincronizar los logros: {exception.Message}";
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
            var candidates = (await _store.GetAchievementSyncCandidatesAsync(cancellation.Token)).Where(copy => ProviderSessionCanSynchronize(copy.Store)).ToArray();
            candidates = candidates.Where(copy => copy.Store switch
            {
                "Steam" => IsSteamConnected,
                "Epic" => IsEpicConnected,
                _ => false
            }).ToArray();
            if (candidates.Length == 0)
            {
                AchievementQueueStatus = "Conecta Steam o Epic y sincroniza su biblioteca antes de importar logros.";
                return;
            }
            var progress = new Progress<AchievementSyncQueueProgress>(update =>
                AchievementQueueStatus = $"{update.Finished}/{update.Total} · {update.Item} · {update.Outcome}");
            var result = await _achievementSync.SyncAllAsync(candidates, progress, cancellation.Token);
            Profile = await Task.Run(() => _store.GetProfileAsync(cancellation.Token), cancellation.Token);
            AchievementQueueStatus = $"Terminada · {result.Updated} actualizados · {result.Cached} en caché · {result.Unsupported} sin logros · {result.NotExposed} progreso privado/no expuesto · {result.Failed} errores.";
            StatusMessage = AchievementQueueStatus;
            if (SelectedGameCopy is { } selected) await LoadSelectedAchievementsAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            AchievementQueueStatus = "Sincronización cancelada. Se conservan los juegos ya actualizados.";
        }
        catch (Exception exception)
        {
            AchievementQueueStatus = $"No se pudo completar la sincronización: {exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(_achievementQueueCancellation, cancellation)) _achievementQueueCancellation = null;
            cancellation.Dispose();
            IsAchievementQueueBusy = false;
        }
    }

    public void CancelAchievementQueue() => _achievementQueueCancellation?.Cancel();

    private async Task LoadSelectedAchievementsAsync()
    {
        _achievementCancellation?.Cancel();
        _achievementCancellation?.Dispose();
        _achievementCancellation = new CancellationTokenSource();
        var cancellationToken = _achievementCancellation.Token;
        var gameCopy = SelectedGameCopy;
        Replace(SelectedAchievements, []);
        Replace(VisibleAchievements, []);
        _selectedAchievementCatalogComplete = false;
        _selectedAchievementProgressComplete = false;
        _selectedAchievementAwards = [];
        _selectedAchievementAccountLabel = "";
        OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
        NotifyAchievementSummary();
        if (gameCopy is not null) SelectedAchievementStatus = $"Cargando logros de {gameCopy.Store}…";
        try
        {
            if (gameCopy is null)
            {
                Replace(SelectedAchievements, []);
                _selectedAchievementAccountLabel = "";
                OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
                SelectedAchievementStatus = "Selecciona una copia para ver sus logros.";
            }
            else
            {
                var view = await Task.Run(() => _store.GetAchievementViewAsync(gameCopy.Id, cancellationToken), cancellationToken);
                if (cancellationToken.IsCancellationRequested || SelectedGameCopy?.Id != gameCopy.Id) return;
                Replace(SelectedAchievements, view.Achievements.Select(item => item with
                {
                    IconUrl = _achievementIcons.GetCachedPath(item.IconUrl)
                }));
                _selectedAchievementCatalogComplete = view.CatalogComplete;
                _selectedAchievementProgressComplete = view.ProgressComplete;
                _selectedAchievementAwards = view.Awards ?? [];
                _selectedAchievementAccountLabel = view.AccountName;
                OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
                OnPropertyChanged(nameof(SelectedAchievementCatalogComplete));
                OnPropertyChanged(nameof(SelectedAchievementAwards));
                OnPropertyChanged(nameof(SelectedOfficialAwardLabel));
                SelectedAchievementStatus = view.Status;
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
            StatusMessage = $"No se pudieron cargar los logros: {exception.Message}";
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
    }

    private void ApplyAchievementFilters()
    {
        IEnumerable<GameAchievement> filtered = SelectedAchievements;
        filtered = SelectedAchievementFilter switch
        {
            "Conseguidos" => filtered.Where(item => item.IsUnlocked),
            "Pendientes" => filtered.Where(item => item.IsVerified && item.State == AchievementState.Locked),
            "Secretos" => filtered.Where(item => item.IsSecret),
            _ => filtered
        };
        var query = SelectedAchievementSearchText.Trim();
        if (query.Length > 0)
            filtered = filtered.Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || item.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        filtered = SelectedAchievementSort switch
        {
            "Fecha reciente" => filtered.OrderByDescending(item => item.UnlockedAtUtc).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            "Nombre" => filtered.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => filtered.OrderByDescending(item => item.IsUnlocked).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        Replace(VisibleAchievements, filtered);
    }

    private async Task LaunchSelectedAsync()
    {
        if (SelectedGame is null)
        {
            return;
        }

        try
        {
            if (SelectedGameCopy is null)
            {
                StatusMessage = "No hay una copia disponible para iniciar este juego.";
                return;
            }

            var title = SelectedGame.Title;
            var store = SelectedGameCopy.Store;
            await _launcher.LaunchAsync(SelectedGame, SelectedGameCopy);
            StatusMessage = store switch
            {
                "Steam" when !SelectedGameCopy.IsInstalled => $"Se ha abierto la instalación de {title} en Steam.",
                "Steam" => $"Se ha enviado {title} a Steam. Sus horas se actualizarán al sincronizar la biblioteca.",
                "Epic" => SelectedGameCopy.IsInstalled ? $"Se ha enviado {title} a Epic Games. Sus horas se actualizan al sincronizar Epic." : "Se ha abierto la biblioteca de Epic. Instala el juego en el cliente y después actualiza las instalaciones en LauncherLess.",
                "GOG" when !File.Exists(SelectedGameCopy.LaunchTarget) => "Se ha abierto la ficha de GOG Galaxy. Instala el juego en el cliente y busca las instalaciones en LauncherLess.",
                "Rockstar" => $"Se ha enviado {title} al launcher de Rockstar Games.",
                _ => $"Se ha iniciado {title}. Registraré la sesión mientras siga abierto."
            };
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo iniciar el juego: {exception.Message}";
        }
    }

    private async Task ToggleFavoriteAsync()
    {
        if (SelectedGame is null)
        {
            return;
        }

        await _store.SetFavoriteAsync(SelectedGame.Id, !SelectedGame.IsFavorite);
        await RefreshAsync();
    }

    private async Task ToggleHiddenAsync()
    {
        if (SelectedGame is null)
        {
            return;
        }

        await _store.SetHiddenAsync(SelectedGame.Id, !SelectedGame.IsHidden);
        await RefreshAsync();
        IsLibraryHome = true;
    }

    private void LauncherSessionChanged()
    {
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

    private async Task SaveThemeAsync(string value)
    {
        try
        {
            await _store.SetPreferenceAsync("appearance", value);
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo guardar la apariencia: {exception.Message}";
        }
    }

    private async Task SaveSettingAsync(string key, string value)
    {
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
        _selectedFilter = "Todos";
        _selectedCollection = "Todas las colecciones";
        OnPropertyChanged(nameof(SearchText));
        OnPropertyChanged(nameof(SelectedFilter));
        OnPropertyChanged(nameof(SelectedCollection));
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
        DisposeMetadataSelection();
        _launcher.SessionChanged -= LauncherSessionChanged;
        _launcher.TrackingFailed -= LauncherTrackingFailed;
        _ = _launcher.StopTrackingAsync();
        Interlocked.Increment(ref _refreshGeneration);
        _epicCancellation?.Cancel();
        _epicSync.Dispose();
        EpicApi.Dispose();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _achievementCancellation?.Cancel();
        _achievementCancellation?.Dispose();
        _achievementSyncCancellation?.Cancel();
        _achievementSyncCancellation?.Dispose();
        _achievementQueueCancellation?.Cancel();
        _achievementQueueCancellation?.Dispose();
        _achievementIcons.Dispose();
        if (_offersService is not null)
        {
            _offersService.FeedUpdated -= ForwardOffersFeedUpdate;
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

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
