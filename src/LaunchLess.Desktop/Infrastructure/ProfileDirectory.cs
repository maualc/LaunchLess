using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Infrastructure;

/// <summary>
/// The local profiles and the settings of this computer. Each profile keeps its own library database and data folder
/// (profiles/&lt;id&gt;), so profiles share no games, store connections, subscriptions, media or settings.
/// </summary>
public sealed class ProfileDirectory
{
    public const string RegistryFileName = "profiles.db";
    public const string DatabaseFileName = "library.db";
    private const string SplitStateKey = "profiles.dataSplit";
    private const string SplitOwnerKey = "profiles.dataOwner";
    // Kept in the library database itself: its file paths already point into the profile's folder.
    private const string PathsRebasedKey = "profiles.dataPathsRebased";
    private const string LegacyAppRootRebasedKey = "profiles.legacyAppRootRebased";
    internal const string PortableRootKey = "portable.lastPackageRoot";
    private const string DefaultProfileName = "Jugador";

    // Settings of the computer rather than of a person: the profile list itself, the startup picker and Windows startup.
    private static readonly HashSet<string> MachinePreferenceKeys = new(StringComparer.Ordinal)
    {
        LibraryStore.ActiveLocalProfilePreference, LibraryStore.ChooseProfileAtStartupPreference, "startup.enabled", "startup.tray"
    };

