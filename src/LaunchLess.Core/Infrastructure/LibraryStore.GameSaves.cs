using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.SaveGames;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<string> GetSaveGameIdentityAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT StableId FROM Games WHERE Id=$game;";
        command.Parameters.AddWithValue("$game", gameId);
        var value = await command.ExecuteScalarAsync(ct) as string;
        if (!Guid.TryParseExact(value, "N", out var identity)) throw new InvalidOperationException("The game has no valid stable identity.");
        return identity.ToString("N");
    }

    public async Task<IReadOnlyList<GameSaveTarget>> GetGameSaveTargetsAsync(long gameId, CancellationToken ct = default)
    {
        var result = new List<GameSaveTarget>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,GameId,RootPath,CreatedAtUtc FROM GameSaveTargets WHERE GameId=$game ORDER BY RootPath COLLATE NOCASE;";
        command.Parameters.AddWithValue("$game", gameId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var path = reader.GetString(2);
            if (!Path.IsPathFullyQualified(path)) continue;
            result.Add(new GameSaveTarget(reader.GetString(0), reader.GetInt64(1), path,
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        return result;
    }

    public async Task<GameSaveTarget> AddGameSaveTargetAsync(long gameId, string path, CancellationToken ct = default)
    {
        if (gameId <= 0) throw new ArgumentOutOfRangeException(nameof(gameId));
        var dataRoot = Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!;
        var normalized = SavePathSafety.NormalizeExistingDirectory(path, dataRoot);
        var target = new GameSaveTarget(Guid.NewGuid().ToString("N"), gameId, normalized, DateTimeOffset.UtcNow);
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using (var existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = "SELECT RootPath FROM GameSaveTargets WHERE GameId=$game;";
            existing.Parameters.AddWithValue("$game", gameId);
            await using var reader = await existing.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var previous = reader.GetString(0);
                if (!Path.IsPathFullyQualified(previous)) continue;
                if (SavePathSafety.IsWithin(normalized, previous) || SavePathSafety.IsWithin(previous, normalized))
                    throw new InvalidOperationException("Save folders for the same game cannot overlap.");
            }
        }
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO GameSaveTargets(Id,GameId,RootPath,CreatedAtUtc) VALUES($id,$game,$path,$created);";
            insert.Parameters.AddWithValue("$id", target.Id);
            insert.Parameters.AddWithValue("$game", target.GameId);
            insert.Parameters.AddWithValue("$path", target.RootPath);
            insert.Parameters.AddWithValue("$created", target.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return target;
    }

    public async Task RemoveGameSaveTargetAsync(long gameId, string targetId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM GameSaveTargets WHERE GameId=$game AND Id=$id;
            UPDATE GameSaveSettings SET AutoBackup=0 WHERE GameId=$game
                AND NOT EXISTS(SELECT 1 FROM GameSaveTargets WHERE GameId=$game);
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$id", targetId);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<GameSaveSettings> GetGameSaveSettingsAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT AutoBackup,RetentionCount FROM GameSaveSettings WHERE GameId=$game;";
        command.Parameters.AddWithValue("$game", gameId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new GameSaveSettings(reader.GetInt64(0) != 0, reader.GetInt32(1)) : GameSaveSettings.Default;
    }

    public async Task SetGameSaveSettingsAsync(long gameId, GameSaveSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (gameId <= 0) throw new ArgumentOutOfRangeException(nameof(gameId));
        if (settings.RetentionCount is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(settings));
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO GameSaveSettings(GameId,AutoBackup,RetentionCount)
            SELECT $game,$auto,$retention WHERE $auto=0 OR EXISTS(SELECT 1 FROM GameSaveTargets WHERE GameId=$game)
            ON CONFLICT(GameId) DO UPDATE SET AutoBackup=excluded.AutoBackup,RetentionCount=excluded.RetentionCount;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$auto", settings.AutoBackup ? 1 : 0);
        command.Parameters.AddWithValue("$retention", settings.RetentionCount);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("Add a save folder before enabling automatic backups.");
        await transaction.CommitAsync(ct);
    }
}
