using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LauncherLess.Desktop.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly LibraryStore _store;
    private readonly GameLaunchService _launcher;
    private CancellationTokenSource? _searchCancellation;
    private string _searchText = string.Empty;
    private string _selectedFilter = "Todos";
    private string _selectedCollection = "Todas las colecciones";
    private string _statusMessage = "Tu biblioteca se guarda en este equipo.";
    private string _themePreference = "Oscuro";
    private Game? _selectedGame;
    private ProfileData _profile = new(0, 0, 0, 0, [], [], []);
    private int _selectedPageIndex;
    private bool _isLoading;

    public MainViewModel(LibraryStore store, GameLaunchService launcher, string databasePath)
    {
        _store = store;
        _launcher = launcher;
        DatabaseLocation = databasePath;
        NavigateCommand = new RelayCommand<int>(page => SelectedPageIndex = Math.Clamp(page, 0, 2));
        AddGameCommand = new RelayCommand(() => AddGameRequested?.Invoke(this, EventArgs.Empty));
        EditGameCommand = new RelayCommand(() => EditGameRequested?.Invoke(this, EventArgs.Empty), () => SelectedGame is not null);
        LaunchGameCommand = new AsyncRelayCommand(LaunchSelectedAsync, () => SelectedGame is not null);
        ToggleFavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync, () => SelectedGame is not null);
        ToggleHiddenCommand = new AsyncRelayCommand(ToggleHiddenAsync, () => SelectedGame is not null);
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync());
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? AddGameRequested;
    public event EventHandler? EditGameRequested;
    public event Action<string>? ThemeChanged;

    public ObservableCollection<Game> Games { get; } = [];
    public ObservableCollection<Game> RecentlyPlayed { get; } = [];
    public ObservableCollection<Game> MostPlayed { get; } = [];
    public ObservableCollection<ActivityBar> ActivityWeeks { get; } = [];
    public ObservableCollection<string> CollectionFilters { get; } = ["Todas las colecciones"];
    public IReadOnlyList<string> Filters { get; } = ["Todos", "Favoritos", "Ocultos"];
    public IReadOnlyList<string> ThemeOptions { get; } = ["Oscuro", "Claro", "Sistema"];
    public string DatabaseLocation { get; }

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
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            (EditGameCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (LaunchGameCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (ToggleFavoriteCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            (ToggleHiddenCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(FavoriteLabel));
            OnPropertyChanged(nameof(HiddenLabel));
        }
    }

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
    public RelayCommand AddGameCommand { get; }
    public RelayCommand EditGameCommand { get; }
    public AsyncRelayCommand LaunchGameCommand { get; }
    public AsyncRelayCommand ToggleFavoriteCommand { get; }
    public AsyncRelayCommand ToggleHiddenCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }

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

            await RefreshAsync(cancellationToken);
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

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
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
            Replace(Games, games);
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
            OnPropertyChanged(nameof(HasGames));
            OnPropertyChanged(nameof(HasSelection));
            StatusMessage = games.Count == 0
                ? "No hay juegos que coincidan. Prueba otros filtros o añade uno a tu biblioteca."
                : $"{games.Count} juegos · los cambios se guardan en este equipo.";
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo actualizar la biblioteca: {exception.Message}";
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

    private async Task LaunchSelectedAsync()
    {
        if (SelectedGame is null)
        {
            return;
        }

        try
        {
            var title = SelectedGame.Title;
            await _launcher.LaunchAsync(SelectedGame);
            StatusMessage = $"Se ha iniciado {title}. Registraré la sesión mientras siga abierto.";
            _ = RefreshAfterSessionAsync();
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
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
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
