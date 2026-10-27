using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel : INotifyPropertyChanged
{
    private readonly LibraryStore _store;
    private readonly GameLaunchService _launcher;
    private readonly SteamIntegrationService _steam;
    private readonly SteamCredentialStore _steamCredentials;
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _achievementCancellation;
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
        DatabaseLocation = databasePath;
        InitializeEpic();
        NavigateCommand = new RelayCommand<int>(page => SelectedPageIndex = Math.Clamp(page, 0, 3));
        ShowLibraryHomeCommand = new RelayCommand(() => { SelectedPageIndex = 0; IsLibraryHome = true; });
        SelectLibraryGameCommand = new RelayCommand<Game>(game =>
        {
            if (game is null) return;
            SelectedGame = game;
            IsLibraryHome = false;
            SelectedPageIndex = 0;
        });
        AddGameCommand = new RelayCommand(() => AddGameRequested?.Invoke(this, EventArgs.Empty));
        EditGameCommand = new RelayCommand(
            () => EditGameRequested?.Invoke(this, EventArgs.Empty),
            () => SelectedGame?.Copies.Any(copy => copy.Store is "Equipo" or "Emulador") == true);
        LaunchGameCommand = new AsyncRelayCommand(LaunchSelectedAsync, () => SelectedGame is not null);
        ToggleFavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync, () => SelectedGame is not null);
        ToggleHiddenCommand = new AsyncRelayCommand(ToggleHiddenAsync, () => SelectedGame is not null);
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync());
        SyncAchievementsCommand = new AsyncRelayCommand(SyncSelectedAchievementsAsync, () => SelectedGame?.HasSteamCopy == true);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? AddGameRequested;
    public event EventHandler? EditGameRequested;
    public event Action<string>? ThemeChanged;

    public ObservableCollection<Game> Games { get; } = [];
    public ObservableCollection<Game> RecentlyPlayed { get; } = [];
    public ObservableCollection<Game> LibraryRecentlyPlayed { get; } = [];
    public ObservableCollection<Game> MostPlayed { get; } = [];
    public ObservableCollection<ActivityBar> ActivityWeeks { get; } = [];
    public ObservableCollection<GameAchievement> SelectedAchievements { get; } = [];
    public ObservableCollection<string> CollectionFilters { get; } = ["Todas las colecciones"];
    public IReadOnlyList<string> Filters { get; } = ["Todos", "Favoritos", "Ocultos"];
    public IReadOnlyList<string> SortOptions { get; } = ["Orden alfabético", "Jugados recientemente", "Tiempo jugado"];
    public IReadOnlyList<string> ThemeOptions { get; } = ["Oscuro", "Claro", "Sistema"];
    public string DatabaseLocation { get; }
    public string ApplicationVersion => "v" + (System.Reflection.Assembly.GetExecutingAssembly()
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "0.6.0");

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
            if (ReferenceEquals(_selectedGame, value))
            {
                return;
            }

            _selectedGame = value;
            if (value is not null && !IsLoading)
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
            SelectedGameCopy = value?.Copies.FirstOrDefault();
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
            OnPropertyChanged(nameof(SelectedHeroArtwork));
            OnPropertyChanged(nameof(SelectedCopyPlaytimeStatus));
            _ = LoadSelectedAchievementsAsync();
        }
    }

    public string SelectedCopyStatus => SelectedGameCopy?.StatusLabel ?? "Sin una copia disponible";
    public bool HasSteamCopy => SelectedGame?.HasSteamCopy == true;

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
        }
    }

    public int SelectedAchievementsUnlocked => SelectedAchievements.Count(achievement => achievement.IsUnlocked);
    public string SelectedAchievementCountLabel => SelectedAchievements.Count == 0
        ? "Logros pendientes de sincronizar"
        : $"{SelectedAchievementsUnlocked} de {SelectedAchievements.Count} desbloqueados";
    public double SelectedAchievementProgress => SelectedAchievements.Count == 0
        ? 0
        : (double)SelectedAchievementsUnlocked / SelectedAchievements.Count;
    public string SelectedPlatinumLabel => SelectedAchievements.Count > 0 && SelectedAchievementsUnlocked == SelectedAchievements.Count
        ? "Juego al 100 % · platino"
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
            if (_selectedFilter == value)
            {
                return;
            }

            _selectedFilter = value;
            IsLibraryHome = true;
            OnPropertyChanged();
            _ = RefreshAsync();
        }
    }

    public string SelectedCollection
    {
        get => _selectedCollection;
        set
        {
            if (_selectedCollection == value)
            {
                return;
            }

            _selectedCollection = value;
            IsLibraryHome = true;
            OnPropertyChanged();
            _ = RefreshAsync();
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
            _ = RefreshAsync();
        }
    }
    public RelayCommand AddGameCommand { get; }
    public RelayCommand EditGameCommand { get; }
    public AsyncRelayCommand LaunchGameCommand { get; }
    public AsyncRelayCommand ToggleFavoriteCommand { get; }
    public AsyncRelayCommand ToggleHiddenCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SyncAchievementsCommand { get; }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        IsLoading = true;
        try
        {
            await _store.InitializeAsync(cancellationToken);
            var savedTheme = await _store.GetPreferenceAsync("appearance", cancellationToken);
            if (savedTheme is "Oscuro" or "Claro" or "Sistema")
            {
                _themePreference = savedTheme;
                OnPropertyChanged(nameof(ThemePreference));
                ThemeChanged?.Invoke(savedTheme);
            }

            await LoadSteamConnectionStateAsync(cancellationToken);
            await LoadEpicConnectionAsync(cancellationToken);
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
        var selectedId = SelectedGame?.Id;
        IsLoading = true;
        try
        {
            var filter = SelectedFilter switch
            {
                "Favoritos" => "favorites",
                "Ocultos" => "hidden",
                _ => "all"
            };
            var games = await _store.GetGamesAsync(SearchText, filter, SelectedCollection, cancellationToken);
            var sortedGames = SelectedSort switch
            {
                "Jugados recientemente" => games.OrderByDescending(game => game.LastPlayedAtUtc).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
                "Tiempo jugado" => games.OrderByDescending(game => game.PlaytimeSeconds).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase),
                _ => games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
            };
            Replace(Games, sortedGames);
            Replace(LibraryRecentlyPlayed, games.Where(game => !game.IsHidden && game.LastPlayedAtUtc is not null)
                .OrderByDescending(game => game.LastPlayedAtUtc).Take(6));
            Replace(CollectionFilters, new[] { "Todas las colecciones" }.Concat(await _store.GetCollectionsAsync(cancellationToken)));
            if (!CollectionFilters.Contains(SelectedCollection))
            {
                _selectedCollection = "Todas las colecciones";
                OnPropertyChanged(nameof(SelectedCollection));
            }

            Profile = await _store.GetProfileAsync(cancellationToken);
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateDescription));
            Replace(RecentlyPlayed, Profile.RecentlyPlayed);
            Replace(MostPlayed, Profile.MostPlayed);
            Replace(ActivityWeeks, Profile.ActivityWeeks);
            SelectedGame = games.FirstOrDefault(game => game.Id == selectedId) ?? games.FirstOrDefault();
            if (games.Count == 0) IsLibraryHome = true;
            OnPropertyChanged(nameof(HasGames));
            OnPropertyChanged(nameof(HasSelection));
            StatusMessage = games.Count == 0
                ? "No hay juegos que coincidan. Prueba otros filtros o añade uno a tu biblioteca."
                : $"{games.Count} juegos · los cambios se guardan en este equipo.";
            return true;
        }
        catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo actualizar la biblioteca: {exception.Message}";
            return false;
        }
        finally
        {
            IsLoading = false;
        }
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
            StatusMessage = "Buscando juegos instalados de Epic Games y GOG…";
            var epicScan=await Task.Run(()=>new Services.Epic.EpicInstalledGameScanner().Scan(),cancellationToken);
            var importedGames=epicScan.Games.Concat(await Task.Run(InstalledStoreScanner.ScanGogGames,cancellationToken))
                .GroupBy(g=>$"{g.Store}:{g.ExternalId}",StringComparer.OrdinalIgnoreCase).Select(g=>g.First()).ToArray();
            await _store.ReconcileEpicInstallationsAsync(epicScan,cancellationToken);
            if (importedGames.Length == 0)
            {
                await RefreshAsync(cancellationToken);
                StatusMessage = "No se encontraron instalaciones de Epic Games o GOG en este equipo.";
                return;
            }

            var report = await _store.UpsertInstalledGamesAsync(importedGames, cancellationToken);
            await RefreshAsync(cancellationToken);
            StatusMessage = $"Epic y GOG: {report.TotalGames} instalaciones · {report.AddedGames} juegos añadidos · {report.LinkedCopies} copias agrupadas · {report.UpdatedCopies} actualizadas.";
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
        await _steamCredentials.RemoveAsync(cancellationToken);
        IsSteamConnected = false;
        SteamProfileId = string.Empty;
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
        var steamCopy = SelectedGame?.Copies.FirstOrDefault(copy => copy.Store == "Steam");
        if (SelectedGame is null || steamCopy is null
            || !uint.TryParse(steamCopy.ExternalId, out var appId))
        {
            StatusMessage = "Este juego no tiene una copia de Steam sincronizable.";
            return;
        }

        try
        {
            var apiKey = await _steamCredentials.GetApiKeyAsync();
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(SteamProfileId))
            {
                StatusMessage = "Conecta Steam desde Conexiones para importar los logros.";
                return;
            }

            var unlocked = await _steam.SyncAchievementsAsync(SelectedGame.Id, appId, apiKey, SteamProfileId);
            await LoadSelectedAchievementsAsync();
            await RefreshAsync();
            StatusMessage = $"Logros de Steam actualizados: {unlocked} desbloqueados de {SelectedAchievements.Count}.";
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudieron sincronizar los logros: {exception.Message}";
        }
    }

    private async Task LoadSelectedAchievementsAsync()
    {
        _achievementCancellation?.Cancel();
        _achievementCancellation?.Dispose();
        _achievementCancellation = new CancellationTokenSource();
        var cancellationToken = _achievementCancellation.Token;
        var gameCopy = SelectedGame?.Copies.FirstOrDefault(copy => copy.Store == "Steam");
        try
        {
            var achievements = gameCopy is null
                ? Array.Empty<GameAchievement>()
                : await _store.GetAchievementsAsync(gameCopy.Id, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Replace(SelectedAchievements, achievements);
            OnPropertyChanged(nameof(SelectedAchievementsUnlocked));
            OnPropertyChanged(nameof(SelectedAchievementCountLabel));
            OnPropertyChanged(nameof(SelectedAchievementProgress));
            OnPropertyChanged(nameof(SelectedPlatinumLabel));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudieron cargar los logros: {exception.Message}";
        }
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
            await RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _epicCancellation?.Cancel();
        _epicSync.Dispose();
        EpicApi.Dispose();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _achievementCancellation?.Cancel();
        _achievementCancellation?.Dispose();
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values)
        {
            target.Add(value);
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
