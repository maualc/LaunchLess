using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public sealed record YouTubeToolBinaryStatus(
    string Name,
    bool IsAvailable,
    string? ResolvedPath,
    bool IsUserManaged)
{
    public string StatusLabel => IsAvailable
        ? (IsUserManaged ? $"{Name}: Ready (managed)" : $"{Name}: Ready (system)")
        : $"{Name}: Missing";
}

public sealed record YouTubeToolsStatus(
    YouTubeToolBinaryStatus YtDlp,
    YouTubeToolBinaryStatus Deno,
    YouTubeToolBinaryStatus Ffmpeg,
    string ToolsDirectory,
    string FfmpegInstallGuidance)
{
    public bool AllManagedToolsReady => YtDlp.IsAvailable && Deno.IsAvailable;
    public bool AllToolsReady => YtDlp.IsAvailable && Deno.IsAvailable && Ffmpeg.IsAvailable;
}

public sealed record YouTubeToolInstallProgress(
    string ToolName,
    string Stage,
    double? Percent,
    string Message);

[SupportedOSPlatform("linux")]
public sealed class LinuxYouTubeToolInstaller
{
    private const long MaxYtDlpBytes = 64L * 1024 * 1024;
    private const long MaxDenoArchiveBytes = 128L * 1024 * 1024;
    private const long MaxDenoExtractedBytes = 256L * 1024 * 1024;
    private const int MaxChecksumFileBytes = 256 * 1024;

    private static readonly HttpClient DefaultHttp = CreateHttpClient();
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    private readonly string _toolsDirectory;
    private readonly LinuxGameLauncher _launcher;
    private readonly HttpClient _http;
    private readonly Architecture _architecture;

    public LinuxYouTubeToolInstaller(
        XdgPlatformPaths? paths = null,
        HttpClient? httpClient = null,
        LinuxGameLauncher? launcher = null,
        Architecture? architecture = null)
        : this(
            Path.Combine((paths ?? XdgPlatformPaths.Resolve()).DataDirectory, "tools"),
            httpClient,
            launcher,
            architecture)
    { }

