using LaunchLess.Desktop.Services.Media;
using System.IO;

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
        const string searchOutput = """
            {"id":"Dungeons001","title":"Minecraft Dungeons | Official Launch Trailer","channel":"Minecraft","duration":78,"channel_is_verified":true}
            {"id":"Movie000001","title":"A Minecraft Movie | Official Trailer","channel":"Minecraft","duration":150,"channel_is_verified":true}
            {"id":"Update00001","title":"The Copper Age | Official Minecraft Trailer","channel":"Minecraft","duration":79,"channel_is_verified":true}
            {"id":"Trailer0001","title":"Official Minecraft Trailer","channel":"Minecraft","duration":61,"channel_is_verified":true}
            {"id":"Edition0001","title":"Minecraft: Java & Bedrock Edition – Official Trailer","channel":"Minecraft","duration":64,"channel_is_verified":true}
            {"id":"Live0000001","title":"Official Minecraft Trailer","channel":"Minecraft","duration":60,"live_status":"is_live","channel_is_verified":true}
            """;
        Check(YouTubeTrailerPreviewService.SelectVideoIds("Minecraft", searchOutput).SequenceEqual(["Trailer0001", "Edition0001"])
            && YouTubeTrailerPreviewService.SelectVideoIds("Minecraft for Windows", searchOutput).SequenceEqual(["Edition0001", "Trailer0001"])
            && YouTubeTrailerPreviewService.SelectVideoIds("Minecraft Dungeons", searchOutput).SequenceEqual(["Dungeons001"]),
            "Automatic search ranks the selected Minecraft edition and excludes related films, updates and live videos");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var audio = new AudioPlaybackCoordinator(library.Store);
        var trailers = new YouTubeTrailerService(library.Store, audio);
        Check(await trailers.SaveForGameAsync(42, "https://youtu.be/AbCdEfGhIjK?si=share-token")
            && await trailers.GetVideoIdAsync(42) == expectedId,
            "A saved trailer can be reloaded by game without its share parameters");
        var policy = new MediaPolicyService(library.Store);
        Check((await policy.LoadAsync()).Trailers is { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true },
            "Fresh library defaults allow trailer streaming on selection");
        await policy.SetCategoryAsync(MediaContentCategory.Trailers, MediaContentPolicy.Disabled);
        var denied = false;
        try { await trailers.OpenForGameAsync(42); }
        catch (MediaPolicyDeniedException) { denied = true; }
        Check(denied && !trailers.IsExternalPlaybackActive,
            "Opening an external trailer respects the disabled streaming policy");
        var dataRoot = Path.GetDirectoryName(library.Store.DatabasePath)!;
        var toolPath = Path.Combine(dataRoot, "YouTubeTools");
        await using var jobs = new MediaWorkQueue(policy);
        var previews = new YouTubeTrailerPreviewService(Path.Combine(dataRoot, "TrailerCache"), new(toolPath), jobs);
        var game = new LaunchLess.Desktop.Models.Game(42, "Minecraft", "PC", "", "", "", null, "", false, false, 0, null, "");
        var downloadDenied = false;
        try { await previews.GetAsync(game, MediaRequestTrigger.Selection, CancellationToken.None); }
        catch (MediaPolicyDeniedException) { downloadDenied = true; }
        Check(downloadDenied && !Directory.Exists(toolPath), "Disabled trailer downloads prevent automatic tool installation");
        var cacheRoot = YouTubeTrailerPreviewService.CacheRootFor(library.Store.DatabasePath);
        Directory.CreateDirectory(cacheRoot);
        var cachedClip = Path.Combine(cacheRoot, new string('a', 64) + ".mp4");
        var unrelatedFile = Path.Combine(cacheRoot, "other.mp4");
        await File.WriteAllBytesAsync(cachedClip, [1, 2, 3]);
        await File.WriteAllBytesAsync(unrelatedFile, [1]);
        var inventory = new MediaStorageInventoryService(library.Store);
        var cleanup = await inventory.PreviewCleanupAsync(GameMediaKind.Trailer);
        Check(cleanup is { AssetCount: 1, BytesToFree: 3 }, "Trailer cleanup counts completed YouTube clips");
        var cleared = await inventory.ClearCachedContentAsync(GameMediaKind.Trailer);
        Check(cleared is { AssetsCleared: 1, BytesFreed: 3 } && !File.Exists(cachedClip) && File.Exists(unrelatedFile),
            "Trailer cleanup removes the app-owned YouTube clip");
        await policy.SetCategoryAsync(MediaContentCategory.Trailers, new MediaContentPolicy(MediaNetworkMode.Manual, false, false));
        var safeRequest = false;
        using var http = new System.Net.Http.HttpClient(new FakeHandler((request, _) =>
        {
            safeRequest = request.RequestUri?.Host == "www.googleapis.com"
                && !request.RequestUri.Query.Contains("test-key", StringComparison.Ordinal)
                && request.Headers.TryGetValues("X-Goog-Api-Key", out var keys) && keys.Single() == "test-key";
            return Json("""{"items":[{"id":{"videoId":"AbCdEfGhIjK"},"snippet":{"title":"Sample &amp; trailer","channelTitle":"Publisher"}},{"id":{"videoId":"invalid"},"snippet":{"title":"Invalid"}},null]}""");
        }));
        var consentRequired = false;
        try { await new YouTubeTrailerSearch(library.Store, policy, http).SearchAsync("Sample Game", "test-key"); }
        catch (YouTubeConsentRequiredException) { consentRequired = true; }
        Check(consentRequired && !safeRequest, "Search sends no request before the user accepts the privacy notice");
        await library.Store.SetPreferenceAsync(YouTubeTrailerSearch.ConsentPreference, "true");
        var results = await new YouTubeTrailerSearch(library.Store, policy, http).SearchAsync("Sample Game", "test-key");
        Check(safeRequest && results.Count == 1 && results[0].VideoId == expectedId
            && results[0].Title == "Sample & trailer" && results[0].Channel == "Publisher",
            "Official search uses a header for the key and returns validated suggestions for review");
        await library.Store.SetPreferenceAsync(YouTubeTrailerSearch.ConsentPreference, "false");
        safeRequest = false;
        var revoked = false;
        try { await new YouTubeTrailerSearch(library.Store, policy, http).SearchAsync("Sample", "test-key"); }
        catch (YouTubeConsentRequiredException) { revoked = true; }
        Check(revoked && !safeRequest, "Revoking consent prevents further search requests");
        await library.Store.SetPreferenceAsync(YouTubeTrailerSearch.ConsentPreference, "true");
        using var oversizedHttp = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json(new string('x', 600_000))));
        var oversizedRejected = false;
        try { await new YouTubeTrailerSearch(library.Store, policy, oversizedHttp).SearchAsync("Sample", "test-key"); }
        catch (InvalidDataException) { oversizedRejected = true; }
        Check(oversizedRejected, "Search rejects oversized responses before parsing them");
        using var blockingHandler = new YouTubeBlockingHandler();
        using var blockingHttp = new System.Net.Http.HttpClient(blockingHandler);
        var pendingSearch = new YouTubeTrailerSearch(library.Store, policy, blockingHttp).SearchAsync("Sample", "test-key");
        await blockingHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await policy.SetCategoryAsync(MediaContentCategory.Trailers, MediaContentPolicy.Disabled);
        var cancelledByPolicy = false;
        try { await pendingSearch; }
        catch (MediaPolicyDeniedException) { cancelledByPolicy = true; }
        Check(cancelledByPolicy, "Disabling trailer network access cancels an in-flight search");
        var keyStore = new YouTubeApiKeyStore(Path.GetDirectoryName(library.Store.DatabasePath)!);
        await keyStore.SaveAsync("synthetic-test-key");
        var encrypted = await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(library.Store.DatabasePath)!, "Credentials", "youtube-api-key.bin"));
        Check(await keyStore.GetAsync() == "synthetic-test-key"
            && !System.Text.Encoding.UTF8.GetString(encrypted).Contains("synthetic-test-key", StringComparison.Ordinal),
            "The optional search key round-trips through Windows protected storage");
        keyStore.Remove();
        Check(await keyStore.GetAsync() is null, "Removing the optional search key disables retrieval");
        await trailers.ClearForGameAsync(42);
        Check(await trailers.GetVideoIdAsync(42) is null, "Removing a trailer clears its saved association");
    }

    private sealed class YouTubeBlockingHandler : System.Net.Http.HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unexpected completion.");
        }
    }
}
