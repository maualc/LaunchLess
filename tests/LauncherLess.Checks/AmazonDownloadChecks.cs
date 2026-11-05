using System.Diagnostics;
using System.IO;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.AccountLibraries;
using LauncherLess.Desktop.Services.Downloads;
using LauncherLess.Desktop.Services.Epic;

internal static partial class Program
{
    private static async Task RunAmazonDownloadChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var registration = new NileRegistration("amazon-account", "Test account", new JsonObject
        {
            ["tokens"] = new JsonObject
            {
                ["bearer"] = new JsonObject { ["access_token"] = "test-access", ["refresh_token"] = "test-refresh" }
            }
        });
        var protectedProfile = NileProfileArchive.CreateProtectedCandidate(registration);
        await library.Store.ApplyAmazonAccountLibraryAsync(
            new("Amazon", registration.AccountId, registration.DisplayName,
                [new("product-123", "Fixture game", "nile://launch/product-123"),
                 new("cancel-game", "Cancel fixture", "nile://launch/cancel-game"),
                 new("broken-game", "Failure fixture", "nile://launch/broken-game")]), protectedProfile);

        var game = (await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single(item => item.Title == "Fixture game");
        var copy = game.Copies.Single();
        var runner = new FakeNileRunner();
        using var api = new EpicApiClient();
        var sessions = new EpicSessionManager(api, new EpicSessionStore(library.Store));
        await using var queue = new DownloadQueueManager(library.Store, sessions, null, runner);
        await queue.InitializeAsync();

        var estimate = await queue.EstimateDownloadSizeAsync(copy, "en-US");
        Check(estimate.DownloadBytes == 1234 && estimate.InstalledBytes is null
            && runner.Calls.Any(call => call.SequenceEqual(["install", "product-123", "--info", "--json"])),
            "Amazon size estimate uses Nile's manifest without claiming installed size");

        var installRoot = Path.Combine(library.Root, "managed-games");
        Directory.CreateDirectory(installRoot);
        var sentinel = Path.Combine(installRoot, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "leave this file alone");
        var job = await queue.EnqueueAsync(copy, game.Title, installRoot, "en-US");
        await WaitForStateAsync(job, "Completed");
        Check(job.ProgressPercent == 100 && runner.Calls.Any(call => call.SequenceEqual(["install", "product-123", "--path", job.InstallPath])),
            "Amazon queue installs through Nile and records a completed job");

        var installed = (await library.Store.GetGamesAsync("Fixture game", "all", "Todas las colecciones")).Single();
        var installedCopy = installed.Copies.Single();
        Check(installedCopy.InstallBackend == "Nile" && installedCopy.IsInstalled
            && File.Exists(Path.Combine(job.InstallPath, "fixture.bin"))
            && (await library.Store.GetManagedInstallReceiptAsync(installedCopy.Id)) is not null,
            "Amazon install stores its owned files and verifiable receipt");

        var update = await queue.EnqueueAsync(installedCopy, game.Title, installRoot, "en-US", "Update");
        await WaitForStateAsync(update, "Completed");
        Check(runner.Calls.Any(call => call.SequenceEqual(["update", "product-123", "--path", update.InstallPath])),
            "Amazon update routes to the Nile update command");
        var repair = await queue.EnqueueAsync(installedCopy, game.Title, installRoot, "en-US", "Repair");
        await WaitForStateAsync(repair, "Completed");
        Check(runner.Calls.Any(call => call.SequenceEqual(["verify", "product-123", "--path", repair.InstallPath])),
            "Amazon repair routes to Nile verification");

        await queue.LaunchAsync(installed, installedCopy);
        Check(runner.Calls.Any(call => call.SequenceEqual(["launch", "product-123"])),
            "Amazon managed launch routes to Nile for the verified account and install");

        await queue.UninstallAsync(installedCopy);
        var removed = (await library.Store.GetGamesAsync("Fixture game", "all", "Todas las colecciones")).Single().Copies.Single();
        Check(!Directory.Exists(job.InstallPath) && File.Exists(sentinel) && removed.InstallBackend is null && !removed.IsInstalled
            && await library.Store.GetManagedInstallReceiptAsync(removed.Id) is null,
            "Amazon uninstall removes only the owned game folder and clears its receipt");

        var cancelGame = (await library.Store.GetGamesAsync("Cancel fixture", "all", "Todas las colecciones")).Single();
        runner.BlockProductId = "cancel-game";
        var canceled = await queue.EnqueueAsync(cancelGame.Copies.Single(), cancelGame.Title, installRoot, "en-US");
        await runner.BlockStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await queue.CancelAsync(canceled.Id);
        await WaitForStateAsync(canceled, "Canceled");
        Check(await library.Store.GetManagedInstallReceiptAsync(cancelGame.Copies.Single().Id) is null,
            "Canceling an Amazon download does not mark partial files as installed");

        runner.BlockProductId = null;
        var brokenGame = (await library.Store.GetGamesAsync("Failure fixture", "all", "Todas las colecciones")).Single();
        runner.FailProductId = "broken-game";
        var failed = await queue.EnqueueAsync(brokenGame.Copies.Single(), brokenGame.Title, installRoot, "en-US");
        await WaitForStateAsync(failed, "Failed");
        Check(await library.Store.GetManagedInstallReceiptAsync(brokenGame.Copies.Single().Id) is null,
            "A Nile-reported failure with exit code zero does not create an installation receipt");

        await queue.DisconnectAmazonAsync();
        Check(await library.Store.GetActiveProviderAccountExternalIdAsync("Amazon") is null
            && await library.Store.GetDownloadEngineProfileAccountIdAsync("Nile") is null
            && !await queue.HasAmazonCredentialsAsync(),
            "Disconnecting Amazon waits for Nile operations and removes the active protected session");

        static async Task WaitForStateAsync(DownloadJob target, string expected)
        {
            var timeout = Stopwatch.StartNew();
            while (target.State is "Queued" or "Downloading" && timeout.Elapsed < TimeSpan.FromSeconds(15))
                await Task.Delay(25);
            if (target.State != expected) throw new InvalidOperationException($"Amazon job ended in {target.State}: {target.ErrorMessage}");
        }
    }

