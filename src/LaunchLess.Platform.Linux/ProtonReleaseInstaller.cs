using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class ProtonReleaseInstaller(string dataRoot, HttpClient? http = null)
{
    private const string ReleasePath = "/GloriousEggroll/proton-ge-custom/releases/download/";
    private const string LatestReleaseApi = "https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases/latest";
    private const string AllReleasesApi = "https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases?per_page=";
    private const long MaximumArchiveBytes = 1_500_000_000;
    private static readonly HttpClient DefaultHttp = CreateClient();
    private HttpClient Client => http ?? DefaultHttp;

    public string ManagedProtonDirectory => Path.Combine(dataRoot, "Runtimes", "Proton");

    public async Task<IReadOnlyList<string>> ListAvailableReleasesAsync(int limit = 15, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 30);
        var releases = await Client.GetFromJsonAsync<Release[]>(AllReleasesApi + clamped, ct).ConfigureAwait(false) ?? [];
        return releases.Select(r => r.Tag).Where(IsReleaseName).Distinct(StringComparer.Ordinal).ToArray();
    }

    public bool DeleteManagedInstallation(string runtimeId)
    {
        if (string.IsNullOrWhiteSpace(runtimeId) || runtimeId.Contains('/') || runtimeId.Contains('\\')
            || runtimeId.Contains("..", StringComparison.Ordinal) || runtimeId.Any(char.IsControl))
            throw new ArgumentException("Invalid Proton runtime identifier.", nameof(runtimeId));
        var catalog = Path.GetFullPath(ManagedProtonDirectory);
        var target = Path.GetFullPath(Path.Combine(catalog, runtimeId));
        if (LaunchLess.Core.Platform.FileSystemPaths.IsOutsideRoot(Path.GetRelativePath(catalog, target)))
            throw new ArgumentException("Target directory escapes managed Proton root.", nameof(runtimeId));
        if (!Directory.Exists(target)) return false;
        Directory.Delete(target, recursive: true);
        return true;
    }

    public async Task<ProtonInstallation> InstallReleaseAsync(string tagName, IProgress<string>? progress, CancellationToken ct)
    {
        if (!IsReleaseName(tagName)) throw new ArgumentException("The GE-Proton release tag is invalid.", nameof(tagName));
        var url = $"https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases/tags/{Uri.EscapeDataString(tagName)}";
        return await InstallFromEndpointAsync(url, progress, ct).ConfigureAwait(false);
    }

    public Task<ProtonInstallation> InstallLatestAsync(IProgress<string>? progress, CancellationToken ct) =>
        InstallFromEndpointAsync(LatestReleaseApi, progress, ct);

    private async Task<ProtonInstallation> InstallFromEndpointAsync(string releaseEndpoint, IProgress<string>? progress, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        ct = deadline.Token;
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x86_64",
            Architecture.Arm64 => "aarch64",
            _ => throw new PlatformNotSupportedException("GE-Proton is unavailable on this processor.")
        };
        progress?.Report("Checking GE-Proton release metadata…");
        var release = await Client.GetFromJsonAsync<Release>(releaseEndpoint, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The GE-Proton release metadata is unavailable.");
        if (!IsReleaseName(release.Tag)) throw new InvalidDataException("The GE-Proton release name is invalid.");
        var archive = release.Assets.FirstOrDefault(asset => asset.Name == $"{release.Tag}-{architecture}.tar.gz")
            ?? (architecture == "x86_64" ? release.Assets.FirstOrDefault(asset => asset.Name == $"{release.Tag}.tar.gz") : null)
            ?? throw new InvalidDataException("The GE-Proton release has no archive for this processor.");
        var name = archive.Name[..^7];
        var checksum = release.Assets.FirstOrDefault(asset => asset.Name == $"{name}.sha512sum")
            ?? throw new InvalidDataException("The GE-Proton release checksum is missing.");
        var archiveUri = ValidateAsset(archive, release.Tag);
        var checksumUri = ValidateAsset(checksum, release.Tag);
        var catalog = Directory.CreateDirectory(Path.Combine(dataRoot, "Runtimes", "Proton"));
        var destination = Path.Combine(catalog.FullName, name);
        if (IsValidInstallation(destination)) return new(name, destination);

        var staging = Directory.CreateDirectory(Path.Combine(catalog.FullName, $".install-{Guid.NewGuid():N}"));
        try
        {
            var manifest = await ReadChecksumAsync(checksumUri, archive.Name, ct).ConfigureAwait(false);
            var archivePath = Path.Combine(staging.FullName, archive.Name);
            await DownloadAsync(archiveUri, archivePath, manifest, progress, ct).ConfigureAwait(false);
            progress?.Report("Extracting the verified GE-Proton archive…");
            var extracted = Directory.CreateDirectory(Path.Combine(staging.FullName, "extracted"));
            await using (var file = File.OpenRead(archivePath))
            await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
                await TarFile.ExtractToDirectoryAsync(gzip, extracted.FullName, overwriteFiles: false, ct).ConfigureAwait(false);
            var installation = extracted.EnumerateDirectories().SingleOrDefault(folder => IsValidInstallation(folder.FullName));
            if (installation is null) throw new InvalidDataException("The verified archive does not contain a Proton executable.");
            ct.ThrowIfCancellationRequested();
            try { Directory.Move(installation.FullName, destination); }
            catch (IOException) when (IsValidInstallation(destination)) { }
            return new(name, destination);
        }
        finally { staging.Delete(recursive: true); }
    }

    private async Task<byte[]> ReadChecksumAsync(Uri uri, string archiveName, CancellationToken ct)
    {
        using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[4097];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
        if (count >= buffer.Length) throw new InvalidDataException("The GE-Proton checksum file is too large.");
        var line = System.Text.Encoding.UTF8.GetString(buffer, 0, count).Trim();
        var separator = line.IndexOfAny([' ', '\t']);
        if (separator != 128 || !line[..separator].All(Uri.IsHexDigit)
            || line[separator..].Trim().TrimStart('*') != archiveName)
            throw new InvalidDataException("The checksum does not identify this GE-Proton archive.");
        return Convert.FromHexString(line[..separator]);
    }

    private async Task DownloadAsync(Uri uri, string destination, byte[] expectedHash, IProgress<string>? progress, CancellationToken ct)
    {
        using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumArchiveBytes) throw new InvalidDataException("The GE-Proton archive is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[131072];
        long length = 0;
        long nextProgress = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            length += read;
            if (length > MaximumArchiveBytes) throw new InvalidDataException("The GE-Proton archive is too large.");
            hash.AppendData(buffer.AsSpan(0, read));
            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            if (length >= nextProgress)
            {
                progress?.Report($"Downloading GE-Proton · {length / (1024 * 1024)} MiB");
                nextProgress = length + 8 * 1024 * 1024;
            }
        }
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedHash))
            throw new InvalidDataException("The GE-Proton archive failed SHA-512 verification.");
    }

    private static bool IsValidInstallation(string directory)
    {
        var proton = Path.Combine(directory, "proton");
        return File.Exists(proton) && LaunchLess.Core.Platform.FileSystemPaths.HasExecuteBits(proton);
    }

    private static bool IsReleaseName(string name) => name.StartsWith("GE-Proton", StringComparison.Ordinal)
        && name.Length <= 80 && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static Uri ValidateAsset(Asset asset, string tag)
    {
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || !string.Equals(url.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || url.AbsolutePath != $"{ReleasePath}{tag}/{asset.Name}" || !string.IsNullOrEmpty(url.UserInfo) || !url.IsDefaultPort)
            throw new InvalidDataException("The GE-Proton release contains an unexpected asset address.");
        return url;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("Proton"));
        return client;
    }

    private sealed record Release([property: JsonPropertyName("tag_name")] string Tag,
        [property: JsonPropertyName("assets")] Asset[] Assets);
    private sealed record Asset([property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string Url);
}
