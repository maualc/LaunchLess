using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace LauncherLess.Desktop.Services.Media;

public sealed class MediaCatalogService
{
    private readonly LibraryStore store;
    private readonly MediaPolicyService policy;
    private readonly MediaWorkQueue? jobs;

    public MediaCatalogService(LibraryStore store, MediaPolicyService? policy = null, MediaWorkQueue? jobs = null)
    {
        this.store = store;
        this.policy = policy ?? new MediaPolicyService(store);
        this.jobs = jobs;
    }

    private static readonly ConditionalWeakTable<LibraryStore, QueryCoordinator> QueryCoordinators = new();

    public Task<IReadOnlyList<MediaSourceBinding>> GetSourcesAsync(long gameId, CancellationToken cancellationToken = default) =>
        Task.Run(() => store.GetMediaSourcesAsync(gameId, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<GameMediaEntry>> GetPageAsync(long gameId, int offset, int limit, CancellationToken cancellationToken = default) =>
        Task.Run(() => store.GetGameMediaPageAsync(gameId, offset, limit, cancellationToken), cancellationToken);

    public Task<long> SetSourceAsync(long gameId, string provider, string productId, CancellationToken cancellationToken = default) =>
        Task.Run(() => store.SetMediaSourceAsync(gameId, provider, productId, cancellationToken), cancellationToken);

    public Task<MediaQueryContext> CaptureQueryAsync(long gameId, long? copyId, string provider, CancellationToken cancellationToken = default) =>
        Task.Run(() => store.CaptureMediaQueryAsync(gameId, copyId, provider, cancellationToken), cancellationToken);

    internal async Task<string?> ResolveSteamTitleSourceAsync(Game game, GameCopy? copy, GameMediaKind kind,
        MediaRequestTrigger trigger, Func<string, CancellationToken, Task<uint?>> findAppId, CancellationToken cancellationToken)
    {
        var sources = await GetSourcesAsync(game.Id, cancellationToken);
        if (sources.FirstOrDefault(source => source.Provider == "Steam") is { } source)
            return source.ExternalProductId;

        var sourceTitle = copy is { IsRetired: false } ? copy.SourceTitle : null;
        async Task<uint?> FindAsync(CancellationToken token)
        {
            if (game.IsUserAdded && await store.GetResolvedSteamAppIdAsync(game.Id, token) is { } knownAppId)
                return knownAppId;
            if (!string.IsNullOrWhiteSpace(sourceTitle) && !string.Equals(sourceTitle, game.Title, StringComparison.OrdinalIgnoreCase)
                && await findAppId(sourceTitle, token) is { } sourceId)
                return sourceId;
            return string.IsNullOrWhiteSpace(game.Title) ? null : await findAppId(game.Title, token);
        }

        await policy.EnsureAllowedAsync(kind, MediaNetworkOperation.CatalogQuery, trigger, cancellationToken);
        uint? appId;
        if (jobs is null)
            appId = await FindAsync(cancellationToken);
        else
        {
            var ticket = await jobs.EnqueueAsync(game.Title, kind, MediaNetworkOperation.CatalogQuery, trigger,
                MediaWorkClass.ProviderQuery, (_, token) => FindAsync(token), cancellationToken);
            appId = await ticket.Completion;
        }
        if (appId is null) return null;

        var productId = appId.Value.ToString(CultureInfo.InvariantCulture);
        await Task.Run(() => store.SetMediaSourceAsync(game.Id, "Steam", productId, cancellationToken, exactSteamTitleMatch: true),
            cancellationToken);
        return (await CaptureQueryAsync(game.Id, null, "Steam", cancellationToken)).ExternalProductId;
    }

    public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(
        MediaQueryContext context, IGameMediaProvider provider, CancellationToken cancellationToken = default) =>
        FindCandidatesAsync(context, provider, GameMediaKind.PromotionalScreenshot, MediaRequestTrigger.Manual, cancellationToken);

    public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(
        MediaQueryContext context, IGameMediaProvider provider, GameMediaKind kind, MediaRequestTrigger trigger,
        CancellationToken cancellationToken = default) => FindCandidatesCoreAsync(context, provider, kind, trigger, cancellationToken);

    private async Task<IReadOnlyList<MediaCandidate>> FindCandidatesCoreAsync(
        MediaQueryContext context, IGameMediaProvider provider, GameMediaKind kind, MediaRequestTrigger trigger,
        CancellationToken cancellationToken)
    {
        if (jobs is not null)
        {
            var ticket = await jobs.EnqueueAsync($"{context.Provider} · {context.ExternalProductId}", kind,
                MediaNetworkOperation.CatalogQuery, trigger, MediaWorkClass.ProviderQuery,
                async (progress, token) =>
                {
                    progress.Report(new MediaWorkProgress(0, null, "MediaJobStageQueryingCatalog"));
                    return await FindCandidatesDirectAsync(context, provider, kind, trigger, token);
                }, cancellationToken);
            return await ticket.Completion;
        }
        return await FindCandidatesDirectAsync(context, provider, kind, trigger, cancellationToken);
    }

    private async Task<IReadOnlyList<MediaCandidate>> FindCandidatesDirectAsync(
        MediaQueryContext context, IGameMediaProvider provider, GameMediaKind kind, MediaRequestTrigger trigger,
        CancellationToken cancellationToken) =>
        await Task.Run(async () =>
        {
            await policy.EnsureAllowedAsync(kind, MediaNetworkOperation.CatalogQuery, trigger, cancellationToken);
            await EnsureCurrentAsync(context, cancellationToken);
            var coordinator = QueryCoordinators.GetValue(store, static _ => new QueryCoordinator());
            await coordinator.ProviderQueries.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await EnsureCurrentAsync(context, cancellationToken);
                if (coordinator.HasRecentAbsence(context, kind)) return Array.Empty<MediaCandidate>();

                var candidates = await provider.FindCandidatesAsync(context, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                await EnsureCurrentAsync(context, cancellationToken);
                if (candidates.Any(candidate => candidate.Provider != context.Provider || candidate.ExternalProductId != context.ExternalProductId))
                    throw new InvalidDataException("La respuesta contiene medios de otro producto.");
                if (candidates.Count == 0) coordinator.RememberAbsence(context, kind);
                return candidates;
            }
            finally
            {
                coordinator.ProviderQueries.Release();
            }
        }, cancellationToken);

    private async Task EnsureCurrentAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        var current = await store.CaptureMediaQueryAsync(context.GameId, context.GameCopyId, context.Provider, cancellationToken);
        if (current != context) throw new InvalidOperationException("La fuente del juego cambió durante la consulta.");
    }

    public Task<long> SaveAsync(MediaQueryContext context, MediaAsset asset, MediaCandidate candidate, bool pinned,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => store.SaveMediaAsync(context, asset, candidate, pinned, cancellationToken), cancellationToken);

    public Task<long> LinkExistingMediaAsync(MediaQueryContext context, string assetId, MediaCandidate candidate, bool pinned,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => store.LinkExistingMediaAsync(context, assetId, candidate, pinned, cancellationToken), cancellationToken);

    private sealed class QueryCoordinator
    {
        private static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromHours(24);
        private const int MaximumNegativeEntries = 1024;
        private readonly object _cacheLock = new();
        private readonly Dictionary<(MediaQueryContext Context, GameMediaKind Kind), DateTimeOffset> _negativeCache = [];

        public SemaphoreSlim ProviderQueries { get; } = new(2, 2);

        public bool HasRecentAbsence(MediaQueryContext context, GameMediaKind kind)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_cacheLock)
            {
                RemoveExpired(now);
                return _negativeCache.TryGetValue((context, kind), out var expiresAt) && expiresAt > now;
            }
        }

        public void RememberAbsence(MediaQueryContext context, GameMediaKind kind)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_cacheLock)
            {
                RemoveExpired(now);
                var key = (context, kind);
                if (_negativeCache.Count >= MaximumNegativeEntries && !_negativeCache.ContainsKey(key))
                {
                    var oldest = _negativeCache.MinBy(pair => pair.Value).Key;
                    _negativeCache.Remove(oldest);
                }
                _negativeCache[key] = now + NegativeCacheDuration;
            }
        }

        private void RemoveExpired(DateTimeOffset now)
        {
            foreach (var key in _negativeCache.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                _negativeCache.Remove(key);
        }
    }
}
