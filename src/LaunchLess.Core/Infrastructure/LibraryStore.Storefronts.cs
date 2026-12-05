namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<StorefrontConnectionSnapshot> CaptureStorefrontConnectionAsync(string provider, CancellationToken ct)
    {
        if (Services.Storefronts.ConnectionProviderRegistry.Find(provider) is null) _ = Services.Storefronts.StorefrontDefinition.Get(provider);
        var snapshot = new StorefrontConnectionSnapshot(provider);
        await using var connection = await OpenCredentialsAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id FROM ProviderAccounts WHERE Provider=$provider AND IsActive=1;";
            command.Parameters.AddWithValue("$provider", provider);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) snapshot.ActiveAccounts.Add(reader.GetInt64(0));
        }
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT s.AccountId,s.ProtectedSession,s.UpdatedAtUtc FROM {CredentialSchema}.ProviderSessions s JOIN ProviderAccounts a ON a.Id=s.AccountId WHERE a.Provider=$provider;";
            command.Parameters.AddWithValue("$provider", provider);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) snapshot.Sessions.Add((reader.GetInt64(0), (byte[])reader[1], reader.GetString(2)));
        }
        foreach (var key in ConnectionPreferenceKeys(provider)) snapshot.Preferences[key] = await GetPreferenceAsync(key, ct);
        return snapshot;
    }

    public async Task RestoreStorefrontConnectionAsync(StorefrontConnectionSnapshot snapshot, CancellationToken ct)
    {
        await using var connection = await OpenCredentialsAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using (var reset = EpicCommand(connection, transaction,
            $"UPDATE ProviderAccounts SET IsActive=0 WHERE Provider=$provider; DELETE FROM {CredentialSchema}.ProviderSessions WHERE AccountId IN(SELECT Id FROM ProviderAccounts WHERE Provider=$provider);", ("$provider", snapshot.Provider)))
            await reset.ExecuteNonQueryAsync(ct);
        foreach (var id in snapshot.ActiveAccounts)
        {
            await using var command = EpicCommand(connection, transaction, "UPDATE ProviderAccounts SET IsActive=1 WHERE Id=$id AND Provider=$provider;", ("$id", id), ("$provider", snapshot.Provider));
            await command.ExecuteNonQueryAsync(ct);
        }
        foreach (var session in snapshot.Sessions)
        {
            await using var command = EpicCommand(connection, transaction, $"INSERT INTO {CredentialSchema}.ProviderSessions(AccountId,ProtectedSession,UpdatedAtUtc) VALUES($id,$value,$date);", ("$id", session.Id), ("$value", session.Value), ("$date", session.Date));
            await command.ExecuteNonQueryAsync(ct);
        }
        foreach (var (key, value) in snapshot.Preferences)
        {
            await using var command = value is null
                ? EpicCommand(connection, transaction, $"DELETE FROM {PreferenceTable(key)} WHERE Key=$key;", ("$key", key))
                : EpicCommand(connection, transaction, $"INSERT INTO {PreferenceTable(key)}(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;", ("$key", key), ("$value", value));
            await command.ExecuteNonQueryAsync(ct);
        }
        transaction.Commit();
    }

    private static string[] ConnectionPreferenceKeys(string provider) => provider == "Steam"
        ? ["steam.webSession.protected.v1", "steam.libraryAuth.method", "steam.libraryAuth.needsReconnect", "steam.apiKey.protected", "steam.id", "achievement.profile.Steam"]
        : provider == "GOG" ? ["achievement.profile.GOG", "gog.libraryAuth.needsReconnect"]
        : provider == "Ubisoft" ? [AccountLibraryReconnectKey(provider), Services.Storefronts.AccountLibraryPreferenceKeys.UbisoftSession]
        : provider == "BattleNet" ? [AccountLibraryReconnectKey(provider), Services.Storefronts.AccountLibraryPreferenceKeys.BattleNetSession]
        : provider == "Xbox" ? [AccountLibraryReconnectKey(provider), Services.Storefronts.AccountLibraryPreferenceKeys.XboxSession, "achievement.profile.Xbox"]
        : provider == "Itch" ? [AccountLibraryReconnectKey(provider), Services.Storefronts.AccountLibraryPreferenceKeys.ItchSession]
        : provider is "EA" or "Rockstar" ? [AccountLibraryReconnectKey(provider)]
        : [$"achievement.profile.{provider}"];

    public async Task<IReadOnlyDictionary<string, Services.Storefronts.ProviderCopyCounts>> GetProviderCopyHealthCountsAsync(CancellationToken ct = default)
    {
        var counts = new Dictionary<string, Services.Storefronts.ProviderCopyCounts>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH PresentOwnership AS (
                SELECT DISTINCT GameCopyId
                FROM GameCopyOwnership
                WHERE IsPresent = 1
            )
            SELECT c.Store,
                   SUM(CASE WHEN c.IsRetired = 0 AND c.InstallState = 'Installed' THEN 1 ELSE 0 END) AS InstalledCount,
                   SUM(CASE WHEN c.IsRetired = 0 AND (
                       c.EvidenceKind IN ('OwnedInAccount', 'SubscriptionCatalog', 'AccountHistoryOnly')
                       OR po.GameCopyId IS NOT NULL
                   ) THEN 1 ELSE 0 END) AS AccountCount,
                   SUM(CASE WHEN c.IsRetired = 1 THEN 1 ELSE 0 END) AS RetiredCount
            FROM GameCopies c
            LEFT JOIN PresentOwnership po ON po.GameCopyId = c.Id
            GROUP BY c.Store;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            counts[reader.GetString(0)] = new Services.Storefronts.ProviderCopyCounts(
                InstalledCount: reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                AccountLibraryCount: reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                RetiredCount: reader.IsDBNull(3) ? 0 : reader.GetInt32(3));
        }
        return counts;
    }

    public async Task<IReadOnlyDictionary<string, Services.Storefronts.ProviderSyncAttemptInfo>> GetLatestProviderSyncAttemptsAsync(CancellationToken ct = default)
    {
        var attempts = new Dictionary<string, Services.Storefronts.ProviderSyncAttemptInfo>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Provider, StartedAtUtc, State, ErrorCategory
            FROM SyncRunHistory
            ORDER BY StartedAtUtc DESC;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var provider = reader.GetString(0);
            if (attempts.ContainsKey(provider)) continue;
            DateTimeOffset? started = DateTimeOffset.TryParse(
                reader.GetString(1),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var parsed)
                ? parsed
                : null;
            attempts[provider] = new Services.Storefronts.ProviderSyncAttemptInfo(
                started,
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3));
        }
        return attempts;
    }

    public async Task<(string AccountId, string Name)?> GetStorefrontAccountAsync(string provider, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ExternalAccountId,DisplayName FROM ProviderAccounts WHERE Provider=$provider AND IsActive=1 LIMIT 1;";
        command.Parameters.AddWithValue("$provider", provider);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    public async Task DisconnectGogAccountAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ProviderAccounts SET IsActive=0 WHERE Provider='GOG'; DELETE FROM Preferences WHERE Key='gog.libraryAuth.needsReconnect';";
        await command.ExecuteNonQueryAsync(ct);
    }

    public static string AccountLibraryReconnectKey(string provider) => $"{provider.ToLowerInvariant()}.libraryAuth.needsReconnect";

    /// <summary>Stops using the account of a connected library (EA, Ubisoft, Battle.net, Rockstar, Xbox, itch.io). Its games stay in the library.</summary>
    public async Task DisconnectAccountLibraryAsync(string provider, CancellationToken ct = default)
    {
        if (provider is not ("EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch")) throw new ArgumentException("Proveedor no compatible.", nameof(provider));
        var extraSessionKey = provider switch
        {
            "Ubisoft" => Services.Storefronts.AccountLibraryPreferenceKeys.UbisoftSession,
            "BattleNet" => Services.Storefronts.AccountLibraryPreferenceKeys.BattleNetSession,
            "Xbox" => Services.Storefronts.AccountLibraryPreferenceKeys.XboxSession,
            "Itch" => Services.Storefronts.AccountLibraryPreferenceKeys.ItchSession,
            _ => null
        };
        await using var connection = extraSessionKey is null ? await OpenAsync(ct) : await OpenCredentialsAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = extraSessionKey is null
            ? "UPDATE ProviderAccounts SET IsActive=0 WHERE Provider=$provider; DELETE FROM Preferences WHERE Key=$key;"
            : $"UPDATE ProviderAccounts SET IsActive=0 WHERE Provider=$provider; DELETE FROM Preferences WHERE Key=$key; DELETE FROM {PreferenceTable(extraSessionKey)} WHERE Key=$sessionKey;";
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$key", AccountLibraryReconnectKey(provider));
        if (extraSessionKey is not null) command.Parameters.AddWithValue("$sessionKey", extraSessionKey);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DisconnectAmazonAccountAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenCredentialsAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var command = EpicCommand(connection, transaction,
            $"UPDATE ProviderAccounts SET IsActive=0 WHERE Provider='Amazon'; DELETE FROM {CredentialSchema}.DownloadEngineProfiles WHERE Engine='Nile';");
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
}

public sealed class StorefrontConnectionSnapshot(string provider)
{
    internal string Provider { get; } = provider;
    internal List<long> ActiveAccounts { get; } = [];
    internal List<(long Id, byte[] Value, string Date)> Sessions { get; } = [];
    internal Dictionary<string, string?> Preferences { get; } = [];
}
