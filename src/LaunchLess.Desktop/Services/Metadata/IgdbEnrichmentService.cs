using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Media;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace LaunchLess.Desktop.Services.Metadata;

public readonly record struct IgdbGameEnrichmentOutcome(
    bool Updated,
    bool ImagesUpdated,
    string? MatchedExternalId = null,
    string? FailureReason = null)
{
    public static IgdbGameEnrichmentOutcome None => new(false, false);
}

public sealed record IgdbBatchEnrichmentReport(
    int Processed,
    int Updated,
    int ImagesUpdated,
    int SkippedHasSteamInfo,
    int NotMatched,
    int Failed,
    bool StoppedEarly = false);

public sealed class IgdbEnrichmentService : IDisposable
{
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
    private readonly IgdbMetadataProvider _provider;
    private readonly MetadataImageStore _imageStore;
    private readonly IgdbCredentialStore _credentials;
    private readonly LibraryOperationGate? _operationGate;
    private readonly MediaPolicyService? _mediaPolicy;
    private readonly bool _ownsProvider;
    private readonly bool _ownsImageStore;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gameLocks = new();

    public IgdbEnrichmentService(
        LibraryStore store,
        IgdbMetadataProvider provider,
        MetadataImageStore imageStore,
        IgdbCredentialStore credentials,
        LibraryOperationGate? operationGate = null,
        MediaPolicyService? mediaPolicy = null,
        bool ownsProvider = false,
        bool ownsImageStore = false)
    {
        _store = store;
        _provider = provider;
        _imageStore = imageStore;
        _credentials = credentials;
        _operationGate = operationGate;
        _mediaPolicy = mediaPolicy;
        _ownsProvider = ownsProvider;
        _ownsImageStore = ownsImageStore;
    }

    public void ResetAccessToken() => _provider.ResetAccessToken();

