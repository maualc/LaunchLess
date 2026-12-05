using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services;

public sealed record AppReleaseInfo(
    string Version,
    string TagName,
    string Title,
    string ReleaseNotes,
    DateTimeOffset? PublishedAtUtc,
    string ReleasePageUrl,
    string? InstallerDownloadUrl,
    string? InstallerFileName,
    long? InstallerSizeBytes,
    string? ExpectedSha256);

public sealed record AppUpdateCheckResult(
    string CurrentVersion,
    bool UpdateAvailable,
    AppReleaseInfo? LatestRelease);

public sealed record AppUpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double Percent);

public enum AppUpdateChannel { WindowsInstaller, AppImage, Flatpak, LinuxPortable, LinuxSystemPackage }

/// <summary>
/// Checks GitHub Releases for newer LaunchLess versions, downloads the Windows installer
/// safely from verified GitHub hosts, validates the PE executable header and optional SHA-256,
/// and hands off installation to Inno Setup.
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    public const string CheckOnStartupPreference = "updates.checkOnStartup";
    public const string DefaultRepository = "maualc/LaunchLess";
    private const long MaximumInstallerBytes = 512L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _repository;
    private readonly string _updatesRoot;
    private readonly AppUpdateChannel _channel;

    public AppUpdateService(string dataRoot, HttpClient? httpClient = null, string repository = DefaultRepository,
        AppUpdateChannel channel = AppUpdateChannel.WindowsInstaller)
    {
        _repository = repository;
        _channel = channel;
        _updatesRoot = Path.Combine(Path.GetFullPath(dataRoot), "Updates");
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = TimeSpan.FromMinutes(10);
    }

    public static string CurrentVersion
    {
        get
        {
            var info = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus >= 0 ? info[..plus] : info;
            }
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        }
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(string? currentVersionOverride = null, CancellationToken ct = default)
    {
        var current = string.IsNullOrWhiteSpace(currentVersionOverride) ? CurrentVersion : currentVersionOverride.Trim();
        using var request = CreateGitHubApiRequest($"https://api.github.com/repos/{_repository}/releases/latest", current);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        AppReleaseInfo? release;
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            release = await TryFetchLatestFromReleaseListAsync(current, ct);
        }
        else if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub Releases respondió HTTP {(int)response.StatusCode}.");
        }
        else
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            release = ParseLatestRelease(json, _channel);
        }

        if (_channel is AppUpdateChannel.AppImage or AppUpdateChannel.LinuxPortable && release is { InstallerDownloadUrl: null })
            release = await TryFetchLatestFromReleaseListAsync(current, ct);

        if (release is null)
            return new AppUpdateCheckResult(current, false, null);

        var isNewer = CompareVersions(release.Version, current) > 0;
        return new AppUpdateCheckResult(current, isNewer, release);
    }

    private async Task<AppReleaseInfo?> TryFetchLatestFromReleaseListAsync(string currentVersion, CancellationToken ct)
    {
        using var request = CreateGitHubApiRequest($"https://api.github.com/repos/{_repository}/releases?per_page=10", currentVersion);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub Releases respondió HTTP {(int)response.StatusCode}.");

        var json = await response.Content.ReadAsStringAsync(ct);
        return ParseLatestReleaseFromList(json, _channel);
    }

    private static HttpRequestMessage CreateGitHubApiRequest(string url, string currentVersion)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"LaunchLess/{currentVersion}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return request;
    }

    public async Task<string> DownloadInstallerAsync(
        AppReleaseInfo release,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(release.InstallerFileName))
            throw new InvalidOperationException("Esta versión no incluye un instalador de Windows descargable.");
        if (!IsAllowedDownloadUri(release.InstallerDownloadUrl))
            throw new InvalidDataException("La dirección de descarga del instalador no pertenece a GitHub.");

        var safeFileName = Path.GetFileName(release.InstallerFileName);
        if (!safeFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("El archivo de actualización debe ser un instalador .exe.");

        Directory.CreateDirectory(_updatesRoot);
        var targetPath = Path.Combine(_updatesRoot, safeFileName);
        var tempPath = targetPath + ".part";
        TryDelete(tempPath);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.InstallerDownloadUrl);
            request.Headers.UserAgent.ParseAdd($"LaunchLess/{CurrentVersion}");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new IOException($"No se pudo descargar el instalador (HTTP {(int)response.StatusCode}).");

            var totalBytes = response.Content.Headers.ContentLength ?? release.InstallerSizeBytes;
            if (totalBytes is > MaximumInstallerBytes)
                throw new InvalidDataException("El instalador supera el límite de tamaño permitido.");

            long received = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                var checkedHeader = false;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    if (!checkedHeader)
                    {
                        if (read < 2 || buffer[0] != (byte)'M' || buffer[1] != (byte)'Z')
                            throw new InvalidDataException("El archivo descargado no es un ejecutable válido de Windows.");
                        checkedHeader = true;
                    }
                    received += read;
                    if (received > MaximumInstallerBytes)
                        throw new InvalidDataException("El instalador supera el límite de tamaño permitido.");
                    sha.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    var percent = totalBytes is > 0 ? Math.Clamp(received * 100d / totalBytes.Value, 0d, 100d) : 0d;
                    progress?.Report(new AppUpdateDownloadProgress(received, totalBytes, percent));
                }
            }

            if (received == 0) throw new InvalidDataException("El instalador descargado está vacío.");

            if (!string.IsNullOrWhiteSpace(release.ExpectedSha256))
            {
                var actualHash = Convert.ToHexString(sha.GetHashAndReset());
                if (!actualHash.Equals(release.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("La verificación SHA-256 del instalador no coincide.");
            }

            if (File.Exists(targetPath)) File.Delete(targetPath);
            File.Move(tempPath, targetPath);
            return targetPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static void LaunchInstaller(string installerPath)
    {
        if (!File.Exists(installerPath))
            throw new FileNotFoundException("No se encontró el instalador descargado.", installerPath);
        Process.Start(new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true
        })?.Dispose();
    }

    internal static AppReleaseInfo? ParseLatestRelease(string json, AppUpdateChannel channel = AppUpdateChannel.WindowsInstaller)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseReleaseElement(doc.RootElement, channel);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static AppReleaseInfo? ParseLatestReleaseFromList(string json, AppUpdateChannel channel = AppUpdateChannel.WindowsInstaller)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True) continue;
                if (item.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True) continue;
                var parsed = ParseReleaseElement(item, channel);
                if (parsed is not null && (channel == AppUpdateChannel.WindowsInstaller || parsed.InstallerDownloadUrl is not null)) return parsed;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AppReleaseInfo? ParseReleaseElement(JsonElement root, AppUpdateChannel channel)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
            ? tagEl.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrWhiteSpace(tag)) return null;

        var version = tag.TrimStart('v', 'V').Trim();
        var channelAsset = channel switch
        {
            AppUpdateChannel.AppImage => $"LaunchLess-{version}-x86_64.AppImage",
            AppUpdateChannel.Flatpak => $"LaunchLess-{version}-x86_64.flatpak",
            AppUpdateChannel.LinuxPortable => $"LaunchLess-{version}-linux-x64.tar.gz",
            _ => null
        };
        var title = root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString())
            ? nameEl.GetString()!
            : tag;
        var body = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
            ? bodyEl.GetString() ?? string.Empty
            : string.Empty;
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
            ? urlEl.GetString() ?? $"https://github.com/{DefaultRepository}/releases"
            : $"https://github.com/{DefaultRepository}/releases";
        DateTimeOffset? published = root.TryGetProperty("published_at", out var pubEl) && pubEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(pubEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedDate)
            ? parsedDate
            : null;

        string? installerUrl = null;
        string? installerName = null;
        long? installerSize = null;
        string? expectedSha256 = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var aName) && aName.ValueKind == JsonValueKind.String ? aName.GetString() : null;
                var download = asset.TryGetProperty("browser_download_url", out var aUrl) && aUrl.ValueKind == JsonValueKind.String ? aUrl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(download)) continue;
                var match = channel == AppUpdateChannel.WindowsInstaller
                    ? name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    : string.Equals(name, channelAsset, StringComparison.Ordinal);
                if (match)
                {
                    if (installerName is null || name.StartsWith("LaunchLess-Setup-", StringComparison.OrdinalIgnoreCase))
                    {
                        installerName = name;
                        installerUrl = download;
                        installerSize = asset.TryGetProperty("size", out var aSize) && aSize.TryGetInt64(out var sz) ? sz : null;
                        expectedSha256 = null;
                        if (asset.TryGetProperty("digest", out var digestEl) && digestEl.ValueKind == JsonValueKind.String)
                        {
                            var digest = digestEl.GetString() ?? string.Empty;
                            if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                                expectedSha256 = digest["sha256:".Length..];
                        }
                    }
                }
            }
        }

        return new AppReleaseInfo(version, tag, title, body, published, htmlUrl, installerUrl, installerName, installerSize, expectedSha256);
    }

    internal static bool IsAllowedDownloadUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443) return false;
        var host = uri.IdnHost;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static int CompareVersions(string left, string right)
    {
        var (lCore, lPre) = SplitVersion(left);
        var (rCore, rPre) = SplitVersion(right);
        var max = Math.Max(lCore.Length, rCore.Length);
        for (var i = 0; i < max; i++)
        {
            var lv = i < lCore.Length ? lCore[i] : 0;
            var rv = i < rCore.Length ? rCore[i] : 0;
            if (lv != rv) return lv.CompareTo(rv);
        }
        if (string.IsNullOrEmpty(lPre) && string.IsNullOrEmpty(rPre)) return 0;
        if (string.IsNullOrEmpty(lPre)) return 1; // Stable > prerelease
        if (string.IsNullOrEmpty(rPre)) return -1;
        return string.Compare(lPre, rPre, StringComparison.OrdinalIgnoreCase);
    }

    private static (int[] Core, string Prerelease) SplitVersion(string raw)
    {
        var cleaned = (raw ?? string.Empty).Trim().TrimStart('v', 'V');
        var dash = cleaned.IndexOf('-');
        var corePart = dash >= 0 ? cleaned[..dash] : cleaned;
        var prePart = dash >= 0 ? cleaned[(dash + 1)..] : string.Empty;
        var numbers = corePart.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0)
            .ToArray();
        return (numbers, prePart);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("AppUpdateService", "AppUpdateService suppressed exception", diagnosticError); }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
