using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.SaveGames;

public sealed record LudusaviCommandResult(int ExitCode, string StandardOutput, string StandardError);
public sealed record LudusaviBackupReview(string ReviewId, long GameId, string GameTitle,
    string StandardOutput, string StandardError, int PreviewExitCode, DateTimeOffset CreatedAtUtc);

public interface ILudusaviProcessRunner
{
    Task<LudusaviCommandResult> RunAsync(string executablePath, IReadOnlyList<string> arguments,
        string workingDirectory, CancellationToken cancellationToken = default);
}

public sealed class SystemLudusaviProcessRunner : ILudusaviProcessRunner
{
    private const int MaximumOutputBytes = 1024 * 1024;

    public async Task<LudusaviCommandResult> RunAsync(string executablePath, IReadOnlyList<string> arguments,
        string workingDirectory, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException("Ludusavi could not be started.");
        using var registration = cancellationToken.Register(() => TryKill(process));
        var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, process, cancellationToken);
        var stderr = ReadBoundedAsync(process.StandardError.BaseStream, process, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            var output = await stdout;
            var error = await stderr;
            return new LudusaviCommandResult(process.ExitCode, output, error);
        }
        catch
        {
            TryKill(process);
            try { await process.WaitForExitAsync(CancellationToken.None); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("LudusaviToolService", "LudusaviToolService suppressed exception", diagnosticError); }
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(Stream stream, Process process, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + count > MaximumOutputBytes)
            {
                TryKill(process);
                throw new InvalidDataException("Ludusavi returned more than the allowed output size.");
            }
            output.Write(buffer, 0, count);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }
}

public sealed class LudusaviToolService : IDisposable
{
    public const string PinnedVersion = "0.31.0";
    public const long MaximumReleaseBytes = 20L * 1024 * 1024;
    public const string ReleaseArchiveSha256 = "f47a8ad8c708f01d2eb124704973beffab205e292f5287a10fc4a101f8d68706";
    public static readonly Uri ReleaseArchiveUri = new("https://github.com/mtkennerly/ludusavi/releases/download/v0.31.0/ludusavi-v0.31.0-win64.zip");
    private const string LinuxReleaseArchiveSha256 = "7322ff45d41eae7ae064a80d8c9ecccc5b8fb6fc090a603a66369cd4b054068d";
    private static readonly Uri LinuxReleaseArchiveUri = new("https://github.com/mtkennerly/ludusavi/releases/download/v0.31.0/ludusavi-v0.31.0-linux.tar.gz");
    private const long MaximumExecutableBytes = 100L * 1024 * 1024;

    private readonly string _dataRoot;
    private readonly string _toolRoot;
    private readonly string _configRoot;
    private readonly string _backupRoot;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ILudusaviProcessRunner _runner;
    private readonly Func<long, bool> _isGameActive;
    private readonly string? _winePrefix;
    private readonly ConcurrentDictionary<string, LudusaviBackupReview> _reviews = new(StringComparer.Ordinal);

