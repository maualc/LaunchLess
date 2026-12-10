using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<GameCloudSaveConfig> GetGameCloudSaveConfigAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Provider,RemoteSlotName,LocalPathOverride,TargetFolderRoot,AutoSyncBeforeLaunch,AutoSyncAfterExit,
                   LastSyncedAtUtc,LastRemoteTimestampUnix,LastBaseManifestHash,LastSyncState,LastSyncSummary
            FROM GameCloudSaveConfigs WHERE GameId=$game;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return new GameCloudSaveConfig(gameId);

        var provider = Enum.TryParse<CloudSaveProviderKind>(reader.GetString(0), ignoreCase: true, out var parsed)
            ? parsed : CloudSaveProviderKind.None;
        return new GameCloudSaveConfig(
            gameId,
            provider,
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4) != 0,
            reader.GetInt64(5) != 0,
            reader.IsDBNull(6) ? null : ParseDate(reader.GetString(6)),
            reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10));
    }

    public async Task SaveGameCloudSaveConfigAsync(GameCloudSaveConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO GameCloudSaveConfigs(GameId,Provider,RemoteSlotName,LocalPathOverride,TargetFolderRoot,
                AutoSyncBeforeLaunch,AutoSyncAfterExit,LastSyncedAtUtc,LastRemoteTimestampUnix,LastBaseManifestHash,
                LastSyncState,LastSyncSummary)
            VALUES($game,$provider,$slot,$local,$target,$before,$after,$synced,$remoteTs,$baseHash,$state,$summary)
            ON CONFLICT(GameId) DO UPDATE SET
                Provider=excluded.Provider,
                RemoteSlotName=excluded.RemoteSlotName,
                LocalPathOverride=excluded.LocalPathOverride,
                TargetFolderRoot=excluded.TargetFolderRoot,
                AutoSyncBeforeLaunch=excluded.AutoSyncBeforeLaunch,
                AutoSyncAfterExit=excluded.AutoSyncAfterExit,
                LastSyncedAtUtc=excluded.LastSyncedAtUtc,
                LastRemoteTimestampUnix=excluded.LastRemoteTimestampUnix,
                LastBaseManifestHash=excluded.LastBaseManifestHash,
                LastSyncState=excluded.LastSyncState,
                LastSyncSummary=excluded.LastSyncSummary;
            """;
        command.Parameters.AddWithValue("$game", config.GameId);
        command.Parameters.AddWithValue("$provider", config.Provider.ToString());
        command.Parameters.AddWithValue("$slot", config.RemoteSlotName?.Trim() ?? "");
        command.Parameters.AddWithValue("$local", config.LocalPathOverride?.Trim() ?? "");
        command.Parameters.AddWithValue("$target", config.TargetFolderRoot?.Trim() ?? "");
        command.Parameters.AddWithValue("$before", config.AutoSyncBeforeLaunch ? 1 : 0);
        command.Parameters.AddWithValue("$after", config.AutoSyncAfterExit ? 1 : 0);
        command.Parameters.AddWithValue("$synced", config.LastSyncedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) is { } s ? s : DBNull.Value);
        command.Parameters.AddWithValue("$remoteTs", (object?)config.LastRemoteTimestampUnix ?? DBNull.Value);
        command.Parameters.AddWithValue("$baseHash", (object?)config.LastBaseManifestHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", string.IsNullOrWhiteSpace(config.LastSyncState) ? "Idle" : config.LastSyncState.Trim());
        command.Parameters.AddWithValue("$summary", config.LastSyncSummary?.Trim() ?? "");
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task AddGameCloudSaveHistoryAsync(GameCloudSaveHistoryEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO GameCloudSaveHistory(Id,GameId,TimestampUtc,Provider,Action,Direction,ResultState,LocalSnapshotId,Summary)
            VALUES($id,$game,$ts,$provider,$action,$direction,$state,$snapshot,$summary);
            DELETE FROM GameCloudSaveHistory
            WHERE GameId=$game AND Id NOT IN (
                SELECT Id FROM GameCloudSaveHistory WHERE GameId=$game ORDER BY TimestampUtc DESC LIMIT 30
            );
            """;
        command.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id);
        command.Parameters.AddWithValue("$game", entry.GameId);
        command.Parameters.AddWithValue("$ts", entry.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$provider", entry.Provider.ToString());
        command.Parameters.AddWithValue("$action", entry.Action);
        command.Parameters.AddWithValue("$direction", entry.Direction);
        command.Parameters.AddWithValue("$state", entry.ResultState);
        command.Parameters.AddWithValue("$snapshot", (object?)entry.LocalSnapshotId ?? DBNull.Value);
        command.Parameters.AddWithValue("$summary", entry.Summary);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<GameCloudSaveHistoryEntry>> GetGameCloudSaveHistoryAsync(long gameId, int limit = 20, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,GameId,TimestampUtc,Provider,Action,Direction,ResultState,LocalSnapshotId,Summary
            FROM GameCloudSaveHistory
            WHERE GameId=$game
            ORDER BY TimestampUtc DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        var list = new List<GameCloudSaveHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var provider = Enum.TryParse<CloudSaveProviderKind>(reader.GetString(3), ignoreCase: true, out var parsed)
                ? parsed : CloudSaveProviderKind.None;
            list.Add(new GameCloudSaveHistoryEntry(
                reader.GetString(0),
                reader.GetInt64(1),
                ParseDate(reader.GetString(2)) ?? DateTimeOffset.UtcNow,
                provider,
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8)));
        }
        return list;
    }
}
