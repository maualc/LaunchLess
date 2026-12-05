using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

/// <summary>
/// Coordinates Heroic-style Epic/GOG cloud saves and 100% local folder/USB save sync.
/// Enforces mandatory local recovery snapshots via GameSaveSnapshotService before any download/overwrite.
/// </summary>
public sealed class CloudSaveSyncCoordinator
{
    private readonly LibraryStore _store;
    private readonly GameSaveSnapshotService _snapshots;
    private readonly Func<long, bool> _isGameActive;
    private readonly Dictionary<CloudSaveProviderKind, ICloudSaveBackend> _backends;
    private readonly bool _useLinuxPaths;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gameGates = new();
    private string DataRoot => Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;

    private SemaphoreSlim GateFor(long gameId) => _gameGates.GetOrAdd(gameId, _ => new SemaphoreSlim(1, 1));

    internal CloudSaveSyncCoordinator(
        LibraryStore store,
        GameSaveSnapshotService snapshots,
        Func<long, bool> isGameActive,
        IEnumerable<ICloudSaveBackend> backends,
        bool useLinuxPaths = false)
    {
        _store = store;
        _snapshots = snapshots;
        _isGameActive = isGameActive;
        _useLinuxPaths = useLinuxPaths;
        _backends = backends.Append(new LocalFolderSaveSyncBackend()).ToDictionary(backend => backend.Provider);
    }

    public async Task<GameCloudSaveConfig> GetConfigAsync(long gameId, CancellationToken ct = default)
    {
        if (!_useLinuxPaths) return await _store.GetGameCloudSaveConfigAsync(gameId, ct);
        var key = "linux.saves.cloud." + await _store.GetSaveGameIdentityAsync(gameId, ct);
        var json = await _store.GetPreferenceAsync(key, ct);
        return json is null ? new(gameId) : JsonSerializer.Deserialize<GameCloudSaveConfig>(json) is { } config
            ? config with { GameId = gameId } : new(gameId);
    }

    public async Task SaveConfigAsync(GameCloudSaveConfig config, CancellationToken ct = default)
    {
        if (!_useLinuxPaths)
        {
            await _store.SaveGameCloudSaveConfigAsync(config, ct);
            return;
        }
        var key = "linux.saves.cloud." + await _store.GetSaveGameIdentityAsync(config.GameId, ct);
        await _store.SetPreferenceAsync(key, JsonSerializer.Serialize(config), ct);
    }

    public Task<IReadOnlyList<GameCloudSaveHistoryEntry>> GetHistoryAsync(long gameId, int limit = 20, CancellationToken ct = default) =>
        _store.GetGameCloudSaveHistoryAsync(gameId, limit, ct);

    public async Task<CloudSaveComparison> InspectAsync(Game game, GameCopy? preferredCopy = null, CancellationToken ct = default)
    {
        var config = await GetConfigAsync(game.Id, ct);
        if (config.Provider == CloudSaveProviderKind.None || !_backends.TryGetValue(config.Provider, out var backend))
        {
            return new CloudSaveComparison(
                CloudSaveProviderKind.None,
                CloudSaveComparisonState.NotConfigured,
                SaveFolderFingerprint.Empty.ToSummary(""),
                SaveFolderFingerprint.Empty.ToSummary(""),
                Array.Empty<string>(),
                LocalizationService.TranslateKey("CloudSaveDisabledSummary"));
        }

        var context = await BuildContextAsync(game, preferredCopy, config, ct);
        return await backend.InspectAsync(context, ct);
    }

