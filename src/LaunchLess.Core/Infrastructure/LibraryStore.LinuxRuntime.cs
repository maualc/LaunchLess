using System.Text.Json;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<LinuxGameRuntime?> GetLinuxRuntimeAsync(string copyStableId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(copyStableId);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT RuntimeKind, ProtonRuntimeId, WinePrefixPath, UseGameMode, UseMangoHud,
                UseGamescope, GamescopeArgs, PreferDedicatedGpu, EnvironmentOverridesJson
            FROM GameCopyLinuxRuntime WHERE CopyStableId=$id;
            """;
        command.Parameters.AddWithValue("$id", copyStableId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return new LinuxGameRuntime(
            Enum.Parse<LinuxRuntimeKind>(reader.GetString(0)),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetBoolean(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetBoolean(7),
            JsonSerializer.Deserialize<GameLaunchEnvironmentEntry[]>(reader.GetString(8)));
    }

    public async Task SaveLinuxRuntimeAsync(string copyStableId, LinuxGameRuntime runtime, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(copyStableId);
        ArgumentNullException.ThrowIfNull(runtime);
        if (!Enum.IsDefined(runtime.Kind)) throw new ArgumentOutOfRangeException(nameof(runtime));
        var environment = JsonSerializer.Serialize(runtime.GetValidatedEnvironment());

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO GameCopyLinuxRuntime(CopyStableId, RuntimeKind, ProtonRuntimeId, WinePrefixPath,
                UseGameMode, UseMangoHud, UseGamescope, GamescopeArgs, PreferDedicatedGpu, EnvironmentOverridesJson)
            VALUES($id, $kind, $proton, $prefix, $gamemode, $mangohud, $gamescope, $args, $gpu, $environment)
            ON CONFLICT(CopyStableId) DO UPDATE SET RuntimeKind=excluded.RuntimeKind,
                ProtonRuntimeId=excluded.ProtonRuntimeId, WinePrefixPath=excluded.WinePrefixPath,
                UseGameMode=excluded.UseGameMode, UseMangoHud=excluded.UseMangoHud, UseGamescope=excluded.UseGamescope,
                GamescopeArgs=excluded.GamescopeArgs, PreferDedicatedGpu=excluded.PreferDedicatedGpu,
                EnvironmentOverridesJson=excluded.EnvironmentOverridesJson;
            """;
        command.Parameters.AddWithValue("$id", copyStableId);
        command.Parameters.AddWithValue("$kind", runtime.Kind.ToString());
        command.Parameters.AddWithValue("$proton", (object?)runtime.ProtonRuntimeId ?? DBNull.Value);
        command.Parameters.AddWithValue("$prefix", (object?)runtime.WinePrefixPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$gamemode", (object?)runtime.UseGameMode ?? DBNull.Value);
        command.Parameters.AddWithValue("$mangohud", (object?)runtime.UseMangoHud ?? DBNull.Value);
        command.Parameters.AddWithValue("$gamescope", (object?)runtime.UseGamescope ?? DBNull.Value);
        command.Parameters.AddWithValue("$args", runtime.GamescopeArgs);
        command.Parameters.AddWithValue("$gpu", (object?)runtime.PreferDedicatedGpu ?? DBNull.Value);
        command.Parameters.AddWithValue("$environment", environment);
        await command.ExecuteNonQueryAsync(ct);
    }
}
