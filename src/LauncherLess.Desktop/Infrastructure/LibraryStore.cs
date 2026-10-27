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
                PRAGMA user_version = 1;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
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
                             WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')), 0),
                   (SELECT MAX(s.StartedAtUtc) FROM PlaySessions s
                    WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')),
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

        var workingDirectory = string.IsNullOrWhiteSpace(draft.WorkingDirectory)
            ? Path.GetDirectoryName(executable) ?? string.Empty
            : Path.GetFullPath(draft.WorkingDirectory.Trim());

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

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

    public async Task<long> StartSessionAsync(long gameId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PlaySessions (GameId, StartedAtUtc, State)
            VALUES ($game, $started, 'Running');
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$game", gameId);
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
                   COALESCE((SELECT SUM(DurationSeconds) FROM PlaySessions WHERE State IN ('Finished', 'Interrupted')), 0),
                   (SELECT COUNT(*) FROM PlaySessions WHERE State IN ('Finished', 'Interrupted')),
                   (SELECT COUNT(*) FROM PlaySessions
                    WHERE State IN ('Finished', 'Interrupted') AND StartedAtUtc >= $cutoff);
            """;
        statsCommand.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-365).ToString("O", CultureInfo.InvariantCulture));
        int games;
        long seconds;
        int sessions;
        int yearSessions;
        await using (var reader = await statsCommand.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            games = reader.GetInt32(0);
            seconds = reader.GetInt64(1);
            sessions = reader.GetInt32(2);
            yearSessions = reader.GetInt32(3);
        }

        var recent = await GetRankedGamesAsync(connection, mostPlayed: false, cancellationToken);
        var mostPlayed = await GetRankedGamesAsync(connection, mostPlayed: true, cancellationToken);
        var activity = await GetActivityAsync(connection, cancellationToken);
        return new ProfileData(games, seconds, sessions, yearSessions, recent, mostPlayed, activity);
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

    private static async Task<IReadOnlyList<Game>> GetRankedGamesAsync(
        SqliteConnection connection,
        bool mostPlayed,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = mostPlayed
            ? RankedQuery + " WHERE g.Id IN (SELECT GameId FROM PlaySessions WHERE State IN ('Finished','Interrupted') GROUP BY GameId) ORDER BY Playtime DESC, g.Title COLLATE NOCASE LIMIT 6;"
            : RankedQuery + " WHERE g.Id IN (SELECT GameId FROM PlaySessions WHERE State IN ('Finished','Interrupted') GROUP BY GameId) ORDER BY LastPlayed DESC LIMIT 6;";
        return await ReadGamesAsync(command, cancellationToken);
    }

    private const string RankedQuery = """
        SELECT g.Id, g.Title, g.Platform, g.ExecutablePath, g.Arguments, g.WorkingDirectory,
               g.CoverPath, g.Tags, g.IsFavorite, g.IsHidden,
               COALESCE((SELECT SUM(s.DurationSeconds) FROM PlaySessions s
                         WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')), 0) AS Playtime,
               (SELECT MAX(s.StartedAtUtc) FROM PlaySessions s
                WHERE s.GameId = g.Id AND s.State IN ('Finished', 'Interrupted')) AS LastPlayed,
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
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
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

        return games;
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

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
