using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;

namespace LaunchLess.Core.Services.Metadata;

public readonly record struct CoreIgdbGameEnrichmentOutcome(
    bool Updated,
    bool ImagesUpdated,
    string? MatchedExternalId = null,
    string? FailureReason = null,
    int MediaSaved = 0)
{
    public static CoreIgdbGameEnrichmentOutcome None => new(false, false);
}

public sealed record CoreIgdbBatchEnrichmentReport(
    int Processed,
    int Updated,
    int ImagesUpdated,
    int SkippedHasSteamInfo,
    int NotMatched,
    int Failed,
    bool StoppedEarly = false);

/// <summary>
/// Cross-platform IGDB enrichment service persisting metadata fields, artwork, trailers, screenshots,
/// and similar-game hints via <see cref="LibraryStore"/> and <see cref="CoreMetadataImageStore"/>.
/// </summary>
public sealed class CoreIgdbEnrichmentService : IDisposable
{
    private const string SimilarGamesPreferencePrefix = "metadata.igdb.similarGames.";

    private static readonly GameMetadataField[] CoreFields =
    [
        GameMetadataField.Description,
        GameMetadataField.ReleaseDate,
        GameMetadataField.Genres,
        GameMetadataField.Developers,
        GameMetadataField.Publishers,
        GameMetadataField.ProviderRating
    ];

    private readonly LibraryStore _store;
    private readonly CoreIgdbMetadataProvider _provider;
    private readonly CoreMetadataImageStore _imageStore;
    private readonly CoreIgdbCredentialStore _credentials;
    private readonly Func<CancellationToken, Task<IAsyncDisposable>>? _acquireStoreGate;
    private readonly MediaPolicyService? _mediaPolicy;
    private readonly bool _ownsProvider;
    private readonly bool _ownsImageStore;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gameLocks = new();

    public CoreIgdbEnrichmentService(
        LibraryStore store,
        CoreIgdbMetadataProvider provider,
        CoreMetadataImageStore imageStore,
        CoreIgdbCredentialStore credentials,
        Func<CancellationToken, Task<IAsyncDisposable>>? acquireStoreGate = null,
        MediaPolicyService? mediaPolicy = null,
        bool ownsProvider = false,
        bool ownsImageStore = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(imageStore);
        ArgumentNullException.ThrowIfNull(credentials);
        _store = store;
        _provider = provider;
        _imageStore = imageStore;
        _credentials = credentials;
        _acquireStoreGate = acquireStoreGate;
        _mediaPolicy = mediaPolicy;
        _ownsProvider = ownsProvider;
        _ownsImageStore = ownsImageStore;
    }

    public void ResetAccessToken() => _provider.ResetAccessToken();

    public Task<bool> IsConfiguredAsync(CancellationToken ct = default) =>
        _credentials.HasCredentialsAsync(ct);

    public async Task<CoreIgdbGameEnrichmentOutcome> EnsureIgdbMetadataForGameAsync(
        Game game,
        GameCopy? selectedCopy = null,
        GameMetadataSnapshot? currentSnapshot = null,
        bool forceRetry = false,
        MediaRequestTrigger trigger = MediaRequestTrigger.Selection,
        bool includePromotionalMedia = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!await _credentials.HasCredentialsAsync(ct).ConfigureAwait(false))
            return CoreIgdbGameEnrichmentOutcome.None;

        var gate = _gameLocks.GetOrAdd(game.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await _store.HasSteamStoreInfoAsync(game.Id, ct).ConfigureAwait(false))
                return CoreIgdbGameEnrichmentOutcome.None;

            var snapshot = currentSnapshot ?? await _store.GetMetadataSnapshotAsync(game.Id, ct).ConfigureAwait(false);
            var associatedId = snapshot.Associations.GetValueOrDefault("IGDB")?.ExternalId;

            var needsCover = NeedsCover(game, snapshot);
            var needsBackground = NeedsBackground(game, snapshot);
            var needsIcon = NeedsIcon(game, snapshot);
            var needsFields = NeedsCoreFields(snapshot);
            var needsAssociation = associatedId is null;
            if (!needsCover && !needsBackground && !needsIcon && !needsFields && !needsAssociation && !includePromotionalMedia)
                return CoreIgdbGameEnrichmentOutcome.None;

