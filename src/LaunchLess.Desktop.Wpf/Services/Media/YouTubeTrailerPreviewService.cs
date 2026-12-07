using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.SaveGames;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Media;

internal sealed class YouTubeTrailerPreviewService(string cacheRoot, YouTubeTrailerTools tools, MediaWorkQueue jobs)
{
    private const long MaximumClipBytes = 96L * 1024 * 1024;
    private const long MaximumCacheBytes = 512L * 1024 * 1024;
    private static readonly Regex Words = new(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant);
    private static readonly string[] Minecraft = ["minecraft"];
    private static readonly string[] MinecraftPcEdition = ["minecraft", "java", "bedrock", "edition"];
    private static readonly HashSet<string> TrailerWords = new(StringComparer.Ordinal)
    {
        "official", "trailer", "launch", "release", "reveal", "announcement", "cinematic", "gameplay",
        "teaser", "story", "debut", "world", "premiere", "overview", "pc", "windows", "xbox",
        "playstation", "ps4", "ps5", "series", "x", "s", "nintendo", "switch", "steam", "hd", "4k", "1080p"
    };
    private readonly ConcurrentDictionary<string, DateTimeOffset> _retryAfter = new(StringComparer.Ordinal);

    internal static string CacheRootFor(string databasePath)
    {
        var profile = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        return Path.Combine(AppDataPaths.MachineRuntimeFor(profile), "TrailerCache", "YouTube");
    }

    public VideoPlaybackItem? FindCached(Game game)
    {
        var path = GetCachePath(game);
        var asset = new MediaAsset("youtube-trailer-" + Path.GetFileNameWithoutExtension(path), GameMediaKind.Trailer,
            MediaStorageKind.ExternalReference, path, null, null, "video/mp4", null, null, null, null,
            DateTimeOffset.UtcNow, MediaAvailability.LocalReady);
        return VideoPlaybackMediaResolver.TryApprove(asset, out var item, out _)
            ? item! with { DisplayName = game.Title + " · YouTube" } : null;
    }

    public async Task<VideoPlaybackItem?> GetAsync(Game game, MediaRequestTrigger trigger, CancellationToken cancellationToken)
    {
        if (FindCached(game) is { } cached) return cached;
        if (string.IsNullOrWhiteSpace(game.Title) || game.Title.Length > 180) return null;
        var destination = GetCachePath(game);
        if (_retryAfter.TryGetValue(destination, out var retryAfter) && retryAfter > DateTimeOffset.UtcNow) return null;

        var ticket = await jobs.EnqueueAsync(game.Title + " · YouTube", GameMediaKind.Trailer,
            MediaNetworkOperation.PersistentDownload, trigger, MediaWorkClass.HeavyMedia,
            async (progress, token) =>
            {
                if (FindCached(game) is { } existing) return existing;
                await tools.EnsureInstalledAsync(token);
                progress.Report(new MediaWorkProgress(0, Stage: "MediaJobStageQueryingCatalog"));
                var (exitCode, output) = await RunAsync([
                    "--flat-playlist", "--skip-download", "--print", "%(.{id,title,channel,duration,live_status,channel_is_verified})j",
                    "--", $"ytsearch12:{GetSearchTitle(game.Title)} official trailer"
                ], TimeSpan.FromSeconds(45), token);
                if (exitCode != 0) throw new IOException("YouTube trailer search failed.");
                var videoIds = SelectVideoIds(game.Title, output);
                if (videoIds.Count == 0)
                {
                    _retryAfter[destination] = DateTimeOffset.UtcNow.AddDays(1);
                    return null;
                }

                progress.Report(new MediaWorkProgress(0, Stage: "MediaJobStageDownloading"));
                SavePathSafety.EnsureNoReparsePoints(cacheRoot);
                Directory.CreateDirectory(cacheRoot);
                foreach (var videoId in videoIds.Take(2))
                {
                    if (!await DownloadClipAsync(videoId, destination, token)) continue;
                    return FindCached(game);
                }
                _retryAfter[destination] = DateTimeOffset.UtcNow.AddMinutes(10);
                return null;
            }, cancellationToken);
        return await ticket.Completion;
    }

