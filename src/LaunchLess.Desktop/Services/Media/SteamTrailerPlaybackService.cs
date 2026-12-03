using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Offers;
using System.Globalization;
using System.Net.Http;
using System.Windows;

namespace LaunchLess.Desktop.Services.Media;

public sealed class SteamTrailerPlaybackService : IDisposable
{
    private readonly MediaCatalogService _catalog;
    private readonly MediaPolicyService _policy;
    private readonly SteamStoreTrailerProvider _provider;
    private readonly SteamDashTrailerCacheService _cache;
    private readonly MediaWorkQueue _jobs;
    private readonly VideoPlaybackService _playback;
    private readonly YouTubeTrailerPreviewService _youtube;
    private readonly XboxStoreMediaProvider _xbox = new();
    private readonly object _gate = new();
    private CancellationTokenSource? _activeRequest;
    private bool _activePreview;
    private bool _disposed;

    public event Action<bool>? PreviewVisibilityChanged
    {
        add => _playback.TrailerPreviewVisibilityChanged += value;
        remove => _playback.TrailerPreviewVisibilityChanged -= value;
    }

    public bool IsPreviewVisible => _playback.IsTrailerPreviewVisible;

    public void SetPreviewAudioEnabled(bool enabled) => _playback.SetTrailerPreviewAudioEnabled(enabled);

    public SteamTrailerPlaybackService(LibraryStore store, MediaPolicyService policy, MediaWorkQueue jobs,
        VideoPlaybackService playback, SteamStoreTrailerProvider? provider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _catalog = new MediaCatalogService(store, _policy, jobs);
        _provider = provider ?? new SteamStoreTrailerProvider();
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _playback = playback ?? throw new ArgumentNullException(nameof(playback));
        _cache = new SteamDashTrailerCacheService(store, _catalog, _policy, _jobs);
        var toolRoot = Path.Combine(AppDataPaths.MachineRuntimeFor(AppDataPaths.ApplicationRoot), "Tools", "YouTubeTrailers");
        _youtube = new YouTubeTrailerPreviewService(YouTubeTrailerPreviewService.CacheRootFor(store.DatabasePath),
            new YouTubeTrailerTools(toolRoot), _jobs);
    }

