using System.Globalization;
using System.IO;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Services.Import;

public enum ImportPlaytimePolicy
{
    OrganizationOnly,
    LocalOrEmptyOnly,
    OverwriteLocal
}

public enum ImportCollisionPolicy
{
    FillEmptyOnly,
    MergeKeepLocal,
    PreferImported
}

public sealed record ImportOptions(
    bool ImportCompletionStatus = true,
    bool ImportTags = true,
    bool ImportCollections = true,
    bool ImportFavoritesAndHidden = true,
    bool ImportNotes = true,
    bool ImportLocalCovers = true,
    ImportPlaytimePolicy PlaytimePolicy = ImportPlaytimePolicy.OrganizationOnly,
    ImportCollisionPolicy CollisionPolicy = ImportCollisionPolicy.FillEmptyOnly,
    IReadOnlyDictionary<string, string>? CustomStatusMappings = null,
    bool CreateRecoveryBackup = true);

public enum ImportItemResolution
{
    NewGame,
    MatchedExisting,
    MergeableDuplicate,
    BrokenPath,
    UnmappedPlugin
}

public sealed record ImportProgress(string Stage, int Processed, int Total);

public sealed record ImportPreviewItem(
    ImportedGameRecord Record,
    ImportItemResolution Resolution,
    long? MatchedGameId,
    long? MatchedCopyId,
    bool HasBrokenPath,
    string DetailText);

public sealed record ImportPreviewReport(
    ImportedLibraryPackage Package,
    IReadOnlyList<ImportPreviewItem> Items,
    int NewCount,
    int MatchedCount,
    int MergeableDuplicatesCount,
    int BrokenPathCount,
    int UnmappedPluginCount,
    int SkippedFieldCount,
    IReadOnlyList<string> Warnings);

public sealed record ImportCommitResult(
    int AddedGames,
    int UpdatedGames,
    int SkippedGames,
    int PlaytimeUpdated,
    string? RollbackBackupPath,
    long ElapsedMs);

/// <summary>
/// Idempotent, single-transaction, automatically reversible library import engine for Playnite, LaunchLess JSON, Heroic, and Lutris.
/// </summary>
public sealed class LibraryImportEngine(LibraryStore store)
{
    public static ImportedLibraryPackage BuildExternalPackage(
        string sourceKind,
        string sourceLabel,
        IEnumerable<ImportedGameRecord> records,
        IReadOnlyList<string>? warnings = null)
    {
        var list = records.ToArray();
        return new ImportedLibraryPackage(
            SourceKind: string.IsNullOrWhiteSpace(sourceKind) ? "External" : sourceKind.Trim(),
            SourceLabel: sourceLabel,
            FormatVersion: "1.0",
            Games: list,
            Warnings: warnings ?? [],
            CustomCompletionStatuses: [],
            UnmappedPluginGamesCount: 0,
            SkippedPluginFieldsTotal: 0);
    }
    public async Task<ImportPreviewReport> AnalyzeAsync(
        ImportedLibraryPackage package,
        ImportOptions options,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(async () =>
        {
            var existingLinks = new Dictionary<string, (long GameId, long? CopyId)>(StringComparer.OrdinalIgnoreCase);
            var existingCopiesByStoreExt = new Dictionary<(string Store, string Ext), (long GameId, long CopyId)>();
            var existingByExecutable = new Dictionary<string, (long GameId, long CopyId)>(LaunchLess.Core.Platform.FileSystemPaths.Comparer);
            var existingByNormalizedTitle = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                await connection.OpenAsync(cancellationToken);

                await using (var linkCmd = connection.CreateCommand())
                {
                    linkCmd.CommandText = "SELECT SourceRecordId, GameId, GameCopyId FROM ExternalImportLinks WHERE SourceKind = $kind;";
                    linkCmd.Parameters.AddWithValue("$kind", package.SourceKind);
                    await using var reader = await linkCmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        existingLinks[reader.GetString(0)] = (reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
                    }
                }

                await using (var copyCmd = connection.CreateCommand())
                {
                    copyCmd.CommandText = "SELECT Id, GameId, Store, ExternalId, LaunchTarget FROM GameCopies;";
                    await using var reader = await copyCmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var copyId = reader.GetInt64(0);
                        var gameId = reader.GetInt64(1);
                        var storeName = reader.GetString(2);
                        var extId = reader.GetString(3);
                        var target = reader.GetString(4);
                        if (!string.IsNullOrWhiteSpace(extId))
                            existingCopiesByStoreExt.TryAdd((storeName.ToLowerInvariant(), extId.ToLowerInvariant()), (gameId, copyId));
                        var normPath = NormalizeLocalPath(target);
                        if (!string.IsNullOrEmpty(normPath))
                            existingByExecutable.TryAdd(normPath, (gameId, copyId));
                    }
                }

                await using (var gameCmd = connection.CreateCommand())
                {
                    gameCmd.CommandText = "SELECT Id, Title FROM Games;";
                    await using var reader = await gameCmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var normTitle = NormalizeExactTitleKey(reader.GetString(1));
                        if (!string.IsNullOrEmpty(normTitle))
                            existingByNormalizedTitle.TryAdd(normTitle, reader.GetInt64(0));
                    }
                }
            }

