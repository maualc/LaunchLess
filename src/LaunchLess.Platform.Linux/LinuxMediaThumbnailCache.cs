using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxMediaThumbnailCache(string cacheRoot, LinuxGameLauncher? launcher = null)
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".webm", ".mkv", ".mov", ".avi" };
    private readonly string _thumbnailDir = Path.Combine(cacheRoot, "thumbnails");
    private readonly LinuxGameLauncher _launcher = launcher ?? new LinuxGameLauncher();

    public string GetCachePath(string mediaPath)
    {
        var info = new FileInfo(mediaPath);
        var key = $"{Path.GetFullPath(mediaPath)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_thumbnailDir, hash + ".png");
    }

    public async Task<string?> GetOrCreateThumbnailAsync(string mediaPath, int maxWidth = 480, int maxHeight = 270, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath)) return null;
        Directory.CreateDirectory(_thumbnailDir);
        var destination = GetCachePath(mediaPath);
        if (File.Exists(destination)) return destination;

        var ext = Path.GetExtension(mediaPath);
        if (VideoExtensions.Contains(ext))
            return await TryGenerateVideoThumbnailAsync(mediaPath, destination, maxWidth, ct).ConfigureAwait(false) ? destination : null;

        return SkiaImageCodecService.Shared.TryCreateThumbnail(mediaPath, destination, maxWidth, maxHeight)
            ? destination
            : null;
    }

    private async Task<bool> TryGenerateVideoThumbnailAsync(string videoPath, string destinationPng, int maxWidth, CancellationToken ct)
    {
        var ffmpeg = _launcher.LocateExecutable("ffmpeg");
        if (ffmpeg is null) return false;
        var temp = destinationPng + "." + Guid.NewGuid().ToString("N") + ".png";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-y");
        start.ArgumentList.Add("-ss");
        start.ArgumentList.Add("00:00:01");
        start.ArgumentList.Add("-i");
        start.ArgumentList.Add(videoPath);
        start.ArgumentList.Add("-frames:v");
        start.ArgumentList.Add("1");
        start.ArgumentList.Add("-vf");
        start.ArgumentList.Add($"scale={Math.Clamp(maxWidth, 120, 1280)}:-1");
        start.ArgumentList.Add(temp);
        try
        {
            using var process = Process.Start(start);
            if (process is null) return false;
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode == 0 && File.Exists(temp) && new FileInfo(temp).Length > 0)
            {
                File.Move(temp, destinationPng, overwrite: true);
                return true;
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException) { }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch { }
        }
        return false;
    }
}