    public LinuxYouTubeToolInstaller(
        string toolsDirectory,
        HttpClient? httpClient = null,
        LinuxGameLauncher? launcher = null,
        Architecture? architecture = null)
    {
        if (string.IsNullOrWhiteSpace(toolsDirectory) || !Path.IsPathFullyQualified(toolsDirectory))
            throw new ArgumentException("Tools directory must be an absolute path.", nameof(toolsDirectory));

        _toolsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(toolsDirectory));
        _http = httpClient ?? DefaultHttp;
        _launcher = launcher ?? CreateLauncherWithToolsDirectory(_toolsDirectory);
        _architecture = architecture ?? RuntimeInformation.ProcessArchitecture;
    }

    public string ToolsDirectory => _toolsDirectory;
    public string ManagedYtDlpPath => Path.Combine(_toolsDirectory, "yt-dlp");
    public string ManagedDenoPath => Path.Combine(_toolsDirectory, "deno");

    public LinuxGameLauncher CreateAwareLauncher() => CreateLauncherWithToolsDirectory(_toolsDirectory);

    public YouTubeToolsStatus InspectStatus() => new(
        DetectTool("yt-dlp", ManagedYtDlpPath),
        DetectTool("deno", ManagedDenoPath),
        DetectTool("ffmpeg", Path.Combine(_toolsDirectory, "ffmpeg")),
        _toolsDirectory,
        GetFfmpegInstallGuidance());

    public string? LocateTool(string toolName) =>
        DetectTool(toolName, Path.Combine(_toolsDirectory, toolName)).ResolvedPath;

    public async Task<YouTubeToolsStatus> InstallManagedToolsAsync(
        IProgress<YouTubeToolInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        await InstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_toolsDirectory);

            var current = InspectStatus();
            if (!current.YtDlp.IsAvailable)
                await InstallYtDlpCoreAsync(progress, ct).ConfigureAwait(false);
            else
                progress?.Report(new YouTubeToolInstallProgress("yt-dlp", "Ready", 100, "yt-dlp is already installed."));

            if (!current.Deno.IsAvailable)
                await InstallDenoCoreAsync(progress, ct).ConfigureAwait(false);
            else
                progress?.Report(new YouTubeToolInstallProgress("deno", "Ready", 100, "deno is already installed."));

            var updated = InspectStatus();
            if (!updated.Ffmpeg.IsAvailable)
            {
                progress?.Report(new YouTubeToolInstallProgress(
                    "ffmpeg",
                    "Manual",
                    100,
                    $"ffmpeg is recommended for stream muxing. Install via: {updated.FfmpegInstallGuidance}"));
            }
            return updated;
        }
        finally
        {
            InstallGate.Release();
        }
    }

    public async Task<string> InstallYtDlpAsync(
        IProgress<YouTubeToolInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        await InstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_toolsDirectory);
            return await InstallYtDlpCoreAsync(progress, ct).ConfigureAwait(false);
        }
        finally
        {
            InstallGate.Release();
        }
    }

    public async Task<string> InstallDenoAsync(
        IProgress<YouTubeToolInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        await InstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_toolsDirectory);
            return await InstallDenoCoreAsync(progress, ct).ConfigureAwait(false);
        }
        finally
        {
            InstallGate.Release();
        }
    }

    public static string GetFfmpegInstallGuidance(string? osReleaseContent = null)
    {
        var content = osReleaseContent;
        if (content is null && File.Exists("/etc/os-release"))
        {
            try { content = File.ReadAllText("/etc/os-release"); }
            catch (IOException) { content = ""; }
            catch (UnauthorizedAccessException) { content = ""; }
        }

        var lower = (content ?? "").ToLowerInvariant();
        if (lower.Contains("ubuntu", StringComparison.Ordinal)
            || lower.Contains("debian", StringComparison.Ordinal)
            || lower.Contains("pop!_os", StringComparison.Ordinal)
            || lower.Contains("mint", StringComparison.Ordinal))
            return "sudo apt update && sudo apt install -y ffmpeg";

        if (lower.Contains("fedora", StringComparison.Ordinal)
            || lower.Contains("bazzite", StringComparison.Ordinal)
            || lower.Contains("nobara", StringComparison.Ordinal))
            return "sudo dnf install -y ffmpeg-free";

        if (lower.Contains("arch", StringComparison.Ordinal)
            || lower.Contains("steamos", StringComparison.Ordinal)
            || lower.Contains("manjaro", StringComparison.Ordinal)
            || lower.Contains("endeavouros", StringComparison.Ordinal)
            || lower.Contains("cachyos", StringComparison.Ordinal))
            return "sudo pacman -S --needed ffmpeg";

        if (lower.Contains("opensuse", StringComparison.Ordinal) || lower.Contains("suse", StringComparison.Ordinal))
            return "sudo zypper install -y ffmpeg";

        return "Install ffmpeg using your Linux distribution's package manager (apt, dnf, pacman, or zypper).";
    }

    private async Task<string> InstallYtDlpCoreAsync(
        IProgress<YouTubeToolInstallProgress>? progress,
        CancellationToken ct)
    {
        var assetName = _architecture switch
        {
            Architecture.X64 => "yt-dlp_linux",
            Architecture.Arm64 => "yt-dlp_linux_aarch64",
            _ => throw new PlatformNotSupportedException($"Unsupported Linux CPU architecture for yt-dlp: {_architecture}.")
        };

        var checksumUri = new Uri("https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS");
        var binaryUri = new Uri($"https://github.com/yt-dlp/yt-dlp/releases/latest/download/{assetName}");

        progress?.Report(new YouTubeToolInstallProgress("yt-dlp", "Checksum", 0, "Fetching official yt-dlp SHA-256 checksums…"));
        var checksumText = await FetchSmallTextAsync(checksumUri, MaxChecksumFileBytes, ct).ConfigureAwait(false);
        var expectedSha256 = ParseSha256SumEntry(checksumText, assetName)
            ?? throw new InvalidDataException($"Official yt-dlp SHA2-256SUMS did not list {assetName}.");

        var staged = Path.Combine(_toolsDirectory, $".yt-dlp-{Guid.NewGuid():N}.download");
        try
        {
            await DownloadAndVerifyAsync("yt-dlp", binaryUri, staged, expectedSha256, MaxYtDlpBytes, progress, ct).ConfigureAwait(false);
            FileSystemPaths.EnsureExecutable(staged);
            File.Move(staged, ManagedYtDlpPath, overwrite: true);
            FileSystemPaths.EnsureExecutable(ManagedYtDlpPath);
            progress?.Report(new YouTubeToolInstallProgress("yt-dlp", "Installed", 100, $"Installed verified yt-dlp to {ManagedYtDlpPath}."));
            return ManagedYtDlpPath;
        }
        finally
        {
            TryDeleteFile(staged);
        }
    }

    private async Task<string> InstallDenoCoreAsync(
        IProgress<YouTubeToolInstallProgress>? progress,
        CancellationToken ct)
    {
        var archiveName = _architecture switch
        {
            Architecture.X64 => "deno-x86_64-unknown-linux-gnu.zip",
            Architecture.Arm64 => "deno-aarch64-unknown-linux-gnu.zip",
            _ => throw new PlatformNotSupportedException($"Unsupported Linux CPU architecture for deno: {_architecture}.")
        };

        var checksumUri = new Uri($"https://github.com/denoland/deno/releases/latest/download/{archiveName}.sha256sum");
        var archiveUri = new Uri($"https://github.com/denoland/deno/releases/latest/download/{archiveName}");

        progress?.Report(new YouTubeToolInstallProgress("deno", "Checksum", 0, "Fetching official deno SHA-256 checksum…"));
        var checksumText = await FetchSmallTextAsync(checksumUri, MaxChecksumFileBytes, ct).ConfigureAwait(false);
        var expectedSha256 = ParseSha256SumEntry(checksumText, archiveName)
            ?? ParseSingleSha256Line(checksumText)
            ?? throw new InvalidDataException($"Official deno checksum file did not contain a valid SHA-256 digest for {archiveName}.");

        var stagedArchive = Path.Combine(_toolsDirectory, $".deno-{Guid.NewGuid():N}.zip");
        var stagedBinary = Path.Combine(_toolsDirectory, $".deno-{Guid.NewGuid():N}.bin");
        try
        {
            await DownloadAndVerifyAsync("deno", archiveUri, stagedArchive, expectedSha256, MaxDenoArchiveBytes, progress, ct).ConfigureAwait(false);

            progress?.Report(new YouTubeToolInstallProgress("deno", "Extracting", 95, "Extracting verified deno binary…"));
            using (var archive = ZipFile.OpenRead(stagedArchive))
            {
                var entry = archive.GetEntry("deno")
                    ?? throw new InvalidDataException("The deno archive does not contain the expected 'deno' executable.");
                if (entry.Length is <= 0 or > MaxDenoExtractedBytes)
                    throw new InvalidDataException("The deno executable inside the archive has an unexpected size.");

                await using var input = entry.Open();
                await using var output = new FileStream(stagedBinary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }

            FileSystemPaths.EnsureExecutable(stagedBinary);
            File.Move(stagedBinary, ManagedDenoPath, overwrite: true);
            FileSystemPaths.EnsureExecutable(ManagedDenoPath);
            progress?.Report(new YouTubeToolInstallProgress("deno", "Installed", 100, $"Installed verified deno to {ManagedDenoPath}."));
            return ManagedDenoPath;
        }
        finally
        {
            TryDeleteFile(stagedArchive);
            TryDeleteFile(stagedBinary);
        }
    }

    private async Task DownloadAndVerifyAsync(
        string toolName,
        Uri uri,
        string destinationPath,
        string expectedSha256Hex,
        long maxBytes,
        IProgress<YouTubeToolInstallProgress>? progress,
        CancellationToken ct)
    {
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var totalBytes = response.Content.Headers.ContentLength;
        if (totalBytes is > 0 && totalBytes.Value > maxBytes)
            throw new InvalidDataException($"The {toolName} download exceeds the allowed size limit.");

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[65536];
        long downloaded = 0;
        int read;
        var lastReportedPercent = -1;

        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            downloaded += read;
            if (downloaded > maxBytes)
                throw new InvalidDataException($"The {toolName} download exceeded the maximum allowed size.");

            hash.AppendData(buffer.AsSpan(0, read));
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

            if (totalBytes is > 0)
            {
                var percent = (int)Math.Clamp(downloaded * 90L / totalBytes.Value, 0, 90);
                if (percent != lastReportedPercent)
                {
                    lastReportedPercent = percent;
                    progress?.Report(new YouTubeToolInstallProgress(
                        toolName, "Downloading", percent,
                        $"Downloading {toolName} ({downloaded / (1024.0 * 1024.0):F1} / {totalBytes.Value / (1024.0 * 1024.0):F1} MiB)…"));
                }
            }
            else
            {
                progress?.Report(new YouTubeToolInstallProgress(
                    toolName, "Downloading", null,
                    $"Downloading {toolName} ({downloaded / (1024.0 * 1024.0):F1} MiB)…"));
            }
        }

        progress?.Report(new YouTubeToolInstallProgress(toolName, "Verifying", 92, $"Verifying {toolName} SHA-256 checksum…"));
        var actualHash = hash.GetHashAndReset();
        var expectedHash = Convert.FromHexString(expectedSha256Hex);
        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
            throw new InvalidDataException($"The downloaded {toolName} binary failed SHA-256 verification.");
    }

    private async Task<string> FetchSmallTextAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidDataException("Checksum file exceeds maximum allowed size.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidDataException("Checksum file exceeds maximum allowed size.");
            ms.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private YouTubeToolBinaryStatus DetectTool(string name, string managedPath)
    {
        if (File.Exists(managedPath) && FileSystemPaths.HasExecuteBits(managedPath))
            return new YouTubeToolBinaryStatus(name, IsAvailable: true, managedPath, IsUserManaged: true);

        var systemPath = _launcher.LocateExecutable(name);
        if (!string.IsNullOrWhiteSpace(systemPath))
        {
            var isManaged = string.Equals(Path.GetFullPath(systemPath), Path.GetFullPath(managedPath), StringComparison.Ordinal);
            return new YouTubeToolBinaryStatus(name, IsAvailable: true, systemPath, IsUserManaged: isManaged);
        }

        return new YouTubeToolBinaryStatus(name, IsAvailable: false, ResolvedPath: null, IsUserManaged: false);
    }

    internal static string? ParseSha256SumEntry(string checksumContent, string targetFileName)
    {
        foreach (var rawLine in checksumContent.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var hex = parts[0].Trim();
            var file = parts[^1].Trim().TrimStart('*');
            if (hex.Length == 64 && hex.All(Uri.IsHexDigit)
                && string.Equals(Path.GetFileName(file), targetFileName, StringComparison.Ordinal))
                return hex.ToLowerInvariant();
        }
        return null;
    }

    internal static string? ParseSingleSha256Line(string checksumContent)
    {
        var first = checksumContent.Split(['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is { Length: 64 } && first.All(Uri.IsHexDigit) ? first.ToLowerInvariant() : null;
    }

    private static LinuxGameLauncher CreateLauncherWithToolsDirectory(string toolsDirectory) =>
        new(
            Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin",
            File.Exists("/.flatpak-info"),
            [toolsDirectory]);

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("YouTubeToolsInstaller"));
        return client;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