            var titles = CollectTitleCandidates(game, selectedCopy);
            var matchKey = titles.Count > 0
                ? SteamStoreAppSearchService.NormalizeTitle(CoreIgdbMetadataProvider.CleanSearchTitle(titles[0]))
                : null;
            if (!forceRetry && !await _store.IsIgdbEnrichmentDueAsync(game.Id, associatedId, matchKey, ct).ConfigureAwait(false))
                return CoreIgdbGameEnrichmentOutcome.None;

            var steamAppId = await _store.GetResolvedSteamAppIdAsync(game.Id, ct).ConfigureAwait(false);
            var outcome = await EnrichCoreAsync(
                game.Id,
                titles,
                game.Platform,
                associatedId,
                steamAppId,
                matchKey,
                needsCover,
                needsBackground,
                needsIcon,
                trigger,
                ct).ConfigureAwait(false);

            if (includePromotionalMedia && !string.IsNullOrWhiteSpace(outcome.MatchedExternalId) && outcome.FailureReason is null)
            {
                var mediaSaved = await EnrichPromotionalMediaAndSimilarGamesAsync(
                    game.Id,
                    outcome.MatchedExternalId,
                    trigger,
                    ct).ConfigureAwait(false);
                outcome = outcome with
                {
                    Updated = outcome.Updated || mediaSaved > 0,
                    MediaSaved = mediaSaved
                };
            }

            return outcome;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<CoreIgdbBatchEnrichmentReport> EnrichLibraryMetadataAsync(
        int batchSize = 8,
        CancellationToken ct = default)
    {
        if (!await _credentials.HasCredentialsAsync(ct).ConfigureAwait(false))
            return new CoreIgdbBatchEnrichmentReport(0, 0, 0, 0, 0, 0);

        var targets = await _store.GetIgdbEnrichmentTargetsAsync(batchSize, ct).ConfigureAwait(false);
        if (targets.Count == 0)
            return new CoreIgdbBatchEnrichmentReport(0, 0, 0, 0, 0, 0);

        int processed = 0, updated = 0, imagesUpdated = 0, notMatched = 0, failed = 0;
        var stoppedEarly = false;

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            processed++;
            var gate = _gameLocks.GetOrAdd(target.GameId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await _store.HasSteamStoreInfoAsync(target.GameId, ct).ConfigureAwait(false))
                    continue;

                var titles = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(target.SourceTitle)) titles.Add(target.SourceTitle);
                if (!string.IsNullOrWhiteSpace(target.Title)) titles.Add(target.Title);
                var matchKey = titles.Count > 0
                    ? SteamStoreAppSearchService.NormalizeTitle(CoreIgdbMetadataProvider.CleanSearchTitle(titles[0]))
                    : null;

                var steamAppId = await _store.GetResolvedSteamAppIdAsync(target.GameId, ct).ConfigureAwait(false);
                var outcome = await EnrichCoreAsync(
                    target.GameId,
                    titles,
                    target.Platform,
                    target.AssociatedIgdbId,
                    steamAppId,
                    matchKey,
                    target.NeedsCover,
                    target.NeedsBackground,
                    target.NeedsIcon,
                    MediaRequestTrigger.Selection,
                    ct).ConfigureAwait(false);

