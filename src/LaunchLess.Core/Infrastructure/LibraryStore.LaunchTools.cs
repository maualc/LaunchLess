using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<GameLaunchTool>> GetGameLaunchToolsAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,GameId,GameCopyId,Name,ExecutablePath,Arguments,WorkingDirectory,Phase,
                   WaitForExit,TimeoutSeconds,FailurePolicy,AutoCloseOnGameExit,IsEnabled,SortOrder
            FROM GameLaunchTools
            WHERE GameId=$game
            ORDER BY SortOrder, Name COLLATE NOCASE, Id;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        var result = new List<GameLaunchTool>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var phase = Enum.TryParse<GameLaunchToolPhase>(reader.GetString(7), ignoreCase: true, out var p)
                ? p : GameLaunchToolPhase.Companion;
            var policy = Enum.TryParse<GameLaunchToolFailurePolicy>(reader.GetString(10), ignoreCase: true, out var fp)
                ? fp : GameLaunchToolFailurePolicy.WarnAndContinue;
            result.Add(new GameLaunchTool(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                phase,
                reader.GetInt64(8) != 0,
                Math.Clamp(reader.GetInt32(9), 1, 120),
                policy,
                reader.GetInt64(11) != 0,
                reader.GetInt64(12) != 0,
                reader.GetInt32(13)));
        }
        return result;
    }

    public async Task<GameLaunchTool> SaveGameLaunchToolAsync(GameLaunchTool tool, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (string.IsNullOrWhiteSpace(tool.Name))
            throw new ArgumentException("Tool name is required.", nameof(tool));
        if (string.IsNullOrWhiteSpace(tool.ExecutablePath))
            throw new ArgumentException("Tool executable path is required.", nameof(tool));

        var normalized = tool with
        {
            Id = string.IsNullOrWhiteSpace(tool.Id) ? Guid.NewGuid().ToString("N") : tool.Id.Trim(),
            Name = tool.Name.Trim(),
            ExecutablePath = tool.ExecutablePath.Trim(),
            Arguments = tool.Arguments?.Trim() ?? "",
            WorkingDirectory = tool.WorkingDirectory?.Trim() ?? "",
            TimeoutSeconds = Math.Clamp(tool.TimeoutSeconds, 1, 120)
        };

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO GameLaunchTools(Id,GameId,GameCopyId,Name,ExecutablePath,Arguments,WorkingDirectory,Phase,
                WaitForExit,TimeoutSeconds,FailurePolicy,AutoCloseOnGameExit,IsEnabled,SortOrder)
            VALUES($id,$game,$copy,$name,$exe,$args,$dir,$phase,$wait,$timeout,$policy,$autoClose,$enabled,$sort)
            ON CONFLICT(Id) DO UPDATE SET
                GameCopyId=excluded.GameCopyId,
                Name=excluded.Name,
                ExecutablePath=excluded.ExecutablePath,
                Arguments=excluded.Arguments,
                WorkingDirectory=excluded.WorkingDirectory,
                Phase=excluded.Phase,
                WaitForExit=excluded.WaitForExit,
                TimeoutSeconds=excluded.TimeoutSeconds,
                FailurePolicy=excluded.FailurePolicy,
                AutoCloseOnGameExit=excluded.AutoCloseOnGameExit,
                IsEnabled=excluded.IsEnabled,
                SortOrder=excluded.SortOrder;
            """;
        command.Parameters.AddWithValue("$id", normalized.Id);
        command.Parameters.AddWithValue("$game", normalized.GameId);
        command.Parameters.AddWithValue("$copy", (object?)normalized.GameCopyId ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", normalized.Name);
        command.Parameters.AddWithValue("$exe", normalized.ExecutablePath);
        command.Parameters.AddWithValue("$args", normalized.Arguments);
        command.Parameters.AddWithValue("$dir", normalized.WorkingDirectory);
        command.Parameters.AddWithValue("$phase", normalized.Phase.ToString());
        command.Parameters.AddWithValue("$wait", normalized.WaitForExit ? 1 : 0);
        command.Parameters.AddWithValue("$timeout", normalized.TimeoutSeconds);
        command.Parameters.AddWithValue("$policy", normalized.FailurePolicy.ToString());
        command.Parameters.AddWithValue("$autoClose", normalized.AutoCloseOnGameExit ? 1 : 0);
        command.Parameters.AddWithValue("$enabled", normalized.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$sort", normalized.SortOrder);
        await command.ExecuteNonQueryAsync(ct);
        return normalized;
    }

    public async Task SetGameLaunchToolEnabledAsync(string toolId, bool isEnabled, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE GameLaunchTools SET IsEnabled=$enabled WHERE Id=$id;";
        command.Parameters.AddWithValue("$enabled", isEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$id", toolId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteGameLaunchToolAsync(string toolId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM GameLaunchTools WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", toolId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<GameLaunchOverrides?> GetGameLaunchOverridesAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ExtraArguments, EnvironmentJson, UpdatedAtUtc FROM GameLaunchOverrides WHERE GameId=$game;";
        command.Parameters.AddWithValue("$game", gameId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        var envList = ParseEnvironmentEntries(reader.GetString(1));
        var updated = DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt : DateTimeOffset.UtcNow;
        return new GameLaunchOverrides(gameId, reader.GetString(0), envList, updated);
    }

    public async Task SaveGameLaunchOverridesAsync(GameLaunchOverrides overrides, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var cleanArgs = overrides.ExtraArguments?.Trim() ?? "";
        var cleanEnv = overrides.EnvironmentVariables
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .Select(entry => new GameLaunchEnvironmentEntry(entry.Key.Trim(), entry.Value ?? ""))
            .ToArray();

        if (cleanArgs.Length == 0 && cleanEnv.Length == 0)
        {
            command.CommandText = "DELETE FROM GameLaunchOverrides WHERE GameId=$game;";
            command.Parameters.AddWithValue("$game", overrides.GameId);
            await command.ExecuteNonQueryAsync(ct);
            return;
        }

        command.CommandText = """
            INSERT INTO GameLaunchOverrides(GameId, ExtraArguments, EnvironmentJson, UpdatedAtUtc)
            VALUES($game, $args, $env, $updated)
            ON CONFLICT(GameId) DO UPDATE SET
                ExtraArguments=excluded.ExtraArguments,
                EnvironmentJson=excluded.EnvironmentJson,
                UpdatedAtUtc=excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$game", overrides.GameId);
        command.Parameters.AddWithValue("$args", cleanArgs);
        command.Parameters.AddWithValue("$env", JsonSerializer.Serialize(cleanEnv));
        command.Parameters.AddWithValue("$updated", UtcNow());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static IReadOnlyList<GameLaunchEnvironmentEntry> ParseEnvironmentEntries(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<GameLaunchEnvironmentEntry>();
        try
        {
            var items = JsonSerializer.Deserialize<GameLaunchEnvironmentEntry[]>(json);
            return items is { Length: > 0 }
                ? items.Where(e => !string.IsNullOrWhiteSpace(e.Key)).ToArray()
                : Array.Empty<GameLaunchEnvironmentEntry>();
        }
        catch (JsonException) { return Array.Empty<GameLaunchEnvironmentEntry>(); }
    }
}
