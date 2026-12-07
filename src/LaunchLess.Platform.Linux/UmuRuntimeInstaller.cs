using System.Formats.Tar;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class UmuRuntimeInstaller(string dataRoot, HttpClient? http = null)
{
    public const string PinnedVersion = "1.4.4";
    public const string PinnedArchiveSha256 = "eb590691841f7fad3fc3ad8fd5db4ccb87849fe7948e62b28ece7a4ee48cc851";
    public static readonly Uri PinnedArchiveUri = new("https://github.com/Open-Wine-Components/umu-launcher/releases/download/1.4.4/umu-launcher-1.4.4-zipapp.tar");
    private const long MaximumArchiveBytes = 100L * 1024 * 1024;
    private static readonly HttpClient DefaultHttp = CreateClient();
    private HttpClient Client => http ?? DefaultHttp;

    public string RuntimeDirectory => Path.Combine(dataRoot, "Runtimes", "umu");
    public string ExecutablePath => Path.Combine(RuntimeDirectory, "umu-run");
    public bool IsInstalled => File.Exists(ExecutablePath) && FileSystemPaths.HasExecuteBits(ExecutablePath);

    public async Task<string> InstallPinnedAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (IsInstalled) return ExecutablePath;
        Directory.CreateDirectory(RuntimeDirectory);
        var staging = Directory.CreateDirectory(Path.Combine(RuntimeDirectory, $".install-{Guid.NewGuid():N}"));
        try
        {
            progress?.Report($"Downloading umu-launcher {PinnedVersion}…");
            var archivePath = Path.Combine(staging.FullName, "umu-launcher.tar");
            using var response = await Client.GetAsync(PinnedArchiveUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumArchiveBytes)
                throw new InvalidDataException("The umu-launcher archive exceeds the size limit.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaximumArchiveBytes) throw new InvalidDataException("The umu-launcher archive exceeds the size limit.");
                    hash.AppendData(buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            var actualHash = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actualHash),
                Convert.FromHexString(PinnedArchiveSha256)))
                throw new InvalidDataException("The umu-launcher archive failed SHA-256 verification.");

            progress?.Report("Extracting verified umu-launcher…");
            var extracted = Directory.CreateDirectory(Path.Combine(staging.FullName, "extracted"));
            await using (var file = File.OpenRead(archivePath))
                await TarFile.ExtractToDirectoryAsync(file, extracted.FullName, overwriteFiles: false, ct).ConfigureAwait(false);

            var umuBinary = Directory.EnumerateFiles(extracted.FullName, "umu-run", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new InvalidDataException("The umu-launcher archive does not contain umu-run.");
            FileSystemPaths.EnsureExecutable(umuBinary);
            File.Move(umuBinary, ExecutablePath, overwrite: true);
            FileSystemPaths.EnsureExecutable(ExecutablePath);
            return ExecutablePath;
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("UmuInstaller"));
        return client;
    }
}
