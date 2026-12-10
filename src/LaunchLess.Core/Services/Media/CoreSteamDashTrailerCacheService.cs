using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace LaunchLess.Desktop.Services.Media;

public sealed record CoreSteamDashTrailerCacheInfo(
    string AppId,
    string MediaId,
    string DisplayName,
    int Width,
    int Height,
    long DurationMilliseconds);

public sealed record CachedSteamDashTrailer(
    string AppId,
    string MediaId,
    string DisplayName,
    string PackagePath,
    string ContentHash,
    long SizeBytes,
    int Width,
    int Height,
    long DurationMilliseconds,
    DateTimeOffset CachedAtUtc,
    DateTimeOffset LastAccessedAtUtc);

public sealed class CoreSteamDashTrailerCacheService : IDisposable
{
    public const string PackageMimeType = "application/vnd.launchless.dash-cache+zip";
    private const string LegacyPackageMimeType = "application/vnd.launcherless.dash-cache+zip";
    public const long DefaultMaximumCacheBytes = 512L * 1024 * 1024;
    private const long MaximumPackageBytes = 96L * 1024 * 1024;
    private const int MaximumManifestBytes = 4 * 1024 * 1024;
    private const int MaximumSegmentBytes = 16 * 1024 * 1024;
    private const int MaximumSegmentsPerTrack = 60;
    private static readonly TimeSpan MaximumPlayableDuration = TimeSpan.FromMinutes(1);
    private static readonly XNamespace DashNamespace = "urn:mpeg:dash:schema:mpd:2011";
    private static readonly Regex NumberPlaceholder = new(@"\$Number(?:%0(?<width>\d{1,2})d)?\$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CacheEntryPath = new(
        @"^(?:manifest\.mpd|cache\.json|(?:video|audio)/(?:init\.m4s|segment-\d{5}\.m4s))$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PlaybackEntryPath = new(
        @"^(?:manifest\.mpd|(?:video|audio)/(?:init\.m4s|segment-\d{5}\.m4s))$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly string _cacheDirectory;
    private readonly string _temporaryDirectory;
    private readonly string _indexPath;
    private readonly long _maximumCacheBytes;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CoreSteamDashTrailerCacheService(
        string cacheDirectory,
        long maximumCacheBytes = DefaultMaximumCacheBytes,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory) || !Path.IsPathFullyQualified(cacheDirectory))
            throw new ArgumentException("The Steam DASH trailer cache directory must be an absolute path.", nameof(cacheDirectory));
        if (maximumCacheBytes < MaximumPackageBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumCacheBytes), "Maximum cache size must be at least 96 MiB.");

        _cacheDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
        _temporaryDirectory = Path.Combine(_cacheDirectory, ".tmp");
        _indexPath = Path.Combine(_cacheDirectory, "index.json");
        _maximumCacheBytes = maximumCacheBytes;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        if (_ownsHttp)
        {
            _http.Timeout = TimeSpan.FromMinutes(3);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("LaunchLess/1.0 (+https://github.com/maualc/LaunchLess)");
        }
    }

    public static CoreSteamDashTrailerCacheService ForProfile(
        string profileDirectory,
        long maximumCacheBytes = DefaultMaximumCacheBytes,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory) || !Path.IsPathFullyQualified(profileDirectory))
            throw new ArgumentException("The profile directory must be an absolute path.", nameof(profileDirectory));
        return new CoreSteamDashTrailerCacheService(
            Path.Combine(Path.GetFullPath(profileDirectory), "Media", "Trailers"),
            maximumCacheBytes,
            httpClient);
    }

    public string CacheDirectory => _cacheDirectory;
    public long MaximumCacheBytes => _maximumCacheBytes;

    public static bool IsPackageMimeType(string? mimeType) =>
        string.Equals(mimeType, PackageMimeType, StringComparison.Ordinal)
        || string.Equals(mimeType, LegacyPackageMimeType, StringComparison.Ordinal);

    public static bool TryExtractSteamTrailerIdentity(string? sourceUri, out string appId, out string movieId)
    {
        appId = string.Empty;
        movieId = string.Empty;
        if (string.IsNullOrWhiteSpace(sourceUri) || !Uri.TryCreate(sourceUri.Trim(), UriKind.Absolute, out var uri))
            return false;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6
            || !string.Equals(parts[0], "store_trailers", StringComparison.Ordinal)
            || !string.Equals(parts[5], "dash_h264.mpd", StringComparison.Ordinal))
            return false;
        if (!IsDigits(parts[1]) || !IsDigits(parts[2]))
            return false;
        if (!SteamStoreTrailerProvider.IsApprovedManifestUri(uri, parts[1]))
            return false;
        appId = parts[1];
        movieId = parts[2];
        return true;
    }

    public bool TryGetCachedTrailer(string appId, string? movieId, out CachedSteamDashTrailer? cached)
    {
        cached = null;
        if (string.IsNullOrWhiteSpace(appId) || !IsDigits(appId))
            return false;

        _gate.Wait();
        try
        {
            var entries = LoadIndexLocked();
            var match = string.IsNullOrWhiteSpace(movieId)
                ? entries.Where(e => string.Equals(e.AppId, appId, StringComparison.Ordinal))
                    .OrderByDescending(e => e.LastAccessedAtUtc)
                    .FirstOrDefault()
                : entries.FirstOrDefault(e =>
                    string.Equals(e.AppId, appId, StringComparison.Ordinal)
                    && string.Equals(e.MediaId, movieId, StringComparison.Ordinal));

            if (match is null || !File.Exists(match.PackagePath))
                return false;

            if (!TryValidatePackage(match.PackagePath, match.ContentHash, out _))
            {
                RemoveEntryLocked(entries, match);
                SaveIndexLocked(entries);
                return false;
            }

            var touched = match with { LastAccessedAtUtc = DateTimeOffset.UtcNow };
            ReplaceEntryLocked(entries, touched);
            try { File.SetLastWriteTimeUtc(touched.PackagePath, DateTime.UtcNow); } catch { }
            SaveIndexLocked(entries);
            cached = touched;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool TryGetCachedTrailerForUri(string? sourceUri, out CachedSteamDashTrailer? cached)
    {
        cached = null;
        return TryExtractSteamTrailerIdentity(sourceUri, out var appId, out var movieId)
            && TryGetCachedTrailer(appId, movieId, out cached);
    }

    public IReadOnlyList<CachedSteamDashTrailer> ListCachedTrailers()
    {
        _gate.Wait();
        try
        {
            return LoadIndexLocked()
                .Where(e => File.Exists(e.PackagePath))
                .OrderByDescending(e => e.LastAccessedAtUtc)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public long GetCacheUsageBytes()
    {
        _gate.Wait();
        try
        {
            return GetCacheUsageLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CachedSteamDashTrailer> DownloadAndCacheAsync(
        string appId,
        string mediaId,
        Uri manifestUri,
        string? displayName = null,
        IProgress<MediaWorkProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(appId) || !IsDigits(appId))
            throw new ArgumentException("A valid numeric Steam AppID is required.", nameof(appId));
        if (string.IsNullOrWhiteSpace(mediaId) || !IsDigits(mediaId))
            throw new ArgumentException("A valid numeric Steam movie ID is required.", nameof(mediaId));
        ArgumentNullException.ThrowIfNull(manifestUri);
        if (!SteamStoreTrailerProvider.IsApprovedManifestUri(manifestUri, appId))
            throw new InvalidDataException("The trailer manifest does not match an approved Steam DASH source.");

        if (TryGetCachedTrailer(appId, mediaId, out var existing) && existing is not null)
        {
            progress?.Report(new MediaWorkProgress(existing.SizeBytes, existing.SizeBytes, "MediaJobStageReady"));
            return existing;
        }

        var manifestBytes = await FetchBoundedAsync(manifestUri, MaximumManifestBytes, cancellationToken).ConfigureAwait(false);
        var plan = ParseRemoteManifest(manifestBytes, manifestUri, appId);
        cancellationToken.ThrowIfCancellationRequested();

        EnsureSafeDirectory(_cacheDirectory);
        EnsureSafeDirectory(_temporaryDirectory);
        var stagingPath = Path.Combine(_temporaryDirectory, Guid.NewGuid().ToString("N") + ".lltrailer.part");
        var normalizedName = string.IsNullOrWhiteSpace(displayName) ? "Steam trailer" : displayName.Trim();
        if (normalizedName.Length > 160) normalizedName = normalizedName[..160];

        var downloadedBytes = 0L;
        try
        {
            await using (var output = new FileStream(stagingPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var videoInit = await DownloadEntryAsync(archive, "video/init.m4s", plan.Video.InitializationUri,
                        downloadedBytes, progress, cancellationToken).ConfigureAwait(false);
                    downloadedBytes = checked(downloadedBytes + videoInit);
                    var audioInit = await DownloadEntryAsync(archive, "audio/init.m4s", plan.Audio.InitializationUri,
                        downloadedBytes, progress, cancellationToken).ConfigureAwait(false);
                    downloadedBytes = checked(downloadedBytes + audioInit);

                    for (var index = 0; index < plan.Video.Segments.Count; index++)
                    {
                        var name = $"video/segment-{index + 1:00000}.m4s";
                        var bytes = await DownloadEntryAsync(archive, name, plan.Video.Segments[index],
                            downloadedBytes, progress, cancellationToken).ConfigureAwait(false);
                        downloadedBytes = checked(downloadedBytes + bytes);
                    }
                    for (var index = 0; index < plan.Audio.Segments.Count; index++)
                    {
                        var name = $"audio/segment-{index + 1:00000}.m4s";
                        var bytes = await DownloadEntryAsync(archive, name, plan.Audio.Segments[index],
                            downloadedBytes, progress, cancellationToken).ConfigureAwait(false);
                        downloadedBytes = checked(downloadedBytes + bytes);
                    }

                    WriteEntry(archive, "manifest.mpd", BuildOfflineManifest(plan));
                    var metadata = new CacheMetadata(1, "Steam", appId, mediaId, normalizedName,
                        plan.Width, plan.Height, checked((long)plan.Duration.TotalMilliseconds));
                    WriteEntry(archive, "cache.json", JsonSerializer.SerializeToUtf8Bytes(metadata));
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var packageInfo = new FileInfo(stagingPath);
            if (!packageInfo.Exists || packageInfo.Length <= 0 || packageInfo.Length > MaximumPackageBytes)
                throw new InvalidDataException("The cached Steam trailer exceeds the allowed package size.");

            var hash = await ComputeSha256Async(stagingPath, cancellationToken).ConfigureAwait(false);
            var finalPath = Path.Combine(_cacheDirectory, hash + ".lltrailer");

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureSafeDirectory(_cacheDirectory);

                var entries = LoadIndexLocked();
                if (File.Exists(finalPath))
                {
                    if (!TryValidatePackage(finalPath, hash, out _))
                    {
                        File.Delete(finalPath);
                        EvictForBudgetLocked(entries, packageInfo.Length);
                        File.Move(stagingPath, finalPath);
                    }
                    else
                    {
                        File.Delete(stagingPath);
                    }
                }
                else
                {
                    EvictForBudgetLocked(entries, packageInfo.Length);
                    File.Move(stagingPath, finalPath);
                }

                var now = DateTimeOffset.UtcNow;
                var finalLength = new FileInfo(finalPath).Length;
                var entry = new CachedSteamDashTrailer(
                    appId,
                    mediaId,
                    normalizedName,
                    finalPath,
                    hash,
                    finalLength,
                    plan.Width,
                    plan.Height,
                    checked((long)plan.Duration.TotalMilliseconds),
                    now,
                    now);

                entries.RemoveAll(e =>
                    string.Equals(e.AppId, appId, StringComparison.Ordinal)
                    && string.Equals(e.MediaId, mediaId, StringComparison.Ordinal));
                entries.Add(entry);
                SaveIndexLocked(entries);
                progress?.Report(new MediaWorkProgress(downloadedBytes, downloadedBytes, "MediaJobStageReady"));
                return entry;
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            TryDeleteFile(stagingPath);
        }
    }

    public int Invalidate(string appId, string? movieId = null)
    {
        if (string.IsNullOrWhiteSpace(appId)) return 0;

        _gate.Wait();
        try
        {
            var entries = LoadIndexLocked();
            var matches = entries.Where(e =>
                string.Equals(e.AppId, appId, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(movieId) || string.Equals(e.MediaId, movieId, StringComparison.Ordinal)))
                .ToArray();
            if (matches.Length == 0) return 0;

            foreach (var match in matches)
                RemoveEntryLocked(entries, match);

            SaveIndexLocked(entries);
            return matches.Length;
        }
        finally
        {
            _gate.Release();
        }
    }

    public int Clear()
    {
        _gate.Wait();
        try
        {
            var removed = 0;
            if (Directory.Exists(_cacheDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(_cacheDirectory, "*.lltrailer", SearchOption.TopDirectoryOnly))
                {
                    if (TryDeleteFile(file)) removed++;
                }
            }
            TryDeleteFile(_indexPath);
            CleanupTemporaryDirectoryLocked();
            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> ExtractForPlaybackAsync(
        CachedSteamDashTrailer cached,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cached);
        if (string.IsNullOrWhiteSpace(destinationDirectory) || !Path.IsPathFullyQualified(destinationDirectory))
            throw new ArgumentException("Destination directory must be an absolute path.", nameof(destinationDirectory));
        if (!TryValidatePackage(cached.PackagePath, cached.ContentHash, out _))
            return null;

        Directory.CreateDirectory(destinationDirectory);
        Directory.CreateDirectory(Path.Combine(destinationDirectory, "video"));
        Directory.CreateDirectory(Path.Combine(destinationDirectory, "audio"));

        using var archive = ZipFile.OpenRead(cached.PackagePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!PlaybackEntryPath.IsMatch(entry.FullName)) continue;
            var targetPath = Path.Combine(destinationDirectory, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            await using var input = entry.Open();
            await using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }

        var manifestPath = Path.Combine(destinationDirectory, "manifest.mpd");
        return File.Exists(manifestPath) ? manifestPath : null;
    }

    public static bool TryValidatePackage(string path, string? expectedHash, out CoreSteamDashTrailerCacheInfo? info)
    {
        info = null;
        try
        {
            var full = Path.GetFullPath(path);
            var file = new FileInfo(full);
            var stem = Path.GetFileNameWithoutExtension(full);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0
                || !string.Equals(file.Extension, ".lltrailer", StringComparison.OrdinalIgnoreCase)
                || stem.Length != 64 || !stem.All(Uri.IsHexDigit)
                || (expectedHash is not null && !string.Equals(expectedHash, stem, StringComparison.OrdinalIgnoreCase))
                || file.Length is <= 0 or > MaximumPackageBytes)
                return false;

            using (var hashStream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var actualHash = Convert.ToHexString(SHA256.HashData(hashStream)).ToLowerInvariant();
                if (!string.Equals(actualHash, stem, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            using var archive = ZipFile.OpenRead(full);
            if (archive.Entries.Count is < 6 or > 2 + 2 * (MaximumSegmentsPerTrack + 1))
                return false;

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                if (!names.Add(entry.FullName) || !CacheEntryPath.IsMatch(entry.FullName)
                    || entry.FullName.Contains("..", StringComparison.Ordinal)
                    || entry.Length > MaximumSegmentBytes)
                    return false;
            }

            var manifestEntry = archive.GetEntry("manifest.mpd");
            var cacheEntry = archive.GetEntry("cache.json");
            if (manifestEntry is null || cacheEntry is null
                || manifestEntry.Length > 256 * 1024 || cacheEntry.Length > 16 * 1024)
                return false;

            using var manifestStream = manifestEntry.Open();
            using var manifestBuffer = new MemoryStream();
            manifestStream.CopyTo(manifestBuffer);

            using var cacheStream = cacheEntry.Open();
            var metadata = JsonSerializer.Deserialize<CacheMetadata>(cacheStream);
            if (metadata is not { Version: 1, Provider: "Steam" }
                || metadata.Width is < 1 or > 16384
                || metadata.Height is < 1 or > 720
                || metadata.DurationMilliseconds is <= 0 or > 60_000
                || string.IsNullOrWhiteSpace(metadata.AppId) || !metadata.AppId.All(char.IsAsciiDigit)
                || string.IsNullOrWhiteSpace(metadata.MediaId) || !metadata.MediaId.All(char.IsAsciiDigit)
                || string.IsNullOrWhiteSpace(metadata.DisplayName) || metadata.DisplayName.Length > 160)
                return false;

            var manifest = ParseOfflineManifest(manifestBuffer.ToArray(), names);
            if (manifest.Width != metadata.Width || manifest.Height != metadata.Height
                || Math.Abs(manifest.Duration.TotalMilliseconds - metadata.DurationMilliseconds) > 1000)
                return false;

            info = new CoreSteamDashTrailerCacheInfo(
                metadata.AppId, metadata.MediaId, metadata.DisplayName,
                metadata.Width, metadata.Height, metadata.DurationMilliseconds);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or XmlException or FormatException or ArgumentException or NotSupportedException
            or OverflowException or InvalidOperationException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static bool TryOpenPackageEntry(string path, string entryName, out Stream? stream,
        out ZipArchive? archive, out FileStream? fileStream, out string contentType, out long length)
    {
        stream = null; archive = null; fileStream = null;
        contentType = "application/octet-stream"; length = 0;
        if (!PlaybackEntryPath.IsMatch(entryName)) return false;

        try
        {
            fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.RandomAccess);
            archive = new ZipArchive(fileStream, ZipArchiveMode.Read, leaveOpen: true);
            var entry = archive.GetEntry(entryName);
            if (entry is null || entry.Length > MaximumSegmentBytes)
            {
                archive.Dispose(); fileStream.Dispose();
                archive = null; fileStream = null;
                return false;
            }
            stream = entry.Open();
            length = entry.Length;
            contentType = entryName.EndsWith(".mpd", StringComparison.Ordinal) ? "application/dash+xml"
                : entryName.StartsWith("audio/", StringComparison.Ordinal) ? "audio/mp4" : "video/mp4";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            try { archive?.Dispose(); } catch (IOException) { }
            try { fileStream?.Dispose(); } catch (IOException) { }
            stream = null; archive = null; fileStream = null;
            return false;
        }
    }

    private void EvictForBudgetLocked(List<CachedSteamDashTrailer> entries, long incomingBytes)
    {
        // Prune stale index entries whose files no longer exist.
        entries.RemoveAll(e => !File.Exists(e.PackagePath));

        var used = GetCacheUsageLocked();
        if (used + incomingBytes <= _maximumCacheBytes)
            return;

        // Evict least-recently-used entries until budget fits.
        foreach (var candidate in entries.OrderBy(e => e.LastAccessedAtUtc).ToArray())
        {
            if (used + incomingBytes <= _maximumCacheBytes) break;
            var size = File.Exists(candidate.PackagePath) ? new FileInfo(candidate.PackagePath).Length : 0;
            RemoveEntryLocked(entries, candidate);
            used = Math.Max(0, used - size);
        }
    }

    private long GetCacheUsageLocked()
    {
        if (!Directory.Exists(_cacheDirectory)) return 0;
        long total = 0;
        foreach (var path in Directory.EnumerateFiles(_cacheDirectory, "*.lltrailer", SearchOption.TopDirectoryOnly))
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            total = checked(total + info.Length);
        }
        return total;
    }

    private List<CachedSteamDashTrailer> LoadIndexLocked()
    {
        if (!File.Exists(_indexPath)) return [];
        try
        {
            var json = File.ReadAllText(_indexPath);
            return JsonSerializer.Deserialize<List<CachedSteamDashTrailer>>(json) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void SaveIndexLocked(List<CachedSteamDashTrailer> entries)
    {
        EnsureSafeDirectory(_cacheDirectory);
        var temp = _indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entries));
            File.Move(temp, _indexPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private static void RemoveEntryLocked(List<CachedSteamDashTrailer> entries, CachedSteamDashTrailer target)
    {
        entries.RemoveAll(e =>
            string.Equals(e.AppId, target.AppId, StringComparison.Ordinal)
            && string.Equals(e.MediaId, target.MediaId, StringComparison.Ordinal));

        var stillReferenced = entries.Any(e => string.Equals(e.PackagePath, target.PackagePath, StringComparison.OrdinalIgnoreCase));
        if (!stillReferenced)
            TryDeleteFile(target.PackagePath);
    }

    private static void ReplaceEntryLocked(List<CachedSteamDashTrailer> entries, CachedSteamDashTrailer updated)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].AppId, updated.AppId, StringComparison.Ordinal)
                && string.Equals(entries[i].MediaId, updated.MediaId, StringComparison.Ordinal))
            {
                entries[i] = updated;
                return;
            }
        }
    }

    private void CleanupTemporaryDirectoryLocked()
    {
        if (!Directory.Exists(_temporaryDirectory)) return;
        foreach (var file in Directory.EnumerateFiles(_temporaryDirectory, "*", SearchOption.TopDirectoryOnly))
            TryDeleteFile(file);
    }

    private async Task<long> DownloadEntryAsync(ZipArchive archive, string entryName, Uri uri,
        long alreadyDownloaded, IProgress<MediaWorkProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        RejectRedirect(response.StatusCode);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumSegmentBytes)
            throw new InvalidDataException("A Steam trailer segment exceeds the allowed size limit.");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
        await using var output = entry.Open();
        var buffer = new byte[64 * 1024];
        var entryBytes = 0L;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            entryBytes = checked(entryBytes + read);
            if (entryBytes > MaximumSegmentBytes || alreadyDownloaded + entryBytes > MaximumPackageBytes)
                throw new InvalidDataException("The cached Steam trailer exceeds the allowed size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            progress?.Report(new MediaWorkProgress(alreadyDownloaded + entryBytes, null, "MediaTrailerCacheDownloading"));
        }
        if (entryBytes == 0) throw new InvalidDataException("Steam returned an empty trailer segment.");
        return entryBytes;
    }

    private async Task<byte[]> FetchBoundedAsync(Uri uri, int maximumBytes, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        RejectRedirect(response.StatusCode);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length > maximumBytes)
            throw new InvalidDataException("The DASH manifest exceeds the allowed size limit.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > maximumBytes)
                throw new InvalidDataException("The DASH manifest exceeds the allowed size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    private static RemoteCachePlan ParseRemoteManifest(byte[] bytes, Uri manifestUri, string appId)
    {
        XDocument document;
        using (var input = new MemoryStream(bytes))
        using (var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumManifestBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        }))
        {
            document = XDocument.Load(reader, LoadOptions.None);
        }

        var root = document.Root;
        if (root?.Name != DashNamespace + "MPD" || (string?)root.Attribute("type") != "static")
            throw new InvalidDataException("Steam did not return a supported static DASH manifest.");

        var durationText = (string?)root.Attribute("mediaPresentationDuration");
        TimeSpan duration;
        try { duration = durationText is null ? TimeSpan.Zero : XmlConvert.ToTimeSpan(durationText); }
        catch (FormatException exception) { throw new InvalidDataException("Invalid DASH duration.", exception); }
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(4))
            throw new InvalidDataException("DASH duration is out of the allowed range.");

        var periods = root.Elements(DashNamespace + "Period").ToArray();
        if (periods.Length != 1) throw new InvalidDataException("Only single-period DASH manifests are supported.");
        var adaptations = periods[0].Elements(DashNamespace + "AdaptationSet").ToArray();
        var videoSet = adaptations.SingleOrDefault(set => (string?)set.Attribute("contentType") == "video"
            || ((string?)set.Attribute("mimeType"))?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true);
        var audioSet = adaptations.SingleOrDefault(set => (string?)set.Attribute("contentType") == "audio"
            || ((string?)set.Attribute("mimeType"))?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true);
        if (videoSet is null || audioSet is null)
            throw new InvalidDataException("Trailer must include both video and audio tracks.");

        var video = videoSet.Elements(DashNamespace + "Representation")
            .Select(representation => ReadRepresentation(videoSet, representation, "video"))
            .Where(track => track.Height is > 0 and <= 720 && track.Width is > 0 and <= 2560
                && track.Codecs.StartsWith("avc1.", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(track => track.Height).ThenByDescending(track => track.Bandwidth).FirstOrDefault()
            ?? throw new InvalidDataException("No compatible H.264 720p or lower video track was found.");

        var audio = audioSet.Elements(DashNamespace + "Representation")
            .Select(representation => ReadRepresentation(audioSet, representation, "audio"))
            .Where(track => track.Codecs.StartsWith("mp4a.40.2", StringComparison.OrdinalIgnoreCase)
                && track.Bandwidth is > 0 and <= 512_000)
            .OrderByDescending(track => track.Bandwidth).FirstOrDefault()
            ?? throw new InvalidDataException("No compatible AAC audio track was found.");

        var targetDuration = duration < MaximumPlayableDuration ? duration : MaximumPlayableDuration;
        var videoCount = SegmentCount(targetDuration, video);
        var audioCount = SegmentCount(targetDuration, audio);
        var playableDuration = TimeSpan.FromTicks(Math.Min(targetDuration.Ticks,
            Math.Min(TimeSpan.FromSeconds(videoCount * video.SecondsPerSegment).Ticks,
                TimeSpan.FromSeconds(audioCount * audio.SecondsPerSegment).Ticks)));
        if (videoCount <= 0 || audioCount <= 0 || playableDuration <= TimeSpan.Zero || playableDuration > MaximumPlayableDuration)
            throw new InvalidDataException("Could not prepare a playable trailer segment cache.");

        var videoTrack = BuildRemoteTrack(manifestUri, appId, video, videoCount);
        var audioTrack = BuildRemoteTrack(manifestUri, appId, audio, audioCount);
        return new RemoteCachePlan(videoTrack, audioTrack, video.Width, video.Height, video.Codecs,
            audio.Codecs, video.Bandwidth, audio.Bandwidth, video.DurationUnits, video.Timescale,
            audio.DurationUnits, audio.Timescale, playableDuration);
    }

    private static TrackRepresentation ReadRepresentation(XElement adaptationSet, XElement representation, string kind)
    {
        var template = representation.Element(DashNamespace + "SegmentTemplate")
            ?? adaptationSet.Element(DashNamespace + "SegmentTemplate");
        if (template is null || template.Element(DashNamespace + "SegmentTimeline") is not null)
            throw new InvalidDataException("Unsupported DASH segment template.");

        var initialization = (string?)template.Attribute("initialization");
        var media = (string?)template.Attribute("media");
        var id = (string?)representation.Attribute("id");
        var durationUnits = ReadLongAttribute(template, "duration", required: true);
        var timescale = ReadLongAttribute(template, "timescale", required: false, fallback: 1);
        var startNumber = ReadLongAttribute(template, "startNumber", required: false, fallback: 1);
        if (string.IsNullOrEmpty(initialization) || string.IsNullOrEmpty(media) || string.IsNullOrEmpty(id)
            || id.Length > 32 || durationUnits <= 0 || timescale <= 0 || startNumber <= 0
            || !IsSafeTemplatePath(initialization) || !IsSafeTemplatePath(media))
            throw new InvalidDataException("DASH segment template contains invalid references.");
        if (!Regex.IsMatch(media, @"\$Number(?:%0\d{1,2}d)?\$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("DASH segment template does not enumerate segments cleanly.");

        var codecs = (string?)representation.Attribute("codecs") ?? (string?)adaptationSet.Attribute("codecs") ?? "";
        var mime = (string?)representation.Attribute("mimeType") ?? (string?)adaptationSet.Attribute("mimeType") ?? "";
        if (!mime.Equals(kind + "/mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unsupported DASH track MIME type.");

        var width = ReadIntAttribute(representation, "width", 0);
        var height = ReadIntAttribute(representation, "height", 0);
        var bandwidth = ReadIntAttribute(representation, "bandwidth", 0);
        var secondsPerSegment = (double)durationUnits / timescale;
        if (!double.IsFinite(secondsPerSegment) || secondsPerSegment <= 0 || secondsPerSegment > 60)
            throw new InvalidDataException("DASH segment duration is unsupported.");

        return new TrackRepresentation(id, initialization, media, startNumber, durationUnits, timescale,
            secondsPerSegment, codecs, width, height, bandwidth);
    }

    private static int SegmentCount(TimeSpan targetDuration, TrackRepresentation track)
    {
        var count = (int)Math.Ceiling(targetDuration.TotalSeconds / track.SecondsPerSegment);
        if (count is < 1 or > MaximumSegmentsPerTrack)
            throw new InvalidDataException("Trailer has too many segments for local caching.");
        return count;
    }

    private static RemoteTrack BuildRemoteTrack(Uri manifestUri, string appId, TrackRepresentation representation, int count)
    {
        Uri Resolve(string template, long number)
        {
            var value = template.Replace("$RepresentationID$", representation.Id, StringComparison.Ordinal);
            value = NumberPlaceholder.Replace(value, match =>
            {
                var width = match.Groups["width"].Success
                    ? int.Parse(match.Groups["width"].Value, CultureInfo.InvariantCulture)
                    : 0;
                return number.ToString(width > 0 ? "D" + width.ToString(CultureInfo.InvariantCulture) : "D",
                    CultureInfo.InvariantCulture);
            });
            if (value.Contains('$') || !IsSafeTemplatePath(value))
                throw new InvalidDataException("DASH template contains an unknown placeholder.");
            var uri = new Uri(manifestUri, value);
            if (!SteamStoreTrailerProvider.IsApprovedSegmentUri(uri, manifestUri, appId))
                throw new InvalidDataException("Steam segment URI is outside the approved trailer directory.");
            return uri;
        }

        var initialization = Resolve(representation.InitializationTemplate, representation.StartNumber);
        var segments = Enumerable.Range(0, count)
            .Select(index => Resolve(representation.MediaTemplate, checked(representation.StartNumber + index)))
            .ToArray();
        return new RemoteTrack(initialization, segments);
    }

    private static byte[] BuildOfflineManifest(RemoteCachePlan plan)
    {
        static XElement BuildTrack(XNamespace ns, string kind, string codecs, int? width, int? height,
            int bandwidth, long segmentDuration, long timescale, IReadOnlyList<Uri> segments)
        {
            var representation = new XElement(ns + "Representation",
                new XAttribute("id", kind),
                new XAttribute("mimeType", kind == "video" ? "video/mp4" : "audio/mp4"),
                new XAttribute("codecs", codecs),
                new XAttribute("bandwidth", Math.Max(1, bandwidth)));
            if (width is { } w && height is { } h)
            {
                representation.Add(new XAttribute("width", w));
                representation.Add(new XAttribute("height", h));
            }
            representation.Add(new XElement(ns + "SegmentList",
                new XAttribute("timescale", timescale),
                new XAttribute("duration", segmentDuration),
                new XAttribute("startNumber", 1),
                new XElement(ns + "Initialization", new XAttribute("sourceURL", kind + "/init.m4s")),
                segments.Select((_, index) => new XElement(ns + "SegmentURL",
                    new XAttribute("media", $"{kind}/segment-{index + 1:00000}.m4s")))));
            return representation;
        }

        var ns = DashNamespace;
        var period = new XElement(ns + "Period",
            new XAttribute("id", "0"),
            new XAttribute("duration", XmlConvert.ToString(plan.Duration)),
            new XElement(ns + "AdaptationSet",
                new XAttribute("id", "0"),
                new XAttribute("contentType", "video"),
                new XAttribute("mimeType", "video/mp4"),
                new XAttribute("segmentAlignment", "true"),
                new XAttribute("startWithSAP", "1"),
                BuildTrack(ns, "video", plan.VideoCodecs, plan.Width, plan.Height, plan.VideoBandwidth,
                    plan.VideoSegmentDuration, plan.VideoTimescale, plan.Video.Segments)),
            new XElement(ns + "AdaptationSet",
                new XAttribute("id", "1"),
                new XAttribute("contentType", "audio"),
                new XAttribute("mimeType", "audio/mp4"),
                new XAttribute("segmentAlignment", "true"),
                new XAttribute("startWithSAP", "1"),
                BuildTrack(ns, "audio", plan.AudioCodecs, null, null, plan.AudioBandwidth,
                    plan.AudioSegmentDuration, plan.AudioTimescale, plan.Audio.Segments)));

        var document = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "MPD",
                new XAttribute("type", "static"),
                new XAttribute("profiles", "urn:mpeg:dash:profile:isoff-live:2011"),
                new XAttribute("minBufferTime", "PT1S"),
                new XAttribute("mediaPresentationDuration", XmlConvert.ToString(plan.Duration)),
                period));

        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false }))
            document.Save(writer);
        return output.ToArray();
    }

    private static (int Width, int Height, TimeSpan Duration) ParseOfflineManifest(byte[] bytes, HashSet<string> entries)
    {
        XDocument document;
        using (var input = new MemoryStream(bytes))
        using (var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 256 * 1024
        }))
        {
            document = XDocument.Load(reader, LoadOptions.None);
        }

        var root = document.Root;
        if (root?.Name != DashNamespace + "MPD" || (string?)root.Attribute("type") != "static")
            throw new InvalidDataException("Stored manifest is not static DASH.");
        var duration = XmlConvert.ToTimeSpan((string)root.Attribute("mediaPresentationDuration")!);
        if (duration <= TimeSpan.Zero || duration > MaximumPlayableDuration || root.Elements(DashNamespace + "Period").Count() != 1)
            throw new InvalidDataException("Stored manifest has invalid duration.");

        var adaptations = root.Element(DashNamespace + "Period")!.Elements(DashNamespace + "AdaptationSet").ToArray();
        var video = adaptations.SingleOrDefault(item => (string?)item.Attribute("contentType") == "video");
        var audio = adaptations.SingleOrDefault(item => (string?)item.Attribute("contentType") == "audio");
        if (video is null || audio is null)
            throw new InvalidDataException("Stored trailer is missing a track.");

        var videoRepresentation = video.Elements(DashNamespace + "Representation").Single();
        var audioRepresentation = audio.Elements(DashNamespace + "Representation").Single();
        if (((string?)videoRepresentation.Attribute("codecs"))?.StartsWith("avc1.", StringComparison.OrdinalIgnoreCase) != true
            || ((string?)audioRepresentation.Attribute("codecs"))?.StartsWith("mp4a.40.2", StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException("Stored trailer uses unsupported codecs.");

        var width = ReadIntAttribute(videoRepresentation, "width", 0);
        var height = ReadIntAttribute(videoRepresentation, "height", 0);
        if (width is <= 0 or > 2560 || height is <= 0 or > 720)
            throw new InvalidDataException("Stored trailer resolution exceeds offline limit.");

        var referenced = new HashSet<string>(StringComparer.Ordinal) { "manifest.mpd", "cache.json" };
        ValidateSegmentList(videoRepresentation, "video", entries, referenced);
        ValidateSegmentList(audioRepresentation, "audio", entries, referenced);
        if (!referenced.SetEquals(entries))
            throw new InvalidDataException("Package contains undeclared entries.");
        return (width, height, duration);
    }

    private static void ValidateSegmentList(XElement representation, string kind, HashSet<string> entries,
        HashSet<string> referenced)
    {
        var list = representation.Element(DashNamespace + "SegmentList")
            ?? throw new InvalidDataException("Stored manifest is missing SegmentList.");
        if (ReadLongAttribute(list, "duration", true) <= 0 || ReadLongAttribute(list, "timescale", false, 1) <= 0)
            throw new InvalidDataException("Invalid SegmentList timing.");
        var initialization = (string?)list.Element(DashNamespace + "Initialization")?.Attribute("sourceURL");
        var expectedInit = kind + "/init.m4s";
        if (initialization != expectedInit || !entries.Contains(expectedInit))
            throw new InvalidDataException("Missing initialization segment.");
        referenced.Add(expectedInit);

        var segments = list.Elements(DashNamespace + "SegmentURL").Select(item => (string?)item.Attribute("media")).ToArray();
        if (segments.Length is < 1 or > MaximumSegmentsPerTrack)
            throw new InvalidDataException("Invalid segment count.");
        for (var index = 0; index < segments.Length; index++)
        {
            var expected = $"{kind}/segment-{index + 1:00000}.m4s";
            if (segments[index] != expected || !entries.Contains(expected))
                throw new InvalidDataException("Segment path is not permitted.");
            referenced.Add(expected);
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static bool IsSafeTemplatePath(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 240
        && !value.StartsWith("/", StringComparison.Ordinal)
        && !value.Contains('\\') && !value.Contains(':') && !value.Contains('?') && !value.Contains('#')
        && value.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));

    private static bool IsDigits(string value) =>
        value.Length is > 0 and <= 24 && value.All(char.IsAsciiDigit);

    private static long ReadLongAttribute(XElement element, string name, bool required, long fallback = 0)
    {
        var text = (string?)element.Attribute(name);
        if (text is null) return required ? 0 : fallback;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static int ReadIntAttribute(XElement element, string name, int fallback) =>
        int.TryParse((string?)element.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static void RejectRedirect(HttpStatusCode statusCode)
    {
        if (statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            throw new InvalidDataException("Steam redirected a trailer request; safe download cancelled.");
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void EnsureSafeDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full) ?? throw new InvalidDataException("Cache directory must be absolute.");
        foreach (var segment in full[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current)) Directory.CreateDirectory(current);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Cache directory cannot traverse symlinks or reparse points.");
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (_ownsHttp) _http.Dispose();
    }

    private sealed record CacheMetadata(
        int Version, string Provider, string AppId, string MediaId,
        string DisplayName, int Width, int Height, long DurationMilliseconds);

    private sealed record TrackRepresentation(
        string Id, string InitializationTemplate, string MediaTemplate,
        long StartNumber, long DurationUnits, long Timescale, double SecondsPerSegment,
        string Codecs, int Width, int Height, int Bandwidth);

    private sealed record RemoteTrack(Uri InitializationUri, IReadOnlyList<Uri> Segments);

    private sealed record RemoteCachePlan(
        RemoteTrack Video, RemoteTrack Audio, int Width, int Height,
        string VideoCodecs, string AudioCodecs, int VideoBandwidth, int AudioBandwidth,
        long VideoSegmentDuration, long VideoTimescale, long AudioSegmentDuration, long AudioTimescale,
        TimeSpan Duration);
}
