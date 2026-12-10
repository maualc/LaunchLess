using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Metadata;

namespace LaunchLess.Core.Services.Metadata;

/// <summary>
/// Cross-platform content-addressed metadata image store backed by <see cref="IImageCodecService"/>.
/// Stores validated covers, backgrounds, icons, and logos under <c>{ProfileDataRoot}/Media/Metadata</c>,
/// stages downloads atomically, enforces size/dimension/pixel limits, and safely garbage-collects
/// unreferenced hash-named files.
/// </summary>
public sealed class CoreMetadataImageStore : IDisposable
{
    public const long MaximumFileBytes = 16L * 1024 * 1024;
    public const int MaximumDimension = 16384;
    public const long MaximumPixels = 64_000_000L;
    private const int MaximumRedirects = 3;

    private readonly string _dataRoot;
    private readonly string _mediaRoot;
    private readonly string _root;
    private readonly string _stagingRoot;
    private readonly IImageCodecService _codec;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public CoreMetadataImageStore(
        string profileDataRoot,
        IImageCodecService? imageCodec = null,
        HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDataRoot);
        _dataRoot = Path.GetFullPath(profileDataRoot);
        _mediaRoot = Path.GetFullPath(Path.Combine(_dataRoot, "Media"));
        _root = Path.Combine(_mediaRoot, "Metadata");
        _stagingRoot = Path.Combine(_root, "Staging");
        _codec = imageCodec ?? SkiaImageCodecService.Shared;
        _http = httpClient ?? CreateDefaultHttpClient();
        _ownsHttp = httpClient is null;
    }

    public string MetadataDirectory => _root;
    public string StagingDirectory => _stagingRoot;

    /// <summary>
    /// Downloads an image from a validated <c>http</c>/<c>https</c> URI, validates its codec headers
    /// and dimensions via <see cref="IImageCodecService"/>, and publishes it to content-addressed storage.
    /// </summary>
    public Task<PreparedMetadataImage> DownloadAndStoreAsync(
        Uri sourceUri,
        MetadataImageRole role,
        CancellationToken ct = default) =>
        DownloadAndStoreAsync(sourceUri, role, MetadataFieldSource.Plugin, ct);

    /// <summary>
    /// Downloads an image from a validated <c>http</c>/<c>https</c> URI with explicit provenance metadata.
    /// </summary>
    public async Task<PreparedMetadataImage> DownloadAndStoreAsync(
        Uri sourceUri,
        MetadataImageRole role,
        MetadataFieldSource source,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceUri);
        if (source == MetadataFieldSource.Manual)
            throw new ArgumentException("Remote downloads cannot use Manual source provenance.", nameof(source));

        EnsureDirectoryLayout();
        var stagingPath = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await DownloadAsync(sourceUri, stagingPath, ct).ConfigureAwait(false);
            var finalPath = await ValidateAndPublishAsync(stagingPath, ct).ConfigureAwait(false);
            return new PreparedMetadataImage(role, finalPath, source, sourceUri.AbsoluteUri, IsManual: false);
        }
        finally
        {
            TryDelete(stagingPath);
        }
    }

    /// <summary>
    /// Imports a local image file, validates its headers and dimensions via <see cref="IImageCodecService"/>,
    /// and publishes it to content-addressed storage.
    /// </summary>
    public async Task<PreparedMetadataImage> ImportLocalFileAsync(
        string localPath,
        MetadataImageRole role,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        EnsureDirectoryLayout();
        var stagingPath = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await CopyLocalAsync(localPath, stagingPath, ct).ConfigureAwait(false);
            var finalPath = await ValidateAndPublishAsync(stagingPath, ct).ConfigureAwait(false);
            return new PreparedMetadataImage(role, finalPath, MetadataFieldSource.Manual, ProviderUrl: null, IsManual: true);
        }
        finally
        {
            TryDelete(stagingPath);
        }
    }

    /// <summary>
    /// Prepares a <see cref="MetadataImageEdit"/> (either local manual import or remote provider download)
    /// into a validated, content-addressed <see cref="PreparedMetadataImage"/> ready for <see cref="LibraryStore"/>.
    /// </summary>
    public async Task<PreparedMetadataImage> PrepareAsync(
        MetadataImageRole role,
        MetadataImageEdit edit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (edit.Action != MetadataChangeAction.Set)
            throw new ArgumentException("Only image edits with Action=Set can be prepared.", nameof(edit));

        var hasLocalPath = !string.IsNullOrWhiteSpace(edit.LocalPath);
        var hasProviderUrl = !string.IsNullOrWhiteSpace(edit.ProviderUrl);
        if (hasLocalPath == hasProviderUrl)
            throw new InvalidDataException("Specify either a local image path or a provider image URL.");
        if ((edit.Source == MetadataFieldSource.Manual && hasProviderUrl)
            || (edit.Source != MetadataFieldSource.Manual && hasLocalPath))
            throw new InvalidDataException("Image provenance does not match the chosen image source.");

        if (hasProviderUrl)
        {
            if (!Uri.TryCreate(edit.ProviderUrl!.Trim(), UriKind.Absolute, out var sourceUri))
                throw new InvalidDataException("The provider image URL is not a valid absolute URI.");
            return await DownloadAndStoreAsync(sourceUri, role, edit.Source, ct).ConfigureAwait(false);
        }

        return await ImportLocalFileAsync(edit.LocalPath!, role, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a prepared staging file if an apply operation fails or is cancelled.
    /// Published content-addressed files are never deleted here because another game may reference them.
    /// </summary>
    public void DeletePrepared(PreparedMetadataImage? image)
    {
        if (image is null || string.IsNullOrWhiteSpace(image.LocalPath)) return;
        var candidate = Path.GetFullPath(image.LocalPath);
        if (!IsWithin(_stagingRoot, candidate)
            || !IsSafeDirectory(_dataRoot)
            || !IsSafeDirectory(_mediaRoot)
            || !IsSafeDirectory(_root)
            || !IsSafeDirectory(_stagingRoot))
            return;

        TryDelete(candidate);
    }

    /// <summary>
    /// Reclaims hash-named files under <see cref="MetadataDirectory"/> that are no longer referenced by
    /// <see cref="LibraryStore"/> (or its backups) and are older than <paramref name="gracePeriod"/>,
    /// plus abandoned staging debris older than 1 day.
    /// </summary>
    public async Task<int> CollectUnreferencedAsync(
        LibraryStore store,
        TimeSpan? gracePeriod = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var references = await store.GetManagedMetadataImageReferencesAsync(ct).ConfigureAwait(false);
        var normalizedReferences = new HashSet<string>(FileSystemPaths.Comparer);
        foreach (var reference in references)
        {
            if (string.IsNullOrWhiteSpace(reference) || !Path.IsPathFullyQualified(reference)) continue;
            var fullPath = Path.GetFullPath(reference);
            if (IsWithin(_root, fullPath))
                normalizedReferences.Add(fullPath);
        }

        if (!IsSafeDirectory(_dataRoot) || !IsSafeDirectory(_mediaRoot) || !IsSafeDirectory(_root))
            return 0;

        var deleted = 0;
        var retention = gracePeriod ?? TimeSpan.FromDays(30);
        var expiry = DateTime.UtcNow - (retention < TimeSpan.Zero ? TimeSpan.Zero : retention);

        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!IsManagedImageName(name)) continue;
            var fullPath = Path.GetFullPath(path);
            if (normalizedReferences.Contains(fullPath)) continue;

            try
            {
                if (IsLinkedFile(fullPath) || File.GetLastWriteTimeUtc(fullPath) > expiry) continue;
                File.Delete(fullPath);
                deleted++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Trace.TraceWarning("Could not collect unreferenced metadata image: {0}", error.Message);
            }
        }

        if (!IsSafeDirectory(_stagingRoot)) return deleted;
        var stagingExpiry = DateTime.UtcNow.AddDays(-1);
        foreach (var path in Directory.EnumerateFiles(_stagingRoot, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (IsLinkedFile(path)
                    || Path.GetExtension(path) is not (".part" or ".preview")
                    || File.GetLastWriteTimeUtc(path) > stagingExpiry)
                    continue;
                File.Delete(path);
                deleted++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Trace.TraceWarning("Could not collect abandoned metadata staging file: {0}", error.Message);
            }
        }

        return deleted;
    }

    public bool IsManagedMetadataPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        return IsWithin(_root, Path.GetFullPath(path));
    }

    internal static bool TryValidateRemoteUri(Uri uri, out Uri accepted)
    {
        accepted = uri;
        if (!uri.IsAbsoluteUri) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (uri.AbsolutePath.Length > 1024 || string.IsNullOrWhiteSpace(uri.IdnHost)) return false;
        if (uri.IsLoopback) return false;

        var host = uri.IdnHost;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IPAddress.TryParse(host, out var ip) && IsPrivateOrReservedAddress(ip))
            return false;

        return true;
    }

    private static bool IsPrivateOrReservedAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)
            || ip.Equals(IPAddress.None) || ip.Equals(IPAddress.Broadcast))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10
                || bytes[0] == 127
                || bytes[0] == 0
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return true;
            var bytes = ip.GetAddressBytes();
            return (bytes[0] & 0xFE) == 0xFC; // fc00::/7 unique local
        }

        return false;
    }

    private async Task DownloadAsync(Uri sourceUri, string destination, CancellationToken ct)
    {
        if (!TryValidateRemoteUri(sourceUri, out var current))
            throw new InvalidDataException("The image URL is not a permitted http/https address.");

        for (var redirect = 0; redirect <= MaximumRedirects; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                if (redirect == MaximumRedirects || response.Headers.Location is null)
                    throw new InvalidDataException("The image server redirected too many times.");

                var next = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(current, response.Headers.Location);

                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException("Refused insecure HTTPS-to-HTTP redirect for metadata image.");

                if (!TryValidateRemoteUri(next, out current))
                    throw new InvalidDataException("The image redirect target is not a permitted http/https address.");

                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new IOException($"Could not download metadata image (HTTP {(int)response.StatusCode}).");

            if (response.Content.Headers.ContentLength is > MaximumFileBytes)
                throw new InvalidDataException($"Metadata image exceeds the {MaximumFileBytes / (1024 * 1024)} MiB size limit.");

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null
                && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The server did not return an image content type.");
            }

            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await CopyBoundedAsync(body, destination, ct).ConfigureAwait(false);
            return;
        }

        throw new InvalidDataException("Could not follow the image redirect.");
    }

    private async Task<string> ValidateAndPublishAsync(string stagingPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string extension;
        string contentHash;

        await using (var staged = new FileStream(
            stagingPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var inspection = _codec.Inspect(staged, MaximumDimension, MaximumPixels)
                ?? throw new InvalidDataException("The file is not a valid image or exceeds allowed dimension/pixel limits.");

            extension = MapFormatToExtension(inspection.Format);
            staged.Position = 0;
            contentHash = Convert.ToHexString(await SHA256.HashDataAsync(staged, ct).ConfigureAwait(false)).ToLowerInvariant();
        }

        var finalPath = Path.Combine(_root, contentHash + extension);
        if (File.Exists(finalPath))
        {
            TryDelete(stagingPath);
            return finalPath;
        }

        try
        {
            File.Move(stagingPath, finalPath, overwrite: false);
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            TryDelete(stagingPath);
        }

        return finalPath;
    }

    private static string MapFormatToExtension(string format) => format.ToLowerInvariant() switch
    {
        "png" => ".png",
        "jpeg" or "jpg" => ".jpg",
        "bmp" => ".bmp",
        "gif" => ".gif",
        "webp" => ".webp",
        "ico" => ".ico",
        _ => throw new InvalidDataException($"Unsupported metadata image format '{format}'.")
    };

    private static async Task CopyLocalAsync(string sourcePath, string destination, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
            throw new FileNotFoundException("The selected image file could not be found.", fullPath);
        if (info.Length <= 0 || info.Length > MaximumFileBytes)
            throw new InvalidDataException($"Image file size must be between 1 byte and {MaximumFileBytes / (1024 * 1024)} MiB.");

        await using var input = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await CopyBoundedAsync(input, destination, ct).ConfigureAwait(false);
    }

    private static async Task CopyBoundedAsync(Stream input, string destination, CancellationToken ct)
    {
        await using var output = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaximumFileBytes)
                throw new InvalidDataException($"Metadata image exceeds the {MaximumFileBytes / (1024 * 1024)} MiB size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        if (total == 0)
            throw new InvalidDataException("The image file is empty.");
    }

    private void EnsureDirectoryLayout()
    {
        Directory.CreateDirectory(_dataRoot);
        if (!IsSafeDirectory(_dataRoot))
            throw new InvalidDataException("The profile data directory cannot be a symbolic link.");
        Directory.CreateDirectory(_mediaRoot);
        if (!IsSafeDirectory(_mediaRoot))
            throw new InvalidDataException("The media directory cannot be a symbolic link.");
        Directory.CreateDirectory(_root);
        if (!IsSafeDirectory(_root))
            throw new InvalidDataException("The metadata image directory cannot be a symbolic link.");
        Directory.CreateDirectory(_stagingRoot);
        if (!IsSafeDirectory(_stagingRoot))
            throw new InvalidDataException("The metadata staging directory cannot be a symbolic link.");
    }

    private static bool IsSafeDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            if (FileSystemPaths.IsLinuxSystemRootAlias(path)) return true;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
                && new DirectoryInfo(path).LinkTarget is null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsLinkedFile(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                || new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return true;
        }
    }

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative != "." && !FileSystemPaths.IsOutsideRoot(relative);
    }

    private static bool IsManagedImageName(string name)
    {
        var extension = Path.GetExtension(name);
        if (extension is not (".png" or ".jpg" or ".bmp" or ".gif" or ".webp" or ".ico"))
            return false;
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.Length is 32 or 64 && stem.All(Uri.IsHexDigit);
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LaunchLess/metadata-images");
        return client;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
