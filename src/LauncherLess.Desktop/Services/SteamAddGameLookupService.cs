using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Media;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services;

public sealed record SteamAutofillResult(
    uint AppId,
    string Title,
    string? LocalCoverPath,
    string? Tags,
    string? Platform,
    SteamStoreMetadata? Metadata);

public sealed class SteamAddGameLookupService : IDisposable
{
    private const long MaximumCoverBytes = 10L * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SteamStoreAppSearchService _search;
    private readonly SteamWebApiClient _steamApi;
    private readonly string _coversRoot;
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
        _coversRoot = Path.Combine(Path.GetFullPath(dataRoot), "Media", "Covers");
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
        var coverTask = EnsureLocalCoverAsync(match, cancellationToken);
        await Task.WhenAll(metadataTask, coverTask).ConfigureAwait(false);

        var metadata = await metadataTask.ConfigureAwait(false);
        var localCoverPath = await coverTask.ConfigureAwait(false);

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
            localCoverPath,
            tags,
            "Windows",
            metadata);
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

    private static bool IsPortraitAspect(int width, int height) =>
        width > 0 && height > 0 && (double)width / height < 1.2;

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

    public void Dispose()
    {
        _thumbnailConcurrency.Dispose();
        _steamApi.Dispose();
        _search.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