    public async Task PreloadTrailerCatalogAsync(Game game, GameCopy? copy, CancellationToken cancellationToken)
    {
        try
        {
            var confirmedSteamCopy = copy is { Store: "Steam", IsRetired: false } && uint.TryParse(copy.ExternalId, out _);
            var appIdText = confirmedSteamCopy ? copy!.ExternalId : game.MediaSteamAppId;
            if (string.IsNullOrWhiteSpace(appIdText) || !uint.TryParse(appIdText, out var appId))
                return;
            if (await HasCachedTrailerAsync(game.Id, appIdText, cancellationToken))
                return;
            if (confirmedSteamCopy || game.CanUseSteamMediaFallback)
            {
                var copyId = confirmedSteamCopy ? copy!.Id : (long?)null;
                var context = await _catalog.CaptureQueryAsync(game.Id, copyId, "Steam", cancellationToken);
                if (context.GameCopyId != copyId || context.ExternalProductId != appIdText)
                    return;
                await _catalog.FindCandidatesAsync(context, _provider, GameMediaKind.Trailer, MediaRequestTrigger.Selection, cancellationToken);
            }
            else
            {
                var lookup = await _jobs.EnqueueAsync($"{game.Title} · Steam trailers", GameMediaKind.Trailer,
                    MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, MediaWorkClass.ProviderQuery,
                    (_, token) => _provider.FindCandidatesForAppAsync(appId, token), cancellationToken);
                await lookup.Completion;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SteamTrailerPlaybackService", "SteamTrailerPlaybackService suppressed exception", diagnosticError); }
    }

    public async Task<bool> HasCachedTrailerAsync(long gameId, string steamAppId,
        CancellationToken cancellationToken = default) =>
        await FindCachedTrailerAsync(gameId, steamAppId, cancellationToken) is not null;

    public async Task<bool> PlayAsync(Game game, GameCopy? copy, Window owner, MediaRequestTrigger trigger,
        bool preview, CancellationToken cancellationToken = default, Task? startPlayback = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(owner);
        if (copy?.IsRetired == true) return false;

        using var request = BeginRequest(preview, cancellationToken);

        try
        {
            if (copy is { Store: "Xbox" })
            {
                if (await TryPlayMicrosoftStoreTrailerAsync(game, copy, owner, trigger, preview, startPlayback, request.Token))
                    return true;
                copy = game.SourceCopies.FirstOrDefault(candidate => !candidate.IsRetired && TryGetSteamAppId(candidate, out _)) ?? copy;
            }
            var confirmedSteamCopy = TryGetSteamAppId(copy, out var appId);
            if (!confirmedSteamCopy && copy?.Store == "Steam") return false;

            string appIdText;
            if (confirmedSteamCopy)
                appIdText = appId.ToString(CultureInfo.InvariantCulture);
            else if (game.CanUseSteamMediaFallback)
            {
                var productId = await _catalog.ResolveSteamTitleSourceAsync(game, copy, GameMediaKind.Trailer, trigger,
                    _provider.FindExactAppIdByTitleAsync, request.Token);
                if (productId is null) return false;
                appIdText = productId;
            }
            else
            {
                var search = await _jobs.EnqueueAsync($"{game.Title} · Steam", GameMediaKind.Trailer,
                    MediaNetworkOperation.CatalogQuery, trigger, MediaWorkClass.ProviderQuery,
                    (_, token) => _provider.FindExactAppIdByTitleAsync(game.Title, token), request.Token);
                var matchedAppId = await search.Completion;
                request.Token.ThrowIfCancellationRequested();
                if (matchedAppId is null) return false;
                appId = matchedAppId.Value;
                appIdText = appId.ToString(CultureInfo.InvariantCulture);
            }

            var cached = await FindCachedTrailerAsync(game.Id, appIdText, request.Token);
            if (cached is not null)
            {
                var offlinePlaylist = await Task.Run(() =>
                    VideoPlaybackMediaResolver.CreatePlaylist(cached.Asset, [cached.Asset], out _, out _), request.Token);
                if (offlinePlaylist.Count == 0) return false;
                await _playback.PlayTrailerStreamAsync(offlinePlaylist, owner, preview, muted: preview, request.Token, startPlayback);
                return true;
            }

            IReadOnlyList<MediaCandidate> candidates;
            if (confirmedSteamCopy || game.CanUseSteamMediaFallback)
            {
                var copyId = confirmedSteamCopy ? copy!.Id : (long?)null;
                var context = await _catalog.CaptureQueryAsync(game.Id, copyId, "Steam", request.Token);
                if (context.GameCopyId != copyId || context.ExternalProductId != appIdText)
                    return false;
                candidates = await _catalog.FindCandidatesAsync(context, _provider, GameMediaKind.Trailer, trigger, request.Token);
            }
            else
            {
                var lookup = await _jobs.EnqueueAsync($"{game.Title} · Steam trailers", GameMediaKind.Trailer,
                    MediaNetworkOperation.CatalogQuery, trigger, MediaWorkClass.ProviderQuery,
                    (_, token) => _provider.FindCandidatesForAppAsync(appId, token), request.Token);
                candidates = await lookup.Completion;
            }
            request.Token.ThrowIfCancellationRequested();
            var playlist = VideoPlaybackMediaResolver.CreateTrailerPlaylist(candidates, out _);
            if (playlist.Count == 0) return false;

            var ticket = await _jobs.EnqueueAsync($"{game.Title} · Trailer", GameMediaKind.Trailer,
                MediaNetworkOperation.Streaming, trigger, MediaWorkClass.HeavyMedia,
                async (_, token) =>
                {
                    await _playback.PlayTrailerStreamAsync(playlist, owner, preview, muted: preview, token, startPlayback);
                    return true;
                }, request.Token);
            await ticket.Completion;
            return true;
        }
        finally
        {
            FinishRequest(request);
        }
    }

    private async Task<bool> TryPlayMicrosoftStoreTrailerAsync(Game game, GameCopy copy, Window owner,
        MediaRequestTrigger trigger, bool preview, Task? startPlayback, CancellationToken token)
    {
        if (XboxStoreMediaProvider.CatalogIdentity(copy.CatalogItemId, copy.ExternalId) is not { } identity) return false;
        try
        {
            var context = await _catalog.CaptureQueryAsync(game.Id, copy.Id, XboxStoreMediaProvider.ProviderName, token);
            if (context.ExternalProductId != identity) return false;
            var lookup = await _jobs.EnqueueAsync(game.Title + " · Microsoft Store", GameMediaKind.Trailer,
                MediaNetworkOperation.CatalogQuery, trigger, MediaWorkClass.ProviderQuery,
                (_, cancellation) => _xbox.FetchAsync(identity, cancellation), token);
            if (await lookup.Completion is not { Trailer: { } trailer } product) return false;
            if (await _catalog.CaptureQueryAsync(game.Id, copy.Id, XboxStoreMediaProvider.ProviderName, token) != context) return false;

            var asset = new MediaAsset("xbox-trailer-" + product.ProductId, GameMediaKind.Trailer,
                MediaStorageKind.ExternalReference, null, trailer.Manifest, null, "application/dash+xml", null,
                null, null, null, DateTimeOffset.UtcNow, MediaAvailability.RemoteOnly);
            var item = new VideoPlaybackItem(Guid.NewGuid().ToString("N"), asset, null,
                string.IsNullOrWhiteSpace(trailer.Caption) ? game.Title : trailer.Caption, "application/dash+xml", null,
                trailer.Manifest, new Uri("https://apps.microsoft.com/detail/" + product.ProductId));
            var playback = await _jobs.EnqueueAsync(game.Title + " · Microsoft Store", GameMediaKind.Trailer,
                MediaNetworkOperation.Streaming, trigger, MediaWorkClass.HeavyMedia,
                (_, cancellation) => _playback.PlayTrailerStreamAsync([item], owner, preview, muted: preview,
                    cancellation, startPlayback), token);
            return await playback.Completion;
        }
        catch (MediaPolicyDeniedException) { return false; }
        catch (Exception error) when (error is HttpRequestException or OfferApiException or System.Text.Json.JsonException
            or IOException or InvalidOperationException)
        {
            AppDiagnosticsLog.Warning(nameof(SteamTrailerPlaybackService), "Microsoft Store trailer unavailable", error);
            return false;
        }
    }

    public async Task<bool> PlayYouTubePreviewAsync(Game game, Window owner, CancellationToken cancellationToken,
        Task? startPlayback = null)
    {
        const MediaRequestTrigger trigger = MediaRequestTrigger.Selection;
        var cached = _youtube.FindCached(game);
        if (cached is null && !(await _policy.EvaluateAsync(GameMediaKind.Trailer,
            MediaNetworkOperation.PersistentDownload, trigger, cancellationToken)).Allowed) return false;

        using var request = BeginRequest(preview: true, cancellationToken);
        try
        {
            var item = cached ?? await _youtube.GetAsync(game, trigger, request.Token);
            if (item is null) return false;
            await _playback.PlayTrailerStreamAsync([item], owner, preview: true, muted: true, request.Token, startPlayback);
            return true;
        }
        catch (MediaPolicyDeniedException) { return false; }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException
            or TimeoutException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            AppDiagnosticsLog.Warning(nameof(SteamTrailerPlaybackService), "YouTube trailer preview unavailable", error);
            return false;
        }
        finally { FinishRequest(request); }
    }

    // The trailer of a Steam app that is not a game of the library (the Steam game behind an offer), played as Console's
    // background and muted. It is looked up on the page of the app itself, so no library game or copy is needed. False when the
    // app has no trailer Steam can stream; the Media settings can stop it with MediaPolicyDeniedException as for any other.
    public async Task<bool> PlayAppPreviewAsync(uint appId, string title, Window owner, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(owner);
        if (appId == 0) return false;

        using var request = BeginRequest(preview: true, cancellationToken);

        try
        {
            var lookup = await _jobs.EnqueueAsync($"{title} · Steam trailers", GameMediaKind.Trailer,
                MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, MediaWorkClass.ProviderQuery,
                (_, token) => _provider.FindCandidatesForAppAsync(appId, token), request.Token);
            var candidates = await lookup.Completion;
            request.Token.ThrowIfCancellationRequested();
            var playlist = VideoPlaybackMediaResolver.CreateTrailerPlaylist(candidates, out _);
            if (playlist.Count == 0) return false;

            var ticket = await _jobs.EnqueueAsync($"{title} · Trailer", GameMediaKind.Trailer,
                MediaNetworkOperation.Streaming, MediaRequestTrigger.Selection, MediaWorkClass.HeavyMedia,
                async (_, token) =>
                {
                    await _playback.PlayTrailerStreamAsync(playlist, owner, preview: true, muted: true, token);
                    return true;
                }, request.Token);
            await ticket.Completion;
            return true;
        }
        finally
        {
            FinishRequest(request);
        }
    }

    private CancellationTokenSource BeginRequest(bool preview, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancellationTokenSource request;
        CancellationTokenSource? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            previous = _activeRequest;
            _activeRequest = request;
            _activePreview = preview;
        }
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        _playback.StopTrailerStream();
        return request;
    }

