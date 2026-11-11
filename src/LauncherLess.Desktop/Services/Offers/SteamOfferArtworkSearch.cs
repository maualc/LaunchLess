using HtmlAgilityPack;
using LauncherLess.Desktop.Services.Media;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>Looks up a portrait Steam library cover only after the offer's own artwork is unavailable.</summary>
public sealed class SteamOfferArtworkSearch : IDisposable
{
    private const string SearchUrl = "https://store.steampowered.com/search/";
    private const long MaximumCoverBytes = 20L * 1024 * 1024;
    private const int MaximumCachedCovers = 400;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cacheRoot;
    private readonly SemaphoreSlim _requestLimit = new(2, 2);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _appIdsByTitle = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _coversByAppId = new(StringComparer.Ordinal);
    private int _disposed;

    public SteamOfferArtworkSearch(string dataRoot, HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _cacheRoot = Path.Combine(Path.GetFullPath(dataRoot), "Cache", "OfferArtwork");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("offers"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
    }

    public Task<string?> FindSteamAppIdAsync(string title, string? confirmedAppId, CancellationToken cancellationToken = default)
    {
        if (uint.TryParse(confirmedAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var confirmed) && confirmed > 0)
            return Task.FromResult<string?>(confirmed.ToString(CultureInfo.InvariantCulture));

        var normalizedTitle = OfferPopularityCatalog.NormalizeTitle(title);
        if (normalizedTitle.Length == 0 || Volatile.Read(ref _disposed) != 0)
            return Task.FromResult<string?>(null);

        var lookup = _appIdsByTitle.GetOrAdd(normalizedTitle, _ => new Lazy<Task<string?>>(
            () => SearchExactTitleAsync(title), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        return lookup.WaitAsync(cancellationToken);
    }

    public async Task<string?> ResolvePortraitSourceAsync(string title, string? confirmedAppId, CancellationToken cancellationToken = default)
    {
        var appId = await FindSteamAppIdAsync(title, confirmedAppId, cancellationToken).ConfigureAwait(false);
        if (appId is null) return null;
        var cover = _coversByAppId.GetOrAdd(appId, id => new Lazy<Task<string?>>(
            () => Task.Run(() => DownloadSteamCoverAsync(id)), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        return await cover.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> SearchExactTitleAsync(string title)
    {
        try
        {
            await _requestLimit.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var uri = OfferHttp.WithQuery(SearchUrl,
                [
                    new("term", title),
                    new("category1", "998"),
                    new("l", "english")
                ]);
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var finalUri = response.RequestMessage?.RequestUri;
                if (!response.IsSuccessStatusCode || finalUri is null
                    || !finalUri.Host.Equals("store.steampowered.com", StringComparison.OrdinalIgnoreCase)
                    || response.Content.Headers.ContentLength is > OfferHttp.MaxResponseBytes)
                    return null;

                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var output = new MemoryStream();
                var buffer = new byte[32 * 1024];
                while (true)
                {
                    var read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (output.Length + read > OfferHttp.MaxResponseBytes) return null;
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                }

                return ParseExactMatch(output.ToArray(), title);
            }
            finally { _requestLimit.Release(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return null; }
        catch (TaskCanceledException) { return null; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or
            System.Xml.XPath.XPathException)
        {
            return null;
        }
    }

    private async Task<string?> DownloadSteamCoverAsync(string appId)
    {
        try
        {
            var installedCover = GameArtworkResolver.ForSteamApp(appId, "library_600x900.jpg");
            if (installedCover is not null && File.Exists(installedCover)
                && (!Uri.TryCreate(installedCover, UriKind.Absolute, out var installedUri)
                    || installedUri.Scheme is not ("http" or "https")))
            {
                try
                {
                    var dimensions = MediaImageValidator.Validate(installedCover, _lifetime.Token);
                    if ((double)dimensions.Width / dimensions.Height < 1.2) return installedCover;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or FormatException) { }
            }

            Directory.CreateDirectory(_cacheRoot);
            var cached = FindCachedCover(appId);
            if (cached is not null) return cached;

            await _requestLimit.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                cached = FindCachedCover(appId);
                if (cached is not null) return cached;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var uri = new Uri($"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/library_600x900.jpg");
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var finalUri = response.RequestMessage?.RequestUri;
                if (!response.IsSuccessStatusCode || finalUri is null || !IsSteamArtworkHost(finalUri.Host)
                    || response.Content.Headers.ContentLength is > MaximumCoverBytes
                    || response.Content.Headers.ContentType?.MediaType is { } mediaType && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    return null;

                var temporaryPath = Path.Combine(_cacheRoot, appId + "." + Guid.NewGuid().ToString("N") + ".part");
                try
                {
                    await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
                    await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        var buffer = new byte[64 * 1024];
                        long total = 0;
                        while (true)
                        {
                            var read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                            if (read == 0) break;
                            total += read;
                            if (total > MaximumCoverBytes) return null;
                            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                        }
                    }

                    var format = MediaImageValidator.Validate(temporaryPath, _lifetime.Token);
                    if ((double)format.Width / format.Height >= 1.2) return null;
                    var destination = Path.Combine(_cacheRoot, appId + format.Extension);
                    File.Move(temporaryPath, destination, overwrite: true);
                    TrimCache();
                    return destination;
                }
                finally
                {
                    try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            finally { _requestLimit.Release(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return null; }
        catch (TaskCanceledException) { return null; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            UnauthorizedAccessException or InvalidOperationException or FormatException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private string? FindCachedCover(string appId)
    {
        if (!Directory.Exists(_cacheRoot)) return null;
        foreach (var extension in new[] { ".jpg", ".png", ".bmp", ".gif" })
        {
            var path = Path.Combine(_cacheRoot, appId + extension);
            if (!File.Exists(path)) continue;
            try
            {
                var dimensions = MediaImageValidator.Validate(path, _lifetime.Token);
                if ((double)dimensions.Width / dimensions.Height < 1.2) return path;
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or FormatException)
            {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return null;
    }

    private void TrimCache()
    {
        try
        {
            var files = Directory.EnumerateFiles(_cacheRoot)
                .Where(path => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"^[0-9]+\.(jpg|png|bmp|gif)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToArray();
            foreach (var file in files.Skip(MaximumCachedCovers))
            {
                try { file.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static bool IsSteamArtworkHost(string host) =>
        host.Equals("steamstatic.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase);

    private static string? ParseExactMatch(byte[] body, string title)
    {
        var document = new HtmlDocument { OptionFixNestedTags = true, OptionAutoCloseOnEnd = true };
        document.LoadHtml(Encoding.UTF8.GetString(body));
        var container = document.DocumentNode.SelectSingleNode("//*[@id='search_resultsRows']")
            ?? document.DocumentNode.SelectSingleNode("//*[@id='search_result_container']");
        var rows = container?.SelectNodes(".//a[contains(concat(' ',normalize-space(@class),' '),' search_result_row ')]");
        if (rows is null) return null;

        var expectedTitle = OfferPopularityCatalog.NormalizeTitle(title);
        foreach (var row in rows)
        {
            var candidateTitle = HtmlEntity.DeEntitize(row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' title ')]")?.InnerText ?? string.Empty).Trim();
            if (!OfferPopularityCatalog.NormalizeTitle(candidateTitle).Equals(expectedTitle, StringComparison.Ordinal)) continue;
            var href = row.GetAttributeValue("href", string.Empty);
            if (!Uri.TryCreate(new Uri("https://store.steampowered.com/"), href, out var productUri)
                || !productUri.Host.Equals("store.steampowered.com", StringComparison.OrdinalIgnoreCase)) continue;
            var segments = productUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && segments[0].Equals("app", StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                return appId.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        if (_ownsHttp) _http.Dispose();
    }
}
