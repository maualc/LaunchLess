using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux.Cef;

public enum CefInstallSource
{
    EnvironmentOverride,
    BundledAppImage,
    BundledFlatpak,
    UserManaged,
    SystemInstalled
}

public sealed record CefRuntimeLocation(
    string RootDirectory,
    string LibCefPath,
    string ResourcesDirectory,
    string LocalesDirectory,
    string? SubprocessExecutablePath,
    CefInstallSource Source,
    bool UseZypak,
    string? Version);

public sealed record CefInstallProgress(
    string Stage,
    double ProgressFraction,
    long BytesDownloaded,
    long? TotalBytes,
    string Message);

public sealed record CefReleaseDescriptor(
    string Version,
    string Architecture,
    Uri DownloadUri,
    string ExpectedSha256,
    long? ExpectedSizeBytes = null);

public sealed record CefInstalledManifest(
    int SchemaVersion,
    string Version,
    string Architecture,
    string ArchiveSha256,
    DateTimeOffset InstalledAtUtc);

/// <summary>
/// Discovers bundled, system, or XDG user-managed CEF (Chromium Embedded Framework) runtimes on Linux,
/// handles verified on-demand installation of official CEF minimal Linux binaries (x64 &amp; arm64), and
/// provides the <c>--cef-subprocess</c> handoff entry point for <c>Program.cs</c>.
/// </summary>
public sealed class CefRuntimeInstaller : IDisposable
{
    public const string SubprocessFlag = "--cef-subprocess";
    public const string EnvOverrideVariable = "LAUNCHLESS_CEF_DIR";
    public const string SpotifyIndexUrl = "https://cef-builds.spotifycdn.com/index.json";
    public const string SpotifyCdnBaseUrl = "https://cef-builds.spotifycdn.com/";
    public const string DefaultPinnedVersion = "133.4.2+g0852ba6+chromium-133.0.6943.127";

    private const long MaxArchiveBytes = 768L * 1024 * 1024;
    private const string CurrentPointerFileName = "current.txt";
    private const string ManifestFileName = "manifest.json";

    private static readonly string[] ChromiumSubprocessPrefixes =
    [
        "--type=renderer",
        "--type=gpu-process",
        "--type=utility",
        "--type=zygote",
        "--type=ppapi",
        "--type=broker",
        "--type=crashpad-handler",
        "--type=network"
    ];

    private static readonly string[] SystemCandidateDirs =
    [
        "/usr/lib/cef",
        "/usr/lib64/cef",
        "/usr/local/lib/cef",
        "/opt/cef"
    ];

    private readonly string _managedRoot;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public CefRuntimeInstaller(XdgPlatformPaths paths, HttpClient? httpClient = null)
        : this(GetManagedRootDirectory(paths), httpClient)
    {
    }

    public CefRuntimeInstaller(string managedRootDirectory, HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRootDirectory);
        _managedRoot = Path.GetFullPath(managedRootDirectory);
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    public string ManagedRootDirectory => _managedRoot;

    public static string GetManagedRootDirectory(XdgPlatformPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Path.Combine(paths.DataDirectory, "cef");
    }

    public static string GetCurrentLinuxCefArchitecture(Architecture? arch = null) =>
        (arch ?? RuntimeInformation.OSArchitecture) switch
        {
            Architecture.X64 => "linux64",
            Architecture.Arm64 => "linuxarm64",
            var unsupported => throw new PlatformNotSupportedException($"CEF Linux runtime is not supported on architecture '{unsupported}'.")
        };

    public static Uri BuildOfficialMinimalDownloadUri(string version, string? cefArch = null)
    {
        ValidateVersionToken(version);
        var arch = string.IsNullOrWhiteSpace(cefArch) ? GetCurrentLinuxCefArchitecture() : cefArch.Trim();
        var encodedVersion = Uri.EscapeDataString(version);
        return new Uri($"{SpotifyCdnBaseUrl}cef_binary_{encodedVersion}_{arch}_minimal.tar.bz2");
    }

