using System.Diagnostics;
using System.Globalization;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Services;

public sealed record BulkEditCommand(
    IReadOnlyList<long> GameIds,
    string? SetCompletionStatus = null,
    IReadOnlyList<string>? AddTags = null,
    IReadOnlyList<string>? RemoveTags = null,
    IReadOnlyList<string>? ReplaceTags = null,
    bool? SetFavorite = null,
    bool? SetHidden = null,
    IReadOnlyList<string>? AddToCollections = null,
    IReadOnlyList<string>? RemoveFromCollections = null)
{
    public bool HasAnyOperation =>
        SetCompletionStatus is not null
        || (AddTags is { Count: > 0 })
        || (RemoveTags is { Count: > 0 })
        || ReplaceTags is not null
        || SetFavorite.HasValue
        || SetHidden.HasValue
        || (AddToCollections is { Count: > 0 })
        || (RemoveFromCollections is { Count: > 0 });
}

public sealed record BulkEditGameSnapshot(
    long GameId,
    string Tags,
    bool IsFavorite,
    bool IsHidden,
    string CompletionStatus,
    IReadOnlyList<string> Collections);

public sealed record BulkEditUndoEntry(
    string Summary,
    DateTimeOffset AppliedAtUtc,
    IReadOnlyList<BulkEditGameSnapshot> Before,
    IReadOnlyList<BulkEditGameSnapshot> After);

public sealed record BulkEditResult(
    int AffectedCount,
    string Summary,
    long ElapsedMs,
    IReadOnlyList<BulkEditGameSnapshot> AppliedSnapshots);

/// <summary>
/// Single-transaction SQLite bulk game editor with bounded in-memory Undo/Redo stacks (up to 20 batches).
/// </summary>
public sealed class LibraryBulkEditService(LibraryStore store)
{
    public const int MaxUndoDepth = 20;

    private readonly object _gate = new();
    private readonly LinkedList<BulkEditUndoEntry> _undo = new();
    private readonly Stack<BulkEditUndoEntry> _redo = new();

    public bool CanUndo { get { lock (_gate) return _undo.Count > 0; } }
    public bool CanRedo { get { lock (_gate) return _redo.Count > 0; } }
    public string? NextUndoSummary { get { lock (_gate) return _undo.Last?.Value.Summary; } }
    public string? NextRedoSummary { get { lock (_gate) return _redo.Count > 0 ? _redo.Peek().Summary : null; } }

    public event EventHandler? HistoryChanged;

