using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;

namespace LaunchLess.Desktop.Services.SaveGames;

public sealed record GameSaveSnapshotFile(string TargetId, string RelativePath, long Length, string Sha256, DateTimeOffset ModifiedAtUtc);
public sealed record GameSaveSnapshotManifest(int FormatVersion, string SnapshotId, string GameIdentity,
    DateTimeOffset CreatedAtUtc, bool PotentiallyInconsistent, IReadOnlyList<GameSaveSnapshotFile> Files,
    bool IsRecoveryCopy = false);
public sealed record GameSaveSnapshotInfo(string SnapshotId, DateTimeOffset? CreatedAtUtc, int FileCount,
    long TotalBytes, bool PotentiallyInconsistent, bool IsComplete, bool IsRecoveryCopy = false);
public enum GameSaveRestoreChangeKind { Added, Replaced, Unchanged, RemoveCreated, RestoreOriginal }
public sealed record GameSaveRestoreChange(string TargetId, string RelativePath, GameSaveRestoreChangeKind Kind,
    long SnapshotBytes, long? CurrentBytes);
public sealed record GameSaveRestorePreview(string ReviewId, string SnapshotId, DateTimeOffset SnapshotCreatedAtUtc,
    IReadOnlyList<GameSaveRestoreChange> Changes);
public sealed record GameSaveRestoreResult(string SnapshotId, string RecoverySnapshotId, int RestoredFiles,
    int AddedFiles, int ReplacedFiles);
public sealed record GameSaveRecoveryPreview(string RestoreId, string RecoverySnapshotId,
    DateTimeOffset StartedAtUtc, IReadOnlyList<GameSaveRestoreChange> Changes);
public sealed record GameSaveAutomaticBackupStatus(DateTimeOffset UpdatedAtUtc, string State,
    string? SnapshotId, bool PotentiallyInconsistent, string? Detail);

public sealed class GameSaveSnapshotService(LibraryStore store, Func<long, bool> isGameActive)
{
    public const int MaximumFiles = 10_000;
    private const int MaximumEntries = 20_000;
    public const long MaximumBytes = 2L * 1024 * 1024 * 1024;
    private const int MaximumDepth = 64;
    private const long MaximumManifestBytes = 4L * 1024 * 1024;
    private const int MaximumRecoveryCopies = 10;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ConcurrentDictionary<string, RestorePlan> _restorePlans = new(StringComparer.Ordinal);
    internal Func<string, IEnumerable<string>> EnumerateSaveEntries { get; init; } = Directory.EnumerateFileSystemEntries;
    internal Func<string, FileStream> SnapshotFileStreamFactory { get; init; } = path => new FileStream(path,
        FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
    public event Action<GameSaveAutomaticBackupStatus>? AutomaticBackupStatusChanged;
    public GameSaveAutomaticBackupStatus? LastAutomaticBackupStatus { get; private set; }
    private string DataRoot => Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!;
    private string SnapshotsRoot => Path.Combine(DataRoot, "GameSaveBackups");

    public async Task<GameSaveSnapshotManifest?> CreateAfterSessionEndAsync(long gameId,
        CancellationToken cancellationToken = default)
    {
        var settings = await store.GetGameSaveSettingsAsync(gameId, cancellationToken);
        if (!settings.AutoBackup) return null;
        var targets = await store.GetGameSaveTargetsAsync(gameId, cancellationToken);
        if (targets.Count == 0)
        {
            PublishAutomaticStatus("Failed", null, false, "No save folders are configured for this game.");
            return null;
        }
        try
        {
            var stable = await WaitForStableTargetsAsync(targets, cancellationToken);
            if (!(await store.GetGameSaveSettingsAsync(gameId, cancellationToken)).AutoBackup) return null;
            var currentTargets = await store.GetGameSaveTargetsAsync(gameId, cancellationToken);
            if (!targets.Select(target => (target.Id, target.RootPath)).OrderBy(target => target.Id, StringComparer.Ordinal)
                    .SequenceEqual(currentTargets.Select(target => (target.Id, target.RootPath)).OrderBy(target => target.Id, StringComparer.Ordinal)))
                throw new InvalidOperationException("Save folders changed while waiting for their files to settle.");
            var snapshot = await CreateAsync(gameId, potentiallyInconsistent: !stable, cancellationToken);
            PublishAutomaticStatus(stable ? "Completed" : "PotentiallyInconsistent", snapshot.SnapshotId, !stable,
                stable ? null : "Save files did not settle within the stabilization window; this snapshot may be inconsistent.");
            return snapshot;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            PublishAutomaticStatus("Failed", null, false, error.Message);
            throw;
        }
    }

    private void PublishAutomaticStatus(string state, string? snapshotId, bool potentiallyInconsistent, string? detail)
    {
        var status = new GameSaveAutomaticBackupStatus(DateTimeOffset.UtcNow, state, snapshotId, potentiallyInconsistent, detail);
        LastAutomaticBackupStatus = status;
        if (AutomaticBackupStatusChanged is { } handlers)
            foreach (Action<GameSaveAutomaticBackupStatus> handler in handlers.GetInvocationList())
                try { handler(status); }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("GameSaveSnapshotService", "GameSaveSnapshotService suppressed exception", diagnosticError); }
    }

    private async Task<bool> WaitForStableTargetsAsync(IReadOnlyList<GameSaveTarget> targets, CancellationToken ct)
    {
        string? previous = null;
        var consecutiveStable = 0;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var current = await CaptureStabilityFingerprintAsync(targets, ct);
            if (string.Equals(previous, current, StringComparison.Ordinal)) consecutiveStable++;
            else consecutiveStable = 0;
            if (consecutiveStable >= 2) return true;
            previous = current;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        return false;
    }

