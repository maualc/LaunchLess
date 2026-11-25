using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Media;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services;

public sealed record SteamAutofillMedia(
    uint AppId,
    string? LocalBackgroundPath,
    string? BackgroundSourceUrl,
    string? LocalLogoPath,
    string? LogoSourceUrl,
    string? LocalCoverPath = null)
{
    public bool HasArtwork => !string.IsNullOrWhiteSpace(LocalCoverPath)
        || !string.IsNullOrWhiteSpace(LocalBackgroundPath)
        || !string.IsNullOrWhiteSpace(LocalLogoPath);
}

public sealed record SteamAutofillResult(
    uint AppId,
    string Title,
    string? LocalCoverPath,
    string? Tags,
    string? Platform,
    SteamStoreMetadata? Metadata,
    string? LocalBackgroundPath = null,
    string? BackgroundSourceUrl = null,
    string? LocalLogoPath = null,
    string? LogoSourceUrl = null)
{
    public SteamAutofillMedia ToMedia() => new(
        AppId,
        LocalBackgroundPath,
        BackgroundSourceUrl,
        LocalLogoPath,
        LogoSourceUrl,
        LocalCoverPath);
}

public sealed class SteamAddGameLookupService : IDisposable
{
    private const long MaximumCoverBytes = 10L * 1024 * 1024;
    private const int MaximumSteamCmdBytes = 2 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SteamStoreAppSearchService _search;
    private readonly SteamWebApiClient _steamApi;
    private readonly string _coversRoot;
    private readonly string _heroesRoot;
    private readonly string _logosRoot;
    private readonly ConcurrentDictionary<uint, BitmapSource?> _thumbnailCache = new();
    private readonly SemaphoreSlim _thumbnailConcurrency = new(4, 4);

