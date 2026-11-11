using LauncherLess.Desktop.Services.Media;

internal static partial class Program
{
    private static async Task RunYouTubeTrailerChecksAsync()
    {
        const string expectedId = "AbCdEfGhIjK";
        Check(YouTubeTrailerService.TryNormalizeVideoId(
                "https://www.youtube.com/watch?v=AbCdEfGhIjK&si=share-token", out var watchId)
            && watchId == expectedId,
            "YouTube watch links yield only the video ID and discard tracking parameters");
        Check(YouTubeTrailerService.TryNormalizeVideoId("https://youtu.be/AbCdEfGhIjK?si=share-token", out var shortId)
            && shortId == expectedId,
            "Short YouTube links are accepted without retaining share tokens");
        Check(YouTubeTrailerService.TryNormalizeVideoId("https://www.youtube.com/embed/AbCdEfGhIjK", out var embedId)
            && embedId == expectedId
            && YouTubeTrailerService.TryNormalizeVideoId("https://m.youtube.com/shorts/AbCdEfGhIjK", out var shortsId)
            && shortsId == expectedId,
            "Official embed and Shorts URL forms map to the same stable video ID");
        Check(!YouTubeTrailerService.TryNormalizeVideoId("http://www.youtube.com/watch?v=AbCdEfGhIjK", out _)
            && !YouTubeTrailerService.TryNormalizeVideoId("https://youtube.com.evil.example/watch?v=AbCdEfGhIjK", out _)
            && !YouTubeTrailerService.TryNormalizeVideoId("https://example.com/watch?v=AbCdEfGhIjK", out _),
            "Insecure URLs and lookalike domains are rejected");
        Check(!YouTubeTrailerService.TryNormalizeVideoId("https://www.youtube.com/watch?v=short", out _)
            && !YouTubeTrailerService.TryNormalizeVideoId("https://www.youtube.com/playlist?list=PL1234567890", out _)
            && !YouTubeTrailerService.TryNormalizeVideoId("https://youtu.be/AbCdEfGhIjK/other", out _),
            "Malformed IDs and playlist-only URLs are rejected");
        Check(YouTubeTrailerService.CreateWatchUri(expectedId).AbsoluteUri
                == "https://www.youtube.com/watch?v=AbCdEfGhIjK",
            "Browser navigation is rebuilt from the validated ID without source query parameters");
        var invalidIdRejected = false;
        try { YouTubeTrailerService.CreateWatchUri("AbCdEfGhIjK&autoplay=1"); }
        catch (ArgumentException) { invalidIdRejected = true; }
        Check(invalidIdRejected, "Canonical watch URL creation rejects arbitrary command or URL fragments");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var audio = new AudioPlaybackCoordinator(library.Store);
        var trailers = new YouTubeTrailerService(library.Store, audio);
        Check(await trailers.SaveForGameAsync(42, "https://youtu.be/AbCdEfGhIjK?si=share-token")
            && await trailers.GetVideoIdAsync(42) == expectedId,
            "A saved trailer can be reloaded by game without its share parameters");
        var denied = false;
        try { await trailers.OpenForGameAsync(42); }
        catch (MediaPolicyDeniedException) { denied = true; }
        Check(denied && !trailers.IsExternalPlaybackActive,
            "Opening an external trailer respects the disabled streaming policy");
        await trailers.ClearForGameAsync(42);
        Check(await trailers.GetVideoIdAsync(42) is null, "Removing a trailer clears its saved association");
    }
}