    // What stays in the application folder when the shared data of earlier versions moves into the folder of the first profile.
    private static readonly HashSet<string> ApplicationEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "profiles", "profile", "Logs", "Plugins", "taskbar-icons", "EngineSessions",
        RegistryFileName, RegistryFileName + "-wal", RegistryFileName + "-shm", RegistryFileName + ".tmp"
    };

    // Plain choices that every profile keeps when the shared data is split: no accounts, subscriptions, caches or media.
    private static readonly string[] CarriedOverSettings = ["ui.language", "controller.startup", "controller.monitor", "controller.labels"];

    private readonly string _connectionString;

    public ProfileDirectory(string root) : this(root, pooling: true) { }

    internal ProfileDirectory(string root, bool pooling)
    {
        Root = Path.GetFullPath(root);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = RegistryPath, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true, Pooling = pooling
        }.ToString();
    }

    public string Root { get; }
    public string RegistryPath => Path.Combine(Root, RegistryFileName);
    public string DataRootFor(string profileId) => Path.Combine(Root, "profiles", ValidateId(profileId));
    public string DatabasePathFor(string profileId) => Path.Combine(DataRootFor(profileId), DatabaseFileName);

    public static bool IsMachinePreference(string key) => MachinePreferenceKeys.Contains(key);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(Root);
        var legacyDatabase = Path.Combine(Root, DatabaseFileName);
        if (!File.Exists(RegistryPath))
        {
            if (File.Exists(legacyDatabase)) await CreateRegistryFromSharedLibraryAsync(legacyDatabase, ct);
            else await EnsureSchemaAsync(ct);
        }
        await EnsureSchemaAsync(ct);
        if (AppDataPaths.PortablePackageRoot is { } package && Root == AppDataPaths.ApplicationRoot)
            await InitializePortablePathsAsync(RegistryPath, package, ct);
        if (await GetPreferenceAsync(SplitStateKey, ct) == "pending") await CompleteSharedLibrarySplitAsync(legacyDatabase, ct);
        if ((await GetProfilesAsync(ct)).Count == 0) await CreateProfileAsync(DefaultProfileName, ct);
    }

    public async Task<IReadOnlyList<LocalProfileInfo>> GetProfilesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id;";
        var profiles = new List<LocalProfileInfo>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) profiles.Add(ReadProfile(reader));
        return profiles;
    }

    public async Task<LocalProfileInfo?> GetProfileAsync(string profileId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadProfileAsync(connection, null, profileId, ct);
    }

    public async Task<string> GetActiveProfileIdAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadActiveProfileIdAsync(connection, null, ct);
    }

    public async Task SetActiveProfileAsync(string profileId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        if (await ReadProfileAsync(connection, transaction, profileId, ct) is null)
            throw new InvalidOperationException("El perfil seleccionado ya no existe.");
        await WritePreferenceAsync(connection, transaction, LibraryStore.ActiveLocalProfilePreference, profileId, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<LocalProfileInfo> CreateProfileAsync(string name, CancellationToken ct = default)
    {
        var normalized = NormalizeName(name);
        await EnsureNameAvailableAsync(null, normalized, ct);
        var profile = new LocalProfileInfo(Guid.NewGuid().ToString("N"), normalized, null, DateTimeOffset.UtcNow);
        await CreateProfileDatabaseAsync(profile, [], ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            await using (var duplicate = Command(connection, transaction,
                "SELECT EXISTS(SELECT 1 FROM LocalProfiles WHERE Name=$name COLLATE NOCASE);", ("$name", normalized)))
            {
                if (Convert.ToInt64(await duplicate.ExecuteScalarAsync(ct)) != 0)
                    throw new InvalidOperationException("Ya existe un perfil con ese nombre.");
            }
            await using (var insert = Command(connection, transaction,
                "INSERT INTO LocalProfiles(Id,Name,AvatarPath,CreatedAtUtc) VALUES($id,$name,NULL,$created);",
                ("$id", profile.Id), ("$name", profile.Name), ("$created", Format(profile.CreatedAtUtc))))
                await insert.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            TryDeleteDataFolder(profile.Id);
            throw;
        }
        return profile;
    }

    public async Task UpdateProfileIdentityAsync(string profileId, string name, string? avatarPath, CancellationToken ct = default)
    {
        var normalized = NormalizeName(name);
        if (avatarPath is not null && avatarPath != LocalProfileAvatarStorage.RelativePathFor(profileId)
            && avatarPath != LocalProfileAvatarStorage.AnimatedRelativePathFor(profileId)
            && avatarPath != LocalProfileAvatarStorage.LegacyRelativePath)
            throw new ArgumentException("La ubicación del avatar no es válida.", nameof(avatarPath));
        LocalProfileInfo updated;
        await using (var connection = await OpenAsync(ct))
        await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct))
        {
            var current = await ReadProfileAsync(connection, transaction, profileId, ct)
                ?? throw new InvalidOperationException("El perfil ya no existe.");
            await EnsureNameAvailableAsync(connection, transaction, profileId, normalized, ct);
            updated = current with { Name = normalized, AvatarPath = avatarPath ?? current.AvatarPath };
            await using var update = Command(connection, transaction,
                "UPDATE LocalProfiles SET Name=$name,AvatarPath=$avatar WHERE Id=$id;",
                ("$name", updated.Name), ("$avatar", (object?)updated.AvatarPath ?? DBNull.Value), ("$id", profileId));
            await update.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        var database = DatabasePathFor(profileId);
        if (File.Exists(database)) await BindDatabaseAsync(database, updated, adoptExistingProfile: false, ct);
    }

    /// <summary>Copies the name and picture a profile chose inside its own session (its library database) to the profile list.</summary>
    internal async Task SyncIdentityAsync(string profileId, string name, string? avatarPath, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var update = Command(connection, null,
            "UPDATE LocalProfiles SET Name=$name,AvatarPath=$avatar WHERE Id=$id;",
            ("$name", NormalizeName(name)), ("$avatar", (object?)avatarPath ?? DBNull.Value), ("$id", profileId));
        await update.ExecuteNonQueryAsync(ct);
    }

    public async Task EnsureNameAvailableAsync(string? profileId, string name, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await EnsureNameAvailableAsync(connection, null, profileId, NormalizeName(name), ct);
    }

    /// <summary>Removes a profile from the list together with its data folder. The folder of the profile whose session is open
    /// (<paramref name="keepData"/>) is removed by <see cref="PurgeRemovedProfilesAsync"/> once that session has closed.</summary>
    public async Task<LocalProfileInfo> DeleteProfileAsync(string profileId, bool keepData = false, CancellationToken ct = default)
    {
        var database = DatabasePathFor(profileId);
        if (File.Exists(database) && await HasRunningSessionAsync(database, ct))
            throw new InvalidOperationException("No se puede eliminar este perfil mientras tenga una partida en curso.");
        LocalProfileInfo profile;
        await using (var connection = await OpenAsync(ct))
        await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct))
        {
            profile = await ReadProfileAsync(connection, transaction, profileId, ct)
                ?? throw new InvalidOperationException("El perfil ya no existe.");
            await using (var count = Command(connection, transaction, "SELECT COUNT(*) FROM LocalProfiles;"))
            {
                if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) <= 1)
                    throw new InvalidOperationException("Debe quedar al menos un perfil local.");
            }
            if (string.Equals(await ReadActiveProfileIdAsync(connection, transaction, ct), profileId, StringComparison.Ordinal))
            {
                await using var next = Command(connection, transaction,
                    "SELECT Id FROM LocalProfiles WHERE Id<>$id ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id LIMIT 1;", ("$id", profileId));
                var nextId = (string?)await next.ExecuteScalarAsync(ct)
                    ?? throw new InvalidOperationException("Debe quedar al menos un perfil local.");
                await WritePreferenceAsync(connection, transaction, LibraryStore.ActiveLocalProfilePreference, nextId, ct);
            }
            await using (var delete = Command(connection, transaction, "DELETE FROM LocalProfiles WHERE Id=$id;", ("$id", profileId)))
                await delete.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        if (!keepData) TryDeleteDataFolder(profileId);
        return profile;
    }

    /// <summary>Deletes the data folders of profiles that are no longer in the list, except the one whose session is open.</summary>
    public async Task PurgeRemovedProfilesAsync(string? openProfileId, CancellationToken ct = default)
    {
        var folder = Path.Combine(Root, "profiles");
        if (!Directory.Exists(folder)) return;
        var known = (await GetProfilesAsync(ct)).Select(profile => profile.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in Directory.EnumerateDirectories(folder))
        {
            var id = Path.GetFileName(directory);
            if (known.Contains(id) || string.Equals(id, openProfileId, StringComparison.OrdinalIgnoreCase) || !IsValidId(id)) continue;
            TryDeleteDataFolder(id);
        }
    }

    public async Task<string?> GetPreferenceAsync(string key, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = Command(connection, null, "SELECT Value FROM Preferences WHERE Key=$key;", ("$key", key));
        return (string?)await command.ExecuteScalarAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllPreferencesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = Command(connection, null, "SELECT Key,Value FROM Preferences;");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct)) values[reader.GetString(0)] = reader.GetString(1);
        return values;
    }

    public async Task SetPreferenceAsync(string key, string value, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await WritePreferenceAsync(connection, null, key, value, ct);
    }

    public async Task SetPreferencesAsync(IEnumerable<KeyValuePair<string, string>> values, CancellationToken ct = default)
    {
        var items = values.ToArray();
        if (items.Length == 0) return;
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var (key, value) in items)
            await WritePreferenceAsync(connection, transaction, key, value, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task DeletePreferenceAsync(string key, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = Command(connection, null, "DELETE FROM Preferences WHERE Key=$key;", ("$key", key));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DeletePreferencesAsync(IEnumerable<string> keys, CancellationToken ct = default)
    {
        var items = keys.ToArray();
        if (items.Length == 0) return;
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var key in items)
        {
            await using var command = Command(connection, transaction, "DELETE FROM Preferences WHERE Key=$key;", ("$key", key));
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>Reads a setting of another profile without opening its session (for example, the background of its card).</summary>
    public async Task<string?> ReadProfilePreferenceAsync(string profileId, string key, CancellationToken ct = default)
    {
        var database = DatabasePathFor(profileId);
        if (!File.Exists(database)) return null;
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);
        await using var command = ProfilePreferencePolicy.IsProfilePreference(key)
            ? Command(connection, null, "SELECT Value FROM ProfilePreferences WHERE ProfileId=$profile AND Key=$key;", ("$profile", profileId), ("$key", key))
            : Command(connection, null, "SELECT Value FROM Preferences WHERE Key=$key;", ("$key", key));
        try { return (string?)await command.ExecuteScalarAsync(ct); }
        catch (SqliteException) { return null; }
    }

    /// <summary>Saves settings of another profile without opening its session (the look chosen while editing it).</summary>
    public async Task WriteProfilePreferencesAsync(string profileId, IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        if (values.Count == 0) return;
        if (values.Keys.FirstOrDefault(key => IsMachinePreference(key) || key.StartsWith("profile.", StringComparison.Ordinal)) is { } shared)
            throw new ArgumentException("The preference is not kept in a profile's library.", shared);
        var database = DatabasePathFor(profileId);
        if (!File.Exists(database))
        {
            var profile = await GetProfileAsync(profileId, ct) ?? throw new InvalidOperationException("El perfil ya no existe.");
            await CreateProfileDatabaseAsync(profile, [], ct);
        }
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var (key, value) in values)
        {
            // where ReadProfilePreferenceAsync looks: the profile's own table, or the library's for its other settings
            await using var command = ProfilePreferencePolicy.IsProfilePreference(key)
                ? Command(connection, transaction,
                    "INSERT INTO ProfilePreferences(ProfileId,Key,Value) VALUES($profile,$key,$value) ON CONFLICT(ProfileId,Key) DO UPDATE SET Value=excluded.Value;",
                    ("$profile", profileId), ("$key", key), ("$value", value))
                : Command(connection, transaction,
                    "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;",
                    ("$key", key), ("$value", value));
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>Opens the library of a profile, creating it when the profile has none yet.</summary>
    public async Task<LibraryStore> OpenStoreAsync(string profileId, CancellationToken ct = default)
    {
        var profile = await GetProfileAsync(profileId, ct) ?? throw new InvalidOperationException("El perfil seleccionado ya no existe.");
        var database = DatabasePathFor(profile.Id);
        if (!File.Exists(database)) await CreateProfileDatabaseAsync(profile, [], ct);
        var store = new LibraryStore(database, this);
        await store.InitializeAsync(ct);
        if (AppDataPaths.PortablePackageRoot is { } package && Root == AppDataPaths.ApplicationRoot)
            await InitializePortablePathsAsync(database, package, ct);
        await BindDatabaseAsync(database, profile, adoptExistingProfile: false, ct);
        await RebaseMovedPathsAsync(database, DataRootFor(profile.Id), ct);
        await RebaseLegacyAppRootPathsAsync(database, ct);
        return store;
    }

    /// <summary>
    /// The library keeps some files by absolute path (cached covers and backgrounds, media). They moved from the application folder
    /// into the profile's folder with the library, so those paths are pointed there. Runs once per library.
    /// </summary>
    private async Task RebaseMovedPathsAsync(string database, string dataRoot, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, Pooling = true
        }.ToString());
        await connection.OpenAsync(ct);
        await using (var done = Command(connection, null, "SELECT EXISTS(SELECT 1 FROM Preferences WHERE Key=$key);", ("$key", PathsRebasedKey)))
            if (Convert.ToInt64(await done.ExecuteScalarAsync(ct)) != 0) return;
        var oldPrefix = Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var newPrefix = Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var columns = new List<(string Table, string Column)>();
        await using (var tables = Command(connection, null,
            "SELECT m.name,p.name FROM sqlite_master m JOIN pragma_table_info(m.name) p WHERE m.type='table' AND m.name NOT LIKE 'sqlite_%' AND (p.type='' OR upper(p.type) LIKE '%TEXT%' OR upper(p.type) LIKE '%CHAR%');"))
        await using (var reader = await tables.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) columns.Add((reader.GetString(0), reader.GetString(1)));
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var (table, column) in columns)
        {
            var rows = new List<(long RowId, string Value)>();
            await using (var read = Command(connection, transaction,
                $"SELECT rowid,\"{column}\" FROM \"{table}\" WHERE typeof(\"{column}\")='text' AND lower(substr(\"{column}\",1,$length))=lower($prefix);",
                ("$length", oldPrefix.Length), ("$prefix", oldPrefix)))
            await using (var reader = await read.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetString(1)));
            foreach (var (rowId, value) in rows)
            {
                var relative = value[oldPrefix.Length..];
                var firstSegment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (ApplicationEntries.Contains(firstSegment)) continue;
                await using var update = Command(connection, transaction,
                    $"UPDATE \"{table}\" SET \"{column}\"=$value WHERE rowid=$row;", ("$value", newPrefix + relative), ("$row", rowId));
                await update.ExecuteNonQueryAsync(ct);
            }
        }
        foreach (var jsonTable in new[] { "Preferences", "ProfilePreferences" })
        {
            if (!columns.Any(item => item.Table == jsonTable && item.Column == "Value")) continue;
            var jsonRows = new List<(long RowId, string Value)>();
            await using (var readJson = Command(connection, transaction,
                $"SELECT rowid,Value FROM \"{jsonTable}\" WHERE Key='media.storageRoots' AND typeof(Value)='text';"))
            await using (var reader = await readJson.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) jsonRows.Add((reader.GetInt64(0), reader.GetString(1)));
            foreach (var (rowId, rawJson) in jsonRows)
            {
                try
                {
                    var items = System.Text.Json.JsonSerializer.Deserialize<string[]>(rawJson);
                    if (items is null || items.Length == 0) continue;
                    var changed = false;
                    for (var i = 0; i < items.Length; i++)
                    {
                        if (!items[i].StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var relative = items[i][oldPrefix.Length..];
                        var firstSegment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                        if (ApplicationEntries.Contains(firstSegment)) continue;
                        items[i] = newPrefix + relative;
                        changed = true;
                    }
                    if (!changed) continue;
                    await using var updateJson = Command(connection, transaction,
                        $"UPDATE \"{jsonTable}\" SET Value=$value WHERE rowid=$row;",
                        ("$value", System.Text.Json.JsonSerializer.Serialize(items)), ("$row", rowId));
                    await updateJson.ExecuteNonQueryAsync(ct);
                }
                catch (System.Text.Json.JsonException) { }
            }
        }
        await WritePreferenceAsync(connection, transaction, PathsRebasedKey, "1", ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Rewrites absolute paths stored inside a migrated database from the pre-rename LauncherLess data folder
    /// to the current LaunchLess data folder. Runs once per library when Root is named "LaunchLess" (or when invoked explicitly).
    /// </summary>
    internal Task RebaseLegacyAppRootPathsAsync(string database, CancellationToken ct, string? legacyRootOverride = null)
    {
        var legacyRoot = legacyRootOverride;
        if (legacyRoot is null)
        {
            if (!string.Equals(Path.GetFileName(Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    "LaunchLess", StringComparison.OrdinalIgnoreCase))
                return Task.CompletedTask;
            var parent = Path.GetDirectoryName(Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent)) return Task.CompletedTask;
            legacyRoot = Path.Combine(parent, "LauncherLess");
        }
        return RebasePrefixPathsAsync(database, legacyRoot, Root, LegacyAppRootRebasedKey, ct);
    }

    private static async Task RebasePrefixPathsAsync(string database, string oldRoot, string newRoot, string markerKey, CancellationToken ct)
        => await RebasePrefixPathsAsync(database, oldRoot, newRoot, markerKey, "1", ct);

    private static async Task RebasePrefixPathsAsync(string database, string oldRoot, string newRoot, string markerKey, string markerValue, CancellationToken ct)
    {
        var oldPrefix = Path.GetFullPath(oldRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var newPrefix = Path.GetFullPath(newRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (string.Equals(oldPrefix, newPrefix, StringComparison.OrdinalIgnoreCase)) return;

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);
        await using (var done = Command(connection, null, "SELECT EXISTS(SELECT 1 FROM Preferences WHERE Key=$key AND Value=$value);",
            ("$key", markerKey), ("$value", markerValue)))
            if (Convert.ToInt64(await done.ExecuteScalarAsync(ct)) != 0) return;
        var columns = new List<(string Table, string Column)>();
        await using (var tables = Command(connection, null,
            "SELECT m.name,p.name FROM sqlite_master m JOIN pragma_table_info(m.name) p WHERE m.type='table' AND m.name NOT LIKE 'sqlite_%' AND (p.type='' OR upper(p.type) LIKE '%TEXT%' OR upper(p.type) LIKE '%CHAR%');"))
        await using (var reader = await tables.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) columns.Add((reader.GetString(0), reader.GetString(1)));
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var (table, column) in columns)
        {
            var rows = new List<(long RowId, string Value)>();
            await using (var read = Command(connection, transaction,
                $"SELECT rowid,\"{column}\" FROM \"{table}\" WHERE typeof(\"{column}\")='text' AND lower(substr(\"{column}\",1,$length))=lower($prefix);",
                ("$length", oldPrefix.Length), ("$prefix", oldPrefix)))
            await using (var reader = await read.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetString(1)));
            foreach (var (rowId, value) in rows)
            {
                var relative = value[oldPrefix.Length..];
                await using var update = Command(connection, transaction,
                    $"UPDATE \"{table}\" SET \"{column}\"=$value WHERE rowid=$row;", ("$value", newPrefix + relative), ("$row", rowId));
                await update.ExecuteNonQueryAsync(ct);
            }
        }
        foreach (var jsonTable in new[] { "Preferences", "ProfilePreferences" })
        {
            if (!columns.Any(item => item.Table == jsonTable && item.Column == "Value")) continue;
            var jsonRows = new List<(long RowId, string Value)>();
            await using (var readJson = Command(connection, transaction,
                $"SELECT rowid,Value FROM \"{jsonTable}\" WHERE Key='media.storageRoots' AND typeof(Value)='text';"))
            await using (var reader = await readJson.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) jsonRows.Add((reader.GetInt64(0), reader.GetString(1)));
            foreach (var (rowId, rawJson) in jsonRows)
            {
                try
                {
                    var items = System.Text.Json.JsonSerializer.Deserialize<string[]>(rawJson);
                    if (items is null || items.Length == 0) continue;
                    var changed = false;
                    for (var i = 0; i < items.Length; i++)
                    {
                        if (!items[i].StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        items[i] = newPrefix + items[i][oldPrefix.Length..];
                        changed = true;
                    }
                    if (!changed) continue;
                    await using var updateJson = Command(connection, transaction,
                        $"UPDATE \"{jsonTable}\" SET Value=$value WHERE rowid=$row;",
                        ("$value", System.Text.Json.JsonSerializer.Serialize(items)), ("$row", rowId));
                    await updateJson.ExecuteNonQueryAsync(ct);
                }
                catch (System.Text.Json.JsonException) { }
            }
        }
        await WritePreferenceAsync(connection, transaction, markerKey, markerValue, ct);
        await transaction.CommitAsync(ct);
    }

    internal static async Task InitializePortablePathsAsync(string database, string packageRoot, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);
        await using var read = Command(connection, null, "SELECT Value FROM Preferences WHERE Key=$key;", ("$key", PortableRootKey));
        var previous = (string?)await read.ExecuteScalarAsync(ct);
        if (string.Equals(previous, packageRoot, StringComparison.OrdinalIgnoreCase)) return;
        if (previous is not null && Path.IsPathFullyQualified(previous))
        {
            await connection.CloseAsync();
            await RebasePrefixPathsAsync(database, previous, packageRoot, PortableRootKey, packageRoot, ct);
        }
        else
            await WritePreferenceAsync(connection, null, PortableRootKey, packageRoot, ct);
    }

    internal static async Task RebasePortableCopyAsync(string database, string fromData, string toData, string package, CancellationToken ct)
    {
        await RebasePrefixPathsAsync(database, fromData, toData, "portable.sourceDataRebased", toData, ct);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);
        await WritePreferenceAsync(connection, null, PortableRootKey, package, ct);
    }

    /// <summary>
    /// Makes a library database belong to one profile: its only local profile row is that profile, with the name and picture of
    /// the list, and the settings of the computer are not kept in it. With <paramref name="adoptExistingProfile"/> the personal data
    /// of the database's own profile (from a restored copy) is moved to this profile first instead of being discarded.
    /// </summary>
    internal static async Task BindDatabaseAsync(string database, LocalProfileInfo profile, bool adoptExistingProfile, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, Pooling = true
        }.ToString());
        await connection.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using (var defer = Command(connection, transaction, "PRAGMA defer_foreign_keys=ON;"))
            await defer.ExecuteNonQueryAsync(ct);
        await using (var exists = Command(connection, transaction, "SELECT EXISTS(SELECT 1 FROM LocalProfiles WHERE Id=$id);", ("$id", profile.Id)))
        {
            var present = Convert.ToInt64(await exists.ExecuteScalarAsync(ct)) != 0;
            if (!present && adoptExistingProfile)
            {
                await using var source = Command(connection, transaction,
                    "SELECT COALESCE((SELECT Value FROM Preferences WHERE Key='profiles.active' AND EXISTS(SELECT 1 FROM LocalProfiles WHERE Id=Value)),(SELECT Id FROM LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id LIMIT 1));");
                if (await source.ExecuteScalarAsync(ct) is string sourceId)
                {
                    await using var insert = Command(connection, transaction,
                        "INSERT INTO LocalProfiles(Id,Name,AvatarPath,CreatedAtUtc) VALUES($id,$name,$avatar,$created);",
                        ("$id", profile.Id), ("$name", profile.Name), ("$avatar", (object?)profile.AvatarPath ?? DBNull.Value), ("$created", Format(profile.CreatedAtUtc)));
                    await insert.ExecuteNonQueryAsync(ct);
                    await using var adopt = Command(connection, transaction, """
                        UPDATE ProfilePreferences SET ProfileId=$id WHERE ProfileId=$source;
                        UPDATE ProfileGameState SET ProfileId=$id WHERE ProfileId=$source;
                        UPDATE ProfileCollections SET ProfileId=$id WHERE ProfileId=$source;
                        UPDATE ProfileGameCollections SET ProfileId=$id WHERE ProfileId=$source;
                        UPDATE PlaySessions SET ProfileId=$id WHERE ProfileId=$source OR ProfileId IS NULL;
                        """, ("$id", profile.Id), ("$source", sourceId));
                    await adopt.ExecuteNonQueryAsync(ct);
                }
            }
        }
        await using (var bind = Command(connection, transaction, """
            INSERT INTO LocalProfiles(Id,Name,AvatarPath,CreatedAtUtc) VALUES($id,$name,$avatar,$created)
                ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name,AvatarPath=excluded.AvatarPath;
            DELETE FROM LocalProfiles WHERE Id<>$id;
            UPDATE PlaySessions SET ProfileId=$id WHERE ProfileId IS NULL;
            DELETE FROM Preferences WHERE Key IN ('profiles.active','profiles.chooseAtStartup','startup.enabled','startup.tray');
            INSERT INTO ProfilePreferences(ProfileId,Key,Value) VALUES($id,'profile.displayName',$name)
                ON CONFLICT(ProfileId,Key) DO UPDATE SET Value=excluded.Value;
            DELETE FROM ProfilePreferences WHERE ProfileId=$id AND Key='profile.avatarPath' AND $avatar IS NULL;
            INSERT INTO ProfilePreferences(ProfileId,Key,Value) SELECT $id,'profile.avatarPath',$avatar WHERE $avatar IS NOT NULL
                ON CONFLICT(ProfileId,Key) DO UPDATE SET Value=excluded.Value;
            INSERT OR IGNORE INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden)
                SELECT $id,Id,Tags,IsFavorite,IsHidden FROM Games;
            """, ("$id", profile.Id), ("$name", profile.Name), ("$avatar", (object?)profile.AvatarPath ?? DBNull.Value),
            ("$created", Format(profile.CreatedAtUtc))))
            await bind.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task CreateProfileDatabaseAsync(LocalProfileInfo profile, IReadOnlyList<(string Key, string Value)> settings, CancellationToken ct)
    {
        var target = DatabasePathFor(profile.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var staging = target + ".new";
        DeleteDatabaseFiles(staging);
        await new LibraryStore(staging).InitializeAsync(ct);
        await BindDatabaseAsync(staging, profile, adoptExistingProfile: false, ct);
        if (settings.Count > 0)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = staging, Pooling = false }.ToString());
            await connection.OpenAsync(ct);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            foreach (var (key, value) in settings)
            {
                await using var write = ProfilePreferencePolicy.IsProfilePreference(key)
                    ? Command(connection, transaction,
                        "INSERT INTO ProfilePreferences(ProfileId,Key,Value) VALUES($profile,$key,$value) ON CONFLICT(ProfileId,Key) DO UPDATE SET Value=excluded.Value;",
                        ("$profile", profile.Id), ("$key", key), ("$value", value))
                    : Command(connection, transaction,
                        "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;",
                        ("$key", key), ("$value", value));
                await write.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
        SqliteConnection.ClearAllPools();
        File.Move(staging, target, overwrite: false);
    }

    // Earlier versions kept one library for all profiles. The first profile created keeps it (games, store connections,
    // subscriptions, media and caches); the others keep their own settings, appearance and picture and start an empty library.
    private async Task CreateRegistryFromSharedLibraryAsync(string sharedDatabase, CancellationToken ct)
    {
        await new LibraryStore(sharedDatabase).InitializeAsync(ct);
        var profiles = new List<LocalProfileInfo>();
        var machine = new List<(string Key, string Value)>();
        await using (var shared = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sharedDatabase, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            await shared.OpenAsync(ct);
            await using (var read = Command(shared, null, "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id;"))
            await using (var reader = await read.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) profiles.Add(ReadProfile(reader));
            await using (var read = Command(shared, null, "SELECT Key,Value FROM Preferences;"))
            await using (var reader = await read.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    if (IsMachinePreference(reader.GetString(0))) machine.Add((reader.GetString(0), reader.GetString(1)));
        }
        if (profiles.Count == 0) throw new InvalidOperationException("No se encontraron perfiles locales en la biblioteca.");
        var staging = RegistryPath + ".tmp";
        DeleteDatabaseFiles(staging);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = staging, Pooling = false }.ToString()))
        {
            await connection.OpenAsync(ct);
            await CreateSchemaAsync(connection, ct);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            foreach (var profile in profiles)
            {
                await using var insert = Command(connection, transaction,
                    "INSERT INTO LocalProfiles(Id,Name,AvatarPath,CreatedAtUtc) VALUES($id,$name,$avatar,$created);",
                    ("$id", profile.Id), ("$name", profile.Name), ("$avatar", (object?)profile.AvatarPath ?? DBNull.Value), ("$created", Format(profile.CreatedAtUtc)));
                await insert.ExecuteNonQueryAsync(ct);
            }
            foreach (var (key, value) in machine) await WritePreferenceAsync(connection, transaction, key, value, ct);
            await WritePreferenceAsync(connection, transaction, SplitOwnerKey, profiles[0].Id, ct);
            await WritePreferenceAsync(connection, transaction, SplitStateKey, "pending", ct);
            await transaction.CommitAsync(ct);
        }
        File.Move(staging, RegistryPath);
    }

    // Each step can run again after an interruption: what has already moved or been created is left as it is.
    private async Task CompleteSharedLibrarySplitAsync(string sharedDatabase, CancellationToken ct)
    {
        var ownerId = await GetPreferenceAsync(SplitOwnerKey, ct) ?? throw new InvalidOperationException("No se pudo completar la separación de perfiles.");
        var owner = await GetProfileAsync(ownerId, ct) ?? (await GetProfilesAsync(ct)).FirstOrDefault()
            ?? throw new InvalidOperationException("No se encontraron perfiles locales.");
        var ownerRoot = DataRootFor(owner.Id);
        var ownerDatabase = DatabasePathFor(owner.Id);
        Directory.CreateDirectory(ownerRoot);
        if (File.Exists(sharedDatabase) && !File.Exists(ownerDatabase))
        {
            await using (var checkpoint = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sharedDatabase, Pooling = false }.ToString()))
            {
                await checkpoint.OpenAsync(ct);
                await using var command = Command(checkpoint, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                await command.ExecuteNonQueryAsync(ct);
            }
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "-wal", "-shm" })
                if (File.Exists(sharedDatabase + suffix) && !File.Exists(ownerDatabase + suffix)) File.Move(sharedDatabase + suffix, ownerDatabase + suffix);
            File.Move(sharedDatabase, ownerDatabase);
        }
        if (!File.Exists(ownerDatabase))
            throw new InvalidOperationException("No se encontró la biblioteca que se estaba separando por perfiles.");

        var allEntriesMoved = true;
        foreach (var entry in Directory.EnumerateFileSystemEntries(Root))
        {
            var name = Path.GetFileName(entry);
            if (ApplicationEntries.Contains(name)) continue;
            var target = Path.Combine(ownerRoot, name);
            if (File.Exists(target) || Directory.Exists(target)) continue;
            try
            {
                if (Directory.Exists(entry)) Directory.Move(entry, target);
                else File.Move(entry, target);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                allEntriesMoved = false;
                Trace.WriteLine($"Profile data split: {name} stays in the application folder ({error.GetType().Name}).");
            }
        }

        var profiles = await GetProfilesAsync(ct);
        foreach (var profile in profiles.Where(profile => profile.Id != owner.Id))
        {
            if (File.Exists(DatabasePathFor(profile.Id))) continue;
            var settings = new List<(string Key, string Value)>();
            await using (var shared = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ownerDatabase, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                await shared.OpenAsync(ct);
                await using (var read = Command(shared, null, "SELECT Key,Value FROM ProfilePreferences WHERE ProfileId=$id;", ("$id", profile.Id)))
                await using (var reader = await read.ExecuteReaderAsync(ct))
                    while (await reader.ReadAsync(ct)) settings.Add((reader.GetString(0), reader.GetString(1)));
                foreach (var key in CarriedOverSettings)
                {
                    await using var read = Command(shared, null, "SELECT Value FROM Preferences WHERE Key=$key;", ("$key", key));
                    if (await read.ExecuteScalarAsync(ct) is string value) settings.Add((key, value));
                }
            }
            await CreateProfileDatabaseAsync(profile, settings, ct);
        }
        await BindDatabaseAsync(ownerDatabase, owner, adoptExistingProfile: false, ct);
        await RebaseMovedPathsAsync(ownerDatabase, ownerRoot, ct);
        if (allEntriesMoved)
        {
            await SetPreferenceAsync(SplitStateKey, "done", ct);
            await DeletePreferenceAsync(SplitOwnerKey, ct);
        }
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await CreateSchemaAsync(connection, ct);
    }

    private static async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = Command(connection, null, """
            CREATE TABLE IF NOT EXISTS LocalProfiles (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL CHECK(length(trim(Name)) BETWEEN 1 AND 32),
                AvatarPath TEXT,
                CreatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Preferences (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL);
            PRAGMA user_version=1;
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> HasRunningSessionAsync(string database, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync(ct);
        await using var command = Command(connection, null, "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE State='Running');");
        try { return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0; }
        catch (SqliteException) { return false; }
    }

    private static async Task EnsureNameAvailableAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string? profileId, string name, CancellationToken ct)
    {
        await using var duplicate = Command(connection, transaction,
            "SELECT EXISTS(SELECT 1 FROM LocalProfiles WHERE ($id IS NULL OR Id<>$id) AND Name=$name COLLATE NOCASE);",
            ("$id", (object?)profileId ?? DBNull.Value), ("$name", name));
        if (Convert.ToInt64(await duplicate.ExecuteScalarAsync(ct)) != 0)
            throw new InvalidOperationException("Ya existe un perfil con ese nombre.");
    }

    private static async Task<string> ReadActiveProfileIdAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = Command(connection, transaction,
            "SELECT COALESCE((SELECT Value FROM Preferences WHERE Key='profiles.active' AND EXISTS(SELECT 1 FROM LocalProfiles WHERE Id=Value)),(SELECT Id FROM LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id LIMIT 1));");
        return (string?)await command.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("No hay ningún perfil local disponible.");
    }

    private static async Task<LocalProfileInfo?> ReadProfileAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string profileId, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles WHERE Id=$id;", ("$id", profileId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadProfile(reader) : null;
    }

    private static LocalProfileInfo ReadProfile(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
        DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

    private static async Task WritePreferenceAsync(SqliteConnection connection, SqliteTransaction? transaction, string key, string value, CancellationToken ct)
    {
        await using var command = Command(connection, transaction,
            "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;", ("$key", key), ("$value", value));
        await command.ExecuteNonQueryAsync(ct);
    }

    private void TryDeleteDataFolder(string profileId)
    {
        var folder = DataRootFor(profileId);
        if (!Directory.Exists(folder)) return;
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Profile data folder kept until the next start: {error.GetType().Name}");
        }
    }

    private static void DeleteDatabaseFiles(string path)
    {
        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            if (File.Exists(file)) File.Delete(file);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    internal static string NormalizeName(string name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length is < 1 or > 32) throw new ArgumentException("El nombre del perfil debe tener entre 1 y 32 caracteres.", nameof(name));
        return value;
    }

    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static bool IsValidId(string id) =>
        id.Length is >= 1 and <= 64 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string ValidateId(string id) =>
        IsValidId(id ?? string.Empty) ? id! : throw new ArgumentException("El perfil seleccionado no es válido.", nameof(id));
}