    public SteamAddGameLookupService(string dataRoot, HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("add-game"));
        _search = new SteamStoreAppSearchService(_http);
        _steamApi = new SteamWebApiClient(_http);
        var fullMediaRoot = Path.Combine(Path.GetFullPath(dataRoot), "Media");
        _coversRoot = Path.Combine(fullMediaRoot, "Covers");
        _heroesRoot = Path.Combine(fullMediaRoot, "Heroes");
        _logosRoot = Path.Combine(fullMediaRoot, "Logos");
    }

    public Task<IReadOnlyList<SteamStoreSearchMatch>> SearchAsync(
        string query,
        int limit = 10,
        CancellationToken cancellationToken = default) =>
        _search.SearchMatchesAsync(query, limit, cancellationToken);

    public async Task<BitmapSource?> LoadThumbnailAsync(
        SteamStoreSearchMatch match,
        CancellationToken cancellationToken = default)
    {
        if (_thumbnailCache.TryGetValue(match.AppId, out var cached))
            return cached;

        await _thumbnailConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_thumbnailCache.TryGetValue(match.AppId, out cached))
                return cached;

            var localExisting = FindExistingPortraitCover(match.AppId, cancellationToken);
            if (localExisting is not null)
            {
                var localBitmap = TryDecodeThumbnail(localExisting);
                if (localBitmap is not null)
                {
                    _thumbnailCache[match.AppId] = localBitmap;
                    return localBitmap;
                }
            }

            foreach (var candidateUrl in match.EnumeratePortraitCoverUrls())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var downloaded = await TryDownloadImageBytesAsync(candidateUrl, cancellationToken).ConfigureAwait(false);
                if (downloaded is null || !IsValidPortraitImage(downloaded, cancellationToken)) continue;
                var bitmap = TryDecodeThumbnail(downloaded);
                if (bitmap is not null)
                {
                    _thumbnailCache[match.AppId] = bitmap;
                    return bitmap;
                }
            }

            var fallbackHeader = await TryDownloadImageBytesAsync(match.HeaderImageUrl, cancellationToken).ConfigureAwait(false);
            if (fallbackHeader is not null)
            {
                var bitmap = TryDecodeThumbnail(fallbackHeader);
                if (bitmap is not null)
                {
                    _thumbnailCache[match.AppId] = bitmap;
                    return bitmap;
                }
            }

            return null;
        }
        finally
        {
            _thumbnailConcurrency.Release();
        }
    }

    public async Task<SteamAutofillResult> FetchAutofillAsync(
        SteamStoreSearchMatch match,
        CancellationToken cancellationToken = default)
    {
        var metadataTask = FetchMetadataSafeAsync(match.AppId, cancellationToken);
        var artworkTask = FetchArtworkAsync(match, true, true, true, cancellationToken);
        await Task.WhenAll(metadataTask, artworkTask).ConfigureAwait(false);

        var metadata = await metadataTask.ConfigureAwait(false);
        var artwork = await artworkTask.ConfigureAwait(false);

        string? tags = null;
        if (metadata is not null
            && metadata.Fields.TryGetValue(GameMetadataField.Genres, out var genresRaw)
            && !string.IsNullOrWhiteSpace(genresRaw))
        {
            var genres = genresRaw
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();
            if (genres.Length > 0)
                tags = string.Join(", ", genres);
        }

        return new SteamAutofillResult(
            match.AppId,
            match.Name,
            artwork.LocalCoverPath,
            tags,
            "Windows",
            metadata,
            artwork.LocalBackgroundPath,
            artwork.BackgroundSourceUrl,
            artwork.LocalLogoPath,
            artwork.LogoSourceUrl);
    }

    internal async Task<SteamAutofillMedia> FetchArtworkAsync(uint appId, bool cover, bool background, bool logo,
        CancellationToken cancellationToken)
    {
        SteamStoreSearchMatch? match = null;
        if ((cover && FindExistingPortraitCover(appId, cancellationToken) is null)
            || (background && FindExistingHeroBanner(appId, cancellationToken) is null))
        {
            try { match = await _search.GetAppArtworkAsync(appId, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested
                && error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException) { }
        }
        return await FetchArtworkAsync(match ?? new SteamStoreSearchMatch(appId, string.Empty),
            cover, background, logo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SteamAutofillMedia> FetchArtworkAsync(SteamStoreSearchMatch match,
        bool cover, bool background, bool logo, CancellationToken cancellationToken)
    {
        var steamCmdAssets = new Lazy<Task<SteamCmdLibraryAssets?>>(
            () => FetchSteamCmdLibraryAssetsSafeAsync(match.AppId, cancellationToken));
        var coverTask = cover ? EnsureLocalCoverAsync(match, cancellationToken) : Task.FromResult<string?>(null);
        var heroTask = background ? EnsureLocalHeroAsync(match, steamCmdAssets, cancellationToken) : Task.FromResult<SavedArtwork?>(null);
        var logoTask = logo ? EnsureLocalLogoAsync(match, steamCmdAssets, cancellationToken) : Task.FromResult<SavedArtwork?>(null);
        await Task.WhenAll(coverTask, heroTask, logoTask).ConfigureAwait(false);
        var hero = await heroTask.ConfigureAwait(false);
        var titleLogo = await logoTask.ConfigureAwait(false);
        return new SteamAutofillMedia(match.AppId, hero?.LocalPath, hero?.SourceUrl, titleLogo?.LocalPath,
            titleLogo?.SourceUrl, await coverTask.ConfigureAwait(false));
    }

    private async Task<SteamStoreMetadata?> FetchMetadataSafeAsync(uint appId, CancellationToken cancellationToken)
    {
        try
        {
            return await _steamApi.GetStoreMetadataAsync(appId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> EnsureLocalCoverAsync(SteamStoreSearchMatch match, CancellationToken cancellationToken)
    {
        var existing = FindExistingPortraitCover(match.AppId, cancellationToken);
        if (existing is not null) return existing;

        Directory.CreateDirectory(_coversRoot);
        var appIdText = match.AppId.ToString(CultureInfo.InvariantCulture);

        foreach (var candidateUrl in match.EnumeratePortraitCoverUrls())
        {
            var saved = await TrySaveCoverFromUrlAsync(match.AppId, appIdText, candidateUrl, requirePortrait: true, cancellationToken).ConfigureAwait(false);
            if (saved is not null) return saved;
        }

        return await TrySaveCoverFromUrlAsync(match.AppId, appIdText, match.HeaderImageUrl, requirePortrait: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SavedArtwork?> EnsureLocalHeroAsync(
        SteamStoreSearchMatch match,
        Lazy<Task<SteamCmdLibraryAssets?>> steamCmdAssets,
        CancellationToken cancellationToken)
    {
        var existing = FindExistingHeroBanner(match.AppId, cancellationToken);
        if (existing is not null) return new SavedArtwork(existing, null);

        Directory.CreateDirectory(_heroesRoot);
        var appIdText = match.AppId.ToString(CultureInfo.InvariantCulture);

        foreach (var candidateUrl in match.EnumerateHeroBannerUrls())
        {
            var saved = await TrySaveArtworkFromUrlAsync(_heroesRoot, appIdText, candidateUrl, requireLandscape: true, requirePng: false, cancellationToken).ConfigureAwait(false);
            if (saved is not null) return new SavedArtwork(saved, candidateUrl);
        }

        var steamCmd = await steamCmdAssets.Value.ConfigureAwait(false);
        if (steamCmd is not null)
        {
            foreach (var candidateUrl in steamCmd.HeroUrls)
            {
                var saved = await TrySaveArtworkFromUrlAsync(_heroesRoot, appIdText, candidateUrl, requireLandscape: true, requirePng: false, cancellationToken).ConfigureAwait(false);
                if (saved is not null) return new SavedArtwork(saved, candidateUrl);
            }
        }

        foreach (var fallbackUrl in match.EnumerateHeroFallbackUrls())
        {
            var saved = await TrySaveArtworkFromUrlAsync(_heroesRoot, appIdText, fallbackUrl, requireLandscape: true, requirePng: false, cancellationToken).ConfigureAwait(false);
            if (saved is not null) return new SavedArtwork(saved, fallbackUrl);
        }

        return null;
    }

    private async Task<SavedArtwork?> EnsureLocalLogoAsync(
        SteamStoreSearchMatch match,
        Lazy<Task<SteamCmdLibraryAssets?>> steamCmdAssets,
        CancellationToken cancellationToken)
    {
        var existing = FindExistingLogo(match.AppId, cancellationToken);
        if (existing is not null) return new SavedArtwork(existing, null);

        Directory.CreateDirectory(_logosRoot);
        var appIdText = match.AppId.ToString(CultureInfo.InvariantCulture);

        foreach (var candidateUrl in match.EnumerateLogoUrls())
        {
            var saved = await TrySaveArtworkFromUrlAsync(_logosRoot, appIdText, candidateUrl, requireLandscape: false, requirePng: true, cancellationToken).ConfigureAwait(false);
            if (saved is not null) return new SavedArtwork(saved, candidateUrl);
        }

        var steamCmd = await steamCmdAssets.Value.ConfigureAwait(false);
        if (steamCmd is not null)
        {
            foreach (var candidateUrl in steamCmd.LogoUrls)
            {
                var saved = await TrySaveArtworkFromUrlAsync(_logosRoot, appIdText, candidateUrl, requireLandscape: false, requirePng: true, cancellationToken).ConfigureAwait(false);
                if (saved is not null) return new SavedArtwork(saved, candidateUrl);
            }
        }

        return null;
    }

    private async Task<string?> TrySaveCoverFromUrlAsync(
        uint appId,
        string appIdText,
        string candidateUrl,
        bool requirePortrait,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = await TryDownloadImageBytesAsync(candidateUrl, cancellationToken).ConfigureAwait(false);
        if (bytes is null) return null;

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var validated = MediaImageValidator.Validate(stream, cancellationToken);
            if (requirePortrait && !IsPortraitAspect(validated.Width, validated.Height))
                return null;

            var destination = Path.Combine(_coversRoot, $"steam-{appIdText}{validated.Extension}");
            var tempPath = Path.Combine(_coversRoot, $"steam-{appIdText}.{Guid.NewGuid():N}.part");
            try
            {
                await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, destination, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            foreach (var extension in new[] { ".jpg", ".png", ".bmp", ".gif" })
            {
                if (extension.Equals(validated.Extension, StringComparison.OrdinalIgnoreCase)) continue;
                var stale = Path.Combine(_coversRoot, $"steam-{appIdText}{extension}");
                if (!File.Exists(stale)) continue;
                try { File.Delete(stale); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            var preview = TryDecodeThumbnail(bytes);
            if (preview is not null) _thumbnailCache[appId] = preview;

            return destination;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TrySaveArtworkFromUrlAsync(
        string directory,
        string appIdText,
        string candidateUrl,
        bool requireLandscape,
        bool requirePng,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = await TryDownloadImageBytesAsync(candidateUrl, cancellationToken).ConfigureAwait(false);
        if (bytes is null) return null;

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var validated = MediaImageValidator.Validate(stream, cancellationToken);
            if (requireLandscape && !IsLandscapeAspect(validated.Width, validated.Height))
                return null;
            if (requirePng && !validated.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
                return null;

            var destination = Path.Combine(directory, $"steam-{appIdText}{validated.Extension}");
            var tempPath = Path.Combine(directory, $"steam-{appIdText}.{Guid.NewGuid():N}.part");
            try
            {
                await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, destination, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            foreach (var extension in new[] { ".jpg", ".png", ".bmp", ".gif" })
            {
                if (extension.Equals(validated.Extension, StringComparison.OrdinalIgnoreCase)) continue;
                var stale = Path.Combine(directory, $"steam-{appIdText}{extension}");
                if (!File.Exists(stale)) continue;
                try { File.Delete(stale); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            return destination;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private string? FindExistingPortraitCover(uint appId, CancellationToken cancellationToken)
    {
        var appIdText = appId.ToString(CultureInfo.InvariantCulture);
        if (Directory.Exists(_coversRoot))
        {
            foreach (var extension in new[] { ".jpg", ".png", ".bmp", ".gif" })
            {
                var path = Path.Combine(_coversRoot, $"steam-{appIdText}{extension}");
                if (!File.Exists(path)) continue;
                if (IsValidPortraitFile(path, cancellationToken)) return path;
            }
        }

        var installed = GameArtworkResolver.ForSteamApp(appIdText, "library_600x900.jpg");
        if (!string.IsNullOrWhiteSpace(installed)
            && File.Exists(installed)
            && (!Uri.TryCreate(installed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            && IsValidPortraitFile(installed, cancellationToken))
        {
            return installed;
        }

        return null;
    }

    private string? FindExistingHeroBanner(uint appId, CancellationToken cancellationToken)
    {
        var appIdText = appId.ToString(CultureInfo.InvariantCulture);
        if (Directory.Exists(_heroesRoot))
        {
            foreach (var extension in new[] { ".jpg", ".png", ".bmp", ".gif" })
            {
                var path = Path.Combine(_heroesRoot, $"steam-{appIdText}{extension}");
                if (!File.Exists(path)) continue;
                if (IsValidLandscapeFile(path, cancellationToken)) return path;
            }
        }

        var installed = GameArtworkResolver.SteamLibraryHero(appIdText);
        if (!string.IsNullOrWhiteSpace(installed)
            && File.Exists(installed)
            && (!Uri.TryCreate(installed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            && IsValidLandscapeFile(installed, cancellationToken))
        {
            return installed;
        }

        return null;
    }

    private string? FindExistingLogo(uint appId, CancellationToken cancellationToken)
    {
        var appIdText = appId.ToString(CultureInfo.InvariantCulture);
        if (Directory.Exists(_logosRoot))
        {
            var path = Path.Combine(_logosRoot, $"steam-{appIdText}.png");
            if (File.Exists(path) && IsValidLogoFile(path, cancellationToken))
                return path;
        }

        var installed = GameArtworkResolver.SteamLibraryLogo(appIdText);
        if (!string.IsNullOrWhiteSpace(installed)
            && File.Exists(installed)
            && (!Uri.TryCreate(installed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            && IsValidLogoFile(installed, cancellationToken))
        {
            return installed;
        }

        return null;
    }

    private static bool IsPortraitAspect(int width, int height) =>
        width > 0 && height > 0 && (double)width / height < 1.2;

    private static bool IsLandscapeAspect(int width, int height) =>
        width > 0 && height > 0 && (double)width / height >= 1.2;

    private static bool IsValidPortraitFile(string path, CancellationToken cancellationToken)
    {
        try
        {
            var validated = MediaImageValidator.Validate(path, cancellationToken);
            return IsPortraitAspect(validated.Width, validated.Height);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidLandscapeFile(string path, CancellationToken cancellationToken)
    {
        try
        {
            var validated = MediaImageValidator.Validate(path, cancellationToken);
            return IsLandscapeAspect(validated.Width, validated.Height);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidLogoFile(string path, CancellationToken cancellationToken)
    {
        try
        {
            var validated = MediaImageValidator.Validate(path, cancellationToken);
            return validated.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidPortraitImage(byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var validated = MediaImageValidator.Validate(stream, cancellationToken);
            return IsPortraitAspect(validated.Width, validated.Height);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<SteamCmdLibraryAssets?> FetchSteamCmdLibraryAssetsSafeAsync(uint appId, CancellationToken cancellationToken)
    {
        var appIdText = appId.ToString(CultureInfo.InvariantCulture);
        var uri = new Uri($"https://api.steamcmd.net/v1/info/{appIdText}");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var finalUri = response.RequestMessage?.RequestUri ?? uri;
            if (!response.IsSuccessStatusCode
                || finalUri.Scheme != Uri.UriSchemeHttps
                || !finalUri.IdnHost.Equals("api.steamcmd.net", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentLength is > MaximumSteamCmdBytes)
            {
                return null;
            }

            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (output.Length + read > MaximumSteamCmdBytes) return null;
                await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }

            if (output.Length == 0) return null;
            using var document = JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = 24 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty(appIdText, out var app) || app.ValueKind != JsonValueKind.Object
                || !app.TryGetProperty("common", out var common) || common.ValueKind != JsonValueKind.Object
                || !common.TryGetProperty("library_assets_full", out var assets) || assets.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var preferredLanguage = LocalizationService.SteamLanguage;
            var heroUrls = ExtractSteamCmdAssetUrls(assets, "library_hero", appIdText, preferredLanguage);
            var logoUrls = ExtractSteamCmdAssetUrls(assets, "library_logo", appIdText, preferredLanguage);
            return new SteamCmdLibraryAssets(heroUrls, logoUrls);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ExtractSteamCmdAssetUrls(
        JsonElement assets,
        string assetKey,
        string appIdText,
        string preferredLanguage)
    {
        if (!assets.TryGetProperty(assetKey, out var asset) || asset.ValueKind != JsonValueKind.Object)
            return [];

        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sizeProperty in new[] { "image2x", "image" })
        {
            if (!asset.TryGetProperty(sizeProperty, out var byLanguage) || byLanguage.ValueKind != JsonValueKind.Object)
                continue;

            var orderedCandidates = new List<string?>();
            if (!string.IsNullOrWhiteSpace(preferredLanguage)
                && byLanguage.TryGetProperty(preferredLanguage, out var preferredProp)
                && preferredProp.ValueKind == JsonValueKind.String)
            {
                orderedCandidates.Add(preferredProp.GetString());
            }

            if (!string.Equals(preferredLanguage, "english", StringComparison.OrdinalIgnoreCase)
                && byLanguage.TryGetProperty("english", out var englishProp)
                && englishProp.ValueKind == JsonValueKind.String)
            {
                orderedCandidates.Add(englishProp.GetString());
            }

            foreach (var prop in byLanguage.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    orderedCandidates.Add(prop.Value.GetString());
            }

            foreach (var relativePath in orderedCandidates)
            {
                var url = BuildHashedSteamAssetUrl(appIdText, relativePath);
                if (url is not null && seen.Add(url))
                    urls.Add(url);
            }
        }

        return urls;
    }

    private static string? BuildHashedSteamAssetUrl(string appIdText, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var trimmed = relativePath.Trim().TrimStart('/');
        if (trimmed.Length == 0
            || trimmed.Length > 256
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.Contains('?', StringComparison.Ordinal)
            || trimmed.Contains('#', StringComparison.Ordinal))
        {
            return null;
        }

        var candidate = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appIdText}/{trimmed}";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IdnHost.Equals("shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    private async Task<byte[]?> TryDownloadImageBytesAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !IsSteamArtworkHost(uri.IdnHost))
            return null;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var finalUri = response.RequestMessage?.RequestUri ?? uri;
            if (!response.IsSuccessStatusCode
                || finalUri.Scheme != Uri.UriSchemeHttps
                || !IsSteamArtworkHost(finalUri.IdnHost)
                || response.Content.Headers.ContentLength is > MaximumCoverBytes
                || (response.Content.Headers.ContentType?.MediaType is { } mediaType
                    && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (output.Length + read > MaximumCoverBytes) return null;
                await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }

            return output.Length > 0 ? output.ToArray() : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? TryDecodeThumbnail(string filePath)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 180;
            bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? TryDecodeThumbnail(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 180;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSteamArtworkHost(string host) =>
        host.Equals("steamstatic.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase)
        || host.Equals("media.steampowered.com", StringComparison.OrdinalIgnoreCase);

    private sealed record SavedArtwork(string LocalPath, string? SourceUrl);

    private sealed record SteamCmdLibraryAssets(IReadOnlyList<string> HeroUrls, IReadOnlyList<string> LogoUrls);

    public void Dispose()
    {
        _thumbnailConcurrency.Dispose();
        _steamApi.Dispose();
        _search.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
