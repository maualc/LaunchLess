using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed partial class LinuxYouTubeStreamResolver(LinuxGameLauncher? launcher = null)
{
    private readonly LinuxGameLauncher _launcher = launcher ?? new LinuxGameLauncher();

    public bool IsYtDlpAvailable => _launcher.LocateExecutable("yt-dlp") is not null;

    public static bool IsAllowedYouTubeUrl(string input, out Uri? normalizedUri)
    {
        normalizedUri = null;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim();
        if (VideoIdRegex().IsMatch(trimmed))
        {
            normalizedUri = new Uri($"https://www.youtube.com/watch?v={trimmed}");
            return true;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        var host = uri.Host.ToLowerInvariant();
        if (host is not ("youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be"))
            return false;
        normalizedUri = uri;
        return true;
    }

    public async Task<Uri?> ResolvePlayableStreamAsync(string youtubeUrlOrId, CancellationToken ct = default)
    {
        if (!IsAllowedYouTubeUrl(youtubeUrlOrId, out var uri) || uri is null) return null;
        var ytdlp = _launcher.LocateExecutable("yt-dlp");
        if (ytdlp is null) return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var start = new ProcessStartInfo(ytdlp) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--no-playlist");
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add("best[height<=720][ext=mp4]/best[height<=720]/best");
        start.ArgumentList.Add("-g");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(uri.AbsoluteUri);

        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0) return null;
            var line = (await stdout.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return Uri.TryCreate(line, UriKind.Absolute, out var resolved) && resolved.Scheme == Uri.UriSchemeHttps ? resolved : null;
        }
        catch { return null; }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex VideoIdRegex();
}