    /// <summary>
    /// Detects an installed CEF runtime in priority order:
    /// 1) <c>LAUNCHLESS_CEF_DIR</c> environment override,
    /// 2) Bundled AppImage (<c>$APPDIR/usr/lib/cef</c> or <c>&lt;packageDir&gt;/cef</c>),
    /// 3) Bundled Flatpak (<c>/app/lib/cef</c>, with <c>zypak</c> detection),
    /// 4) XDG user-managed runtime (<c>$XDG_DATA_HOME/launchless/cef/&lt;version&gt;</c>),
    /// 5) System directories (<c>/usr/lib/cef</c>, <c>/opt/cef</c>, etc.).
    /// </summary>
    public static CefRuntimeLocation? Detect(
        XdgPlatformPaths paths,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? directoryExists = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var hasFile = fileExists ?? File.Exists;
        var hasDir = directoryExists ?? Directory.Exists;

        var isFlatpak = !string.IsNullOrWhiteSpace(env("FLATPAK_ID")) || hasFile("/.flatpak-info");
        var useZypak = isFlatpak && (hasFile("/app/bin/zypak-wrapper") || hasFile("/usr/bin/zypak-wrapper"));

        // 1. Explicit environment override
        var overrideDir = env(EnvOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overrideDir) && Path.IsPathFullyQualified(overrideDir))
        {
            if (TryResolveLocation(overrideDir, CefInstallSource.EnvironmentOverride, useZypak, hasFile, hasDir) is { } found)
                return found;
        }

