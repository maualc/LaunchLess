using LauncherLess.Desktop.Models;
using System.Globalization;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _metadataSelectionCancellation;
    private GameMetadataSnapshot _selectedGameMetadata = GameMetadataSnapshot.Empty(0);
    private string _selectedMetadataLoadError = string.Empty;

    public GameMetadataSnapshot SelectedGameMetadata
    {
        get => _selectedGameMetadata;
        private set
        {
            _selectedGameMetadata = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedMetadataDescription));
            OnPropertyChanged(nameof(SelectedMetadataGenres));
            OnPropertyChanged(nameof(SelectedMetadataRelease));
            OnPropertyChanged(nameof(SelectedMetadataCompanies));
            OnPropertyChanged(nameof(SelectedMetadataRatings));
            OnPropertyChanged(nameof(SelectedMetadataLoadError));
        }
    }

    public string SelectedMetadataDescription =>
        SelectedGameMetadata.GetDisplayValue(GameMetadataField.Description) is { Length: > 0 } value ? value : LocalizationService.Translate("Sin descripción disponible.");

    public string SelectedMetadataGenres =>
        SelectedGameMetadata.GetDisplayValue(GameMetadataField.Genres) is { Length: > 0 } value ? value : LocalizationService.Translate("Sin géneros indicados.");

    public string SelectedMetadataRelease
    {
        get
        {
            var value = SelectedGameMetadata.GetValue(GameMetadataField.ReleaseDate);
            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date.ToString("d MMM yyyy", CultureInfo.CurrentCulture) : LocalizationService.Translate("Fecha sin indicar");
        }
    }

    public string SelectedMetadataCompanies
    {
        get
        {
            var developers = SelectedGameMetadata.GetDisplayValue(GameMetadataField.Developers);
            var publishers = SelectedGameMetadata.GetDisplayValue(GameMetadataField.Publishers);
            var values = new List<string>();
            if (!string.IsNullOrWhiteSpace(developers)) values.Add(LocalizationService.Translate("Desarrolladora") + ": " + developers);
            if (!string.IsNullOrWhiteSpace(publishers)) values.Add(LocalizationService.Translate("Editora") + ": " + publishers);
            return values.Count == 0 ? LocalizationService.Translate("Desarrolladora y editora sin indicar") : string.Join(" · ", values);
        }
    }

    public string SelectedMetadataRatings
    {
        get
        {
            var personal = SelectedGameMetadata.GetValue(GameMetadataField.UserRating);
            var provider = SelectedGameMetadata.GetValue(GameMetadataField.ProviderRating);
            var values = new List<string>();
            if (!string.IsNullOrWhiteSpace(personal)) values.Add(LocalizationService.Translate("Tu valoración") + ": " + MetadataValueCodec.ToDisplay(GameMetadataField.UserRating, personal) + " / 10");
            if (!string.IsNullOrWhiteSpace(provider))
            {
                var source = SelectedGameMetadata.Fields.TryGetValue(GameMetadataField.ProviderRating, out var fieldValue)
                    ? fieldValue.Source switch { MetadataFieldSource.Steam => "Metacritic", MetadataFieldSource.Igdb => "IGDB", MetadataFieldSource.Epic => "Epic Games", _ => LocalizationService.Translate("Valoración del proveedor") }
                    : LocalizationService.Translate("Valoración del proveedor");
                values.Add(source + ": " + MetadataValueCodec.ToDisplay(GameMetadataField.ProviderRating, provider) + " / 100");
            }
            return values.Count == 0 ? LocalizationService.Translate("Sin valoraciones") : string.Join(" · ", values);
        }
    }

    public string SelectedMetadataLoadError => _selectedMetadataLoadError;

    private void OnSelectedGameChanged(Game? game)
    {
        _metadataSelectionCancellation?.Cancel();
        _metadataSelectionCancellation?.Dispose();
        _metadataSelectionCancellation = null;
        _selectedMetadataLoadError = string.Empty;
        OnPropertyChanged(nameof(SelectedMetadataLoadError));
        SelectedGameMetadata = GameMetadataSnapshot.Empty(game?.Id ?? 0);
        RefreshSimilarGames(game?.Id);
        if (game is null || _disposed) return;
        var cancellation = _metadataSelectionCancellation = new CancellationTokenSource();
        _ = LoadSelectedMetadataAsync(game.Id, cancellation.Token);
    }

    private async Task LoadSelectedMetadataAsync(long gameId, CancellationToken cancellationToken)
    {
        try
        {
            var game = SelectedGame;
            var steamCopy = game?.Id == gameId ? game.Copies.FirstOrDefault(copy => copy.Store == "Steam") : null;
            var snapshot = await Task.Run(() => _store.GetMetadataSnapshotAsync(gameId, cancellationToken), cancellationToken);
            if (cancellationToken.IsCancellationRequested || SelectedGame?.Id != gameId || _disposed) return;
            SelectedGameMetadata = snapshot;

            if (steamCopy is not null)
            {
                await _steam.EnsureSteamStoreMetadataAsync(gameId, steamCopy.ExternalId, cancellationToken);
                snapshot = await Task.Run(() => _store.GetMetadataSnapshotAsync(gameId, cancellationToken), cancellationToken);
                if (cancellationToken.IsCancellationRequested || SelectedGame?.Id != gameId || _disposed) return;
                SelectedGameMetadata = snapshot;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch
        {
            if (SelectedGame?.Id != gameId || _disposed) return;
            _selectedMetadataLoadError = "No se pudieron cargar los metadatos de este juego.";
            OnPropertyChanged(nameof(SelectedMetadataLoadError));
        }
    }

    private void DisposeMetadataSelection()
    {
        _metadataSelectionCancellation?.Cancel();
        _metadataSelectionCancellation?.Dispose();
        _metadataSelectionCancellation = null;
    }
}
