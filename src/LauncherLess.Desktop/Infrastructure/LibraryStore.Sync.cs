using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task StartSyncRunAsync(string id, string kind, string provider, DateTimeOffset started, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct); await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO SyncRunHistory(Id,Kind,Provider,StartedAtUtc,State) VALUES($id,$kind,$provider,$started,'Running');";
        command.Parameters.AddWithValue("$id", id); command.Parameters.AddWithValue("$kind", kind); command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$started", started.ToString("O", CultureInfo.InvariantCulture)); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task FinishSyncRunAsync(string id, string state, int items, string? error, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct); await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE SyncRunHistory SET EndedAtUtc=$ended,State=$state,ItemsProcessed=$items,ErrorCategory=$error WHERE Id=$id;";
        command.Parameters.AddWithValue("$ended", UtcNow()); command.Parameters.AddWithValue("$state", state); command.Parameters.AddWithValue("$items", Math.Max(0, items));
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value); command.Parameters.AddWithValue("$id", id); await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<SyncJob?> GetSyncJobAsync(string kind, string provider, string scopeId = "", CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Kind,Provider,ScopeId,DueAtUtc,LastRunAtUtc,State,Attempts,LastErrorCategory FROM SyncJobs WHERE Kind=$kind AND Provider=$provider AND ScopeId=$scope;";
        command.Parameters.AddWithValue("$kind", kind); command.Parameters.AddWithValue("$provider", provider); command.Parameters.AddWithValue("$scope", scopeId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new SyncJob(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.GetString(5), reader.GetInt32(6), reader.IsDBNull(7) ? null : reader.GetString(7));
    }

    public async Task SaveSyncJobAsync(string kind, string provider, string scopeId, DateTimeOffset? lastRunUtc,
        string state, int attempts, string? errorCategory = null, TimeSpan? cadence = null, CancellationToken ct = default)
    {
        var now = UtcNow();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SyncJobs(Kind,Provider,ScopeId,DueAtUtc,LastRunAtUtc,State,Attempts,LastErrorCategory,UpdatedAtUtc)
            VALUES($kind,$provider,$scope,$due,$last,$state,$attempts,$error,$now)
            ON CONFLICT(Kind,Provider,ScopeId) DO UPDATE SET DueAtUtc=excluded.DueAtUtc,LastRunAtUtc=excluded.LastRunAtUtc,
                State=excluded.State,Attempts=excluded.Attempts,LastErrorCategory=excluded.LastErrorCategory,UpdatedAtUtc=excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$kind", kind); command.Parameters.AddWithValue("$provider", provider); command.Parameters.AddWithValue("$scope", scopeId);
        var due = CalculateNextRun(kind, lastRunUtc, cadence);
        command.Parameters.AddWithValue("$due", due?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$last", lastRunUtc?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$state", state); command.Parameters.AddWithValue("$attempts", attempts);
        command.Parameters.AddWithValue("$error", (object?)errorCategory ?? DBNull.Value); command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static DateTimeOffset? CalculateNextRun(string kind, DateTimeOffset? lastRun, TimeSpan? cadence) => lastRun is null ? null : lastRun.Value.Add(cadence ?? kind switch
    {
        "library" => TimeSpan.FromHours(4),
        "achievements-daily" => TimeSpan.FromDays(1),
        "achievements-weekly" => TimeSpan.FromDays(7),
        _ => TimeSpan.FromHours(4)
    });
}
