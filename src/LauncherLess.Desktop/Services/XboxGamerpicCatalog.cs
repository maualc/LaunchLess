using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

/// <summary>
/// The Xbox gamer pictures offered as local profile pictures. Nothing ships with the app: each picture is downloaded from
/// Microsoft's public gamerpic server the first time it is shown and kept on disk, a small one for the tiles and the large one
/// for the picture that is chosen.
/// </summary>
public sealed partial class XboxGamerpicCatalog : IDisposable
{
    private const string Server = "https://dlassets-ssl.xboxlive.com/public/content/ppl/gamerpics/";
    private const string Host = "dlassets-ssl.xboxlive.com";
    private const long MaximumSmallBytes = 1L * 1024 * 1024, MaximumLargeBytes = 4L * 1024 * 1024;

    // the packs of gamer pictures offered and how many pictures of each one, in the order they are shown
    private static readonly (int Pack, int Count)[] Packs =
    [
        (11, 12), (16, 10), (22, 8), (23, 10), (39, 12), (67, 5), (72, 2), (111, 3), (113, 5),
        (0, 20), (1, 13), (2, 15), (3, 40), (4, 30), (5, 42), (6, 63), (7, 55), (9, 54), (30, 15), (33, 1),
    ];

    /// <summary>The pictures offered, named as the server names them (<c>&lt;pack&gt;-&lt;number&gt;</c>).</summary>
    public static IReadOnlyList<string> Ids { get; } = Packs
        .SelectMany(pack => Enumerable.Range(0, pack.Count).Select(number =>
            pack.Pack.ToString("D5", CultureInfo.InvariantCulture) + "-" + number.ToString("D5", CultureInfo.InvariantCulture)))
        .ToList();

    [GeneratedRegex("^[0-9]{5}-[0-9]{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>The address of a picture: 208 pixels for the tiles, or the large one; null for a name that is not a gamer picture.</summary>
    public static Uri? ImageUri(string? id, bool large) =>
        IsValidId(id) ? new Uri(Server + id + (large ? "-xl.png" : "-md.png")) : null;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cacheRoot;
    private readonly SemaphoreSlim _downloads = new(4, 4);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string?>>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private int _disposed;

    public XboxGamerpicCatalog(string dataRoot, HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        if (_ownsHttp)
        {
            _http.Timeout = TimeSpan.FromSeconds(20);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("avatars"));
        }
        _cacheRoot = Path.Combine(Path.GetFullPath(dataRoot), "Cache", "XboxGamerpics");
    }

    /// <summary>The path of the picture on disk, downloaded when it is not there yet; null when it cannot be had.</summary>
    public async Task<string?> DownloadAsync(string id, bool large, CancellationToken cancellationToken = default)
    {
        if (ImageUri(id, large) is not { } uri || Volatile.Read(ref _disposed) != 0) return null;
        var path = Path.Combine(_cacheRoot, large ? "xl" : "md", id + ".png");
        try { if (File.Exists(path) && new FileInfo(path).Length > 0) return path; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        var shared = _inflight.GetOrAdd(path, key => new Lazy<Task<string?>>(
            () => Task.Run(() => FetchAsync(uri, large ? MaximumLargeBytes : MaximumSmallBytes, key)), LazyThreadSafetyMode.ExecutionAndPublication));
        try { return await shared.Value.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally { if (shared.Value.IsCompleted) _inflight.TryRemove(path, out _); }
    }

    private async Task<string?> FetchAsync(Uri uri, long limit, string path)
    {
        var cancellationToken = _lifetime.Token;
        if (uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.IdnHost, Host, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            await _downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is { } length && length > limit) return null;
                var bytes = await ReadBoundedAsync(response, limit, cancellationToken).ConfigureAwait(false);
                if (bytes is null || !IsPng(bytes)) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
                    File.Move(temporary, path, overwrite: true);
                }
                finally { try { File.Delete(temporary); } catch (IOException) { } }
                return path;
            }
            finally { _downloads.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException
            or OperationCanceledException or ObjectDisposedException) { return null; }
    }

    public static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 'P' && bytes[2] == 'N' && bytes[3] == 'G';

    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, long limit, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > limit) return null;
        }
        return buffer.ToArray();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        if (_ownsHttp) _http.Dispose();
        _lifetime.Dispose();
    }
}