    public LudusaviToolService(string dataRoot, Func<long, bool>? isGameActive = null,
        HttpClient? httpClient = null, ILudusaviProcessRunner? processRunner = null, string? winePrefix = null)
    {
        _dataRoot = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(dataRoot, "library.db")))!;
        _toolRoot = Path.Combine(_dataRoot, "Tools", "Ludusavi");
        _configRoot = Path.Combine(_toolRoot, "Config");
        _backupRoot = Path.Combine(_dataRoot, "GameSaveBackups", "Ludusavi");
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(2)
        };
        _runner = processRunner ?? new SystemLudusaviProcessRunner();
        _isGameActive = isGameActive ?? (_ => false);
        _winePrefix = NormalizeWinePrefix(winePrefix);
    }

    private static string ExecutableFileName => OperatingSystem.IsLinux() ? "ludusavi" : "ludusavi.exe";
    public string ExecutablePath => Path.Combine(_toolRoot, "v" + PinnedVersion, ExecutableFileName);
    public string BackupPath => _backupRoot;
    public bool IsInstalled => File.Exists(ExecutablePath) || (OperatingSystem.IsLinux() && FindSystemExecutable() is not null);
    public bool HasManifest => File.Exists(Path.Combine(_configRoot, "manifest.yaml"));

    public static string? FindSystemExecutable(string? pathVariable = null)
    {
        if (!OperatingSystem.IsLinux()) return null;
        var pathEnv = pathVariable ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(entry, "ludusavi");
            if (File.Exists(candidate) && LaunchLess.Core.Platform.FileSystemPaths.HasExecuteBits(candidate))
                return candidate;
        }
        return null;
    }

    public string ResolvePreferredExecutable(bool allowSystemFallback = false) =>
        File.Exists(ExecutablePath) ? ExecutablePath : (allowSystemFallback ? FindSystemExecutable() ?? ExecutablePath : ExecutablePath);

    public async Task<string> InstallPinnedVersionAsync(CancellationToken cancellationToken = default)
    {
        PrepareToolDirectories();
        var finalDirectory = Path.GetDirectoryName(ExecutablePath)!;
        if (Directory.Exists(finalDirectory))
        {
            SavePathSafety.EnsureNoReparsePoints(finalDirectory);
            if (!File.Exists(ExecutablePath)) throw new InvalidDataException("The existing Ludusavi installation is incomplete.");
            var existingVersion = await GetVersionAsync(ExecutablePath, cancellationToken);
            if (!string.Equals(existingVersion, PinnedVersion, StringComparison.Ordinal))
                throw new InvalidDataException("The existing Ludusavi version does not match the verified release.");
            return ExecutablePath;
        }

        var archive = await DownloadReleaseAsync(cancellationToken);
        var stagingDirectory = Path.Combine(_toolRoot, ".install-" + Guid.NewGuid().ToString("N"));
        SavePathSafety.EnsureNoReparsePoints(stagingDirectory);
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            SavePathSafety.EnsureNoReparsePoints(stagingDirectory);
            var stagedExecutable = Path.Combine(stagingDirectory, ExecutableFileName);
            await using (var output = new FileStream(stagedExecutable, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                await ExtractExecutableAsync(archive, output, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(stagedExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var version = await GetVersionAsync(stagedExecutable, cancellationToken);
            if (!string.Equals(version, PinnedVersion, StringComparison.Ordinal))
                throw new InvalidDataException("The downloaded executable does not report the pinned Ludusavi version.");
            Directory.Move(stagingDirectory, finalDirectory);
            return ExecutablePath;
        }
        catch
        {
            TryDeleteStagingDirectory(stagingDirectory);
            throw;
        }
    }

    public async Task<LudusaviCommandResult> UpdateManifestAsync(CancellationToken cancellationToken = default)
    {
        EnsureInstalled();
        var arguments = new[] { "--config", _configRoot, "manifest", "update" };
        return await RunAsync(arguments, cancellationToken);
    }

    public async Task<LudusaviCommandResult> FindCandidatesAsync(string gameTitle,
        CancellationToken cancellationToken = default)
    {
        var title = ValidateGameTitle(gameTitle);
        var arguments = new[] { "--config", _configRoot, "--no-manifest-update", "find", "--api", "--multiple", "--backup", "--", title };
        return await RunAsync(arguments, cancellationToken);
    }

    public async Task<LudusaviBackupReview> PreviewBackupAsync(long gameId, string gameTitle,
        CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) throw new ArgumentOutOfRangeException(nameof(gameId));
        if (_isGameActive(gameId)) throw new InvalidOperationException("Close the game before scanning its saves.");
        var title = ValidateGameTitle(gameTitle);
        var arguments = BuildBackupArguments(title, preview: true, force: false, _winePrefix);
        var result = await RunAsync(arguments, cancellationToken);
        var review = new LudusaviBackupReview(Guid.NewGuid().ToString("N"), gameId, title,
            result.StandardOutput, result.StandardError, result.ExitCode, DateTimeOffset.UtcNow);
        _reviews[review.ReviewId] = review;
        if (_reviews.Count > 32)
        {
            foreach (var old in _reviews.Where(entry => entry.Key != review.ReviewId)
                         .OrderBy(entry => entry.Value.CreatedAtUtc).Take(_reviews.Count - 32))
                _reviews.TryRemove(old.Key, out _);
        }
        return review;
    }

    public async Task<LudusaviCommandResult> BackupReviewedAsync(LudusaviBackupReview reviewed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (!_reviews.TryRemove(reviewed.ReviewId, out var current)
            || current != reviewed || current.PreviewExitCode != 0
            || DateTimeOffset.UtcNow - current.CreatedAtUtc > TimeSpan.FromMinutes(5))
            throw new InvalidOperationException("Review Ludusavi's proposed files again before backing them up.");
        if (_isGameActive(current.GameId)) throw new InvalidOperationException("Close the game before backing up its saves.");
        var result = await RunAsync(BuildBackupArguments(current.GameTitle, preview: false, force: true, _winePrefix), cancellationToken);
        if (result.ExitCode != 0) throw new InvalidOperationException(DescribeFailure(result));
        return result;
    }

    public async Task<LudusaviCommandResult> RestoreBackupAsync(long gameId, string gameTitle,
        string? backupName = null, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) throw new ArgumentOutOfRangeException(nameof(gameId));
        if (_isGameActive(gameId)) throw new InvalidOperationException("Close the game before restoring its saves.");
        var result = await RunAsync(BuildRestoreArguments(gameTitle, backupName, _winePrefix), cancellationToken);
        if (result.ExitCode != 0) throw new InvalidOperationException(DescribeFailure(result));
        return result;
    }

    public static IReadOnlyList<string> BuildRestoreArguments(string gameTitle, string? backupName = null, string? winePrefix = null)
    {
        var args = new List<string>
        {
            "--config", "<CONFIG>", "--no-manifest-update", "restore", "--api", "--force", "--path", "<BACKUP>"
        };
        if (!string.IsNullOrWhiteSpace(backupName)) args.AddRange(["--backup", backupName.Trim()]);
        if (NormalizeWinePrefix(winePrefix) is { } prefix) args.AddRange(["--wine-prefix", prefix]);
        args.Add("--");
        args.Add(ValidateGameTitle(gameTitle));
        return args;
    }

    public static IReadOnlyList<string> BuildBackupArguments(string gameTitle, bool preview, bool force, string? winePrefix = null)
    {
        var args = new List<string>
        {
            "--config", "<CONFIG>", "--no-manifest-update", "backup", "--api", "--no-cloud-sync",
            "--path", "<BACKUP>", "--full-limit", "5", "--differential-limit", "0", "--dump-registry"
        };
        if (preview) args.Add("--preview");
        if (force) args.Add("--force");
        if (NormalizeWinePrefix(winePrefix) is { } prefix) args.AddRange(["--wine-prefix", prefix]);
        args.Add("--");
        args.Add(ValidateGameTitle(gameTitle));
        return args;
    }

    private static async Task ExtractExecutableAsync(byte[] archive, Stream output, CancellationToken ct)
    {
        using var memory = new MemoryStream(archive, writable: false);
        if (OperatingSystem.IsLinux())
        {
            using var gzip = new GZipStream(memory, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            var copied = false;
            while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
            {
                if (!string.Equals(entry.Name, ExecutableFileName, StringComparison.Ordinal)) continue;
                if (copied || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                    || entry.Length is <= 0 or > MaximumExecutableBytes || entry.DataStream is not { } executable)
                    throw new InvalidDataException("The verified Ludusavi archive has an unexpected executable.");
                await executable.CopyToAsync(output, 64 * 1024, ct);
                copied = true;
            }
            if (!copied) throw new InvalidDataException("The verified Ludusavi archive has no executable.");
            return;
        }

        using var zip = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: false);
        var entries = zip.Entries.Where(entry => string.Equals(entry.FullName.Replace('\\', '/'), ExecutableFileName, StringComparison.Ordinal)).ToArray();
        if (entries.Length != 1 || entries[0].Length is <= 0 or > MaximumExecutableBytes || IsZipSymlink(entries[0]))
            throw new InvalidDataException("The verified Ludusavi archive has an unexpected layout.");
        await using var input = entries[0].Open();
        await input.CopyToAsync(output, 64 * 1024, ct);
    }

    private async Task<LudusaviCommandResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var executable = EnsureInstalled();
        SavePathSafety.CreateDirectoriesWithoutReparsePoints(_toolRoot, _configRoot);
        SavePathSafety.CreateDirectoriesWithoutReparsePoints(_dataRoot, _backupRoot);
        var actualArguments = arguments.Select(argument => argument switch
        {
            "<CONFIG>" => _configRoot,
            "<BACKUP>" => _backupRoot,
            _ => argument
        }).ToArray();
        var result = await _runner.RunAsync(executable, actualArguments, _toolRoot, ct);
        return result;
    }

    private async Task<byte[]> DownloadReleaseAsync(CancellationToken ct)
    {
        var current = OperatingSystem.IsLinux() ? LinuxReleaseArchiveUri : ReleaseArchiveUri;
        var expectedHash = OperatingSystem.IsLinux() ? LinuxReleaseArchiveSha256 : ReleaseArchiveSha256;
        for (var attempt = 0; attempt <= 5; attempt++)
        {
            if (!IsTrustedReleaseUri(current)) throw new InvalidDataException("The Ludusavi release redirected to an untrusted host.");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is null || attempt == 5) throw new HttpRequestException("The Ludusavi release redirect is invalid.");
                current = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(current, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaximumReleaseBytes)
                throw new InvalidDataException("The Ludusavi release archive exceeds the size limit.");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = await input.ReadAsync(buffer, ct)) > 0)
            {
                if (output.Length + count > MaximumReleaseBytes)
                    throw new InvalidDataException("The Ludusavi release archive exceeds the size limit.");
                await output.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            var bytes = output.ToArray();
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The Ludusavi release archive failed its SHA-256 check.");
            return bytes;
        }
        throw new HttpRequestException("The Ludusavi release redirected too many times.");
    }

    private async Task<string> GetVersionAsync(string executable, CancellationToken ct)
    {
        var result = await _runner.RunAsync(executable, ["--version"], _toolRoot, ct);
        if (result.ExitCode != 0) throw new InvalidDataException("The Ludusavi executable could not report its version.");
        var text = result.StandardOutput + "\n" + result.StandardError;
        if (!text.Contains(PinnedVersion, StringComparison.Ordinal)) throw new InvalidDataException("The Ludusavi executable is not the pinned version.");
        return PinnedVersion;
    }

    private void PrepareToolDirectories()
    {
        SavePathSafety.EnsureNoReparsePoints(_dataRoot);
        SavePathSafety.CreateDirectoriesWithoutReparsePoints(_dataRoot, _toolRoot);
    }

    private string EnsureInstalled()
    {
        if (File.Exists(ExecutablePath))
        {
            SavePathSafety.EnsureNoReparsePoints(ExecutablePath);
            return ExecutablePath;
        }
        if (OperatingSystem.IsLinux() && FindSystemExecutable() is { } systemExecutable)
            return systemExecutable;
        throw new InvalidOperationException("Install the verified Ludusavi version first.");
    }

    private static string ValidateGameTitle(string gameTitle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameTitle);
        var title = gameTitle.Trim();
        if (title.Length > 256 || title.Any(char.IsControl)) throw new ArgumentException("The Ludusavi game title is invalid.", nameof(gameTitle));
        return title;
    }

    private static string? NormalizeWinePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return null;
        if (!Path.IsPathFullyQualified(prefix)) throw new ArgumentException("The Wine prefix must be an absolute path.", nameof(prefix));
        return Path.GetFullPath(prefix);
    }

    private static string DescribeFailure(LudusaviCommandResult result)
    {
        var detail = string.Join(Environment.NewLine, new[] { result.StandardError, result.StandardOutput }
            .Where(text => !string.IsNullOrWhiteSpace(text))).Trim();
        if (detail.Length > 4000) detail = detail[..4000];
        return detail.Length == 0 ? $"Ludusavi exited with code {result.ExitCode}." : detail;
    }

    private static bool IsTrustedReleaseUri(Uri uri) => uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsZipSymlink(ZipArchiveEntry entry)
    {
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixMode == 0xA000;
    }

    private void TryDeleteStagingDirectory(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full) || !Path.GetFileName(full).StartsWith(".install-", StringComparison.Ordinal)) return;
            if (!string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(Path.GetFullPath(_toolRoot)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
            SavePathSafety.EnsureNoReparsePoints(full);
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly))
            {
                SavePathSafety.EnsureNoReparsePoints(file);
                File.Delete(file);
            }
            Directory.Delete(full);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        _reviews.Clear();
    }
}
