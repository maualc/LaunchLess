using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyDictionary<long, LocalGameActivity>> GetLocalGameActivityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, cancellationToken);
        return await ReadLocalGameActivityAsync(connection, profileId, cancellationToken);
    }

    private static async Task<IReadOnlyDictionary<long, LocalGameActivity>> ReadLocalGameActivityAsync(
        SqliteConnection connection, string profileId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GameId,COUNT(*),COALESCE(SUM(DurationSeconds),0),MAX(StartedAtUtc)
            FROM PlaySessions
            WHERE State IN ('Running','Finished','Interrupted') AND DurationSeconds>0
              AND (ProfileId=$profile)
            GROUP BY GameId;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        var result = new Dictionary<long, LocalGameActivity>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var lastPlayed = DateTimeOffset.TryParse(reader.IsDBNull(3) ? null : reader.GetString(3),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) ? parsed : (DateTimeOffset?)null;
            var gameId = reader.GetInt64(0);
            result[gameId] = new(gameId, reader.GetInt32(1), reader.GetInt64(2), lastPlayed);
        }
        return result;
    }

    private static async Task<IReadOnlyList<ActivityGameSummary>> GetLocalActivityRankedGamesAsync(
        SqliteConnection connection, string profileId, bool mostPlayed, bool scoped,
        IReadOnlyDictionary<long, LocalGameActivity> activity,
        DateTimeOffset? before = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT g.Id,g.Title,g.Platform,g.ExecutablePath,g.Arguments,g.WorkingDirectory,g.CoverPath,
                   COALESCE(personal.Tags,g.Tags),COALESCE(personal.IsFavorite,g.IsFavorite),COALESCE(personal.IsHidden,g.IsHidden),
                   COALESCE((SELECT SUM(s.DurationSeconds) FROM PlaySessions s WHERE s.GameId=g.Id
                       AND (s.ProfileId=$profile)
                       AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds>0),0) AS Playtime,
                   (SELECT MAX(s.StartedAtUtc) FROM PlaySessions s WHERE s.GameId=g.Id
                       AND (s.ProfileId=$profile)
                       AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds>0) AS LastPlayed,
                   COALESCE((SELECT group_concat(c.Name,', ') FROM ProfileCollections c
                       JOIN ProfileGameCollections gc ON gc.ProfileId=c.ProfileId AND gc.CollectionId=c.Id
                       WHERE gc.GameId=g.Id AND c.ProfileId=$profile),''),g.StableId,mediaSteam.ExternalProductId
            FROM Games g LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
            LEFT JOIN MediaSourceBindings mediaSteam ON mediaSteam.GameId=g.Id AND mediaSteam.Provider='Steam'
            WHERE COALESCE(personal.IsHidden,g.IsHidden)=0
              AND (NOT EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id)
                   OR EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0))
              AND EXISTS(SELECT 1 FROM PlaySessions s WHERE s.GameId=g.Id
                   AND (s.ProfileId=$profile)
                   AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds>0)
              AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
              AND ($before IS NULL OR julianday((SELECT MAX(s.StartedAtUtc) FROM PlaySessions s WHERE s.GameId=g.Id
                   AND (s.ProfileId=$profile)
                   AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds>0))<julianday($before))
            ORDER BY {(mostPlayed ? "Playtime DESC, LastPlayed DESC" : "LastPlayed DESC, Playtime DESC")},g.Title COLLATE NOCASE
            LIMIT 6;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
        command.Parameters.AddWithValue("$before", before?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        var games = await ReadGamesAsync(command, cancellationToken);
        return games.Select(game => activity.TryGetValue(game.Id, out var row)
                ? new ActivityGameSummary(game, row.SessionCount, row.TrackedSeconds, row.LastPlayedAtUtc)
                : new ActivityGameSummary(game, 0, 0, null))
            .ToArray();
    }

    private static async Task<IReadOnlyList<Game>> GetPendingLocalGamesAsync(
        SqliteConnection connection, string profileId, bool scoped, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = RankedQuery + "\n" + """
            WHERE COALESCE(personal.IsHidden,g.IsHidden)=0
              AND (NOT EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id)
                   OR EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0))
              AND NOT EXISTS(SELECT 1 FROM PlaySessions s WHERE s.GameId=g.Id
                   AND (s.ProfileId=$profile)
                   AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds>0)
              AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
            ORDER BY CASE WHEN EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0 AND c.InstallState='Installed') THEN 0 ELSE 1 END,
                     g.Title COLLATE NOCASE LIMIT 80;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
        var games = await ReadGamesAsync(command, cancellationToken);
        return games.OrderByDescending(game => game.IsInstalled)
            .ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(6)
            .ToArray();
    }
}