    private sealed class FakeNileRunner : IDownloadEngineProcessRunner
    {
        public ConcurrentQueue<string[]> Calls { get; } = new();
        public TaskCompletionSource BlockStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? BlockProductId { get; set; }
        public string? FailProductId { get; set; }
        public long MaxDownloadBytesPerSecond { get; private set; }
        public void SetMaxDownloadBytesPerSecond(long bytesPerSecond) => MaxDownloadBytesPerSecond = bytesPerSecond;

        public async Task<int> RunAsync(string engine, IReadOnlyList<string> arguments, string profileDirectory,
            Func<EngineProgress, Task>? progress = null, CancellationToken ct = default, System.Text.StringBuilder? standardOutput = null,
            Action<Process>? processStarted = null, System.Text.StringBuilder? standardError = null, bool useDownloadProxy = false)
        {
            if (engine != "Nile") throw new InvalidOperationException("The Amazon test attempted to run another store engine.");
            ct.ThrowIfCancellationRequested();
            Calls.Enqueue(arguments.ToArray());
            if (arguments.Count > 1 && arguments[1] == FailProductId)
            {
                standardError?.AppendLine("ERROR [fixture]: synthetic failure");
                return 0;
            }
            if (arguments.Count > 0 && arguments[0] == "install" && arguments.Contains("--info"))
            {
                standardOutput?.Append("{\"download_size\":1234}");
                return 0;
            }
            if (arguments.Count > 0 && arguments[0] is "install" or "update" or "verify")
            {
                var pathIndex = arguments.ToList().IndexOf("--path");
                if (pathIndex < 0 || pathIndex + 1 >= arguments.Count) throw new InvalidOperationException("Nile install omitted its target path.");
                var path = arguments[pathIndex + 1];
                Directory.CreateDirectory(path);
                await File.WriteAllTextAsync(Path.Combine(path, "fixture.bin"), "test payload", ct);
                if (arguments[1] == BlockProductId)
                {
                    BlockStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                var nileDirectory = Path.Combine(profileDirectory, "nile");
                Directory.CreateDirectory(nileDirectory);
                var installed = JsonSerializer.Serialize(new[] { new { id = arguments[1], path, version = "fixture", size = 12 } });
                await File.WriteAllTextAsync(Path.Combine(nileDirectory, "installed.json"), installed, ct);
                if (progress is not null) await progress(new(50, 0, 12, 6, "Downloading", 50));
            }
            return 0;
        }
    }
}
