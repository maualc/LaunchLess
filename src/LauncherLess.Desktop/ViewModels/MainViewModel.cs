using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Achievements;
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
    private Game? _selectedGame;
    private GameCopy? _selectedCopy;
    private ProfileData _profile = new(0, 0, 0, 0, [], [], []);
    private string _steamProfileId = string.Empty;
    private bool _isSteamConnected;
    private int _selectedPageIndex;
    private bool _isLoading;
    private bool _isLibraryHome = true;
    private string _selectedSort = "Orden alfabético";
    private string _selectedAchievementStatus = "Selecciona una copia para ver sus logros.";
    private string _selectedAchievementAccountLabel = "";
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
        string databasePath)
    {
        _store = store;
        _launcher = launcher;
        _steam = steam;
        _steamCredentials = steamCredentials;
        SidebarGames = CollectionViewSource.GetDefaultView(Games);
        SidebarGames.SortDescriptions.Add(new SortDescription(nameof(Game.IsFavorite), ListSortDirection.Descending));
        SidebarGames.SortDescriptions.Add(new SortDescription(nameof(Game.Title), ListSortDirection.Ascending));
        SidebarGames.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Game.SidebarGroup)));
        _achievementIcons = new AchievementIconCache(Path.Combine(Path.GetDirectoryName(databasePath)!, "Media", "Achievements"));
        DatabaseLocation = databasePath;
        InitializeEpic();
        _achievementSync = new AchievementSyncService(_store,
        [
            new SteamAchievementProvider(_steam, _steamCredentials, () => SteamProfileId),
            new EpicAchievementProvider(EpicApi, _epicSessions)
        ], _achievementIcons);
        NavigateCommand = new RelayCommand<int>(page => SelectedPageIndex = Math.Clamp(page, 0, 3));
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
            () => SelectedGame?.Copies.Any(copy => copy.Store is "Equipo" or "Emulador") == true);
        LaunchGameCommand = new AsyncRelayCommand(LaunchSelectedAsync, () => SelectedGame is not null);
        ToggleFavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync, () => SelectedGame is not null);
        ToggleHiddenCommand = new AsyncRelayCommand(ToggleHiddenAsync, () => SelectedGame is not null);
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync());
        SyncAchievementsCommand = new AsyncRelayCommand(SyncSelectedAchievementsAsync, () => CanSyncSelectedCopy);
        SyncAllAchievementsCommand = new AsyncRelayCommand(SyncAllAchievementsAsync, () => CanSyncAllAchievements && !IsAchievementQueueBusy);
        LoadMoreGamesCommand = new RelayCommand(() => { _galleryLimit += 32; UpdateGallery(); });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? AddGameRequested;
    public event EventHandler? EditGameRequested;
    public event Action<string>? ThemeChanged;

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
    public IReadOnlyList<string> AchievementFilters { get; } = ["Todos", "Conseguidos", "Pendientes", "Secretos"];
    public IReadOnlyList<string> AchievementSortOptions { get; } = ["Por estado", "Fecha reciente", "Nombre"];
    public string DatabaseLocation { get; }
    public string ApplicationVersion => "v" + (System.Reflection.Assembly.GetExecutingAssembly()
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "0.7.0-dev.6");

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

            _selectedCopy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedCopyStatus));
            OnPropertyChanged(nameof(SelectedLaunchLabel));
            OnPropertyChanged(nameof(IsEpicInstallAction));
            OnPropertyChanged(nameof(IsLauncherOpenAction));
            OnPropertyChanged(nameof(SelectedHeroArtwork));
            OnPropertyChanged(nameof(SelectedCopyPlaytimeStatus));
            OnPropertyChanged(nameof(CanSyncSelectedCopy));
            OnPropertyChanged(nameof(SelectedAchievementProviderLabel));
            (SyncAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            if (!IsLibraryHome) _ = LoadSelectedAchievementsAsync();
        }
    }

    public string SelectedCopyStatus => SelectedGameCopy?.StatusLabel ?? "Sin una copia disponible";
    public bool HasSteamCopy => SelectedGame?.HasSteamCopy == true;
    public bool CanSyncSelectedCopy => SelectedGameCopy?.Store is "Steam" or "Epic";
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
            (SyncAllAchievementsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        }
    }

    public int SelectedAchievementsUnlocked => SelectedAchievements.Count(achievement => achievement.IsVerified && achievement.IsUnlocked);
    public string SelectedAchievementCountLabel => SelectedAchievements.Count == 0
        ? SelectedAchievementStatus
        : SelectedAchievements.All(item => !item.IsVerified)
            ? $"{SelectedAchievements.Count} logros antiguos · sin verificar"
            : HasVerifiedAchievementProgress
                ? $"{SelectedAchievementsUnlocked} de {SelectedAchievements.Count} desbloqueados"
                : $"{SelectedAchievements.Count} logros en el catálogo · progreso desconocido";
    public double SelectedAchievementProgress => SelectedAchievements.Count == 0
        ? 0
        : (double)SelectedAchievementsUnlocked / SelectedAchievements.Count;
    public bool HasVerifiedAchievementProgress => SelectedAchievements.Count > 0
        && SelectedAchievements.All(item => item.IsVerified && item.State != AchievementState.Unknown);
    public string SelectedAchievementProgressLabel => HasVerifiedAchievementProgress
        ? $"{SelectedAchievementProgress:P0} completado" : "";
    public string SelectedPlatinumLabel => SelectedAchievements.Count > 0 && SelectedAchievements.All(item => item.IsVerified && item.State != AchievementState.Unknown)
        && SelectedAchievementProgress >= 1
        ? "Juego al 100 %"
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
            ScheduleSearch();
        }
    }
    public RelayCommand AddGameCommand { get; }
    public RelayCommand EditGameCommand { get; }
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
    public bool CanSyncAllAchievements => IsSteamConnected || IsEpicConnected;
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
            var savedTheme = await _store.GetPreferenceAsync("appearance", cancellationToken);
            if (savedTheme is "Oscuro" or "Claro" or "Sistema")
            {
                _themePreference = savedTheme;
                OnPropertyChanged(nameof(ThemePreference));
                ThemeChanged?.Invoke(savedTheme);
            }

            await LoadSteamConnectionStateAsync(cancellationToken);
            await LoadEpicConnectionAsync(cancellationToken);
            await LoadAccountLibrariesAsync(cancellationToken);
            if (!await RefreshAsync(cancellationToken))
            {
                return;
            }

            StatusMessage = Profile.GamesTotal == 0
                ? "Añade un juego para empezar a construir tu biblioteca."
                : $"{Profile.GamesTotal} juegos guardados en este equipo.";
            if(_epicJustAdopted && IsEpicConnected)
            {
                _epicJustAdopted=false;
                await SyncEpicAsync();
            }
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

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        IsLoading = true;
        try
        {
            var snapshot = await Task.Run(async () =>
            {
                var visible = await _store.GetGamesAsync("", "all", "Todas las colecciones", cancellationToken);
                var hidden = await _store.GetGamesAsync("", "hidden", "Todas las colecciones", cancellationToken);
                var collections = await _store.GetCollectionsAsync(cancellationToken);
                var profile = await _store.GetProfileAsync(cancellationToken);
                var memberships = await _store.GetCollectionMembershipsAsync(cancellationToken);
                return (Games: visible.Concat(hidden).ToArray(), Collections: collections, Profile: profile, Memberships: memberships);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || generation != _refreshGeneration) return false;
            _libraryGames = snapshot.Games;
            _collectionMemberships = snapshot.Memberships;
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
            Replace(ActivityWeeks, Profile.ActivityWeeks);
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
            if (!_disposed && generation == _refreshGeneration) StatusMessage = $"No se pudo actualizar la biblioteca: {exception.Message}";
            return false;
        }
        finally { if (!_disposed && generation == _refreshGeneration) IsLoading = false; }
    }

    private void ApplyLibraryFilters()
    {
        if (_disposed) return;
        var selectedId = SelectedGame?.Id;
        var query = SearchText.Trim();
        IEnumerable<Game> games = _libraryGames.Where(game => SelectedFilter == "Ocultos" ? game.IsHidden : !game.IsHidden);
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
            SelectedGame = filtered.FirstOrDefault(game => game.Id == selectedId) ?? filtered.FirstOrDefault();
            _galleryLimit = 32;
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

    public async Task SyncSteamLibraryAsync(string apiKey, string steamId, CancellationToken cancellationToken = default)
    {
        try
        {
            SteamIntegrationService.ValidateCredentials(apiKey, steamId);
            IsLoading = true;
            StatusMessage = "Sincronizando biblioteca de Steam…";
            var report = await _steam.SyncLibraryAsync(apiKey, steamId, cancellationToken);
            await _steamCredentials.SaveAsync(apiKey, steamId, cancellationToken);
            SteamProfileId = steamId;
            IsSteamConnected = true;
            if (report.TotalGames > 0)
            {
                ResetLibraryFilters();
            }

            if (!await RefreshAsync(cancellationToken))
            {
                return;
            }

            if (report.TotalGames > 0)
            {
                SelectedPageIndex = 0;
                StatusMessage = $"Steam sincronizado: {report.TotalGames} juegos · {report.AddedGames} añadidos · {report.LinkedCopies} copias agrupadas · {report.UpdatedGames} actualizados.";
            }
            else
            {
                StatusMessage = "Steam se conectó, pero no devolvió juegos. Comprueba que el perfil tenga los detalles del juego visibles.";
            }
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
        await _steamCredentials.RemoveAsync(cancellationToken);
        IsSteamConnected = false;
        SteamProfileId = string.Empty;
        await LoadSelectedAchievementsAsync();
        StatusMessage = "Steam desconectado. Los juegos, horas y logros importados siguen en la biblioteca local.";
    }

    private async Task LoadSteamConnectionStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            SteamProfileId = await _steamCredentials.GetSteamIdAsync(cancellationToken) ?? string.Empty;
            IsSteamConnected = !string.IsNullOrWhiteSpace(SteamProfileId)
                && !string.IsNullOrWhiteSpace(await _steamCredentials.GetApiKeyAsync(cancellationToken));
        }
        catch (Exception)
        {
            IsSteamConnected = false;
            StatusMessage = "La clave de Steam guardada no se pudo descifrar. Conecta Steam de nuevo desde Conexiones.";
        }
    }

    private async Task SyncSelectedAchievementsAsync()
    {
        var copy = SelectedGameCopy;
        if (SelectedGame is null || copy is null || !CanSyncSelectedCopy)
        {
            StatusMessage = "Selecciona una copia de Steam o Epic para sincronizar sus logros.";
            return;
        }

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
            Profile = await _store.GetProfileAsync();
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
            var candidates = await _store.GetAchievementSyncCandidatesAsync(cancellation.Token);
            candidates = candidates.Where(copy => copy.Store switch
            {
                "Steam" => IsSteamConnected,
                "Epic" => IsEpicConnected,
                _ => false
            }).ToArray();
            if (candidates.Count == 0)
            {
                AchievementQueueStatus = "Conecta Steam o Epic y sincroniza su biblioteca antes de importar logros.";
                return;
            }
            var progress = new Progress<AchievementSyncQueueProgress>(update =>
                AchievementQueueStatus = $"{update.Finished}/{update.Total} · {update.Item} · {update.Outcome}");
            var result = await _achievementSync.SyncAllAsync(candidates, progress, cancellation.Token);
            Profile = await _store.GetProfileAsync(cancellation.Token);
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
        _selectedAchievementAccountLabel = "";
        OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
        OnPropertyChanged(nameof(SelectedAchievementCountLabel));
        OnPropertyChanged(nameof(SelectedAchievementProgress));
        OnPropertyChanged(nameof(HasVerifiedAchievementProgress));
        OnPropertyChanged(nameof(SelectedAchievementProgressLabel));
        OnPropertyChanged(nameof(SelectedPlatinumLabel));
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
                _selectedAchievementAccountLabel = view.AccountName;
                OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
                SelectedAchievementStatus = view.Status;
            }
            OnPropertyChanged(nameof(SelectedAchievementsUnlocked));
            OnPropertyChanged(nameof(SelectedAchievementCountLabel));
            OnPropertyChanged(nameof(SelectedAchievementProgress));
            OnPropertyChanged(nameof(HasVerifiedAchievementProgress));
            OnPropertyChanged(nameof(SelectedAchievementProgressLabel));
            OnPropertyChanged(nameof(SelectedPlatinumLabel));
            ApplyAchievementFilters();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            SelectedAchievementStatus = "No se pudieron cargar los logros guardados.";
            StatusMessage = $"No se pudieron cargar los logros: {exception.Message}";
        }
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
                "Steam" => $"Se ha enviado {title} a Steam. Sus horas se actualizarán al sincronizar la biblioteca.",
                "Epic" => SelectedGameCopy.IsInstalled ? $"Se ha enviado {title} a Epic Games. Sus horas se actualizan al sincronizar Epic." : "Se ha abierto la biblioteca de Epic. Instala el juego en el cliente y después actualiza las instalaciones en LauncherLess.",
                "GOG" when !File.Exists(SelectedGameCopy.LaunchTarget) => "Se ha abierto la ficha de GOG Galaxy. Instala el juego en el cliente y busca las instalaciones en LauncherLess.",
                "Rockstar" => $"Se ha enviado {title} al launcher de Rockstar Games.",
                _ => $"Se ha iniciado {title}. Registraré la sesión mientras siga abierto."
            };
            if (store is not ("Steam" or "Epic"))
            {
                _ = RefreshAfterSessionAsync();
            }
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

    private async Task RefreshAfterSessionAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(31));
        await RefreshAsync();
    }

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