    private void FinishRequest(CancellationTokenSource request)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_activeRequest, request)) return;
            _activeRequest = null;
            _activePreview = false;
        }
    }

    public async Task<MediaAsset?> DownloadTrailerAsync(Game game, GameCopy? copy,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(game);
        if (copy?.IsRetired == true) return null;
        var confirmedSteamCopy = TryGetSteamAppId(copy, out var appId);
        var copyId = confirmedSteamCopy ? copy!.Id : (long?)null;
        var appIdText = confirmedSteamCopy ? appId.ToString(CultureInfo.InvariantCulture)
            : copy?.Store != "Steam" && game.CanUseSteamMediaFallback
                ? await _catalog.ResolveSteamTitleSourceAsync(game, copy, GameMediaKind.Trailer, MediaRequestTrigger.Manual,
                    _provider.FindExactAppIdByTitleAsync, cancellationToken)
                : null;
        if (appIdText is null) return null;
        var context = await _catalog.CaptureQueryAsync(game.Id, copyId, "Steam", cancellationToken);
        if (context.GameCopyId != copyId || context.ExternalProductId != appIdText) return null;

        var existing = await FindCachedTrailerAsync(game.Id, appIdText, cancellationToken);
        if (existing is not null) return existing.Asset;
        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.PersistentDownload,
            MediaRequestTrigger.Manual, cancellationToken);

        var candidates = await _catalog.FindCandidatesAsync(context, _provider, GameMediaKind.Trailer,
            MediaRequestTrigger.Manual, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = candidates.FirstOrDefault(item =>
            VideoPlaybackMediaResolver.TryApproveTrailer(item, out _, out _));
        return candidate is null ? null : await _cache.DownloadAsync(context, candidate,
            MediaRequestTrigger.Manual, cancellationToken);
    }

    private async Task<GameMediaEntry?> FindCachedTrailerAsync(long gameId, string appId,
        CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        for (var offset = 0; ; offset += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await _catalog.GetPageAsync(gameId, offset, pageSize, cancellationToken);
            foreach (var entry in page.Where(entry => entry.Link.Provider == "Steam"
                && entry.Link.ExternalProductId == appId
                && entry.Asset.Kind == GameMediaKind.Trailer
                && entry.Asset.StorageKind == MediaStorageKind.Managed
                && entry.Asset.Availability == MediaAvailability.LocalReady))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = await Task.Run(() => SteamDashTrailerCacheService.TryValidatePackage(
                    entry.Asset.LocalPath ?? "", entry.Asset.ContentHash, out var validated) ? validated : null, cancellationToken);
                if (info is not null && info.AppId == appId
                    && (entry.Link.ProviderMediaId is null || info.MediaId == entry.Link.ProviderMediaId)) return entry;
            }
            if (page.Count < pageSize) return null;
        }
    }

    private static bool TryGetSteamAppId(GameCopy? copy, out uint appId)
    {
        appId = 0;
        return copy is not null && string.Equals(copy.Store, "Steam", StringComparison.Ordinal)
            && uint.TryParse(copy.ExternalId, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out appId) && appId > 0;
    }

    public void StopTrailerStream(bool previewOnly = false)
    {
        CancellationTokenSource? request;
        lock (_gate)
        {
            if (previewOnly && !_activePreview) return;
            request = _activeRequest;
            _activeRequest = null;
            _activePreview = false;
        }
        try { request?.Cancel(); } catch (ObjectDisposedException) { }
        _playback.StopTrailerStream(previewOnly);
    }

    public void Dispose()
    {
        CancellationTokenSource? request;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            request = _activeRequest;
            _activeRequest = null;
            _activePreview = false;
        }
        try { request?.Cancel(); } catch (ObjectDisposedException) { }
        _provider.Dispose();
        _xbox.Dispose();
        _cache.Dispose();
        _playback.StopTrailerStream();
    }
}