    private async Task<string> CaptureStabilityFingerprintAsync(IReadOnlyList<GameSaveTarget> targets, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var entries = 0;
        foreach (var target in targets.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            var root = SavePathSafety.NormalizeExistingDirectory(target.RootPath, DataRoot);
            var pending = new Stack<(string Directory, int Depth)>();
            pending.Push((root, 0));
            while (pending.TryPop(out var directory))
            {
                ct.ThrowIfCancellationRequested();
                if (directory.Depth > MaximumDepth) throw new InvalidDataException("Save folders are nested too deeply.");
                SavePathSafety.EnsureNoReparsePoints(directory.Directory);
                foreach (var entry in EnumerateSaveEntries(directory.Directory))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++entries > MaximumEntries) throw new InvalidDataException("The save contains too many entries.");
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("A save folder contains a symbolic link or junction.");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push((entry, directory.Depth + 1));
                        continue;
                    }
                    var info = new FileInfo(entry);
                    info.Refresh();
                    var relative = Path.GetRelativePath(root, entry);
                    var metadata = Encoding.UTF8.GetBytes(target.Id + "\0" + relative + "\0" + info.Length.ToString(CultureInfo.InvariantCulture)
                        + "\0" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "\n");
                    hash.AppendData(metadata);
                }
            }
        }
        await Task.Yield();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public async Task<GameSaveSnapshotManifest> CreateAsync(long gameId, bool potentiallyInconsistent = false,
        CancellationToken cancellationToken = default)
    {
        return await CreateSnapshotCoreAsync(gameId, potentiallyInconsistent, isRecoveryCopy: false,
            protectedSnapshotId: null, cancellationToken);
    }

    private async Task<GameSaveSnapshotManifest> CreateSnapshotCoreAsync(long gameId, bool potentiallyInconsistent,
        bool isRecoveryCopy, string? protectedSnapshotId, CancellationToken cancellationToken)
    {
        var identity = await store.GetSaveGameIdentityAsync(gameId, cancellationToken);
        var gate = Gates.GetOrAdd(Path.Combine(SnapshotsRoot, identity), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            EnsureNoPendingRestore(identity);
            if (isGameActive(gameId)) throw new InvalidOperationException("Close the game before backing up its saves.");
            var targets = await store.GetGameSaveTargetsAsync(gameId, cancellationToken);
            if (targets.Count == 0) throw new InvalidOperationException("No save folders are configured for this game.");
            var settings = await store.GetGameSaveSettingsAsync(gameId, cancellationToken);
            var gameRoot = PrepareGameRoot(identity);
            ReconcilePendingStages(gameRoot);
            var snapshotId = Guid.NewGuid().ToString("N");
            var staging = Path.Combine(gameRoot, ".pending-" + snapshotId);
            var final = Path.Combine(gameRoot, "snapshot-" + snapshotId);
            SavePathSafety.EnsureNoReparsePoints(staging);
            Directory.CreateDirectory(staging);
            SavePathSafety.EnsureNoReparsePoints(staging);
            try
            {
                var files = new List<GameSaveSnapshotFile>();
                long totalBytes = 0;
                var entries = 0;
                foreach (var target in targets)
                {
                    if (!Guid.TryParseExact(target.Id, "N", out _)) throw new InvalidDataException("Invalid save folder identity.");
                    var root = SavePathSafety.NormalizeExistingDirectory(target.RootPath, DataRoot);
                    var pending = new Stack<(string Directory, int Depth)>();
                    pending.Push((root, 0));
                    while (pending.TryPop(out var directory))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (directory.Depth > MaximumDepth) throw new InvalidDataException("Save folders are nested too deeply.");
                        SavePathSafety.EnsureNoReparsePoints(directory.Directory);
                        foreach (var entry in EnumerateSaveEntries(directory.Directory))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (++entries > MaximumEntries) throw new InvalidDataException("The save contains too many entries.");
                            if (isGameActive(gameId)) throw new InvalidOperationException("The game started while its saves were being copied.");
                            var attributes = File.GetAttributes(entry);
                            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("A save folder contains a symbolic link or junction.");
                            if ((attributes & FileAttributes.Directory) != 0) { pending.Push((entry, directory.Depth + 1)); continue; }
                            if (files.Count >= MaximumFiles) throw new InvalidDataException("The save contains too many files.");
                            var relative = Path.GetRelativePath(root, entry);
                            if (!OperatingSystem.IsWindows() && relative.Contains('\\'))
                                throw new InvalidDataException("A save filename uses a reserved path separator.");
                            _ = SavePathSafety.GetSafeChildPath(root, relative);
                            var outputRoot = Path.Combine(staging, "files", target.Id);
                            var output = SavePathSafety.GetSafeChildPath(outputRoot, relative);
                            var outputParent = Path.GetDirectoryName(output)!;
                            SavePathSafety.CreateDirectoriesWithoutReparsePoints(staging, outputParent);
                            var before = new FileInfo(entry);
                            var initialLength = before.Length;
                            var initialTime = before.LastWriteTimeUtc;
                            if (initialLength < 0 || initialLength > MaximumBytes - totalBytes) throw new InvalidDataException("The save exceeds the snapshot size limit.");
                            var copied = await CopyAndHashAsync(entry, output, MaximumBytes - totalBytes, cancellationToken);
                            var after = new FileInfo(entry);
                            if (!after.Exists || after.Length != initialLength || after.LastWriteTimeUtc != initialTime || copied.Length != initialLength)
                                throw new IOException("A save file changed during the snapshot.");
                            SavePathSafety.EnsureNoReparsePoints(entry);
                            await using (var verifySource = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read,
                                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                            {
                                var sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(verifySource, cancellationToken));
                                if (!string.Equals(sourceHash, copied.Hash, StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("A save file changed during the snapshot.");
                            }
                            totalBytes += copied.Length;
                            files.Add(new GameSaveSnapshotFile(target.Id, relative, copied.Length, copied.Hash,
                                new DateTimeOffset(DateTime.SpecifyKind(initialTime, DateTimeKind.Utc))));
                        }
                    }
                }
                if (files.Count == 0 && !isRecoveryCopy) throw new InvalidOperationException("No save files were found in the selected folders.");
                if (isGameActive(gameId)) throw new InvalidOperationException("The game started while its saves were being copied.");
                var manifest = new GameSaveSnapshotManifest(1, snapshotId, identity, DateTimeOffset.UtcNow,
                    potentiallyInconsistent, files, isRecoveryCopy);
                await WriteManifestAsync(staging, manifest, cancellationToken);
                if (!await VerifyDirectoryAsync(staging, identity, snapshotId, cancellationToken))
                    throw new InvalidDataException("The snapshot failed its integrity check.");
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, final);
                try
                {
                    if (isRecoveryCopy)
                        await ApplyRecoveryRetentionAsync(gameRoot, identity, snapshotId, cancellationToken);
                    else
                        await ApplyRetentionAsync(gameRoot, identity, snapshotId, protectedSnapshotId,
                            settings.RetentionCount, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return manifest;
            }
            catch
            {
                TryDeleteManagedDirectory(gameRoot, staging, ".pending-");
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<GameSaveSnapshotInfo>> ListAsync(long gameId, CancellationToken cancellationToken = default)
    {
        var identity = await store.GetSaveGameIdentityAsync(gameId, cancellationToken);
        var gameRoot = Path.Combine(SnapshotsRoot, identity);
        if (!Directory.Exists(gameRoot)) return [];
        SavePathSafety.EnsureNoReparsePoints(gameRoot);
        var result = new List<GameSaveSnapshotInfo>();
        foreach (var directory in Directory.EnumerateDirectories(gameRoot, "snapshot-*", SearchOption.TopDirectoryOnly).Take(1000))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileName(directory)["snapshot-".Length..];
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                var manifest = await ReadManifestAsync(directory, identity, id, cancellationToken);
                var complete = manifest.Files.All(file => SnapshotFilePresent(directory, file));
                result.Add(new GameSaveSnapshotInfo(id, manifest.CreatedAtUtc, manifest.Files.Count,
                    manifest.Files.Sum(file => file.Length), manifest.PotentiallyInconsistent, complete, manifest.IsRecoveryCopy));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
            { result.Add(new GameSaveSnapshotInfo(id, null, 0, 0, false, false)); }
        }
        return result.OrderByDescending(item => item.CreatedAtUtc).ThenBy(item => item.SnapshotId, StringComparer.Ordinal).ToArray();
    }

    public async Task<bool> VerifyAsync(long gameId, string snapshotId, CancellationToken cancellationToken = default)
    {
        var identity = await store.GetSaveGameIdentityAsync(gameId, cancellationToken);
        var directory = SnapshotDirectory(identity, snapshotId);
        return await VerifyDirectoryAsync(directory, identity, snapshotId, cancellationToken);
    }

    public async Task<GameSaveRestorePreview> PreviewRestoreAsync(long gameId, string snapshotId,
        CancellationToken cancellationToken = default)
    {
        var identity = await store.GetSaveGameIdentityAsync(gameId, cancellationToken);
        EnsureNoPendingRestore(identity);
        var assessment = await BuildRestoreAssessmentAsync(gameId, identity, snapshotId, cancellationToken);
        var reviewId = Guid.NewGuid().ToString("N");
        var plan = new RestorePlan(gameId, identity, snapshotId, assessment.Baselines, DateTimeOffset.UtcNow);
        _restorePlans[reviewId] = plan;
        if (_restorePlans.Count > 64)
        {
            foreach (var old in _restorePlans.Where(entry => entry.Key != reviewId)
                         .OrderBy(entry => entry.Value.CreatedAtUtc).Take(_restorePlans.Count - 64))
                _restorePlans.TryRemove(old.Key, out _);
        }
        return new GameSaveRestorePreview(reviewId, snapshotId, assessment.Manifest.CreatedAtUtc, assessment.Changes);
    }

    public async Task<GameSaveRestoreResult> RestoreAsync(GameSaveRestorePreview reviewed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (!_restorePlans.TryRemove(reviewed.ReviewId, out var plan)
            || !string.Equals(plan.SnapshotId, reviewed.SnapshotId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Review the selected snapshot again before restoring it.");
        var identity = await store.GetSaveGameIdentityAsync(plan.GameId, cancellationToken);
        if (!string.Equals(identity, plan.GameIdentity, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected game changed after the restore preview.");
        EnsureNoPendingRestore(identity);
        EnsureGameInactive(plan.GameId);
        var beforeRecovery = await BuildRestoreAssessmentAsync(plan.GameId, identity, plan.SnapshotId, cancellationToken);
        EnsureReviewUnchanged(plan.Baselines, beforeRecovery.Baselines);

        var recovery = await CreateSnapshotCoreAsync(plan.GameId, potentiallyInconsistent: false,
            isRecoveryCopy: true, protectedSnapshotId: plan.SnapshotId, cancellationToken);
        var gate = Gates.GetOrAdd(Path.Combine(SnapshotsRoot, identity), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            EnsureGameInactive(plan.GameId);
            EnsureNoPendingRestore(identity);
            var current = await BuildRestoreAssessmentAsync(plan.GameId, identity, plan.SnapshotId, cancellationToken);
            EnsureReviewUnchanged(plan.Baselines, current.Baselines);
            EnsureGameInactive(plan.GameId);
            if (!await VerifyAsync(plan.GameId, recovery.SnapshotId, cancellationToken)
                || !recovery.IsRecoveryCopy)
                throw new InvalidDataException("The recovery copy failed its integrity check.");

            var changedKeys = current.Baselines.Where(baseline => baseline.Kind != GameSaveRestoreChangeKind.Unchanged)
                .Select(baseline => ManifestKey(baseline.TargetId, baseline.RelativePath))
                .ToHashSet(FileSystemPaths.Comparer);
            var changed = current.Manifest.Files.Where(file => changedKeys.Contains(ManifestKey(file.TargetId, file.RelativePath))).ToArray();
            var added = current.Baselines.Count(item => item.Kind == GameSaveRestoreChangeKind.Added);
            var replaced = current.Baselines.Count(item => item.Kind == GameSaveRestoreChangeKind.Replaced);
            if (changed.Length == 0)
                return new GameSaveRestoreResult(plan.SnapshotId, recovery.SnapshotId, 0, 0, 0);

            var targets = current.Targets.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            var journal = new RestoreJournal(1, Guid.NewGuid().ToString("N"), identity, plan.SnapshotId,
                recovery.SnapshotId, DateTimeOffset.UtcNow,
                targets.Select(item => new RestoreJournalTarget(item.Key, item.Value)).ToArray(),
                changed.Select(file => new RestoreJournalFile(file.TargetId, file.RelativePath)).ToArray());
            var gameRoot = PrepareGameRoot(identity);
            var journalPath = RestoreJournalPath(gameRoot);
            await WriteJournalAsync(journalPath, journal, cancellationToken);
            try
            {
                var manifest = await ReadManifestAsync(SnapshotDirectory(identity, plan.SnapshotId), identity,
                    plan.SnapshotId, cancellationToken);
                var filesByPath = manifest.Files.ToDictionary(file => ManifestKey(file.TargetId, file.RelativePath), FileSystemPaths.Comparer);
                foreach (var file in changed)
                {
                    EnsureGameInactive(plan.GameId);
                    var snapshotFile = filesByPath[ManifestKey(file.TargetId, file.RelativePath)];
                    await RestoreFileAsync(SnapshotDirectory(identity, plan.SnapshotId), snapshotFile,
                        current.Targets[file.TargetId], cancellationToken);
                }
                EnsureGameInactive(plan.GameId);
                File.Delete(journalPath);
            }
            catch
            {
                if (!isGameActive(plan.GameId))
                {
                    try
                    {
                        await RollBackRestoreAsync(plan.GameId, identity, journal, CancellationToken.None);
                        if (File.Exists(journalPath)) File.Delete(journalPath);
                    }
                    catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("GameSaveSnapshotService", "GameSaveSnapshotService suppressed exception", diagnosticError); }
                }
                throw;
            }
            return new GameSaveRestoreResult(plan.SnapshotId, recovery.SnapshotId, changed.Length, added, replaced);
        }
        finally { gate.Release(); }
    }

    public async Task<GameSaveRecoveryPreview?> GetRecoveryPreviewAsync(long gameId,
        CancellationToken cancellationToken = default)
    {
        var identity = await store.GetSaveGameIdentityAsync(gameId, cancellationToken);
        var gameRoot = Path.Combine(SnapshotsRoot, identity);
        var journal = await ReadJournalAsync(gameRoot, identity, cancellationToken);
        if (journal is null) return null;
        return await BuildRecoveryPreviewAsync(gameId, identity, journal, cancellationToken);
    }

    public async Task RecoverInterruptedRestoreAsync(long gameId, GameSaveRecoveryPreview reviewed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        var identity = await store.GetSaveGameIdentityAsync(gameId, cancellationToken);
        var gate = Gates.GetOrAdd(Path.Combine(SnapshotsRoot, identity), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            EnsureGameInactive(gameId);
            var gameRoot = Path.Combine(SnapshotsRoot, identity);
            var journal = await ReadJournalAsync(gameRoot, identity, cancellationToken)
                ?? throw new InvalidOperationException("There is no interrupted restore to recover.");
            if (!string.Equals(journal.RestoreId, reviewed.RestoreId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(journal.RecoverySnapshotId, reviewed.RecoverySnapshotId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The recovery state changed. Review it again before recovering.");
            var current = await BuildRecoveryPreviewAsync(gameId, identity, journal, cancellationToken);
            if (!current.Changes.SequenceEqual(reviewed.Changes))
                throw new InvalidOperationException("Save files changed after the recovery preview. Review the current state again.");
            await RollBackRestoreAsync(gameId, identity, journal, cancellationToken);
            var journalPath = RestoreJournalPath(gameRoot);
            if (File.Exists(journalPath)) File.Delete(journalPath);
        }
        finally { gate.Release(); }
    }

    private async Task<RestoreAssessment> BuildRestoreAssessmentAsync(long gameId, string identity,
        string snapshotId, CancellationToken cancellationToken)
    {
        var directory = SnapshotDirectory(identity, snapshotId);
        if (!await VerifyDirectoryAsync(directory, identity, snapshotId, cancellationToken))
            throw new InvalidDataException("The selected save snapshot is incomplete or corrupt.");
        var manifest = await ReadManifestAsync(directory, identity, snapshotId, cancellationToken);
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in await store.GetGameSaveTargetsAsync(gameId, cancellationToken))
        {
            var root = SavePathSafety.NormalizeExistingDirectory(target.RootPath, DataRoot);
            if (!Guid.TryParseExact(target.Id, "N", out _) || !targets.TryAdd(target.Id, root))
                throw new InvalidDataException("The configured save folders are invalid.");
        }
        var changes = new List<GameSaveRestoreChange>(manifest.Files.Count);
        var baselines = new List<RestoreBaseline>(manifest.Files.Count);
        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!targets.TryGetValue(file.TargetId, out var root))
                throw new InvalidOperationException("A save folder from this snapshot is no longer configured. Add it again before restoring.");
            var destination = SavePathSafety.GetSafeChildPath(root, file.RelativePath);
            SavePathSafety.EnsureNoReparsePoints(destination);
            if (Directory.Exists(destination)) throw new IOException("A save file destination is currently a folder.");
            long? currentBytes = null;
            string? currentHash = null;
            var kind = GameSaveRestoreChangeKind.Added;
            if (File.Exists(destination))
            {
                var info = new FileInfo(destination);
                currentBytes = info.Length;
                currentHash = await HashFileAsync(destination, cancellationToken);
                kind = string.Equals(currentHash, file.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? GameSaveRestoreChangeKind.Unchanged : GameSaveRestoreChangeKind.Replaced;
            }
            var change = new GameSaveRestoreChange(file.TargetId, file.RelativePath, kind, file.Length, currentBytes);
            changes.Add(change);
            baselines.Add(new RestoreBaseline(file.TargetId, file.RelativePath, destination, kind, currentBytes, currentHash));
        }
        return new RestoreAssessment(manifest, targets, changes, baselines);
    }

    private async Task<GameSaveRecoveryPreview> BuildRecoveryPreviewAsync(long gameId, string identity,
        RestoreJournal journal, CancellationToken cancellationToken)
    {
        ValidateJournal(journal, identity);
        var currentTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in await store.GetGameSaveTargetsAsync(gameId, cancellationToken))
            currentTargets.Add(target.Id, SavePathSafety.NormalizeExistingDirectory(target.RootPath, DataRoot));
        foreach (var target in journal.Targets)
        {
            if (!currentTargets.TryGetValue(target.TargetId, out var currentPath)
                || !string.Equals(currentPath, target.RootPath, FileSystemPaths.Comparison))
                throw new InvalidOperationException("A save folder changed during the interrupted restore. Restore the folder configuration before recovery.");
        }
        var recoveryDirectory = SnapshotDirectory(identity, journal.RecoverySnapshotId);
        if (!await VerifyDirectoryAsync(recoveryDirectory, identity, journal.RecoverySnapshotId, cancellationToken))
            throw new InvalidDataException("The recovery copy is incomplete or corrupt.");
        var recovery = await ReadManifestAsync(recoveryDirectory, identity, journal.RecoverySnapshotId, cancellationToken);
        if (!recovery.IsRecoveryCopy) throw new InvalidDataException("The recovery snapshot is not marked as a recovery copy.");
        var recoveryFiles = recovery.Files.ToDictionary(file => ManifestKey(file.TargetId, file.RelativePath), FileSystemPaths.Comparer);
        var changes = new List<GameSaveRestoreChange>(journal.Files.Count);
        foreach (var file in journal.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!currentTargets.TryGetValue(file.TargetId, out var root)) throw new InvalidDataException("The recovery target is missing.");
            var destination = SavePathSafety.GetSafeChildPath(root, file.RelativePath);
            SavePathSafety.EnsureNoReparsePoints(destination);
            if (Directory.Exists(destination)) throw new IOException("A save file destination is currently a folder.");
            var hasOriginal = recoveryFiles.TryGetValue(ManifestKey(file.TargetId, file.RelativePath), out var original);
            var exists = File.Exists(destination);
            long? currentBytes = exists ? new FileInfo(destination).Length : null;
            GameSaveRestoreChangeKind kind;
            if (hasOriginal)
            {
                var matches = exists && string.Equals(await HashFileAsync(destination, cancellationToken), original!.Sha256, StringComparison.OrdinalIgnoreCase);
                kind = matches ? GameSaveRestoreChangeKind.Unchanged : GameSaveRestoreChangeKind.RestoreOriginal;
                changes.Add(new GameSaveRestoreChange(file.TargetId, file.RelativePath, kind, original!.Length, currentBytes));
            }
            else
            {
                kind = exists ? GameSaveRestoreChangeKind.RemoveCreated : GameSaveRestoreChangeKind.Unchanged;
                changes.Add(new GameSaveRestoreChange(file.TargetId, file.RelativePath, kind, 0, currentBytes));
            }
        }
        return new GameSaveRecoveryPreview(journal.RestoreId, journal.RecoverySnapshotId, journal.StartedAtUtc, changes);
    }

    private async Task RollBackRestoreAsync(long gameId, string identity, RestoreJournal journal, CancellationToken ct)
    {
        ValidateJournal(journal, identity);
        EnsureGameInactive(gameId);
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in await store.GetGameSaveTargetsAsync(gameId, ct))
            targets.Add(target.Id, SavePathSafety.NormalizeExistingDirectory(target.RootPath, DataRoot));
        foreach (var target in journal.Targets)
            if (!targets.TryGetValue(target.TargetId, out var path) || !string.Equals(path, target.RootPath, FileSystemPaths.Comparison))
                throw new InvalidOperationException("A save folder changed during the interrupted restore. Recovery stopped without writing files.");
        var recoveryDirectory = SnapshotDirectory(identity, journal.RecoverySnapshotId);
        if (!await VerifyDirectoryAsync(recoveryDirectory, identity, journal.RecoverySnapshotId, ct))
            throw new InvalidDataException("The recovery copy is incomplete or corrupt.");
        var recovery = await ReadManifestAsync(recoveryDirectory, identity, journal.RecoverySnapshotId, ct);
        if (!recovery.IsRecoveryCopy) throw new InvalidDataException("The recovery snapshot is not marked as a recovery copy.");
        var recoveryFiles = recovery.Files.ToDictionary(file => ManifestKey(file.TargetId, file.RelativePath), FileSystemPaths.Comparer);
        foreach (var file in journal.Files)
        {
            ct.ThrowIfCancellationRequested();
            EnsureGameInactive(gameId);
            var destination = SavePathSafety.GetSafeChildPath(targets[file.TargetId], file.RelativePath);
            if (recoveryFiles.TryGetValue(ManifestKey(file.TargetId, file.RelativePath), out var original))
                await RestoreFileAsync(recoveryDirectory, original, targets[file.TargetId], ct);
            else
            {
                SavePathSafety.EnsureNoReparsePoints(destination);
                if (Directory.Exists(destination)) throw new IOException("A save file destination is currently a folder.");
                if (File.Exists(destination)) File.Delete(destination);
            }
        }
    }

    private static async Task RestoreFileAsync(string snapshotDirectory, GameSaveSnapshotFile file,
        string targetRoot, CancellationToken ct)
    {
        var source = SavePathSafety.GetSafeChildPath(Path.Combine(snapshotDirectory, "files", file.TargetId), file.RelativePath);
        SavePathSafety.EnsureNoReparsePoints(source);
        var destination = SavePathSafety.GetSafeChildPath(targetRoot, file.RelativePath);
        var parent = Path.GetDirectoryName(destination) ?? throw new InvalidDataException("A save destination has no parent folder.");
        SavePathSafety.CreateDirectoriesWithoutReparsePoints(targetRoot, parent);
        SavePathSafety.EnsureNoReparsePoints(destination);
        var temporary = Path.Combine(parent, ".launchless-restore-" + Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[64 * 1024];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, ct)) > 0)
                {
                    total += count;
                    if (total > file.Length) throw new InvalidDataException("A save snapshot file exceeded its manifest size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                await output.FlushAsync(ct);
                output.Flush(flushToDisk: true);
                var actual = Convert.ToHexString(hash.GetHashAndReset());
                if (total != file.Length || !string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A save snapshot file failed its integrity check.");
            }
            File.SetLastWriteTimeUtc(temporary, file.ModifiedAtUtc.UtcDateTime);
            SavePathSafety.EnsureNoReparsePoints(parent);
            SavePathSafety.EnsureNoReparsePoints(destination);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task WriteJournalAsync(string path, RestoreJournal journal, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(path) ?? throw new InvalidDataException("The restore journal has no parent directory.");
        SavePathSafety.EnsureNoReparsePoints(parent);
        if (File.Exists(path)) throw new InvalidOperationException("A previous restore needs recovery before another restore can start.");
        var pending = Path.Combine(parent, "restore-journal-" + Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                32 * 1024, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, journal, JsonOptions, ct);
                if (stream.Length > MaximumManifestBytes) throw new InvalidDataException("The restore journal is too large.");
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, path);
        }
        finally
        {
            try { if (File.Exists(pending)) File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<RestoreJournal?> ReadJournalAsync(string gameRoot, string identity, CancellationToken ct)
    {
        if (!Directory.Exists(gameRoot)) return null;
        SavePathSafety.EnsureNoReparsePoints(gameRoot);
        var path = RestoreJournalPath(gameRoot);
        SavePathSafety.EnsureNoReparsePoints(path);
        if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        if (info.Length is <= 0 or > MaximumManifestBytes) throw new InvalidDataException("The restore journal is invalid.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            32 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var journal = await JsonSerializer.DeserializeAsync<RestoreJournal>(stream, cancellationToken: ct)
            ?? throw new InvalidDataException("The restore journal is invalid.");
        ValidateJournal(journal, identity);
        return journal;
    }

    private static void ValidateJournal(RestoreJournal journal, string identity)
    {
        if (journal.FormatVersion != 1 || !Guid.TryParseExact(journal.RestoreId, "N", out _)
            || !string.Equals(journal.GameIdentity, identity, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(journal.SnapshotId, "N", out _) || !Guid.TryParseExact(journal.RecoverySnapshotId, "N", out _)
            || journal.Targets is null || journal.Targets.Count is 0 or > 100
            || journal.Files is null || journal.Files.Count is 0 or > MaximumFiles)
            throw new InvalidDataException("The restore journal is invalid.");
        var targetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in journal.Targets)
            if (!Guid.TryParseExact(target.TargetId, "N", out _) || !targetIds.Add(target.TargetId)
                || !Path.IsPathFullyQualified(target.RootPath)) throw new InvalidDataException("The restore journal has an invalid target.");
        var fileKeys = new HashSet<string>(FileSystemPaths.Comparer);
        foreach (var file in journal.Files)
        {
            if (!targetIds.Contains(file.TargetId) || !fileKeys.Add(ManifestKey(file.TargetId, file.RelativePath)))
                throw new InvalidDataException("The restore journal has an invalid file entry.");
            _ = SavePathSafety.GetSafeChildPath(journal.Targets.Single(target => string.Equals(target.TargetId, file.TargetId, StringComparison.OrdinalIgnoreCase)).RootPath,
                file.RelativePath);
        }
    }

    private static string RestoreJournalPath(string gameRoot) => Path.Combine(gameRoot, "restore-journal.json");

    private void EnsureNoPendingRestore(string identity)
    {
        var path = RestoreJournalPath(Path.Combine(SnapshotsRoot, identity));
        SavePathSafety.EnsureNoReparsePoints(path);
        if (File.Exists(path)) throw new InvalidOperationException("An interrupted restore must be reviewed and recovered first.");
    }

    private void EnsureGameInactive(long gameId)
    {
        if (isGameActive(gameId)) throw new InvalidOperationException("Close the game before backing up or restoring its saves.");
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        SavePathSafety.EnsureNoReparsePoints(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private static void EnsureReviewUnchanged(IReadOnlyList<RestoreBaseline> reviewed, IReadOnlyList<RestoreBaseline> current)
    {
        if (reviewed.Count != current.Count) throw new InvalidOperationException("Save files changed after the restore preview. Review the current state again.");
        for (var index = 0; index < reviewed.Count; index++)
        {
            var left = reviewed[index];
            var right = current[index];
            if (!string.Equals(left.TargetId, right.TargetId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(left.RelativePath, right.RelativePath, FileSystemPaths.Comparison)
                || left.Kind != right.Kind || left.CurrentBytes != right.CurrentBytes
                || !string.Equals(left.CurrentHash, right.CurrentHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Save files changed after the restore preview. Review the current state again.");
        }
    }

    private static string ManifestKey(string targetId, string relativePath) => targetId + "\0" + relativePath.Replace('/', '\\');

    private sealed record RestorePlan(long GameId, string GameIdentity, string SnapshotId, IReadOnlyList<RestoreBaseline> Baselines, DateTimeOffset CreatedAtUtc);
    private sealed record RestoreBaseline(string TargetId, string RelativePath, string DestinationPath,
        GameSaveRestoreChangeKind Kind, long? CurrentBytes, string? CurrentHash);
    private sealed record RestoreAssessment(GameSaveSnapshotManifest Manifest, Dictionary<string, string> Targets,
        IReadOnlyList<GameSaveRestoreChange> Changes, IReadOnlyList<RestoreBaseline> Baselines);
    private sealed record RestoreJournal(int FormatVersion, string RestoreId, string GameIdentity, string SnapshotId,
        string RecoverySnapshotId, DateTimeOffset StartedAtUtc, IReadOnlyList<RestoreJournalTarget> Targets,
        IReadOnlyList<RestoreJournalFile> Files);
    private sealed record RestoreJournalTarget(string TargetId, string RootPath);
    private sealed record RestoreJournalFile(string TargetId, string RelativePath);

    private string PrepareGameRoot(string identity)
    {
        SavePathSafety.EnsureNoReparsePoints(DataRoot);
        SavePathSafety.CreateDirectoriesWithoutReparsePoints(DataRoot, SnapshotsRoot);
        var gameRoot = Path.Combine(SnapshotsRoot, identity);
        SavePathSafety.CreateDirectoriesWithoutReparsePoints(SnapshotsRoot, gameRoot);
        return gameRoot;
    }

    private string SnapshotDirectory(string identity, string snapshotId)
    {
        if (!Guid.TryParseExact(identity, "N", out _) || !Guid.TryParseExact(snapshotId, "N", out _))
            throw new ArgumentException("Invalid snapshot identity.");
        var root = Path.Combine(SnapshotsRoot, identity);
        var path = Path.Combine(root, "snapshot-" + snapshotId);
        if (!SavePathSafety.IsWithin(path, root)) throw new InvalidDataException("Invalid snapshot path.");
        SavePathSafety.EnsureNoReparsePoints(path);
        return path;
    }

    private async Task<(long Length, string Hash)> CopyAndHashAsync(string source, string destination, long limit, CancellationToken ct)
    {
        SavePathSafety.EnsureNoReparsePoints(source);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = SnapshotFileStreamFactory(destination);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            total += count;
            if (total > limit) throw new InvalidDataException("The save exceeds the snapshot size limit.");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        await output.FlushAsync(ct);
        output.Flush(flushToDisk: true);
        return (total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static async Task WriteManifestAsync(string directory, GameSaveSnapshotManifest manifest, CancellationToken ct)
    {
        var path = Path.Combine(directory, "manifest.json");
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.Asynchronous);
        await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, ct);
        if (stream.Length > MaximumManifestBytes) throw new InvalidDataException("Snapshot manifest is too large.");
        await stream.FlushAsync(ct);
        stream.Flush(flushToDisk: true);
    }

    private static async Task<GameSaveSnapshotManifest> ReadManifestAsync(string directory, string identity, string snapshotId, CancellationToken ct)
    {
        SavePathSafety.EnsureNoReparsePoints(directory);
        var path = Path.Combine(directory, "manifest.json");
        SavePathSafety.EnsureNoReparsePoints(path);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > MaximumManifestBytes) throw new InvalidDataException("Snapshot manifest is missing or too large.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, FileOptions.Asynchronous);
        var manifest = await JsonSerializer.DeserializeAsync<GameSaveSnapshotManifest>(stream, cancellationToken: ct)
            ?? throw new InvalidDataException("Snapshot manifest is invalid.");
        if (manifest.FormatVersion != 1 || !string.Equals(manifest.GameIdentity, identity, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(manifest.SnapshotId, snapshotId, StringComparison.OrdinalIgnoreCase)
            || manifest.Files is null || manifest.Files.Count > MaximumFiles
            || (manifest.Files.Count == 0 && !manifest.IsRecoveryCopy))
            throw new InvalidDataException("Snapshot identity or file list is invalid.");
        long total = 0;
        var paths = new HashSet<string>(FileSystemPaths.Comparer);
        foreach (var file in manifest.Files)
        {
            if (file is null || !Guid.TryParseExact(file.TargetId, "N", out _) || file.Length < 0
                || file.Sha256 is null || file.Sha256.Length != 64 || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Snapshot file metadata is invalid.");
            var fileRoot = Path.Combine(directory, "files", file.TargetId);
            var pathInSnapshot = SavePathSafety.GetSafeChildPath(fileRoot, file.RelativePath);
            if (!paths.Add(pathInSnapshot) || file.Length > MaximumBytes - total) throw new InvalidDataException("Snapshot file list is invalid.");
            total += file.Length;
        }
        return manifest;
    }

    private static bool SnapshotFilePresent(string directory, GameSaveSnapshotFile file)
    {
        var path = SavePathSafety.GetSafeChildPath(Path.Combine(directory, "files", file.TargetId), file.RelativePath);
        SavePathSafety.EnsureNoReparsePoints(path);
        var info = new FileInfo(path);
        return info.Exists && info.Length == file.Length;
    }

    private static async Task<bool> VerifyDirectoryAsync(string directory, string identity, string snapshotId, CancellationToken ct)
    {
        try
        {
            var manifest = await ReadManifestAsync(directory, identity, snapshotId, ct);
            foreach (var file in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                var path = SavePathSafety.GetSafeChildPath(Path.Combine(directory, "files", file.TargetId), file.RelativePath);
                if (!SnapshotFilePresent(directory, file)) return false;
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
                if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException) { return false; }
    }

    private static async Task ApplyRetentionAsync(string gameRoot, string identity, string protectedSnapshotId,
        string? additionallyProtectedSnapshotId, int retention, CancellationToken ct)
    {
        var complete = new List<(string Path, DateTimeOffset Created)>();
        foreach (var directory in Directory.EnumerateDirectories(gameRoot, "snapshot-*", SearchOption.TopDirectoryOnly))
        {
            var id = Path.GetFileName(directory)["snapshot-".Length..];
            if (!Guid.TryParseExact(id, "N", out _) || string.Equals(id, protectedSnapshotId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, additionallyProtectedSnapshotId, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var manifest = await ReadManifestAsync(directory, identity, id, ct);
                if (!manifest.IsRecoveryCopy && manifest.Files.All(file => SnapshotFilePresent(directory, file)))
                    complete.Add((directory, manifest.CreatedAtUtc));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException) { }
        }
        foreach (var old in complete.OrderByDescending(item => item.Created).Skip(Math.Max(0, retention - 1)))
        {
            ct.ThrowIfCancellationRequested();
            TryDeleteManagedDirectory(gameRoot, old.Path, "snapshot-");
        }
    }

    private static async Task ApplyRecoveryRetentionAsync(string gameRoot, string identity, string protectedSnapshotId,
        CancellationToken ct)
    {
        var complete = new List<(string Path, DateTimeOffset Created)>();
        foreach (var directory in Directory.EnumerateDirectories(gameRoot, "snapshot-*", SearchOption.TopDirectoryOnly))
        {
            var id = Path.GetFileName(directory)["snapshot-".Length..];
            if (!Guid.TryParseExact(id, "N", out _) || string.Equals(id, protectedSnapshotId, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var manifest = await ReadManifestAsync(directory, identity, id, ct);
                if (manifest.IsRecoveryCopy && manifest.Files.All(file => SnapshotFilePresent(directory, file)))
                    complete.Add((directory, manifest.CreatedAtUtc));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException) { }
        }
        foreach (var old in complete.OrderByDescending(item => item.Created).Skip(MaximumRecoveryCopies - 1))
        {
            ct.ThrowIfCancellationRequested();
            TryDeleteManagedDirectory(gameRoot, old.Path, "snapshot-");
        }
    }

    private static void ReconcilePendingStages(string gameRoot)
    {
        foreach (var staging in Directory.EnumerateDirectories(gameRoot, ".pending-*", SearchOption.TopDirectoryOnly))
            TryDeleteManagedDirectory(gameRoot, staging, ".pending-");
    }

    private static void TryDeleteManagedDirectory(string parent, string path, string prefix)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var fullParent = Path.GetFullPath(parent);
            if (!string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(fullParent), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(full).StartsWith(prefix, StringComparison.Ordinal)
                || !Directory.Exists(full)) return;
            DeleteTreeWithoutLinks(full);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static void DeleteTreeWithoutLinks(string directory)
    {
        SavePathSafety.EnsureNoReparsePoints(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("A managed folder contains a link.");
            if ((attributes & FileAttributes.Directory) != 0) DeleteTreeWithoutLinks(entry);
            else File.Delete(entry);
        }
        Directory.Delete(directory);
    }
}
