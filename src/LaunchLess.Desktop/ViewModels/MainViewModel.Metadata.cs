using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using System.Globalization;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _metadataSelectionCancellation;
    private GameMetadataSnapshot _selectedGameMetadata = GameMetadataSnapshot.Empty(0);
    private uint? _selectedGameSteamAppId;
    private string _selectedMetadataLoadError = string.Empty;
    private PcGamingWikiService.Details? _pcGamingWikiDetails;
    private IgdbEnrichmentService? _ownedIgdbEnrichment;
    internal StoreGameDetailsService StoreGameDetails { get; set; } = new();
    internal IgdbEnrichmentService? IgdbEnrichment { get; set; }

    internal void ResetIgdbCredentialsCache() => IgdbEnrichment?.ResetAccessToken();

    public GameMetadataSnapshot SelectedGameMetadata
    {
        get => _selectedGameMetadata;
        private set
        {
            _selectedGameMetadata = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedMetadataDescription));
            NotifyDesktopGameDetailsChanged();
            OnPropertyChanged(nameof(SelectedMetadataLoadError));
        }
    }

    public uint? SelectedGameSteamAppId
    {
        get => _selectedGameSteamAppId;
        private set
        {
            if (_selectedGameSteamAppId == value) return;
            _selectedGameSteamAppId = value;
            OnPropertyChanged();
        }
    }

    public string SelectedMetadataDescription =>
        SelectedGameMetadata.GetDisplayValue(GameMetadataField.Description) is { Length: > 0 } value ? value : LocalizationService.Translate("Sin descripción disponible.");

    public string SelectedMetadataGenres =>
        DesktopMetadataDisplay(GameMetadataField.Genres) is { Length: > 0 } value ? value : LocalizationService.Translate("Sin géneros indicados.");

    public string SelectedMetadataRelease
    {
        get
        {
            var value = PcGamingWikiFallback(GameMetadataField.ReleaseDate) ?? SelectedGameMetadata.GetValue(GameMetadataField.ReleaseDate);
            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date.ToString("d MMM yyyy", CultureInfo.CurrentCulture) : LocalizationService.Translate("Fecha sin indicar");
        }
    }

    public string SelectedMetadataCompanies
    {
        get
        {
            var developers = DesktopMetadataDisplay(GameMetadataField.Developers);
            var publishers = DesktopMetadataDisplay(GameMetadataField.Publishers);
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
            var wikiRating = PcGamingWikiFallback(GameMetadataField.ProviderRating);
            var provider = wikiRating ?? SelectedGameMetadata.GetValue(GameMetadataField.ProviderRating);
            var values = new List<string>();
            if (!string.IsNullOrWhiteSpace(personal)) values.Add(LocalizationService.Translate("Tu valoración") + ": " + MetadataValueCodec.ToDisplay(GameMetadataField.UserRating, personal) + " / 10");
            if (!string.IsNullOrWhiteSpace(provider))
            {
                var source = wikiRating is not null ? "Metacritic"
                    : SelectedGameMetadata.Fields.TryGetValue(GameMetadataField.ProviderRating, out var fieldValue)
                    ? fieldValue.Source switch { MetadataFieldSource.Steam => "Metacritic", MetadataFieldSource.Igdb => "IGDB", MetadataFieldSource.Epic => "Epic Games", _ => LocalizationService.Translate("Valoración del proveedor") }
                    : LocalizationService.Translate("Valoración del proveedor");
                values.Add(source + ": " + MetadataValueCodec.ToDisplay(GameMetadataField.ProviderRating, provider) + " / 100");
            }
            return values.Count == 0 ? LocalizationService.Translate("Sin valoraciones") : string.Join(" · ", values);
        }
    }

    public IReadOnlyList<KeyValuePair<string, string>> DesktopWikiTechnicalDetails
    {
        get
        {
            if (_pcGamingWikiDetails is not { } details) return [];
            var technical = details.Technical.Select(detail => detail.ToDisplay()).ToList();
            if (DesktopWikiSavePaths is { } paths)
                technical.Add(new(LocalizationService.TranslateKey("PcGamingWikiSaves"), paths));
            return technical;
        }
    }

    private string? DesktopWikiSavePaths => _pcGamingWikiDetails?.GetSavePaths(
        SelectedGameCopy is { IsRetired: false } copy && copy.GameId == SelectedGame?.Id ? copy.Store : null);

    public Uri? DesktopWikiArticle => _pcGamingWikiDetails is { } details
        && (details.Technical.Count > 0 || DesktopWikiSavePaths is not null
            || details.Fields.Keys.Any(key => PcGamingWikiFallback(key) is not null))
        ? details.Article : null;

    public bool HasDesktopWikiArticle => DesktopWikiArticle is not null;

    internal void SetPcGamingWikiDetails(PcGamingWikiService.Details? details)
    {
        if (ReferenceEquals(_pcGamingWikiDetails, details)) return;
        _pcGamingWikiDetails = details;
        NotifyDesktopGameDetailsChanged();
    }

    private void NotifyDesktopGameDetailsChanged()
    {
        OnPropertyChanged(nameof(SelectedMetadataGenres));
        OnPropertyChanged(nameof(SelectedMetadataRelease));
        OnPropertyChanged(nameof(SelectedMetadataCompanies));
        OnPropertyChanged(nameof(SelectedMetadataRatings));
        NotifyDesktopWikiDetailsChanged();
    }

    private void NotifyDesktopWikiDetailsChanged()
    {
        OnPropertyChanged(nameof(DesktopWikiTechnicalDetails));
        OnPropertyChanged(nameof(DesktopWikiArticle));
        OnPropertyChanged(nameof(HasDesktopWikiArticle));
    }

    private string? PcGamingWikiFallback(GameMetadataField field) =>
        _pcGamingWikiDetails is { } details && details.Fields.TryGetValue(field, out var value)
        && (!SelectedGameMetadata.Fields.TryGetValue(field, out var saved)
            || (!saved.IsManualOverride && string.IsNullOrWhiteSpace(saved.Value)))
        ? value : null;

    private string DesktopMetadataDisplay(GameMetadataField field) =>
        MetadataValueCodec.ToDisplay(field, PcGamingWikiFallback(field) ?? SelectedGameMetadata.GetValue(field));

    public string SelectedMetadataLoadError => _selectedMetadataLoadError;

    internal async Task<(GameMetadataSnapshot Metadata, uint? SteamAppId, bool ImagesUpdated)> EnrichGamePageMetadataWithMediaAsync(
        Game game,
        GameCopy? selectedCopy,
        GameMetadataSnapshot saved,
        CancellationToken cancellationToken)
    {
        var copy = selectedCopy ?? game.SourceCopies.FirstOrDefault(item =>
            !item.IsRetired && item.Store is "Itch" or "Xbox");
        if (copy is { Store: "Itch" or "Xbox", IsRetired: false } && copy.GameId == game.Id)
        {
            if (string.IsNullOrWhiteSpace(copy.SourceTitle)) copy = copy with { SourceTitle = game.Title };
            if (await StoreGameDetails.GetDetailsAsync(copy, cancellationToken) is { } details)
                return (details.FillMissingFields(saved), null, false);
        }

        var (appId, updated) = await _steam.EnsureSteamStoreMetadataForGameAsync(game, selectedCopy, cancellationToken);
        var metadata = updated
            ? await Task.Run(() => _store.GetMetadataSnapshotAsync(game.Id, cancellationToken), cancellationToken)
            : saved;

        var imagesUpdated = false;
        if (IgdbEnrichment is { } igdb
            && (appId is null || !await Task.Run(() => _store.HasSteamStoreInfoAsync(game.Id, cancellationToken), cancellationToken)))
        {
            var igdbOutcome = await igdb.EnsureIgdbMetadataForGameAsync(
                game,
                selectedCopy,
                metadata,
                trigger: Services.Media.MediaRequestTrigger.Selection,
                cancellationToken: cancellationToken);
            if (igdbOutcome.Updated)
            {
                metadata = await Task.Run(() => _store.GetMetadataSnapshotAsync(game.Id, cancellationToken), cancellationToken);
                imagesUpdated = igdbOutcome.ImagesUpdated;
            }
        }

        return (metadata, appId, imagesUpdated);
    }

    internal async Task<(GameMetadataSnapshot Metadata, uint? SteamAppId)> EnrichGamePageMetadataAsync(
        Game game,
        GameCopy? selectedCopy,
        GameMetadataSnapshot saved,
        CancellationToken cancellationToken)
    {
        var (metadata, appId, _) = await EnrichGamePageMetadataWithMediaAsync(game, selectedCopy, saved, cancellationToken);
        return (metadata, appId);
    }

    private void OnSelectedGameChanged(Game? game)
    {
        _metadataSelectionCancellation?.Cancel();
        _metadataSelectionCancellation?.Dispose();
        _metadataSelectionCancellation = null;
        _selectedMetadataLoadError = string.Empty;
        OnPropertyChanged(nameof(SelectedMetadataLoadError));
        SelectedGameMetadata = GameMetadataSnapshot.Empty(game?.Id ?? 0);
        SelectedGameSteamAppId = ResolveImmediateSteamAppId(game, SelectedGameCopy, null);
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
            var selectedCopy = SelectedGameCopy;
            var snapshot = await Task.Run(() => _store.GetMetadataSnapshotAsync(gameId, cancellationToken), cancellationToken);
            if (cancellationToken.IsCancellationRequested || SelectedGame?.Id != gameId || _disposed) return;
            SelectedGameMetadata = snapshot;
            var immediateAppId = ResolveImmediateSteamAppId(game, selectedCopy, snapshot)
                ?? await Task.Run(() => _store.GetResolvedSteamAppIdAsync(gameId, cancellationToken), cancellationToken);
            if (cancellationToken.IsCancellationRequested || SelectedGame?.Id != gameId || _disposed) return;
            SelectedGameSteamAppId = immediateAppId;

            if (game is not null && game.Id == gameId)
            {
                var (enriched, resolvedAppId, imagesUpdated) = await EnrichGamePageMetadataWithMediaAsync(game, selectedCopy, snapshot, cancellationToken);
                if (cancellationToken.IsCancellationRequested || SelectedGame?.Id != gameId || _disposed) return;
                if (resolvedAppId is { } appId)
                    SelectedGameSteamAppId = appId;
                if (!ReferenceEquals(snapshot, enriched))
                {
                    SelectedGameMetadata = enriched;
                    RefreshSimilarGames(gameId);
                }
                if (imagesUpdated)
                    await RefreshAsync(cancellationToken, preserveGallery: true);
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

    private static uint? ResolveImmediateSteamAppId(Game? game, GameCopy? selectedCopy, GameMetadataSnapshot? snapshot)
    {
        if (game is null) return null;
        if (selectedCopy is { Store: "Steam", IsRetired: false } && selectedCopy.GameId == game.Id
            && uint.TryParse(selectedCopy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var selectedId) && selectedId > 0)
            return selectedId;
        var ids = game.SourceCopies.Where(copy => copy.Store == "Steam" && !copy.IsRetired)
            .Select(copy => copy.ExternalId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length == 1 && uint.TryParse(ids[0], NumberStyles.None, CultureInfo.InvariantCulture, out var copyId) && copyId > 0)
            return copyId;
        if (snapshot is not null && snapshot.GameId == game.Id)
        {
            if (snapshot.AssociatedProvider == "Steam" && snapshot.AssociationApprovedAtUtc is not null
                && uint.TryParse(snapshot.AssociatedExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var associatedId) && associatedId > 0)
                return associatedId;
            foreach (var field in snapshot.Fields.Values)
            {
                if (field.Source == MetadataFieldSource.Steam
                    && uint.TryParse(field.ProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var fieldAppId) && fieldAppId > 0)
                    return fieldAppId;
            }
        }
        return uint.TryParse(game.MediaSteamAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId) && mediaId > 0
            ? mediaId : null;
    }

    private void DisposeMetadataSelection()
    {
        _metadataSelectionCancellation?.Cancel();
        _metadataSelectionCancellation?.Dispose();
        _metadataSelectionCancellation = null;
        _ownedIgdbEnrichment?.Dispose();
        _ownedIgdbEnrichment = null;
    }
}