    internal static IReadOnlyList<string> SelectVideoIds(string gameTitle, string output)
    {
        var gameWords = GetWords(gameTitle);
        if (gameWords.Length == 0) return [];
        var minecraft = IsMinecraft(gameWords);
        var results = new List<(string Id, int Score)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            var video = document.RootElement;
            if (video.ValueKind != JsonValueKind.Object
                || !YouTubeTrailerService.TryNormalizeVideoId("https://youtu.be/" + ReadString(video, "id"), out var id)
                || !video.TryGetProperty("duration", out var duration) || duration.ValueKind != JsonValueKind.Number
                || !duration.TryGetDouble(out var seconds) || seconds is < 25 or > 330
                || ReadString(video, "live_status") is "is_live" or "is_upcoming") continue;
            var title = GetWords(ReadString(video, "title"));
            var titleScore = IsTrailerForGame(title, gameWords) ? 16
                : minecraft && IsTrailerForGame(title, MinecraftPcEdition) ? 12
                : minecraft && IsTrailerForGame(title, Minecraft) ? 8 : 0;
            if (titleScore == 0) continue;
            var official = title.Contains("official");
            var verified = video.TryGetProperty("channel_is_verified", out var badge) && badge.ValueKind == JsonValueKind.True;
            if (!official && !verified) continue;
            var channelMatchesGame = GetWords(ReadString(video, "channel")).SequenceEqual(minecraft ? Minecraft : gameWords);
            results.Add((id, titleScore + (channelMatchesGame && verified ? 4 : 0) + (verified ? 2 : 0) + (official ? 1 : 0)));
        }
        return results.OrderByDescending(result => result.Score).Select(result => result.Id).Distinct().ToArray();
    }

    private static bool IsTrailerForGame(string[] title, string[] game)
    {
        for (var start = 0; start + game.Length <= title.Length; start++)
        {
            if (!title.AsSpan(start, game.Length).SequenceEqual(game)) continue;
            var qualifiers = title.Take(start).Concat(title.Skip(start + game.Length));
            if (qualifiers.All(TrailerWords.Contains) && qualifiers.Contains("trailer")) return true;
        }
        return false;
    }

    private static string[] GetWords(string value) =>
        Words.Matches(value.Normalize().ToLowerInvariant()).Select(word => word.Value).ToArray();

    private static string GetSearchTitle(string title) => IsMinecraft(GetWords(title)) ? "Minecraft" : title.Trim();

    private static bool IsMinecraft(string[] words) => string.Join(' ', words) is
        "minecraft" or "minecraft for windows" or "minecraft launcher" or "minecraft java edition"
        or "minecraft bedrock edition" or "minecraft java bedrock edition" or "minecraft java and bedrock edition";

    private static string ReadString(JsonElement video, string name) =>
        video.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty : string.Empty;

    private string GetCachePath(Game game)
    {
        var identity = Encoding.UTF8.GetBytes($"{game.Id}:{game.StableId}:{game.Title}");
        return Path.Combine(cacheRoot, Convert.ToHexString(SHA256.HashData(identity)) + ".mp4");
    }

    private async Task<bool> DownloadClipAsync(string videoId, string destination, CancellationToken cancellationToken)
    {
        var staging = Path.Combine(cacheRoot, "." + Guid.NewGuid().ToString("N"));
        var clip = staging + ".mp4";
        try
        {
            var (exitCode, _) = await RunAsync([
                "--no-playlist", "--download-sections", "*0-90",
                "--format", "bv*[vcodec^=avc1][height<=720]+ba[ext=m4a]/b[ext=mp4][vcodec^=avc1][height<=720]",
                "--merge-output-format", "mp4", "--downloader-args", "ffmpeg:-loglevel error",
                "--max-filesize", "96M", "--output", staging + ".%(ext)s",
                "--", YouTubeTrailerService.CreateWatchUri(videoId).AbsoluteUri
            ], TimeSpan.FromMinutes(2), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var file = new FileInfo(clip);
            if (exitCode != 0 || !file.Exists || file.Length is <= 0 or > MaximumClipBytes) return false;
            var gate = MediaFileStore.GetGateForRoot(cacheRoot);
            await gate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(clip, destination, overwrite: true);
                TrimCache(destination);
            }
            finally { gate.Release(); }
            return true;
        }
        finally
        {
            foreach (var path in Directory.EnumerateFiles(cacheRoot, Path.GetFileName(staging) + ".*"))
                TryDelete(path);
        }
    }

    private async Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> arguments, TimeSpan duration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(duration);
        var start = new ProcessStartInfo(tools.YtDlpPath)
        {
            WorkingDirectory = tools.DirectoryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in new[]
        {
            "--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-js-runtimes",
            "--js-runtimes", "deno:" + tools.DenoPath, "--ffmpeg-location", tools.DirectoryPath,
            "--no-cache-dir", "--no-warnings", "--no-progress", "--socket-timeout", "12", "--retries", "1"
        }) start.ArgumentList.Add(argument);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException("The YouTube trailer tool could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            await Task.WhenAll(stdout, drain);
            return (process.ExitCode, await stdout);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The YouTube trailer operation timed out.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private void TrimCache(string current)
    {
        long retained = new FileInfo(current).Length;
        foreach (var file in new DirectoryInfo(cacheRoot).EnumerateFiles("*.mp4")
            .Where(file => IsCompletedClip(file.FullName) && !file.FullName.Equals(current, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(file => file.LastWriteTimeUtc))
        {
            retained += file.Length;
            if (retained > MaximumCacheBytes) TryDelete(file.FullName);
        }
    }

    internal static bool IsCompletedClip(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        return stem.Length == 64 && stem.All(char.IsAsciiHexDigit) && Path.GetExtension(path) == ".mp4";
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
