using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed class LibraryStore(string databasePath)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        ForeignKeys = true,
        Pooling = true
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var folder = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            Directory.CreateDirectory(folder);
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS Games (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL COLLATE NOCASE,
                    Platform TEXT NOT NULL DEFAULT 'Windows',
                    ExecutablePath TEXT NOT NULL,
                    Arguments TEXT NOT NULL DEFAULT '',
                    WorkingDirectory TEXT NOT NULL DEFAULT '',
                    CoverPath TEXT,
                    Tags TEXT NOT NULL DEFAULT '',
                    IsFavorite INTEGER NOT NULL DEFAULT 0,
                    IsHidden INTEGER NOT NULL DEFAULT 0,
                    AddedAtUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Collections (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE COLLATE NOCASE
                );

                CREATE TABLE IF NOT EXISTS GameCopies (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                    Store TEXT NOT NULL,
                    ExternalId TEXT NOT NULL,
                    LaunchTarget TEXT NOT NULL,
                    Arguments TEXT NOT NULL DEFAULT '',
                    WorkingDirectory TEXT NOT NULL DEFAULT '',
                    PlaytimeSeconds INTEGER NOT NULL DEFAULT 0,
                    LastPlayedAtUtc TEXT,
                    LastSyncedAtUtc TEXT,
                    IconUrl TEXT
                );

                CREATE TABLE IF NOT EXISTS GameAchievements (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    GameCopyId INTEGER NOT NULL REFERENCES GameCopies(Id) ON DELETE CASCADE,
                    ExternalId TEXT NOT NULL,
                    Name TEXT NOT NULL,
                    Description TEXT NOT NULL DEFAULT '',
                    IconUrl TEXT,
                    IsUnlocked INTEGER NOT NULL DEFAULT 0,
                    UnlockedAtUtc TEXT,
                    IsSecret INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (GameCopyId, ExternalId)
                );

                CREATE TABLE IF NOT EXISTS GameCollections (
                    GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                    CollectionId INTEGER NOT NULL REFERENCES Collections(Id) ON DELETE CASCADE,
                    PRIMARY KEY (GameId, CollectionId)
                );

                CREATE TABLE IF NOT EXISTS PlaySessions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                    StartedAtUtc TEXT NOT NULL,
                    EndedAtUtc TEXT,
                    DurationSeconds INTEGER NOT NULL DEFAULT 0,
                    State TEXT NOT NULL DEFAULT 'Running'
                );

                CREATE TABLE IF NOT EXISTS Preferences (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_Games_Title ON Games(Title COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS IX_PlaySessions_Game_Started ON PlaySessions(GameId, StartedAtUtc DESC);
                CREATE INDEX IF NOT EXISTS IX_PlaySessions_Started ON PlaySessions(StartedAtUtc DESC);
                CREATE INDEX IF NOT EXISTS IX_GameCopies_Game ON GameCopies(GameId, Store);
                CREATE INDEX IF NOT EXISTS IX_GameCopies_Store_External ON GameCopies(Store, ExternalId);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var hasGameCopyColumn = false;
        await using (var columns = connection.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(PlaySessions);";
            await using var reader = await columns.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), "GameCopyId", StringComparison.OrdinalIgnoreCase))
                {
                    hasGameCopyColumn = true;
                    break;
                }
            }
        }

        if (!hasGameCopyColumn)
        {
            await using var migrate = connection.CreateCommand();
            migrate.CommandText = "ALTER TABLE PlaySessions ADD COLUMN GameCopyId INTEGER REFERENCES GameCopies(Id) ON DELETE SET NULL;";
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }

        var hasIconColumn = false;
        await using (var columns = connection.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(GameCopies);";
            await using var reader = await columns.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), "IconUrl", StringComparison.OrdinalIgnoreCase))
                {
                    hasIconColumn = true;
                    break;
                }
            }
        }

        if (!hasIconColumn)
        {
            await using var migrate = connection.CreateCommand();
            migrate.CommandText = "ALTER TABLE GameCopies ADD COLUMN IconUrl TEXT;";
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var seedCopies = connection.CreateCommand())
        {
            seedCopies.CommandText = """
                INSERT INTO GameCopies (GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory)
                SELECT g.Id, 'Equipo', g.ExecutablePath, g.ExecutablePath, g.Arguments, g.WorkingDirectory
                FROM Games g
                WHERE INSTR(g.ExecutablePath, '://') = 0
                  AND NOT EXISTS (SELECT 1 FROM GameCopies c WHERE c.GameId = g.Id AND c.Store = 'Equipo')
                  AND NOT EXISTS (SELECT 1 FROM GameCopies c WHERE c.GameId = g.Id AND c.Store <> 'Equipo');

                UPDATE PlaySessions
                SET GameCopyId = (
                    SELECT c.Id FROM GameCopies c
                    WHERE c.GameId = PlaySessions.GameId AND c.Store = 'Equipo'
                    ORDER BY c.Id LIMIT 1)
                WHERE GameCopyId IS NULL;

                PRAGMA user_version = 2;
                """;
            await seedCopies.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var recover = connection.CreateCommand();
        recover.CommandText = """
            UPDATE PlaySessions
            SET State = CASE WHEN DurationSeconds > 0 THEN 'Interrupted' ELSE 'Failed' END,
                EndedAtUtc = $ended
            WHERE State = 'Running';
            """;
        recover.Parameters.AddWithValue("$ended", UtcNow());
        await recover.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Game>> GetGamesAsync(
        string search,
        string filter,
        string collection,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT g.Id, g.Title, g.Platform, g.ExecutablePath, g.Arguments, g.WorkingDirectory,
                   g.CoverPath, g.Tags, g.IsFavorite, g.IsHidden,
                   COALESCE((SELECT SUM(s.DurationSeconds) FROM PlaySessions s
                             WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')), 0)
                   + COALESCE((SELECT SUM(c.PlaytimeSeconds) FROM GameCopies c WHERE c.GameId = g.Id), 0),
                   (SELECT MAX(recent.PlayedAt) FROM (
                       SELECT MAX(s.StartedAtUtc) AS PlayedAt FROM PlaySessions s
                       WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')
                       UNION ALL
                       SELECT MAX(c.LastPlayedAtUtc) AS PlayedAt FROM GameCopies c WHERE c.GameId = g.Id
                   ) AS recent),
                   COALESCE((SELECT group_concat(c.Name, ', ')
                             FROM Collections c JOIN GameCollections gc ON gc.CollectionId = c.Id
                             WHERE gc.GameId = g.Id), '')
            FROM Games g
            WHERE (($filter = 'hidden' AND g.IsHidden = 1) OR ($filter <> 'hidden' AND g.IsHidden = 0))
              AND ($filter <> 'favorites' OR g.IsFavorite = 1)
              AND ($collection = '' OR EXISTS (
                    SELECT 1 FROM GameCollections gc JOIN Collections c ON c.Id = gc.CollectionId
                    WHERE gc.GameId = g.Id AND c.Name = $collection))
              AND ($search = '' OR g.Title LIKE '%' || $search || '%'
                   OR g.Platform LIKE '%' || $search || '%'
                   OR g.Tags LIKE '%' || $search || '%'
                   OR EXISTS (SELECT 1 FROM GameCollections gc JOIN Collections c ON c.Id = gc.CollectionId
                              WHERE gc.GameId = g.Id AND c.Name LIKE '%' || $search || '%'))
            ORDER BY g.IsFavorite DESC, g.Title COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$filter", filter);
        command.Parameters.AddWithValue("$collection", collection == "Todas las colecciones" ? "" : collection);
        command.Parameters.AddWithValue("$search", search.Trim());
        return await ReadGamesAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name FROM Collections ORDER BY Name COLLATE NOCASE;";
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    public async Task SaveGameAsync(GameDraft draft, long? gameId = null, CancellationToken cancellationToken = default)
    {
        var title = draft.Title.Trim();
        var executable = Path.GetFullPath(draft.ExecutablePath.Trim());
        if (title.Length == 0)
        {
            throw new InvalidOperationException("Escribe el nombre del juego.");
        }

        if (!File.Exists(executable) || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
        {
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

        if (gameId is null)
        {
            var matchingGames = new List<long>(2);
            await using var match = connection.CreateCommand();
            match.Transaction = (SqliteTransaction)transaction;
            match.CommandText = "SELECT Id FROM Games WHERE Title = $title COLLATE NOCASE ORDER BY Id LIMIT 2;";
            match.Parameters.AddWithValue("$title", title);
            await using var reader = await match.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                matchingGames.Add(reader.GetInt64(0));
            }

            if (matchingGames.Count == 1)
            {
                gameId = matchingGames[0];
            }
        }

        if (gameId is null)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO Games (Title, Platform, ExecutablePath, Arguments, WorkingDirectory, CoverPath, Tags, AddedAtUtc)
                VALUES ($title, $platform, $path, $arguments, $working, $cover, $tags, $added);
                SELECT last_insert_rowid();
                """;
            AddGameParameters(insert, draft, title, executable, workingDirectory);
            insert.Parameters.AddWithValue("$added", UtcNow());
            gameId = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }
        else
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = """
                UPDATE Games SET Title=$title, Platform=$platform, ExecutablePath=$path,
                    Arguments=$arguments, WorkingDirectory=$working, CoverPath=$cover, Tags=$tags
                WHERE Id=$id;
                """;
            AddGameParameters(update, draft, title, executable, workingDirectory);
            update.Parameters.AddWithValue("$id", gameId.Value);
            await update.ExecuteNonQueryAsync(cancellationToken);

            await using var clear = connection.CreateCommand();
            clear.Transaction = (SqliteTransaction)transaction;
            clear.CommandText = "DELETE FROM GameCollections WHERE GameId = $id;";
            clear.Parameters.AddWithValue("$id", gameId.Value);
            await clear.ExecuteNonQueryAsync(cancellationToken);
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
                createCollection.CommandText = "INSERT OR IGNORE INTO Collections (Name) VALUES ($name);";
                createCollection.Parameters.AddWithValue("$name", collectionName);
                await createCollection.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var link = connection.CreateCommand())
            {
                link.Transaction = (SqliteTransaction)transaction;
                link.CommandText = """
                    INSERT OR IGNORE INTO GameCollections (GameId, CollectionId)
                    SELECT $game, Id FROM Collections WHERE Name = $name;
                    """;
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
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public Task SetFavoriteAsync(long gameId, bool isFavorite, CancellationToken cancellationToken = default) =>
        SetGameFlagAsync(gameId, "IsFavorite", isFavorite, cancellationToken);

    public Task SetHiddenAsync(long gameId, bool isHidden, CancellationToken cancellationToken = default) =>
        SetGameFlagAsync(gameId, "IsHidden", isHidden, cancellationToken);

    private async Task SetGameFlagAsync(long gameId, string column, bool enabled, CancellationToken cancellationToken)
    {
        var allowedColumn = column == "IsFavorite" ? "IsFavorite" : "IsHidden";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE Games SET {allowedColumn} = $value WHERE Id = $id;";
        command.Parameters.AddWithValue("$value", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$id", gameId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> StartSessionAsync(long gameId, long gameCopyId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PlaySessions (GameId, GameCopyId, StartedAtUtc, State)
            VALUES ($game, $copy, $started, 'Running');
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$copy", gameCopyId);
        command.Parameters.AddWithValue("$started", UtcNow());
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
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
    }

    public async Task<ProfileData> GetProfileAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var statsCommand = connection.CreateCommand();
        statsCommand.CommandText = """
            SELECT (SELECT COUNT(*) FROM Games),
                   COALESCE((SELECT SUM(DurationSeconds) FROM PlaySessions WHERE State IN ('Finished', 'Interrupted')), 0)
                       + COALESCE((SELECT SUM(PlaytimeSeconds) FROM GameCopies), 0),
                   (SELECT COUNT(*) FROM PlaySessions WHERE State IN ('Finished', 'Interrupted')),
                   (SELECT COUNT(*) FROM PlaySessions
                    WHERE State IN ('Finished', 'Interrupted') AND StartedAtUtc >= $cutoff),
                   (SELECT COUNT(*) FROM GameAchievements WHERE IsUnlocked = 1),
                   (SELECT COUNT(*) FROM GameAchievements),
                   (SELECT COUNT(DISTINCT copy.GameId)
                    FROM GameCopies copy
                    WHERE EXISTS (
                          SELECT 1 FROM GameAchievements achievement
                          WHERE achievement.GameCopyId = copy.Id)
                      AND NOT EXISTS (
                          SELECT 1 FROM GameAchievements achievement
                          WHERE achievement.GameCopyId = copy.Id AND achievement.IsUnlocked = 0));
            """;
        statsCommand.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-365).ToString("O", CultureInfo.InvariantCulture));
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

        var recent = await GetRankedGamesAsync(connection, mostPlayed: false, cancellationToken);
        var mostPlayed = await GetRankedGamesAsync(connection, mostPlayed: true, cancellationToken);
        var activity = await GetActivityAsync(connection, cancellationToken);
        return new ProfileData(games, seconds, sessions, yearSessions, recent, mostPlayed, activity,
            achievementsUnlocked, achievementsTotal, platinumGames);
    }

    public async Task<string?> GetPreferenceAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM Preferences WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task SetPreferenceAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Preferences (Key, Value) VALUES ($key, $value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeletePreferencesAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var key in keys)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "DELETE FROM Preferences WHERE Key = $key;";
            command.Parameters.AddWithValue("$key", key);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<SteamSyncReport> UpsertSteamGamesAsync(
        IReadOnlyList<SteamOwnedGame> steamGames,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var added = 0;
        var linked = 0;
        var updated = 0;

        foreach (var steamGame in steamGames)
        {
            var appId = steamGame.AppId.ToString(CultureInfo.InvariantCulture);
            long? gameId;
            await using (var existingCopy = connection.CreateCommand())
            {
                existingCopy.Transaction = (SqliteTransaction)transaction;
                existingCopy.CommandText = "SELECT GameId FROM GameCopies WHERE Store = 'Steam' AND ExternalId = $appId;";
                existingCopy.Parameters.AddWithValue("$appId", appId);
                var existingId = await existingCopy.ExecuteScalarAsync(cancellationToken);
                gameId = existingId is null or DBNull ? null : Convert.ToInt64(existingId, CultureInfo.InvariantCulture);
            }

            if (gameId is not null)
            {
                updated++;
            }
            else
            {
                var matchingGames = new List<long>(2);
                await using (var match = connection.CreateCommand())
                {
                    match.Transaction = (SqliteTransaction)transaction;
                    match.CommandText = "SELECT Id FROM Games WHERE Title = $title COLLATE NOCASE ORDER BY Id LIMIT 2;";
                    match.Parameters.AddWithValue("$title", steamGame.Name);
                    await using var reader = await match.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        matchingGames.Add(reader.GetInt64(0));
                    }
                }

                if (matchingGames.Count == 1)
                {
                    gameId = matchingGames[0];
                    linked++;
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
            }

            var launchTarget = $"steam://rungameid/{appId}";
            object lastPlayedAt = steamGame.LastPlayedAtUtc is null
                ? DBNull.Value
                : steamGame.LastPlayedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture);
            var syncedAt = UtcNow();
            await using (var updateCopy = connection.CreateCommand())
            {
                updateCopy.Transaction = (SqliteTransaction)transaction;
                updateCopy.CommandText = """
                    UPDATE GameCopies SET GameId=$game, LaunchTarget=$launch, PlaytimeSeconds=$playtime,
                        LastPlayedAtUtc=$lastPlayed, LastSyncedAtUtc=$synced, IconUrl=$icon
                    WHERE Store='Steam' AND ExternalId=$appId;
                    """;
                updateCopy.Parameters.AddWithValue("$game", gameId!.Value);
                updateCopy.Parameters.AddWithValue("$appId", appId);
                updateCopy.Parameters.AddWithValue("$launch", launchTarget);
                updateCopy.Parameters.AddWithValue("$playtime", Math.Max(0, steamGame.PlaytimeSeconds));
                updateCopy.Parameters.AddWithValue("$lastPlayed", lastPlayedAt);
                updateCopy.Parameters.AddWithValue("$synced", syncedAt);
                updateCopy.Parameters.AddWithValue("$icon", (object?)steamGame.IconUrl ?? DBNull.Value);
                if (await updateCopy.ExecuteNonQueryAsync(cancellationToken) > 0)
                {
                    continue;
                }
            }

            await using var insertCopy = connection.CreateCommand();
            insertCopy.Transaction = (SqliteTransaction)transaction;
            insertCopy.CommandText = """
                INSERT INTO GameCopies (
                    GameId, Store, ExternalId, LaunchTarget, PlaytimeSeconds, LastPlayedAtUtc, LastSyncedAtUtc, IconUrl)
                VALUES ($game, 'Steam', $appId, $launch, $playtime, $lastPlayed, $synced, $icon);
                """;
            insertCopy.Parameters.AddWithValue("$game", gameId!.Value);
            insertCopy.Parameters.AddWithValue("$appId", appId);
            insertCopy.Parameters.AddWithValue("$launch", launchTarget);
            insertCopy.Parameters.AddWithValue("$playtime", Math.Max(0, steamGame.PlaytimeSeconds));
            insertCopy.Parameters.AddWithValue("$lastPlayed", lastPlayedAt);
            insertCopy.Parameters.AddWithValue("$synced", syncedAt);
            insertCopy.Parameters.AddWithValue("$icon", (object?)steamGame.IconUrl ?? DBNull.Value);
            await insertCopy.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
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

        foreach (var imported in importedGames)
        {
            if (imported.Store is not ("Epic" or "GOG")
                || string.IsNullOrWhiteSpace(imported.ExternalId)
                || string.IsNullOrWhiteSpace(imported.Name)
                || string.IsNullOrWhiteSpace(imported.LaunchTarget))
            {
                continue;
            }

            long? gameId = null;
            await using (var existingCopy = connection.CreateCommand())
            {
                existingCopy.Transaction = (SqliteTransaction)transaction;
                existingCopy.CommandText = "SELECT GameId FROM GameCopies WHERE Store = $store AND ExternalId = $external ORDER BY Id LIMIT 1;";
                existingCopy.Parameters.AddWithValue("$store", imported.Store);
                existingCopy.Parameters.AddWithValue("$external", imported.ExternalId);
                var value = await existingCopy.ExecuteScalarAsync(cancellationToken);
                gameId = value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }

            if (gameId is not null)
            {
                updated++;
                await using var updateCopy = connection.CreateCommand();
                updateCopy.Transaction = (SqliteTransaction)transaction;
                updateCopy.CommandText = """
                    UPDATE GameCopies SET LaunchTarget=$launch, Arguments=$arguments,
                        WorkingDirectory=$working, LastSyncedAtUtc=$synced
                    WHERE Store=$store AND ExternalId=$external;
                    """;
                updateCopy.Parameters.AddWithValue("$launch", imported.LaunchTarget);
                updateCopy.Parameters.AddWithValue("$arguments", imported.Arguments);
                updateCopy.Parameters.AddWithValue("$working", imported.WorkingDirectory);
                updateCopy.Parameters.AddWithValue("$synced", UtcNow());
                updateCopy.Parameters.AddWithValue("$store", imported.Store);
                updateCopy.Parameters.AddWithValue("$external", imported.ExternalId);
                await updateCopy.ExecuteNonQueryAsync(cancellationToken);
                continue;
            }

            var matchingGames = new List<long>(2);
            await using (var match = connection.CreateCommand())
            {
                match.Transaction = (SqliteTransaction)transaction;
                match.CommandText = "SELECT Id FROM Games WHERE Title = $title COLLATE NOCASE ORDER BY Id LIMIT 2;";
                match.Parameters.AddWithValue("$title", imported.Name);
                await using var reader = await match.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    matchingGames.Add(reader.GetInt64(0));
                }
            }

            if (matchingGames.Count == 1)
            {
                gameId = matchingGames[0];
                linked++;
            }
            else
            {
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
            }

            await using var insertCopy = connection.CreateCommand();
            insertCopy.Transaction = (SqliteTransaction)transaction;
            insertCopy.CommandText = """
                INSERT INTO GameCopies (
                    GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory, LastSyncedAtUtc)
                VALUES ($game, $store, $external, $launch, $arguments, $working, $synced);
                """;
            insertCopy.Parameters.AddWithValue("$game", gameId!.Value);
            insertCopy.Parameters.AddWithValue("$store", imported.Store);
            insertCopy.Parameters.AddWithValue("$external", imported.ExternalId);
            insertCopy.Parameters.AddWithValue("$launch", imported.LaunchTarget);
            insertCopy.Parameters.AddWithValue("$arguments", imported.Arguments);
            insertCopy.Parameters.AddWithValue("$working", imported.WorkingDirectory);
            insertCopy.Parameters.AddWithValue("$synced", UtcNow());
            await insertCopy.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new InstalledImportReport(added, linked, updated, importedGames.Count);
    }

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
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = mostPlayed
            ? RankedQuery + " WHERE Playtime > 0 ORDER BY Playtime DESC, g.Title COLLATE NOCASE LIMIT 6;"
            : RankedQuery + " WHERE LastPlayed IS NOT NULL ORDER BY LastPlayed DESC LIMIT 6;";
        return await ReadGamesAsync(command, cancellationToken);
    }

    private const string RankedQuery = """
        SELECT g.Id, g.Title, g.Platform, g.ExecutablePath, g.Arguments, g.WorkingDirectory,
               g.CoverPath, g.Tags, g.IsFavorite, g.IsHidden,
               COALESCE((SELECT SUM(s.DurationSeconds) FROM PlaySessions s
                         WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')), 0)
               + COALESCE((SELECT SUM(c.PlaytimeSeconds) FROM GameCopies c WHERE c.GameId = g.Id), 0) AS Playtime,
               (SELECT MAX(recent.PlayedAt) FROM (
                   SELECT MAX(s.StartedAtUtc) AS PlayedAt FROM PlaySessions s
                   WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')
                   UNION ALL
                   SELECT MAX(c.LastPlayedAtUtc) AS PlayedAt FROM GameCopies c WHERE c.GameId = g.Id
               ) AS recent) AS LastPlayed,
               COALESCE((SELECT group_concat(c.Name, ', ') FROM Collections c
                         JOIN GameCollections gc ON gc.CollectionId = c.Id WHERE gc.GameId = g.Id), '')
        FROM Games g
        """;

    private static async Task<IReadOnlyList<ActivityBar>> GetActivityAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var localToday = DateTime.Today;
        var thisWeek = localToday.AddDays(-(((int)localToday.DayOfWeek + 6) % 7));
        var firstWeek = thisWeek.AddDays(-7 * 51);
        var counts = new Dictionary<DateTime, int>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT StartedAtUtc FROM PlaySessions
                WHERE State IN ('Finished', 'Interrupted') AND StartedAtUtc >= $cutoff;
                """;
            command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-365).ToString("O", CultureInfo.InvariantCulture));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var utc = DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                var localDate = TimeZoneInfo.ConvertTime(utc, TimeZoneInfo.Local).Date;
                var monday = localDate.AddDays(-(((int)localDate.DayOfWeek + 6) % 7));
                counts[monday] = counts.GetValueOrDefault(monday) + 1;
            }
        }

        var max = Math.Max(1, counts.Values.DefaultIfEmpty().Max());
        return Enumerable.Range(0, 52)
            .Select(index =>
            {
                var week = firstWeek.AddDays(index * 7);
                var sessions = counts.GetValueOrDefault(week);
                var height = sessions == 0 ? 3 : Math.Max(9, 9 + 43 * (double)sessions / max);
                return new ActivityBar(week.ToString("d MMM", CultureInfo.GetCultureInfo("es-ES")), sessions, height);
            })
            .ToArray();
    }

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
                    reader.GetInt64(10), lastPlayed, reader.GetString(12)));
            }
        }

        if (games.Count == 0)
        {
            return games;
        }

        var copiesByGame = games.ToDictionary(game => game.Id, _ => new List<GameCopy>());
        var connection = command.Connection ?? throw new InvalidOperationException("La consulta de la biblioteca ya no tiene una conexión abierta.");
        foreach (var batch in games.Select(game => game.Id).Chunk(400))
        {
            await using var copiesCommand = connection.CreateCommand();
            var parameters = new List<string>(batch.Length);
            for (var index = 0; index < batch.Length; index++)
            {
                var parameter = $"$game{index}";
                parameters.Add(parameter);
                copiesCommand.Parameters.AddWithValue(parameter, batch[index]);
            }

            copiesCommand.CommandText = $"""
                SELECT c.Id, c.GameId, c.Store, c.ExternalId, c.LaunchTarget, c.Arguments, c.WorkingDirectory,
                       c.PlaytimeSeconds + COALESCE((
                           SELECT SUM(s.DurationSeconds) FROM PlaySessions s
                           WHERE s.GameCopyId = c.Id AND s.State IN ('Finished', 'Interrupted')), 0),
                       c.LastPlayedAtUtc, c.IconUrl
                FROM GameCopies c WHERE c.GameId IN ({string.Join(",", parameters)})
                ORDER BY CASE Store WHEN 'Equipo' THEN 0 ELSE 1 END, Store COLLATE NOCASE;
                """;
            await using var copiesReader = await copiesCommand.ExecuteReaderAsync(cancellationToken);
            while (await copiesReader.ReadAsync(cancellationToken))
            {
                DateTimeOffset? lastPlayed = copiesReader.IsDBNull(8)
                    ? null
                    : DateTimeOffset.Parse(copiesReader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                copiesByGame[copiesReader.GetInt64(1)].Add(new GameCopy(
                    copiesReader.GetInt64(0),
                    copiesReader.GetInt64(1),
                    copiesReader.GetString(2),
                    copiesReader.GetString(3),
                    copiesReader.GetString(4),
                    copiesReader.GetString(5),
                    copiesReader.GetString(6),
                    copiesReader.GetInt64(7),
                    lastPlayed,
                    copiesReader.IsDBNull(9) ? null : copiesReader.GetString(9)));
            }
        }

        return games.Select(game => game with { AvailableCopies = copiesByGame[game.Id] }).ToArray();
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

    private static async Task UpsertLocalCopyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long gameId,
        string executable,
        string arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE GameCopies
            SET ExternalId = $external, LaunchTarget = $launch, Arguments = $arguments, WorkingDirectory = $working
            WHERE GameId = $game AND Store = 'Equipo';
            """;
        update.Parameters.AddWithValue("$external", executable);
        update.Parameters.AddWithValue("$launch", executable);
        update.Parameters.AddWithValue("$arguments", arguments);
        update.Parameters.AddWithValue("$working", workingDirectory);
        update.Parameters.AddWithValue("$game", gameId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO GameCopies (GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory)
            VALUES ($game, 'Equipo', $external, $launch, $arguments, $working);
            """;
        insert.Parameters.AddWithValue("$game", gameId);
        insert.Parameters.AddWithValue("$external", executable);
        insert.Parameters.AddWithValue("$launch", executable);
        insert.Parameters.AddWithValue("$arguments", arguments);
        insert.Parameters.AddWithValue("$working", workingDirectory);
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
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE GameCopies
            SET ExternalId=$rom, LaunchTarget=$emulator, Arguments=$arguments, WorkingDirectory=$working
            WHERE GameId=$game AND Store='Emulador';
            """;
        update.Parameters.AddWithValue("$rom", romPath);
        update.Parameters.AddWithValue("$emulator", emulatorPath);
        update.Parameters.AddWithValue("$arguments", arguments);
        update.Parameters.AddWithValue("$working", workingDirectory);
        update.Parameters.AddWithValue("$game", gameId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO GameCopies (GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory)
            VALUES ($game, 'Emulador', $rom, $emulator, $arguments, $working);
            """;
        insert.Parameters.AddWithValue("$game", gameId);
        insert.Parameters.AddWithValue("$rom", romPath);
        insert.Parameters.AddWithValue("$emulator", emulatorPath);
        insert.Parameters.AddWithValue("$arguments", arguments);
        insert.Parameters.AddWithValue("$working", workingDirectory);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