                if (outcome.Updated) updated++;
                if (outcome.ImagesUpdated) imagesUpdated++;
                if (outcome.FailureReason is "Auth" or "RateLimited")
                {
                    failed++;
                    stoppedEarly = true;
                    break;
                }
                if (outcome.FailureReason is "NoMatch") notMatched++;
                else if (outcome.FailureReason is not null) failed++;
            }
            finally
            {
                gate.Release();
            }
        }

        if (imagesUpdated > 0 && !ct.IsCancellationRequested)
            await TryCollectUnreferencedAsync(ct).ConfigureAwait(false);

        return new CoreIgdbBatchEnrichmentReport(processed, updated, imagesUpdated, 0, notMatched, failed, stoppedEarly);
    }

    public async Task<CoreIgdbBatchEnrichmentReport> EnrichGamesWithoutSteamInfoAsync(
        IReadOnlyList<Game> games,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(games);
        if (!await _credentials.HasCredentialsAsync(ct).ConfigureAwait(false))
            throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials,
                "Configura el Client ID y el Client Secret de IGDB para buscar en línea.");

        int processed = 0, updated = 0, imagesUpdated = 0, skippedSteam = 0, notMatched = 0, failed = 0;
        var stoppedEarly = false;

        foreach (var game in games)
        {
            ct.ThrowIfCancellationRequested();
            processed++;
            progress?.Report(LocalizationService.Format("IGDB ({0}/{1}): {2}", processed, games.Count, game.Title));

            if (await _store.HasSteamStoreInfoAsync(game.Id, ct).ConfigureAwait(false))
            {
                skippedSteam++;
                continue;
            }

            var outcome = await EnsureIgdbMetadataForGameAsync(
                game,
                selectedCopy: null,
                currentSnapshot: null,
                forceRetry: true,
                trigger: MediaRequestTrigger.Manual,
                includePromotionalMedia: false,
                ct: ct).ConfigureAwait(false);

            if (outcome.Updated) updated++;
            if (outcome.ImagesUpdated) imagesUpdated++;
            if (outcome.FailureReason is "Auth" or "RateLimited")
            {
                failed++;
                stoppedEarly = true;
                break;
            }
            if (outcome.FailureReason == "NoMatch") notMatched++;
            else if (outcome.FailureReason is not null) failed++;
        }

        if (imagesUpdated > 0 && !ct.IsCancellationRequested)
            await TryCollectUnreferencedAsync(ct).ConfigureAwait(false);

        return new CoreIgdbBatchEnrichmentReport(processed, updated, imagesUpdated, skippedSteam, notMatched, failed, stoppedEarly);
    }

    /// <summary>
    /// Persists IGDB promotional screenshots, YouTube trailers, and similar-game metadata for an already
    /// IGDB-associated game using <see cref="LibraryStore.CaptureMediaQueryAsync"/> and
    /// <see cref="LibraryStore.SaveMediaAsync"/>.
    /// </summary>
    public async Task<int> EnrichPromotionalMediaAndSimilarGamesAsync(
        long gameId,
        string igdbExternalId,
        MediaRequestTrigger trigger = MediaRequestTrigger.Manual,
        CancellationToken ct = default)
    {
        if (gameId <= 0 || string.IsNullOrWhiteSpace(igdbExternalId)) return 0;
        if (!await _credentials.HasCredentialsAsync(ct).ConfigureAwait(false)) return 0;

        CoreIgdbRichDetails rich;
        try
        {
            rich = await _provider.GetRichDetailsAsync(igdbExternalId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Trace.TraceWarning("IGDB rich details fetch skipped for game {0}: {1}", gameId, error.Message);
            return 0;
        }

        var savedCount = 0;

        if (rich.SimilarGames.Count > 0)
        {
            try
            {
                var json = JsonSerializer.Serialize(rich.SimilarGames);
                await _store.SetPreferenceAsync(SimilarGamesPreferenceKey(gameId), json, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Trace.TraceWarning("IGDB similar games save skipped for game {0}: {1}", gameId, error.Message);
            }
        }

        MediaQueryContext context;
        try
        {
            context = await _store.CaptureMediaQueryAsync(gameId, copyId: null, "IGDB", ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return savedCount;
        }

        var existingEntries = await _store.GetGameMediaPageAsync(gameId, offset: 0, limit: 100, ct).ConfigureAwait(false);
        var existingKeys = existingEntries
            .Where(e => string.Equals(e.Link.Provider, "IGDB", StringComparison.OrdinalIgnoreCase))
            .Select(e => (e.Asset.Kind, e.Link.ProviderMediaId ?? e.Asset.SourceUri?.AbsoluteUri ?? ""))
            .ToHashSet();

        if (await CanQueryMediaAsync(GameMediaKind.PromotionalScreenshot, trigger, ct).ConfigureAwait(false))
        {
            try
            {
                var screenshots = await _provider.FindCandidatesAsync(context, ct).ConfigureAwait(false);
                foreach (var shot in screenshots)
                {
                    if (shot.SourceUri is null) continue;
                    var key = (shot.Kind, shot.ProviderMediaId ?? shot.SourceUri.AbsoluteUri);
                    if (!existingKeys.Add(key)) continue;

                    var asset = new MediaAsset(
                        Id: Guid.NewGuid().ToString("N"),
                        Kind: GameMediaKind.PromotionalScreenshot,
                        StorageKind: MediaStorageKind.ExternalReference,
                        LocalPath: null,
                        SourceUri: shot.SourceUri,
                        ContentHash: null,
                        MimeType: "image/jpeg",
                        SizeBytes: null,
                        Width: null,
                        Height: null,
                        DurationMilliseconds: null,
                        CreatedAtUtc: DateTimeOffset.UtcNow,
                        Availability: MediaAvailability.RemoteOnly);

                    await SaveMediaWithGateAsync(context, asset, shot, ct).ConfigureAwait(false);
                    savedCount++;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Trace.TraceWarning("IGDB screenshots enrichment skipped for game {0}: {1}", gameId, error.Message);
            }
        }

        if (await CanQueryMediaAsync(GameMediaKind.Trailer, trigger, ct).ConfigureAwait(false))
        {
            foreach (var trailer in rich.Trailers)
            {
                if (trailer.SourceUri is null) continue;
                var key = (trailer.Kind, trailer.ProviderMediaId ?? trailer.SourceUri.AbsoluteUri);
                if (!existingKeys.Add(key)) continue;

                try
                {
                    var asset = new MediaAsset(
                        Id: Guid.NewGuid().ToString("N"),
                        Kind: GameMediaKind.Trailer,
                        StorageKind: MediaStorageKind.ExternalReference,
                        LocalPath: null,
                        SourceUri: trailer.SourceUri,
                        ContentHash: null,
                        MimeType: "text/html",
                        SizeBytes: null,
                        Width: null,
                        Height: null,
                        DurationMilliseconds: null,
                        CreatedAtUtc: DateTimeOffset.UtcNow,
                        Availability: MediaAvailability.RemoteOnly);

                    await SaveMediaWithGateAsync(context, asset, trailer, ct).ConfigureAwait(false);
                    savedCount++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Trace.TraceWarning("IGDB trailer save skipped for game {0}: {1}", gameId, error.Message);
                }
            }
        }

        return savedCount;
    }

    public async Task<IReadOnlyList<CoreIgdbSimilarGame>> GetSavedSimilarGamesAsync(long gameId, CancellationToken ct = default)
    {
        if (gameId <= 0) return [];
        var raw = await _store.GetPreferenceAsync(SimilarGamesPreferenceKey(gameId), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return JsonSerializer.Deserialize<CoreIgdbSimilarGame[]>(raw) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task SaveMediaWithGateAsync(
        MediaQueryContext context,
        MediaAsset asset,
        MediaCandidate candidate,
        CancellationToken ct)
    {
        if (_acquireStoreGate is not null)
        {
            await using var lease = await _acquireStoreGate(ct).ConfigureAwait(false);
            await _store.SaveMediaAsync(context, asset, candidate, pinned: false, ct).ConfigureAwait(false);
        }
        else
        {
            await _store.SaveMediaAsync(context, asset, candidate, pinned: false, ct).ConfigureAwait(false);
        }
    }

    private async Task<CoreIgdbGameEnrichmentOutcome> EnrichCoreAsync(
        long gameId,
        IReadOnlyList<string> titles,
        string platform,
        string? associatedIgdbId,
        uint? resolvedSteamAppId,
        string? matchKey,
        bool needsCover,
        bool needsBackground,
        bool needsIcon,
        MediaRequestTrigger trigger,
        CancellationToken ct)
    {
        MetadataCandidate? candidate = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(associatedIgdbId))
            {
                candidate = await _provider.GetDetailsAsync(associatedIgdbId, ct).ConfigureAwait(false);
            }
            else
            {
                if (resolvedSteamAppId is > 0)
                    candidate = await _provider.FindBySteamAppIdAsync(resolvedSteamAppId.Value, ct).ConfigureAwait(false);

                candidate ??= await _provider.FindBestMatchAsync(titles, platform, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (MetadataProviderException exception) when (exception.Failure is MetadataProviderFailure.MissingCredentials or MetadataProviderFailure.Authentication)
        {
            return new CoreIgdbGameEnrichmentOutcome(false, false, FailureReason: "Auth");
        }
        catch (MetadataProviderException exception) when (exception.Failure == MetadataProviderFailure.RateLimited)
        {
            return new CoreIgdbGameEnrichmentOutcome(false, false, FailureReason: "RateLimited");
        }
        catch (MetadataProviderException exception) when (exception.Failure == MetadataProviderFailure.NotFound)
        {
            if (!string.IsNullOrWhiteSpace(associatedIgdbId))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IGDB", associatedIgdbId,
                    "NotFound", TimeSpan.FromDays(14), ct).ConfigureAwait(false);
            }
            return new CoreIgdbGameEnrichmentOutcome(false, false, FailureReason: "NotFound");
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(associatedIgdbId))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IGDB", associatedIgdbId,
                    "Unavailable", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(matchKey))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IgdbMatch", matchKey,
                    "Unavailable", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
            }
            return new CoreIgdbGameEnrichmentOutcome(false, false, FailureReason: "Unavailable");
        }

        if (candidate is null)
        {
            if (!string.IsNullOrWhiteSpace(matchKey))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IgdbMatch", matchKey,
                    "NoIgdbMatch", TimeSpan.FromDays(7), ct).ConfigureAwait(false);
            }
            return new CoreIgdbGameEnrichmentOutcome(false, false, FailureReason: "NoMatch");
        }

        var prepared = new Dictionary<MetadataImageRole, PreparedMetadataImage>();
        var canDownloadImages = await CanDownloadImagesAsync(trigger, ct).ConfigureAwait(false);
        if (canDownloadImages)
        {
            await TryPrepareImageAsync(MetadataImageRole.Cover, needsCover, candidate, prepared, ct).ConfigureAwait(false);
            await TryPrepareImageAsync(MetadataImageRole.Background, needsBackground, candidate, prepared, ct).ConfigureAwait(false);
            await TryPrepareImageAsync(MetadataImageRole.Icon, needsIcon, candidate, prepared, ct).ConfigureAwait(false);
        }

        try
        {
            IgdbAutoSaveResult saved;
            if (_acquireStoreGate is not null)
            {
                await using var lease = await _acquireStoreGate(ct).ConfigureAwait(false);
                saved = await _store.SaveIgdbAutoEnrichmentAsync(gameId, candidate, prepared, ct).ConfigureAwait(false);
            }
            else
            {
                saved = await _store.SaveIgdbAutoEnrichmentAsync(gameId, candidate, prepared, ct).ConfigureAwait(false);
            }

            return new CoreIgdbGameEnrichmentOutcome(saved.AnyChanged, saved.ImagesChanged > 0, candidate.ExternalId);
        }
        catch
        {
            foreach (var image in prepared.Values) _imageStore.DeletePrepared(image);
            throw;
        }
    }

    private async Task TryPrepareImageAsync(
        MetadataImageRole role,
        bool needed,
        MetadataCandidate candidate,
        Dictionary<MetadataImageRole, PreparedMetadataImage> prepared,
        CancellationToken ct)
    {
        if (!needed) return;
        if (!candidate.Images.TryGetValue(role, out var url) || string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var edit = new MetadataImageEdit(
                MetadataChangeAction.Set,
                ProviderUrl: url,
                Source: MetadataFieldSource.Igdb,
                ProviderId: candidate.ExternalId);
            prepared[role] = await _imageStore.PrepareAsync(role, edit, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Trace.TraceWarning("IGDB automatic {0} download skipped for {1}: {2}", role, candidate.ExternalId, error.Message);
        }
    }

    private async Task<bool> CanDownloadImagesAsync(MediaRequestTrigger trigger, CancellationToken ct)
    {
        if (_mediaPolicy is null) return true;
        try
        {
            await _mediaPolicy.EnsureAllowedAsync(
                GameMediaKind.PromotionalScreenshot,
                MediaNetworkOperation.PersistentDownload,
                trigger,
                ct).ConfigureAwait(false);
            return true;
        }
        catch (MediaPolicyDeniedException)
        {
            return false;
        }
    }

    private async Task<bool> CanQueryMediaAsync(GameMediaKind kind, MediaRequestTrigger trigger, CancellationToken ct)
    {
        if (_mediaPolicy is null) return true;
        try
        {
            await _mediaPolicy.EnsureAllowedAsync(kind, MediaNetworkOperation.CatalogQuery, trigger, ct).ConfigureAwait(false);
            return true;
        }
        catch (MediaPolicyDeniedException)
        {
            return false;
        }
    }

    private async Task TryCollectUnreferencedAsync(CancellationToken ct)
    {
        try
        {
            if (_acquireStoreGate is not null)
            {
                await using var lease = await _acquireStoreGate(ct).ConfigureAwait(false);
                await _imageStore.CollectUnreferencedAsync(_store, gracePeriod: null, ct).ConfigureAwait(false);
            }
            else
            {
                await _imageStore.CollectUnreferencedAsync(_store, gracePeriod: null, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("IGDB metadata image cleanup deferred: {0}", error.Message);
        }
    }

    private static bool NeedsCover(Game game, GameMetadataSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(game.CoverPath) && File.Exists(game.CoverPath)) return false;
        if (snapshot.Images.TryGetValue(MetadataImageRole.Cover, out var media) && File.Exists(media.LocalPath)) return false;
        if (game.HasSteamCopy) return false;
        return !game.SourceCopies.Any(copy => !copy.IsRetired && GameArtworkResolver.StoreCover(copy) is not null);
    }

    private static bool NeedsBackground(Game game, GameMetadataSnapshot snapshot)
    {
        if (snapshot.Images.TryGetValue(MetadataImageRole.Background, out var media) && File.Exists(media.LocalPath)) return false;
        if (game.HasSteamCopy) return false;
        return !game.SourceCopies.Any(copy => !copy.IsRetired && GameArtworkResolver.StoreBackground(copy) is not null);
    }

    private static bool NeedsIcon(Game game, GameMetadataSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(game.CoverPath) && File.Exists(game.CoverPath)) return false;
        if (snapshot.Images.TryGetValue(MetadataImageRole.Icon, out var media) && File.Exists(media.LocalPath)) return false;
        return !game.SourceCopies.Any(copy => !copy.IsRetired && !string.IsNullOrWhiteSpace(copy.IconUrl));
    }

    private static bool NeedsCoreFields(GameMetadataSnapshot snapshot)
    {
        foreach (var field in CoreFields)
        {
            if (string.IsNullOrWhiteSpace(snapshot.GetValue(field)))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<string> CollectTitleCandidates(Game game, GameCopy? selectedCopy)
    {
        var result = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var trimmed = value.Trim();
            if (seen.Add(trimmed)) result.Add(trimmed);
        }

        if (selectedCopy is { IsRetired: false } && selectedCopy.GameId == game.Id)
            Add(selectedCopy.SourceTitle);
        Add(game.Title);
        foreach (var copy in game.SourceCopies)
        {
            if (!copy.IsRetired) Add(copy.SourceTitle);
        }
        return result;
    }

    private static string SimilarGamesPreferenceKey(long gameId) =>
        SimilarGamesPreferencePrefix + gameId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public void Dispose()
    {
        foreach (var gate in _gameLocks.Values) gate.Dispose();
        _gameLocks.Clear();
        if (_ownsProvider) _provider.Dispose();
        if (_ownsImageStore) _imageStore.Dispose();
    }
}