            var items = new List<ImportPreviewItem>(package.Games.Count);
            var seenTitlesInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var newCount = 0;
            var matchedCount = 0;
            var mergeableCount = 0;
            var brokenCount = 0;
            var unmappedCount = 0;

            for (var i = 0; i < package.Games.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = package.Games[i];
                if (i % 100 == 0) progress?.Report(new ImportProgress("Analyze", i, package.Games.Count));

                var effectiveStatus = options.CustomStatusMappings is not null && !string.IsNullOrWhiteSpace(record.RawCompletionStatusName)
                    ? PlayniteLibraryReader.MapCompletionStatusName(record.RawCompletionStatusName, options.CustomStatusMappings)
                    : record.CompletionStatus;
                var effectiveRecord = record with { CompletionStatus = effectiveStatus };

                long? matchedGameId = null;
                long? matchedCopyId = null;

                if (existingLinks.TryGetValue(record.SourceRecordId, out var linked))
                {
                    matchedGameId = linked.GameId;
                    matchedCopyId = linked.CopyId;
                }
                else if (!string.IsNullOrWhiteSpace(record.ExternalId)
                    && existingCopiesByStoreExt.TryGetValue((record.Store.ToLowerInvariant(), record.ExternalId.ToLowerInvariant()), out var byStore))
                {
                    matchedGameId = byStore.GameId;
                    matchedCopyId = byStore.CopyId;
                }
                else
                {
                    var normTarget = NormalizeLocalPath(record.LaunchTarget);
                    if (!string.IsNullOrEmpty(normTarget) && existingByExecutable.TryGetValue(normTarget, out var byExe))
                    {
                        matchedGameId = byExe.GameId;
                        matchedCopyId = byExe.CopyId;
                    }
                }

                var hasBrokenPath = HasBrokenLocalPath(record);
                if (hasBrokenPath) brokenCount++;

                var titleKey = NormalizeExactTitleKey(record.Title);
                var isMergeableDuplicate = matchedGameId is null
                    && !string.IsNullOrEmpty(titleKey)
                    && (existingByNormalizedTitle.ContainsKey(titleKey) || !seenTitlesInBatch.Add(titleKey));

                ImportItemResolution resolution;
                string detail;
                if (matchedGameId is not null)
                {
                    resolution = ImportItemResolution.MatchedExisting;
                    matchedCount++;
                    detail = LocalizationService.TranslateKey("ImportItemMatchedDetail");
                }
                else if (record.IsUnmappedPlugin)
                {
                    resolution = ImportItemResolution.UnmappedPlugin;
                    unmappedCount++;
                    newCount++;
                    detail = LocalizationService.TranslateKey("ImportItemUnmappedDetail");
                }
                else if (isMergeableDuplicate)
                {
                    resolution = ImportItemResolution.MergeableDuplicate;
                    mergeableCount++;
                    newCount++;
                    detail = LocalizationService.TranslateKey("ImportItemMergeableDetail");
                }
                else if (hasBrokenPath)
                {
                    resolution = ImportItemResolution.BrokenPath;
                    newCount++;
                    detail = LocalizationService.TranslateKey("ImportItemBrokenPathDetail");
                }
                else
                {
                    resolution = ImportItemResolution.NewGame;
                    newCount++;
                    detail = LocalizationService.TranslateKey("ImportItemNewDetail");
                }

                items.Add(new ImportPreviewItem(effectiveRecord, resolution, matchedGameId, matchedCopyId, hasBrokenPath, detail));
            }

