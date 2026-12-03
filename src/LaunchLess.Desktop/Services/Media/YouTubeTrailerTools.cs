using LaunchLess.Desktop.Services.SaveGames;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace LaunchLess.Desktop.Services.Media;

internal sealed class YouTubeTrailerTools(string directory)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private static readonly Release YtDlp = new(
        "https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp.exe",
        "622ED48023CAC1DAA52A3BF3A6AC38F03514DE214B5F0FA069389FD0F6D17E5C", 23_627_865,
        ["yt-dlp.exe"]);
    private static readonly Release Deno = new(
        "https://github.com/denoland/deno/releases/download/v2.9.8/deno-x86_64-pc-windows-msvc.zip",
        "CBA84B26E0DF5AE7F74FC66B86A95B866872A86292EBD84FA1E959927EDD93BF", 42_917_472,
        ["deno.exe"]);
    private static readonly Release Ffmpeg = new(
        "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip",
        "B9BBBB3ACECE000CBEEC994F856649354E52C773807841E78908374B24D658FD", 119_467_219,
        ["ffmpeg-9.1-essentials_build/bin/ffmpeg.exe", "ffmpeg-9.1-essentials_build/bin/ffprobe.exe"]);

    public string DirectoryPath { get; } = Path.Combine(directory, "yt-dlp-2026.11.23_deno-2.9.8_ffmpeg-9.1");
    public string YtDlpPath => Path.Combine(DirectoryPath, "yt-dlp.exe");
    public string DenoPath => Path.Combine(DirectoryPath, "deno.exe");

    public async Task EnsureInstalledAsync(CancellationToken cancellationToken)
    {
        await InstallGate.WaitAsync(cancellationToken);
        try
        {
            SavePathSafety.EnsureNoReparsePoints(DirectoryPath);
            Directory.CreateDirectory(DirectoryPath);
            await Task.WhenAll(InstallAsync(YtDlp, cancellationToken), InstallAsync(Deno, cancellationToken),
                InstallAsync(Ffmpeg, cancellationToken));
        }
        finally { InstallGate.Release(); }
    }

    private async Task InstallAsync(Release release, CancellationToken cancellationToken)
    {
        var targets = release.Entries.Select(entry => Path.Combine(DirectoryPath, Path.GetFileName(entry))).ToArray();
        foreach (var target in targets) SavePathSafety.EnsureNoReparsePoints(target);
        if (targets.All(File.Exists)) return;

        var staged = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".download");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            await DownloadAsync(release, staged, timeout.Token);
            if (release.Uri.EndsWith(".exe", StringComparison.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staged, targets[0], overwrite: true);
                return;
            }

            using var archive = ZipFile.OpenRead(staged);
            for (var index = 0; index < targets.Length; index++)
            {
                if (File.Exists(targets[index])) continue;
                var entry = archive.GetEntry(release.Entries[index]);
                if (entry is null || entry.Length is <= 0 or > 200L * 1024 * 1024)
                    throw new InvalidDataException("A trailer tool archive has an unexpected layout.");
                var executable = staged + "." + Path.GetFileName(targets[index]);
                try
                {
                    await using (var input = entry.Open())
                    await using (var output = new FileStream(executable, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                        await input.CopyToAsync(output, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(executable, targets[index], overwrite: true);
                }
                finally { File.Delete(executable); }
            }
        }
        finally { File.Delete(staged); }
    }

    private static async Task DownloadAsync(Release release, string destination, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(release.Uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length != release.Size)
            throw new InvalidDataException("The trailer tool download has an unexpected size.");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long bytes = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            bytes += read;
            if (bytes > release.Size) throw new InvalidDataException("The trailer tool download exceeded its expected size.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        if (bytes != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Hash, StringComparison.Ordinal))
            throw new InvalidDataException("The trailer tool download failed its SHA-256 verification.");
    }

    private sealed record Release(string Uri, string Hash, long Size, string[] Entries);
}
