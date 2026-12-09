using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;

namespace LaunchLess.Core.Services.Media;

/// <summary>
/// Cross-platform Steam Store screenshot provider matching Windows SteamStoreScreenshotProvider.
/// </summary>
public sealed class CoreSteamScreenshotProvider : IGameMediaProvider, IDisposable
{
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    public static readonly IReadOnlySet<string> ScreenshotHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "shared.akamai.steamstatic.com",
        "cdn.akamai.steamstatic.com",
        "shared.fastly.steamstatic.com",
        "cdn.fastly.steamstatic.com",
        "shared.cloudflare.steamstatic.com",
        "cdn.cloudflare.steamstatic.com",
        "shared.steamstatic.com",
        "cdn.steamstatic.com",
        "steamcdn-a.akamaihd.net"
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public CoreSteamScreenshotProvider(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        _http.Timeout = TimeSpan.FromSeconds(20);
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("Media"));
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, "Steam", StringComparison.Ordinal)
            || !uint.TryParse(context.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId)
            || appId == 0)
            return Array.Empty<MediaCandidate>();

        var endpoint = new Uri($"https://store.steampowered.com/api/appdetails?appids={appId.ToString(CultureInfo.InvariantCulture)}&l=english");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return Array.Empty<MediaCandidate>();

        var payload = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseCandidates(payload, context);
    }

    internal static IReadOnlyList<MediaCandidate> ParseCandidates(byte[] payload, MediaQueryContext context)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(context.ExternalProductId, out var app)
            || !app.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True
            || !app.TryGetProperty("data", out var data)
            || !data.TryGetProperty("screenshots", out var screenshots)
            || screenshots.ValueKind != JsonValueKind.Array)
            return Array.Empty<MediaCandidate>();

        var candidates = new List<MediaCandidate>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var screenshot in screenshots.EnumerateArray())
        {
            if (screenshot.ValueKind != JsonValueKind.Object) continue;
            var mediaId = screenshot.TryGetProperty("id", out var id)
                ? id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var numeric)
                    ? numeric.ToString(CultureInfo.InvariantCulture)
                    : id.ValueKind == JsonValueKind.String ? id.GetString() ?? string.Empty : string.Empty
                : string.Empty;
            var source = screenshot.TryGetProperty("path_full", out var path) && path.ValueKind == JsonValueKind.String
                ? path.GetString() : null;
            if (string.IsNullOrWhiteSpace(mediaId) || !Uri.TryCreate(source, UriKind.Absolute, out var uri)
                || !IsApprovedScreenshotUri(uri) || !seen.Add(mediaId)) continue;
            candidates.Add(new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Steam", context.ExternalProductId,
                mediaId, uri, candidates.Count));
            if (candidates.Count == 6) break;
        }
        return candidates;
    }

    public static bool IsApprovedScreenshotUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443
        && uri.HostNameType == UriHostNameType.Dns && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Fragment) && ScreenshotHosts.Contains(uri.IdnHost);

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("Steam screenshot response exceeds allowed size.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("Steam screenshot response exceeds allowed size.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

/// <summary>
/// Cross-platform title logo resolver and disk cache (matching Windows GameTitleLogos).
/// Resolves transparent PNG logos for Steam and non-Steam games via Steam AppID or exact title search.
/// </summary>
public sealed class CoreGameTitleLogoService : IDisposable
{
    private const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan NoneLifetime = TimeSpan.FromDays(30);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly LibraryStore _store;
    private readonly MediaPolicyService _policy;
    private readonly string _root;
    private readonly Func<string, CancellationToken, Task<uint?>> _findSteamApp;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlight = new(StringComparer.Ordinal);

    public CoreGameTitleLogoService(
        LibraryStore store,
        MediaPolicyService policy,
        string logosRoot,
        Func<string, CancellationToken, Task<uint?>> findSteamApp,
        HttpClient? httpClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _root = Path.GetFullPath(logosRoot);
        _findSteamApp = findSteamApp ?? throw new ArgumentNullException(nameof(findSteamApp));
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("Logos"));
    }

    public string? TryGetCached(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!string.IsNullOrWhiteSpace(game.MetadataLogoPath) && File.Exists(game.MetadataLogoPath))
            return game.MetadataLogoPath;
        var logo = Path.Combine(_root, KeyOf(game) + ".png");
        return File.Exists(logo) && new FileInfo(logo).Length > 0 ? logo : null;
    }

    public Task<string?> FindAsync(Game game, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (TryGetCached(game) is { } cached) return Task.FromResult<string?>(cached);
        var key = KeyOf(game);
        var none = Path.Combine(_root, key + ".none");
        if (File.Exists(none) && DateTime.UtcNow - File.GetLastWriteTimeUtc(none) < NoneLifetime)
            return Task.FromResult<string?>(null);

        return _inFlight.GetOrAdd(key, _ => FindCoreAsync(game, key, ct));
    }

    private async Task<string?> FindCoreAsync(Game game, string key, CancellationToken ct)
    {
        try
        {
            var logo = Path.Combine(_root, key + ".png");
            var none = Path.Combine(_root, key + ".none");
            try
            {
                await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, ct).ConfigureAwait(false);
                await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload, MediaRequestTrigger.Selection, ct).ConfigureAwait(false);
            }
            catch (MediaPolicyDeniedException)
            {
                return null;
            }

            var appId = await ResolveSteamAppIdAsync(game, ct).ConfigureAwait(false);
            if (appId is not { } resolved)
            {
                RememberNone(none);
                return null;
            }

            // Persist Steam media source binding so trailers & screenshots reuse it immediately.
            try
            {
                var sources = await _store.GetMediaSourcesAsync(game.Id, ct).ConfigureAwait(false);
                if (!sources.Any(s => string.Equals(s.Provider, "Steam", StringComparison.Ordinal)))
                {
                    await _store.SetMediaSourceAsync(game.Id, "Steam", resolved.ToString(CultureInfo.InvariantCulture), ct, exactSteamTitleMatch: true).ConfigureAwait(false);
                }
            }
            catch { }

            return await DownloadLogoAsync(resolved, logo, none, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private async Task<uint?> ResolveSteamAppIdAsync(Game game, CancellationToken ct)
    {
        foreach (var copy in game.SourceCopies)
            if (copy is { Store: "Steam", IsRetired: false } && TryParseAppId(copy.ExternalId, out var own)) return own;
        if (TryParseAppId(game.MediaSteamAppId, out var mediaId)) return mediaId;
        foreach (var binding in await _store.GetMediaSourcesAsync(game.Id, ct).ConfigureAwait(false))
            if (binding.Provider == "Steam" && TryParseAppId(binding.ExternalProductId, out var bound)) return bound;
        return string.IsNullOrWhiteSpace(game.Title) ? null : await _findSteamApp(game.Title, ct).ConfigureAwait(false);
    }

    private async Task<string?> DownloadLogoAsync(uint appId, string logoPath, string nonePath, CancellationToken ct)
    {
        var idText = appId.ToString(CultureInfo.InvariantCulture);
        string[] urls =
        [
            $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{idText}/logo_2x.png",
            $"https://cdn.akamai.steamstatic.com/steam/apps/{idText}/logo_2x.png",
            $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{idText}/logo.png",
            $"https://cdn.akamai.steamstatic.com/steam/apps/{idText}/logo.png"
        ];

        var sawHardNotFound = false;
        foreach (var url in urls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    sawHardNotFound = true;
                    continue;
                }
                if (!response.IsSuccessStatusCode) continue;
                var bytes = await ReadBoundedAsync(response, ct).ConfigureAwait(false);
                if (bytes is null || !bytes.AsSpan().StartsWith(PngSignature)) continue;

                Directory.CreateDirectory(_root);
                var tmp = logoPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
                    File.Move(tmp, logoPath, overwrite: true);
                    if (File.Exists(nonePath)) try { File.Delete(nonePath); } catch { }
                    return logoPath;
                }
                finally
                {
                    if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        if (sawHardNotFound) RememberNone(nonePath);
        return null;
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is > MaximumBytes) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaximumBytes) return null;
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    private void RememberNone(string nonePath)
    {
        try
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(nonePath, "");
        }
        catch { }
    }

    private static bool TryParseAppId(string? value, out uint app) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out app) && app > 0;

    private static string KeyOf(Game game)
    {
        var steam = game.SourceCopies.FirstOrDefault(c => c is { Store: "Steam", IsRetired: false })?.ExternalId ?? game.MediaSteamAppId;
        var raw = !string.IsNullOrWhiteSpace(steam)
            ? $"steam:{steam}"
            : $"game:{game.Id}:{(game.Title ?? "").Trim().ToLowerInvariant()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

/// <summary>
/// Cross-platform promotional screenshots, title logos, and Steam media association service
/// for Linux (Avalonia), mirroring Windows MediaGalleryService.
/// </summary>
public sealed class CoreMediaGalleryService : IDisposable
{
    private const int MaxScreenshotsPerGame = 6;
    private const long MaxScreenshotBytes = 12L * 1024 * 1024;

    private readonly LibraryStore _store;
    private readonly MediaPolicyService _policy;
    private readonly MediaFileStore _fileStore;
    private readonly SteamStoreAppSearchService _steamSearch;
    private readonly GogArtworkClient _gogArtwork;
    private readonly Func<string, CancellationToken, Task<uint?>>? _steamTitleSearch;
    private readonly Func<string, CancellationToken, Task<GogProductArtwork?>>? _gogArtworkLookup;
    private readonly Func<GameCopy, CancellationToken, Task<bool>>? _epicArtworkLookup;
    private readonly CoreSteamScreenshotProvider _steamScreenshots;
    private readonly EpicStoreScreenshotProvider _epicScreenshots;
    private readonly BattleNetScreenshotProvider _battleNetScreenshots;
    private readonly XboxStoreMediaProvider _xboxMedia;
    private readonly CoreGameTitleLogoService _titleLogos;
    private readonly HttpClient _downloadHttp;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gameGates = new();
    private readonly ConcurrentDictionary<long, string?> _resolvedSteamAppIds = new();

    public CoreMediaGalleryService(
        LibraryStore store,
        string profileRoot,
        Func<string, CancellationToken, Task<uint?>>? steamTitleSearch = null,
        Func<string, CancellationToken, Task<GogProductArtwork?>>? gogArtworkLookup = null,
        Func<GameCopy, CancellationToken, Task<bool>>? epicArtworkLookup = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        var mediaRoot = Path.Combine(Path.GetFullPath(profileRoot), "Media");
        _policy = new MediaPolicyService(store);
        _fileStore = new MediaFileStore(new MediaStorageOptions(mediaRoot, 32L * 1024 * 1024, 1024L * 1024 * 1024));
        _steamSearch = new SteamStoreAppSearchService();
        _gogArtwork = new GogArtworkClient();
        _steamTitleSearch = steamTitleSearch;
        _gogArtworkLookup = gogArtworkLookup;
        _epicArtworkLookup = epicArtworkLookup;
        _steamScreenshots = new CoreSteamScreenshotProvider();
        _epicScreenshots = new EpicStoreScreenshotProvider();
        _battleNetScreenshots = new BattleNetScreenshotProvider();
        _xboxMedia = new XboxStoreMediaProvider();
        _downloadHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _downloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("MediaGallery"));
        _titleLogos = new CoreGameTitleLogoService(store, _policy, Path.Combine(mediaRoot, "Logos"),
            FindSteamAppIdByTitleAsync, _downloadHttp);
    }

    public static bool NeedsBackgroundArtworkLookup(Game game) =>
        (game.ArtworkSource is null || game.HeroArtworkSource is null)
        && ((game.CanUseSteamArtworkFallback && !game.HasSteamCopy && game.MediaSteamAppId is null)
            || game.Copies.Any(copy => copy is { Store: "GOG" or "Epic", IsRetired: false }
                && (GameArtworkResolver.StoreCover(copy) is null || GameArtworkResolver.StoreBackground(copy) is null)));

    public async Task<bool> ResolveEpicArtworkAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (_epicArtworkLookup is null
            || copy is not { Store: "Epic", IsRetired: false }
            || (GameArtworkResolver.StoreCover(copy) is not null && GameArtworkResolver.StoreBackground(copy) is not null))
            return false;

        await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot,
            MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, ct).ConfigureAwait(false);

        return await _epicArtworkLookup(copy, ct).ConfigureAwait(false);
    }

    public string? GetCachedTitleLogoPath(Game game) => _titleLogos.TryGetCached(game);

    public Task<string?> FindTitleLogoAsync(Game game, CancellationToken ct = default) =>
        _titleLogos.FindAsync(game, ct);

    private Task<uint?> FindSteamAppIdByTitleAsync(string title, CancellationToken ct) =>
        _steamTitleSearch is not null
            ? _steamTitleSearch(title, ct)
            : _steamSearch.FindAppIdByTitlesAsync([title], ct);

    public Task<string?> ResolveSteamArtworkAsync(Game game, GameCopy? copy = null, CancellationToken ct = default) =>
        ResolveSteamAppIdCoreAsync(game, copy, enforcePolicy: true, ct);

    public async Task<string?> ResolveGogArtworkAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (copy is not { Store: "GOG", IsRetired: false }
            || (GameArtworkResolver.StoreCover(copy) is not null && GameArtworkResolver.StoreBackground(copy) is not null))
            return null;

        await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot,
            MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, ct).ConfigureAwait(false);

        var artwork = _gogArtworkLookup is not null
            ? await _gogArtworkLookup(copy.ExternalId, ct).ConfigureAwait(false)
            : await _gogArtwork.FetchArtworkAsync(copy.ExternalId, ct).ConfigureAwait(false);
        if (artwork is null || (artwork.CoverUrl is null && artwork.BackgroundUrl is null))
            return null;

        await _store.SaveStoreArtworkUrlsAsync(copy.Id, "GOG", copy.ExternalId,
            artwork.CoverUrl, artwork.BackgroundUrl, ct).ConfigureAwait(false);
        return artwork.CoverUrl;
    }

    public Task<string?> ResolveSteamAppIdAsync(Game game, CancellationToken ct = default) =>
        ResolveSteamAppIdCoreAsync(game, selectedCopy: null, enforcePolicy: false, ct);

    private async Task<string?> ResolveSteamAppIdCoreAsync(
        Game game,
        GameCopy? selectedCopy,
        bool enforcePolicy,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(game);
        var own = game.SourceCopies.FirstOrDefault(c => c is { Store: "Steam", IsRetired: false })?.ExternalId;
        if (uint.TryParse(own, NumberStyles.None, CultureInfo.InvariantCulture, out var ownId) && ownId > 0)
            return ownId.ToString(CultureInfo.InvariantCulture);

        if (uint.TryParse(game.MediaSteamAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId) && mediaId > 0)
            return mediaId.ToString(CultureInfo.InvariantCulture);

        if (_resolvedSteamAppIds.TryGetValue(game.Id, out var cached))
            return cached;

        var sources = await _store.GetMediaSourcesAsync(game.Id, ct).ConfigureAwait(false);
        if (sources.FirstOrDefault(s => string.Equals(s.Provider, "Steam", StringComparison.Ordinal)) is { ExternalProductId.Length: > 0 } existing)
        {
            _resolvedSteamAppIds[game.Id] = existing.ExternalProductId;
            return existing.ExternalProductId;
        }

        var candidateTitles = CollectSteamLookupTitles(game, selectedCopy);
        if (candidateTitles.Count == 0 && !game.IsUserAdded)
            return null;

        if (enforcePolicy)
        {
            await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot,
                MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, ct).ConfigureAwait(false);
        }

        try
        {
            uint? found = null;
            if (game.IsUserAdded)
                found = await _store.GetResolvedSteamAppIdAsync(game.Id, ct).ConfigureAwait(false);

            if (found is null && candidateTitles.Count > 0)
            {
                if (_steamTitleSearch is not null)
                {
                    foreach (var title in candidateTitles)
                    {
                        found = await _steamTitleSearch(title, ct).ConfigureAwait(false);
                        if (found is > 0) break;
                    }
                }
                else
                {
                    found = await _steamSearch.FindAppIdByTitlesAsync(candidateTitles, ct).ConfigureAwait(false);
                }
            }

            if (found is > 0)
            {
                var idText = found.Value.ToString(CultureInfo.InvariantCulture);
                _resolvedSteamAppIds[game.Id] = idText;
                try { await _store.SetMediaSourceAsync(game.Id, "Steam", idText, ct, exactSteamTitleMatch: true).ConfigureAwait(false); }
                catch { }
                return idText;
            }

            // Only cache absence when Steam lookup completed without a transport error.
            _resolvedSteamAppIds[game.Id] = null;
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> CollectSteamLookupTitles(Game game, GameCopy? selectedCopy)
    {
        var titles = new List<string>(3);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? value)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
                titles.Add(trimmed);
        }

        if (selectedCopy is { IsRetired: false })
            Add(selectedCopy.SourceTitle);
        foreach (var copy in game.Copies)
        {
            if (!copy.IsRetired)
                Add(copy.SourceTitle);
        }
        Add(game.Title);
        return titles;
    }

    public async Task<IReadOnlyList<GameMediaEntry>> GetCachedScreenshotsAsync(long gameId, CancellationToken ct = default)
    {
        var entries = await _store.GetGameMediaPageAsync(gameId, 0, 40, ct).ConfigureAwait(false);
        return FilterScreenshots(entries);
    }

    public async Task<IReadOnlyList<GameMediaEntry>> LoadScreenshotsAsync(
        Game game,
        GameCopy? selectedCopy = null,
        CancellationToken ct = default,
        Action<IReadOnlyList<GameMediaEntry>>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        var existing = await GetCachedScreenshotsAsync(game.Id, ct).ConfigureAwait(false);
        var readyPromotional = existing.Where(e =>
            e.Asset.Kind == GameMediaKind.PromotionalScreenshot
            && e.Asset.Availability == MediaAvailability.LocalReady
            && !string.IsNullOrWhiteSpace(e.Asset.LocalPath)
            && File.Exists(e.Asset.LocalPath)).ToArray();

        if (readyPromotional.Length >= 3)
            return existing;

        var gate = _gameGates.GetOrAdd(game.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            existing = await GetCachedScreenshotsAsync(game.Id, ct).ConfigureAwait(false);
            readyPromotional = existing.Where(e =>
                e.Asset.Kind == GameMediaKind.PromotionalScreenshot
                && e.Asset.Availability == MediaAvailability.LocalReady
                && !string.IsNullOrWhiteSpace(e.Asset.LocalPath)
                && File.Exists(e.Asset.LocalPath)).ToArray();
            if (readyPromotional.Length >= 3)
                return existing;

            try
            {
                await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.CatalogQuery, MediaRequestTrigger.Selection, ct).ConfigureAwait(false);
                await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload, MediaRequestTrigger.Selection, ct).ConfigureAwait(false);
            }
            catch (MediaPolicyDeniedException)
            {
                return existing;
            }

            var (context, candidates) = await FindScreenshotCandidatesAsync(game, selectedCopy, ct).ConfigureAwait(false);
            if (context is null || candidates.Count == 0)
                return existing;

            var storedIds = existing
                .Where(e => e.Link.Provider == context.Provider
                    && e.Link.ExternalProductId == context.ExternalProductId
                    && e.Asset.Availability == MediaAvailability.LocalReady)
                .Select(e => e.Link.ProviderMediaId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);

            foreach (var candidate in candidates.Take(MaxScreenshotsPerGame))
            {
                ct.ThrowIfCancellationRequested();
                if (candidate.ProviderMediaId is { } mid && storedIds.Contains(mid)) continue;
                if (candidate.SourceUri is null) continue;

                var tempFile = _fileStore.CreateTransferPath();
                try
                {
                    if (!await DownloadToFileAsync(candidate.SourceUri, tempFile, ct).ConfigureAwait(false))
                        continue;

                    var asset = await _fileStore.ImportLocalAsync(
                        tempFile,
                        GameMediaKind.PromotionalScreenshot,
                        MediaStorageKind.Managed,
                        ct).ConfigureAwait(false);
                    var assetWithSource = asset with { SourceUri = candidate.SourceUri };
                    await _store.SaveMediaAsync(context, assetWithSource, candidate, pinned: false, ct).ConfigureAwait(false);
                    if (candidate.ProviderMediaId is { } savedId) storedIds.Add(savedId);

                    if (onProgress is not null)
                    {
                        var snapshot = await GetCachedScreenshotsAsync(game.Id, ct).ConfigureAwait(false);
                        onProgress(snapshot);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    AppDiagnosticsLog.Warning("CoreMediaGalleryService", $"Failed to cache screenshot for {game.Title}.", ex);
                }
                finally
                {
                    if (File.Exists(tempFile)) try { File.Delete(tempFile); } catch { }
                }
            }

            return await GetCachedScreenshotsAsync(game.Id, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(MediaQueryContext? Context, IReadOnlyList<MediaCandidate> Candidates)> FindScreenshotCandidatesAsync(
        Game game,
        GameCopy? selectedCopy,
        CancellationToken ct)
    {
        // 1. Xbox copy
        var xboxCopy = selectedCopy is { Store: "Xbox", IsRetired: false } ? selectedCopy
            : game.SourceCopies.FirstOrDefault(c => c is { Store: "Xbox", IsRetired: false });
        if (xboxCopy is not null && XboxStoreMediaProvider.CatalogIdentity(xboxCopy.CatalogItemId, xboxCopy.ExternalId) is not null)
        {
            try
            {
                var ctx = await _store.CaptureMediaQueryAsync(game.Id, xboxCopy.Id, XboxStoreMediaProvider.ProviderName, ct).ConfigureAwait(false);
                var list = await _xboxMedia.FindCandidatesAsync(ctx, ct).ConfigureAwait(false);
                if (list.Count > 0) return (ctx, list);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        // 2. Steam copy or exact-title Steam match
        var steamCopy = selectedCopy is { Store: "Steam", IsRetired: false } ? selectedCopy
            : game.SourceCopies.FirstOrDefault(c => c is { Store: "Steam", IsRetired: false });
        var steamAppId = steamCopy?.ExternalId ?? await ResolveSteamAppIdAsync(game, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(steamAppId))
        {
            try
            {
                var ctx = await _store.CaptureMediaQueryAsync(game.Id, steamCopy?.Id, "Steam", ct).ConfigureAwait(false);
                var list = await _steamScreenshots.FindCandidatesAsync(ctx, ct).ConfigureAwait(false);
                if (list.Count > 0) return (ctx, list);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        // 3. Battle.net
        var bnetCopy = selectedCopy is { Store: "BattleNet", IsRetired: false } ? selectedCopy
            : game.SourceCopies.FirstOrDefault(c => c is { Store: "BattleNet", IsRetired: false });
        if (bnetCopy is not null)
        {
            try
            {
                var ctx = await _store.CaptureMediaQueryAsync(game.Id, bnetCopy.Id, BattleNetScreenshotProvider.ProviderName, ct).ConfigureAwait(false);
                var list = await _battleNetScreenshots.FindCandidatesAsync(ctx, ct).ConfigureAwait(false);
                if (list.Count > 0) return (ctx, list);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        // 4. Epic Store
        var epicCopy = selectedCopy is { Store: "Epic", IsRetired: false } ? selectedCopy
            : game.SourceCopies.FirstOrDefault(c => c is { Store: "Epic", IsRetired: false });
        if (epicCopy is not null)
        {
            try
            {
                var ctx = await _store.CaptureMediaQueryAsync(game.Id, epicCopy.Id, EpicStoreScreenshotProvider.ProviderName, ct).ConfigureAwait(false);
                var list = await _epicScreenshots.FindCandidatesAsync(ctx, ct).ConfigureAwait(false);
                if (list.Count > 0) return (ctx, list);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        return (null, Array.Empty<MediaCandidate>());
    }

    private async Task<bool> DownloadToFileAsync(Uri sourceUri, string destinationPath, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, sourceUri);
        using var response = await _downloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return false;
        if (response.Content.Headers.ContentLength is > MaxScreenshotBytes) return false;

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaxScreenshotBytes) return false;
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return total >= 256;
    }

    private static IReadOnlyList<GameMediaEntry> FilterScreenshots(IReadOnlyList<GameMediaEntry> entries) =>
        entries
            .Where(e => e.Asset.Kind is GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
            .OrderByDescending(e => e.Link.IsPinned)
            .ThenBy(e => e.Link.SortOrder)
            .ThenBy(e => e.Link.Id)
            .ToArray();

    public void Dispose()
    {
        _steamScreenshots.Dispose();
        _steamSearch.Dispose();
        _gogArtwork.Dispose();
        _epicScreenshots.Dispose();
        _xboxMedia.Dispose();
        _titleLogos.Dispose();
        _downloadHttp.Dispose();
    }
}
