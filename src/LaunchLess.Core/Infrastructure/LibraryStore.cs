using LaunchLess.Desktop.Models;
using LaunchLess.Core.Platform;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore(string databasePath, ProfileDirectory? profiles = null)
{
    public const string AllCollectionsId = "__all_collections";
    public string DatabasePath => databasePath;
    /// <summary>The profile list when this library belongs to one profile; null for a standalone library (copies, checks).</summary>
    public ProfileDirectory? Profiles => profiles;
    /// <summary>The folder that holds the pictures of all profiles.</summary>
    public string AppDataRoot => profiles?.Root ?? Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
    private long _changeRevision;
    public long ChangeRevision => Interlocked.Read(ref _changeRevision);
    internal void MarkLibraryChanged() => Interlocked.Increment(ref _changeRevision);

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        ForeignKeys = true,
        Pooling = true
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await DatabaseMigrations.ApplyAsync(databasePath, _connectionString, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode=WAL;";
            await journal.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var ensureIndexes = connection.CreateCommand())
        {
            ensureIndexes.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_PlaySessions_Running ON PlaySessions(State) WHERE State='Running';
                CREATE INDEX IF NOT EXISTS IX_PlaySessions_Profile_Game_Copy ON PlaySessions(ProfileId, GameId, GameCopyId);
                CREATE INDEX IF NOT EXISTS IX_GameCopyOwnership_Copy_Account ON GameCopyOwnership(GameCopyId, AccountId, IsPresent);
                """;
            await ensureIndexes.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var recoverAchievementRuns = connection.CreateCommand())
        {
            recoverAchievementRuns.CommandText = "UPDATE AchievementSyncRuns SET Status='Interrupted',EndedAtUtc=COALESCE(EndedAtUtc,$now) WHERE Status='Running';";
            recoverAchievementRuns.Parameters.AddWithValue("$now", UtcNow());
            await recoverAchievementRuns.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var recoverSync = connection.CreateCommand())
        {
            recoverSync.CommandText = "UPDATE SyncJobs SET State='Pending',LastRunAtUtc=NULL,LastErrorCategory='interrupted',UpdatedAtUtc=$now WHERE State='Running'; UPDATE SyncRunHistory SET State='Interrupted',EndedAtUtc=COALESCE(EndedAtUtc,$now),ErrorCategory='interrupted' WHERE State='Running';";
            recoverSync.Parameters.AddWithValue("$now", UtcNow());
            await recoverSync.ExecuteNonQueryAsync(cancellationToken);
        }
        var interrupted = new List<(long Id, DateTimeOffset StartedAt, long Seconds)>();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT Id,StartedAtUtc,DurationSeconds FROM PlaySessions WHERE State='Running';";
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                interrupted.Add((reader.GetInt64(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), Math.Max(0, reader.GetInt64(2))));
        }
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await using var recover = connection.CreateCommand();
            recover.Transaction = (SqliteTransaction)transaction;
            recover.CommandText = "UPDATE PlaySessions SET State=$state,EndedAtUtc=$ended WHERE Id=$id AND State='Running';";
            var id = recover.Parameters.Add("$id", SqliteType.Integer);
            var state = recover.Parameters.Add("$state", SqliteType.Text);
            var ended = recover.Parameters.Add("$ended", SqliteType.Text);
            recover.Prepare();
            foreach (var session in interrupted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var observedEnd = session.StartedAt.AddSeconds(session.Seconds).ToUniversalTime();
                id.Value = session.Id;
                state.Value = session.Seconds > 0 ? "Interrupted" : "Failed";
                ended.Value = observedEnd.ToString("O", CultureInfo.InvariantCulture);
                await recover.ExecuteNonQueryAsync(cancellationToken);
            }
            await AutoMergeCrossStoreDuplicatesWithinTransactionAsync(connection, (SqliteTransaction)transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<Game>> GetGamesAsync(
        string search,
        string filter,
        string collection,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH SessionAgg AS (
                SELECT s.GameId,
                       COALESCE(SUM(CASE WHEN c.Id IS NULL OR c.PlaytimeState NOT IN ('Available','Stale') THEN s.DurationSeconds ELSE 0 END), 0) AS LocalPlaytime,
                       MAX(s.StartedAtUtc) AS SessionLastPlayed
                FROM PlaySessions s
                LEFT JOIN GameCopies c ON c.Id = s.GameCopyId
                WHERE s.ProfileId = $profile
                  AND s.State IN ('Running', 'Finished', 'Interrupted')
                GROUP BY s.GameId
            ),
            CopyAgg AS (
                SELECT GameId,
                       COALESCE(SUM(PlaytimeSeconds), 0) AS CopyPlaytime,
                       MAX(LastPlayedAtUtc) AS CopyLastPlayed,
                       COUNT(*) AS TotalCopies,
                       SUM(CASE WHEN IsRetired = 0 THEN 1 ELSE 0 END) AS ActiveCopies
                FROM GameCopies
                GROUP BY GameId
            ),
            CollectionAgg AS (
                SELECT gc.GameId,
                       group_concat(c.Name, ', ') AS Names
                FROM ProfileGameCollections gc
                JOIN ProfileCollections c ON c.ProfileId = gc.ProfileId AND c.Id = gc.CollectionId
                WHERE gc.ProfileId = $profile
                GROUP BY gc.GameId
            )
            SELECT g.Id, g.Title, g.Platform, g.ExecutablePath, g.Arguments, g.WorkingDirectory,
                   g.CoverPath, COALESCE(personal.Tags,g.Tags), COALESCE(personal.IsFavorite,g.IsFavorite), COALESCE(personal.IsHidden,g.IsHidden),
                   COALESCE(sa.LocalPlaytime, 0) + COALESCE(ca.CopyPlaytime, 0),
                   CASE
                       WHEN sa.SessionLastPlayed IS NULL THEN ca.CopyLastPlayed
                       WHEN ca.CopyLastPlayed IS NULL THEN sa.SessionLastPlayed
                       WHEN sa.SessionLastPlayed >= ca.CopyLastPlayed THEN sa.SessionLastPlayed
                       ELSE ca.CopyLastPlayed
                   END,
                   COALESCE(col.Names, ''),
                   g.StableId, mediaSteam.ExternalProductId, COALESCE(personal.CompletionStatus, 'None')
            FROM Games g
            LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
            LEFT JOIN MediaSourceBindings mediaSteam ON mediaSteam.GameId=g.Id AND mediaSteam.Provider='Steam'
            LEFT JOIN SessionAgg sa ON sa.GameId = g.Id
            LEFT JOIN CopyAgg ca ON ca.GameId = g.Id
            LEFT JOIN CollectionAgg col ON col.GameId = g.Id
            WHERE ($filter = 'includingHidden' OR ($filter = 'hidden' AND COALESCE(personal.IsHidden,g.IsHidden) = 1) OR ($filter <> 'hidden' AND COALESCE(personal.IsHidden,g.IsHidden) = 0))
              AND (COALESCE(ca.TotalCopies, 0) = 0 OR COALESCE(ca.ActiveCopies, 0) > 0)
              AND ($filter <> 'favorites' OR COALESCE(personal.IsFavorite,g.IsFavorite) = 1)
              AND ($collection = '' OR EXISTS (
                    SELECT 1 FROM ProfileGameCollections gc JOIN ProfileCollections c
                      ON c.ProfileId=gc.ProfileId AND c.Id=gc.CollectionId
                    WHERE gc.ProfileId=$profile AND gc.GameId = g.Id AND c.Name = $collection))
              AND ($search = '' OR g.Title LIKE '%' || $search || '%'
                   OR g.Platform LIKE '%' || $search || '%'
                   OR COALESCE(personal.Tags,g.Tags) LIKE '%' || $search || '%'
                   OR EXISTS (SELECT 1 FROM ProfileGameCollections gc JOIN ProfileCollections c
                                ON c.ProfileId=gc.ProfileId AND c.Id=gc.CollectionId
                              WHERE gc.ProfileId=$profile AND gc.GameId = g.Id AND c.Name LIKE '%' || $search || '%'))
            ORDER BY COALESCE(personal.IsFavorite,g.IsFavorite) DESC, g.Title COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$filter", filter);
        command.Parameters.AddWithValue("$collection", collection is "Todas las colecciones" or AllCollectionsId ? "" : collection);
        command.Parameters.AddWithValue("$search", search.Trim());
        return await ReadGamesAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, HashSet<long>>> GetCollectionMembershipsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT c.Name,gc.GameId FROM ProfileCollections c JOIN ProfileGameCollections gc ON gc.ProfileId=c.ProfileId AND gc.CollectionId=c.Id WHERE c.ProfileId=$profile;";
        command.Parameters.AddWithValue("$profile", profileId);
        var result = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            if (!result.TryGetValue(name, out var ids)) result[name] = ids = [];
            ids.Add(reader.GetInt64(1));
        }
        return result;
    }

    public async Task<IReadOnlyList<string>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name FROM ProfileCollections WHERE ProfileId=$profile ORDER BY Name COLLATE NOCASE;";
        command.Parameters.AddWithValue("$profile", profileId);
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    public async Task<long> SaveGameAsync(GameDraft draft, long? gameId = null, CancellationToken cancellationToken = default)
    {
        var title = draft.Title.Trim();
        var executable = Path.GetFullPath(OperatingSystem.IsLinux() ? draft.ExecutablePath : draft.ExecutablePath.Trim());
        if (title.Length == 0)
        {
            throw new InvalidOperationException("Escribe el nombre del juego.");
        }

        var isWindowsExecutable = string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase);
        if (!File.Exists(executable) || (!isWindowsExecutable && !(OperatingSystem.IsLinux() && FileSystemPaths.HasExecuteBits(executable))))
        {
            if (OperatingSystem.IsLinux())
                throw new InvalidOperationException("Select an executable Linux file or a Windows .exe file.");
            throw new InvalidOperationException("Selecciona un archivo .exe que exista.");
        }

        var romPath = draft.IsEmulated ? Path.GetFullPath(draft.RomPath.Trim()) : string.Empty;
        if (draft.IsEmulated && !File.Exists(romPath))
        {
            throw new InvalidOperationException("Selecciona un archivo ROM o de juego que exista.");
        }

        var workingDirectory = string.IsNullOrWhiteSpace(draft.WorkingDirectory)
            ? Path.GetDirectoryName(executable) ?? string.Empty
            : Path.GetFullPath(draft.WorkingDirectory.Trim());

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, (SqliteTransaction)transaction, cancellationToken);

        if (gameId is null)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO Games (Title, Platform, ExecutablePath, Arguments, WorkingDirectory, CoverPath, Tags, AddedAtUtc)
                VALUES ($title, $platform, $path, $arguments, $working, $cover, $tags, $added);
                SELECT last_insert_rowid();
                """;
            AddGameParameters(insert, draft with { Tags = string.Empty }, title, executable, workingDirectory);
            insert.Parameters.AddWithValue("$added", UtcNow());
            gameId = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }
        else
        {
            string? currentCoverPath;
            string? metadataCoverPath;
            await using (var readCover = connection.CreateCommand())
            {
                readCover.Transaction = (SqliteTransaction)transaction;
                readCover.CommandText = "SELECT g.CoverPath,m.LocalPath FROM Games g LEFT JOIN GameMetadataMedia m ON m.GameId=g.Id AND m.Role='Cover' WHERE g.Id=$id;";
                readCover.Parameters.AddWithValue("$id", gameId.Value);
                await using var reader = await readCover.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    currentCoverPath = reader.IsDBNull(0) ? null : reader.GetString(0);
                    metadataCoverPath = reader.IsDBNull(1) ? null : reader.GetString(1);
                }
                else
                {
                    currentCoverPath = null;
                    metadataCoverPath = null;
                }
            }
            var requestedCoverPath = string.IsNullOrWhiteSpace(draft.CoverPath) ? null : Path.GetFullPath(draft.CoverPath.Trim());
            var coverChanged = !SamePath(currentCoverPath, requestedCoverPath);
            var keepsMetadataCover = SamePath(metadataCoverPath, requestedCoverPath);
            var updateDraft = keepsMetadataCover ? draft with { CoverPath = currentCoverPath } : draft;

            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = """
                UPDATE Games SET Title=$title, Platform=$platform, ExecutablePath=$path,
                    Arguments=$arguments, WorkingDirectory=$working, CoverPath=$cover
                WHERE Id=$id;
                """;
            AddGameParameters(update, updateDraft with { Tags = string.Empty }, title, executable, workingDirectory);
            update.Parameters.AddWithValue("$id", gameId.Value);
            await update.ExecuteNonQueryAsync(cancellationToken);

            if (coverChanged && !keepsMetadataCover)
            {
                await using var clearMetadataCover = connection.CreateCommand();
                clearMetadataCover.Transaction = (SqliteTransaction)transaction;
                clearMetadataCover.CommandText = """
                    DELETE FROM GameMetadataMedia WHERE GameId=$id AND Role='Cover';
                    UPDATE GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$updated WHERE GameId=$id;
                    """;
                clearMetadataCover.Parameters.AddWithValue("$id", gameId.Value);
                clearMetadataCover.Parameters.AddWithValue("$updated", UtcNow());
                await clearMetadataCover.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var clear = connection.CreateCommand();
            clear.Transaction = (SqliteTransaction)transaction;
            clear.CommandText = "DELETE FROM ProfileGameCollections WHERE ProfileId=$profile AND GameId = $id;";
            clear.Parameters.AddWithValue("$profile", profileId);
            clear.Parameters.AddWithValue("$id", gameId.Value);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var updatePersonal = connection.CreateCommand())
        {
            updatePersonal.Transaction = (SqliteTransaction)transaction;
            updatePersonal.CommandText = "INSERT INTO ProfileGameState(ProfileId,GameId,Tags) VALUES($profile,$game,$tags) ON CONFLICT(ProfileId,GameId) DO UPDATE SET Tags=excluded.Tags;";
            updatePersonal.Parameters.AddWithValue("$profile", profileId);
            updatePersonal.Parameters.AddWithValue("$game", gameId.Value);
            updatePersonal.Parameters.AddWithValue("$tags", draft.Tags.Trim());
            await updatePersonal.ExecuteNonQueryAsync(cancellationToken);
        }

        var collectionNames = draft.Collection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var collectionName in collectionNames)
        {
            if (collectionName.Length == 0)
            {
                continue;
            }

            await using (var createCollection = connection.CreateCommand())
            {
                createCollection.Transaction = (SqliteTransaction)transaction;
                createCollection.CommandText = "INSERT OR IGNORE INTO ProfileCollections (ProfileId,Name) VALUES ($profile,$name);";
                createCollection.Parameters.AddWithValue("$profile", profileId);
                createCollection.Parameters.AddWithValue("$name", collectionName);
                await createCollection.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var link = connection.CreateCommand())
            {
                link.Transaction = (SqliteTransaction)transaction;
                link.CommandText = """
                    INSERT OR IGNORE INTO ProfileGameCollections (ProfileId,GameId,CollectionId)
                    SELECT $profile,$game,Id FROM ProfileCollections WHERE ProfileId=$profile AND Name = $name;
                    """;
                link.Parameters.AddWithValue("$profile", profileId);
                link.Parameters.AddWithValue("$game", gameId.Value);
                link.Parameters.AddWithValue("$name", collectionName);
                await link.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        if (draft.IsEmulated)
        {
            await UpsertEmulatorCopyAsync(
                connection,
                (SqliteTransaction)transaction,
                gameId.Value,
                romPath,
                executable,
                draft.Arguments.Trim(),
                workingDirectory,
                title,
                cancellationToken);
        }
        else
        {
            await UpsertLocalCopyAsync(
                connection,
                (SqliteTransaction)transaction,
                gameId.Value,
                executable,
                draft.Arguments.Trim(),
                workingDirectory,
                title,
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
        return gameId.Value;
    }


    public Task SetFavoriteAsync(long gameId, bool isFavorite, CancellationToken cancellationToken = default) =>
        SetGameFlagAsync(gameId, "IsFavorite", isFavorite, cancellationToken);

    public Task SetHiddenAsync(long gameId, bool isHidden, CancellationToken cancellationToken = default) =>
        SetGameFlagAsync(gameId, "IsHidden", isHidden, cancellationToken);

    private async Task SetGameFlagAsync(long gameId, string column, bool enabled, CancellationToken cancellationToken)
    {
        var allowedColumn = column == "IsFavorite" ? "IsFavorite" : "IsHidden";
        await using var connection = await OpenAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"INSERT OR IGNORE INTO ProfileGameState(ProfileId,GameId) SELECT $profile,Id FROM Games WHERE Id=$id; UPDATE ProfileGameState SET {allowedColumn} = $value WHERE ProfileId=$profile AND GameId = $id;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$value", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$id", gameId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        MarkLibraryChanged();
    }

    public async Task RecordEpicLaunchAsync(long gameId, long gameCopyId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        var started = UtcNow();
        await using var command = EpicCommand(connection, transaction, """
            UPDATE GameCopies SET LastPlayedAtUtc=$started WHERE Id=$copy AND GameId=$game AND Store='Epic';
            UPDATE GameCopyOwnership SET LastPlayedAtUtc=$started
            WHERE GameCopyId=$copy AND AccountId=(SELECT Id FROM ProviderAccounts WHERE Provider='Epic' AND IsActive=1 LIMIT 1);
            """, ("$game", gameId), ("$copy", gameCopyId), ("$started", started));
        await command.ExecuteNonQueryAsync(cancellationToken);
        transaction.Commit();
        MarkLibraryChanged();
    }

    public async Task RecordManagedLaunchAsync(long gameId, long gameCopyId, string store,
        string expectedAccountExternalId, string expectedLibraryIdentity, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        long accountId;
        await using (var account = connection.CreateCommand())
        {
            account.Transaction = (SqliteTransaction)transaction;
            account.CommandText = """
                SELECT a.Id
                FROM ProviderAccounts a
                WHERE a.Provider=$store AND a.ExternalAccountId=$account AND a.IsActive=1
                  AND COALESCE((SELECT Value FROM Preferences WHERE Key='metadata.libraryIdentity'),'')=$library
                  AND EXISTS(SELECT 1 FROM GameCopies c WHERE c.Id=$copy AND c.GameId=$game AND c.Store=$store)
                LIMIT 1;
                """;
            account.Parameters.AddWithValue("$store", store);
            account.Parameters.AddWithValue("$account", expectedAccountExternalId);
            account.Parameters.AddWithValue("$library", expectedLibraryIdentity);
            account.Parameters.AddWithValue("$copy", gameCopyId);
            account.Parameters.AddWithValue("$game", gameId);
            var result = await account.ExecuteScalarAsync(cancellationToken);
            if (result is null or DBNull)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            accountId = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }

        var playedAt = UtcNow();
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = """
                UPDATE GameCopies SET LastPlayedAtUtc=$played
                WHERE Id=$copy AND GameId=$game AND Store=$store;
                UPDATE GameCopyOwnership SET LastPlayedAtUtc=$played
                WHERE AccountId=$account AND GameCopyId=$copy;
                """;
            update.Parameters.AddWithValue("$played", playedAt);
            update.Parameters.AddWithValue("$copy", gameCopyId);
            update.Parameters.AddWithValue("$game", gameId);
            update.Parameters.AddWithValue("$store", store);
            update.Parameters.AddWithValue("$account", accountId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
    }

    public Task<long> StartSessionAsync(long gameId, long gameCopyId, CancellationToken cancellationToken = default) =>
        StartSessionAsync(gameId, gameCopyId, null, null, cancellationToken);

    public async Task<long> StartSessionAsync(long gameId, long gameCopyId, string? expectedAccountExternalId,
        string? expectedLibraryIdentity, CancellationToken cancellationToken = default, string? profileId = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var capturedProfileId = profileId ?? await GetActiveLocalProfileIdAsync(connection, (SqliteTransaction)transaction, cancellationToken);
        string provider; string? activeAccount; bool present; string libraryIdentity;
        await using (var current = connection.CreateCommand())
        {
            current.Transaction = (SqliteTransaction)transaction;
            current.CommandText = """
                SELECT c.Store,a.ExternalAccountId,COALESCE(o.IsPresent,0),
                       COALESCE((SELECT Value FROM Preferences WHERE Key='metadata.libraryIdentity'),'')
                FROM GameCopies c
                LEFT JOIN ProviderAccounts a ON a.Provider=c.Store AND a.IsActive=1
                LEFT JOIN GameCopyOwnership o ON o.AccountId=a.Id AND o.GameCopyId=c.Id
                WHERE c.Id=$copy AND c.GameId=$game;
                """;
            current.Parameters.AddWithValue("$copy", gameCopyId); current.Parameters.AddWithValue("$game", gameId);
            await using var reader = await current.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("La copia cambió antes de empezar la sesión.");
            provider = reader.GetString(0); activeAccount = reader.IsDBNull(1) ? null : reader.GetString(1);
            present = reader.GetInt64(2) != 0; libraryIdentity = reader.GetString(3);
        }
        if (!string.IsNullOrWhiteSpace(expectedLibraryIdentity)
            && !string.Equals(expectedLibraryIdentity, libraryIdentity, StringComparison.Ordinal))
            throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        if (!string.IsNullOrWhiteSpace(expectedAccountExternalId)
            && (!string.Equals(expectedAccountExternalId, activeAccount, StringComparison.Ordinal) || !present))
            throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
        var capturedAccount = present ? activeAccount : null;
        await using var insert = connection.CreateCommand();
        insert.Transaction = (SqliteTransaction)transaction;
        insert.CommandText = """
            INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,State,Provider,ProviderAccountExternalId,LibraryIdentity,ProfileId)
            VALUES($game,$copy,$started,'Running',$provider,$account,$library,$profile);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$game", gameId); insert.Parameters.AddWithValue("$copy", gameCopyId);
        insert.Parameters.AddWithValue("$started", UtcNow());
        insert.Parameters.AddWithValue("$provider", capturedAccount is null ? DBNull.Value : provider);
        insert.Parameters.AddWithValue("$account", (object?)capturedAccount ?? DBNull.Value);
        insert.Parameters.AddWithValue("$library", libraryIdentity);
        insert.Parameters.AddWithValue("$profile", capturedProfileId);
        var session = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
        return session;
    }

    public async Task CheckpointSessionAsync(long sessionId, long durationSeconds, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE PlaySessions SET DurationSeconds = $seconds WHERE Id = $id AND State = 'Running';";
        command.Parameters.AddWithValue("$seconds", Math.Max(0, durationSeconds));
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task FinishSessionAsync(
        long sessionId,
        long durationSeconds,
        string state,
        CancellationToken cancellationToken = default)
    {
        var finalState = state is "Finished" or "Failed" or "Interrupted" ? state : "Interrupted";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE PlaySessions SET DurationSeconds = $seconds, EndedAtUtc = $ended, State = $state
            WHERE Id = $id AND State = 'Running';
            """;
        command.Parameters.AddWithValue("$seconds", Math.Max(0, durationSeconds));
        command.Parameters.AddWithValue("$ended", UtcNow());
        command.Parameters.AddWithValue("$state", finalState);
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        MarkLibraryChanged();
    }

    // A game's total for one local profile, counted as the game list counts it: this profile's local sessions (not those the
    // store's own playtime already covers) plus every copy's playtime from its store.
    public async Task<long> GetGamePlaytimeForProfileAsync(long gameId, string profileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE((SELECT SUM(s.DurationSeconds) FROM PlaySessions s
                             WHERE s.GameId = $game AND s.ProfileId = $profile
                               AND s.State IN ('Running', 'Finished', 'Interrupted')
                               AND NOT EXISTS(SELECT 1 FROM GameCopies remote WHERE remote.Id = s.GameCopyId AND remote.PlaytimeState IN ('Available','Stale'))), 0)
                 + COALESCE((SELECT SUM(c.PlaytimeSeconds) FROM GameCopies c WHERE c.GameId = $game), 0);
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$profile", profileId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L, CultureInfo.InvariantCulture);
    }

    public Task<ProfileData> GetProfileAsync(CancellationToken cancellationToken = default, int resumeAfterDays = 90) =>
        GetProfileForGamesAsync(null, cancellationToken, resumeAfterDays);

    public async Task<ProfileData> GetProfileForGamesAsync(IReadOnlyCollection<long>? gameIds,
        CancellationToken cancellationToken = default, int resumeAfterDays = 90)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        await using (var createScope = connection.CreateCommand())
        {
            createScope.CommandText = "CREATE TEMP TABLE IF NOT EXISTS ProfileScope (Id INTEGER PRIMARY KEY) WITHOUT ROWID; DELETE FROM temp.ProfileScope;";
            await createScope.ExecuteNonQueryAsync(cancellationToken);
        }
        if (gameIds is not null)
        {
            await using var addScope = connection.CreateCommand();
            addScope.CommandText = "INSERT OR IGNORE INTO ProfileScope(Id) VALUES($id);";
            var idParameter = addScope.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Integer);
            using var transaction = connection.BeginTransaction();
            addScope.Transaction = transaction;
            addScope.Prepare();
            foreach (var gameId in gameIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                idParameter.Value = gameId;
                await addScope.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        var scoped = gameIds is not null;
        await using var statsCommand = connection.CreateCommand();
        statsCommand.CommandText = $"""
            SELECT (SELECT COUNT(*) FROM Games g WHERE $scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id)),
                   COALESCE((SELECT SUM(s.DurationSeconds) FROM PlaySessions s WHERE s.State IN ('Running', 'Finished', 'Interrupted')
                       AND (s.ProfileId=$profile)
                       AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=s.GameId))
                       AND NOT EXISTS(SELECT 1 FROM GameCopies remote WHERE remote.Id=s.GameCopyId AND remote.PlaytimeState IN ('Available','Stale'))), 0)
                       + COALESCE((SELECT SUM(copy.PlaytimeSeconds) FROM GameCopies copy WHERE $scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId)), 0),
                   (SELECT COUNT(*) FROM PlaySessions session WHERE session.State IN ('Running', 'Finished', 'Interrupted')
                       AND (session.ProfileId=$profile)
                       AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=session.GameId))),
                   (SELECT COUNT(*) FROM PlaySessions
                    WHERE State IN ('Running', 'Finished', 'Interrupted') AND StartedAtUtc >= $cutoff
                      AND (PlaySessions.ProfileId=$profile)
                      AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=PlaySessions.GameId))),
                   (SELECT COUNT(DISTINCT state.DefinitionId)
                    FROM AchievementPlayerStates state
                    JOIN AchievementDefinitions definition ON definition.Id=state.DefinitionId AND definition.IsActive=1
                    JOIN AchievementCatalogs catalog ON catalog.Id=definition.CatalogId
                    JOIN ProviderAccounts account ON account.Id=state.ProviderAccountId
                    JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id AND sync.Mode=state.Mode
                    WHERE state.State='Unlocked' AND sync.ProgressReadState='Current'
                      AND (state.Mode='Default' OR (catalog.Provider='RetroAchievements' AND state.Mode IN ('Softcore','Hardcore')))
                      AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM AchievementCatalogCopies link
                        JOIN GameCopies copy ON copy.Id=link.GameCopyId JOIN ProfileScope scope ON scope.Id=copy.GameId
                        WHERE link.CatalogId=catalog.Id) OR EXISTS(SELECT 1 FROM AchievementCatalogTitles titleLink
                        JOIN AchievementTitles title ON title.Id=titleLink.TitleId JOIN AchievementTitleBindings binding ON binding.TitleId=title.Id
                        LEFT JOIN GameCopies copy ON copy.Id=binding.GameCopyId JOIN ProfileScope scope ON scope.Id=COALESCE(binding.GameId,copy.GameId)
                        WHERE titleLink.CatalogId=catalog.Id))
                      AND account.ExternalAccountId=COALESCE(
                        (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                        (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))),
                   (SELECT COUNT(DISTINCT definition.Id)
                    FROM AchievementDefinitions definition
                    JOIN AchievementCatalogs catalog ON catalog.Id=definition.CatalogId
                    JOIN ProviderAccounts account ON account.Provider=catalog.Provider
                    JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id
                    WHERE definition.IsActive=1 AND sync.ProgressReadState='Current'
                      AND (sync.Mode='Default' OR (catalog.Provider='RetroAchievements' AND sync.Mode IN ('Softcore','Hardcore')))
                      AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM AchievementCatalogCopies link
                        JOIN GameCopies copy ON copy.Id=link.GameCopyId JOIN ProfileScope scope ON scope.Id=copy.GameId
                        WHERE link.CatalogId=catalog.Id) OR EXISTS(SELECT 1 FROM AchievementCatalogTitles titleLink
                        JOIN AchievementTitles title ON title.Id=titleLink.TitleId JOIN AchievementTitleBindings binding ON binding.TitleId=title.Id
                        LEFT JOIN GameCopies copy ON copy.Id=binding.GameCopyId JOIN ProfileScope scope ON scope.Id=COALESCE(binding.GameId,copy.GameId)
                        WHERE titleLink.CatalogId=catalog.Id))
                      AND account.ExternalAccountId=COALESCE(
                        (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                        (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))),
                   (SELECT COUNT(DISTINCT Completed.GameId) FROM (
                        SELECT copy.GameId
                        FROM AchievementPlayerAwards award
                        JOIN AchievementCatalogs catalog ON catalog.Id=award.CatalogId
                        JOIN ProviderAccounts account ON account.Id=award.ProviderAccountId
                        JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id AND sync.Mode='Default'
                        JOIN AchievementCatalogCopies link ON link.CatalogId=catalog.Id
                        JOIN GameCopies copy ON copy.Id=link.GameCopyId
                        WHERE catalog.Provider='Epic' AND LOWER(award.AwardType)='platinum' AND sync.ProgressReadState='Current'
                          AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId))
                          AND account.ExternalAccountId=COALESCE(
                            (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                            (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
                        UNION
                        SELECT COALESCE(binding.GameId,boundCopy.GameId) AS GameId
                        FROM AchievementCatalogTitles catalogTitle
                        JOIN AchievementCatalogs catalog ON catalog.Id=catalogTitle.CatalogId AND catalog.Provider='RetroAchievements'
                        JOIN AchievementTitles title ON title.Id=catalogTitle.TitleId
                        JOIN AchievementTitleBindings binding ON binding.TitleId=title.Id
                        LEFT JOIN GameCopies boundCopy ON boundCopy.Id=binding.GameCopyId
                        JOIN ProviderAccounts account ON account.Provider=catalog.Provider
                        WHERE catalogTitle.SetRole='Main' AND catalogTitle.IsOfficial=1 AND catalogTitle.EligibleForCompletion=1
                          AND COALESCE(binding.GameId,boundCopy.GameId) IS NOT NULL
                          AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=COALESCE(binding.GameId,boundCopy.GameId)))
                          AND account.ExternalAccountId=COALESCE(
                            (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                            (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
                          AND EXISTS(
                            SELECT 1 FROM AchievementSyncStates modeSync
                            WHERE modeSync.ProviderAccountId=account.Id AND modeSync.CatalogId=catalog.Id
                              AND modeSync.Mode IN ('Softcore','Hardcore') AND modeSync.ProgressReadState='Current'
                              AND (SELECT COUNT(*) FROM AchievementDefinitions definition WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1)>0
                              AND (SELECT COUNT(*) FROM AchievementDefinitions definition WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1)=
                                  (SELECT COUNT(*) FROM AchievementDefinitions definition
                                   JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id AND state.ProviderAccountId=account.Id
                                        AND state.Mode=modeSync.Mode AND state.State='Unlocked'
                                   WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1))
                    ) Completed);
            """;
        statsCommand.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-365).ToString("O", CultureInfo.InvariantCulture));
        statsCommand.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
        statsCommand.Parameters.AddWithValue("$profile", profileId);
        int games;
        long seconds;
        int sessions;
        int yearSessions;
        int achievementsUnlocked;
        int achievementsTotal;
        int platinumGames;
        await using (var reader = await statsCommand.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            games = reader.GetInt32(0);
            seconds = reader.GetInt64(1);
            sessions = reader.GetInt32(2);
            yearSessions = reader.GetInt32(3);
            achievementsUnlocked = reader.GetInt32(4);
            achievementsTotal = reader.GetInt32(5);
            platinumGames = reader.GetInt32(6);
        }

        resumeAfterDays = Math.Clamp(resumeAfterDays, 30, 180);
        var localActivity = await ReadLocalGameActivityAsync(connection, profileId, cancellationToken);
        var recent = await GetLocalActivityRankedGamesAsync(connection, profileId, mostPlayed: false, scoped,
            localActivity, cancellationToken: cancellationToken);
        var mostPlayed = await GetLocalActivityRankedGamesAsync(connection, profileId, mostPlayed: true, scoped,
            localActivity, cancellationToken: cancellationToken);
        var gamesToResume = await GetLocalActivityRankedGamesAsync(connection, profileId, mostPlayed: false, scoped,
            localActivity, DateTimeOffset.UtcNow.AddDays(-resumeAfterDays), cancellationToken);
        var pendingLocalGames = await GetPendingLocalGamesAsync(connection, profileId, scoped, cancellationToken);
        var activity = await ReadActivityAsync(connection, ActivityPeriod.Year, cancellationToken, scoped);
        var hundredPercentGames = await GetAchievementHundredPercentGamesAsync(connection, cancellationToken, scoped);
        await using var providerTimeCommand = connection.CreateCommand();
        providerTimeCommand.CommandText = "SELECT COALESCE(SUM(copy.PlaytimeSeconds),0) FROM GameCopies copy WHERE $scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId);";
        providerTimeCommand.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
        var providerSeconds = Convert.ToInt64(await providerTimeCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        var mostPlayedOverall = await GetMostPlayedOverallAsync(connection, profileId, scoped, localActivity, cancellationToken);
        var recentlyPlayedOverall = await GetRecentlyPlayedOverallAsync(connection, profileId, scoped, cancellationToken);
        var achievementSummary = await GetAchievementGameSummariesAsync(connection, profileId, scoped, cancellationToken);
        var rarestAchievements = await GetRarestAchievementUnlocksAsync(connection, cancellationToken, scoped);
        var trophyCounts = await GetAchievementTrophyCountsAsync(connection, cancellationToken, scoped);
        var storeBreakdown = await GetStoreBreakdownAsync(connection, profileId, scoped, games, cancellationToken);
        var (topGenres, topGenresFromTags) = await GetTopGenresAsync(connection, profileId, scoped, cancellationToken);
        var health = await GetLibraryHealthAndHabitsAsync(connection, profileId, scoped, cancellationToken);
        var heroBackdrop = mostPlayedOverall.Select(item => item.Game.HeroArtworkSource).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path))
            ?? mostPlayed.Select(item => item.Game.HeroArtworkSource).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path))
            ?? recentlyPlayedOverall.Select(game => game.HeroArtworkSource).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));

        return new ProfileData(games, seconds, sessions, yearSessions, recent, mostPlayed, activity,
            achievementsUnlocked, achievementsTotal, hundredPercentGames)
        {
            LocalSessionSeconds = localActivity.Values
                .Where(item => gameIds is null || gameIds.Contains(item.GameId))
                .Sum(item => item.TrackedSeconds),
            RemoteProviderSeconds = providerSeconds,
            GamesToResume = gamesToResume,
            PendingLocalGames = pendingLocalGames,
            MostPlayedOverall = mostPlayedOverall,
            RecentlyPlayedOverall = recentlyPlayedOverall,
            TopAchievementGames = achievementSummary.TopGames,
            ClosestToCompletionGames = achievementSummary.ClosestToCompletion,
            CompletedAchievementGames = achievementSummary.CompletedGames,
            RarestAchievements = rarestAchievements,
            StoreBreakdown = storeBreakdown,
            TopGenres = topGenres,
            TopGenresFromTags = topGenresFromTags,
            InstalledGamesCount = health.InstalledGames,
            FavoriteGamesCount = health.FavoriteGames,
            PlayedGamesCount = health.PlayedGames,
            CollectionsCount = health.CollectionsCount,
            CapturesCount = health.CapturesCount,
            GamesWithAchievementsCount = achievementSummary.GamesWithAchievementsCount,
            AverageAchievementCompletion = achievementSummary.AverageCompletion,
            LongestSessionSeconds = health.LongestSessionSeconds,
            AverageSessionSeconds = health.AverageSessionSeconds,
            ActivePlayDaysLastYear = health.ActivePlayDaysLastYear,
            CurrentPlayStreakDays = health.CurrentStreakDays,
            BestPlayStreakDays = health.BestStreakDays,
            HeroBackdropSource = heroBackdrop,
            RecentAchievements = await GetRecentAchievementUnlocksAsync(connection, cancellationToken, scoped),
            AchievementsHundredPercentGames = hundredPercentGames,
            TrophyGoldUnlocked = trophyCounts.GoldUnlocked,
            TrophyGoldTotal = trophyCounts.GoldTotal,
            TrophySilverUnlocked = trophyCounts.SilverUnlocked,
            TrophySilverTotal = trophyCounts.SilverTotal,
            TrophyBronzeUnlocked = trophyCounts.BronzeUnlocked,
            TrophyBronzeTotal = trophyCounts.BronzeTotal,
            EpicAchievementXp = await GetEpicAchievementXpAsync(connection, cancellationToken, scoped),
            EpicOfficialPlatinumAwards = platinumGames,
            AchievementSyncPending = await GetAchievementSyncPendingAsync(connection, cancellationToken, scoped)
        };
    }

    public async Task<string?> GetPreferenceAsync(string key, CancellationToken cancellationToken = default)
    {
        if (profiles is not null && ProfileDirectory.IsMachinePreference(key)) return await profiles.GetPreferenceAsync(key, cancellationToken);
        await using var connection = IsDeviceCredential(key) ? await OpenCredentialsAsync(cancellationToken) : await OpenAsync(cancellationToken);
        if (ProfilePreferencePolicy.IsProfilePreference(key))
        {
            var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
            return await GetProfilePreferenceAsync(connection, null, profileId, key, cancellationToken);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT Value FROM {PreferenceTable(key)} WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllPreferencesAsync(CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var connection = await OpenAsync(cancellationToken))
        {
            var activeProfileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT Key, Value FROM Preferences;";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var key = reader.GetString(0);
                    if (ProfilePreferencePolicy.IsProfilePreference(key)) continue;
                    if (profiles is not null && ProfileDirectory.IsMachinePreference(key)) continue;
                    values[key] = reader.GetString(1);
                }
            }
            await using (var profileCommand = connection.CreateCommand())
            {
                profileCommand.CommandText = "SELECT Key, Value FROM ProfilePreferences WHERE ProfileId = $profile;";
                profileCommand.Parameters.AddWithValue("$profile", activeProfileId);
                await using var reader = await profileCommand.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var key = reader.GetString(0);
                    if (!ProfilePreferencePolicy.IsProfilePreference(key)) continue;
                    if (profiles is not null && ProfileDirectory.IsMachinePreference(key)) continue;
                    values[key] = reader.GetString(1);
                }
            }
        }
        if (profiles is not null)
        {
            foreach (var (key, value) in await profiles.GetAllPreferencesAsync(cancellationToken))
                if (ProfileDirectory.IsMachinePreference(key)) values[key] = value;
        }
        if (PortableCredentialsPath is { } credentialPath && File.Exists(credentialPath))
        {
            await using var connection = await OpenCredentialsAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Key,Value FROM device_auth.Preferences;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) values[reader.GetString(0)] = reader.GetString(1);
        }
        return values;
    }

    public async Task SetPreferenceAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        if (profiles is not null && ProfileDirectory.IsMachinePreference(key)) { await profiles.SetPreferenceAsync(key, value, cancellationToken); return; }
        if (profiles is not null && key == "profile.displayName")
            await profiles.EnsureNameAvailableAsync(await GetActiveLocalProfileIdAsync(cancellationToken), value, cancellationToken);
        await using (var connection = IsDeviceCredential(key) ? await OpenCredentialsAsync(cancellationToken) : await OpenAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await SetPreferenceWithinTransactionAsync(connection, (SqliteTransaction)transaction, key, value, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        if (key is "profile.displayName" or "profile.avatarPath") await SyncProfileIdentityAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string?>> GetProfilePreferencesAsync(
        string profileId, IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(keys);
        var requestedKeys = keys.Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal).ToArray();
        await using var connection = await OpenAsync(cancellationToken);
        var result = new Dictionary<string, string?>(requestedKeys.Length, StringComparer.Ordinal);
        foreach (var key in requestedKeys)
            result[key] = await GetProfilePreferenceAsync(connection, null, profileId, key, cancellationToken);
        return result;
    }

    public async Task SetProfilePreferenceAsync(
        string profileId, string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        if (!ProfilePreferencePolicy.IsProfilePreference(key))
            throw new ArgumentException("The preference is not scoped to a local profile.", nameof(key));
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetProfilePreferenceAsync(connection, (SqliteTransaction)transaction, profileId, key, value, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetPreferencesAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken = default)
    {
        if (values.Count == 0) return;
        var library = values.Where(pair => profiles is null || !ProfileDirectory.IsMachinePreference(pair.Key)).ToArray();
        var machine = values.Where(pair => profiles is not null && ProfileDirectory.IsMachinePreference(pair.Key)).ToArray();
        if (library.Length > 0)
        {
            if (profiles is not null && library.FirstOrDefault(pair => pair.Key == "profile.displayName") is { Key: not null } name)
                await profiles.EnsureNameAvailableAsync(await GetActiveLocalProfileIdAsync(cancellationToken), name.Value, cancellationToken);
            await using (var connection = library.Any(item => IsDeviceCredential(item.Key))
                ? await OpenCredentialsAsync(cancellationToken) : await OpenAsync(cancellationToken))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
            {
                foreach (var (key, value) in library)
                    await SetPreferenceWithinTransactionAsync(connection, (SqliteTransaction)transaction, key, value, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
        }
        if (machine.Length > 0)
            await profiles!.SetPreferencesAsync(machine, cancellationToken);
        if (library.Any(pair => pair.Key is "profile.displayName" or "profile.avatarPath")) await SyncProfileIdentityAsync(cancellationToken);
    }

    public async Task DeletePreferencesAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        var all = keys.ToArray();
        var library = all.Where(key => profiles is null || !ProfileDirectory.IsMachinePreference(key)).ToArray();
        var machine = all.Where(key => profiles is not null && ProfileDirectory.IsMachinePreference(key)).ToArray();
        if (library.Length > 0)
        {
            await using var connection = library.Any(IsDeviceCredential)
                ? await OpenCredentialsAsync(cancellationToken) : await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var key in library)
                await DeletePreferenceWithinTransactionAsync(connection, (SqliteTransaction)transaction, key, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        if (machine.Length > 0)
            await profiles!.DeletePreferencesAsync(machine, cancellationToken);
        if (library.Any(key => key is "profile.displayName" or "profile.avatarPath")) await SyncProfileIdentityAsync(cancellationToken);
    }

    public async Task<SteamSyncReport> UpsertSteamGamesAsync(
        IReadOnlyList<SteamOwnedGame> steamGames,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        if (steamId.Length != 17 || !ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericSteamId) || numericSteamId == 0)
            throw new InvalidOperationException("Steam devolvió un SteamID64 no válido. Vuelve a conectar Steam.");
        if (steamGames.Any(game => game.AppId == 0 || string.IsNullOrWhiteSpace(game.Name) || game.PlaytimeSeconds < 0)
            || steamGames.Select(game => game.AppId).Distinct().Count() != steamGames.Count)
            throw new InvalidOperationException("Steam devolvió una biblioteca incompleta o duplicada. Se conservan los datos anteriores.");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var now = UtcNow();
        var runId = Guid.NewGuid().ToString("N");
        await using (var deactivate = connection.CreateCommand())
        {
            deactivate.Transaction = (SqliteTransaction)transaction;
            deactivate.CommandText = "UPDATE ProviderAccounts SET IsActive=0 WHERE Provider='Steam';";
            await deactivate.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var account = connection.CreateCommand())
        {
            account.Transaction = (SqliteTransaction)transaction;
            account.CommandText = "INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('Steam',$id,$name,1) ON CONFLICT(Provider,ExternalAccountId) DO UPDATE SET DisplayName=excluded.DisplayName,IsActive=1;";
            account.Parameters.AddWithValue("$id", steamId); account.Parameters.AddWithValue("$name", steamId);
            await account.ExecuteNonQueryAsync(cancellationToken);
        }
        long accountId;
        await using (var findAccount = connection.CreateCommand())
        {
            findAccount.Transaction = (SqliteTransaction)transaction;
            findAccount.CommandText = "SELECT Id FROM ProviderAccounts WHERE Provider='Steam' AND ExternalAccountId=$id;";
            findAccount.Parameters.AddWithValue("$id", steamId);
            accountId = Convert.ToInt64(await findAccount.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }
        await using (var absent = connection.CreateCommand())
        {
            absent.Transaction = (SqliteTransaction)transaction;
            absent.CommandText = "UPDATE GameCopyOwnership SET IsPresent=0 WHERE AccountId=$account;";
            absent.Parameters.AddWithValue("$account", accountId);
            await absent.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var projection = connection.CreateCommand())
        {
            projection.Transaction = (SqliteTransaction)transaction;
            projection.CommandText = """
                UPDATE GameCopies SET
                    PlaytimeSeconds=COALESCE((SELECT o.PlaytimeSeconds FROM GameCopyOwnership o WHERE o.AccountId=$account AND o.GameCopyId=GameCopies.Id),0),
                    PlaytimeObservedAtUtc=(SELECT o.PlaytimeObservedAtUtc FROM GameCopyOwnership o WHERE o.AccountId=$account AND o.GameCopyId=GameCopies.Id),
                    PlaytimeState=CASE WHEN EXISTS(SELECT 1 FROM GameCopyOwnership o WHERE o.AccountId=$account AND o.GameCopyId=GameCopies.Id AND o.PlaytimeSeconds IS NOT NULL) THEN 'Stale' ELSE 'Unknown' END,
                    LastPlayedAtUtc=(SELECT o.LastPlayedAtUtc FROM GameCopyOwnership o WHERE o.AccountId=$account AND o.GameCopyId=GameCopies.Id)
                WHERE Store='Steam';
                """;
            projection.Parameters.AddWithValue("$account", accountId);
            await projection.ExecuteNonQueryAsync(cancellationToken);
        }
        var added = 0;
        var linked = 0;
        var updated = 0;

        foreach (var steamGame in steamGames)
        {
            var appId = steamGame.AppId.ToString(CultureInfo.InvariantCulture);
            long? gameId;
            long? copyId;
            await using (var existingCopy = connection.CreateCommand())
            {
                existingCopy.Transaction = (SqliteTransaction)transaction;
                existingCopy.CommandText = "SELECT Id,GameId FROM GameCopies WHERE Store = 'Steam' AND ExternalId = $appId ORDER BY Id LIMIT 2;";
                existingCopy.Parameters.AddWithValue("$appId", appId);
                await using var reader = await existingCopy.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    copyId = reader.GetInt64(0); gameId = reader.GetInt64(1);
                    if (await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Hay varias copias de un AppID de Steam. No se aplicó la biblioteca.");
                }
                else { copyId = null; gameId = null; }
            }

            if (gameId is not null)
            {
                updated++;
            }
            else
            {
                var launchUri = $"steam://rungameid/{appId}";
                await using var insertGame = connection.CreateCommand();
                insertGame.Transaction = (SqliteTransaction)transaction;
                insertGame.CommandText = """
                    INSERT INTO Games (Title, Platform, ExecutablePath, AddedAtUtc)
                    VALUES ($title, 'Steam', $launch, $added);
                    SELECT last_insert_rowid();
                    """;
                insertGame.Parameters.AddWithValue("$title", steamGame.Name);
                insertGame.Parameters.AddWithValue("$launch", launchUri);
                insertGame.Parameters.AddWithValue("$added", UtcNow());
                gameId = Convert.ToInt64(await insertGame.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
                added++;
            }

            var launchTarget = $"steam://rungameid/{appId}";
            object lastPlayedAt = steamGame.LastPlayedAtUtc is null
                ? DBNull.Value
                : steamGame.LastPlayedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture);
            await using (var writeCopy = connection.CreateCommand())
            {
                writeCopy.Transaction = (SqliteTransaction)transaction;
                writeCopy.CommandText = copyId is null ? """
                    INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds,PlaytimeState,PlaytimeObservedAtUtc,
                        LastPlayedAtUtc,LastSyncedAtUtc,IconUrl,SourceTitle,EvidenceKind)
                    VALUES($game,'Steam',$appId,$launch,$playtime,'Available',$synced,$lastPlayed,$synced,$icon,$title,'OwnedInAccount');
                    SELECT last_insert_rowid();
                    """ : """
                    UPDATE GameCopies SET LaunchTarget=$launch,PlaytimeSeconds=$playtime,PlaytimeState='Available',
                        PlaytimeObservedAtUtc=$synced,LastPlayedAtUtc=$lastPlayed,LastSyncedAtUtc=$synced,IconUrl=$icon,
                        EvidenceKind=CASE WHEN COALESCE(EvidenceKind,'')='' THEN 'OwnedInAccount' ELSE EvidenceKind END
                    WHERE Id=$copy;
                    SELECT $copy;
                    """;
                writeCopy.Parameters.AddWithValue("$game", gameId!.Value);
                writeCopy.Parameters.AddWithValue("$copy", copyId ?? (object)DBNull.Value);
                writeCopy.Parameters.AddWithValue("$appId", appId);
                writeCopy.Parameters.AddWithValue("$launch", launchTarget);
                writeCopy.Parameters.AddWithValue("$playtime", steamGame.PlaytimeSeconds);
                writeCopy.Parameters.AddWithValue("$lastPlayed", lastPlayedAt);
                writeCopy.Parameters.AddWithValue("$synced", now);
                writeCopy.Parameters.AddWithValue("$icon", (object?)steamGame.IconUrl ?? DBNull.Value);
                writeCopy.Parameters.AddWithValue("$title", steamGame.Name);
                copyId = Convert.ToInt64(await writeCopy.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await using (var ownership = connection.CreateCommand())
            {
                ownership.Transaction = (SqliteTransaction)transaction;
                ownership.CommandText = """
                    INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId,
                        PlaytimeSeconds,PlaytimeObservedAtUtc,LastPlayedAtUtc,IsFamilyShared,OwnerSteamIds)
                    VALUES($account,$copy,1,$now,$run,$playtime,$now,$lastPlayed,$shared,$owners)
                    ON CONFLICT(AccountId,GameCopyId) DO UPDATE SET IsPresent=1,LastSeenAtUtc=excluded.LastSeenAtUtc,
                        LastCompleteSyncId=excluded.LastCompleteSyncId,PlaytimeSeconds=excluded.PlaytimeSeconds,
                        PlaytimeObservedAtUtc=excluded.PlaytimeObservedAtUtc,LastPlayedAtUtc=excluded.LastPlayedAtUtc,
                        IsFamilyShared=excluded.IsFamilyShared,OwnerSteamIds=excluded.OwnerSteamIds;
                    """;
                ownership.Parameters.AddWithValue("$account", accountId);
                ownership.Parameters.AddWithValue("$copy", copyId.Value);
                ownership.Parameters.AddWithValue("$now", now);
                ownership.Parameters.AddWithValue("$run", runId);
                ownership.Parameters.AddWithValue("$playtime", steamGame.PlaytimeSeconds);
                ownership.Parameters.AddWithValue("$lastPlayed", lastPlayedAt);
                ownership.Parameters.AddWithValue("$shared", steamGame.IsFamilyShared ? 1 : 0);
                ownership.Parameters.AddWithValue("$owners", System.Text.Json.JsonSerializer.Serialize(steamGame.OwnerSteamIds ?? []));
                await ownership.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var completed = connection.CreateCommand())
        {
            completed.Transaction = (SqliteTransaction)transaction;
            completed.CommandText = "INSERT INTO ProviderSyncRuns(Id,AccountId,CompletedAtUtc,ItemsCount) VALUES($run,$account,$now,$count); UPDATE ProviderAccounts SET LastSuccessfulSyncUtc=$now WHERE Id=$account;";
            completed.Parameters.AddWithValue("$run", runId);
            completed.Parameters.AddWithValue("$account", accountId);
            completed.Parameters.AddWithValue("$now", now);
            completed.Parameters.AddWithValue("$count", steamGames.Count);
            await completed.ExecuteNonQueryAsync(cancellationToken);
        }

        await AutoMergeCrossStoreDuplicatesWithinTransactionAsync(connection, (SqliteTransaction)transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
        return new SteamSyncReport(added, linked, updated, steamGames.Count);
    }

    public async Task<InstalledImportReport> UpsertInstalledGamesAsync(
        IReadOnlyList<InstalledGameImport> importedGames,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var added = 0;
        var linked = 0;
        var updated = 0;

        var accountMatches = await FindAccountCopiesForInstallationsAsync(connection, (SqliteTransaction)transaction,
            importedGames, cancellationToken);
        foreach (var imported in importedGames)
        {
            if (imported.Store is not ("Epic" or "GOG" or "EA" or "Ubisoft" or "Rockstar" or "BattleNet" or "Xbox" or "Itch")
                || string.IsNullOrWhiteSpace(imported.ExternalId)
                || string.IsNullOrWhiteSpace(imported.Name)
                || string.IsNullOrWhiteSpace(imported.LaunchTarget))
            {
                continue;
            }

            long? gameId = null;
            string? matchedExternalId = null;
            await using (var existingCopy = connection.CreateCommand())
            {
                existingCopy.Transaction = (SqliteTransaction)transaction;
                existingCopy.CommandText = imported.Store == "Xbox"
                    ? "SELECT GameId, ExternalId FROM GameCopies WHERE Store='Xbox' AND (ExternalId=$external OR ($namespace IS NOT NULL AND ProviderNamespace=$namespace) OR ($catalog IS NOT NULL AND CatalogItemId=$catalog)) ORDER BY ExternalId=$external DESC, Id LIMIT 2;"
                    : "SELECT GameId, ExternalId FROM GameCopies WHERE Store=$store AND ExternalId=$external AND ($store<>'Epic' OR $namespace IS NULL OR ProviderNamespace IS NULL OR (ProviderNamespace=$namespace AND CatalogItemId=$catalog)) ORDER BY Id LIMIT 2;";
                existingCopy.Parameters.AddWithValue("$store", imported.Store);
                existingCopy.Parameters.AddWithValue("$external", imported.ExternalId);
                existingCopy.Parameters.AddWithValue("$namespace",(object?)imported.ProviderNamespace??DBNull.Value);
                existingCopy.Parameters.AddWithValue("$catalog",(object?)imported.CatalogItemId??DBNull.Value);
                await using var reader=await existingCopy.ExecuteReaderAsync(cancellationToken);
                if(await reader.ReadAsync(cancellationToken))
                {
                    gameId = reader.GetInt64(0);
                    matchedExternalId = reader.GetString(1);
                }
                if(await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Hay varias copias de un identificador de tienda. El escaneo se conserva sin fusionarlas.");
            }

            var existingExternalId = matchedExternalId ?? imported.ExternalId;
            string? catalogItemId = imported.CatalogItemId;
            if (gameId is null && accountMatches.TryGetValue((imported.Store, imported.ExternalId), out var match))
            {
                gameId = match.GameId;
                existingExternalId = match.ExternalId;
                catalogItemId = match.ExternalId;
                linked++;
            }
            else if (gameId is not null)
            {
                updated++;
            }

            if (gameId is not null)
            {
                await using var updateCopy = connection.CreateCommand();
                updateCopy.Transaction = (SqliteTransaction)transaction;
                updateCopy.CommandText = """
                    UPDATE GameCopies SET
                        ExternalId=$localExternal,
                        LaunchTarget=CASE WHEN InstallBackend IS NULL THEN $launch ELSE LaunchTarget END,
                        Arguments=CASE WHEN InstallBackend IS NULL THEN $arguments ELSE Arguments END,
                        WorkingDirectory=CASE WHEN InstallBackend IS NULL THEN $working ELSE WorkingDirectory END,
                        LastSyncedAtUtc=$synced,
                        InstallState=CASE WHEN InstallBackend IS NULL THEN 'Installed' ELSE InstallState END,
                        EvidenceKind=CASE WHEN EvidenceKind='SubscriptionCatalog' THEN EvidenceKind ELSE 'InstalledManifest' END,
                        InstallationObservedAtUtc=CASE WHEN InstallBackend IS NULL THEN $synced ELSE InstallationObservedAtUtc END,
                        ProviderNamespace=COALESCE($namespace,ProviderNamespace),CatalogItemId=COALESCE($catalog,CatalogItemId),
                        ArtifactId=COALESCE($artifact,ArtifactId),
                        CoverUrl=COALESCE($cover,CoverUrl)
                    WHERE Store=$store AND ExternalId=$external AND GameId=$game;
                    """;
                updateCopy.Parameters.AddWithValue("$launch", imported.LaunchTarget);
                updateCopy.Parameters.AddWithValue("$arguments", imported.Arguments);
                updateCopy.Parameters.AddWithValue("$working", imported.WorkingDirectory);
                updateCopy.Parameters.AddWithValue("$synced", UtcNow());
                updateCopy.Parameters.AddWithValue("$store", imported.Store);
                updateCopy.Parameters.AddWithValue("$external", existingExternalId);
                updateCopy.Parameters.AddWithValue("$localExternal", imported.ExternalId);
                updateCopy.Parameters.AddWithValue("$game", gameId.Value);
                updateCopy.Parameters.AddWithValue("$namespace",(object?)imported.ProviderNamespace??DBNull.Value);
                updateCopy.Parameters.AddWithValue("$catalog", (object?)catalogItemId ?? DBNull.Value);
                updateCopy.Parameters.AddWithValue("$artifact", imported.Store=="Epic" && imported.ProviderNamespace is not null && imported.CatalogItemId is not null ? imported.ExternalId : DBNull.Value);
                updateCopy.Parameters.AddWithValue("$cover", (object?)SafeHttpsUrl(imported.CoverUrl) ?? DBNull.Value);
                await updateCopy.ExecuteNonQueryAsync(cancellationToken);
                continue;
            }

            await using var insertGame = connection.CreateCommand();
            insertGame.Transaction = (SqliteTransaction)transaction;
            insertGame.CommandText = """
                INSERT INTO Games (Title, Platform, ExecutablePath, Arguments, WorkingDirectory, AddedAtUtc)
                VALUES ($title, $store, $launch, $arguments, $working, $added);
                SELECT last_insert_rowid();
                """;
            insertGame.Parameters.AddWithValue("$title", imported.Name);
            insertGame.Parameters.AddWithValue("$store", imported.Store);
            insertGame.Parameters.AddWithValue("$launch", imported.LaunchTarget);
            insertGame.Parameters.AddWithValue("$arguments", imported.Arguments);
            insertGame.Parameters.AddWithValue("$working", imported.WorkingDirectory);
            insertGame.Parameters.AddWithValue("$added", UtcNow());
            gameId = Convert.ToInt64(await insertGame.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            added++;

            await using var insertCopy = connection.CreateCommand();
            insertCopy.Transaction = (SqliteTransaction)transaction;
            insertCopy.CommandText = """
                INSERT INTO GameCopies (
                    GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory, LastSyncedAtUtc,InstallState,InstallationObservedAtUtc,ProviderNamespace,CatalogItemId,ArtifactId,SourceTitle,CoverUrl,EvidenceKind)
                VALUES ($game, $store, $external, $launch, $arguments, $working, $synced,'Installed',$synced,$namespace,$catalog,$artifact,$title,$cover,'InstalledManifest');
                """;
            insertCopy.Parameters.AddWithValue("$game", gameId!.Value);
            insertCopy.Parameters.AddWithValue("$store", imported.Store);
            insertCopy.Parameters.AddWithValue("$external", imported.ExternalId);
            insertCopy.Parameters.AddWithValue("$launch", imported.LaunchTarget);
            insertCopy.Parameters.AddWithValue("$arguments", imported.Arguments);
            insertCopy.Parameters.AddWithValue("$working", imported.WorkingDirectory);
            insertCopy.Parameters.AddWithValue("$synced", UtcNow());
            insertCopy.Parameters.AddWithValue("$namespace",(object?)imported.ProviderNamespace??DBNull.Value);
            insertCopy.Parameters.AddWithValue("$catalog",(object?)imported.CatalogItemId??DBNull.Value);
            insertCopy.Parameters.AddWithValue("$artifact", imported.Store=="Epic" && imported.ProviderNamespace is not null && imported.CatalogItemId is not null ? imported.ExternalId : DBNull.Value);
            insertCopy.Parameters.AddWithValue("$title", imported.Name);
            insertCopy.Parameters.AddWithValue("$cover", (object?)SafeHttpsUrl(imported.CoverUrl) ?? DBNull.Value);
            await insertCopy.ExecuteNonQueryAsync(cancellationToken);
        }

        await AutoMergeCrossStoreDuplicatesWithinTransactionAsync(connection, (SqliteTransaction)transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
        return new InstalledImportReport(added, linked, updated, importedGames.Count);
    }

    private static string? SafeHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

    public async Task SaveSteamAchievementsAsync(
        long gameId,
        uint appId,
        IReadOnlyList<SteamAchievementDefinition> achievements,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        long copyId;
        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = (SqliteTransaction)transaction;
            lookup.CommandText = "SELECT Id FROM GameCopies WHERE GameId = $game AND Store = 'Steam' AND ExternalId = $appId;";
            lookup.Parameters.AddWithValue("$game", gameId);
            lookup.Parameters.AddWithValue("$appId", appId.ToString(CultureInfo.InvariantCulture));
            var value = await lookup.ExecuteScalarAsync(cancellationToken);
            if (value is null or DBNull)
            {
                throw new InvalidOperationException("No encuentro esta copia de Steam en la biblioteca.");
            }

            copyId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = (SqliteTransaction)transaction;
            clear.CommandText = "DELETE FROM GameAchievements WHERE GameCopyId = $copy;";
            clear.Parameters.AddWithValue("$copy", copyId);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var achievement in achievements)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO GameAchievements (
                    GameCopyId, ExternalId, Name, Description, IconUrl, IsUnlocked, UnlockedAtUtc, IsSecret)
                VALUES ($copy, $external, $name, $description, $icon, $unlocked, $unlockedAt, $secret);
                """;
            insert.Parameters.AddWithValue("$copy", copyId);
            insert.Parameters.AddWithValue("$external", achievement.ApiName);
            insert.Parameters.AddWithValue("$name", achievement.Name);
            insert.Parameters.AddWithValue("$description", achievement.Description);
            insert.Parameters.AddWithValue("$icon", (object?)achievement.IconUrl ?? DBNull.Value);
            insert.Parameters.AddWithValue("$unlocked", achievement.IsUnlocked ? 1 : 0);
            insert.Parameters.AddWithValue("$unlockedAt", achievement.UnlockedAtUtc is null
                ? DBNull.Value
                : achievement.UnlockedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$secret", achievement.IsSecret ? 1 : 0);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var updateSyncTime = connection.CreateCommand())
        {
            updateSyncTime.Transaction = (SqliteTransaction)transaction;
            updateSyncTime.CommandText = "UPDATE GameCopies SET LastSyncedAtUtc = $synced WHERE Id = $copy;";
            updateSyncTime.Parameters.AddWithValue("$synced", UtcNow());
            updateSyncTime.Parameters.AddWithValue("$copy", copyId);
            await updateSyncTime.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<GameAchievement>> GetAchievementsAsync(
        long gameCopyId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ExternalId, Name, Description, IconUrl, IsUnlocked, UnlockedAtUtc, IsSecret
            FROM GameAchievements WHERE GameCopyId = $copy
            ORDER BY IsUnlocked DESC, UnlockedAtUtc DESC, Name COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$copy", gameCopyId);
        var achievements = new List<GameAchievement>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            DateTimeOffset? unlockedAt = reader.IsDBNull(5)
                ? null
                : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            achievements.Add(new GameAchievement(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4) == 1,
                unlockedAt,
                reader.GetInt64(6) == 1));
        }

        return achievements;
    }

    private static async Task<IReadOnlyList<Game>> GetRankedGamesAsync(
        SqliteConnection connection,
        bool mostPlayed,
        CancellationToken cancellationToken,
        string profileId,
        bool scoped = false)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = mostPlayed
            ? RankedQuery + " WHERE Playtime > 0 AND (NOT EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id) OR EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0)) AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id)) ORDER BY Playtime DESC, g.Title COLLATE NOCASE LIMIT 6;"
            : RankedQuery + " WHERE LastPlayed IS NOT NULL AND (NOT EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id) OR EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0)) AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id)) ORDER BY LastPlayed DESC LIMIT 6;";
        command.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
        command.Parameters.AddWithValue("$profile", profileId);
        return await ReadGamesAsync(command, cancellationToken);
    }

    private const string RankedQuery = """
        SELECT g.Id, g.Title, g.Platform, g.ExecutablePath, g.Arguments, g.WorkingDirectory,
               g.CoverPath, COALESCE(personal.Tags,g.Tags), COALESCE(personal.IsFavorite,g.IsFavorite), COALESCE(personal.IsHidden,g.IsHidden),
                   COALESCE((SELECT SUM(s.DurationSeconds) FROM PlaySessions s
                             WHERE s.GameId = g.Id AND (s.ProfileId=$profile)
                               AND s.State IN ('Running', 'Finished', 'Interrupted') AND NOT EXISTS(SELECT 1 FROM GameCopies remote WHERE remote.Id=s.GameCopyId AND remote.PlaytimeState IN ('Available','Stale'))), 0)
               + COALESCE((SELECT SUM(c.PlaytimeSeconds) FROM GameCopies c WHERE c.GameId = g.Id), 0) AS Playtime,
               (SELECT MAX(recent.PlayedAt) FROM (
                   SELECT MAX(s.StartedAtUtc) AS PlayedAt FROM PlaySessions s
                   WHERE s.GameId = g.Id AND (s.ProfileId=$profile)
                     AND s.State IN ('Running', 'Finished', 'Interrupted')
                   UNION ALL
                   SELECT MAX(c.LastPlayedAtUtc) AS PlayedAt FROM GameCopies c WHERE c.GameId = g.Id
               ) AS recent) AS LastPlayed,
               COALESCE((SELECT group_concat(c.Name, ', ') FROM ProfileCollections c
                         JOIN ProfileGameCollections gc ON gc.ProfileId=c.ProfileId AND gc.CollectionId = c.Id
                         WHERE gc.GameId = g.Id AND c.ProfileId=$profile), ''), g.StableId, mediaSteam.ExternalProductId,
               COALESCE(personal.CompletionStatus, 'None')
        FROM Games g LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
        LEFT JOIN MediaSourceBindings mediaSteam ON mediaSteam.GameId=g.Id AND mediaSteam.Provider='Steam'
        """;

    private static Task<IReadOnlyList<ActivityBar>> GetActivityAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        ReadActivityAsync(connection, ActivityPeriod.Year, cancellationToken);

    private static async Task<IReadOnlyList<Game>> ReadGamesAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var games = new List<Game>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                DateTimeOffset? lastPlayed = reader.IsDBNull(11)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                games.Add(new Game(
                    reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7), reader.GetInt64(8) == 1, reader.GetInt64(9) == 1,
                    reader.GetInt64(10), lastPlayed, reader.GetString(12))
                {
                    StableId = reader.IsDBNull(13) ? null : reader.GetString(13),
                    MediaSteamAppId = reader.IsDBNull(14) ? null : reader.GetString(14),
                    CompletionStatus = reader.FieldCount > 15 && !reader.IsDBNull(15)
                        ? GameCompletionStatus.Normalize(reader.GetString(15))
                        : GameCompletionStatus.None
                });
            }
        }

        if (games.Count == 0)
        {
            return games;
        }

        var copiesByGame = games.ToDictionary(game => game.Id, _ => new List<GameCopy>());
        var connection = command.Connection ?? throw new InvalidOperationException("La consulta de la biblioteca ya no tiene una conexión abierta.");
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        string? libraryIdentity = null;
        await using (var identityCommand = connection.CreateCommand())
        {
            identityCommand.CommandText = "SELECT Value FROM Preferences WHERE Key='metadata.libraryIdentity' LIMIT 1;";
            libraryIdentity = await identityCommand.ExecuteScalarAsync(cancellationToken) as string;
        }
        var activeProviders = new HashSet<string>(StringComparer.Ordinal);
        await using (var providersCommand = connection.CreateCommand())
        {
            providersCommand.CommandText = "SELECT DISTINCT Provider FROM ProviderAccounts WHERE IsActive=1;";
            await using var providerReader = await providersCommand.ExecuteReaderAsync(cancellationToken);
            while (await providerReader.ReadAsync(cancellationToken))
                activeProviders.Add(providerReader.GetString(0));
        }

        foreach (var batch in games.Select(game => game.Id).Chunk(400))
        {
            await using var copiesCommand = connection.CreateCommand();
            copiesCommand.Parameters.AddWithValue("$profile", profileId);
            var parameters = new List<string>(batch.Length);
            for (var index = 0; index < batch.Length; index++)
            {
                var parameter = $"$game{index}";
                parameters.Add(parameter);
                copiesCommand.Parameters.AddWithValue(parameter, batch[index]);
            }
            var inList = string.Join(",", parameters);

            copiesCommand.CommandText = $"""
                WITH BatchCopies AS (
                    SELECT Id FROM GameCopies WHERE GameId IN ({inList})
                ),
                CopySessions AS (
                    SELECT GameCopyId,
                           COALESCE(SUM(DurationSeconds), 0) AS TotalDuration,
                           MAX(StartedAtUtc) AS LastStarted
                    FROM PlaySessions
                    WHERE ProfileId = $profile
                      AND State IN ('Running', 'Finished', 'Interrupted')
                      AND GameCopyId IN (SELECT Id FROM BatchCopies)
                    GROUP BY GameCopyId
                ),
                CopyOwnershipSummary AS (
                    SELECT o.GameCopyId,
                           MAX(CASE WHEN a.IsActive = 1 AND o.IsPresent = 1 AND o.IsFamilyShared = 1 THEN 1 ELSE 0 END) AS HasActiveShared,
                           MAX(CASE WHEN a.IsActive = 1 AND o.IsPresent = 1 THEN 1 ELSE 0 END) AS HasActivePresent,
                           MAX(CASE WHEN a.IsActive = 1 THEN 1 ELSE 0 END) AS HasActiveAny,
                           COUNT(*) AS TotalOwnership
                    FROM GameCopyOwnership o
                    LEFT JOIN ProviderAccounts a ON a.Id = o.AccountId
                    WHERE o.GameCopyId IN (SELECT Id FROM BatchCopies)
                    GROUP BY o.GameCopyId
                )
                SELECT c.Id, c.GameId, c.Store, c.ExternalId, c.LaunchTarget, c.Arguments, c.WorkingDirectory,
                       c.PlaytimeSeconds + CASE WHEN c.PlaytimeState NOT IN ('Available','Stale') THEN COALESCE(cs.TotalDuration, 0) ELSE 0 END,
                       CASE
                           WHEN cs.LastStarted IS NULL THEN c.LastPlayedAtUtc
                           WHEN c.LastPlayedAtUtc IS NULL THEN cs.LastStarted
                           WHEN cs.LastStarted >= c.LastPlayedAtUtc THEN cs.LastStarted
                           ELSE c.LastPlayedAtUtc
                       END,
                       c.IconUrl, c.ProviderNamespace, c.CatalogItemId, c.ArtifactId, c.InstallState,
                       COALESCE(co.HasActiveShared, 0), COALESCE(co.HasActivePresent, 0),
                       COALESCE(co.HasActiveAny, 0), COALESCE(co.TotalOwnership, 0),
                       c.ManagedBy, c.CoverUrl, c.BackgroundUrl, c.CoverCachePath, c.BackgroundCachePath,
                       c.PlaytimeState, c.SourceTitle, c.LastSyncedAtUtc, g.AddedAtUtc, c.InstallBackend,
                       c.StableId, c.IsRetired, c.EvidenceKind
                FROM GameCopies c
                JOIN Games g ON g.Id = c.GameId
                LEFT JOIN CopySessions cs ON cs.GameCopyId = c.Id
                LEFT JOIN CopyOwnershipSummary co ON co.GameCopyId = c.Id
                WHERE c.GameId IN ({inList})
                ORDER BY CASE c.Store WHEN 'Equipo' THEN 0 ELSE 1 END, c.Store COLLATE NOCASE;
                """;
            await using var copiesReader = await copiesCommand.ExecuteReaderAsync(cancellationToken);
            while (await copiesReader.ReadAsync(cancellationToken))
            {
                DateTimeOffset? lastPlayed = copiesReader.IsDBNull(8)
                    ? null
                    : DateTimeOffset.Parse(copiesReader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                var storeName = copiesReader.GetString(2);
                var hasActiveShared = copiesReader.GetInt64(14) != 0;
                var hasActivePresent = copiesReader.GetInt64(15) != 0;
                var hasActiveAny = copiesReader.GetInt64(16) != 0;
                var totalOwnership = copiesReader.GetInt64(17);
                var ownershipStatus = storeName == "Steam" && hasActiveShared ? "SharedAccount"
                    : hasActivePresent ? "CurrentAccount"
                    : hasActiveAny ? "Missing"
                    : totalOwnership > 0 ? (activeProviders.Contains(storeName) ? "OtherAccount" : "Disconnected")
                    : "Local";

                var rawExternalId = copiesReader.GetString(3);
                var rawLaunchTarget = copiesReader.GetString(4);
                var rawWorkingDir = copiesReader.GetString(6);
                if (storeName == "Emulador")
                {
                    rawExternalId = ResolvePortableStoredPath(rawExternalId);
                    rawLaunchTarget = ResolvePortableStoredPath(rawLaunchTarget);
                    rawWorkingDir = ResolvePortableStoredPath(rawWorkingDir);
                }

                copiesByGame[copiesReader.GetInt64(1)].Add(new GameCopy(
                    copiesReader.GetInt64(0),
                    copiesReader.GetInt64(1),
                    storeName,
                    rawExternalId,
                    rawLaunchTarget,
                    copiesReader.GetString(5),
                    rawWorkingDir,
                    copiesReader.GetInt64(7),
                    lastPlayed,
                    copiesReader.IsDBNull(9) ? null : copiesReader.GetString(9),
                    copiesReader.IsDBNull(10) ? null : copiesReader.GetString(10),
                    copiesReader.IsDBNull(11) ? null : copiesReader.GetString(11),
                    copiesReader.IsDBNull(12) ? null : copiesReader.GetString(12),
                    copiesReader.GetString(13), ownershipStatus,
                    copiesReader.IsDBNull(18) ? null : copiesReader.GetString(18),
                    copiesReader.IsDBNull(19) ? null : copiesReader.GetString(19),
                    copiesReader.IsDBNull(20) ? null : copiesReader.GetString(20),
                    copiesReader.IsDBNull(21) ? null : copiesReader.GetString(21),
                    copiesReader.IsDBNull(22) ? null : copiesReader.GetString(22),
                    copiesReader.GetString(23), copiesReader.GetString(24),
                    copiesReader.IsDBNull(25) ? null : DateTimeOffset.Parse(copiesReader.GetString(25), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    DateTimeOffset.Parse(copiesReader.GetString(26), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    copiesReader.IsDBNull(27) ? null : copiesReader.GetString(27),
                    copiesReader.IsDBNull(28) ? null : copiesReader.GetString(28),
                    libraryIdentity,
                    copiesReader.GetInt64(29) == 1,
                    copiesReader.IsDBNull(30) ? "" : copiesReader.GetString(30)));
            }
        }
        var metadataImages = games.ToDictionary(game => game.Id, _ => new Dictionary<MetadataImageRole, string>());
        var metadataBackgroundPresentations = games.ToDictionary(game => game.Id, _ => MetadataImagePresentation.Standard);
        foreach (var batch in games.Select(game => game.Id).Chunk(400))
        {
            await using var imagesCommand = connection.CreateCommand();
            var parameters = new List<string>(batch.Length);
            for (var index = 0; index < batch.Length; index++)
            {
                var parameter = $"$metadataGame{index}";
                parameters.Add(parameter);
                imagesCommand.Parameters.AddWithValue(parameter, batch[index]);
            }
            imagesCommand.CommandText = $"SELECT GameId,Role,LocalPath,FocusX,FocusY,Zoom,Scrim FROM GameMetadataMedia WHERE GameId IN ({string.Join(',', parameters)});";
            await using var imagesReader = await imagesCommand.ExecuteReaderAsync(cancellationToken);
            while (await imagesReader.ReadAsync(cancellationToken))
            {
                if (!Enum.TryParse<MetadataImageRole>(imagesReader.GetString(1), ignoreCase: false, out var role)) continue;
                var gameId = imagesReader.GetInt64(0);
                metadataImages[gameId][role] = imagesReader.GetString(2);
                if (role == MetadataImageRole.Background)
                    metadataBackgroundPresentations[gameId] = new MetadataImagePresentation(
                        imagesReader.GetDouble(3), imagesReader.GetDouble(4), imagesReader.GetDouble(5), imagesReader.GetDouble(6));
            }
        }

        var steamInstalled = copiesByGame.Values.Any(copies => copies.Any(copy => copy.Store == "Steam"))
            ? LaunchLess.Desktop.Services.SteamInstallationScanner.Scan()
            : new Dictionary<string, string>();
        return games.Select(game =>
        {
            var images = metadataImages[game.Id];
            var copies = copiesByGame[game.Id]
                .Where(copy => !copy.IsRetired)
                .Select(copy => (copy.Store == "Steam"
                    ? copy with { InstallState = steamInstalled.ContainsKey(copy.ExternalId) ? "Installed" : "NotInstalled", WorkingDirectory = steamInstalled.GetValueOrDefault(copy.ExternalId) ?? "" }
                    : copy).WithCachedInstallState())
                .ToArray();
            var updated = game with
            {
                AvailableCopies = copies,
                MediaSteamAppId = copiesByGame[game.Id].Any(copy => !copy.IsRetired && copy.Store is not ("Steam" or "Epic"))
                    ? game.MediaSteamAppId : null,
                MetadataCoverPath = images.GetValueOrDefault(MetadataImageRole.Cover),
                MetadataBackgroundPath = images.GetValueOrDefault(MetadataImageRole.Background),
                MetadataIconPath = images.GetValueOrDefault(MetadataImageRole.Icon),
                MetadataLogoPath = images.GetValueOrDefault(MetadataImageRole.Logo),
                MetadataBackgroundPresentation = metadataBackgroundPresentations[game.Id]
            };
            return updated.WithCachedArtworkState();
        }).ToArray();
    }

    private static void AddGameParameters(
        SqliteCommand command,
        GameDraft draft,
        string title,
        string executable,
        string workingDirectory)
    {
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$platform", string.IsNullOrWhiteSpace(draft.Platform) ? "Windows" : draft.Platform.Trim());
        command.Parameters.AddWithValue("$path", executable);
        command.Parameters.AddWithValue("$arguments", draft.Arguments.Trim());
        command.Parameters.AddWithValue("$working", workingDirectory);
        command.Parameters.AddWithValue("$cover", string.IsNullOrWhiteSpace(draft.CoverPath) ? DBNull.Value : Path.GetFullPath(draft.CoverPath.Trim()));
        command.Parameters.AddWithValue("$tags", draft.Tags.Trim());
    }

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);
        try { return string.Equals(Path.GetFullPath(left.Trim()), Path.GetFullPath(right.Trim()), StringComparison.OrdinalIgnoreCase); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        { return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase); }
    }

    private static async Task UpsertLocalCopyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long gameId,
        string executable,
        string arguments,
        string workingDirectory,
        string title,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE GameCopies
            SET ExternalId = $external, LaunchTarget = $launch, Arguments = $arguments, WorkingDirectory = $working,
                SourceTitle=CASE WHEN SourceTitle='' THEN $title ELSE SourceTitle END
            WHERE GameId = $game AND Store = 'Equipo' AND ExternalId = $external;
            """;
        update.Parameters.AddWithValue("$external", executable);
        update.Parameters.AddWithValue("$launch", executable);
        update.Parameters.AddWithValue("$arguments", arguments);
        update.Parameters.AddWithValue("$working", workingDirectory);
        update.Parameters.AddWithValue("$title", title);
        update.Parameters.AddWithValue("$game", gameId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO GameCopies (GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory, SourceTitle)
            VALUES ($game, 'Equipo', $external, $launch, $arguments, $working, $title);
            """;
        insert.Parameters.AddWithValue("$game", gameId);
        insert.Parameters.AddWithValue("$external", executable);
        insert.Parameters.AddWithValue("$launch", executable);
        insert.Parameters.AddWithValue("$arguments", arguments);
        insert.Parameters.AddWithValue("$working", workingDirectory);
        insert.Parameters.AddWithValue("$title", title);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertEmulatorCopyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long gameId,
        string romPath,
        string emulatorPath,
        string arguments,
        string workingDirectory,
        string title,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE GameCopies
            SET ExternalId=$rom, LaunchTarget=$emulator, Arguments=$arguments, WorkingDirectory=$working,
                SourceTitle=CASE WHEN SourceTitle='' THEN $title ELSE SourceTitle END
            WHERE GameId=$game AND Store='Emulador' AND ExternalId=$rom;
            """;
        update.Parameters.AddWithValue("$rom", romPath);
        update.Parameters.AddWithValue("$emulator", emulatorPath);
        update.Parameters.AddWithValue("$arguments", arguments);
        update.Parameters.AddWithValue("$working", workingDirectory);
        update.Parameters.AddWithValue("$title", title);
        update.Parameters.AddWithValue("$game", gameId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO GameCopies (GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory, SourceTitle)
            VALUES ($game, 'Emulador', $rom, $emulator, $arguments, $working, $title);
            """;
        insert.Parameters.AddWithValue("$game", gameId);
        insert.Parameters.AddWithValue("$rom", romPath);
        insert.Parameters.AddWithValue("$emulator", emulatorPath);
        insert.Parameters.AddWithValue("$arguments", arguments);
        insert.Parameters.AddWithValue("$working", workingDirectory);
        insert.Parameters.AddWithValue("$title", title);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragmas = connection.CreateCommand();
        pragmas.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-32000;";
        await pragmas.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
