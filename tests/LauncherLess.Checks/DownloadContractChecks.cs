using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services.Downloads;
using LauncherLess.Desktop.Services.Epic;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static async Task RecreateVersion18DownloadTablesAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using (var removeLaterMediaSchema = connection.CreateCommand())
        {
            removeLaterMediaSchema.Transaction = transaction;
            removeLaterMediaSchema.CommandText = DowngradeAchievementsToV26Sql + "\nDROP TABLE GameSaveSettings; DROP TABLE GameSaveTargets; DROP TRIGGER TR_Games_ProfileState; DROP TABLE ProfileGameCollections; DROP TABLE ProfileCollections; DROP TABLE ProfileGameState; DROP TABLE ProfilePreferences; DROP INDEX IX_PlaySessions_Profile_Game_Started; ALTER TABLE PlaySessions DROP COLUMN ProfileId; DROP TABLE LocalProfiles; DELETE FROM Preferences WHERE Key IN ('profiles.active','profiles.chooseAtStartup'); DROP TABLE MediaWatchedFolders; DROP TABLE MediaCatalogExclusions; DROP TABLE GameMediaLinks; DROP TABLE MediaAssets; DROP TABLE MediaSourceBindings;";
            await removeLaterMediaSchema.ExecuteNonQueryAsync();
        }
        foreach (var table in new[] { "DownloadJobs", "ManagedInstallReceipts", "DownloadEngineProfiles" })
        {
            await using var query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name=$name";
            query.Parameters.AddWithValue("$name", table);
            var sql = (string)(await query.ExecuteScalarAsync())!;
            var prefix = $"CREATE TABLE \"{table}\"";
            if (!sql.StartsWith(prefix, StringComparison.Ordinal)) prefix = "CREATE TABLE " + table;
            var old = table + "_fixture18";
            sql = "CREATE TABLE " + old + sql[prefix.Length..];
            sql = sql.Replace("Store IN ('Epic','GOG','Amazon')", "Store IN ('Epic','GOG')", StringComparison.Ordinal)
                .Replace("Backend IN ('Legendary','Gogdl','Nile')", "Backend IN ('Legendary','Gogdl')", StringComparison.Ordinal)
                .Replace("Engine IN ('Legendary','Gogdl','Nile')", "Engine IN ('Legendary','Gogdl')", StringComparison.Ordinal);
            await using var rebuild = connection.CreateCommand();
            rebuild.Transaction = transaction;
            rebuild.CommandText = $"{sql}; INSERT INTO {old} SELECT * FROM {table}; DROP TABLE {table}; ALTER TABLE {old} RENAME TO {table};";
            await rebuild.ExecuteNonQueryAsync();
        }
        await using var finish = connection.CreateCommand();
        finish.Transaction = transaction;
        finish.CommandText = "ALTER TABLE DownloadJobs DROP COLUMN ScheduledForUtc; CREATE INDEX IX_DownloadJobs_Queue ON DownloadJobs(State,CreatedAtUtc); CREATE INDEX IX_DownloadJobs_QueuePriority ON DownloadJobs(State,Priority DESC,QueueOrder,CreatedAtUtc,Id); PRAGMA user_version=18;";
        await finish.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task RunDownloadContractChecksAsync()
    {
        var installRoot = Path.Combine(Path.GetTempPath(), "LauncherLess contract checks");
        Check(DownloadInstallPaths.GetGameInstallPath(installRoot, "Game: A/B.") == Path.Combine(installRoot, "Game_ A_B"),
            "The setup preview and download queue share Windows-safe game folder naming");
        Check(Path.GetFileName(DownloadInstallPaths.GetGameInstallPath(installRoot, new string('x', 90))).Length == 72,
            "Managed game folder names use the same length limit as the queue");

        var parse = typeof(DownloadQueueManager).GetMethod("ParseLegendaryEstimate", BindingFlags.Static | BindingFlags.NonPublic)!;
        DownloadSizeEstimate Parse(string value) => (DownloadSizeEstimate)parse.Invoke(null, [value])!;
        var estimate = Parse("""{"manifest":{"download_size":1200,"disk_size":4500}}""");
        Check(estimate.DownloadBytes == 1200 && estimate.InstalledBytes == 4500, "Legendary manifest separates transfer and installed bytes");
        Check(estimate.RequiredFreeBytes is null && !estimate.IsExact, "Manifest sizes do not claim exact temporary or update requirements");
        foreach (var invalid in new[] { "{}", "[]", "not json", "{\"manifest\":null}", "{\"manifest\":42}",
            "{\"manifest\":{\"download_size\":-1,\"disk_size\":4500}}",
            "{\"manifest\":{\"download_size\":1200,\"disk_size\":999999999999999999999}}" })
            Check(Parse(invalid).InstalledBytes is null, "Invalid manifest remains unknown: " + invalid);
        Check(Parse("""{"manifest":{"download_size":0,"disk_size":0}}""").InstalledBytes == 0, "Zero manifest sizes remain explicit");

        var rocketLeague = new DownloadSizeEstimate(null, 41_220_000_000, null, null, "C:", false);
        var disk = DownloadStoragePolicy.Evaluate("Install", rocketLeague, 39_390_000_000, "C:");
        Check(disk.State == DownloadStorageState.Insufficient && disk.MissingBytes == 1_830_000_000 && disk.IsLowerBound,
            "Fresh install preflight reports the missing space as a lower bound");
        Check(DownloadStoragePolicy.Evaluate("Update", rocketLeague, 1, "C:").State == DownloadStorageState.Unknown,
            "Update preflight does not compare the full installed footprint to free space");
        Check(DownloadStoragePolicy.Evaluate("Install", DownloadSizeEstimate.Unknown(), 1, "C:").State == DownloadStorageState.Unknown,
            "Unknown size never becomes a zero-byte requirement");

        Check(DownloadFailureClassifier.ClassifyCode("Not enough available disk space")=="InsufficientSpace",
            "Engine disk errors map to a short storage category");
        Check(DownloadFailureClassifier.ClassifyCode("ValueError: No saved credentials") == "AuthenticationRequired",
            "Missing credentials map to a sign-in category");
        Check(DownloadFailureClassifier.ClassifyCode("Legendary exited with code 1") == "Unknown",
            "A generic exit code is not misclassified as authentication");
        var sanitized = DownloadFailureClassifier.SanitizeDiagnostic("Authorization: Bearer DO_NOT_LOG refresh_token=SECRET https://cdn.invalid/a?X-Amz-Signature=SIGNED");
        Check(!sanitized.Contains("DO_NOT_LOG") && !sanitized.Contains("SECRET") && !sanitized.Contains("SIGNED"),
            "Failure diagnostics redact bearer tokens, refresh tokens and signed URLs");

        var orderMethod = typeof(DownloadQueueManager).GetMethod("OrderForDisplay", BindingFlags.Static | BindingFlags.NonPublic)!;
        var ordered = ((IEnumerable<DownloadJob>)orderMethod.Invoke(null, [new[]
        {
            new DownloadJob("normal", 1, 1, "Epic", "n", "N", "C:\\Games", "C:\\Games\\N", "", priority: (int)DownloadPriority.Normal, queueOrder: 0),
            new DownloadJob("low", 1, 1, "Epic", "l", "L", "C:\\Games", "C:\\Games\\L", "", priority: (int)DownloadPriority.Low, queueOrder: 0),
            new DownloadJob("high", 1, 1, "Epic", "h", "H", "C:\\Games", "C:\\Games\\H", "", priority: (int)DownloadPriority.High, queueOrder: 99)
        }])!).ToArray();
        Check(ordered.Select(job => job.Id).SequenceEqual(["high", "normal", "low"]),
            "Queue display order matches scheduling priority");
        var eligibleMethod = typeof(DownloadQueueManager).GetMethod("IsEligibleForQueue", BindingFlags.Static | BindingFlags.NonPublic)!;
        var queueNow = DateTimeOffset.UtcNow;
        var futureJob = new DownloadJob("scheduled-future", 1, 1, "Epic", "s", "Scheduled", "C:\\Games", "C:\\Games\\Scheduled", "",
            scheduledForUtc: queueNow.AddMinutes(2));
        var overdueJob = new DownloadJob("scheduled-due", 1, 1, "Epic", "d", "Due", "C:\\Games", "C:\\Games\\Due", "",
            scheduledForUtc: queueNow.AddSeconds(-1));
        var manuallyPaused = new DownloadJob("scheduled-paused", 1, 1, "Epic", "p", "Paused", "C:\\Games", "C:\\Games\\Paused", "",
            state: "Paused", scheduledForUtc: queueNow.AddSeconds(-1));
        bool Eligible(DownloadJob candidate, bool paused) => (bool)eligibleMethod.Invoke(null, [candidate, paused, queueNow])!;
        Check(!Eligible(futureJob, false) && Eligible(overdueJob, false), "Scheduled jobs become eligible only at or after their UTC date");
        Check(!Eligible(overdueJob, true) && !Eligible(manuallyPaused, false), "Queue and manual pauses override a due schedule");
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");
        var dstCheckNow = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Check(!DownloadScheduleTime.TryConvertLocal(new DateTime(2026, 3, 29, 2, 30, 0), madrid, dstCheckNow, out _, out _),
            "The schedule validator rejects a local time skipped by the spring clock change");
        Check(!DownloadScheduleTime.TryConvertLocal(new DateTime(2026, 10, 25, 2, 30, 0), madrid, dstCheckNow, out _, out _),
            "The schedule validator rejects an ambiguous local time during the autumn clock change");
        Check(DownloadScheduleTime.TryConvertLocal(new DateTime(2026, 10, 25, 3, 15, 0), madrid, dstCheckNow, out var dstUtc, out _)
            && dstUtc == new DateTimeOffset(2026, 10, 25, 2, 15, 0, TimeSpan.Zero),
            "A valid local schedule is converted to its UTC instant");

        using var library = new TemporaryLibrary();
        var runnerType = typeof(DownloadQueueManager).Assembly.GetType("LauncherLess.Desktop.Services.Downloads.DownloadEngineProcessRunner", true)!;
        var engineRunner = Activator.CreateInstance(runnerType)!;
        var runEngine = runnerType.GetMethod("RunAsync")!;
        try
        {
            var unsupported = (Task<int>)runEngine.Invoke(engineRunner,
                ["Unknown", Array.Empty<string>(), library.Root, null, CancellationToken.None, null, null, null, false])!;
            await unsupported;
            throw new Exception("An unsupported engine was treated as gogdl");
        }
        catch (ArgumentException) { Check(true, "An unregistered engine is rejected instead of running gogdl"); }
        foreach (var engine in new[] { "Legendary", "Gogdl", "Nile" })
        foreach (var proxy in new[] { false, true })
        {
            var output = new StringBuilder();
            var error = new StringBuilder();
            // Exercise the actual bundled CLI parser without credentials, network or launching a game.
            var task = (Task<int>)runEngine.Invoke(engineRunner,
                [engine, engine == "Legendary" ? new[] { "launch", "--help" } : new[] { "--help" }, library.Root, null, CancellationToken.None, output, null, error, proxy])!;
            var exit = await task;
            Check(exit == 0 && output.ToString().Contains("usage", StringComparison.OrdinalIgnoreCase),
                $"{engine} launch accepts engine-specific arguments with proxy={proxy}: {error}");
        }
        var epicCopy = new GameCopy(1, 1, "Epic", "Sugar", "com.epicgames.launcher://apps/Sugar", "", library.Root,
            0, null, InstallState: "Installed", InstallBackend: "Legendary");
        var gameActions = new LauncherLess.Desktop.Services.GameInstallService();
        foreach (var store in new[] { "Epic", "GOG", "Amazon" })
        {
            var managedCopy = epicCopy with { Store = store, InstallBackend = store switch { "Epic" => "Legendary", "GOG" => "Gogdl", _ => "Nile" } };
            Check(managedCopy.StatusLabel == LauncherLess.Desktop.Services.LocalizationService.Translate("Installed with LauncherLess")
                && managedCopy.DisplayLabel.Contains("LauncherLess") && managedCopy.LaunchDescription.StartsWith("LauncherLess")
                && gameActions.GetActionCapability(managedCopy).ActionId == "launch.managed",
                $"{store} managed installation identifies LauncherLess and launches through its engine");
        }
        await library.Store.InitializeAsync();
        Check(await library.ScalarAsync("PRAGMA user_version;") == DatabaseMigrations.CurrentVersion, "Download migration reaches the current schema");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM pragma_table_info('DownloadJobs') WHERE name='ScheduledForUtc';") == 1,
            "Download jobs include the nullable schedule timestamp");
        using (var migration = new TemporaryLibrary())
        {
            await migration.Store.InitializeAsync();
            await migration.SqlAsync("""
                INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Existing','Epic','fixture','2026-01-01T00:00:00Z');
                INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Epic','old-game','fixture');
                INSERT INTO DownloadJobs(Id,GameId,GameCopyId,Store,ExternalId,Title,InstallRoot,InstallPath,State,ProgressPercent,CreatedAtUtc,UpdatedAtUtc)
                VALUES('old-job',1,1,'Epic','old-game','Existing','C:\\Games','C:\\Games\\Existing','Paused',42,'2026-01-01','2026-01-01');
                INSERT INTO DownloadEngineProfiles(Engine,ProtectedPayload,UpdatedAtUtc,AccountExternalId) VALUES('Gogdl',X'010203','2026-01-01','old-account');
                INSERT INTO ManagedInstallReceipts(CopyStableId,ReceiptId,Store,ExternalId,Backend,AccountExternalId,LibraryIdentity,InstallRoot,InstallPath,EvidenceVersion,CreatedAtUtc,UpdatedAtUtc)
                VALUES('old-copy','old-receipt','Epic','old-game','Legendary','old-account','old-library','C:\\Games','C:\\Games\\Existing',1,'2026-01-01','2026-01-01');
                """);
            await RecreateVersion18DownloadTablesAsync(migration.DatabasePath);
            await migration.Store.InitializeAsync();
            Check(await migration.ScalarAsync("SELECT COUNT(*) FROM DownloadJobs WHERE Id='old-job' AND ProgressPercent=42 AND State='Paused'") == 1
                && await migration.ScalarAsync("SELECT COUNT(*) FROM DownloadEngineProfiles WHERE Engine='Gogdl' AND hex(ProtectedPayload)='010203' AND AccountExternalId='old-account'") == 1
                && await migration.ScalarAsync("SELECT COUNT(*) FROM ManagedInstallReceipts WHERE ReceiptId='old-receipt' AND Backend='Legendary'") == 1,
                "La migración a Amazon conserva trabajos, perfiles y recibos existentes");
            Check(await migration.ScalarAsync("PRAGMA foreign_key_check") == 0, "La migración conserva la integridad de claves externas");
        }
        Check(await library.Store.GetPreferenceAsync("downloads.speedLimitBytesPerSecond") == "0"
            && await library.Store.GetPreferenceAsync("downloads.queuePaused") == "false",
            "Rate limit and queue pause have safe persisted defaults");
        await library.SqlAsync("""
            INSERT INTO Games(Title,ExecutablePath,AddedAtUtc) VALUES('Download fixture','fixture.exe','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,WorkingDirectory) VALUES(1,'Epic','fixture','fixture','');
            """);
        var persisted = new DownloadJob("roundtrip", 1, 1, "Epic", "fixture", "Fixture", library.Root,
            Path.Combine(library.Root, "Fixture"), "engine-default", state: "Paused", errorMessage: "Insufficient disk space",
            priority: (int)DownloadPriority.High, queueOrder: 2048, failureCode: "InsufficientSpace",
            failureDiagnostic: "Not enough available disk space", pauseReason: "User",
            estimatedDownloadBytes: 1200, estimatedInstalledBytes: 4500, requiredFreeBytes: 5000,
            estimateSource: "Legendary manifest", estimateUpdatedAtUtc: DateTimeOffset.UtcNow,
            progressPhase: "Verifying", phaseProgressPercent: 36.5, scheduledForUtc: DateTimeOffset.UtcNow.AddDays(2));
        await library.Store.SaveDownloadJobAsync(persisted);
        var restored = (await library.Store.GetDownloadJobsAsync()).Single(job => job.Id == persisted.Id);
        Check(restored.Priority == DownloadPriority.High && restored.QueueOrder == 2048 && restored.PauseReason == "User",
            "Priority, order and pause reason survive a database roundtrip");
        Check(restored.EstimatedDownloadBytes == 1200 && restored.EstimatedInstalledBytes == 4500
            && restored.RequiredFreeBytes == 5000 && restored.EstimateSource == "Legendary manifest",
            "Distinct size estimates and their source survive a database roundtrip");
        Check(restored.ProgressPhase == "Verifying" && restored.PhaseProgressPercent == 36.5
            && restored.FailureCode == "InsufficientSpace", "Progress phase and structured failure survive a database roundtrip");
        Check(restored.ScheduledForUtc == persisted.ScheduledForUtc, "A future schedule survives a database roundtrip in UTC");
        Check(!restored.IsProgressIndeterminate && new DownloadJob("verifying", 1, 1, "Epic", "v", "V",
                library.Root, Path.Combine(library.Root, "V"), "engine-default", state: "Downloading", progressPhase: "Verifying").IsProgressIndeterminate,
            "Verifying phase is indeterminate only while the download job is active");

        await VerifyRateLimitProxyAsync();
        using var api = new EpicApiClient();
        var sessions = new EpicSessionManager(api, new EpicSessionStore(library.Store));
        await using var manager = new DownloadQueueManager(library.Store, sessions);
        var jobs = (ConcurrentDictionary<string, DownloadJob>)typeof(DownloadQueueManager)
            .GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var scheduledApiJob = new DownloadJob("schedule-api", 1, 1, "Epic", "fixture", "Fixture", library.Root,
            Path.Combine(library.Root, "Scheduled fixture"), "engine-default");
        jobs[scheduledApiJob.Id] = scheduledApiJob;
        var scheduleApiTime = DateTimeOffset.UtcNow.AddMinutes(5);
        await manager.ScheduleAsync(scheduledApiJob.Id, scheduleApiTime);
        Check(scheduledApiJob.ScheduledForUtc == scheduleApiTime && scheduledApiJob.IsScheduled,
            "Scheduling updates a queued job and places it in the scheduled section");
        await manager.RemoveScheduleAsync(scheduledApiJob.Id);
        Check(scheduledApiJob.ScheduledForUtc is null && scheduledApiJob.State == "Queued",
            "Removing a schedule returns the job to the immediate queue");
        await manager.ScheduleAsync(scheduledApiJob.Id, scheduleApiTime);
        await manager.DownloadNextAsync(scheduledApiJob.Id);
        Check(scheduledApiJob.ScheduledForUtc is null && scheduledApiJob.Priority == DownloadPriority.High,
            "Download now clears its schedule and advances it using the existing queue priority");
        Check(scheduledApiJob.State == "Queued", "Download now leaves queue state unchanged");
        var job = new DownloadJob("fixture-removed", 1, 1, "Epic", "fixture", "Fixture", library.Root,
            Path.Combine(library.Root, "Fixture"), "engine-default", state: "Failed");
        jobs[job.Id] = job;
        string? removed = null;
        var changed = 0;
        manager.JobRemoved += id => removed = id;
        manager.JobChanged += _ => changed++;
        await manager.RemoveFromHistoryAsync(job.Id, deleteFiles: false);
        Check(removed == job.Id && !manager.Jobs.Any(candidate => candidate.Id == job.Id), "Removing history publishes its ID and removes the real job");
        Check(changed == 0, "Removal never publishes a blank job that normalizes to NeedsReview");
        Check(Directory.Exists(library.Root), "Removing history preserves files");
    }

    private static async Task VerifyRateLimitProxyAsync()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var responseBytes = new byte[512 * 1024];
        var originTask = Task.Run(async () =>
        {
            using var connection = await origin.AcceptTcpClientAsync();
            var stream = connection.GetStream();
            var request = new List<byte>(); var tail = new Queue<byte>(4); var one = new byte[1];
            while (await stream.ReadAsync(one) == 1)
            {
                request.Add(one[0]); tail.Enqueue(one[0]); if (tail.Count > 4) tail.Dequeue();
                if (tail.SequenceEqual(new byte[] { 13, 10, 13, 10 })) break;
            }
            var requestText = Encoding.ASCII.GetString(request.ToArray());
            if (!requestText.StartsWith("GET /payload HTTP/1.1", StringComparison.Ordinal))
                throw new InvalidOperationException("Local proxy did not forward an origin-form HTTP request.");
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {responseBytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            for (var offset = 0; offset < responseBytes.Length; offset += 16 * 1024)
                await stream.WriteAsync(responseBytes.AsMemory(offset, Math.Min(16 * 1024, responseBytes.Length - offset)));
        });

        var proxyType = typeof(DownloadQueueManager).Assembly.GetType("LauncherLess.Desktop.Services.Downloads.EngineDownloadProxy", throwOnError: true)!;
        var start = proxyType.GetMethod("StartAsync", BindingFlags.Public | BindingFlags.Static)!;
        var startTask = (Task)start.Invoke(null, [256L * 1024])!;
        await startTask;
        var proxy = startTask.GetType().GetProperty("Result")!.GetValue(startTask) as IAsyncDisposable
            ?? throw new InvalidOperationException("The rate-limit proxy did not start.");
        await using (proxy)
        {
            var address = (string)proxyType.GetProperty("ProxyAddress")!.GetValue(proxy)!;
            var proxyUri = new Uri(address);
            using var client = new TcpClient();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            await client.ConnectAsync(IPAddress.Loopback, proxyUri.Port);
            var clientStream = client.GetStream();
            var request = Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{originPort}/payload HTTP/1.1\r\nHost: 127.0.0.1:{originPort}\r\nConnection: close\r\n\r\n");
            await clientStream.WriteAsync(request);
            var received = 0; var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await clientStream.ReadAsync(buffer);
                if (read == 0) break;
                received += read;
            }
            timer.Stop();
            await originTask;
            Check(received >= responseBytes.Length && timer.Elapsed >= TimeSpan.FromMilliseconds(750),
                "Loopback proxy caps shared downstream bytes while forwarding ordinary HTTP downloads");
        }
    }
}
