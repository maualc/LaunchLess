using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>
/// The title logo Steam keeps for an app, for the offers of Console. A logo is kept on disk once found, and so is "Steam has none"
/// (for a month), so the offers show their logos at once on the next visit and the next session. Steam is only asked as far as the
/// caller allows (the Media settings); what a failed request leaves undecided is not remembered, so it is tried again later.
/// </summary>
public sealed class SteamOfferLogos : IDisposable
{
    private const long MaximumBytes = 2L * 1024 * 1024;
    private const int MaximumCachedLogos = 300;
    private static readonly TimeSpan MissingLifetime = TimeSpan.FromDays(30);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cacheRoot;
    private readonly SemaphoreSlim _downloads = new(3, 3);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<uint, Lazy<Task<string?>>> _loads = new();
    private int _disposed;

    public SteamOfferLogos(string dataRoot, HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("offers"));
        _cacheRoot = Path.Combine(Path.GetFullPath(dataRoot), "Cache", "OfferLogos");
    }

    /// <summary>The logo of the app when it is already on disk.</summary>
    public string? GetCached(uint appId)
    {
        try
        {
            var path = LogoPath(appId);
            return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether Steam is known to have no logo for the app (it said so within the last month).</summary>
    public bool IsKnownMissing(uint appId)
    {
        try
        {
            var marker = MissingPath(appId);
            return File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < MissingLifetime;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The logo of the app on disk, downloaded when it is not there yet; null when Steam has none (see <see cref="IsKnownMissing"/>)
    /// or could not be asked. The work is shared by everyone who asks for the same app, and a caller that stops waiting does not
    /// stop it.
    /// </summary>
    public async Task<string?> LoadAsync(uint appId, CancellationToken cancellationToken = default)
    {
        if (appId == 0 || Volatile.Read(ref _disposed) != 0) return null;
        if (GetCached(appId) is { } cached) return cached;
        if (IsKnownMissing(appId)) return null;
        var load = _loads.GetOrAdd(appId, id => new Lazy<Task<string?>>(
            () => Task.Run(() => DownloadAsync(id)), LazyThreadSafetyMode.ExecutionAndPublication));
        return await load.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> DownloadAsync(uint appId)
    {
        var decided = false;
        try
        {
            await _downloads.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/logo.png");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token).ConfigureAwait(false);
                // Steam keeps no logo for it
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    Remember(MissingPath(appId));
                    decided = true;
                    return null;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > MaximumBytes) return null;
                var bytes = await ReadBoundedAsync(response, _lifetime.Token).ConfigureAwait(false);
                if (bytes is null || !bytes.AsSpan().StartsWith(PngSignature))
                {
                    Remember(MissingPath(appId));
                    decided = true;
                    return null;
                }
                Directory.CreateDirectory(_cacheRoot);
                var path = LogoPath(appId);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, bytes, _lifetime.Token).ConfigureAwait(false);
                    File.Move(temporary, path, overwrite: true);
                }
                finally { TryDelete(temporary); }
                decided = true;
                Trim();
                return path;
            }
            finally { _downloads.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or OperationCanceledException or TimeoutException)
        {
            return null;
        }
        finally
        {
            if (!decided) _loads.TryRemove(appId, out _);
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) return output.ToArray();
            if (output.Length + read > MaximumBytes) return null;
            output.Write(buffer, 0, read);
        }
    }

    // "there is none" is kept as an empty file whose date says when it was found out
    private void Remember(string marker)
    {
        try
        {
            Directory.CreateDirectory(_cacheRoot);
            File.WriteAllBytes(marker, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void Trim()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_cacheRoot, "*.png").Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumCachedLogos))
                TryDelete(file.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private string LogoPath(uint appId) => Path.Combine(_cacheRoot, appId.ToString(CultureInfo.InvariantCulture) + ".png");
    private string MissingPath(uint appId) => Path.Combine(_cacheRoot, appId.ToString(CultureInfo.InvariantCulture) + ".none");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        if (_ownsHttp) _http.Dispose();
    }
}