            progress?.Report(new ImportProgress("Analyze", package.Games.Count, package.Games.Count));
            return new ImportPreviewReport(
                package,
                items,
                newCount,
                matchedCount,
                mergeableCount,
                brokenCount,
                unmappedCount,
                package.SkippedPluginFieldsTotal,
                package.Warnings);
        }, cancellationToken);
    }

    public async Task<ImportCommitResult> CommitAsync(
        ImportPreviewReport preview,
        ImportOptions options,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        string? rollbackBackupPath = null;
        if (options.CreateRecoveryBackup)
        {
            progress?.Report(new ImportProgress("Backup", 0, preview.Items.Count));
            var backupsDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!, "Backups");
            Directory.CreateDirectory(backupsDir);
            var sourceSlug = preview.Package.SourceKind.ToLowerInvariant();
            rollbackBackupPath = Path.Combine(backupsDir, $"before-import-{sourceSlug}-{DateTime.UtcNow:yyyyMMddHHmmssfff}.llbackup");
            await new LibraryBackupService(store).ExportAsync(rollbackBackupPath, cancellationToken);
        }

        var (added, updated, skipped, playtimeUpdated) = await Task.Run(async () =>
        {
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            var addedGames = 0;
            var updatedGames = 0;
            var skippedGames = 0;
            var playtimeCount = 0;

            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString());
            await connection.OpenAsync(cancellationToken);
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
                await pragma.ExecuteNonQueryAsync(cancellationToken);
            }

            var profileId = await store.GetActiveLocalProfileIdAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                // Preload existing state for active profile & collections to avoid per-row roundtrips.
                var collectionsByName = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                await using (var colRead = connection.CreateCommand())
                {
                    colRead.Transaction = tx;
                    colRead.CommandText = "SELECT Id, Name FROM ProfileCollections WHERE ProfileId = $profile;";
                    colRead.Parameters.AddWithValue("$profile", profileId);
                    await using var r = await colRead.ExecuteReaderAsync(cancellationToken);
                    while (await r.ReadAsync(cancellationToken))
                        collectionsByName[r.GetString(1)] = r.GetInt64(0);
                }

                var existingStates = new Dictionary<long, (string Tags, bool Fav, bool Hidden, string Status, string Notes, string? NotesUpdated)>();
                await using (var stateRead = connection.CreateCommand())
                {
                    stateRead.Transaction = tx;
                    stateRead.CommandText = "SELECT GameId, Tags, IsFavorite, IsHidden, COALESCE(CompletionStatus,'None'), COALESCE(Notes,''), NotesUpdatedAtUtc FROM ProfileGameState WHERE ProfileId = $profile;";
                    stateRead.Parameters.AddWithValue("$profile", profileId);
                    await using var r = await stateRead.ExecuteReaderAsync(cancellationToken);
                    while (await r.ReadAsync(cancellationToken))
                    {
                        existingStates[r.GetInt64(0)] = (
                            r.GetString(1), r.GetInt64(2) != 0, r.GetInt64(3) != 0,
                            r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6));
                    }
                }

                var existingCopyPlaytime = new Dictionary<long, (long Seconds, string PlaytimeState, string Store)>();
                await using (var copyRead = connection.CreateCommand())
                {
                    copyRead.Transaction = tx;
                    copyRead.CommandText = "SELECT Id, PlaytimeSeconds, PlaytimeState, Store FROM GameCopies;";
                    await using var r = await copyRead.ExecuteReaderAsync(cancellationToken);
                    while (await r.ReadAsync(cancellationToken))
                        existingCopyPlaytime[r.GetInt64(0)] = (r.GetInt64(1), r.GetString(2), r.GetString(3));
                }

                var existingLinks = new Dictionary<string, (long GameId, long? CopyId)>(StringComparer.OrdinalIgnoreCase);
                await using (var linkRead = connection.CreateCommand())
                {
                    linkRead.Transaction = tx;
                    linkRead.CommandText = "SELECT SourceRecordId, GameId, GameCopyId FROM ExternalImportLinks WHERE SourceKind = $kind;";
                    linkRead.Parameters.AddWithValue("$kind", preview.Package.SourceKind);
                    await using var r = await linkRead.ExecuteReaderAsync(cancellationToken);
                    while (await r.ReadAsync(cancellationToken))
                        existingLinks[r.GetString(0)] = (r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2));
                }

                // Prepared commands for single-transaction high-throughput commit.
                await using var insertGameCmd = connection.CreateCommand();
                insertGameCmd.Transaction = tx;
                insertGameCmd.CommandText = """
                    INSERT INTO Games(Title, Platform, ExecutablePath, Arguments, WorkingDirectory, CoverPath, AddedAtUtc, StableId)
                    VALUES($title, $platform, $exe, '', $dir, $cover, $now, $stable);
                    SELECT last_insert_rowid();
                    """;
                var gTitle = insertGameCmd.Parameters.Add("$title", SqliteType.Text);
                var gPlat = insertGameCmd.Parameters.Add("$platform", SqliteType.Text);
                var gExe = insertGameCmd.Parameters.Add("$exe", SqliteType.Text);
                var gDir = insertGameCmd.Parameters.Add("$dir", SqliteType.Text);
                var gCover = insertGameCmd.Parameters.Add("$cover", SqliteType.Text);
                var gNow = insertGameCmd.Parameters.Add("$now", SqliteType.Text);
                var gStable = insertGameCmd.Parameters.Add("$stable", SqliteType.Text);
                insertGameCmd.Prepare();

                await using var insertCopyCmd = connection.CreateCommand();
                insertCopyCmd.Transaction = tx;
                insertCopyCmd.CommandText = """
                    INSERT INTO GameCopies(GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory,
                        PlaytimeSeconds, PlaytimeState, LastPlayedAtUtc, LastSyncedAtUtc, InstallState, SourceTitle, StableId, EvidenceKind)
                    VALUES($game, $store, $ext, $launch, '', $dir, $playtime, 'Unknown', $lastPlayed, $now, $installState, $title, $stable, $evidence);
                    SELECT last_insert_rowid();
                    """;
                var cGame = insertCopyCmd.Parameters.Add("$game", SqliteType.Integer);
                var cStore = insertCopyCmd.Parameters.Add("$store", SqliteType.Text);
                var cExt = insertCopyCmd.Parameters.Add("$ext", SqliteType.Text);
                var cLaunch = insertCopyCmd.Parameters.Add("$launch", SqliteType.Text);
                var cDir = insertCopyCmd.Parameters.Add("$dir", SqliteType.Text);
                var cPlay = insertCopyCmd.Parameters.Add("$playtime", SqliteType.Integer);
                var cLast = insertCopyCmd.Parameters.Add("$lastPlayed", SqliteType.Text);
                var cNow = insertCopyCmd.Parameters.Add("$now", SqliteType.Text);
                var cInstall = insertCopyCmd.Parameters.Add("$installState", SqliteType.Text);
                var cTitle = insertCopyCmd.Parameters.Add("$title", SqliteType.Text);
                var cStable = insertCopyCmd.Parameters.Add("$stable", SqliteType.Text);
                var cEvidence = insertCopyCmd.Parameters.Add("$evidence", SqliteType.Text);
                insertCopyCmd.Prepare();

                await using var upsertLinkCmd = connection.CreateCommand();
                upsertLinkCmd.Transaction = tx;
                upsertLinkCmd.CommandText = """
                    INSERT INTO ExternalImportLinks(SourceKind, SourceRecordId, GameId, GameCopyId, ImportedAtUtc, LastUpdatedAtUtc)
                    VALUES($kind, $recId, $game, $copy, $now, $now)
                    ON CONFLICT(SourceKind, SourceRecordId) DO UPDATE SET
                        GameId = excluded.GameId,
                        GameCopyId = COALESCE(excluded.GameCopyId, ExternalImportLinks.GameCopyId),
                        LastUpdatedAtUtc = excluded.LastUpdatedAtUtc;
                    """;
                var lKind = upsertLinkCmd.Parameters.Add("$kind", SqliteType.Text);
                var lRecId = upsertLinkCmd.Parameters.Add("$recId", SqliteType.Text);
                var lGame = upsertLinkCmd.Parameters.Add("$game", SqliteType.Integer);
                var lCopy = upsertLinkCmd.Parameters.Add("$copy", SqliteType.Integer);
                var lNow = upsertLinkCmd.Parameters.Add("$now", SqliteType.Text);
                upsertLinkCmd.Prepare();

                await using var upsertStateCmd = connection.CreateCommand();
                upsertStateCmd.Transaction = tx;
                upsertStateCmd.CommandText = """
                    INSERT INTO ProfileGameState(ProfileId, GameId, Tags, IsFavorite, IsHidden, CompletionStatus, Notes, NotesUpdatedAtUtc)
                    VALUES($profile, $game, $tags, $fav, $hidden, $status, $notes, $notesUpdated)
                    ON CONFLICT(ProfileId, GameId) DO UPDATE SET
                        Tags = excluded.Tags,
                        IsFavorite = excluded.IsFavorite,
                        IsHidden = excluded.IsHidden,
                        CompletionStatus = excluded.CompletionStatus,
                        Notes = excluded.Notes,
                        NotesUpdatedAtUtc = excluded.NotesUpdatedAtUtc;
                    """;
                var sProf = upsertStateCmd.Parameters.Add("$profile", SqliteType.Text);
                var sGame = upsertStateCmd.Parameters.Add("$game", SqliteType.Integer);
                var sTags = upsertStateCmd.Parameters.Add("$tags", SqliteType.Text);
                var sFav = upsertStateCmd.Parameters.Add("$fav", SqliteType.Integer);
                var sHid = upsertStateCmd.Parameters.Add("$hidden", SqliteType.Integer);
                var sStat = upsertStateCmd.Parameters.Add("$status", SqliteType.Text);
                var sNotes = upsertStateCmd.Parameters.Add("$notes", SqliteType.Text);
                var sNotesUpd = upsertStateCmd.Parameters.Add("$notesUpdated", SqliteType.Text);
                upsertStateCmd.Prepare();

                await using var insertColCmd = connection.CreateCommand();
                insertColCmd.Transaction = tx;
                insertColCmd.CommandText = "INSERT OR IGNORE INTO ProfileCollections(ProfileId, Name) VALUES($profile, $name); SELECT Id FROM ProfileCollections WHERE ProfileId = $profile AND Name = $name;";
                var colProf = insertColCmd.Parameters.Add("$profile", SqliteType.Text);
                var colName = insertColCmd.Parameters.Add("$name", SqliteType.Text);
                insertColCmd.Prepare();

                await using var linkColCmd = connection.CreateCommand();
                linkColCmd.Transaction = tx;
                linkColCmd.CommandText = "INSERT OR IGNORE INTO ProfileGameCollections(ProfileId, GameId, CollectionId) VALUES($profile, $game, $col);";
                var lcProf = linkColCmd.Parameters.Add("$profile", SqliteType.Text);
                var lcGame = linkColCmd.Parameters.Add("$game", SqliteType.Integer);
                var lcCol = linkColCmd.Parameters.Add("$col", SqliteType.Integer);
                linkColCmd.Prepare();

                await using var updatePlaytimeCmd = connection.CreateCommand();
                updatePlaytimeCmd.Transaction = tx;
                updatePlaytimeCmd.CommandText = "UPDATE GameCopies SET PlaytimeSeconds = $seconds, LastPlayedAtUtc = COALESCE($last, LastPlayedAtUtc) WHERE Id = $copy;";
                var pSec = updatePlaytimeCmd.Parameters.Add("$seconds", SqliteType.Integer);
                var pLast = updatePlaytimeCmd.Parameters.Add("$last", SqliteType.Text);
                var pCopy = updatePlaytimeCmd.Parameters.Add("$copy", SqliteType.Integer);
                updatePlaytimeCmd.Prepare();

                var coversDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!, "Media", "Covers");

                for (var idx = 0; idx < preview.Items.Count; idx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (idx % 100 == 0) progress?.Report(new ImportProgress("Commit", idx, preview.Items.Count));

                    var item = preview.Items[idx];
                    var rec = item.Record;
                    var gameId = item.MatchedGameId;
                    var copyId = item.MatchedCopyId;

                    // Re-check existing link in case the same preview or repeated record appears twice.
                    if (existingLinks.TryGetValue(rec.SourceRecordId, out var linked))
                    {
                        gameId = linked.GameId;
                        copyId = linked.CopyId;
                    }

                    var isNew = gameId is null;
                    if (isNew)
                    {
                        string? copiedCover = null;
                        if (options.ImportLocalCovers && !string.IsNullOrWhiteSpace(rec.LocalCoverPath) && File.Exists(rec.LocalCoverPath))
                        {
                            Directory.CreateDirectory(coversDir);
                            var ext = Path.GetExtension(rec.LocalCoverPath);
                            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                            var dest = Path.Combine(coversDir, $"import-{Guid.NewGuid():N}{ext}");
                            File.Copy(rec.LocalCoverPath, dest, overwrite: false);
                            copiedCover = dest;
                        }

                        var launchTarget = rec.LaunchTarget ?? string.Empty;
                        var installDir = rec.InstallDirectory ?? string.Empty;
                        gTitle.Value = rec.Title;
                        gPlat.Value = rec.Store;
                        gExe.Value = launchTarget;
                        gDir.Value = installDir;
                        gCover.Value = (object?)copiedCover ?? DBNull.Value;
                        gNow.Value = now;
                        gStable.Value = Guid.NewGuid().ToString("N");
                        gameId = Convert.ToInt64(await insertGameCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

                        var initialPlaytime = ShouldApplyPlaytimeForNew(rec, options.PlaytimePolicy)
                            ? rec.PlaytimeSeconds!.Value
                            : 0L;
                        if (initialPlaytime > 0) playtimeCount++;

                        var installState = !item.HasBrokenPath && !string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir)
                            ? "Installed"
                            : "NotInstalled";

                        cGame.Value = gameId.Value;
                        cStore.Value = rec.Store;
                        cExt.Value = rec.ExternalId;
                        cLaunch.Value = launchTarget;
                        cDir.Value = installDir;
                        cPlay.Value = initialPlaytime;
                        cLast.Value = (object?)rec.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value;
                        cNow.Value = now;
                        cInstall.Value = installState;
                        cTitle.Value = rec.Title;
                        cStable.Value = Guid.NewGuid().ToString("N");
                        cEvidence.Value = nameof(CopyEvidenceKind.ImportedFromExternalTool);
                        copyId = Convert.ToInt64(await insertCopyCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

                        existingCopyPlaytime[copyId.Value] = (initialPlaytime, "Unknown", rec.Store);
                        addedGames++;
                    }
                    else
                    {
                        updatedGames++;
                        if (copyId is { } existingCopyId
                            && rec.PlaytimeSeconds is > 0
                            && existingCopyPlaytime.TryGetValue(existingCopyId, out var cp)
                            && ShouldApplyPlaytimeForExisting(cp.Seconds, cp.PlaytimeState, cp.Store, options.PlaytimePolicy))
                        {
                            pSec.Value = rec.PlaytimeSeconds.Value;
                            pLast.Value = (object?)rec.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value;
                            pCopy.Value = existingCopyId;
                            await updatePlaytimeCmd.ExecuteNonQueryAsync(cancellationToken);
                            existingCopyPlaytime[existingCopyId] = (rec.PlaytimeSeconds.Value, cp.PlaytimeState, cp.Store);
                            playtimeCount++;
                        }
                    }

                    // Always record/update ExternalImportLinks for strict idempotency on re-import.
                    lKind.Value = preview.Package.SourceKind;
                    lRecId.Value = rec.SourceRecordId;
                    lGame.Value = gameId!.Value;
                    lCopy.Value = (object?)copyId ?? DBNull.Value;
                    lNow.Value = now;
                    await upsertLinkCmd.ExecuteNonQueryAsync(cancellationToken);
                    existingLinks[rec.SourceRecordId] = (gameId.Value, copyId);

                    // Apply personal fields honoring collision policy & toggles.
                    var prev = existingStates.TryGetValue(gameId.Value, out var st)
                        ? st
                        : (Tags: "", Fav: false, Hidden: false, Status: GameCompletionStatus.None, Notes: "", NotesUpdated: (string?)null);

                    var nextTags = prev.Tags;
                    if (options.ImportTags && rec.Tags.Count > 0)
                    {
                        var importedTagStr = string.Join(", ", rec.Tags.Distinct(StringComparer.OrdinalIgnoreCase));
                        nextTags = options.CollisionPolicy switch
                        {
                            ImportCollisionPolicy.FillEmptyOnly => string.IsNullOrWhiteSpace(prev.Tags) ? importedTagStr : prev.Tags,
                            ImportCollisionPolicy.PreferImported => importedTagStr,
                            _ => MergeTagStrings(prev.Tags, rec.Tags)
                        };
                    }

                    var nextStatus = prev.Status;
                    if (options.ImportCompletionStatus && rec.CompletionStatus != GameCompletionStatus.None)
                    {
                        nextStatus = options.CollisionPolicy switch
                        {
                            ImportCollisionPolicy.FillEmptyOnly => prev.Status == GameCompletionStatus.None ? rec.CompletionStatus : prev.Status,
                            ImportCollisionPolicy.PreferImported => rec.CompletionStatus,
                            _ => prev.Status == GameCompletionStatus.None ? rec.CompletionStatus : prev.Status
                        };
                    }

                    var nextFav = prev.Fav;
                    var nextHidden = prev.Hidden;
                    if (options.ImportFavoritesAndHidden)
                    {
                        if (options.CollisionPolicy == ImportCollisionPolicy.PreferImported)
                        {
                            nextFav = rec.IsFavorite;
                            nextHidden = rec.IsHidden;
                        }
                        else
                        {
                            nextFav = prev.Fav || rec.IsFavorite;
                            nextHidden = prev.Hidden || (isNew && rec.IsHidden);
                        }
                    }

                    var nextNotes = prev.Notes;
                    var nextNotesUpdated = prev.NotesUpdated;
                    if (options.ImportNotes && !string.IsNullOrWhiteSpace(rec.Notes))
                    {
                        var trimmedNotes = rec.Notes.Length > GameNote.MaximumLength
                            ? rec.Notes[..GameNote.MaximumLength]
                            : rec.Notes;
                        if (options.CollisionPolicy == ImportCollisionPolicy.PreferImported)
                        {
                            nextNotes = trimmedNotes;
                            nextNotesUpdated = now;
                        }
                        else if (options.CollisionPolicy == ImportCollisionPolicy.FillEmptyOnly)
                        {
                            if (string.IsNullOrWhiteSpace(prev.Notes))
                            {
                                nextNotes = trimmedNotes;
                                nextNotesUpdated = now;
                            }
                        }
                        else
                        {
                            (nextNotes, nextNotesUpdated) = LibraryStore.MergeNotesContent(prev.Notes, prev.NotesUpdated, trimmedNotes, now);
                        }
                    }

                    sProf.Value = profileId;
                    sGame.Value = gameId.Value;
                    sTags.Value = nextTags;
                    sFav.Value = nextFav ? 1 : 0;
                    sHid.Value = nextHidden ? 1 : 0;
                    sStat.Value = nextStatus;
                    sNotes.Value = nextNotes;
                    sNotesUpd.Value = (object?)nextNotesUpdated ?? DBNull.Value;
                    await upsertStateCmd.ExecuteNonQueryAsync(cancellationToken);
                    existingStates[gameId.Value] = (nextTags, nextFav, nextHidden, nextStatus, nextNotes, nextNotesUpdated);

                    if (options.ImportCollections && rec.Collections.Count > 0)
                    {
                        foreach (var col in rec.Collections)
                        {
                            if (string.IsNullOrWhiteSpace(col)) continue;
                            var trimmedCol = col.Trim();
                            if (!collectionsByName.TryGetValue(trimmedCol, out var colId))
                            {
                                colProf.Value = profileId;
                                colName.Value = trimmedCol;
                                colId = Convert.ToInt64(await insertColCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
                                collectionsByName[trimmedCol] = colId;
                            }
                            lcProf.Value = profileId;
                            lcGame.Value = gameId.Value;
                            lcCol.Value = colId;
                            await linkColCmd.ExecuteNonQueryAsync(cancellationToken);
                        }
                    }
                }

                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }

            store.MarkLibraryChanged();
            progress?.Report(new ImportProgress("Commit", preview.Items.Count, preview.Items.Count));
            return (addedGames, updatedGames, skippedGames, playtimeCount);
        }, cancellationToken);

        sw.Stop();
        return new ImportCommitResult(added, updated, skipped, playtimeUpdated, rollbackBackupPath, sw.ElapsedMilliseconds);
    }

    public Task RollbackAsync(string rollbackBackupPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rollbackBackupPath) || !File.Exists(rollbackBackupPath))
            throw new FileNotFoundException("No se encontró la copia de recuperación previa a la importación.", rollbackBackupPath);
        return new LibraryBackupService(store).RestoreReplaceAsync(rollbackBackupPath, cancellationToken);
    }

    internal static bool ShouldApplyPlaytimeForNew(ImportedGameRecord record, ImportPlaytimePolicy policy)
    {
        if (record.PlaytimeSeconds is not > 0) return false;
        return policy switch
        {
            ImportPlaytimePolicy.OrganizationOnly => false,
            ImportPlaytimePolicy.LocalOrEmptyOnly => true,
            ImportPlaytimePolicy.OverwriteLocal => true,
            _ => false
        };
    }

    internal static bool ShouldApplyPlaytimeForExisting(long existingSeconds, string playtimeState, string storeName, ImportPlaytimePolicy policy)
    {
        // Safety rule: NEVER add or overwrite hours on top of verified store-synced playtime ('Available' or 'Stale').
        if (playtimeState is "Available" or "Stale") return false;
        return policy switch
        {
            ImportPlaytimePolicy.OrganizationOnly => false,
            ImportPlaytimePolicy.LocalOrEmptyOnly => existingSeconds == 0 || storeName is "Equipo" or "Emulador",
            ImportPlaytimePolicy.OverwriteLocal => true,
            _ => false
        };
    }

    private static bool HasBrokenLocalPath(ImportedGameRecord rec)
    {
        if (rec.Store is not ("Equipo" or "Emulador")) return false;
        if (!string.IsNullOrWhiteSpace(rec.LaunchTarget) && !rec.LaunchTarget.Contains("://", StringComparison.Ordinal))
            return !File.Exists(rec.LaunchTarget);
        if (!string.IsNullOrWhiteSpace(rec.InstallDirectory))
            return !Directory.Exists(rec.InstallDirectory);
        return false;
    }

    private static string NormalizeLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("://", StringComparison.Ordinal)) return string.Empty;
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch { return path.Trim(); }
    }

    private static string NormalizeExactTitleKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        Span<char> buf = stackalloc char[Math.Min(title.Length, 256)];
        var len = 0;
        foreach (var ch in title)
        {
            if (len >= buf.Length) break;
            if (char.IsLetterOrDigit(ch)) buf[len++] = char.ToLowerInvariant(ch);
        }
        return new string(buf[..len]);
    }

    private static string MergeTagStrings(string existing, IReadOnlyList<string> incoming)
    {
        var existingTags = existing.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(", ", existingTags.Concat(incoming).Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