    public void ClearHistory()
    {
        lock (_gate)
        {
            _undo.Clear();
            _redo.Clear();
        }
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string BuildPreviewSummary(BulkEditCommand command)
    {
        var count = command.GameIds.Distinct().Count();
        var ops = new List<string>(6);
        if (command.SetCompletionStatus is not null)
            ops.Add(LocalizationService.FormatKey("BulkOpStatus", GameCompletionStatus.TranslateLabel(GameCompletionStatus.Normalize(command.SetCompletionStatus))));
        if (command.ReplaceTags is not null)
            ops.Add(LocalizationService.FormatKey("BulkOpReplaceTags", string.Join(", ", command.ReplaceTags)));
        if (command.AddTags is { Count: > 0 })
            ops.Add(LocalizationService.FormatKey("BulkOpAddTags", string.Join(", ", command.AddTags)));
        if (command.RemoveTags is { Count: > 0 })
            ops.Add(LocalizationService.FormatKey("BulkOpRemoveTags", string.Join(", ", command.RemoveTags)));
        if (command.AddToCollections is { Count: > 0 })
            ops.Add(LocalizationService.FormatKey("BulkOpAddCollections", string.Join(", ", command.AddToCollections)));
        if (command.RemoveFromCollections is { Count: > 0 })
            ops.Add(LocalizationService.FormatKey("BulkOpRemoveCollections", string.Join(", ", command.RemoveFromCollections)));
        if (command.SetFavorite.HasValue)
            ops.Add(LocalizationService.TranslateKey(command.SetFavorite.Value ? "BulkOpSetFavorite" : "BulkOpUnsetFavorite"));
        if (command.SetHidden.HasValue)
            ops.Add(LocalizationService.TranslateKey(command.SetHidden.Value ? "BulkOpSetHidden" : "BulkOpUnsetHidden"));

        return ops.Count == 0
            ? LocalizationService.FormatKey("BulkPreviewNoChanges", count)
            : LocalizationService.FormatKey("BulkPreviewSummary", count, string.Join(", ", ops));
    }

    public async Task<BulkEditResult> ApplyAsync(BulkEditCommand command, CancellationToken cancellationToken = default)
    {
        var ids = command.GameIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0 || !command.HasAnyOperation)
            return new BulkEditResult(0, BuildPreviewSummary(command), 0, []);

        var sw = Stopwatch.StartNew();
        var summary = BuildPreviewSummary(command);

        var (beforeSnapshots, afterSnapshots) = await Task.Run(async () =>
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString());
            await connection.OpenAsync(cancellationToken);
            await using (var pragmas = connection.CreateCommand())
            {
                pragmas.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY;";
                await pragmas.ExecuteNonQueryAsync(cancellationToken);
            }

            var profileId = await store.GetActiveLocalProfileIdAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                var before = await ReadSnapshotsAsync(connection, tx, profileId, ids, cancellationToken);
                var after = new List<BulkEditGameSnapshot>(before.Count);

                foreach (var snap in before)
                {
                    var nextTags = ApplyTagChanges(snap.Tags, command);
                    var nextStatus = command.SetCompletionStatus is not null
                        ? GameCompletionStatus.Normalize(command.SetCompletionStatus)
                        : snap.CompletionStatus;
                    var nextFav = command.SetFavorite ?? snap.IsFavorite;
                    var nextHidden = command.SetHidden ?? snap.IsHidden;
                    var nextCols = ApplyCollectionChanges(snap.Collections, command);
                    after.Add(new BulkEditGameSnapshot(snap.GameId, nextTags, nextFav, nextHidden, nextStatus, nextCols));
                }

                await WriteSnapshotsAsync(connection, tx, profileId, after, cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return (before, (IReadOnlyList<BulkEditGameSnapshot>)after);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }
        }, cancellationToken);

        store.MarkLibraryChanged();
        sw.Stop();

        var entry = new BulkEditUndoEntry(summary, DateTimeOffset.UtcNow, beforeSnapshots, afterSnapshots);
        lock (_gate)
        {
            _undo.AddLast(entry);
            while (_undo.Count > MaxUndoDepth) _undo.RemoveFirst();
            _redo.Clear();
        }
        HistoryChanged?.Invoke(this, EventArgs.Empty);

        return new BulkEditResult(afterSnapshots.Count, summary, sw.ElapsedMilliseconds, afterSnapshots);
    }

    public async Task<BulkEditResult?> UndoAsync(CancellationToken cancellationToken = default)
    {
        BulkEditUndoEntry entry;
        lock (_gate)
        {
            if (_undo.Last is null) return null;
            entry = _undo.Last.Value;
            _undo.RemoveLast();
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await ApplySnapshotsDirectlyAsync(entry.Before, cancellationToken);
        }
        catch
        {
            lock (_gate) _undo.AddLast(entry);
            throw;
        }
        store.MarkLibraryChanged();
        sw.Stop();

        lock (_gate) _redo.Push(entry);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        return new BulkEditResult(entry.Before.Count, entry.Summary, sw.ElapsedMilliseconds, entry.Before);
    }

    public async Task<BulkEditResult?> RedoAsync(CancellationToken cancellationToken = default)
    {
        BulkEditUndoEntry entry;
        lock (_gate)
        {
            if (_redo.Count == 0) return null;
            entry = _redo.Pop();
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await ApplySnapshotsDirectlyAsync(entry.After, cancellationToken);
        }
        catch
        {
            lock (_gate) _redo.Push(entry);
            throw;
        }
        store.MarkLibraryChanged();
        sw.Stop();

        lock (_gate)
        {
            _undo.AddLast(entry);
            while (_undo.Count > MaxUndoDepth) _undo.RemoveFirst();
        }
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        return new BulkEditResult(entry.After.Count, entry.Summary, sw.ElapsedMilliseconds, entry.After);
    }

    private async Task ApplySnapshotsDirectlyAsync(IReadOnlyList<BulkEditGameSnapshot> snapshots, CancellationToken cancellationToken)
    {
        if (snapshots.Count == 0) return;
        await Task.Run(async () =>
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString());
            await connection.OpenAsync(cancellationToken);
            await using (var pragmas = connection.CreateCommand())
            {
                pragmas.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY;";
                await pragmas.ExecuteNonQueryAsync(cancellationToken);
            }

            var profileId = await store.GetActiveLocalProfileIdAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await WriteSnapshotsAsync(connection, tx, profileId, snapshots, cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }
        }, cancellationToken);
    }

    private static async Task<List<BulkEditGameSnapshot>> ReadSnapshotsAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string profileId,
        long[] ids,
        CancellationToken ct)
    {
        var stateByGame = new Dictionary<long, (string Tags, bool Fav, bool Hidden, string Status)>(ids.Length);
        var colsByGame = new Dictionary<long, List<string>>(ids.Length);

        foreach (var chunk in ids.Chunk(400))
        {
            var inClause = string.Join(",", chunk);
            await using (var stateCmd = connection.CreateCommand())
            {
                stateCmd.Transaction = tx;
                stateCmd.CommandText = $"""
                    SELECT g.Id,
                           COALESCE(s.Tags, g.Tags, ''),
                           COALESCE(s.IsFavorite, g.IsFavorite, 0),
                           COALESCE(s.IsHidden, g.IsHidden, 0),
                           COALESCE(s.CompletionStatus, 'None')
                    FROM Games g
                    LEFT JOIN ProfileGameState s ON s.ProfileId = $profile AND s.GameId = g.Id
                    WHERE g.Id IN ({inClause});
                    """;
                stateCmd.Parameters.AddWithValue("$profile", profileId);
                await using var reader = await stateCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    stateByGame[reader.GetInt64(0)] = (
                        reader.GetString(1),
                        reader.GetInt64(2) != 0,
                        reader.GetInt64(3) != 0,
                        GameCompletionStatus.Normalize(reader.GetString(4)));
                }
            }

            await using (var colCmd = connection.CreateCommand())
            {
                colCmd.Transaction = tx;
                colCmd.CommandText = $"""
                    SELECT gc.GameId, c.Name
                    FROM ProfileGameCollections gc
                    JOIN ProfileCollections c ON c.Id = gc.CollectionId AND c.ProfileId = gc.ProfileId
                    WHERE gc.ProfileId = $profile AND gc.GameId IN ({inClause})
                    ORDER BY c.Name COLLATE NOCASE;
                    """;
                colCmd.Parameters.AddWithValue("$profile", profileId);
                await using var reader = await colCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var gid = reader.GetInt64(0);
                    if (!colsByGame.TryGetValue(gid, out var list)) colsByGame[gid] = list = [];
                    list.Add(reader.GetString(1));
                }
            }
        }

        var result = new List<BulkEditGameSnapshot>(stateByGame.Count);
        foreach (var id in ids)
        {
            if (!stateByGame.TryGetValue(id, out var st)) continue;
            IReadOnlyList<string> cols = colsByGame.TryGetValue(id, out var list) ? list.ToArray() : [];
            result.Add(new BulkEditGameSnapshot(id, st.Tags, st.Fav, st.Hidden, st.Status, cols));
        }
        return result;
    }

    private static async Task WriteSnapshotsAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string profileId,
        IReadOnlyList<BulkEditGameSnapshot> snapshots,
        CancellationToken ct)
    {
        var collectionIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using (var readCols = connection.CreateCommand())
        {
            readCols.Transaction = tx;
            readCols.CommandText = "SELECT Id, Name FROM ProfileCollections WHERE ProfileId = $profile;";
            readCols.Parameters.AddWithValue("$profile", profileId);
            await using var r = await readCols.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) collectionIds[r.GetString(1)] = r.GetInt64(0);
        }

        await using var upsertState = connection.CreateCommand();
        upsertState.Transaction = tx;
        upsertState.CommandText = """
            INSERT INTO ProfileGameState(ProfileId, GameId, Tags, IsFavorite, IsHidden, CompletionStatus)
            VALUES($profile, $game, $tags, $fav, $hidden, $status)
            ON CONFLICT(ProfileId, GameId) DO UPDATE SET
                Tags = excluded.Tags,
                IsFavorite = excluded.IsFavorite,
                IsHidden = excluded.IsHidden,
                CompletionStatus = excluded.CompletionStatus;
            """;
        var pProf = upsertState.Parameters.Add("$profile", SqliteType.Text);
        var pGame = upsertState.Parameters.Add("$game", SqliteType.Integer);
        var pTags = upsertState.Parameters.Add("$tags", SqliteType.Text);
        var pFav = upsertState.Parameters.Add("$fav", SqliteType.Integer);
        var pHid = upsertState.Parameters.Add("$hidden", SqliteType.Integer);
        var pStat = upsertState.Parameters.Add("$status", SqliteType.Text);
        upsertState.Prepare();

        await using var clearCols = connection.CreateCommand();
        clearCols.Transaction = tx;
        clearCols.CommandText = "DELETE FROM ProfileGameCollections WHERE ProfileId = $profile AND GameId = $game;";
        var delProf = clearCols.Parameters.Add("$profile", SqliteType.Text);
        var delGame = clearCols.Parameters.Add("$game", SqliteType.Integer);
        clearCols.Prepare();

        await using var insertCol = connection.CreateCommand();
        insertCol.Transaction = tx;
        insertCol.CommandText = "INSERT OR IGNORE INTO ProfileCollections(ProfileId, Name) VALUES($profile, $name); SELECT Id FROM ProfileCollections WHERE ProfileId = $profile AND Name = $name;";
        var cProf = insertCol.Parameters.Add("$profile", SqliteType.Text);
        var cName = insertCol.Parameters.Add("$name", SqliteType.Text);
        insertCol.Prepare();

        await using var linkCol = connection.CreateCommand();
        linkCol.Transaction = tx;
        linkCol.CommandText = "INSERT OR IGNORE INTO ProfileGameCollections(ProfileId, GameId, CollectionId) VALUES($profile, $game, $col);";
        var lProf = linkCol.Parameters.Add("$profile", SqliteType.Text);
        var lGame = linkCol.Parameters.Add("$game", SqliteType.Integer);
        var lCol = linkCol.Parameters.Add("$col", SqliteType.Integer);
        linkCol.Prepare();

        foreach (var snap in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            pProf.Value = profileId;
            pGame.Value = snap.GameId;
            pTags.Value = snap.Tags;
            pFav.Value = snap.IsFavorite ? 1 : 0;
            pHid.Value = snap.IsHidden ? 1 : 0;
            pStat.Value = GameCompletionStatus.Normalize(snap.CompletionStatus);
            await upsertState.ExecuteNonQueryAsync(ct);

            delProf.Value = profileId;
            delGame.Value = snap.GameId;
            await clearCols.ExecuteNonQueryAsync(ct);

            foreach (var col in snap.Collections)
            {
                if (string.IsNullOrWhiteSpace(col)) continue;
                var trimmed = col.Trim();
                if (!collectionIds.TryGetValue(trimmed, out var colId))
                {
                    cProf.Value = profileId;
                    cName.Value = trimmed;
                    colId = Convert.ToInt64(await insertCol.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                    collectionIds[trimmed] = colId;
                }
                lProf.Value = profileId;
                lGame.Value = snap.GameId;
                lCol.Value = colId;
                await linkCol.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static string ApplyTagChanges(string existingTags, BulkEditCommand cmd)
    {
        List<string> list;
        if (cmd.ReplaceTags is not null)
        {
            list = cmd.ReplaceTags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        }
        else
        {
            list = existingTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        if (cmd.AddTags is { Count: > 0 })
        {
            foreach (var tag in cmd.AddTags)
            {
                if (!string.IsNullOrWhiteSpace(tag)) list.Add(tag.Trim());
            }
        }
        if (cmd.RemoveTags is { Count: > 0 })
        {
            var remove = new HashSet<string>(cmd.RemoveTags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()), StringComparer.OrdinalIgnoreCase);
            list.RemoveAll(t => remove.Contains(t));
        }

        return string.Join(", ", list.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<string> ApplyCollectionChanges(IReadOnlyList<string> existing, BulkEditCommand cmd)
    {
        var list = existing.ToList();
        if (cmd.AddToCollections is { Count: > 0 })
        {
            foreach (var col in cmd.AddToCollections)
            {
                if (!string.IsNullOrWhiteSpace(col) && !list.Contains(col.Trim(), StringComparer.OrdinalIgnoreCase))
                    list.Add(col.Trim());
            }
        }
        if (cmd.RemoveFromCollections is { Count: > 0 })
        {
            var remove = new HashSet<string>(cmd.RemoveFromCollections.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
            list.RemoveAll(c => remove.Contains(c));
        }
        return list.OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