    public async Task<CloudSaveSyncResult> SyncWithResolutionAsync(
        Game game,
        CloudSaveResolution resolution,
        GameCopy? preferredCopy = null,
        string actionName = "ManualSync",
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        if (_isGameActive(game.Id))
            throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));

        var gate = GateFor(game.Id);
        await gate.WaitAsync(ct);
        try
        {
            var config = await GetConfigAsync(game.Id, ct);
            if (config.Provider == CloudSaveProviderKind.None || !_backends.TryGetValue(config.Provider, out var backend))
            {
                return new CloudSaveSyncResult(false, CloudSaveComparisonState.NotConfigured, "None", null,
                    LocalizationService.TranslateKey("CloudSaveDisabledSummary"), now);
            }

            var context = await BuildContextAsync(game, preferredCopy, config, ct);
            if (resolution != CloudSaveResolution.Skip && string.IsNullOrWhiteSpace(context.LocalSaveDirectory))
            {
                return new CloudSaveSyncResult(false, CloudSaveComparisonState.NotConfigured, "None", null,
                    LocalizationService.TranslateKey("CloudSaveNoLocalFolder"), now);
            }

            if (resolution == CloudSaveResolution.KeepLocalUpload)
            {
                var pendingRecovery = await _snapshots.GetRecoveryPreviewAsync(game.Id, ct);
                if (pendingRecovery is not null)
                    throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveRecoverPrevious"));
            }

            string? preSyncSnapshotId = null;

            // Mandatory recovery snapshot BEFORE any download/overwrite so local saves can never be lost.
            if (resolution == CloudSaveResolution.UseRemoteDownload)
            {
                preSyncSnapshotId = await CreateMandatoryPreSyncSnapshotAsync(game.Id, context.LocalSaveDirectory, ct);
            }

            var result = await backend.SyncAsync(context, resolution, preSyncSnapshotId, ct);

            var updatedConfig = config with
            {
                LastSyncedAtUtc = result.Succeeded && resolution != CloudSaveResolution.Skip
                    ? result.CompletedAtUtc
                    : config.LastSyncedAtUtc,
                LastRemoteTimestampUnix = result.UpdatedRemoteTimestampUnix ?? config.LastRemoteTimestampUnix,
                LastBaseManifestHash = result.UpdatedBaseManifestHash ?? config.LastBaseManifestHash,
                LastSyncState = result.FinalState.ToString(),
                LastSyncSummary = result.Summary
            };
            await SaveConfigAsync(updatedConfig, ct);
            await _store.AddGameCloudSaveHistoryAsync(new GameCloudSaveHistoryEntry(
                Guid.NewGuid().ToString("N"),
                game.Id,
                result.CompletedAtUtc,
                config.Provider,
                actionName,
                result.Direction,
                result.Succeeded ? result.FinalState.ToString() : "Failed",
                result.PreSyncSnapshotId,
                result.Summary), ct);

            return result;
        }
        finally { gate.Release(); }
    }

    public async Task<CloudSaveSyncResult?> RunAutomaticBeforeLaunchAsync(
        Game game,
        GameCopy? preferredCopy,
        Func<Game, CloudSaveComparison, Task<CloudSaveResolution>>? resolveConflictAsync = null,
        CancellationToken ct = default)
    {
        var config = await GetConfigAsync(game.Id, ct);
        if (config.Provider == CloudSaveProviderKind.None || !config.AutoSyncBeforeLaunch) return null;
        if (_isGameActive(game.Id)) return null;

        try
        {
            var comparison = await InspectAsync(game, preferredCopy, ct);
            if (comparison.State is CloudSaveComparisonState.UpToDate or CloudSaveComparisonState.NotConfigured or CloudSaveComparisonState.Unavailable)
                return new CloudSaveSyncResult(comparison.State == CloudSaveComparisonState.UpToDate, comparison.State, "None", null, comparison.Summary, DateTimeOffset.UtcNow);

            CloudSaveResolution resolution;
            if (comparison.State == CloudSaveComparisonState.Conflict)
            {
                resolution = resolveConflictAsync is not null
                    ? await resolveConflictAsync(game, comparison)
                    : CloudSaveResolution.Skip;
            }
            else if (comparison.State == CloudSaveComparisonState.DownloadNeeded)
            {
                resolution = CloudSaveResolution.UseRemoteDownload;
            }
            else
            {
                resolution = CloudSaveResolution.KeepLocalUpload;
            }

            return await SyncWithResolutionAsync(game, resolution, preferredCopy, "AutoPreLaunch", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("CloudSaveSync", $"Auto pre-launch sync skipped for game {game.Id}", error);
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable, "None", null, error.Message, DateTimeOffset.UtcNow);
        }
    }

    public async Task<CloudSaveSyncResult?> RunAutomaticAfterSessionAsync(Game game, CancellationToken ct = default)
    {
        var config = await GetConfigAsync(game.Id, ct);
        if (config.Provider == CloudSaveProviderKind.None || !config.AutoSyncAfterExit) return null;
        if (_isGameActive(game.Id)) return null;

        try
        {
            var comparison = await InspectAsync(game, null, ct);
            if (comparison.State == CloudSaveComparisonState.UploadNeeded)
                return await SyncWithResolutionAsync(game, CloudSaveResolution.KeepLocalUpload, null, "AutoPostExit", ct);
            if (comparison.State == CloudSaveComparisonState.UpToDate)
                return new CloudSaveSyncResult(true, CloudSaveComparisonState.UpToDate, "None", null, comparison.Summary, DateTimeOffset.UtcNow);
            if (comparison.State == CloudSaveComparisonState.Conflict)
            {
                await SaveConfigAsync(config with { LastSyncState = "Conflict", LastSyncSummary = comparison.Summary }, ct);
                await _store.AddGameCloudSaveHistoryAsync(new GameCloudSaveHistoryEntry(
                    Guid.NewGuid().ToString("N"), game.Id, DateTimeOffset.UtcNow, config.Provider,
                    "AutoPostExit", "Skipped", "Conflict", null, comparison.Summary), ct);
                return new CloudSaveSyncResult(false, CloudSaveComparisonState.Conflict, "Skipped", null, comparison.Summary, DateTimeOffset.UtcNow);
            }
            return new CloudSaveSyncResult(false, comparison.State, "None", null, comparison.Summary, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("CloudSaveSync", $"Auto post-exit sync skipped for game {game.Id}", error);
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable, "None", null, error.Message, DateTimeOffset.UtcNow);
        }
    }

    public async Task<string> ExportPortableZipAsync(Game game, string destinationZipPath, CancellationToken ct = default)
    {
        if (_isGameActive(game.Id))
            throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));
        var gate = GateFor(game.Id);
        await gate.WaitAsync(ct);
        try
        {
            var pendingRecovery = await _snapshots.GetRecoveryPreviewAsync(game.Id, ct);
            if (pendingRecovery is not null)
                throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveRecoverPrevious"));
            var config = await GetConfigAsync(game.Id, ct);
            var localDir = await ResolveLocalSaveDirectoryAsync(game.Id, config, ct);
            var stableId = await _store.GetSaveGameIdentityAsync(game.Id, ct);
            var hash = await LocalFolderSaveSyncBackend.ExportPortableZipAsync(game, stableId, localDir, destinationZipPath, ct);
            await _store.AddGameCloudSaveHistoryAsync(new GameCloudSaveHistoryEntry(
                Guid.NewGuid().ToString("N"), game.Id, DateTimeOffset.UtcNow, CloudSaveProviderKind.LocalFolder,
                "ExportZip", "Export", "Completed", null,
                LocalizationService.FormatKey("CloudSaveZipExportedSummary", Path.GetFileName(destinationZipPath))), ct);
            return hash;
        }
        finally { gate.Release(); }
    }

    public async Task<(int ImportedFiles, string? RecoverySnapshotId)> ImportPortableZipAsync(Game game, string sourceZipPath, CancellationToken ct = default)
    {
        if (_isGameActive(game.Id))
            throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));
        var gate = GateFor(game.Id);
        await gate.WaitAsync(ct);
        try
        {
            var config = await GetConfigAsync(game.Id, ct);
            var localDir = await ResolveLocalSaveDirectoryAsync(game.Id, config, ct);
            if (string.IsNullOrWhiteSpace(localDir))
                throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveNoLocalFolder"));

            var snapshotId = await CreateMandatoryPreSyncSnapshotAsync(game.Id, localDir, ct);
            var count = await LocalFolderSaveSyncBackend.ImportPortableZipAsync(sourceZipPath, localDir, ct);
            await _store.AddGameCloudSaveHistoryAsync(new GameCloudSaveHistoryEntry(
                Guid.NewGuid().ToString("N"), game.Id, DateTimeOffset.UtcNow, CloudSaveProviderKind.LocalFolder,
                "ImportZip", "Import", "Completed", snapshotId,
                LocalizationService.FormatKey("CloudSaveZipImportedSummary", count, Path.GetFileName(sourceZipPath))), ct);
            return (count, snapshotId);
        }
        finally { gate.Release(); }
    }

    private async Task<string?> CreateMandatoryPreSyncSnapshotAsync(long gameId, string localSaveDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(localSaveDirectory) || !Directory.Exists(localSaveDirectory))
            return null;

        var existingLocalFp = await SaveFolderFingerprinter.ComputeAsync(localSaveDirectory, ct);
        if (existingLocalFp.Files.Count == 0)
            return null; // Fresh empty folder on first download/import — nothing local to overwrite.

        var targets = await _store.GetGameSaveTargetsAsync(gameId, ct);
        var normalizedLocal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localSaveDirectory));
        var isAlreadyTracked = targets.Any(t =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(t.RootPath)), normalizedLocal,
                _useLinuxPaths ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
        if (!isAlreadyTracked)
            await _store.AddGameSaveTargetAsync(gameId, normalizedLocal, ct);

        // If snapshot creation fails for any reason, propagate exception to ABORT the remote overwrite!
        var manifest = await _snapshots.CreateAsync(gameId, potentiallyInconsistent: false, ct);
        return manifest.SnapshotId;
    }

    private async Task<CloudSaveSyncContext> BuildContextAsync(Game game, GameCopy? preferredCopy, GameCloudSaveConfig config, CancellationToken ct)
    {
        var stableId = await _store.GetSaveGameIdentityAsync(game.Id, ct);
        var localDir = await ResolveLocalSaveDirectoryAsync(game.Id, config, ct);
        return new CloudSaveSyncContext(game, preferredCopy, stableId, config, localDir, DataRoot);
    }

    private async Task<string> ResolveLocalSaveDirectoryAsync(long gameId, GameCloudSaveConfig config, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(config.LocalPathOverride))
        {
            var candidate = config.LocalPathOverride.Trim();
            if (!Path.IsPathFullyQualified(candidate))
                throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveNoLocalFolder"));
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            var root = Path.GetPathRoot(full);
            if (string.Equals(full, Path.TrimEndingDirectorySeparator(root ?? ""),
                    _useLinuxPaths ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                || SavePathSafety.IsWithin(full, DataRoot) || (_useLinuxPaths && SavePathSafety.IsWithin(DataRoot, full)))
                throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveNoLocalFolder"));
            if (_useLinuxPaths) SavePathSafety.EnsureNoReparsePoints(full);
            return full;
        }
        var targets = await _store.GetGameSaveTargetsAsync(gameId, ct);
        return targets.FirstOrDefault()?.RootPath ?? "";
    }
}
