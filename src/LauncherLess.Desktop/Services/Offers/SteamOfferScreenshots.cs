using LauncherLess.Desktop.Services.Media;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>
/// The promotional screenshots Steam keeps for an app, for the detail of an offer. The game behind an offer is not in the library,
/// so nothing is added to it: the pictures live in a small cache on disk, bounded and kept for a month, and Steam is only asked
/// for what the cache lacks. Whoever may ask Steam (the Media settings) is decided by the caller.
/// </summary>
public sealed partial class SteamOfferScreenshots : IDisposable
{
    private const int MaximumCachedPictures = 180;
    private const long MaximumPictureBytes = 16L * 1024 * 1024;
    private const string CompleteMarker = ".complete";
    private static readonly TimeSpan Freshness = TimeSpan.FromDays(30);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SteamStoreScreenshotProvider _provider;
    private readonly string _cacheRoot;
    private readonly SemaphoreSlim _downloads = new(2, 2);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<uint, Lazy<Task<IReadOnlyList<string>>>> _loads = new();
    private int _disposed;

    public SteamOfferScreenshots(string dataRoot, HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _provider = new SteamStoreScreenshotProvider(_http);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("offers"));
        _cacheRoot = Path.Combine(Path.GetFullPath(dataRoot), "Cache", "OfferScreenshots");
    }

    /// <summary>What is already on disk for the app, in Steam's order. Nothing is asked of the network.</summary>
    public IReadOnlyList<string> GetCached(uint appId)
    {
        try
        {
            var directory = DirectoryOf(appId);
            return !Directory.Exists(directory) ? []
                : Directory.EnumerateFiles(directory).Where(IsPicture).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// The pictures of the app once the cache has been completed from Steam. The work is shared by everyone who asks for the same
    /// app, and a caller that stops waiting does not stop it; what could not be had is not remembered, so the next ask tries again.
    /// </summary>
    public async Task<IReadOnlyList<string>> LoadAsync(uint appId, CancellationToken cancellationToken = default)
    {
        if (appId == 0 || Volatile.Read(ref _disposed) != 0) return [];
        var load = _loads.GetOrAdd(appId, id => new Lazy<Task<IReadOnlyList<string>>>(
            () => Task.Run(() => FetchAsync(id)), LazyThreadSafetyMode.ExecutionAndPublication));
        return await load.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>> FetchAsync(uint appId)
    {
        var complete = false;
        try
        {
            var directory = DirectoryOf(appId);
            if (IsFresh(directory))
            {
                complete = true;
                Touch(directory);
                return GetCached(appId);
            }
            var candidates = await _provider.FindCandidatesAsync(new MediaQueryContext("offers", 0, null, "Steam",
                appId.ToString(CultureInfo.InvariantCulture), 0), _lifetime.Token).ConfigureAwait(false);
            Directory.CreateDirectory(directory);
            var kept = new List<string>();
            for (var order = 0; order < candidates.Count; order++)
            {
                var candidate = candidates[order];
                if (candidate.ProviderMediaId is not { } mediaId || !MediaIdPattern().IsMatch(mediaId)) continue;
                var stored = Directory.EnumerateFiles(directory, order.ToString("D2", CultureInfo.InvariantCulture) + "-" + mediaId + ".*")
                    .FirstOrDefault(IsPicture) ?? await DownloadAsync(directory, order, mediaId, candidate).ConfigureAwait(false);
                if (stored is not null) kept.Add(stored);
            }
            // a list that changed leaves pictures behind that are no longer in it
            foreach (var old in Directory.EnumerateFiles(directory).Where(IsPicture).Except(kept, StringComparer.OrdinalIgnoreCase).ToArray())
                TryDelete(old);
            if (kept.Count == candidates.Count)
            {
                await File.WriteAllTextAsync(Path.Combine(directory, CompleteMarker),
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), _lifetime.Token).ConfigureAwait(false);
                complete = true;
            }
            Touch(directory);
            TrimCache(directory);
            return GetCached(appId);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException
            or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Security.SecurityException)
        {
            return GetCached(appId);
        }
        finally
        {
            if (!complete) _loads.TryRemove(appId, out _);
        }
    }

    private async Task<string?> DownloadAsync(string directory, int order, string mediaId, MediaCandidate candidate)
    {
        if (candidate.SourceUri is not { } uri || !SteamStoreScreenshotProvider.IsApprovedScreenshotUri(uri)) return null;
        await _downloads.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaximumPictureBytes
                || response.RequestMessage?.RequestUri is { } finalUri && !SteamStoreScreenshotProvider.IsApprovedScreenshotUri(finalUri)
                || response.Content.Headers.ContentType?.MediaType is { } type && !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return null;
            await using (var input = await response.Content.ReadAsStreamAsync(_lifetime.Token).ConfigureAwait(false))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > MaximumPictureBytes) return null;
                    await output.WriteAsync(buffer.AsMemory(0, read), _lifetime.Token).ConfigureAwait(false);
                }
            }
            var format = MediaImageValidator.Validate(temporary, _lifetime.Token);
            var destination = Path.Combine(directory, order.ToString("D2", CultureInfo.InvariantCulture) + "-" + mediaId + format.Extension);
            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        // not a picture (what the decoders say about it depends on what it is)
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or FormatException
            or System.Runtime.InteropServices.COMException) { return null; }
        finally
        {
            _downloads.Release();
            TryDelete(temporary);
        }
    }

    // Whole apps go, the least recently used first, so a set of pictures is never left half there.
    private void TrimCache(string keep)
    {
        try
        {
            var apps = Directory.EnumerateDirectories(_cacheRoot)
                .Select(path => (Path: path, Count: Directory.EnumerateFiles(path).Count(IsPicture), Used: Directory.GetLastWriteTimeUtc(path)))
                .OrderByDescending(app => string.Equals(app.Path, keep, StringComparison.OrdinalIgnoreCase)).ThenByDescending(app => app.Used)
                .ToArray();
            var total = 0;
            foreach (var app in apps)
            {
                total += app.Count;
                if (total <= MaximumCachedPictures || string.Equals(app.Path, keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { Directory.Delete(app.Path, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Touch(string directory)
    {
        try { Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsFresh(string directory)
    {
        var marker = Path.Combine(directory, CompleteMarker);
        return File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < Freshness;
    }

    private static bool IsPicture(string path) =>
        Path.GetExtension(path) is { } extension
        && (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase) || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase))
        && new FileInfo(path).Length > 0;

    private string DirectoryOf(uint appId) => Path.Combine(_cacheRoot, appId.ToString(CultureInfo.InvariantCulture));

    [GeneratedRegex("^[0-9A-Za-z_-]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex MediaIdPattern();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        if (_ownsHttp) _http.Dispose();
    }
}
