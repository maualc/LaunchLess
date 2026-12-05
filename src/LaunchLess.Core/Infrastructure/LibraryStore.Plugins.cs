using LaunchLess.Desktop.Models.Plugins;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<StoredPluginState>> GetPluginStatesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PluginId, IsEnabled, InstalledVersion, GrantedPermissionsJson,
                   HealthState, ConsecutiveFailures, LastError, UpdatedAtUtc
            FROM PluginStates
            ORDER BY PluginId COLLATE NOCASE;
            """;
        var states = new List<StoredPluginState>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var healthText = reader.GetString(4);
            if (!Enum.TryParse<PluginHealthState>(healthText, ignoreCase: true, out var health))
                health = PluginHealthState.Disabled;
            var updated = DateTimeOffset.TryParse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed : DateTimeOffset.UtcNow;
            states.Add(new StoredPluginState(
                reader.GetString(0),
                reader.GetInt64(1) != 0,
                reader.GetString(2),
                reader.GetString(3),
                health,
                Convert.ToInt32(reader.GetInt64(5)),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                updated));
        }
        return states;
    }

    public async Task<StoredPluginState?> GetPluginStateAsync(string pluginId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PluginId, IsEnabled, InstalledVersion, GrantedPermissionsJson,
                   HealthState, ConsecutiveFailures, LastError, UpdatedAtUtc
            FROM PluginStates
            WHERE PluginId = $id;
            """;
        command.Parameters.AddWithValue("$id", pluginId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        if (!Enum.TryParse<PluginHealthState>(reader.GetString(4), ignoreCase: true, out var health))
            health = PluginHealthState.Disabled;
        var updated = DateTimeOffset.TryParse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed : DateTimeOffset.UtcNow;
        return new StoredPluginState(
            reader.GetString(0),
            reader.GetInt64(1) != 0,
            reader.GetString(2),
            reader.GetString(3),
            health,
            Convert.ToInt32(reader.GetInt64(5)),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            updated);
    }

    public async Task SavePluginStateAsync(StoredPluginState state, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PluginStates(
                PluginId, IsEnabled, InstalledVersion, GrantedPermissionsJson,
                HealthState, ConsecutiveFailures, LastError, UpdatedAtUtc)
            VALUES($id, $enabled, $version, $perms, $health, $failures, $error, $updated)
            ON CONFLICT(PluginId) DO UPDATE SET
                IsEnabled = excluded.IsEnabled,
                InstalledVersion = excluded.InstalledVersion,
                GrantedPermissionsJson = excluded.GrantedPermissionsJson,
                HealthState = excluded.HealthState,
                ConsecutiveFailures = excluded.ConsecutiveFailures,
                LastError = excluded.LastError,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$id", state.PluginId);
        command.Parameters.AddWithValue("$enabled", state.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$version", state.InstalledVersion ?? "");
        command.Parameters.AddWithValue("$perms", state.GrantedPermissionsJson ?? "{}");
        command.Parameters.AddWithValue("$health", state.HealthState.ToString());
        command.Parameters.AddWithValue("$failures", Math.Max(0, state.ConsecutiveFailures));
        command.Parameters.AddWithValue("$error", (object?)state.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", state.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DeletePluginDataAsync(string pluginId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var table in new[] { "PluginStates", "PluginSettings", "PluginAssociations" })
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"DELETE FROM {table} WHERE PluginId = $id;";
            cmd.Parameters.AddWithValue("$id", pluginId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetPluginSettingsAsync(string pluginId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Key, Value FROM PluginSettings WHERE PluginId = $id ORDER BY Key;";
        command.Parameters.AddWithValue("$id", pluginId);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    public async Task SavePluginSettingsAsync(string pluginId, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM PluginSettings WHERE PluginId = $id;";
            clear.Parameters.AddWithValue("$id", pluginId);
            await clear.ExecuteNonQueryAsync(ct);
        }
        foreach (var (key, value) in settings)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO PluginSettings(PluginId, Key, Value) VALUES($id, $key, $value);";
            insert.Parameters.AddWithValue("$id", pluginId);
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$value", value ?? "");
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task SavePluginAssociationAsync(PluginAssociationRecord association, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PluginAssociations(PluginId, EntityType, EntityId, ExternalId, MetadataJson, UpdatedAtUtc)
            VALUES($plugin, $type, $entity, $external, $meta, $updated)
            ON CONFLICT(PluginId, EntityType, EntityId) DO UPDATE SET
                ExternalId = excluded.ExternalId,
                MetadataJson = excluded.MetadataJson,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$plugin", association.PluginId);
        command.Parameters.AddWithValue("$type", association.EntityType);
        command.Parameters.AddWithValue("$entity", association.EntityId);
        command.Parameters.AddWithValue("$external", association.ExternalId);
        command.Parameters.AddWithValue("$meta", (object?)association.MetadataJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", association.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<PluginAssociationRecord>> GetPluginAssociationsAsync(string pluginId, string entityType, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PluginId, EntityType, EntityId, ExternalId, MetadataJson, UpdatedAtUtc
            FROM PluginAssociations
            WHERE PluginId = $plugin AND EntityType = $type;
            """;
        command.Parameters.AddWithValue("$plugin", pluginId);
        command.Parameters.AddWithValue("$type", entityType);
        var list = new List<PluginAssociationRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var updated = DateTimeOffset.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed : DateTimeOffset.UtcNow;
            list.Add(new PluginAssociationRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                updated));
        }
        return list;
    }

    public async Task<PluginLibraryImportReport> ImportPluginLibraryAsync(
        string pluginId,
        LaunchLess.PluginSdk.PluginLibrarySnapshot snapshot,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new ArgumentException("Identificador de plugin obligatorio.", nameof(pluginId));
        if (!snapshot.Succeeded)
            throw new InvalidOperationException(snapshot.ErrorMessage ?? "El plugin de biblioteca devolvió un error.");

        var storeId = $"plugin:{pluginId}";
        var accountExternalId = string.IsNullOrWhiteSpace(snapshot.AccountId) ? storeId : snapshot.AccountId.Trim();
        var displayName = string.IsNullOrWhiteSpace(snapshot.AccountDisplayName) ? pluginId : snapshot.AccountDisplayName.Trim();

        var seenExternalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var game in snapshot.Games)
        {
            if (string.IsNullOrWhiteSpace(game.ExternalId) || string.IsNullOrWhiteSpace(game.Title))
                throw new InvalidOperationException("El plugin devolvió un juego sin identificador o título.");
            if (!seenExternalIds.Add(game.ExternalId.Trim()))
                throw new InvalidOperationException("El plugin devolvió juegos con identificador duplicado.");
            if (game.PlaytimeSeconds is < 0)
                throw new InvalidOperationException("El plugin devolvió tiempo jugado negativo.");
            if (!IsSafePluginLaunchTarget(game.LaunchTarget, game.IsInstalled))
                throw new InvalidOperationException($"Destino de lanzamiento no permitido en '{game.Title}'.");
            if (game.CoverUrl is not null && (!Uri.TryCreate(game.CoverUrl, UriKind.Absolute, out var cu) || cu.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException($"URL de portada no válida en '{game.Title}'.");
            if (game.BackgroundUrl is not null && (!Uri.TryCreate(game.BackgroundUrl, UriKind.Absolute, out var bu) || bu.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException($"URL de fondo no válida en '{game.Title}'.");
            if (game.IconUrl is not null && (!Uri.TryCreate(game.IconUrl, UriKind.Absolute, out var iu) || iu.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException($"URL de icono no válida en '{game.Title}'.");
        }

        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        await using (var deactivate = connection.CreateCommand())
        {
            deactivate.Transaction = transaction;
            deactivate.CommandText = "UPDATE ProviderAccounts SET IsActive=0 WHERE Provider=$provider;";
            deactivate.Parameters.AddWithValue("$provider", storeId);
            await deactivate.ExecuteNonQueryAsync(ct);
        }

        await using (var upsertAccount = connection.CreateCommand())
        {
            upsertAccount.Transaction = transaction;
            upsertAccount.CommandText = """
                INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive)
                VALUES($provider,$external,$name,1)
                ON CONFLICT(Provider,ExternalAccountId) DO UPDATE SET DisplayName=excluded.DisplayName,IsActive=1;
                """;
            upsertAccount.Parameters.AddWithValue("$provider", storeId);
            upsertAccount.Parameters.AddWithValue("$external", accountExternalId);
            upsertAccount.Parameters.AddWithValue("$name", displayName);
            await upsertAccount.ExecuteNonQueryAsync(ct);
        }

        long accountId;
        await using (var findAcc = connection.CreateCommand())
        {
            findAcc.Transaction = transaction;
            findAcc.CommandText = "SELECT Id FROM ProviderAccounts WHERE Provider=$provider AND ExternalAccountId=$external;";
            findAcc.Parameters.AddWithValue("$provider", storeId);
            findAcc.Parameters.AddWithValue("$external", accountExternalId);
            accountId = Convert.ToInt64(await findAcc.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        if (snapshot.IsComplete)
        {
            await using var clearPresent = connection.CreateCommand();
            clearPresent.Transaction = transaction;
            clearPresent.CommandText = "UPDATE GameCopyOwnership SET IsPresent=0 WHERE AccountId=$account;";
            clearPresent.Parameters.AddWithValue("$account", accountId);
            await clearPresent.ExecuteNonQueryAsync(ct);
        }

        var added = 0;
        var updated = 0;
        var syncRunId = Guid.NewGuid().ToString("N");
        foreach (var game in snapshot.Games)
        {
            var externalId = game.ExternalId.Trim();
            var title = game.Title.Trim();
            var launchTarget = (game.LaunchTarget ?? "").Trim();
            var workingDir = (game.WorkingDirectory ?? "").Trim();
            var args = (game.Arguments ?? "").Trim();
            var installState = game.IsInstalled ? "Installed" : "NotInstalled";
            var playtimeState = game.PlaytimeSeconds.HasValue ? "Available" : "Unknown";
            var playtimeSeconds = game.PlaytimeSeconds ?? 0;

            long copyId = 0;
            long existingPlaytime = 0;
            await using (var findCopy = connection.CreateCommand())
            {
                findCopy.Transaction = transaction;
                findCopy.CommandText = "SELECT Id, PlaytimeSeconds FROM GameCopies WHERE Store=$store AND ExternalId=$external LIMIT 1;";
                findCopy.Parameters.AddWithValue("$store", storeId);
                findCopy.Parameters.AddWithValue("$external", externalId);
                await using var reader = await findCopy.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    copyId = reader.GetInt64(0);
                    existingPlaytime = reader.GetInt64(1);
                }
            }

            if (copyId == 0)
            {
                long gameId;
                await using (var insertGame = connection.CreateCommand())
                {
                    insertGame.Transaction = transaction;
                    insertGame.CommandText = """
                        INSERT INTO Games(Title,Platform,ExecutablePath,Arguments,WorkingDirectory,AddedAtUtc)
                        VALUES($title,$platform,$launch,$args,$work,$now);
                        SELECT last_insert_rowid();
                        """;
                    insertGame.Parameters.AddWithValue("$title", title);
                    insertGame.Parameters.AddWithValue("$platform", storeId);
                    insertGame.Parameters.AddWithValue("$launch", launchTarget);
                    insertGame.Parameters.AddWithValue("$args", args);
                    insertGame.Parameters.AddWithValue("$work", workingDir);
                    insertGame.Parameters.AddWithValue("$now", now);
                    gameId = Convert.ToInt64(await insertGame.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                }

                await using (var insertCopy = connection.CreateCommand())
                {
                    insertCopy.Transaction = transaction;
                    insertCopy.CommandText = """
                        INSERT INTO GameCopies(
                            GameId,Store,ExternalId,LaunchTarget,Arguments,WorkingDirectory,
                            PlaytimeSeconds,LastPlayedAtUtc,LastSyncedAtUtc,IconUrl,
                            InstallState,CoverUrl,BackgroundUrl,PlaytimeState,SourceTitle)
                        VALUES(
                            $game,$store,$external,$launch,$args,$work,
                            $playtime,$lastPlayed,$now,$icon,
                            $install,$cover,$bg,$playtimeState,$title);
                        SELECT last_insert_rowid();
                        """;
                    insertCopy.Parameters.AddWithValue("$game", gameId);
                    insertCopy.Parameters.AddWithValue("$store", storeId);
                    insertCopy.Parameters.AddWithValue("$external", externalId);
                    insertCopy.Parameters.AddWithValue("$launch", launchTarget);
                    insertCopy.Parameters.AddWithValue("$args", args);
                    insertCopy.Parameters.AddWithValue("$work", workingDir);
                    insertCopy.Parameters.AddWithValue("$playtime", playtimeSeconds);
                    insertCopy.Parameters.AddWithValue("$lastPlayed", (object?)game.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
                    insertCopy.Parameters.AddWithValue("$now", now);
                    insertCopy.Parameters.AddWithValue("$icon", (object?)game.IconUrl ?? DBNull.Value);
                    insertCopy.Parameters.AddWithValue("$install", installState);
                    insertCopy.Parameters.AddWithValue("$cover", (object?)game.CoverUrl ?? DBNull.Value);
                    insertCopy.Parameters.AddWithValue("$bg", (object?)game.BackgroundUrl ?? DBNull.Value);
                    insertCopy.Parameters.AddWithValue("$playtimeState", playtimeState);
                    insertCopy.Parameters.AddWithValue("$title", title);
                    copyId = Convert.ToInt64(await insertCopy.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                }
                added++;
            }
            else
            {
                await using var updateCopy = connection.CreateCommand();
                updateCopy.Transaction = transaction;
                updateCopy.CommandText = """
                    UPDATE GameCopies SET
                        LaunchTarget = $launch,
                        Arguments = $args,
                        WorkingDirectory = $work,
                        InstallState = $install,
                        PlaytimeSeconds = CASE WHEN $hasPlaytime=1 THEN MAX(PlaytimeSeconds, $playtime) ELSE PlaytimeSeconds END,
                        PlaytimeState = CASE WHEN $hasPlaytime=1 THEN 'Available' ELSE PlaytimeState END,
                        LastPlayedAtUtc = COALESCE($lastPlayed, LastPlayedAtUtc),
                        LastSyncedAtUtc = $now,
                        CoverUrl = COALESCE($cover, CoverUrl),
                        BackgroundUrl = COALESCE($bg, BackgroundUrl),
                        IconUrl = COALESCE($icon, IconUrl),
                        SourceTitle = $title
                    WHERE Id = $copy;
                    """;
                updateCopy.Parameters.AddWithValue("$launch", launchTarget);
                updateCopy.Parameters.AddWithValue("$args", args);
                updateCopy.Parameters.AddWithValue("$work", workingDir);
                updateCopy.Parameters.AddWithValue("$install", installState);
                updateCopy.Parameters.AddWithValue("$hasPlaytime", game.PlaytimeSeconds.HasValue ? 1 : 0);
                updateCopy.Parameters.AddWithValue("$playtime", Math.Max(existingPlaytime, playtimeSeconds));
                updateCopy.Parameters.AddWithValue("$lastPlayed", (object?)game.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
                updateCopy.Parameters.AddWithValue("$now", now);
                updateCopy.Parameters.AddWithValue("$cover", (object?)game.CoverUrl ?? DBNull.Value);
                updateCopy.Parameters.AddWithValue("$bg", (object?)game.BackgroundUrl ?? DBNull.Value);
                updateCopy.Parameters.AddWithValue("$icon", (object?)game.IconUrl ?? DBNull.Value);
                updateCopy.Parameters.AddWithValue("$title", title);
                updateCopy.Parameters.AddWithValue("$copy", copyId);
                await updateCopy.ExecuteNonQueryAsync(ct);
                updated++;
            }

            if (game.IsOwned)
            {
                await using var upsertOwnership = connection.CreateCommand();
                upsertOwnership.Transaction = transaction;
                upsertOwnership.CommandText = """
                    INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId,PlaytimeSeconds,PlaytimeObservedAtUtc,LastPlayedAtUtc)
                    VALUES($account,$copy,1,$now,$run,$known,$observed,$lastPlayed)
                    ON CONFLICT(AccountId,GameCopyId) DO UPDATE SET
                        IsPresent=1,
                        LastSeenAtUtc=excluded.LastSeenAtUtc,
                        LastCompleteSyncId=excluded.LastCompleteSyncId,
                        PlaytimeSeconds=COALESCE(excluded.PlaytimeSeconds,GameCopyOwnership.PlaytimeSeconds),
                        PlaytimeObservedAtUtc=COALESCE(excluded.PlaytimeObservedAtUtc,GameCopyOwnership.PlaytimeObservedAtUtc),
                        LastPlayedAtUtc=COALESCE(excluded.LastPlayedAtUtc,GameCopyOwnership.LastPlayedAtUtc);
                    """;
                upsertOwnership.Parameters.AddWithValue("$account", accountId);
                upsertOwnership.Parameters.AddWithValue("$copy", copyId);
                upsertOwnership.Parameters.AddWithValue("$now", now);
                upsertOwnership.Parameters.AddWithValue("$run", syncRunId);
                upsertOwnership.Parameters.AddWithValue("$known", game.PlaytimeSeconds.HasValue ? game.PlaytimeSeconds.Value : DBNull.Value);
                upsertOwnership.Parameters.AddWithValue("$observed", game.PlaytimeSeconds.HasValue ? now : DBNull.Value);
                upsertOwnership.Parameters.AddWithValue("$lastPlayed", (object?)game.LastPlayedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
                await upsertOwnership.ExecuteNonQueryAsync(ct);
            }
        }

        await transaction.CommitAsync(ct);
        return new PluginLibraryImportReport(added, updated, snapshot.Games.Count);
    }

    private static bool IsSafePluginLaunchTarget(string? target, bool isInstalled)
    {
        if (string.IsNullOrWhiteSpace(target)) return !isInstalled;
        var trimmed = target.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttps) return true;
            if (uri.IsFile) return Path.IsPathRooted(uri.LocalPath);
            return false;
        }
        return Path.IsPathRooted(trimmed);
    }
}

public sealed record PluginLibraryImportReport(int Added, int Updated, int Total);