        // 2. Bundled AppImage ($APPDIR/usr/lib/cef, $APPDIR/cef, <package>/cef)
        var appDir = env("APPDIR");
        if (!string.IsNullOrWhiteSpace(appDir) && Path.IsPathFullyQualified(appDir))
        {
            foreach (var candidate in new[] { Path.Combine(appDir, "usr", "lib", "cef"), Path.Combine(appDir, "cef") })
            {
                if (TryResolveLocation(candidate, CefInstallSource.BundledAppImage, useZypak: false, hasFile, hasDir) is { } found)
                    return found;
            }
        }
        if (!string.IsNullOrWhiteSpace(paths.PackageDirectory))
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(paths.PackageDirectory, "cef"),
                         Path.Combine(paths.PackageDirectory, "lib", "cef")
                     })
            {
                if (TryResolveLocation(candidate, CefInstallSource.BundledAppImage, useZypak: false, hasFile, hasDir) is { } found)
                    return found;
            }
        }

        // 3. Bundled Flatpak (/app/lib/cef)
        if (isFlatpak && TryResolveLocation("/app/lib/cef", CefInstallSource.BundledFlatpak, useZypak, hasFile, hasDir) is { } flatpak)
            return flatpak;

        // 4. XDG User-managed runtime ($XDG_DATA_HOME/launchless/cef/<version>)
        var managedRoot = GetManagedRootDirectory(paths);
        if (DetectManaged(managedRoot, hasFile, hasDir) is { } managed)
            return managed;

        // 5. System directories
        foreach (var candidate in SystemCandidateDirs)
        {
            if (TryResolveLocation(candidate, CefInstallSource.SystemInstalled, useZypak, hasFile, hasDir) is { } sys)
                return sys;
        }

        return null;
    }

    public CefRuntimeLocation? DetectManaged() => DetectManaged(_managedRoot, File.Exists, Directory.Exists);

    internal static CefRuntimeLocation? DetectManaged(
        string managedRoot,
        Func<string, bool> hasFile,
        Func<string, bool> hasDir)
    {
        if (!hasDir(managedRoot)) return null;

        // Prefer the active version pointed to by current.txt
        var pointerPath = Path.Combine(managedRoot, CurrentPointerFileName);
        if (hasFile(pointerPath))
        {
            try
            {
                var version = File.ReadAllText(pointerPath).Trim();
                if (IsValidVersionToken(version))
                {
                    var versionDir = Path.Combine(managedRoot, version);
                    if (TryResolveLocation(versionDir, CefInstallSource.UserManaged, useZypak: false, hasFile, hasDir, version) is { } active)
                        return active;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // Fall back to scanning installed version folders (newest first by name)
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(managedRoot)
                         .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                if (TryResolveLocation(dir, CefInstallSource.UserManaged, useZypak: false, hasFile, hasDir, name) is { } found)
                    return found;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return null;
    }

    internal static CefRuntimeLocation? TryResolveLocation(
        string rootDir,
        CefInstallSource source,
        bool useZypak,
        Func<string, bool> hasFile,
        Func<string, bool> hasDir,
        string? knownVersion = null)
    {
        if (string.IsNullOrWhiteSpace(rootDir)) return null;
        var fullRoot = Path.GetFullPath(rootDir);
        var libCef = Path.Combine(fullRoot, "libcef.so");
        if (!hasFile(libCef))
        {
            // Also support standard CEF Release/ layout
            var releaseLib = Path.Combine(fullRoot, "Release", "libcef.so");
            if (hasFile(releaseLib))
                libCef = releaseLib;
            else
                return null;
        }

        var libDir = Path.GetDirectoryName(libCef) ?? fullRoot;
        var resourcesDir = hasDir(Path.Combine(fullRoot, "Resources"))
            ? Path.Combine(fullRoot, "Resources")
            : hasDir(Path.Combine(fullRoot, "resources"))
                ? Path.Combine(fullRoot, "resources")
                : libDir;

        var localesDir = hasDir(Path.Combine(resourcesDir, "locales"))
            ? Path.Combine(resourcesDir, "locales")
            : Path.Combine(libDir, "locales");

        string? version = knownVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            var manifestPath = Path.Combine(fullRoot, ManifestFileName);
            if (hasFile(manifestPath))
            {
                try
                {
                    var manifest = JsonSerializer.Deserialize<CefInstalledManifest>(File.ReadAllText(manifestPath));
                    if (!string.IsNullOrWhiteSpace(manifest?.Version))
                        version = manifest.Version;
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            }
        }

        string? subprocessExe = null;
        var helperCandidate = Path.Combine(fullRoot, "launchless-cef-helper");
        if (hasFile(helperCandidate)) subprocessExe = helperCandidate;

        return new CefRuntimeLocation(
            RootDirectory: libDir,
            LibCefPath: libCef,
            ResourcesDirectory: resourcesDir,
            LocalesDirectory: localesDir,
            SubprocessExecutablePath: subprocessExe,
            Source: source,
            UseZypak: useZypak,
            Version: version);
    }

    /// <summary>
    /// Queries Spotify's official CEF build index for the latest stable minimal Linux release matching the current
    /// CPU architecture (<c>linux64</c> or <c>linuxarm64</c>).
    /// </summary>
    public async Task<CefReleaseDescriptor> ResolveLatestReleaseAsync(
        string? cefArch = null,
        CancellationToken ct = default)
    {
        var arch = string.IsNullOrWhiteSpace(cefArch) ? GetCurrentLinuxCefArchitecture() : cefArch.Trim();
        using var request = new HttpRequestMessage(HttpMethod.Get, SpotifyIndexUrl);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("CefInstaller"));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return ParseSpotifyIndex(doc.RootElement, arch);
    }

    internal static CefReleaseDescriptor ParseSpotifyIndex(JsonElement root, string cefArch)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(cefArch, out var platformObj) || platformObj.ValueKind != JsonValueKind.Object
            || !platformObj.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"CEF build index does not contain releases for '{cefArch}'.");
        }

        foreach (var entry in versions.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var channel = entry.TryGetProperty("channel", out var ch) && ch.ValueKind == JsonValueKind.String ? ch.GetString() : null;
            if (!string.Equals(channel, "stable", StringComparison.OrdinalIgnoreCase)) continue;
            var version = entry.TryGetProperty("cef_version", out var ver) && ver.ValueKind == JsonValueKind.String ? ver.GetString() : null;
            if (string.IsNullOrWhiteSpace(version) || !IsValidVersionToken(version)) continue;
            if (!entry.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) continue;

            foreach (var file in files.EnumerateArray())
            {
                var type = file.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (!string.Equals(type, "minimal", StringComparison.OrdinalIgnoreCase)) continue;
                var name = file.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || !IsSupportedArchiveName(name)) continue;

                var sha256 = file.TryGetProperty("sha256", out var s256) && s256.ValueKind == JsonValueKind.String ? s256.GetString() : null;
                var sha1 = file.TryGetProperty("sha1", out var s1) && s1.ValueKind == JsonValueKind.String ? s1.GetString() : null;
                var checksum = IsValidSha256Hex(sha256)
                    ? sha256!.Trim().ToLowerInvariant()
                    : IsValidSha1Hex(sha1)
                        ? sha1!.Trim().ToLowerInvariant()
                        : null;
                if (checksum is null) continue;

                long? size = file.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var parsedSize) && parsedSize > 0 ? parsedSize : null;
                var downloadUri = new Uri(new Uri(SpotifyCdnBaseUrl), Uri.EscapeDataString(name));
                return new CefReleaseDescriptor(version, cefArch, downloadUri, checksum, size);
            }
        }

        throw new InvalidDataException($"No stable minimal CEF release with a valid checksum was found for '{cefArch}'.");
    }

    /// <summary>
    /// Downloads, verifies (SHA-256), and atomically installs a CEF minimal runtime into
    /// <c>$XDG_DATA_HOME/launchless/cef/&lt;version&gt;</c>.
    /// </summary>
    public async Task<CefRuntimeLocation> InstallAsync(
        CefReleaseDescriptor? descriptor = null,
        IProgress<CefInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        descriptor ??= await ResolveLatestReleaseAsync(ct: ct).ConfigureAwait(false);
        ValidateVersionToken(descriptor.Version);
        var expectedChecksum = descriptor.ExpectedSha256?.Trim().ToLowerInvariant() ?? "";
        var expectSha256 = IsValidSha256Hex(expectedChecksum);
        var expectSha1 = !expectSha256 && IsValidSha1Hex(expectedChecksum);
        if (!expectSha256 && !expectSha1)
            throw new ArgumentException("CEF release descriptor must contain a valid SHA-256 (64-char) or SHA-1 (40-char) hex digest.", nameof(descriptor));
        if (descriptor.DownloadUri is not { IsAbsoluteUri: true } || descriptor.DownloadUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("CEF download URI must be an absolute HTTPS URL.", nameof(descriptor));

        Directory.CreateDirectory(_managedRoot);
        var stagingRoot = Path.Combine(_managedRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        var archiveFile = Path.Combine(stagingRoot, Path.GetFileName(descriptor.DownloadUri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(Path.GetFileName(archiveFile)))
            archiveFile = Path.Combine(stagingRoot, "cef-runtime.tar.gz");
        var extractRoot = Path.Combine(stagingRoot, "extract");
        var layoutRoot = Path.Combine(stagingRoot, "runtime");

        Directory.CreateDirectory(stagingRoot);
        Directory.CreateDirectory(extractRoot);
        Directory.CreateDirectory(layoutRoot);

        try
        {
            // 1. Download with streaming SHA-256 verification
            progress?.Report(new CefInstallProgress("Downloading", 0.0, 0, descriptor.ExpectedSizeBytes,
                $"Downloading Chromium Embedded Framework {descriptor.Version}…"));

            using var request = new HttpRequestMessage(HttpMethod.Get, descriptor.DownloadUri);
            request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("CefInstaller"));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var totalBytes = response.Content.Headers.ContentLength ?? descriptor.ExpectedSizeBytes;
            if (totalBytes is > MaxArchiveBytes)
                throw new InvalidDataException($"CEF archive exceeds the maximum permitted size ({MaxArchiveBytes} bytes).");

            string actualSha256;
            string actualSha1;
            long downloaded = 0;
            using (var sha256Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var sha1Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
            {
                await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(archiveFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    downloaded += read;
                    if (downloaded > MaxArchiveBytes)
                        throw new InvalidDataException("CEF archive download exceeded the maximum permitted size.");
                    sha256Hasher.AppendData(buffer, 0, read);
                    sha1Hasher.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    var fraction = totalBytes is > 0 ? Math.Clamp((double)downloaded / totalBytes.Value, 0.0, 1.0) * 0.70 : 0.35;
                    progress?.Report(new CefInstallProgress("Downloading", fraction, downloaded, totalBytes,
                        $"Downloading CEF runtime ({downloaded / (1024 * 1024)} MiB)…"));
                }
                await fileStream.FlushAsync(ct).ConfigureAwait(false);
                actualSha256 = Convert.ToHexString(sha256Hasher.GetHashAndReset()).ToLowerInvariant();
                actualSha1 = Convert.ToHexString(sha1Hasher.GetHashAndReset()).ToLowerInvariant();
            }

            // 2. Verify checksum (SHA-256 or SHA-1 from Spotify CDN index)
            var hashLabel = expectSha256 ? "SHA-256" : "SHA-1";
            var actualChecksum = expectSha256 ? actualSha256 : actualSha1;
            progress?.Report(new CefInstallProgress("Verifying", 0.72, downloaded, totalBytes, $"Verifying {hashLabel} checksum…"));
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actualChecksum),
                    System.Text.Encoding.ASCII.GetBytes(expectedChecksum)))
            {
                throw new InvalidDataException(
                    $"CEF archive {hashLabel} mismatch. Expected {expectedChecksum}, got {actualChecksum}.");
            }

            // 3. Extract safely
            progress?.Report(new CefInstallProgress("Extracting", 0.78, downloaded, totalBytes, "Extracting CEF runtime files…"));
            await ExtractArchiveSafelyAsync(archiveFile, extractRoot, ct).ConfigureAwait(false);

            // 4. Assemble flat runtime directory (libcef.so + Resources + locales)
            progress?.Report(new CefInstallProgress("Finalizing", 0.92, downloaded, totalBytes, "Preparing CEF runtime layout…"));
            AssembleRuntimeLayout(extractRoot, layoutRoot);

            var manifest = new CefInstalledManifest(
                SchemaVersion: 1,
                Version: descriptor.Version,
                Architecture: descriptor.Architecture,
                ArchiveSha256: actualSha256,
                InstalledAtUtc: DateTimeOffset.UtcNow);
            await File.WriteAllTextAsync(
                Path.Combine(layoutRoot, ManifestFileName),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                ct).ConfigureAwait(false);

            // 5. Atomic swap into final version folder & update current.txt pointer
            var finalDir = Path.Combine(_managedRoot, descriptor.Version);
            if (Directory.Exists(finalDir))
            {
                var backupDir = Path.Combine(_managedRoot, ".old-" + Guid.NewGuid().ToString("N"));
                Directory.Move(finalDir, backupDir);
                try
                {
                    Directory.Move(layoutRoot, finalDir);
                }
                catch
                {
                    if (!Directory.Exists(finalDir) && Directory.Exists(backupDir))
                        Directory.Move(backupDir, finalDir);
                    throw;
                }
                try { Directory.Delete(backupDir, recursive: true); } catch { }
            }
            else
            {
                Directory.Move(layoutRoot, finalDir);
            }

            var tempPointer = Path.Combine(_managedRoot, CurrentPointerFileName + "." + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(tempPointer, descriptor.Version + "\n", ct).ConfigureAwait(false);
            File.Move(tempPointer, Path.Combine(_managedRoot, CurrentPointerFileName), overwrite: true);

            progress?.Report(new CefInstallProgress("Completed", 1.0, downloaded, totalBytes,
                $"CEF {descriptor.Version} installed."));

            return TryResolveLocation(finalDir, CefInstallSource.UserManaged, useZypak: false, File.Exists, Directory.Exists, descriptor.Version)
                ?? throw new InvalidDataException("Extracted CEF archive did not contain a valid libcef.so runtime.");
        }
        finally
        {
            try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true); }
            catch { }
        }
    }

    /// <summary>Removes a managed CEF version directory, rejecting path traversal.</summary>
    public bool RemoveManagedRuntime(string version)
    {
        ValidateVersionToken(version);
        var candidate = Path.GetFullPath(Path.Combine(_managedRoot, version));
        var normalizedRoot = Path.GetFullPath(_managedRoot);
        if (!candidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Invalid CEF version path.", nameof(version));
        if (!Directory.Exists(candidate)) return false;
        Directory.Delete(candidate, recursive: true);

        var pointer = Path.Combine(_managedRoot, CurrentPointerFileName);
        if (File.Exists(pointer))
        {
            try
            {
                if (string.Equals(File.ReadAllText(pointer).Trim(), version, StringComparison.Ordinal))
                    File.Delete(pointer);
            }
            catch { }
        }
        return true;
    }

    #region Subprocess Handoff (--cef-subprocess)

    /// <summary>
    /// Returns true if the process command line indicates a CEF subprocess invocation (either explicit
    /// <c>--cef-subprocess</c> or Chromium's <c>--type=...</c> flags).
    /// </summary>
    public static bool IsSubprocessInvocation(string[]? args)
    {
        if (args is null || args.Length == 0) return false;
        foreach (var arg in args)
        {
            if (string.IsNullOrEmpty(arg)) continue;
            if (string.Equals(arg, SubprocessFlag, StringComparison.Ordinal))
                return true;
            // Match any Chromium subprocess type (--type=renderer, --type=gpu-process, --type=gpu-broker,
            // --type=utility, --type=audio, --type=zygote, --type=crashpad-handler, etc.).
            if (arg.StartsWith("--type=", StringComparison.Ordinal) && arg.Length > "--type=".Length)
                return true;
            foreach (var prefix in ChromiumSubprocessPrefixes)
            {
                if (arg.Equals(prefix, StringComparison.Ordinal)
                    || arg.StartsWith(prefix + "=", StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Builds the subprocess <see cref="ProcessStartInfo"/> matching the <c>LaunchLess.PluginHost</c> pattern,
    /// wrapping with <c>zypak-wrapper</c> inside Flatpak when available.
    /// </summary>
    public static ProcessStartInfo BuildSubprocessStartInfo(
        CefRuntimeLocation runtime,
        string hostExecutablePath,
        IEnumerable<string>? extraArgs = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostExecutablePath);

        var targetExe = runtime.SubprocessExecutablePath ?? hostExecutablePath;
        ProcessStartInfo psi;
        if (runtime.UseZypak)
        {
            var zypak = File.Exists("/app/bin/zypak-wrapper") ? "/app/bin/zypak-wrapper" : "zypak-wrapper";
            psi = new ProcessStartInfo(zypak) { UseShellExecute = false };
            psi.ArgumentList.Add(targetExe);
        }
        else
        {
            psi = new ProcessStartInfo(targetExe) { UseShellExecute = false };
        }

        psi.ArgumentList.Add(SubprocessFlag);
        if (extraArgs is not null)
        {
            foreach (var arg in extraArgs)
                psi.ArgumentList.Add(arg);
        }

        var existingLd = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
        psi.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(existingLd)
            ? runtime.RootDirectory
            : $"{runtime.RootDirectory}:{existingLd}";

        return psi;
    }

    /// <summary>
    /// Intended to be called at the very start of <c>Program.Main(string[] args)</c> before Avalonia or any
    /// services start. If <paramref name="args"/> belongs to a CEF renderer/GPU/utility subprocess, hands control
    /// to <c>cef_execute_process</c> and returns <c>true</c> with the subprocess exit code.
    /// </summary>
    public static unsafe bool TryRunSubprocess(string[] args, out int exitCode, XdgPlatformPaths? paths = null)
    {
        exitCode = 0;
        if (!IsSubprocessInvocation(args))
            return false;

        if (!OperatingSystem.IsLinux())
        {
            exitCode = 2;
            return true;
        }

        var resolvedPaths = paths ?? XdgPlatformPaths.Resolve();
        var runtime = Detect(resolvedPaths);
        if (runtime is null || !CefNativeLibrary.TryLoad(runtime.LibCefPath, out var lib, out _))
        {
            exitCode = 127;
            return true;
        }

        var forwarded = args.Where(a => !string.Equals(a, SubprocessFlag, StringComparison.Ordinal)).ToArray();
        var exe = Environment.ProcessPath ?? "launchless";
        using var mainArgs = CefNativeHelpers.AllocMainArgs(exe, forwarded);
        var argsCopy = mainArgs.Args;
        var code = lib!.ExecuteProcess(&argsCopy, null, nint.Zero);
        exitCode = code >= 0 ? code : 0;
        return true;
    }

    #endregion

    #region Archive Extraction Helpers

    private static async Task ExtractArchiveSafelyAsync(string archiveFile, string destinationDir, CancellationToken ct)
    {
        var lower = archiveFile.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            await using var fs = File.OpenRead(archiveFile);
            await using var gz = new GZipStream(fs, CompressionMode.Decompress);
            await ExtractTarStreamSafelyAsync(gz, destinationDir, ct).ConfigureAwait(false);
            return;
        }
        if (lower.EndsWith(".tar", StringComparison.Ordinal))
        {
            await using var fs = File.OpenRead(archiveFile);
            await ExtractTarStreamSafelyAsync(fs, destinationDir, ct).ConfigureAwait(false);
            return;
        }
        var isBz2 = lower.EndsWith(".tar.bz2", StringComparison.Ordinal) || lower.EndsWith(".tbz2", StringComparison.Ordinal);
        var isXz = lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal);
        if (isBz2 || isXz)
        {
            // Use system tar with bzip2/xz decompression into an isolated temp directory, then validate every entry.
            var start = new ProcessStartInfo("tar")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            start.ArgumentList.Add(isXz ? "-xJf" : "-xjf");
            start.ArgumentList.Add(archiveFile);
            start.ArgumentList.Add("-C");
            start.ArgumentList.Add(destinationDir);
            start.ArgumentList.Add("--no-same-owner");
            start.ArgumentList.Add("--no-same-permissions");
            using var proc = Process.Start(start) ?? throw new InvalidOperationException("Could not start 'tar' to extract CEF archive.");
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (proc.ExitCode != 0)
                throw new InvalidDataException($"Failed to extract CEF archive (tar exit {proc.ExitCode}): {stderr.Trim()}");
            ValidateExtractedTree(destinationDir);
            return;
        }

        throw new InvalidDataException($"Unsupported CEF archive format '{Path.GetFileName(archiveFile)}'.");
    }

    private static async Task ExtractTarStreamSafelyAsync(Stream tarStream, string destinationDir, CancellationToken ct)
    {
        var normalizedDest = Path.GetFullPath(destinationDir);
        using var reader = new TarReader(tarStream, leaveOpen: true);
        TarEntry? entry;
        while ((entry = await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(entry.Name)) continue;
            var cleanRelative = entry.Name.Replace('\\', '/').TrimStart('/');
            if (cleanRelative.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException($"CEF archive contains unsafe path traversal entry '{entry.Name}'.");

            var targetPath = Path.GetFullPath(Path.Combine(normalizedDest, cleanRelative));
            if (!targetPath.Equals(normalizedDest, StringComparison.Ordinal)
                && !targetPath.StartsWith(normalizedDest + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"CEF archive entry '{entry.Name}' escapes extraction root.");
            }

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(targetPath);
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    if (entry.DataStream is not null)
                    {
                        await using var outFile = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                        await entry.DataStream.CopyToAsync(outFile, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await File.WriteAllBytesAsync(targetPath, [], ct).ConfigureAwait(false);
                    }
                    if (OperatingSystem.IsLinux() && (entry.Mode & UnixFileMode.UserExecute) != 0)
                    {
                        File.SetUnixFileMode(targetPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                    break;
                case TarEntryType.SymbolicLink:
                case TarEntryType.HardLink:
                    // Skip symbolic/hard links from untrusted tar entries to avoid symlink escape attacks.
                    break;
            }
        }
    }

    private static void ValidateExtractedTree(string destinationDir)
    {
        var root = Path.GetFullPath(destinationDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(entry);
            if (info.LinkTarget is not null)
            {
                File.Delete(entry);
                continue;
            }
            var full = Path.GetFullPath(entry);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException($"Extracted CEF file escapes target directory: '{entry}'.");
        }
    }

    private static void AssembleRuntimeLayout(string extractRoot, string layoutRoot)
    {
        // Locate libcef.so inside extracted tree (official archives place it under <root>/Release/libcef.so)
        var libCefFile = Directory.EnumerateFiles(extractRoot, "libcef.so", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("CEF archive does not contain libcef.so.");

        var releaseDir = Path.GetDirectoryName(libCefFile)!;
        var packageParent = Directory.GetParent(releaseDir)?.FullName ?? extractRoot;
        var resourcesSource = Directory.Exists(Path.Combine(packageParent, "Resources"))
            ? Path.Combine(packageParent, "Resources")
            : Directory.Exists(Path.Combine(releaseDir, "Resources"))
                ? Path.Combine(releaseDir, "Resources")
                : null;

        CopyDirectoryContents(releaseDir, layoutRoot);
        if (resourcesSource is not null)
            CopyDirectoryContents(resourcesSource, layoutRoot);

        Directory.CreateDirectory(Path.Combine(layoutRoot, "locales"));
    }

    private static void CopyDirectoryContents(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }
        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var destSub = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectoryContents(subDir, destSub);
        }
    }

    internal static bool IsValidVersionToken(string? version) =>
        !string.IsNullOrWhiteSpace(version)
        && version.Length <= 128
        && !version.Contains("..", StringComparison.Ordinal)
        && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-' or '_');

    private static void ValidateVersionToken(string version)
    {
        if (!IsValidVersionToken(version))
            throw new ArgumentException($"Invalid CEF version identifier '{version}'.", nameof(version));
    }

    internal static bool IsValidSha256Hex(string? sha256) =>
        !string.IsNullOrWhiteSpace(sha256)
        && sha256.Trim().Length == 64
        && sha256.Trim().All(Uri.IsHexDigit);

    internal static bool IsValidSha1Hex(string? sha1) =>
        !string.IsNullOrWhiteSpace(sha1)
        && sha1.Trim().Length == 40
        && sha1.Trim().All(Uri.IsHexDigit);

    private static bool IsSupportedArchiveName(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        return lower.EndsWith(".tar.xz", StringComparison.Ordinal)
            || lower.EndsWith(".txz", StringComparison.Ordinal)
            || lower.EndsWith(".tar.bz2", StringComparison.Ordinal)
            || lower.EndsWith(".tbz2", StringComparison.Ordinal)
            || lower.EndsWith(".tar.gz", StringComparison.Ordinal)
            || lower.EndsWith(".tgz", StringComparison.Ordinal)
            || lower.EndsWith(".tar", StringComparison.Ordinal);
    }

    #endregion

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
