using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<ActivityBar>> GetActivityAsync(ActivityPeriod period, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadActivityAsync(connection, period, ct);
    }

    private static async Task<IReadOnlyList<ActivityBar>> ReadActivityAsync(SqliteConnection connection, ActivityPeriod period, CancellationToken ct, bool scoped = false)
    {
        var now = DateTimeOffset.UtcNow;
        var window = ActivityTimeline.GetWindow(period, now, TimeZoneInfo.Local);
        var profileId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.GameId,g.Title,s.StartedAtUtc,s.EndedAtUtc,s.DurationSeconds
            FROM PlaySessions s JOIN Games g ON g.Id=s.GameId
            WHERE s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds>0
              AND (s.ProfileId=$profile OR s.ProfileId IS NULL)
              AND julianday(s.StartedAtUtc)<julianday($windowEnd)
              AND (julianday(s.EndedAtUtc)>julianday($windowStart)
                   OR (s.EndedAtUtc IS NULL AND julianday(s.StartedAtUtc)+s.DurationSeconds/86400.0>julianday($windowStart)))
              AND ({(scoped ? "EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=s.GameId)" : "1=1")});
            """;
        command.Parameters.AddWithValue("$windowStart", window.StartUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$windowEnd", window.EndUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$profile", profileId);
        var sessions = new List<ActivitySession>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            sessions.Add(new(reader.GetInt64(0), reader.GetString(1), ParseDate(reader.GetString(2))!.Value,
                ParseDate(reader.IsDBNull(3) ? null : reader.GetString(3)), reader.GetInt64(4)));
        return ActivityTimeline.Build(sessions, period, now, TimeZoneInfo.Local);
    }
}