    public Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default) =>
        _credentials.HasCredentialsAsync(cancellationToken);

    public async Task<IgdbGameEnrichmentOutcome> EnsureIgdbMetadataForGameAsync(
        Game game,
        GameCopy? selectedCopy = null,
        GameMetadataSnapshot? currentSnapshot = null,
        bool forceRetry = false,
        MediaRequestTrigger trigger = MediaRequestTrigger.Selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!await _credentials.HasCredentialsAsync(cancellationToken))
            return IgdbGameEnrichmentOutcome.None;

        var gate = _gameLocks.GetOrAdd(game.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (await _store.HasSteamStoreInfoAsync(game.Id, cancellationToken))
                return IgdbGameEnrichmentOutcome.None;

            var snapshot = currentSnapshot ?? await _store.GetMetadataSnapshotAsync(game.Id, cancellationToken);
            var associatedId = string.Equals(snapshot.AssociatedProvider, "IGDB", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(snapshot.AssociatedExternalId)
                ? snapshot.AssociatedExternalId
                : null;

            var needsCover = NeedsCover(game, snapshot);
            var needsBackground = NeedsBackground(game, snapshot);
            var needsIcon = NeedsIcon(game, snapshot);
            var needsFields = NeedsCoreFields(snapshot);
            var needsAssociation = associatedId is null;
            if (!needsCover && !needsBackground && !needsIcon && !needsFields && !needsAssociation)
                return IgdbGameEnrichmentOutcome.None;

            var titles = CollectTitleCandidates(game, selectedCopy);
            var matchKey = titles.Count > 0 ? SteamStoreAppSearchService.NormalizeTitle(IgdbMetadataProvider.CleanSearchTitle(titles[0])) : null;
            if (!forceRetry && !await _store.IsIgdbEnrichmentDueAsync(game.Id, associatedId, matchKey, cancellationToken))
                return IgdbGameEnrichmentOutcome.None;

            return await EnrichCoreAsync(
                game.Id,
                titles,
                game.Platform,
                associatedId,
                matchKey,
                needsCover,
                needsBackground,
                needsIcon,
                trigger,
                cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IgdbBatchEnrichmentReport> EnrichLibraryMetadataAsync(
        int batchSize = 8,
        CancellationToken cancellationToken = default)
    {
        if (!await _credentials.HasCredentialsAsync(cancellationToken))
            return new IgdbBatchEnrichmentReport(0, 0, 0, 0, 0, 0);

        var targets = await _store.GetIgdbEnrichmentTargetsAsync(batchSize, cancellationToken);
        if (targets.Count == 0)
            return new IgdbBatchEnrichmentReport(0, 0, 0, 0, 0, 0);

        int processed = 0, updated = 0, imagesUpdated = 0, notMatched = 0, failed = 0;
        var stoppedEarly = false;

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;
            var gate = _gameLocks.GetOrAdd(target.GameId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (await _store.HasSteamStoreInfoAsync(target.GameId, cancellationToken))
                    continue;

                var titles = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(target.SourceTitle)) titles.Add(target.SourceTitle);
                if (!string.IsNullOrWhiteSpace(target.Title)) titles.Add(target.Title);
                var matchKey = titles.Count > 0 ? SteamStoreAppSearchService.NormalizeTitle(IgdbMetadataProvider.CleanSearchTitle(titles[0])) : null;

                var outcome = await EnrichCoreAsync(
                    target.GameId,
                    titles,
                    target.Platform,
                    target.AssociatedIgdbId,
                    matchKey,
                    target.NeedsCover,
                    target.NeedsBackground,
                    target.NeedsIcon,
                    MediaRequestTrigger.Selection,
                    cancellationToken);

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

        if (imagesUpdated > 0 && !cancellationToken.IsCancellationRequested)
            await TryCollectUnreferencedAsync(cancellationToken);

        return new IgdbBatchEnrichmentReport(processed, updated, imagesUpdated, 0, notMatched, failed, stoppedEarly);
    }

    public async Task<IgdbBatchEnrichmentReport> EnrichGamesWithoutSteamInfoAsync(
        IReadOnlyList<Game> games,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(games);
        if (!await _credentials.HasCredentialsAsync(cancellationToken))
            throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials,
                "Configura el Client ID y el Client Secret de IGDB para buscar en línea.");

        int processed = 0, updated = 0, imagesUpdated = 0, skippedSteam = 0, notMatched = 0, failed = 0;
        var stoppedEarly = false;

        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;
            progress?.Report(LocalizationService.Format("IGDB ({0}/{1}): {2}", processed, games.Count, game.Title));

            if (await _store.HasSteamStoreInfoAsync(game.Id, cancellationToken))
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
                cancellationToken: cancellationToken);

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

        if (imagesUpdated > 0 && !cancellationToken.IsCancellationRequested)
            await TryCollectUnreferencedAsync(cancellationToken);

        return new IgdbBatchEnrichmentReport(processed, updated, imagesUpdated, skippedSteam, notMatched, failed, stoppedEarly);
    }

    private async Task<IgdbGameEnrichmentOutcome> EnrichCoreAsync(
        long gameId,
        IReadOnlyList<string> titles,
        string platform,
        string? associatedIgdbId,
        string? matchKey,
        bool needsCover,
        bool needsBackground,
        bool needsIcon,
        MediaRequestTrigger trigger,
        CancellationToken cancellationToken)
    {
        MetadataCandidate? candidate;
        try
        {
            if (!string.IsNullOrWhiteSpace(associatedIgdbId))
                candidate = await _provider.GetDetailsAsync(associatedIgdbId, cancellationToken);
            else
                candidate = await _provider.FindBestMatchAsync(titles, platform, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MetadataProviderException exception) when (exception.Failure is MetadataProviderFailure.MissingCredentials or MetadataProviderFailure.Authentication)
        {
            return new IgdbGameEnrichmentOutcome(false, false, FailureReason: "Auth");
        }
        catch (MetadataProviderException exception) when (exception.Failure == MetadataProviderFailure.RateLimited)
        {
            return new IgdbGameEnrichmentOutcome(false, false, FailureReason: "RateLimited");
        }
        catch (MetadataProviderException exception) when (exception.Failure == MetadataProviderFailure.NotFound)
        {
            if (!string.IsNullOrWhiteSpace(associatedIgdbId))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IGDB", associatedIgdbId,
                    "NotFound", TimeSpan.FromDays(14), cancellationToken);
            }
            return new IgdbGameEnrichmentOutcome(false, false, FailureReason: "NotFound");
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(associatedIgdbId))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IGDB", associatedIgdbId,
                    "Unavailable", TimeSpan.FromHours(6), cancellationToken);
            }
            else if (!string.IsNullOrWhiteSpace(matchKey))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IgdbMatch", matchKey,
                    "Unavailable", TimeSpan.FromHours(6), cancellationToken);
            }
            return new IgdbGameEnrichmentOutcome(false, false, FailureReason: "Unavailable");
        }

        if (candidate is null)
        {
            if (!string.IsNullOrWhiteSpace(matchKey))
            {
                await _store.RecordStoreMetadataImportAttemptAsync(gameId, "IgdbMatch", matchKey,
                    "NoIgdbMatch", TimeSpan.FromDays(7), cancellationToken);
            }
            return new IgdbGameEnrichmentOutcome(false, false, FailureReason: "NoMatch");
        }

        var prepared = new Dictionary<MetadataImageRole, PreparedMetadataImage>();
        var canDownloadImages = await CanDownloadImagesAsync(trigger, cancellationToken);
        if (canDownloadImages)
        {
            await TryPrepareImageAsync(MetadataImageRole.Cover, needsCover, candidate, prepared, cancellationToken);
            await TryPrepareImageAsync(MetadataImageRole.Background, needsBackground, candidate, prepared, cancellationToken);
            await TryPrepareImageAsync(MetadataImageRole.Icon, needsIcon, candidate, prepared, cancellationToken);
        }

        try
        {
            IgdbAutoSaveResult saved;
            if (_operationGate is not null)
            {
                await using var lease = await _operationGate.EnterAsync(cancellationToken);
                saved = await _store.SaveIgdbAutoEnrichmentAsync(gameId, candidate, prepared, cancellationToken);
            }
            else
            {
                saved = await _store.SaveIgdbAutoEnrichmentAsync(gameId, candidate, prepared, cancellationToken);
            }

            return new IgdbGameEnrichmentOutcome(saved.AnyChanged, saved.ImagesChanged > 0, candidate.ExternalId);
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
        CancellationToken cancellationToken)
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
            prepared[role] = await _imageStore.PrepareAsync(role, edit, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("IGDB automatic {0} download skipped for {1}: {2}", role, candidate.ExternalId, error.Message);
        }
    }

    private async Task<bool> CanDownloadImagesAsync(MediaRequestTrigger trigger, CancellationToken cancellationToken)
    {
        if (_mediaPolicy is null) return true;
        try
        {
            await _mediaPolicy.EnsureAllowedAsync(
                GameMediaKind.PromotionalScreenshot,
                MediaNetworkOperation.PersistentDownload,
                trigger,
                cancellationToken);
            return true;
        }
        catch (MediaPolicyDeniedException)
        {
            return false;
        }
    }

    private async Task TryCollectUnreferencedAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_operationGate is not null)
            {
                await using var lease = await _operationGate.EnterAsync(cancellationToken);
                await _imageStore.CollectUnreferencedAsync(_store, cancellationToken);
            }
            else
            {
                await _imageStore.CollectUnreferencedAsync(_store, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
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

    public void Dispose()
    {
        foreach (var gate in _gameLocks.Values) gate.Dispose();
        _gameLocks.Clear();
        if (_ownsProvider) _provider.Dispose();
        if (_ownsImageStore) _imageStore.Dispose();
    }
}
