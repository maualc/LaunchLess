using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.SaveGames;
using Microsoft.Data.Sqlite;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunGameSaveChecksAsync()
    {
        using var library = new TemporaryLibrary();
        using var saveFolder = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SaveGameAsync(new("Save fixture", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
        var game = (await library.Store.GetGamesAsync("Save fixture", "all", LibraryStore.AllCollectionsId)).Single();
        var blockedWithoutFolder = false;
        try { await library.Store.SetGameSaveSettingsAsync(game.Id, new GameSaveSettings(true, 5)); }
        catch (InvalidOperationException) { blockedWithoutFolder = true; }
        Check(blockedWithoutFolder, "Automatic save backups require a reviewed folder");

        var saveFile = Path.Combine(saveFolder.Root, "save.dat");
        await File.WriteAllTextAsync(saveFile, "synthetic-save");
        var target = await library.Store.AddGameSaveTargetAsync(game.Id, saveFolder.Root);
        await library.Store.SetGameSaveSettingsAsync(game.Id, new GameSaveSettings(true, 7));
        Check((await library.Store.GetGameSaveTargetsAsync(game.Id)).Single().Id == target.Id
            && await library.Store.GetGameSaveSettingsAsync(game.Id) == new GameSaveSettings(true, 7),
            "Save folders and retention are persisted for the game");

        var overlappingRejected = false;
        var nested = Path.Combine(saveFolder.Root, "nested");
        Directory.CreateDirectory(nested);
        try { await library.Store.AddGameSaveTargetAsync(game.Id, nested); }
        catch (InvalidOperationException) { overlappingRejected = true; }
        var appDataRejected = false;
        try { await library.Store.AddGameSaveTargetAsync(game.Id, library.Root); }
        catch (ArgumentException) { appDataRejected = true; }
        Check(overlappingRejected && appDataRejected, "Overlapping folders and LauncherLess data cannot be added as save roots");
        var traversalRejected = false;
        try { _ = SavePathSafety.GetSafeChildPath(saveFolder.Root, Path.Combine("..", "outside.dat")); }
        catch (InvalidDataException) { traversalRejected = true; }
        var directoryEscapeRejected = false;
        try { SavePathSafety.CreateDirectoriesWithoutReparsePoints(saveFolder.Root, Path.Combine(saveFolder.Root, "..", "outside")); }
        catch (InvalidDataException) { directoryEscapeRejected = true; }
        Check(traversalRejected && directoryEscapeRejected, "Save paths and directory creation cannot escape the reviewed folder");

        var profile = await library.Store.CreateLocalProfileAsync("Other save profile");
        await library.Store.SwitchLocalProfileAsync(profile.Id);
        Check((await library.Store.GetGameSaveTargetsAsync(game.Id)).Single().Id == target.Id
            && (await library.Store.GetGameSaveSettingsAsync(game.Id)).AutoBackup,
            "Save configuration is shared across local profiles");

        var exportPath = Path.Combine(library.Root, "library-export.llbackup");
        await new LibraryBackupService(library.Store).ExportAsync(exportPath);
        var exportedDatabase = Path.Combine(library.Root, "exported.db");
        using (var archive = ZipFile.OpenRead(exportPath))
        {
            var entry = archive.GetEntry("database/library.db") ?? throw new InvalidDataException("Backup database is missing.");
            await using var source = entry.Open();
            await using var destination = File.Create(exportedDatabase);
            await source.CopyToAsync(destination);
        }
        await using (var connection = new SqliteConnection($"Data Source={exportedDatabase};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT COUNT(*) FROM GameSaveTargets) + (SELECT COUNT(*) FROM GameSaveSettings);";
            Check(Convert.ToInt64(await command.ExecuteScalarAsync()) == 0,
                "Library exports omit local save folders and automatic backup settings");
        }

        await new LibraryBackupService(library.Store).RestoreReplaceAsync(exportPath);
        var restoredGame = (await library.Store.GetGamesAsync("Save fixture", "all", LibraryStore.AllCollectionsId)).Single();
        Check((await library.Store.GetGameSaveTargetsAsync(restoredGame.Id)).Single().Id == target.Id
            && await library.Store.GetGameSaveSettingsAsync(restoredGame.Id) == new GameSaveSettings(true, 7)
            && File.Exists(saveFile), "Replacing a library preserves this machine's save configuration by stable game identity");

        var gameActive = false;
        var snapshots = new GameSaveSnapshotService(library.Store, _ => gameActive);
        var originalSnapshot = await snapshots.CreateAsync(restoredGame.Id);
        Check(!originalSnapshot.IsRecoveryCopy && await snapshots.VerifyAsync(restoredGame.Id, originalSnapshot.SnapshotId),
            "Manual save snapshots are versioned and verified by SHA-256");
        await File.WriteAllTextAsync(saveFile, "changed-save");
        var nestedSaves = Path.Combine(saveFolder.Root, "profile", "slot.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedSaves)!);
        await File.WriteAllTextAsync(nestedSaves, "new-progress");
        var restorePreview = await snapshots.PreviewRestoreAsync(restoredGame.Id, originalSnapshot.SnapshotId);
        Check(restorePreview.Changes.Single().Kind == GameSaveRestoreChangeKind.Replaced,
            "Restore preview identifies a save file that would be replaced");
        gameActive = true;
        var activeRestoreBlocked = false;
        try { _ = await snapshots.RestoreAsync(restorePreview); }
        catch (InvalidOperationException) { activeRestoreBlocked = true; }
        gameActive = false;
        Check(activeRestoreBlocked && await File.ReadAllTextAsync(saveFile) == "changed-save",
            "Restore is blocked without writing while the game session is active");
        restorePreview = await snapshots.PreviewRestoreAsync(restoredGame.Id, originalSnapshot.SnapshotId);
        var restoreResult = await snapshots.RestoreAsync(restorePreview);
        Check(restoreResult.ReplacedFiles == 1 && await File.ReadAllTextAsync(saveFile) == "synthetic-save"
            && (await snapshots.ListAsync(restoredGame.Id)).Any(item => item.SnapshotId == restoreResult.RecoverySnapshotId && item.IsRecoveryCopy && item.IsComplete),
            "Explicit restore creates a verified recovery copy before replacing save files");

        var secondSnapshot = await snapshots.CreateAsync(restoredGame.Id);
        File.Delete(nestedSaves);
        var addedPreview = await snapshots.PreviewRestoreAsync(restoredGame.Id, secondSnapshot.SnapshotId);
        Check(addedPreview.Changes.Any(change => change.Kind == GameSaveRestoreChangeKind.Added && change.RelativePath.EndsWith("slot.dat", StringComparison.Ordinal)),
            "Restore preview identifies files missing from the current save folder");
        var addedRestore = await snapshots.RestoreAsync(addedPreview);
        Check(addedRestore.AddedFiles == 1 && await File.ReadAllTextAsync(nestedSaves) == "new-progress",
            "Explicit restore recreates a missing save file");

        await File.WriteAllTextAsync(saveFile, "interrupted-write");
        var saveIdentity = await library.Store.GetSaveGameIdentityAsync(restoredGame.Id);
        var saveRoot = Path.Combine(library.Root, "GameSaveBackups", saveIdentity);
        var restoreId = Guid.NewGuid().ToString("N");
        var journalPath = Path.Combine(saveRoot, "restore-journal.json");
        var journal = new
        {
            FormatVersion = 1,
            RestoreId = restoreId,
            GameIdentity = saveIdentity,
            SnapshotId = secondSnapshot.SnapshotId,
            RecoverySnapshotId = addedRestore.RecoverySnapshotId,
            StartedAtUtc = DateTimeOffset.UtcNow,
            Targets = new[] { new { TargetId = target.Id, RootPath = saveFolder.Root } },
            Files = new[]
            {
                new { TargetId = target.Id, RelativePath = "save.dat" },
                new { TargetId = target.Id, RelativePath = Path.Combine("profile", "slot.dat") }
            }
        };
        await File.WriteAllTextAsync(journalPath, JsonSerializer.Serialize(journal));
        var recoveryPreview = await snapshots.GetRecoveryPreviewAsync(restoredGame.Id);
        Check(recoveryPreview is not null && recoveryPreview.Changes.Any(change => change.Kind == GameSaveRestoreChangeKind.RestoreOriginal)
            && recoveryPreview.Changes.Any(change => change.Kind == GameSaveRestoreChangeKind.RemoveCreated),
            "Interrupted restores expose the original files to restore and newly created files to remove");
        await snapshots.RecoverInterruptedRestoreAsync(restoredGame.Id, recoveryPreview!);
        Check(await File.ReadAllTextAsync(saveFile) == "synthetic-save" && !File.Exists(nestedSaves)
            && await snapshots.GetRecoveryPreviewAsync(restoredGame.Id) is null,
            "Explicit interrupted-restore recovery returns saves to the pre-restore state");

        var damagedSnapshot = await snapshots.CreateAsync(restoredGame.Id);
        var damagedPath = Path.Combine(saveRoot, "snapshot-" + damagedSnapshot.SnapshotId, "files", target.Id, "save.dat");
        await File.WriteAllTextAsync(damagedPath, "corrupt-save");
        Check(!await snapshots.VerifyAsync(restoredGame.Id, damagedSnapshot.SnapshotId)
            && (await snapshots.ListAsync(restoredGame.Id)).Single(item => item.SnapshotId == damagedSnapshot.SnapshotId).IsComplete == false,
            "Corrupt snapshots are flagged incomplete and cannot be restored");

        await library.Store.SetGameSaveSettingsAsync(restoredGame.Id, new GameSaveSettings(false, 1));
        _ = await snapshots.CreateAsync(restoredGame.Id);
        _ = await snapshots.CreateAsync(restoredGame.Id);
        Check((await snapshots.ListAsync(restoredGame.Id)).Count(item => !item.IsRecoveryCopy && item.IsComplete) == 1,
            "Retention removes only older verified snapshots and keeps one valid version");
        var lastValidSnapshot = (await snapshots.ListAsync(restoredGame.Id)).Single(item => !item.IsRecoveryCopy && item.IsComplete);
        var accessDeniedService = new GameSaveSnapshotService(library.Store, _ => false)
        {
            EnumerateSaveEntries = _ => throw new UnauthorizedAccessException("Synthetic access denied.")
        };
        var accessDeniedObserved = false;
        try { _ = await accessDeniedService.CreateAsync(restoredGame.Id); }
        catch (UnauthorizedAccessException) { accessDeniedObserved = true; }
        var pendingStages = Directory.EnumerateDirectories(saveRoot, ".pending-*", SearchOption.TopDirectoryOnly).ToArray();
        Check(accessDeniedObserved && pendingStages.Length == 0
            && await snapshots.VerifyAsync(restoredGame.Id, lastValidSnapshot.SnapshotId),
            "Access denied cleans the partial stage and preserves the last valid snapshot");

        var diskFullService = new GameSaveSnapshotService(library.Store, _ => false)
        {
            SnapshotFileStreamFactory = path => new FailingDiskFileStream(path, 4)
        };
        var diskFullObserved = false;
        try { _ = await diskFullService.CreateAsync(restoredGame.Id); }
        catch (IOException) { diskFullObserved = true; }
        pendingStages = Directory.EnumerateDirectories(saveRoot, ".pending-*", SearchOption.TopDirectoryOnly).ToArray();
        Check(diskFullObserved && pendingStages.Length == 0
            && await snapshots.VerifyAsync(restoredGame.Id, lastValidSnapshot.SnapshotId),
            "A disk-full write after a partial file cleans staging and preserves the last valid snapshot");
        gameActive = true;
        var activeGameBlocked = false;
        try { await snapshots.CreateAsync(restoredGame.Id); }
        catch (InvalidOperationException) { activeGameBlocked = true; }
        Check(activeGameBlocked, "Save snapshots are not written while a game session is active");
        gameActive = false;

        var cancelledCount = (await snapshots.ListAsync(restoredGame.Id)).Count;
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var cancellationObserved = false;
            try { await snapshots.CreateAsync(restoredGame.Id, cancellationToken: cancelled.Token); }
            catch (OperationCanceledException) { cancellationObserved = true; }
            Check(cancellationObserved && (await snapshots.ListAsync(restoredGame.Id)).Count == cancelledCount,
                "Cancelling before snapshot creation publishes no partial version");
        }

        await library.Store.SetGameSaveSettingsAsync(restoredGame.Id, new GameSaveSettings(true, 1));
        var automatic = await snapshots.CreateAfterSessionEndAsync(restoredGame.Id);
        Check(automatic is not null && snapshots.LastAutomaticBackupStatus?.State == "Completed"
            && snapshots.LastAutomaticBackupStatus.SnapshotId == automatic.SnapshotId,
            "Automatic backups run after a stable confirmed session end and expose their result");

        var snapshotsBeforeDisabledAuto = (await snapshots.ListAsync(restoredGame.Id)).Count;
        var pendingAutomatic = snapshots.CreateAfterSessionEndAsync(restoredGame.Id);
        await Task.Delay(100);
        await library.Store.SetGameSaveSettingsAsync(restoredGame.Id, new GameSaveSettings(false, 1));
        Check(await pendingAutomatic is null && (await snapshots.ListAsync(restoredGame.Id)).Count == snapshotsBeforeDisabledAuto,
            "Disabling automatic backups while files stabilize prevents the pending snapshot");
        await library.Store.SetGameSaveSettingsAsync(restoredGame.Id, new GameSaveSettings(true, 1));

        var ludusaviRunner = new FixtureLudusaviProcessRunner();
        using (var ludusavi = new LudusaviToolService(library.Root, _ => gameActive, processRunner: ludusaviRunner))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ludusavi.ExecutablePath)!);
            await File.WriteAllTextAsync(ludusavi.ExecutablePath, "synthetic executable placeholder");
            var reviewedName = "Game ; & Save";
            var review = await ludusavi.PreviewBackupAsync(restoredGame.Id, reviewedName);
            var previewArguments = ludusaviRunner.Calls[^1];
            Check(review.PreviewExitCode == 0 && previewArguments.Contains("--no-cloud-sync")
                && previewArguments.Contains("--no-manifest-update") && previewArguments.Contains("--dump-registry")
                && previewArguments[^1] == reviewedName,
                "Ludusavi preview is scoped to the reviewed title and disables cloud sync and implicit definition updates");
            var ludusaviResult = await ludusavi.BackupReviewedAsync(review);
            var backupArguments = ludusaviRunner.Calls[^1];
            Check(ludusaviResult.ExitCode == 0 && backupArguments.Contains("--force")
                && backupArguments.Contains("--no-cloud-sync") && backupArguments[^1] == reviewedName,
                "Ludusavi only writes after a successful explicit preview and keeps the title in one argument");
            var previewReplayRejected = false;
            try { await ludusavi.BackupReviewedAsync(review); }
            catch (InvalidOperationException) { previewReplayRejected = true; }
            Check(previewReplayRejected, "A Ludusavi backup review token is single-use");
        }

        using (var missingLibrary = new TemporaryLibrary())
        using (var missingFolder = new TemporaryLibrary())
        {
            await missingLibrary.Store.InitializeAsync();
            await missingLibrary.Store.SaveGameAsync(new("Missing save folder", "Windows", SessionFixtureExecutable,
                "", AppContext.BaseDirectory, null, "", ""));
            var missingGame = (await missingLibrary.Store.GetGamesAsync("Missing save folder", "all",
                LibraryStore.AllCollectionsId)).Single();
            await File.WriteAllTextAsync(Path.Combine(missingFolder.Root, "save.dat"), "synthetic-save");
            await missingLibrary.Store.AddGameSaveTargetAsync(missingGame.Id, missingFolder.Root);
            Directory.Delete(missingFolder.Root, recursive: true);
            var missingSnapshots = new GameSaveSnapshotService(missingLibrary.Store, _ => false);
            var missingPathRejected = false;
            try { _ = await missingSnapshots.CreateAsync(missingGame.Id); }
            catch (DirectoryNotFoundException) { missingPathRejected = true; }
            Check(missingPathRejected && (await missingSnapshots.ListAsync(missingGame.Id)).Count == 0,
                "A configured save folder that disappears does not publish a partial snapshot");
        }

        await library.Store.RemoveGameSaveTargetAsync(restoredGame.Id, target.Id);
        Check(File.Exists(saveFile) && !(await library.Store.GetGameSaveSettingsAsync(restoredGame.Id)).AutoBackup,
            "Removing the last folder preserves the original and disables automatic backup");

        using var legacy = new TemporaryLibrary();
        await legacy.Store.InitializeAsync();
        await legacy.Store.SaveGameAsync(new("Before migration", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
        await legacy.SqlAsync(DowngradeAchievementsToV26Sql + "\nDROP TABLE GameSaveSettings; DROP TABLE GameSaveTargets; PRAGMA user_version=25;");
        await legacy.Store.InitializeAsync();
        Check(await legacy.ScalarAsync("PRAGMA user_version;") == LauncherLess.Desktop.Infrastructure.DatabaseMigrations.CurrentVersion
            && (await legacy.Store.GetGamesAsync("Before migration", "all", LibraryStore.AllCollectionsId)).Count == 1,
            "The version 25 library migrates to save configuration without losing games");
    }

    private sealed class FixtureLudusaviProcessRunner : ILudusaviProcessRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<LudusaviCommandResult> RunAsync(string executablePath, IReadOnlyList<string> arguments,
            string workingDirectory, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(arguments.ToArray());
            return Task.FromResult(new LudusaviCommandResult(0, "{\"games\":{}}", ""));
        }
    }

    private sealed class FailingDiskFileStream(string path, int allowedBytes)
        : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous)
    {
        private int _written;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_written >= allowedBytes) throw new IOException("Synthetic disk full.");
            var count = Math.Min(buffer.Length, allowedBytes - _written);
            if (count > 0)
            {
                await base.WriteAsync(buffer[..count], cancellationToken);
                _written += count;
            }
            throw new IOException("Synthetic disk full.");
        }
    }
}
