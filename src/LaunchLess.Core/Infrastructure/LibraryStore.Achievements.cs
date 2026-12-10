using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private async Task<IReadOnlyList<AchievementRecentUnlock>> GetRecentAchievementUnlocksAsync(SqliteConnection connection, CancellationToken ct, bool scoped = false)
    {
        var scopeFilter = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId)" : "";
        var retroScopeFilter = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=COALESCE(binding.GameId,boundCopy.GameId))" : "";
        await using var command = AchievementCommand(connection, null, $"""
            WITH CombinedUnlocks AS (
                SELECT game.Id AS GameId, game.Title AS GameTitle, definition.UnlockedName AS AchievementName,
                       catalog.Provider AS Provider, MAX(state.UnlockedAtUtc) AS UnlockedAtUtc,
                       definition.UnlockedIconUrl AS IconUrl, definition.RarityPercent AS RarityPercent
                FROM AchievementPlayerStates state
                JOIN AchievementDefinitions definition ON definition.Id=state.DefinitionId AND definition.IsActive=1
                JOIN AchievementCatalogs catalog ON catalog.Id=definition.CatalogId
                JOIN ProviderAccounts account ON account.Id=state.ProviderAccountId
                JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id AND sync.Mode='Default' AND sync.ProgressReadState='Current'
                JOIN AchievementCatalogCopies link ON link.CatalogId=catalog.Id
                JOIN GameCopies copy ON copy.Id=link.GameCopyId
                JOIN Games game ON game.Id=copy.GameId
                WHERE state.State='Unlocked' AND state.UnlockedAtUtc IS NOT NULL
                  AND state.Mode='Default'
                  {scopeFilter}
                  AND account.ExternalAccountId=COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                    (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
                GROUP BY account.Id,catalog.Id,definition.Id,game.Id
                UNION ALL
                SELECT game.Id AS GameId, game.Title AS GameTitle, definition.UnlockedName AS AchievementName,
                       catalog.Provider AS Provider, MAX(state.UnlockedAtUtc) AS UnlockedAtUtc,
                       definition.UnlockedIconUrl AS IconUrl, definition.RarityPercent AS RarityPercent
                FROM AchievementPlayerStates state
                JOIN AchievementDefinitions definition ON definition.Id=state.DefinitionId AND definition.IsActive=1
                JOIN AchievementCatalogs catalog ON catalog.Id=definition.CatalogId AND catalog.Provider='RetroAchievements'
                JOIN AchievementCatalogTitles catalogTitle ON catalogTitle.CatalogId=catalog.Id
                JOIN AchievementTitleBindings binding ON binding.TitleId=catalogTitle.TitleId
                LEFT JOIN GameCopies boundCopy ON boundCopy.Id=binding.GameCopyId
                JOIN Games game ON game.Id=COALESCE(binding.GameId,boundCopy.GameId)
                JOIN ProviderAccounts account ON account.Id=state.ProviderAccountId
                JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id
                     AND sync.Mode=state.Mode AND sync.ProgressReadState='Current'
                WHERE state.State='Unlocked' AND state.UnlockedAtUtc IS NOT NULL
                  AND state.Mode=COALESCE((SELECT Value FROM Preferences WHERE Key='achievements.retroachievements.mode'),'Softcore')
                  {retroScopeFilter}
                  AND account.ExternalAccountId=COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                    (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
                GROUP BY account.Id,catalog.Id,definition.Id,game.Id
            )
            SELECT GameId, GameTitle, AchievementName, Provider, UnlockedAtUtc, IconUrl, RarityPercent
            FROM CombinedUnlocks
            ORDER BY UnlockedAtUtc DESC LIMIT 6;
            """);
        var result = new List<AchievementRecentUnlock>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var date = ParseDate(reader.IsDBNull(4) ? null : reader.GetString(4));
            if (date is not null)
                result.Add(new(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    date.Value,
                    reader.GetInt64(0),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetDouble(6)));
        }
        return result;
    }

    private static async Task<int> GetAchievementHundredPercentGamesAsync(SqliteConnection connection, CancellationToken ct, bool scoped = false)
    {
        var scopeFilter = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId)" : "";
        var retroScopeFilter = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=COALESCE(binding.GameId,boundCopy.GameId))" : "";
        await using var command = AchievementCommand(connection, null, $"""
            WITH CompletedGames(GameId) AS (
                SELECT copy.GameId
                FROM GameCopies copy
                JOIN AchievementCatalogCopies link ON link.GameCopyId=copy.Id
                JOIN AchievementCatalogs catalog ON catalog.Id=link.CatalogId
                JOIN ProviderAccounts account ON account.Provider=catalog.Provider
                JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id AND sync.Mode='Default' AND sync.ProgressReadState='Current'
                WHERE account.ExternalAccountId=COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                    (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
                  {scopeFilter}
                  AND (SELECT COUNT(*) FROM AchievementDefinitions definition WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1)>0
                  AND (SELECT COUNT(*) FROM AchievementDefinitions definition WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1)=
                      (SELECT COUNT(*) FROM AchievementDefinitions definition
                       JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id AND state.ProviderAccountId=account.Id AND state.Mode='Default' AND state.State='Unlocked'
                       WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1)
                UNION
                SELECT COALESCE(binding.GameId,boundCopy.GameId)
                FROM AchievementCatalogTitles catalogTitle
                JOIN AchievementCatalogs catalog ON catalog.Id=catalogTitle.CatalogId AND catalog.Provider='RetroAchievements'
                JOIN AchievementTitles title ON title.Id=catalogTitle.TitleId
                JOIN AchievementTitleBindings binding ON binding.TitleId=title.Id
                LEFT JOIN GameCopies boundCopy ON boundCopy.Id=binding.GameCopyId
                JOIN ProviderAccounts account ON account.Provider=catalog.Provider
                WHERE catalogTitle.SetRole='Main' AND catalogTitle.IsOfficial=1 AND catalogTitle.EligibleForCompletion=1
                  AND COALESCE(binding.GameId,boundCopy.GameId) IS NOT NULL
                  {retroScopeFilter}
                  AND account.ExternalAccountId=COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                    (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
                  AND EXISTS(
                    SELECT 1 FROM AchievementSyncStates modeSync
                    WHERE modeSync.ProviderAccountId=account.Id AND modeSync.CatalogId=catalog.Id
                      AND modeSync.Mode IN ('Softcore','Hardcore') AND modeSync.ProgressReadState='Current'
                      AND (SELECT COUNT(*) FROM AchievementDefinitions definition WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1)>0
                      AND (SELECT COUNT(*) FROM AchievementDefinitions definition WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1)=
                          (SELECT COUNT(*) FROM AchievementDefinitions definition
                           JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id AND state.ProviderAccountId=account.Id
                                AND state.Mode=modeSync.Mode AND state.State='Unlocked'
                           WHERE definition.CatalogId=catalog.Id AND definition.IsActive=1))
            )
            SELECT COUNT(DISTINCT GameId) FROM CompletedGames;
            """);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<int> GetEpicAchievementXpAsync(SqliteConnection connection, CancellationToken ct, bool scoped = false)
    {
        var scopeFilter = scoped ? "AND EXISTS(SELECT 1 FROM AchievementCatalogCopies link JOIN GameCopies copy ON copy.Id=link.GameCopyId JOIN ProfileScope scope ON scope.Id=copy.GameId WHERE link.CatalogId=catalog.Id)" : "";
        await using var command = AchievementCommand(connection, null, $"""
            SELECT COALESCE(SUM(COALESCE(definition.ExperiencePoints,0)),0)
            FROM AchievementPlayerStates state
            JOIN AchievementDefinitions definition ON definition.Id=state.DefinitionId AND definition.IsActive=1
            JOIN AchievementCatalogs catalog ON catalog.Id=definition.CatalogId AND catalog.Provider='Epic'
            JOIN ProviderAccounts account ON account.Id=state.ProviderAccountId
            JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id AND sync.Mode='Default' AND sync.ProgressReadState='Current'
            WHERE state.State='Unlocked' AND state.Mode='Default' AND account.ExternalAccountId=COALESCE(
                (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
              {scopeFilter};
            """);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<int> GetAchievementSyncPendingAsync(SqliteConnection connection, CancellationToken ct, bool scoped = false)
    {
        var scopeFilter = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId)" : "";
        await using var command = AchievementCommand(connection, null, $"""
            SELECT COUNT(DISTINCT copy.Id)
            FROM GameCopies copy
            JOIN ProviderAccounts account ON account.Provider=copy.Store
            LEFT JOIN AchievementCatalogs catalog ON catalog.Provider=copy.Store AND catalog.ScopeId=COALESCE(NULLIF(copy.ProviderNamespace,''),copy.ExternalId)
            LEFT JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id AND sync.Mode='Default'
            WHERE catalog.Id IS NOT NULL
              {scopeFilter}
              AND account.ExternalAccountId=COALESCE(
                (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
              AND (sync.ProviderAccountId IS NULL OR sync.ProgressReadState NOT IN ('Current','Unsupported','NotExposed'));
            """);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public async Task EnsureAchievementAccountAsync(AchievementAccount account, CancellationToken ct = default)
    {
        ValidateAccount(account);
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await UpsertAccountAsync(connection, transaction, account, ct);
        await using (var preference = AchievementCommand(connection, transaction, """
            INSERT INTO Preferences(Key,Value) VALUES($key,$value)
            ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;
            """, ("$key", $"achievement.profile.{account.Provider}"), ("$value", account.ExternalAccountId)))
            await preference.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task DisconnectAchievementProviderAsync(string provider, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(provider)) return;
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null,
            "UPDATE ProviderAccounts SET IsActive=0,ConnectionRevision=ConnectionRevision+1 WHERE Provider=$provider AND IsActive=1;", ("$provider", provider));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<GameCopy>> GetAchievementSyncCandidatesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            SELECT c.Id,c.GameId,c.Store,c.ExternalId,c.ProviderNamespace,c.LastPlayedAtUtc,c.LastSyncedAtUtc,g.AddedAtUtc,c.LaunchTarget,c.CatalogItemId FROM GameCopies c JOIN Games g ON g.Id=c.GameId
            WHERE EXISTS(SELECT 1 FROM ProviderAccounts a WHERE a.Provider=c.Store AND a.IsActive=1)
              AND c.IsRetired=0
              AND (NOT EXISTS(SELECT 1 FROM GameCopyOwnership o WHERE o.GameCopyId=c.Id)
                   OR EXISTS(SELECT 1 FROM GameCopyOwnership o JOIN ProviderAccounts a ON a.Id=o.AccountId
                             WHERE o.GameCopyId=c.Id AND a.IsActive=1 AND o.IsPresent=1))
            ORDER BY c.Store,c.Id;
            """);
        var result = new List<GameCopy>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new GameCopy(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(8) ? "" : reader.GetString(8), "", "", 0,
                reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                ProviderNamespace: reader.IsDBNull(4) ? null : reader.GetString(4),
                CatalogItemId: reader.IsDBNull(9) ? null : reader.GetString(9),
                LastSyncedAtUtc: reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                GameAddedAtUtc: DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return result;
    }

    public async Task<bool> IsAchievementProgressFreshAsync(GameCopy copy, TimeSpan maxAge, CancellationToken ct = default)
    {
        var scope = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(scope)) return false;
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            SELECT EXISTS(
                SELECT 1 FROM AchievementCatalogCopies link
                JOIN AchievementCatalogs catalog ON catalog.Id=link.CatalogId AND catalog.Provider=$provider AND catalog.ScopeId=$scope
                JOIN AchievementSyncStates sync ON sync.CatalogId=catalog.Id AND sync.Mode='Default'
                JOIN ProviderAccounts account ON account.Id=sync.ProviderAccountId AND account.Provider=$provider
                WHERE link.GameCopyId=$copy AND catalog.Locale=$locale
                  AND sync.ProgressReadState IN ('Current','Unsupported','NotExposed')
                  AND COALESCE(sync.LastProgressSuccessUtc,sync.LastCatalogSuccessUtc)>=$cutoff
                  AND account.ExternalAccountId=COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                    (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1)));
            """, ("$locale", Services.LocalizationService.CurrentCode), ("$provider", copy.Store), ("$scope", scope), ("$copy", copy.Id),
            ("$cutoff", DateTimeOffset.UtcNow.Subtract(maxAge).ToString("O", CultureInfo.InvariantCulture)));
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    public async Task RecordAchievementSyncFailureAsync(GameCopy copy, string category, CancellationToken ct = default)
    {
        var scope = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(copy.Store) || string.IsNullOrWhiteSpace(scope)) return;
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var account = AchievementCommand(connection, transaction, """
            SELECT a.Id FROM ProviderAccounts a LEFT JOIN Preferences p ON p.Key=$key
            WHERE a.Provider=$provider AND a.ExternalAccountId=COALESCE(p.Value,
                (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=a.Provider AND active.IsActive=1 LIMIT 1))
            LIMIT 1;
            """, ("$key", $"achievement.profile.{copy.Store}"), ("$provider", copy.Store));
        var accountIdValue = await account.ExecuteScalarAsync(ct);
        if (accountIdValue is null or DBNull) { await transaction.CommitAsync(ct); return; }
        var accountId = Convert.ToInt64(accountIdValue, CultureInfo.InvariantCulture);
        await using (var catalog = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementCatalogs(Provider,ScopeId,Locale,CatalogState)
            VALUES($provider,$scope,'','NeverSynced') ON CONFLICT(Provider,ScopeId) DO NOTHING;
            """, ("$provider", copy.Store), ("$scope", scope)))
            await catalog.ExecuteNonQueryAsync(ct);
        await using var catalogIdQuery = AchievementCommand(connection, transaction,
            "SELECT Id FROM AchievementCatalogs WHERE Provider=$provider AND ScopeId=$scope;", ("$provider", copy.Store), ("$scope", scope));
        var catalogId = Convert.ToInt64(await catalogIdQuery.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using (var link = AchievementCommand(connection, transaction,
            "INSERT OR IGNORE INTO AchievementCatalogCopies(GameCopyId,CatalogId) VALUES($copy,$catalog);", ("$copy", copy.Id), ("$catalog", catalogId)))
            await link.ExecuteNonQueryAsync(ct);
        await using (var sync = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,Mode,LastAttemptUtc,LastErrorCategory)
            VALUES($account,$catalog,'Default',$attempt,$error)
            ON CONFLICT(ProviderAccountId,CatalogId,Mode) DO UPDATE SET LastAttemptUtc=excluded.LastAttemptUtc,LastErrorCategory=excluded.LastErrorCategory;
            """, ("$account", accountId), ("$catalog", catalogId), ("$attempt", UtcNow()), ("$error", category)))
            await sync.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<string?> BeginAchievementSyncRunAsync(string provider, IEnumerable<GameCopy> copies, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(provider)) return null;
        var scopes = copies.Where(copy => copy.Store == provider)
            .Select(copy => (Copy: copy, Scope: copy.ProviderNamespace ?? copy.ExternalId))
            .Where(item => !string.IsNullOrWhiteSpace(item.Scope))
            .GroupBy(item => item.Scope, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        if (scopes.Length == 0) return null;
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var account = AchievementCommand(connection, transaction, """
            SELECT a.Id FROM ProviderAccounts a LEFT JOIN Preferences p ON p.Key=$key
            WHERE a.Provider=$provider AND a.ExternalAccountId=COALESCE(p.Value,
                (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=a.Provider AND active.IsActive=1 LIMIT 1))
            LIMIT 1;
            """, ("$key", $"achievement.profile.{provider}"), ("$provider", provider));
        var accountValue = await account.ExecuteScalarAsync(ct);
        if (accountValue is null or DBNull) { await transaction.CommitAsync(ct); return null; }
        var accountId = Convert.ToInt64(accountValue, CultureInfo.InvariantCulture);
        var runId = Guid.NewGuid().ToString("N");
        await using (var run = AchievementCommand(connection, transaction,
            "INSERT INTO AchievementSyncRuns(Id,ProviderAccountId,StartedAtUtc,Status) VALUES($id,$account,$started,'Running');",
            ("$id", runId), ("$account", accountId), ("$started", UtcNow())))
            await run.ExecuteNonQueryAsync(ct);
        foreach (var item in scopes)
        {
            await using (var catalog = AchievementCommand(connection, transaction, """
                INSERT INTO AchievementCatalogs(Provider,ScopeId,Locale,CatalogState) VALUES($provider,$scope,'','NeverSynced')
                ON CONFLICT(Provider,ScopeId) DO NOTHING;
                """, ("$provider", provider), ("$scope", item.Scope)))
                await catalog.ExecuteNonQueryAsync(ct);
            await using var catalogQuery = AchievementCommand(connection, transaction,
                "SELECT Id FROM AchievementCatalogs WHERE Provider=$provider AND ScopeId=$scope;", ("$provider", provider), ("$scope", item.Scope));
            var catalogId = Convert.ToInt64(await catalogQuery.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            await using (var link = AchievementCommand(connection, transaction,
                "INSERT OR IGNORE INTO AchievementCatalogCopies(GameCopyId,CatalogId) VALUES($copy,$catalog);", ("$copy", item.Copy.Id), ("$catalog", catalogId)))
                await link.ExecuteNonQueryAsync(ct);
            await using (var entry = AchievementCommand(connection, transaction,
                "INSERT OR IGNORE INTO AchievementSyncRunItems(RunId,CatalogId,Status) VALUES($run,$catalog,'Pending');",
                ("$run", runId), ("$catalog", catalogId)))
                await entry.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return runId;
    }

    public async Task RecordAchievementSyncRunItemAsync(string runId, GameCopy copy, string status, string? errorCategory = null, CancellationToken ct = default)
    {
        var scope = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(scope)) return;
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            UPDATE AchievementSyncRunItems SET Status=$status,ErrorCategory=$error
            WHERE RunId=$run AND CatalogId=(SELECT Id FROM AchievementCatalogs WHERE Provider=$provider AND ScopeId=$scope);
            """, ("$status", status), ("$error", errorCategory), ("$run", runId), ("$provider", copy.Store), ("$scope", scope));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task FinishAchievementSyncRunAsync(string runId, string status, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            UPDATE AchievementSyncRuns SET EndedAtUtc=$ended,Status=$status,
                CompletedCount=(SELECT COUNT(*) FROM AchievementSyncRunItems WHERE RunId=$run AND Status IN ('Current','Cached','Unsupported','NotExposed')),
                FailedCount=(SELECT COUNT(*) FROM AchievementSyncRunItems WHERE RunId=$run AND Status IN ('Failed','Partial')),
                UnsupportedCount=(SELECT COUNT(*) FROM AchievementSyncRunItems WHERE RunId=$run AND Status='Unsupported')
            WHERE Id=$run AND Status='Running';
            """, ("$ended", UtcNow()), ("$status", status), ("$run", runId));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<AchievementSyncSummary> SaveAchievementSnapshotAsync(AchievementSyncSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var catalog = snapshot.Catalog;
        var progress = snapshot.Progress;
        if (catalog.Provider != progress.Provider || catalog.ScopeId != progress.ScopeId || progress.Account.Provider != progress.Provider)
            throw new InvalidOperationException("La respuesta de logros mezcla proveedores o productos distintos.");
        ValidateAccount(progress.Account);
        if (catalog.Definitions.Any(x => string.IsNullOrWhiteSpace(x.ExternalId))
            || catalog.Definitions.Select(x => (x.SetId ?? "") + "\0" + x.ExternalId).Distinct(StringComparer.Ordinal).Count() != catalog.Definitions.Count)
            throw new InvalidOperationException("La respuesta contiene identificadores de logro vacíos o repetidos.");
        if (!AchievementMode.IsValid(progress.Mode))
            throw new InvalidOperationException("La modalidad de progreso no es válida.");
        if (progress.States.Select(x => ((x.SetId ?? ""), x.ExternalId)).Distinct().Count() != progress.States.Count)
            throw new InvalidOperationException("La respuesta contiene progreso repetido para un mismo logro.");
        if (progress.States.Any(x => x.State is not (AchievementState.Unknown or AchievementState.Locked or AchievementState.Unlocked)))
            throw new InvalidOperationException("La respuesta contiene un estado de logro desconocido.");
        if (snapshot.Target is { } target && (target.Provider != catalog.Provider || target.ScopeId != catalog.ScopeId
            || string.IsNullOrWhiteSpace(target.ExternalTitleId) || target.GameId is <= 0 || target.GameCopyId is <= 0))
            throw new InvalidOperationException("La respuesta contiene una identidad de título o asociación inválida.");

        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        long accountId;
        long connectionRevision;
        await using (var selected = AchievementCommand(connection, transaction, """
            SELECT a.Id,a.ConnectionRevision,a.IsActive,
                (SELECT Value FROM Preferences WHERE Key=$key)
            FROM ProviderAccounts a WHERE a.Provider=$provider AND a.ExternalAccountId=$external;
            """, ("$key", $"achievement.profile.{progress.Provider}"), ("$provider", progress.Provider), ("$external", progress.Account.ExternalAccountId)))
        await using (var reader = await selected.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("Valida y activa la identidad del proveedor antes de guardar logros.");
            accountId = reader.GetInt64(0);
            connectionRevision = reader.GetInt64(1);
            var selectedAccount = reader.IsDBNull(3) ? null : reader.GetString(3);
            if (reader.GetInt64(2) != 1 || (!string.IsNullOrWhiteSpace(selectedAccount) && selectedAccount != progress.Account.ExternalAccountId))
                throw new InvalidOperationException("La identidad activa del proveedor cambió durante la sincronización. No se guardaron esos datos.");
        }
        if (snapshot.ExpectedConnectionRevision > 0 && snapshot.ExpectedConnectionRevision != connectionRevision)
            throw new InvalidOperationException("La conexión cambió durante la sincronización. No se guardaron esos datos.");

        await using (var upsertCatalog = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementCatalogs(Provider,ScopeId,Locale,CatalogState,CatalogObservedAtUtc,UniqueDefinitionCount)
            VALUES($provider,$scope,$locale,$state,$observed,$count)
            ON CONFLICT(Provider,ScopeId) DO UPDATE SET
                Locale=CASE WHEN $complete=1 THEN excluded.Locale ELSE AchievementCatalogs.Locale END,
                CatalogState=excluded.CatalogState,
                CatalogObservedAtUtc=CASE WHEN $complete=1 THEN excluded.CatalogObservedAtUtc ELSE AchievementCatalogs.CatalogObservedAtUtc END,
                UniqueDefinitionCount=CASE WHEN $complete=1 THEN excluded.UniqueDefinitionCount ELSE AchievementCatalogs.UniqueDefinitionCount END;
            """, ("$provider", catalog.Provider), ("$scope", catalog.ScopeId), ("$locale", catalog.Locale),
            ("$state", catalog.IsComplete ? catalog.Status : "Partial"), ("$observed", catalog.ObservedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            ("$count", catalog.Definitions.Count), ("$complete", catalog.IsComplete ? 1 : 0)))
            await upsertCatalog.ExecuteNonQueryAsync(ct);

        long catalogId;
        await using (var findCatalog = AchievementCommand(connection, transaction,
            "SELECT Id FROM AchievementCatalogs WHERE Provider=$provider AND ScopeId=$scope;", ("$provider", catalog.Provider), ("$scope", catalog.ScopeId)))
            catalogId = Convert.ToInt64(await findCatalog.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        long? titleId = null;
        if (snapshot.Target is { } achievementTarget)
        {
            var observedAt = catalog.ObservedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            await using (var upsertTitle = AchievementCommand(connection, transaction, """
                INSERT INTO AchievementTitles(Provider,ExternalTitleId,PlatformVariant,Title,SourceKind,FirstObservedAtUtc,LastObservedAtUtc)
                VALUES($provider,$external,$platform,$title,$source,$observed,$observed)
                ON CONFLICT(Provider,ExternalTitleId,PlatformVariant) DO UPDATE SET
                    Title=CASE WHEN excluded.Title='' THEN AchievementTitles.Title ELSE excluded.Title END,
                    LastObservedAtUtc=excluded.LastObservedAtUtc,
                    SourceKind=CASE WHEN excluded.SourceKind='' THEN AchievementTitles.SourceKind ELSE excluded.SourceKind END;
                """, ("$provider", achievementTarget.Provider), ("$external", achievementTarget.ExternalTitleId),
                ("$platform", achievementTarget.PlatformVariant), ("$title", achievementTarget.Title ?? ""),
                ("$source", achievementTarget.SourceKind), ("$observed", observedAt)))
                await upsertTitle.ExecuteNonQueryAsync(ct);
            await using (var findTitle = AchievementCommand(connection, transaction, """
                SELECT Id,AssociationRevision FROM AchievementTitles
                WHERE Provider=$provider AND ExternalTitleId=$external AND PlatformVariant=$platform;
                """, ("$provider", achievementTarget.Provider), ("$external", achievementTarget.ExternalTitleId),
                ("$platform", achievementTarget.PlatformVariant)))
            await using (var reader = await findTitle.ExecuteReaderAsync(ct))
            {
                await reader.ReadAsync(ct);
                titleId = reader.GetInt64(0);
                if (achievementTarget.AssociationRevision > 0 && achievementTarget.AssociationRevision != reader.GetInt64(1))
                    throw new InvalidOperationException("La asociación del título cambió durante la sincronización. No se guardaron esos datos.");
            }
            await using (var linkTitle = AchievementCommand(connection, transaction, """
                INSERT INTO AchievementCatalogTitles(CatalogId,TitleId,SetRole,IsOfficial,EligibleForCompletion)
                VALUES($catalog,$title,$role,$official,$eligible)
                ON CONFLICT(CatalogId,TitleId) DO UPDATE SET SetRole=excluded.SetRole,
                    IsOfficial=excluded.IsOfficial,EligibleForCompletion=excluded.EligibleForCompletion;
                INSERT INTO AchievementAccountTitles(ProviderAccountId,TitleId,FirstSeenAtUtc,LastObservedAtUtc)
                VALUES($account,$title,$observed,$observed)
                ON CONFLICT(ProviderAccountId,TitleId) DO UPDATE SET LastObservedAtUtc=excluded.LastObservedAtUtc;
                """, ("$catalog", catalogId), ("$title", titleId.Value), ("$role", catalog.SetRole),
                ("$official", catalog.IsOfficialSet ? 1 : 0), ("$eligible", catalog.EligibleForCompletion ? 1 : 0),
                ("$account", accountId), ("$observed", observedAt)))
                await linkTitle.ExecuteNonQueryAsync(ct);
            if (achievementTarget.GameId is not null || achievementTarget.GameCopyId is not null)
            {
                var matchSource = achievementTarget.GameCopyId is not null ? "UserConfirmedCopy" : "UserConfirmedGame";
                await using var binding = AchievementCommand(connection, transaction, """
                    INSERT INTO AchievementTitleBindings(TitleId,GameId,GameCopyId,MatchSource,MatchConfidence,AssociationRevision,UpdatedAtUtc)
                    VALUES($title,$game,$copy,$source,'Confirmed',MAX(1,$revision),$updated)
                    ON CONFLICT(TitleId) DO UPDATE SET GameId=excluded.GameId,GameCopyId=excluded.GameCopyId,
                        MatchSource=excluded.MatchSource,MatchConfidence='Confirmed',AssociationRevision=excluded.AssociationRevision,UpdatedAtUtc=excluded.UpdatedAtUtc;
                    """, ("$title", titleId.Value), ("$game", achievementTarget.GameId), ("$copy", achievementTarget.GameCopyId),
                    ("$source", matchSource), ("$revision", achievementTarget.AssociationRevision), ("$updated", observedAt));
                await binding.ExecuteNonQueryAsync(ct);
                if (achievementTarget.GameCopyId is not null)
                {
                    await using var copyLink = AchievementCommand(connection, transaction,
                        "INSERT OR IGNORE INTO AchievementCatalogCopies(GameCopyId,CatalogId) VALUES($copy,$catalog);",
                        ("$copy", achievementTarget.GameCopyId), ("$catalog", catalogId));
                    await copyLink.ExecuteNonQueryAsync(ct);
                }
            }
        }

        if (snapshot.Target is null)
        {
            await using (var link = AchievementCommand(connection, transaction, """
                INSERT OR IGNORE INTO AchievementCatalogCopies(GameCopyId,CatalogId)
                SELECT Id,$catalog FROM GameCopies
                WHERE Store=$provider AND (ExternalId=$scope OR ProviderNamespace=$scope);
                """, ("$catalog", catalogId), ("$provider", catalog.Provider), ("$scope", catalog.ScopeId)))
                await link.ExecuteNonQueryAsync(ct);
            await using var hasCopy = AchievementCommand(connection, transaction,
                "SELECT EXISTS(SELECT 1 FROM AchievementCatalogCopies WHERE CatalogId=$catalog);", ("$catalog", catalogId));
            if (Convert.ToInt64(await hasCopy.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
                throw new InvalidOperationException("El producto de logros no coincide con una copia de la biblioteca. No se guardaron los datos.");
        }

        if (catalog.IsComplete)
        {
            await using (var deactivate = AchievementCommand(connection, transaction,
                "UPDATE AchievementDefinitions SET IsActive=0 WHERE CatalogId=$catalog;", ("$catalog", catalogId)))
                await deactivate.ExecuteNonQueryAsync(ct);
        }
        foreach (var definition in catalog.Definitions)
        {
            await using var saveDefinition = AchievementCommand(connection, transaction, """
                INSERT INTO AchievementDefinitions(CatalogId,ExternalId,SetId,LockedName,UnlockedName,LockedDescription,UnlockedDescription,
                    LockedIconUrl,UnlockedIconUrl,IsSecret,IsBase,ExperiencePoints,Tier,RarityPercent,ScoreValue,ScoreUnit,IsActive)
                VALUES($catalog,$external,$set,$locked,$unlocked,$lockedDescription,$unlockedDescription,$lockedIcon,$unlockedIcon,
                    $secret,$base,$xp,$tier,$rarity,$scoreValue,$scoreUnit,1)
                ON CONFLICT(CatalogId,SetId,ExternalId) DO UPDATE SET LockedName=excluded.LockedName,UnlockedName=excluded.UnlockedName,
                    LockedDescription=excluded.LockedDescription,UnlockedDescription=excluded.UnlockedDescription,
                    LockedIconUrl=excluded.LockedIconUrl,UnlockedIconUrl=excluded.UnlockedIconUrl,IsSecret=excluded.IsSecret,
                    IsBase=excluded.IsBase,ExperiencePoints=excluded.ExperiencePoints,Tier=excluded.Tier,
                    RarityPercent=COALESCE(excluded.RarityPercent,AchievementDefinitions.RarityPercent),ScoreValue=excluded.ScoreValue,ScoreUnit=excluded.ScoreUnit,IsActive=1;
                """, ("$catalog", catalogId), ("$external", definition.ExternalId), ("$set", definition.SetId ?? ""),
                ("$locked", definition.LockedName), ("$unlocked", definition.UnlockedName),
                ("$lockedDescription", definition.LockedDescription), ("$unlockedDescription", definition.UnlockedDescription),
                ("$lockedIcon", definition.LockedIconUrl), ("$unlockedIcon", definition.UnlockedIconUrl),
                ("$secret", definition.IsSecret ? 1 : 0), ("$base", definition.IsBase ? 1 : 0),
                ("$xp", definition.ExperiencePoints), ("$tier", definition.Tier), ("$rarity", definition.RarityPercent),
                ("$scoreValue", definition.ScoreValue), ("$scoreUnit", definition.ScoreUnit));
            await saveDefinition.ExecuteNonQueryAsync(ct);
        }

        var knownDefinitions = new Dictionary<(string Set, string Id), long>();
        await using (var readDefinitions = AchievementCommand(connection, transaction,
            "SELECT Id,ExternalId,SetId FROM AchievementDefinitions WHERE CatalogId=$catalog AND IsActive=1;", ("$catalog", catalogId)))
        await using (var reader = await readDefinitions.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) knownDefinitions[(reader.GetString(2), reader.GetString(1))] = reader.GetInt64(0);

        var statesComplete = catalog.IsComplete && catalog.Status != "Unsupported" && progress.IsComplete && knownDefinitions.Count == catalog.Definitions.Count
            && progress.States.Count == catalog.Definitions.Count
            && catalog.Definitions.All(definition => progress.States.Any(state => state.ExternalId == definition.ExternalId && (state.SetId ?? "") == (definition.SetId ?? "")));
        if (catalog.IsComplete || catalog.Definitions.Count > 0)
        {
            foreach (var state in progress.States)
            {
                var key = (state.SetId ?? "", state.ExternalId);
                if (!knownDefinitions.TryGetValue(key, out var definitionId)) continue;
                await using var saveState = AchievementCommand(connection, transaction, """
                    INSERT INTO AchievementPlayerStates(ProviderAccountId,DefinitionId,Mode,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc)
                    VALUES($account,$definition,$mode,$state,$progress,$target,$unlocked,$observed)
                    ON CONFLICT(ProviderAccountId,DefinitionId,Mode) DO UPDATE SET State=excluded.State,Progress=excluded.Progress,
                        ProgressTarget=excluded.ProgressTarget,UnlockedAtUtc=excluded.UnlockedAtUtc,ObservedAtUtc=excluded.ObservedAtUtc;
                    """, ("$account", accountId), ("$definition", definitionId), ("$mode", progress.Mode), ("$state", state.State),
                    ("$progress", state.Progress), ("$target", state.ProgressTarget), ("$unlocked", Format(state.UnlockedAtUtc)),
                    ("$observed", progress.ObservedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
                await saveState.ExecuteNonQueryAsync(ct);
            }

            if (progress.AwardsComplete)
            {
                if (statesComplete)
                {
                    await using var clearAwards = AchievementCommand(connection, transaction,
                        "DELETE FROM AchievementPlayerAwards WHERE ProviderAccountId=$account AND CatalogId=$catalog;", ("$account", accountId), ("$catalog", catalogId));
                    await clearAwards.ExecuteNonQueryAsync(ct);
                }
                foreach (var award in progress.Awards)
                {
                    await using var saveAward = AchievementCommand(connection, transaction, """
                        INSERT INTO AchievementPlayerAwards(ProviderAccountId,CatalogId,SetId,AwardType,UnlockedAtUtc,ObservedAtUtc)
                        VALUES($account,$catalog,$set,$type,$unlocked,$observed)
                        ON CONFLICT(ProviderAccountId,CatalogId,SetId,AwardType) DO UPDATE SET
                            UnlockedAtUtc=excluded.UnlockedAtUtc,ObservedAtUtc=excluded.ObservedAtUtc;
                        """, ("$account", accountId), ("$catalog", catalogId), ("$set", award.SetId ?? ""),
                        ("$type", award.AwardType), ("$unlocked", Format(award.UnlockedAtUtc)),
                        ("$observed", progress.ObservedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
                    await saveAward.ExecuteNonQueryAsync(ct);
                }
            }
        }

        var catalogState = catalog.IsComplete ? catalog.Status : "Partial";
        var progressState = catalog.Status == "Unsupported" ? "Unsupported"
            : statesComplete ? progress.Status
            : progress.Status is "NotExposed" or "Private" or "PrivateOrUnavailable" or "AuthenticationRequired" ? progress.Status
            : "Partial";
        await using (var saveSync = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,Mode,CatalogReadState,ProgressReadState,LastCatalogSuccessUtc,
                LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory)
            VALUES($account,$catalog,$mode,$catalogState,$progressState,$catalogSuccess,$progressSuccess,$attempt,NULL)
            ON CONFLICT(ProviderAccountId,CatalogId,Mode) DO UPDATE SET
                CatalogReadState=excluded.CatalogReadState,
                ProgressReadState=excluded.ProgressReadState,
                LastCatalogSuccessUtc=COALESCE(excluded.LastCatalogSuccessUtc,AchievementSyncStates.LastCatalogSuccessUtc),
                LastProgressSuccessUtc=COALESCE(excluded.LastProgressSuccessUtc,AchievementSyncStates.LastProgressSuccessUtc),
                LastAttemptUtc=excluded.LastAttemptUtc,LastErrorCategory=NULL;
            """, ("$account", accountId), ("$catalog", catalogId), ("$mode", progress.Mode), ("$catalogState", catalogState),
            ("$progressState", progressState), ("$catalogSuccess", catalog.IsComplete ? UtcNow() : null),
            ("$progressSuccess", statesComplete ? UtcNow() : null), ("$attempt", UtcNow())))
            await saveSync.ExecuteNonQueryAsync(ct);
        if (statesComplete)
        {
            await using var accountSynced = AchievementCommand(connection, transaction,
                "UPDATE ProviderAccounts SET LastSuccessfulSyncUtc=$now WHERE Id=$account;", ("$now", UtcNow()), ("$account", accountId));
            await accountSynced.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        var unlocked = statesComplete ? progress.States.Count(x => x.State == AchievementState.Unlocked) : 0;
        return new(catalog.Definitions.Count, unlocked, statesComplete && progress.AwardsComplete ? progress.Awards.Count : 0,
            catalog.IsComplete, statesComplete, statesComplete ? "Current" : progressState);
    }

    // Catalog cards need counts only: do not materialize every achievement in the library.
    public async Task<Dictionary<long, (int Unlocked, int Total, double Percent)>> GetAchievementCardSummariesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            WITH Providers(Provider) AS (SELECT Store FROM GameCopies UNION SELECT Provider FROM ProviderAccounts),
            Accounts AS MATERIALIZED (
                SELECT provider.Provider,(
                    SELECT a.Id FROM ProviderAccounts a
                    LEFT JOIN Preferences p ON p.Key='achievement.profile.' || provider.Provider
                    WHERE a.Provider=provider.Provider
                    ORDER BY CASE WHEN a.ExternalAccountId=p.Value THEN 0 WHEN a.IsActive=1 THEN 1 ELSE 2 END,a.Id DESC LIMIT 1
                ) AS AccountId FROM Providers provider
            )
            SELECT copy.Id,COUNT(d.Id),
                   COALESCE(SUM(s.State='Unlocked'),0),
                   COALESCE(SUM(CASE WHEN s.State IS NULL OR s.State='Unknown' THEN 1 ELSE 0 END),0),
                   catalog.CatalogState,sync.ProgressReadState
            FROM GameCopies copy
            JOIN Accounts account ON account.Provider=copy.Store
            LEFT JOIN AchievementCatalogs catalog ON catalog.Id=(
                SELECT c.Id FROM AchievementCatalogCopies link
                JOIN AchievementCatalogs c ON c.Id=link.CatalogId
                WHERE link.GameCopyId=copy.Id AND c.Provider=copy.Store
                ORDER BY c.CatalogObservedAtUtc DESC LIMIT 1
            )
            LEFT JOIN AchievementDefinitions d ON d.CatalogId=catalog.Id AND d.IsActive=1
            LEFT JOIN AchievementPlayerStates s ON s.DefinitionId=d.Id AND s.ProviderAccountId=account.AccountId AND s.Mode='Default'
            LEFT JOIN AchievementSyncStates sync ON sync.CatalogId=catalog.Id AND sync.ProviderAccountId=account.AccountId AND sync.Mode='Default'
            GROUP BY copy.Id;
            """);
        var result = new Dictionary<long, (int Unlocked, int Total, double Percent)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var total = reader.GetInt32(1);
            var unlocked = reader.GetInt32(2);
            var complete = total > 0 && reader.GetInt32(3) == 0
                && !reader.IsDBNull(4) && reader.GetString(4) is "Supported" or "Unsupported"
                && !reader.IsDBNull(5) && reader.GetString(5) == "Current";
            result[reader.GetInt64(0)] = (unlocked, total, complete ? 100d * unlocked / total : -1d);
        }

        // Also include RetroAchievements card summaries for bound emulator copies in the active RA mode
        await using (var retroCommand = AchievementCommand(connection, null, """
            WITH RetroAccount AS (
                SELECT a.Id AS AccountId FROM ProviderAccounts a
                LEFT JOIN Preferences p ON p.Key='achievement.profile.RetroAchievements'
                WHERE a.Provider='RetroAchievements'
                ORDER BY CASE WHEN a.ExternalAccountId=p.Value THEN 0 WHEN a.IsActive=1 THEN 1 ELSE 2 END, a.Id DESC LIMIT 1
            ),
            RetroMode AS (
                SELECT COALESCE((SELECT Value FROM Preferences WHERE Key='achievements.retroachievements.mode'),'Softcore') AS Mode
            )
            SELECT copy.Id, COUNT(d.Id),
                   COALESCE(SUM(s.State='Unlocked'),0),
                   COALESCE(SUM(CASE WHEN s.State IS NULL OR s.State='Unknown' THEN 1 ELSE 0 END),0),
                   catalog.CatalogState, sync.ProgressReadState
            FROM GameCopies copy
            JOIN AchievementTitleBindings binding ON binding.GameCopyId=copy.Id OR (binding.GameCopyId IS NULL AND binding.GameId=copy.GameId)
            JOIN AchievementTitles title ON title.Id=binding.TitleId AND title.Provider='RetroAchievements'
            JOIN AchievementCatalogTitles catalogLink ON catalogLink.TitleId=title.Id
            JOIN AchievementCatalogs catalog ON catalog.Id=catalogLink.CatalogId AND catalog.Provider='RetroAchievements'
            JOIN RetroAccount account
            JOIN RetroMode rm
            LEFT JOIN AchievementDefinitions d ON d.CatalogId=catalog.Id AND d.IsActive=1
            LEFT JOIN AchievementPlayerStates s ON s.DefinitionId=d.Id AND s.ProviderAccountId=account.AccountId AND s.Mode=rm.Mode
            LEFT JOIN AchievementSyncStates sync ON sync.CatalogId=catalog.Id AND sync.ProviderAccountId=account.AccountId AND sync.Mode=rm.Mode
            WHERE copy.Store='Emulador' AND copy.IsRetired=0
            GROUP BY copy.Id;
            """))
        await using (var retroReader = await retroCommand.ExecuteReaderAsync(ct))
        {
            while (await retroReader.ReadAsync(ct))
            {
                var total = retroReader.GetInt32(1);
                var unlocked = retroReader.GetInt32(2);
                var complete = total > 0 && retroReader.GetInt32(3) == 0
                    && !retroReader.IsDBNull(4) && retroReader.GetString(4) is "Supported" or "Unsupported"
                    && !retroReader.IsDBNull(5) && retroReader.GetString(5) == "Current";
                result[retroReader.GetInt64(0)] = (unlocked, total, complete ? 100d * unlocked / total : -1d);
            }
        }
        return result;
    }

    public Task<AchievementCopyView> GetAchievementViewAsync(long gameCopyId, CancellationToken ct = default) =>
        GetAchievementViewAsync(gameCopyId, AchievementMode.Default, ct);

    public async Task<AchievementCopyView> GetAchievementViewAsync(long gameCopyId, string mode, CancellationToken ct = default)
    {
        if (!AchievementMode.IsValid(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        await using var connection = await OpenAsync(ct);
        string provider;
        await using (var copy = AchievementCommand(connection, null,
            "SELECT Store FROM GameCopies WHERE Id=$copy;", ("$copy", gameCopyId)))
            provider = (string?)await copy.ExecuteScalarAsync(ct) ?? "";
        if (string.IsNullOrWhiteSpace(provider))
            return new(provider, "Este origen no ofrece logros sincronizables.", "", null, null, false, []);

        if (provider == "Emulador")
        {
            var raTarget = await GetRetroAchievementsTargetForCopyAsync(gameCopyId, ct);
            if (raTarget is null)
                return new("RetroAchievements", "Vincula esta ROM con RetroAchievements o escanea la carpeta para cargar sus logros.", "", null, null, false, []);

            var effectiveMode = mode is AchievementMode.Softcore or AchievementMode.Hardcore
                ? mode
                : await GetPreferenceAsync("achievements.retroachievements.mode", ct) is AchievementMode.Hardcore
                    ? AchievementMode.Hardcore
                    : AchievementMode.Softcore;
            var view = await GetAchievementTitleViewAsync("RetroAchievements", raTarget.ExternalTitleId, raTarget.PlatformVariant, effectiveMode, ct);
            var modeTag = effectiveMode == AchievementMode.Hardcore ? "Hardcore" : "Softcore";
            var friendlyStatus = view.Status == "Current"
                ? $"RetroAchievements ({modeTag}) · Progreso sincronizado"
                : $"RetroAchievements ({modeTag}) · {view.Status}";
            if (effectiveMode == AchievementMode.Softcore)
            {
                var hardcoreView = await GetAchievementTitleViewAsync("RetroAchievements", raTarget.ExternalTitleId, raTarget.PlatformVariant, AchievementMode.Hardcore, ct);
                if (hardcoreView.ProgressComplete && hardcoreView.Achievements.Count > 0)
                {
                    var hcUnlocked = hardcoreView.Achievements.Count(item => item.IsUnlocked);
                    friendlyStatus += $" · Hardcore: {hcUnlocked}/{hardcoreView.Achievements.Count}";
                }
            }
            return view with { Status = friendlyStatus };
        }

        var accountId = (long?)null;
        var accountName = "";
        string? externalAccount = null;
        var accountConnected = false;
        await using (var account = AchievementCommand(connection, null, """
            SELECT a.Id,a.DisplayName,a.ExternalAccountId,a.IsActive FROM ProviderAccounts a
            LEFT JOIN Preferences p ON p.Key=$key
            WHERE a.Provider=$provider
            ORDER BY CASE WHEN a.ExternalAccountId=p.Value THEN 0 WHEN a.IsActive=1 THEN 1 ELSE 2 END,a.Id DESC LIMIT 1;
            """, ("$key", $"achievement.profile.{provider}"), ("$provider", provider)))
        await using (var reader = await account.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { accountId = reader.GetInt64(0); accountName = reader.GetString(1); externalAccount = reader.GetString(2); accountConnected = reader.GetInt64(3) == 1; }

        long catalogId = 0;
        var catalogState = "NeverSynced";
        DateTimeOffset? catalogAt = null;
        await using (var catalog = AchievementCommand(connection, null, """
            SELECT catalog.Id,catalog.CatalogState,catalog.CatalogObservedAtUtc
            FROM AchievementCatalogCopies link JOIN AchievementCatalogs catalog ON catalog.Id=link.CatalogId
            WHERE link.GameCopyId=$copy AND catalog.Provider=$provider
            ORDER BY catalog.CatalogObservedAtUtc DESC LIMIT 1;
            """, ("$copy", gameCopyId), ("$provider", provider)))
        await using (var reader = await catalog.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
            {
                catalogId = reader.GetInt64(0); catalogState = reader.GetString(1);
                catalogAt = ParseDate(reader.IsDBNull(2) ? null : reader.GetString(2));
            }

        var syncStatus = "NeverSynced";
        string? lastError = null;
        DateTimeOffset? progressAt = null;
        if (catalogId != 0 && accountId is not null)
        {
            await using var sync = AchievementCommand(connection, null, """
                SELECT ProgressReadState,LastProgressSuccessUtc,LastErrorCategory FROM AchievementSyncStates WHERE ProviderAccountId=$account AND CatalogId=$catalog AND Mode=$mode;
                """, ("$account", accountId.Value), ("$catalog", catalogId), ("$mode", mode));
            await using var reader = await sync.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) { syncStatus = reader.GetString(0); progressAt = ParseDate(reader.IsDBNull(1) ? null : reader.GetString(1)); lastError = reader.IsDBNull(2) ? null : reader.GetString(2); }
        }

        var achievements = new List<GameAchievement>();
        if (catalogId != 0)
        {
            await using var read = AchievementCommand(connection, null, """
                SELECT d.ExternalId,d.LockedName,d.UnlockedName,d.LockedDescription,d.UnlockedDescription,d.LockedIconUrl,d.UnlockedIconUrl,
                       d.IsSecret,d.ExperiencePoints,d.Tier,d.RarityPercent,s.State,s.Progress,s.ProgressTarget,s.UnlockedAtUtc,s.ObservedAtUtc,
                       d.ScoreValue,d.ScoreUnit
                FROM AchievementDefinitions d
                LEFT JOIN AchievementPlayerStates s ON s.DefinitionId=d.Id AND s.ProviderAccountId=$account AND s.Mode=$mode
                WHERE d.CatalogId=$catalog AND d.IsActive=1 ORDER BY COALESCE(s.State,'Unknown')='Unlocked' DESC,d.LockedName COLLATE NOCASE;
                """, ("$catalog", catalogId), ("$account", accountId), ("$mode", mode));
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var state = reader.IsDBNull(11) ? AchievementState.Unknown : reader.GetString(11);
                var secret = reader.GetInt64(7) == 1;
                var unlocked = state == AchievementState.Unlocked;
                var name = secret && !unlocked ? Services.LocalizationService.Translate("Logro oculto") : reader.GetString(unlocked ? 2 : 1);
                var description = secret && !unlocked ? Services.LocalizationService.Translate("Desbloquea este logro secreto.") : reader.GetString(unlocked ? 4 : 3);
                var iconUrl = secret && !unlocked ? null : reader.IsDBNull(unlocked ? 6 : 5) ? null : reader.GetString(unlocked ? 6 : 5);
                achievements.Add(new(reader.GetString(0), name, description,
                    iconUrl, unlocked,
                    ParseDate(reader.IsDBNull(14) || !unlocked ? null : reader.GetString(14)), secret, provider, state,
                    reader.IsDBNull(12) ? null : reader.GetInt64(12), reader.IsDBNull(13) ? null : reader.GetInt64(13),
                    reader.IsDBNull(8) ? null : reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetDouble(10), true, ParseDate(reader.IsDBNull(15) ? null : reader.GetString(15)),
                    reader.IsDBNull(16) ? null : reader.GetInt32(16), reader.IsDBNull(17) ? null : reader.GetString(17)));
            }
        }

        if (achievements.Count == 0)
        {
            await using var legacy = AchievementCommand(connection, null, """
                SELECT ExternalId,Name,Description,IconUrl,IsUnlocked,UnlockedAtUtc,IsSecret
                FROM GameAchievements WHERE GameCopyId=$copy ORDER BY IsUnlocked DESC,UnlockedAtUtc DESC,Name COLLATE NOCASE;
                """, ("$copy", gameCopyId));
            await using var reader = await legacy.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var unlocked = reader.GetInt64(4) == 1;
                var secret = reader.GetInt64(6) == 1;
                achievements.Add(new(reader.GetString(0), secret && !unlocked ? Services.LocalizationService.Translate("Logro oculto") : reader.GetString(1),
                    secret && !unlocked ? Services.LocalizationService.Translate("Desbloquea este logro secreto.") : reader.GetString(2),
                    secret && !unlocked || reader.IsDBNull(3) ? null : reader.GetString(3), unlocked,
                    ParseDate(reader.IsDBNull(5) ? null : reader.GetString(5)), secret,
                    provider, "Unknown", IsVerified: false));
            }
        }

        var awards = new List<AchievementAward>();
        if (catalogId != 0 && accountId is not null)
        {
            await using var awardRead = AchievementCommand(connection, null, """
                SELECT SetId,AwardType,UnlockedAtUtc
                FROM AchievementPlayerAwards
                WHERE ProviderAccountId=$account AND CatalogId=$catalog
                ORDER BY AwardType COLLATE NOCASE,SetId COLLATE NOCASE;
                """, ("$account", accountId.Value), ("$catalog", catalogId));
            await using var reader = await awardRead.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                awards.Add(new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1),
                    ParseDate(reader.IsDBNull(2) ? null : reader.GetString(2))));
        }

        var isLegacy = achievements.Count > 0 && achievements.All(item => !item.IsVerified);
        var status = isLegacy ? "Progreso antiguo sin verificar ni cuenta asociada"
            : catalogId == 0 ? accountId is null ? $"Conecta {provider} para cargar logros" : "Sincroniza esta copia para cargar el catálogo"
            : accountId is null ? "Catálogo guardado · conecta una cuenta para cargar tu progreso"
            : syncStatus switch
            {
                "Current" => "Progreso sincronizado",
                "NotExposed" => $"{provider} no expone el progreso de esta cuenta para este juego.",
                "PrivateOrUnavailable" => "Perfil privado o progreso no disponible en el proveedor",
                "Private" => "Steam mantiene privados los detalles de juegos de esta cuenta. Revisa su configuración de privacidad.",
                "AuthenticationRequired" => "Vuelve a conectar esta cuenta para consultar el progreso",
                "Unsupported" => $"{provider} no publica logros para este juego.",
                "Partial" => "Respuesta parcial · se conservan los datos anteriores",
                _ => catalogState == "Unsupported" ? $"{provider} no publica logros para este juego." : "Aún no se ha sincronizado el progreso"
            };
        if (!string.IsNullOrWhiteSpace(lastError))
            status = $"Consulta fallida ({lastError}) · se muestran los datos guardados";
        else if (accountId is not null && !accountConnected)
            status = $"Datos guardados · {accountName} está desconectada · {status}";
        var catalogComplete = catalogId != 0 && (catalogState is "Supported" or "Unsupported");
        var progressComplete = accountId is not null && syncStatus == "Current";
        return new(provider, status, accountName, externalAccount, progressAt ?? catalogAt, isLegacy, achievements,
            accountConnected, catalogComplete, progressComplete, awards);
    }

    private static async Task<long> UpsertAccountAsync(SqliteConnection connection, SqliteTransaction transaction, AchievementAccount account, CancellationToken ct)
    {
        await using (var deactivate = AchievementCommand(connection, transaction,
            "UPDATE ProviderAccounts SET IsActive=0,ConnectionRevision=ConnectionRevision+1 WHERE Provider=$provider AND IsActive=1 AND ExternalAccountId<>$external;",
            ("$provider", account.Provider), ("$external", account.ExternalAccountId)))
            await deactivate.ExecuteNonQueryAsync(ct);
        await using (var upsert = AchievementCommand(connection, transaction, """
            INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive)
            VALUES($provider,$external,$name,1)
            ON CONFLICT(Provider,ExternalAccountId) DO UPDATE SET DisplayName=excluded.DisplayName,IsActive=1;
            """, ("$provider", account.Provider), ("$external", account.ExternalAccountId), ("$name", account.DisplayName)))
            await upsert.ExecuteNonQueryAsync(ct);
        await using var find = AchievementCommand(connection, transaction,
            "SELECT Id FROM ProviderAccounts WHERE Provider=$provider AND ExternalAccountId=$external;",
            ("$provider", account.Provider), ("$external", account.ExternalAccountId));
        return Convert.ToInt64(await find.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static void ValidateAccount(AchievementAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.Provider) || string.IsNullOrWhiteSpace(account.ExternalAccountId) || string.IsNullOrWhiteSpace(account.DisplayName))
            throw new InvalidOperationException("La cuenta del proveedor no tiene una identidad válida.");
    }

    private static SqliteCommand AchievementCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }

    private static string? Format(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset? ParseDate(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
}
