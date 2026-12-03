using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task SetGameCompletionStatusAsync(long gameId, string status, CancellationToken cancellationToken = default)
    {
        var normalized = GameCompletionStatus.Normalize(status);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, transaction, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden,CompletionStatus)
            SELECT $profile,g.Id,g.Tags,g.IsFavorite,g.IsHidden,$status FROM Games g WHERE g.Id=$game
            ON CONFLICT(ProfileId,GameId) DO UPDATE SET CompletionStatus=excluded.CompletionStatus;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$status", normalized);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
    }

    public async Task<IReadOnlyDictionary<string, int>> GetCompletionStatusCountsAsync(CancellationToken cancellationToken = default)
    {
        var counts = GameCompletionStatus.AllIds.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        await using var connection = await OpenAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(personal.CompletionStatus, 'None'), COUNT(*)
            FROM Games g
            LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
            WHERE COALESCE(personal.IsHidden, g.IsHidden) = 0
              AND (NOT EXISTS (SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id)
                   OR EXISTS (SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0))
            GROUP BY COALESCE(personal.CompletionStatus, 'None');
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var status = GameCompletionStatus.Normalize(reader.IsDBNull(0) ? null : reader.GetString(0));
            counts[status] = reader.GetInt32(1);
        }
        return counts;
    }

    public async Task<GameNote> GetGameNoteAsync(long gameId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Notes, NotesUpdatedAtUtc FROM ProfileGameState WHERE ProfileId=$profile AND GameId=$game;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$game", gameId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new GameNote(gameId, string.Empty, null);
        var content = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        DateTimeOffset? updatedAt = reader.IsDBNull(1)
            ? null
            : DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
        return new GameNote(gameId, content, updatedAt);
    }

    public async Task<GameNote> SaveGameNoteAsync(long gameId, string content, CancellationToken cancellationToken = default)
    {
        content ??= string.Empty;
        if (content.Length > GameNote.MaximumLength)
            throw new ArgumentException($"Las notas no pueden superar los {GameNote.MaximumLength:N0} caracteres.", nameof(content));

        var now = DateTimeOffset.UtcNow;
        var hasContent = !string.IsNullOrWhiteSpace(content);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, transaction, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden,Notes,NotesUpdatedAtUtc)
            SELECT $profile,g.Id,g.Tags,g.IsFavorite,g.IsHidden,$notes,$updated FROM Games g WHERE g.Id=$game
            ON CONFLICT(ProfileId,GameId) DO UPDATE SET Notes=excluded.Notes, NotesUpdatedAtUtc=excluded.NotesUpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$notes", content);
        command.Parameters.AddWithValue("$updated", hasContent ? now.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        MarkLibraryChanged();
        return new GameNote(gameId, content, hasContent ? now : null);
    }

    public async Task<GameHowLongToBeat?> GetHowLongToBeatAsync(long gameId, CancellationToken cancellationToken = default)
    {
        var map = await GetHowLongToBeatMapAsync([gameId], cancellationToken);
        return map.TryGetValue(gameId, out var entry) ? entry : null;
    }

    public async Task<IReadOnlyDictionary<long, GameHowLongToBeat>> GetAllHowLongToBeatAsync(
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<long, GameHowLongToBeat>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GameId, HltbGameId, MatchedTitle, MainStoryMinutes, MainExtraMinutes, CompletionistMinutes, ObservedAtUtc, NotFoundObservedAtUtc
            FROM GameHowLongToBeat;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var observed = DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
            DateTimeOffset? notFoundAt = !reader.IsDBNull(7) && DateTimeOffset.TryParse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var nf)
                ? nf
                : null;
            result[reader.GetInt64(0)] = new GameHowLongToBeat(
                reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                observed)
            {
                NotFoundObservedAtUtc = notFoundAt
            };
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<long, GameHowLongToBeat>> GetHowLongToBeatMapAsync(
        IEnumerable<long> gameIds,
        CancellationToken cancellationToken = default)
    {
        var ids = gameIds.Where(id => id > 0).Distinct().ToArray();
        var result = new Dictionary<long, GameHowLongToBeat>(ids.Length);
        if (ids.Length == 0) return result;
        await using var connection = await OpenAsync(cancellationToken);
        foreach (var batch in ids.Chunk(400))
        {
            await using var command = connection.CreateCommand();
            var placeholders = new List<string>(batch.Length);
            for (var index = 0; index < batch.Length; index++)
            {
                var param = "$g" + index;
                placeholders.Add(param);
                command.Parameters.AddWithValue(param, batch[index]);
            }
            command.CommandText = $"""
                SELECT GameId, HltbGameId, MatchedTitle, MainStoryMinutes, MainExtraMinutes, CompletionistMinutes, ObservedAtUtc, NotFoundObservedAtUtc
                FROM GameHowLongToBeat
                WHERE GameId IN ({string.Join(",", placeholders)});
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var observed = DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed
                    : DateTimeOffset.UtcNow;
                DateTimeOffset? notFoundAt = !reader.IsDBNull(7) && DateTimeOffset.TryParse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var nf)
                    ? nf
                    : null;
                result[reader.GetInt64(0)] = new GameHowLongToBeat(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    observed)
                {
                    NotFoundObservedAtUtc = notFoundAt
                };
            }
        }
        return result;
    }

    public async Task SaveHowLongToBeatAsync(GameHowLongToBeat entry, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO GameHowLongToBeat(GameId, HltbGameId, MatchedTitle, MainStoryMinutes, MainExtraMinutes, CompletionistMinutes, ObservedAtUtc, NotFoundObservedAtUtc)
            VALUES($game, $hltbId, $title, $main, $extra, $comp, $observed, $notFound)
            ON CONFLICT(GameId) DO UPDATE SET
                HltbGameId=excluded.HltbGameId,
                MatchedTitle=excluded.MatchedTitle,
                MainStoryMinutes=excluded.MainStoryMinutes,
                MainExtraMinutes=excluded.MainExtraMinutes,
                CompletionistMinutes=excluded.CompletionistMinutes,
                ObservedAtUtc=excluded.ObservedAtUtc,
                NotFoundObservedAtUtc=excluded.NotFoundObservedAtUtc;
            """;
        command.Parameters.AddWithValue("$game", entry.GameId);
        command.Parameters.AddWithValue("$hltbId", (object?)entry.HltbGameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$title", entry.MatchedTitle ?? string.Empty);
        command.Parameters.AddWithValue("$main", entry.MainStoryMinutes is >= 0 ? entry.MainStoryMinutes.Value : DBNull.Value);
        command.Parameters.AddWithValue("$extra", entry.MainExtraMinutes is >= 0 ? entry.MainExtraMinutes.Value : DBNull.Value);
        command.Parameters.AddWithValue("$comp", entry.CompletionistMinutes is >= 0 ? entry.CompletionistMinutes.Value : DBNull.Value);
        command.Parameters.AddWithValue("$observed", entry.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$notFound", entry.NotFoundObservedAtUtc.HasValue
            ? entry.NotFoundObservedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture)
            : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        MarkLibraryChanged();
    }

    public Task RecordHowLongToBeatNotFoundAsync(long gameId, DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
        SaveHowLongToBeatAsync(new GameHowLongToBeat(gameId, null, string.Empty, null, null, null, observedAtUtc)
        {
            NotFoundObservedAtUtc = observedAtUtc
        }, cancellationToken);

    public async Task ClearHowLongToBeatAsync(long gameId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM GameHowLongToBeat WHERE GameId=$game;";
        command.Parameters.AddWithValue("$game", gameId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        MarkLibraryChanged();
    }
}
