using LauncherLess.Desktop.Models;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services.Achievements;

public sealed class AchievementIconCache : IDisposable
{
    private const int MaximumImageBytes = 3 * 1024 * 1024;
    private const int MaximumSourceDimension = 2048;
    private const long MaximumSourcePixels = 4_194_304;
    private readonly string _root;
    private readonly SemaphoreSlim _downloads = new(3, 3);
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    public AchievementIconCache(string root) => _root = root;

    public string? GetCachedPath(string? url)
    {
        if (!IsSafeUrl(url)) return null;
        var path = Path.Combine(_root, Hash(url!) + ".image");
        return File.Exists(path) && new FileInfo(path).Length is > 8 and <= MaximumImageBytes ? path : null;
    }

    public async Task CacheAsync(IEnumerable<GameAchievement> achievements, CancellationToken ct = default)
    {
        var urls = achievements.Select(item => item.IconUrl).Where(IsSafeUrl).Distinct(StringComparer.Ordinal).Take(500).ToArray();
        await Parallel.ForEachAsync(urls, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (url, token) => await DownloadAsync(url!, token));
    }

    private async Task DownloadAsync(string url, CancellationToken ct)
    {
        if (GetCachedPath(url) is not null) return;
        var uri = new Uri(url, UriKind.Absolute);
        await _downloads.WaitAsync(ct);
        try
        {
            if (GetCachedPath(url) is not null) return;
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(LauncherLess.Desktop.Services.ProductIdentity.UserAgent("achievement-image-cache"));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent)
                || response.Content.Headers.ContentLength is > MaximumImageBytes) return;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[32 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk.AsMemory(), ct)) > 0)
            {
                if (buffer.Length + read > MaximumImageBytes) return;
                await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
            }
            var bytes = buffer.ToArray();
            if (!IsImage(bytes)) return;
            try
            {
                // Read container metadata without materializing the pixel buffer, then decode only
                // after the dimensions are known to fit the achievement-icon budget.
                using (var headerStream = new MemoryStream(bytes, writable: false))
                {
                    var header = BitmapDecoder.Create(headerStream,
                        BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.None);
                    var frame = header.Frames.FirstOrDefault();
                    if (frame is null || frame.PixelWidth <= 0 || frame.PixelHeight <= 0
                        || frame.PixelWidth > MaximumSourceDimension || frame.PixelHeight > MaximumSourceDimension
                        || (long)frame.PixelWidth * frame.PixelHeight > MaximumSourcePixels) return;
                }
                using var imageStream = new MemoryStream(bytes, writable: false);
                var decoded = BitmapDecoder.Create(imageStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoded.Frames.Count == 0 || decoded.Frames[0].PixelWidth > MaximumSourceDimension
                    || decoded.Frames[0].PixelHeight > MaximumSourceDimension
                    || (long)decoded.Frames[0].PixelWidth * decoded.Frames[0].PixelHeight > MaximumSourcePixels) return;
            }
            catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or System.IO.IOException)
            {
                return;
            }
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_root);
            var path = Path.Combine(_root, Hash(url) + ".image");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, ct);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
            || exception is TaskCanceledException && !ct.IsCancellationRequested)
        {
            // Missing artwork must not undo an otherwise successful progress import.
        }
        finally
        {
            _downloads.Release();
        }
    }

    private static bool IsSafeUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);

    private static bool IsImage(byte[] bytes) => bytes.Length > 8 &&
        ((bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4e && bytes[3] == 0x47)
         || (bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
         || (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public void Dispose() { _downloads.Dispose(); _http.Dispose(); }
}
