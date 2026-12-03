using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Metadata;
using System.Globalization;
using System.Net.Http;

namespace LaunchLess.Desktop.Services.Media;

public enum MediaGalleryLoadState { Ready, Empty, NoConfirmedSource, NetworkRestricted, RecoverableError }

public sealed record MediaGalleryLoadResult(IReadOnlyList<GameMediaEntry> Entries, MediaGalleryLoadState State)
{
    internal Game? UpdatedArtworkGame { get; init; }
}

public sealed class MediaGalleryNavigation(int count, int initialIndex = 0)
{
    public int Count { get; } = Math.Max(0, count);
    public int Index { get; private set; } = count <= 0 ? 0 : Math.Clamp(initialIndex, 0, count - 1);
    public bool CanMovePrevious => Index > 0;
    public bool CanMoveNext => Count > 0 && Index < Count - 1;

    public bool MovePrevious()
    {
        if (!CanMovePrevious) return false;
        Index--;
        return true;
    }

    public bool MoveNext()
    {
        if (!CanMoveNext) return false;
        Index++;
        return true;
    }
}

public sealed class MediaGallerySelectionGate : IDisposable
{
    private CancellationTokenSource? _active;
    private long? _gameId;
    private int _generation;

    public CancellationToken Begin(long gameId, CancellationToken lifetime = default)
    {
        Cancel();
        _gameId = gameId;
        _generation++;
        _active = lifetime.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime)
            : new CancellationTokenSource();
        return _active.Token;
    }

    public bool IsCurrent(long gameId, CancellationToken token) =>
        _gameId == gameId && _active is not null && _generation > 0
        && _active.Token == token && !token.IsCancellationRequested;

    public void Complete(CancellationToken token)
    {
        if (_active is null || _active.Token != token) return;
        _active.Dispose();
        _active = null;
        _gameId = null;
    }

    public void Cancel()
    {
        _generation++;
        _gameId = null;
        _active?.Cancel();
        _active?.Dispose();
        _active = null;
    }

    public void Dispose() => Cancel();
}

public sealed class MediaGalleryService : IDisposable
{
    private const int InitialProviderLimit = 6;
    private const string IncompleteGalleryPreferencePrefix = "media.gallery.incomplete.";
    private readonly LibraryStore _store;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _incompleteGames = new();
    private readonly MediaPolicyService _policy;
    private readonly MediaWorkQueue _jobs;
    private readonly MediaCatalogService _catalog;
    private readonly SteamStoreScreenshotProvider _steam;
    private readonly IgdbMetadataProvider _igdb;
    private readonly Lazy<EpicStoreScreenshotProvider> _epic;
    private readonly BattleNetScreenshotProvider _battleNet = new();
    private readonly XboxStoreMediaProvider _xbox;
    private readonly IGameMediaProvider _igdbVideos;
    private readonly SteamStoreAppSearchService _steamSearch = new();
    private readonly GogArtworkClient _gogArtwork = new();
    private readonly Func<string, CancellationToken, Task<uint?>>? _steamTitleSearch;
    private readonly Func<string, CancellationToken, Task<GogProductArtwork?>>? _gogArtworkLookup;
    private readonly Func<HttpMessageHandler>? _downloadHandler;
    private readonly Lazy<GameTitleLogos> _titleLogos;
    private readonly Lazy<SteamAddGameLookupService> _steamArtwork;

    public MediaGalleryService(LibraryStore store, MediaPolicyService policy, MediaWorkQueue jobs,
        SteamStoreScreenshotProvider steam, IgdbMetadataProvider igdb)
        : this(store, policy, jobs, steam, igdb, null, null, null) { }

