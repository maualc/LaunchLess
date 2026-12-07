using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxAppImageUpdater : IDisposable
{
    private const long MaximumImageBytes = 512L * 1024 * 1024;
    private const int HeaderSize = 20;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public LinuxAppImageUpdater(HttpClient? http = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public static string? RunningImagePath => Environment.GetEnvironmentVariable("APPIMAGE") is { } path
        && Path.IsPathFullyQualified(path) && File.Exists(path) ? Path.GetFullPath(path) : null;

    public static AppUpdateChannel GetChannel(string packageDirectory) => File.Exists("/.flatpak-info")
        ? AppUpdateChannel.Flatpak : RunningImagePath is not null ? AppUpdateChannel.AppImage
        : File.Exists(Path.Combine(packageDirectory, "portable.marker")) ? AppUpdateChannel.LinuxPortable : AppUpdateChannel.LinuxSystemPackage;

    public async Task ApplyAsync(string imagePath, AppReleaseInfo release, IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(imagePath)) throw new ArgumentException("The AppImage path must be absolute.", nameof(imagePath));
        if (AppUpdateService.CompareVersions(release.Version, AppUpdateService.CurrentVersion) <= 0)
            throw new InvalidDataException("The update is not newer than this LaunchLess version.");
        var expectedName = $"LaunchLess-{release.Version}-x86_64.AppImage";
        if (release.InstallerFileName != expectedName || release.InstallerDownloadUrl is not { } address
            || release.ExpectedSha256 is not { Length: 64 } expectedHash || !expectedHash.All(Uri.IsHexDigit))
            throw new InvalidDataException("The release does not provide a verified x86-64 AppImage.");

        var original = new FileInfo(Path.GetFullPath(imagePath));
        using (var stream = original.OpenRead())
        {
            if (original.LinkTarget is not null) throw new IOException("The AppImage path points to a symbolic link.");
            var header = new byte[HeaderSize];
            await stream.ReadExactlyAsync(header, ct);
            if (!IsAppImage(header)) throw new InvalidDataException("The current executable is not an x86-64 AppImage.");
        }
        var originalLength = original.Length;
        var originalWriteTime = original.LastWriteTimeUtc;
        var mode = original.UnixFileMode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var temporary = Path.Combine(original.DirectoryName!, $".launchless-update-{Guid.NewGuid():N}.part");

        try
        {
            using var response = await OpenDownloadAsync(address, ct);
            var total = response.Content.Headers.ContentLength ?? release.InstallerSizeBytes;
            if (total is > MaximumImageBytes) throw new InvalidDataException("The AppImage exceeds the download size limit.");

            await using var input = await response.Content.ReadAsStreamAsync(ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            await using (var output = new FileStream(temporary, new FileStreamOptions
            {
                Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None,
                Options = FileOptions.Asynchronous, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                var header = new byte[HeaderSize];
                await input.ReadExactlyAsync(header, ct);
                if (!IsAppImage(header)) throw new InvalidDataException("The update is not an x86-64 AppImage.");
                await WriteAsync(header);
                var buffer = new byte[64 * 1024];
                int count;
                while ((count = await input.ReadAsync(buffer, ct)) > 0) await WriteAsync(buffer.AsMemory(0, count));

                if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(expectedHash)))
                    throw new InvalidDataException("The AppImage failed SHA-256 verification.");
                await output.FlushAsync(ct);
                output.Flush(flushToDisk: true);

                async Task WriteAsync(ReadOnlyMemory<byte> chunk)
                {
                    received += chunk.Length;
                    if (received > MaximumImageBytes) throw new InvalidDataException("The AppImage exceeds the download size limit.");
                    hash.AppendData(chunk.Span);
                    await output.WriteAsync(chunk, ct);
                    progress?.Report(new AppUpdateDownloadProgress(received, total,
                        total is > 0 ? Math.Clamp(received * 100d / total.Value, 0, 100) : 0));
                }
            }

            File.SetUnixFileMode(temporary, mode | UnixFileMode.UserExecute);
            original.Refresh();
            if (!original.Exists || original.LinkTarget is not null || original.Length != originalLength || original.LastWriteTimeUtc != originalWriteTime)
                throw new IOException("The installed AppImage changed while the update was downloading.");
            ct.ThrowIfCancellationRequested();
            var backupPath = original.FullName + ".bak";
            try
            {
                File.Copy(original.FullName, backupPath, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            File.Move(temporary, original.FullName, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static bool TryRelaunch(string imagePath, IReadOnlyList<string>? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return false;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(imagePath) { UseShellExecute = false };
            if (arguments is not null)
                foreach (var arg in arguments) start.ArgumentList.Add(arg);
            return System.Diagnostics.Process.Start(start) is not null;
        }
        catch { return false; }
    }

    private async Task<HttpResponseMessage> OpenDownloadAsync(string address, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!AppUpdateService.IsAllowedDownloadUri(address)) throw new InvalidDataException("The AppImage download left GitHub.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd($"LaunchLess/{AppUpdateService.CurrentVersion}");
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location)
                    throw new HttpRequestException($"The AppImage download returned HTTP {(int)response.StatusCode}.");
                address = new Uri(request.RequestUri!, location).AbsoluteUri;
            }
        }
        throw new HttpRequestException("The AppImage download redirected too many times.");
    }

    private static bool IsAppImage(ReadOnlySpan<byte> header)
    {
        var expectedMachine = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => (ushort)183,
            _ => (ushort)62
        };
        return header[..6].SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1 })
            && header.Slice(8, 3).SequenceEqual(new byte[] { (byte)'A', (byte)'I', 2 })
            && BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) == expectedMachine;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
