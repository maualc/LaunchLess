using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Infrastructure;

public sealed record LocalProfileInfo(string Id, string Name, string? AvatarPath, DateTimeOffset CreatedAtUtc);

internal static class LocalProfileAvatarStorage
{
    public const string LegacyRelativePath = "profile/avatar.png";
    public static string RelativePathFor(string profileId) => $"profiles/{profileId}/avatar.png";
    /// <summary>Where a GIF avatar is kept: the original file, so it keeps moving.</summary>
    public static string AnimatedRelativePathFor(string profileId) => $"profiles/{profileId}/avatar.gif";

    public static string? ResolveRelativePath(LocalProfileInfo profile)
    {
        if (string.Equals(profile.AvatarPath, LegacyRelativePath, StringComparison.Ordinal)) return LegacyRelativePath;
        if (string.Equals(profile.AvatarPath, AnimatedRelativePathFor(profile.Id), StringComparison.Ordinal)) return profile.AvatarPath;
        return string.Equals(profile.AvatarPath, RelativePathFor(profile.Id), StringComparison.Ordinal) ? profile.AvatarPath : null;
    }

    /// <summary>Deletes the avatar file of the other format of a profile, after one of them has been saved.</summary>
    public static void DeleteOtherFormat(string dataRoot, LocalProfileInfo profile, string keptRelativePath)
    {
        foreach (var other in new[] { RelativePathFor(profile.Id), AnimatedRelativePathFor(profile.Id) })
        {
            if (string.Equals(other, keptRelativePath, StringComparison.Ordinal)) continue;
            try
            {
                var path = GetFullPath(dataRoot, profile with { AvatarPath = other });
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <param name="dataRoot">The folder that holds the pictures of the profiles (<see cref="LibraryStore.AppDataRoot"/>).</param>
    public static string GetFullPath(string dataRoot, LocalProfileInfo profile, bool createPath = false)
    {
        var relative = ResolveRelativePath(profile) ?? (createPath ? RelativePathFor(profile.Id) : string.Empty);
        if (relative.Length == 0) throw new InvalidOperationException("El perfil no tiene una imagen de avatar válida.");
        var root = Path.GetFullPath(dataRoot);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La ubicación del avatar no es válida.");
        return full;
    }
}

public sealed partial class LibraryStore
{
    public const string ActiveLocalProfilePreference = "profiles.active";
    public const string ChooseProfileAtStartupPreference = "profiles.chooseAtStartup";

    public async Task<IReadOnlyList<LocalProfileInfo>> GetLocalProfilesAsync(CancellationToken ct = default)
    {
        if (profiles is not null) return await profiles.GetProfilesAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id;";
        var result = new List<LocalProfileInfo>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(ReadLocalProfile(reader));
        return result;
    }

    public async Task<LocalProfileInfo> GetActiveLocalProfileAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var activeId = await GetActiveLocalProfileIdAsync(connection, null, ct);
        return await ReadLocalProfileAsync(connection, null, activeId, ct)
            ?? throw new InvalidOperationException("No hay ningún perfil local disponible.");
    }

    public async Task<string> GetActiveLocalProfileIdAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return await GetActiveLocalProfileIdAsync(connection, null, ct);
    }

    public async Task<LocalProfileInfo> CreateLocalProfileAsync(string name, CancellationToken ct = default)
    {
        if (profiles is not null) return await profiles.CreateProfileAsync(name, ct);
        var normalized = NormalizeProfileName(name);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var duplicate = connection.CreateCommand())
        {
            duplicate.Transaction = (SqliteTransaction)transaction;
            duplicate.CommandText = "SELECT EXISTS(SELECT 1 FROM LocalProfiles WHERE Name=$name COLLATE NOCASE);";
            duplicate.Parameters.AddWithValue("$name", normalized);
            if (Convert.ToInt64(await duplicate.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidOperationException("Ya existe un perfil con ese nombre.");
        }
        var id = Guid.NewGuid().ToString("N");
        var createdAtUtc = UtcNow();
        await using (var create = connection.CreateCommand())
        {
            create.Transaction = (SqliteTransaction)transaction;
            create.CommandText = "INSERT INTO LocalProfiles(Id,Name,CreatedAtUtc) VALUES($id,$name,$created); INSERT INTO ProfileGameState(ProfileId,GameId) SELECT $id,Id FROM Games;";
            create.Parameters.AddWithValue("$id", id);
            create.Parameters.AddWithValue("$name", normalized);
            create.Parameters.AddWithValue("$created", createdAtUtc);
            await create.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new LocalProfileInfo(id, normalized, null,
            DateTimeOffset.Parse(createdAtUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind));
    }

    public async Task<string?> GetLocalProfilePreferenceAsync(string profileId, string key, CancellationToken ct = default)
    {
        if (profiles is not null && profileId != await GetActiveLocalProfileIdAsync(ct))
            return await profiles.ReadProfilePreferenceAsync(profileId, key, ct);
        // a setting not scoped to a profile is in the library's own table (as ReadProfilePreferenceAsync reads it for the others)
        if (!ProfilePreferencePolicy.IsProfilePreference(key)) return await GetPreferenceAsync(key, ct);
        await using var connection = await OpenAsync(ct);
        return await GetProfilePreferenceAsync(connection, null, profileId, key, ct);
    }

    /// <summary>
    /// Saves settings that belong to a local profile, also one whose session is not open here (its own library when each profile has one).
    /// </summary>
    public async Task SetLocalProfilePreferencesAsync(string profileId, IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        if (values.Count == 0) return;
        // each profile has its own library, so its other settings (such as the Console background) are its own too
        if (values.Keys.FirstOrDefault(key => key.StartsWith("profile.", StringComparison.Ordinal) || ProfileDirectory.IsMachinePreference(key)) is { } invalid)
            throw new ArgumentException("The preference cannot be saved for a local profile.", invalid);
        var active = profileId == await GetActiveLocalProfileIdAsync(ct);
        if (profiles is not null && !active)
        {
            await profiles.WriteProfilePreferencesAsync(profileId, values, ct);
            return;
        }
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var (key, value) in values)
        {
            if (ProfilePreferencePolicy.IsProfilePreference(key)) await SetProfilePreferenceAsync(connection, transaction, profileId, key, value, ct);
            // one library shared by every profile: its own settings are everyone's, so only the open profile changes them
            else if (active) await SetGlobalPreferenceAsync(connection, transaction, key, value, ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task UpdateLocalProfileIdentityAsync(string profileId, string name, string? avatarPath, CancellationToken ct = default)
    {
        if (avatarPath is not null && avatarPath != LocalProfileAvatarStorage.RelativePathFor(profileId)
            && avatarPath != LocalProfileAvatarStorage.AnimatedRelativePathFor(profileId)
            && avatarPath != LocalProfileAvatarStorage.LegacyRelativePath)
            throw new ArgumentException("La ubicación del avatar no es válida.", nameof(avatarPath));
        if (profiles is not null) { await profiles.UpdateProfileIdentityAsync(profileId, name, avatarPath, ct); return; }
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        if (await ReadLocalProfileAsync(connection, tx, profileId, ct) is null)
            throw new InvalidOperationException("El perfil ya no existe.");
        await SetProfilePreferenceAsync(connection, tx, profileId, "profile.displayName", name, ct);
        if (avatarPath is not null)
            await SetProfilePreferenceAsync(connection, tx, profileId, "profile.avatarPath", avatarPath, ct);
        await tx.CommitAsync(ct);
    }

    public async Task SwitchLocalProfileAsync(string profileId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profileId)) throw new ArgumentException("El perfil seleccionado no es válido.", nameof(profileId));
        // A library belongs to one profile: this only records the choice, and the caller opens that profile's session.
        if (profiles is not null) { await profiles.SetActiveProfileAsync(profileId, ct); return; }
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var exists = connection.CreateCommand();
        exists.Transaction = (SqliteTransaction)transaction;
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM LocalProfiles WHERE Id=$id);";
        exists.Parameters.AddWithValue("$id", profileId);
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct)) == 0)
            throw new InvalidOperationException("El perfil seleccionado ya no existe.");
        await SetGlobalPreferenceAsync(connection, (SqliteTransaction)transaction, ActiveLocalProfilePreference, profileId, ct);
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }

    public async Task<LocalProfileInfo> DeleteLocalProfileAsync(string profileId, CancellationToken ct = default)
    {
        if (profiles is not null)
        {
            var open = string.Equals(profileId, await GetActiveLocalProfileIdAsync(ct), StringComparison.Ordinal);
            if (open)
            {
                await using var connection0 = await OpenAsync(ct);
                await using var running0 = connection0.CreateCommand();
                running0.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE State='Running');";
                if (Convert.ToInt64(await running0.ExecuteScalarAsync(ct)) != 0)
                    throw new InvalidOperationException("No se puede eliminar este perfil mientras tenga una partida en curso.");
            }
            return await profiles.DeleteProfileAsync(profileId, keepData: open, ct);
        }
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var profile = await ReadLocalProfileAsync(connection, (SqliteTransaction)transaction, profileId, ct)
            ?? throw new InvalidOperationException("El perfil ya no existe.");
        await using (var count = connection.CreateCommand())
        {
            count.Transaction = (SqliteTransaction)transaction;
            count.CommandText = "SELECT COUNT(*) FROM LocalProfiles;";
            if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) <= 1)
                throw new InvalidOperationException("Debe quedar al menos un perfil local.");
        }
        await using (var running = connection.CreateCommand())
        {
            running.Transaction = (SqliteTransaction)transaction;
            running.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE ProfileId=$id AND State='Running');";
            running.Parameters.AddWithValue("$id", profileId);
            if (Convert.ToInt64(await running.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidOperationException("No se puede eliminar este perfil mientras tenga una partida en curso.");
        }
        var activeId = await GetActiveLocalProfileIdAsync(connection, (SqliteTransaction)transaction, ct);
        if (string.Equals(activeId, profileId, StringComparison.Ordinal))
        {
            await using var next = connection.CreateCommand();
            next.Transaction = (SqliteTransaction)transaction;
            next.CommandText = "SELECT Id FROM LocalProfiles WHERE Id<>$id ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id LIMIT 1;";
            next.Parameters.AddWithValue("$id", profileId);
            var nextId = (string?)await next.ExecuteScalarAsync(ct)
                ?? throw new InvalidOperationException("Debe quedar al menos un perfil local.");
            await SetGlobalPreferenceAsync(connection, (SqliteTransaction)transaction, ActiveLocalProfilePreference, nextId, ct);
        }
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = (SqliteTransaction)transaction;
            delete.CommandText = "DELETE FROM LocalProfiles WHERE Id=$id;";
            delete.Parameters.AddWithValue("$id", profileId);
            if (await delete.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("El perfil ya no existe.");
        }
        await transaction.CommitAsync(ct);
        return profile;
    }

    public Task<bool> HasRunningPlaySessionAsync(CancellationToken ct = default) => HasRunningPlaySessionAsync(null, ct);

    internal async Task<bool> HasRunningPlaySessionAsync(long? copyId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE State='Running' AND ($copy IS NULL OR GameCopyId=$copy));";
        command.Parameters.AddWithValue("$copy", (object?)copyId ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0;
    }

    /// <summary>True when the profile of this library has been deleted while its session was open.</summary>
    public async Task<bool> IsLocalProfileRemovedAsync(CancellationToken ct = default) =>
        profiles is not null && await profiles.GetProfileAsync(await GetActiveLocalProfileIdAsync(ct), ct) is null;

    private async Task SyncProfileIdentityAsync(CancellationToken ct)
    {
        if (profiles is null) return;
        var profile = await GetActiveLocalProfileAsync(ct);
        await profiles.SyncIdentityAsync(profile.Id, profile.Name, profile.AvatarPath, ct);
    }

    internal static async Task<string> GetActiveLocalProfileIdAsync(SqliteConnection connection,
        SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE((SELECT Value FROM Preferences WHERE Key='profiles.active' AND EXISTS(SELECT 1 FROM LocalProfiles WHERE Id=Value)),(SELECT Id FROM LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id LIMIT 1));";
        return (string?)await command.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("No hay ningún perfil local disponible.");
    }

    internal static async Task SetGlobalPreferenceAsync(SqliteConnection connection, SqliteTransaction transaction,
        string key, string value, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<string?> GetProfilePreferenceAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string profileId, string key, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Value FROM ProfilePreferences WHERE ProfileId=$profile AND Key=$key;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$key", key);
        return (string?)await command.ExecuteScalarAsync(ct);
    }

    internal static async Task SetProfilePreferenceAsync(SqliteConnection connection, SqliteTransaction transaction,
        string profileId, string key, string value, CancellationToken ct)
    {
        if (key == "profile.displayName") value = NormalizeProfileName(value);
        if (key == "profile.displayName")
        {
            await using var duplicate = connection.CreateCommand();
            duplicate.Transaction = transaction;
            duplicate.CommandText = "SELECT EXISTS(SELECT 1 FROM LocalProfiles WHERE Id<>$profile AND Name=$name COLLATE NOCASE);";
            duplicate.Parameters.AddWithValue("$profile", profileId);
            duplicate.Parameters.AddWithValue("$name", value);
            if (Convert.ToInt64(await duplicate.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidOperationException("Ya existe un perfil con ese nombre.");
        }
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO ProfilePreferences(ProfileId,Key,Value) VALUES($profile,$key,$value) ON CONFLICT(ProfileId,Key) DO UPDATE SET Value=excluded.Value;";
            command.Parameters.AddWithValue("$profile", profileId);
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            await command.ExecuteNonQueryAsync(ct);
        }
        if (key is "profile.displayName" or "profile.avatarPath")
        {
            await using var sync = connection.CreateCommand();
            sync.Transaction = transaction;
            sync.CommandText = key == "profile.displayName"
                ? "UPDATE LocalProfiles SET Name=$value WHERE Id=$profile;"
                : "UPDATE LocalProfiles SET AvatarPath=$value WHERE Id=$profile;";
            sync.Parameters.AddWithValue("$value", value);
            sync.Parameters.AddWithValue("$profile", profileId);
            await sync.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task SetPreferenceWithinTransactionAsync(SqliteConnection connection, SqliteTransaction transaction,
        string key, string value, CancellationToken ct)
    {
        if (IsDeviceCredential(key) && CredentialSchema != "main")
        {
            await using var local = EpicCommand(connection, transaction,
                $"INSERT INTO {PreferenceTable(key)}(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;",
                ("$key", key), ("$value", value));
            await local.ExecuteNonQueryAsync(ct);
            return;
        }
        if (!ProfilePreferencePolicy.IsProfilePreference(key))
        {
            await SetGlobalPreferenceAsync(connection, transaction, key, value, ct);
            return;
        }
        var profileId = await GetActiveLocalProfileIdAsync(connection, transaction, ct);
        await SetProfilePreferenceAsync(connection, transaction, profileId, key, value, ct);
    }

    private async Task DeletePreferenceWithinTransactionAsync(SqliteConnection connection, SqliteTransaction transaction,
        string key, CancellationToken ct)
    {
        if (!ProfilePreferencePolicy.IsProfilePreference(key))
        {
            await using var global = connection.CreateCommand();
            global.Transaction = transaction;
            global.CommandText = $"DELETE FROM {PreferenceTable(key)} WHERE Key=$key;";
            global.Parameters.AddWithValue("$key", key);
            await global.ExecuteNonQueryAsync(ct);
            return;
        }
        var profileId = await GetActiveLocalProfileIdAsync(connection, transaction, ct);
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM ProfilePreferences WHERE ProfileId=$profile AND Key=$key;";
            delete.Parameters.AddWithValue("$profile", profileId);
            delete.Parameters.AddWithValue("$key", key);
            await delete.ExecuteNonQueryAsync(ct);
        }
        if (key == "profile.displayName")
        {
            await using var sync = connection.CreateCommand();
            sync.Transaction = transaction;
            sync.CommandText = "UPDATE LocalProfiles SET Name='Jugador' WHERE Id=$profile;";
            sync.Parameters.AddWithValue("$profile", profileId);
            await sync.ExecuteNonQueryAsync(ct);
        }
        else if (key == "profile.avatarPath")
        {
            await using var sync = connection.CreateCommand();
            sync.Transaction = transaction;
            sync.CommandText = "UPDATE LocalProfiles SET AvatarPath=NULL WHERE Id=$profile;";
            sync.Parameters.AddWithValue("$profile", profileId);
            await sync.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<LocalProfileInfo?> ReadLocalProfileAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string profileId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadLocalProfile(reader) : null;
    }

    private static LocalProfileInfo ReadLocalProfile(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
        DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind));

    private static string NormalizeProfileName(string name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length is < 1 or > 32) throw new ArgumentException("El nombre del perfil debe tener entre 1 y 32 caracteres.", nameof(name));
        return value;
    }
}