    // Checks replace the Steam title search and the image transfers, which otherwise reach the network on their own.
    internal MediaGalleryService(LibraryStore store, MediaPolicyService policy, MediaWorkQueue jobs,
        SteamStoreScreenshotProvider steam, IgdbMetadataProvider igdb, EpicStoreScreenshotProvider? epic,
        Func<string, CancellationToken, Task<uint?>>? steamTitleSearch, Func<HttpMessageHandler>? downloadHandler,
        Func<string, CancellationToken, Task<GogProductArtwork?>>? gogArtworkLookup = null,
        SteamAddGameLookupService? steamArtwork = null, XboxStoreMediaProvider? xbox = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _xbox = xbox ?? new XboxStoreMediaProvider();
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _steam = steam ?? throw new ArgumentNullException(nameof(steam));
        _igdb = igdb ?? throw new ArgumentNullException(nameof(igdb));
        // Only created when a caller asks for Epic's store images (Console), never for the desktop gallery.
        _epic = epic is null ? new Lazy<EpicStoreScreenshotProvider>(() => new EpicStoreScreenshotProvider()) : new Lazy<EpicStoreScreenshotProvider>(epic);
        _steamTitleSearch = steamTitleSearch;
        _gogArtworkLookup = gogArtworkLookup;
        _downloadHandler = downloadHandler;
        _catalog = new MediaCatalogService(store, policy, jobs);
        _igdbVideos = new IgdbGameVideoProvider(_igdb);
        // Only created when a screen asks for a title logo.
        _titleLogos = new Lazy<GameTitleLogos>(() => new GameTitleLogos(_store, _policy,
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!, "Media", "Logos"),
            FindSteamAppIdForTitleLogoAsync, _downloadHandler?.Invoke()));
        _steamArtwork = new Lazy<SteamAddGameLookupService>(() => steamArtwork
            ?? new SteamAddGameLookupService(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!));
    }

    public string? GetCachedTitleLogoPath(Game game) => _titleLogos.Value.TryGetCached(game);

    internal bool IsTitleLogoKnownAbsent(Game game) => _titleLogos.Value.IsKnownAbsent(game);

    // The title logo of a game on disk: Steam's, for the game or for the Steam game of the same name, fetched when the images
    // policy allows it. Null when it has none.
    public Task<string?> FindTitleLogoAsync(Game game, CancellationToken cancellationToken = default) =>
        _titleLogos.Value.FindAsync(game, cancellationToken);

    internal Task<string?> ResolveSteamArtworkAsync(Game game, GameCopy? copy, CancellationToken cancellationToken) =>
        _catalog.ResolveSteamTitleSourceAsync(game, copy, GameMediaKind.PromotionalScreenshot,
            MediaRequestTrigger.Selection, FindSteamAppIdByTitleAsync, cancellationToken);

    internal static bool NeedsUserAddedSteamArtwork(Game game) => game.IsUserAdded
        && ((!File.Exists(game.CoverPath) && !File.Exists(game.MetadataCoverPath))
            || !File.Exists(game.MetadataBackgroundPath) || !File.Exists(game.MetadataLogoPath));

    internal async Task<Game> EnsureUserAddedSteamArtworkAsync(Game game, GameCopy? copy, CancellationToken cancellationToken)
    {
        if (!NeedsUserAddedSteamArtwork(game)) return game;
        var cover = !File.Exists(game.CoverPath) && !File.Exists(game.MetadataCoverPath);
        var background = !File.Exists(game.MetadataBackgroundPath);
        var logo = !File.Exists(game.MetadataLogoPath);
        const GameMediaKind kind = GameMediaKind.PromotionalScreenshot;
        const MediaRequestTrigger trigger = MediaRequestTrigger.Selection;
        await _policy.EnsureAllowedAsync(kind, MediaNetworkOperation.PersistentDownload, trigger, cancellationToken);
        var productId = await ResolveSteamArtworkAsync(game, copy, cancellationToken);
        if (!uint.TryParse(productId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0) return game;

        var ticket = await _jobs.EnqueueAsync($"Steam · {game.Title}", kind, MediaNetworkOperation.PersistentDownload,
            trigger, MediaWorkClass.ImageTransfer,
            (_, token) => _steamArtwork.Value.FetchArtworkAsync(appId, cover, background, logo, token), cancellationToken);
        var artwork = await ticket.Completion;
        if (!artwork.HasArtwork) return game;
        await _store.SaveSteamMetadataMediaAsync(game.Id, artwork, cancellationToken);
        var sources = await _store.GetMediaSourcesAsync(game.Id, cancellationToken);
        if (!sources.Any(source => source.Provider == "Steam" && source.ExternalProductId == productId)) return game;
        var snapshot = await _store.GetMetadataSnapshotAsync(game.Id, cancellationToken);
        var updated = game with
        {
            MediaSteamAppId = productId,
            MetadataCoverPath = snapshot.Images.GetValueOrDefault(MetadataImageRole.Cover)?.LocalPath,
            MetadataBackgroundPath = snapshot.Images.GetValueOrDefault(MetadataImageRole.Background)?.LocalPath,
            MetadataLogoPath = snapshot.Images.GetValueOrDefault(MetadataImageRole.Logo)?.LocalPath,
            MetadataBackgroundPresentation = snapshot.Images.GetValueOrDefault(MetadataImageRole.Background)?.Presentation
                ?? MetadataImagePresentation.Standard
        };
        return updated == game ? game : updated;
    }

    internal async Task<string?> ResolveGogArtworkAsync(GameCopy copy, CancellationToken cancellationToken)
    {
        if (copy is not { Store: "GOG", IsRetired: false } || GameArtworkResolver.StoreCover(copy) is not null)
            return null;
        await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot,
            MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, cancellationToken);
        Task<GogProductArtwork?> FetchAsync(CancellationToken token) =>
            _gogArtworkLookup?.Invoke(copy.ExternalId, token) ?? _gogArtwork.FetchArtworkAsync(copy.ExternalId, token);
        var ticket = await _jobs.EnqueueAsync($"GOG · {copy.SourceTitle}", GameMediaKind.PromotionalScreenshot,
            MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, MediaWorkClass.ProviderQuery,
            (_, token) => FetchAsync(token), cancellationToken);
        var artwork = await ticket.Completion;
        if (artwork is null || (artwork.CoverUrl is null && artwork.BackgroundUrl is null)) return null;
        await _store.SaveStoreArtworkUrlsAsync(copy.Id, "GOG", copy.ExternalId,
            artwork.CoverUrl, artwork.BackgroundUrl, cancellationToken);
        return artwork.CoverUrl;
    }

    // The sources whose official images belong in the Console home strip; manual and personal files do not.
    public static bool IsPromotionalProvider(string provider) =>
        provider is "Steam" or "IGDB" or EpicStoreScreenshotProvider.ProviderName or BattleNetScreenshotProvider.ProviderName
            or XboxStoreMediaProvider.ProviderName;

    public async Task<IReadOnlyList<MediaCandidate>> GetIgdbTrailerCandidatesAsync(long gameId, long? copyId,
        MediaRequestTrigger trigger, CancellationToken cancellationToken = default)
    {
        var context = await _catalog.CaptureQueryAsync(gameId, copyId, "IGDB", cancellationToken);
        return await _catalog.FindCandidatesAsync(context, _igdbVideos, GameMediaKind.Trailer, trigger, cancellationToken);
    }

    public async Task<MediaGalleryLoadResult> GetCachedAsync(long gameId, CancellationToken cancellationToken = default)
    {
        var entries = await GetGameEntriesAsync(gameId, cancellationToken);
        return new MediaGalleryLoadResult(entries, entries.Count == 0 ? MediaGalleryLoadState.Empty : MediaGalleryLoadState.Ready);
    }

    public async Task<string> GetThumbnailPathAsync(MediaAsset asset, int maximumDimension, CancellationToken cancellationToken = default)
    {
        var storage = await MediaStorageSettings.CreateStoreAsync(_store, cancellationToken, _jobs);
        return await storage.GetThumbnailAsync(asset, maximumDimension, cancellationToken);
    }

    // includeEpicStore: also try the Epic Games Store page of a confirmed Epic copy (used by Console; the desktop gallery leaves it off).
    public async Task<MediaGalleryLoadResult> LoadAsync(Game game, GameCopy? selectedCopy, MediaRequestTrigger trigger,
        CancellationToken cancellationToken = default, Func<MediaGalleryLoadResult, Task>? updated = null,
        bool includeEpicStore = false, bool preferSteam = false)
    {
        ArgumentNullException.ThrowIfNull(game);
        var xboxCopy = selectedCopy is { Store: "Xbox", IsRetired: false } ? selectedCopy
            : selectedCopy is null ? game.SourceCopies.FirstOrDefault(copy => copy is { Store: "Xbox", IsRetired: false }) : null;
        var xboxIdentity = xboxCopy is null ? null : XboxStoreMediaProvider.CatalogIdentity(xboxCopy.CatalogItemId, xboxCopy.ExternalId);
        var xboxArtworkMissing = xboxIdentity is not null && xboxCopy is not null
            && (string.IsNullOrWhiteSpace(GameArtworkResolver.StoreCover(xboxCopy))
                || string.IsNullOrWhiteSpace(GameArtworkResolver.StoreBackground(xboxCopy)));
        Game? updatedArtwork = null;
        MediaGalleryLoadResult Result(IReadOnlyList<GameMediaEntry> entries, MediaGalleryLoadState state) =>
            new(entries, state) { UpdatedArtworkGame = updatedArtwork };
        var existing = await GetGameEntriesAsync(game.Id, cancellationToken);
        var hasIncompleteDownload = _incompleteGames.ContainsKey(game.Id)
            || await _store.GetPreferenceAsync(IncompleteGalleryKey(game.Id), cancellationToken) == "1";
        var readyPromotional = existing.Where(entry =>
            entry.Asset.Kind == GameMediaKind.PromotionalScreenshot
            && entry.Asset.Availability == MediaAvailability.LocalReady
            && (xboxIdentity is not null ? entry.Link.Provider == XboxStoreMediaProvider.ProviderName
                && entry.Link.GameCopyId == xboxCopy?.Id && entry.Link.ExternalProductId == xboxIdentity
                : !((preferSteam && game.CanUseSteamMediaFallback) || game.IsUserAdded) || entry.Link.Provider == "Steam")).ToArray();
        var canUseCached = trigger == MediaRequestTrigger.Selection && readyPromotional.Length > 0
            && (!hasIncompleteDownload || readyPromotional.Length >= InitialProviderLimit);
        if (canUseCached && !xboxArtworkMissing) return Result(existing, MediaGalleryLoadState.Ready);
        MediaQueryContext? context = null;
        IGameMediaProvider? provider = null;
        IReadOnlyList<MediaCandidate> candidates = Array.Empty<MediaCandidate>();
        var hadConfirmedSource = false;
        var providerFailed = false;

        if (xboxCopy is not null && xboxIdentity is not null)
        {
            try
            {
                var xboxContext = await _catalog.CaptureQueryAsync(game.Id, xboxCopy.Id, XboxStoreMediaProvider.ProviderName, cancellationToken);
                if (xboxContext.ExternalProductId == xboxIdentity)
                {
                    context = xboxContext;
                    provider = _xbox;
                    hadConfirmedSource = true;
                    candidates = await _catalog.FindCandidatesAsync(xboxContext, _xbox, GameMediaKind.PromotionalScreenshot, trigger, cancellationToken);
                    if (xboxArtworkMissing && _xbox.GetCachedMedia(xboxIdentity) is { } media)
                    {
                        var cover = string.IsNullOrWhiteSpace(GameArtworkResolver.StoreCover(xboxCopy)) ? media.CoverUrl : null;
                        var background = string.IsNullOrWhiteSpace(GameArtworkResolver.StoreBackground(xboxCopy)) ? media.BackgroundUrl : null;
                        if (await _store.FillXboxStoreArtworkAsync(xboxContext, cover, background, cancellationToken) is { } stored
                            && (stored.CoverUrl != xboxCopy.CoverUrl || stored.BackgroundUrl != xboxCopy.BackgroundUrl))
                        {
                            GameCopy Update(GameCopy copy) => copy.Id == xboxCopy.Id
                                ? copy with { CoverUrl = stored.CoverUrl, BackgroundUrl = stored.BackgroundUrl } : copy;
                            updatedArtwork = game with
                            {
                                AvailableCopies = game.Copies.Select(Update).ToArray(),
                                AllCopies = game.SourceCopies.Select(Update).ToArray()
                            };
                        }
                    }
                    if (canUseCached) return Result(existing, MediaGalleryLoadState.Ready);
                }
            }
            catch (MediaPolicyDeniedException)
            {
                return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.NetworkRestricted);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { providerFailed = true; }
        }

        if (selectedCopy is { Store: "Steam", IsRetired: false })
        {
            try
            {
                context = await _catalog.CaptureQueryAsync(game.Id, selectedCopy.Id, "Steam", cancellationToken);
                hadConfirmedSource = true;
                provider = _steam;
                candidates = await _catalog.FindCandidatesAsync(context, provider, GameMediaKind.PromotionalScreenshot, trigger, cancellationToken);
            }
            catch (MediaPolicyDeniedException)
            {
                return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.NetworkRestricted);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { providerFailed = true; }
        }

        var battleNetCopy = selectedCopy ?? game.SourceCopies.FirstOrDefault(copy =>
            copy is { Store: "BattleNet", IsRetired: false } && BattleNetArtwork.Find(copy.ExternalId)?.Screenshots.Count > 0);
        if (candidates.Count == 0 && selectedCopy?.Store != "Steam")
        {
            try
            {
                await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot,
                    MediaNetworkOperation.CatalogQuery, trigger, cancellationToken);
                var steamCopy = game.SourceCopies.FirstOrDefault(copy => copy is { Store: "Steam", IsRetired: false });
                var titleCopy = selectedCopy ?? battleNetCopy ?? game.Copies.FirstOrDefault(copy => !copy.IsRetired);
                if (steamCopy is not null || await _catalog.ResolveSteamTitleSourceAsync(game, titleCopy,
                    GameMediaKind.PromotionalScreenshot, trigger, FindSteamAppIdByTitleAsync, cancellationToken) is not null)
                {
                    context = await _catalog.CaptureQueryAsync(game.Id, steamCopy?.Id, "Steam", cancellationToken);
                    hadConfirmedSource = true;
                    provider = _steam;
                    candidates = await _catalog.FindCandidatesAsync(context, provider, GameMediaKind.PromotionalScreenshot, trigger, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (MediaPolicyDeniedException)
            {
                return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.NetworkRestricted);
            }
            catch (InvalidOperationException) when (includeEpicStore || battleNetCopy?.Store == "BattleNet") { }
            catch (Exception) { providerFailed = true; }
        }

        if (candidates.Count == 0 && battleNetCopy is { Store: "BattleNet", IsRetired: false } && BattleNetArtwork.Find(battleNetCopy.ExternalId)?.Screenshots.Count > 0)
        {
            try
            {
                context = await _catalog.CaptureQueryAsync(game.Id, battleNetCopy.Id, BattleNetScreenshotProvider.ProviderName, cancellationToken);
                hadConfirmedSource = true;
                provider = _battleNet;
                candidates = await _catalog.FindCandidatesAsync(context, provider, GameMediaKind.PromotionalScreenshot, trigger, cancellationToken);
            }
            catch (MediaPolicyDeniedException)
            {
                return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.NetworkRestricted);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { providerFailed = true; }
        }

        // A confirmed Epic copy identifies its store page by itself: no title search is needed to find its images.
        if (candidates.Count == 0 && includeEpicStore)
        {
            try
            {
                var epic = _epic.Value;
                var epicCopyId = selectedCopy is { Store: "Epic", IsRetired: false } ? selectedCopy.Id : (long?)null;
                var epicContext = await _catalog.CaptureQueryAsync(game.Id, epicCopyId, EpicStoreScreenshotProvider.ProviderName, cancellationToken);
                context = epicContext;
                hadConfirmedSource = true;
                provider = epic;
                candidates = await _catalog.FindCandidatesAsync(epicContext, epic, GameMediaKind.PromotionalScreenshot, trigger, cancellationToken);
            }
            catch (MediaPolicyDeniedException)
            {
                return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.NetworkRestricted);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (InvalidOperationException) { }
            catch (Exception) { providerFailed = true; }
        }

        if (candidates.Count == 0)
        {
            try
            {
                context = await _catalog.CaptureQueryAsync(game.Id, null, "IGDB", cancellationToken);
                hadConfirmedSource = true;
                provider = _igdb;
                candidates = await _catalog.FindCandidatesAsync(context, provider, GameMediaKind.PromotionalScreenshot, trigger, cancellationToken);
            }
            catch (MediaPolicyDeniedException)
            {
                return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.NetworkRestricted);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (InvalidOperationException) { }
            catch (Exception) { providerFailed = true; }
        }

        if (context is null || provider is null)
            return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready
                : providerFailed ? MediaGalleryLoadState.RecoverableError : MediaGalleryLoadState.NoConfirmedSource);
        if (candidates.Count == 0)
            return Result(existing, existing.Count > 0 ? MediaGalleryLoadState.Ready
                : providerFailed ? MediaGalleryLoadState.RecoverableError
                : hadConfirmedSource ? MediaGalleryLoadState.Empty : MediaGalleryLoadState.NoConfirmedSource);

        try
        {
            if (updated is not null) await updated(Result(existing, MediaGalleryLoadState.Ready));
            await StoreCandidatesAsync(context, provider, candidates.Take(InitialProviderLimit), trigger, existing, cancellationToken, updated);
        }
        catch (MediaPolicyDeniedException)
        {
            var refreshed = await GetGameEntriesAsync(game.Id, cancellationToken);
            return Result(refreshed, refreshed.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.NetworkRestricted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            var refreshed = await GetGameEntriesAsync(game.Id, cancellationToken);
            return Result(refreshed, refreshed.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.RecoverableError);
        }

        var loaded = await GetGameEntriesAsync(game.Id, cancellationToken);
        return Result(loaded, loaded.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.Empty);
    }

    public async Task<MediaGalleryLoadResult> AddLocalFilesAsync(long gameId, IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) return await GetCachedAsync(gameId, cancellationToken);
        await _catalog.SetSourceAsync(gameId, "Manual", "local-files", cancellationToken);
        var context = await _catalog.CaptureQueryAsync(gameId, null, "Manual", cancellationToken);
        var storage = await MediaStorageSettings.CreateStoreAsync(_store, cancellationToken, _jobs);
        var existing = await GetGameEntriesAsync(gameId, cancellationToken);
        var sortOrder = existing.Count == 0 ? 0 : existing.Max(entry => entry.Link.SortOrder) + 1;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = await storage.ImportLocalAsync(path, GameMediaKind.PromotionalScreenshot,
                MediaStorageKind.ExternalReference, cancellationToken);
            var candidate = new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Manual", context.ExternalProductId,
                null, null, sortOrder++);
            await _catalog.SaveAsync(context, asset, candidate, pinned: true, cancellationToken);
        }
        var saved = await GetGameEntriesAsync(gameId, cancellationToken);
        return new MediaGalleryLoadResult(saved, saved.Count > 0 ? MediaGalleryLoadState.Ready : MediaGalleryLoadState.Empty);
    }

    private async Task StoreCandidatesAsync(MediaQueryContext context, IGameMediaProvider provider,
        IEnumerable<MediaCandidate> candidates, MediaRequestTrigger trigger, IReadOnlyList<GameMediaEntry> existing,
        CancellationToken cancellationToken, Func<MediaGalleryLoadResult, Task>? updated = null)
    {
        var reusedStorage = await MediaStorageSettings.CreateStoreAsync(_store, cancellationToken, _jobs);
        MediaDownloadService Transfer(string providerName, IEnumerable<string> hosts, Func<Uri, bool> uriPolicy) =>
            _downloadHandler is null
                ? new MediaDownloadService(reusedStorage, _policy, providerName, hosts, uriPolicy, _jobs)
                : new MediaDownloadService(reusedStorage, _policy, providerName, hosts, uriPolicy, _downloadHandler(), _jobs);
        using var transfer = provider switch
        {
            SteamStoreScreenshotProvider => Transfer("Steam",
                SteamStoreScreenshotProvider.ScreenshotHosts, SteamStoreScreenshotProvider.IsApprovedScreenshotUri),
            IgdbMetadataProvider => Transfer("IGDB",
                ["images.igdb.com"], uri => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
                    && uri.Port == 443 && uri.IdnHost.Equals("images.igdb.com", StringComparison.OrdinalIgnoreCase)),
            EpicStoreScreenshotProvider => Transfer(EpicStoreScreenshotProvider.ProviderName,
                EpicStoreScreenshotProvider.ApprovedImageHosts, EpicStoreScreenshotProvider.IsApprovedImageUri),
            BattleNetScreenshotProvider => Transfer(BattleNetScreenshotProvider.ProviderName,
                BattleNetScreenshotProvider.ImageHosts, BattleNetScreenshotProvider.IsApprovedImageUri),
            XboxStoreMediaProvider => Transfer(XboxStoreMediaProvider.ProviderName,
                [XboxStoreMediaProvider.ImageHost], XboxStoreMediaProvider.IsApprovedImageUri),
            _ => throw new InvalidOperationException("No hay un servicio de descarga para el proveedor de la galería.")
        };

        var candidateList = candidates.ToArray();
        var knownEntries = existing.ToList();
        var storedIds = knownEntries.Where(entry => entry.Link.Provider == context.Provider
                && entry.Link.ExternalProductId == context.ExternalProductId
                && entry.Asset.Availability == MediaAvailability.LocalReady)
            .Select(entry => entry.Link.ProviderMediaId).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);

        var hasPending = candidateList.Any(candidate => candidate.ProviderMediaId is null || !storedIds.Contains(candidate.ProviderMediaId));
        if (hasPending)
            _incompleteGames[context.GameId] = 1;

        var completedAll = false;
        var savedAny = storedIds.Count > 0;
        Exception? steamImageError = null;
        try
        {
            foreach (var candidate in candidateList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate.ProviderMediaId is { } mediaId && storedIds.Contains(mediaId)) continue;
                MediaAsset asset;
                try { asset = await transfer.PrepareAsync(candidate, trigger, cancellationToken); }
                catch (Exception error) when (provider is SteamStoreScreenshotProvider && !cancellationToken.IsCancellationRequested
                    && error is HttpRequestException or InvalidDataException or NotSupportedException or TaskCanceledException)
                {
                    steamImageError ??= error;
                    continue;
                }
                var duplicate = knownEntries.FirstOrDefault(entry => entry.Asset.Kind == asset.Kind
                    && entry.Asset.Availability == MediaAvailability.LocalReady
                    && !string.IsNullOrWhiteSpace(asset.ContentHash)
                    && string.Equals(entry.Asset.ContentHash, asset.ContentHash, StringComparison.OrdinalIgnoreCase));
                var assetToLink = duplicate?.Asset ?? asset;
                var linkId = duplicate is not null
                    ? await _catalog.LinkExistingMediaAsync(context, duplicate.Asset.Id, candidate, pinned: false, cancellationToken)
                    : await _catalog.SaveAsync(context, asset, candidate, pinned: false, cancellationToken);
                knownEntries.Add(new GameMediaEntry(new GameMediaLink(linkId, context.GameId, context.GameCopyId,
                    assetToLink.Id, context.Provider, context.ExternalProductId, candidate.ProviderMediaId,
                    candidate.SortOrder, false, context.AssociationRevision), assetToLink));
                if (candidate.ProviderMediaId is { } savedId) storedIds.Add(savedId);
                savedAny = true;
                if (updated is not null)
                    await updated(new MediaGalleryLoadResult(await GetGameEntriesAsync(context.GameId, cancellationToken), MediaGalleryLoadState.Ready));
            }
            if (steamImageError is not null && storedIds.Count == 0)
                throw new InvalidDataException("No se pudieron descargar las capturas de Steam.", steamImageError);
            completedAll = steamImageError is null;
        }
        finally
        {
            if (completedAll)
            {
                _incompleteGames.TryRemove(context.GameId, out _);
                try { await _store.DeletePreferencesAsync([IncompleteGalleryKey(context.GameId)], CancellationToken.None); }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MediaGalleryService", "MediaGalleryService suppressed exception", diagnosticError); }
            }
            else if (savedAny && hasPending)
            {
                // Persist an incomplete marker so interrupted or partially failed batches resume on the next selection.
                _incompleteGames[context.GameId] = 1;
                try { await _store.SetPreferenceAsync(IncompleteGalleryKey(context.GameId), "1", CancellationToken.None); }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MediaGalleryService", "MediaGalleryService suppressed exception", diagnosticError); }
            }
            else
            {
                _incompleteGames.TryRemove(context.GameId, out _);
            }
        }
    }

    private static string IncompleteGalleryKey(long gameId) =>
        IncompleteGalleryPreferencePrefix + gameId.ToString(CultureInfo.InvariantCulture);

    private Task<uint?> FindSteamAppIdByTitleAsync(string title, CancellationToken cancellationToken) =>
        _steamTitleSearch?.Invoke(title, cancellationToken) ?? _steamSearch.FindAppIdByTitlesAsync([title], cancellationToken);

    private Task<uint?> FindSteamAppIdForTitleLogoAsync(string title, CancellationToken cancellationToken) =>
        _steamTitleSearch?.Invoke(title, cancellationToken) ?? _steamSearch.FindAppIdByTitlesAsync([title], cancellationToken);

    private async Task<IReadOnlyList<GameMediaEntry>> GetGameEntriesAsync(long gameId, CancellationToken cancellationToken)
    {
        var entries = await _catalog.GetPageAsync(gameId, 0, 101, cancellationToken);
        return entries.Where(entry => entry.Asset.Kind is GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
            .OrderByDescending(entry => entry.Link.IsPinned)
            .ThenBy(entry => entry.Asset.Kind == GameMediaKind.PersonalScreenshot ? 0 : 1)
            .ThenByDescending(entry => entry.Asset.FileCreatedAtUtc ?? entry.Asset.FileModifiedAtUtc ?? entry.Asset.CreatedAtUtc)
            .ThenBy(entry => entry.Link.SortOrder)
            .ThenBy(entry => entry.Link.Id)
            .ToArray();
    }

    public void Dispose()
    {
        _steam.Dispose();
        _steamSearch.Dispose();
        _gogArtwork.Dispose();
        _xbox.Dispose();
        _igdb.Dispose();
        if (_epic.IsValueCreated) _epic.Value.Dispose();
        if (_titleLogos.IsValueCreated) _titleLogos.Value.Dispose();
        if (_steamArtwork.IsValueCreated) _steamArtwork.Value.Dispose();
    }

    private sealed class IgdbGameVideoProvider(IgdbMetadataProvider provider) : IGameMediaProvider
    {
        public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context,
            CancellationToken cancellationToken) => provider.FindVideoCandidatesAsync(context, cancellationToken);
    }
}
