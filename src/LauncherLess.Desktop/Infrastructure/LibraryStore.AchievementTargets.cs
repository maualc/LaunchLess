using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<AchievementTarget> GetAchievementTargetForCopyAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        var scope = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(copy.Store) || string.IsNullOrWhiteSpace(copy.ExternalId) || string.IsNullOrWhiteSpace(scope))
            throw new InvalidOperationException("La copia no tiene una identidad externa de logros válida.");
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            SELECT game.Title,game.Platform,COALESCE((SELECT title.AssociationRevision FROM AchievementTitles title
                WHERE title.Provider=copy.Store AND title.ExternalTitleId=copy.ExternalId AND title.PlatformVariant=game.Platform),1)
            FROM GameCopies copy JOIN Games game ON game.Id=copy.GameId
            WHERE copy.Id=$copy AND copy.Store=$provider AND copy.ExternalId=$external;
            """, ("$copy", copy.Id), ("$provider", copy.Store), ("$external", copy.ExternalId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("La copia local cambió o ya no existe.");
        return new(copy.Store, copy.ExternalId, scope, reader.GetString(1), reader.GetString(0), copy.GameId,
            copy.Id, reader.GetInt64(2), SourceKind: "Remote");
    }

    public async Task<AchievementSyncContext> GetAchievementSyncContextAsync(AchievementTarget target,
        string mode = AchievementMode.Default, string locale = "", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(target.Provider) || string.IsNullOrWhiteSpace(target.ExternalTitleId)
            || string.IsNullOrWhiteSpace(target.ScopeId) || !AchievementMode.IsValid(mode))
            throw new ArgumentException("El título, el conjunto y la modalidad deben tener una identidad válida.", nameof(target));
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            SELECT a.Id,a.ExternalAccountId,a.DisplayName,a.ConnectionRevision,
                COALESCE((SELECT title.AssociationRevision FROM AchievementTitles title
                    WHERE title.Provider=$provider AND title.ExternalTitleId=$external AND title.PlatformVariant=$platform),1)
            FROM ProviderAccounts a LEFT JOIN Preferences p ON p.Key='achievement.profile.'||a.Provider
            WHERE a.Provider=$provider AND a.IsActive=1
            ORDER BY CASE WHEN a.ExternalAccountId=p.Value THEN 0 ELSE 1 END,a.Id DESC LIMIT 1;
            """, ("$provider", target.Provider), ("$external", target.ExternalTitleId), ("$platform", target.PlatformVariant));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException($"Conecta {target.Provider} antes de sincronizar este título.");
        var account = new AchievementAccount(target.Provider, reader.GetString(1), reader.GetString(2));
        var resolvedTarget = target with { AssociationRevision = reader.GetInt64(4) };
        return new(resolvedTarget, account, reader.GetInt64(0), reader.GetInt64(3), mode, locale);
    }

    public async Task<bool> IsAchievementProgressFreshAsync(AchievementSyncContext context, TimeSpan maxAge,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            SELECT EXISTS(
                SELECT 1 FROM AchievementCatalogs catalog
                JOIN AchievementCatalogTitles titleLink ON titleLink.CatalogId=catalog.Id
                JOIN AchievementTitles title ON title.Id=titleLink.TitleId
                JOIN AchievementSyncStates sync ON sync.CatalogId=catalog.Id AND sync.Mode=$mode
                JOIN ProviderAccounts account ON account.Id=sync.ProviderAccountId
                WHERE catalog.Provider=$provider AND catalog.ScopeId=$scope
                  AND ($locale='' OR catalog.Locale=$locale)
                  AND title.Provider=$provider AND title.ExternalTitleId=$external AND title.PlatformVariant=$platform
                  AND account.Id=$account AND account.ConnectionRevision=$revision AND account.IsActive=1
                  AND sync.ProgressReadState IN ('Current','Unsupported','NotExposed')
                  AND COALESCE(sync.LastProgressSuccessUtc,sync.LastCatalogSuccessUtc)>=$cutoff
                  AND account.ExternalAccountId=COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),account.ExternalAccountId));
            """, ("$locale", context.Locale), ("$mode", context.Mode), ("$provider", context.Target.Provider), ("$scope", context.Target.ScopeId),
            ("$external", context.Target.ExternalTitleId), ("$platform", context.Target.PlatformVariant),
            ("$account", context.InternalAccountId), ("$revision", context.ConnectionRevision),
            ("$cutoff", DateTimeOffset.UtcNow.Subtract(maxAge).ToString("O", CultureInfo.InvariantCulture)));
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    public async Task RecordAchievementSyncFailureAsync(AchievementSyncContext context, string category,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var account = AchievementCommand(connection, transaction, """
            SELECT Id,ConnectionRevision,IsActive,ExternalAccountId FROM ProviderAccounts WHERE Id=$id AND Provider=$provider;
            """, ("$id", context.InternalAccountId), ("$provider", context.Target.Provider));
        await using var accountReader = await account.ExecuteReaderAsync(ct);
        if (!await accountReader.ReadAsync(ct) || accountReader.GetInt64(1) != context.ConnectionRevision
            || accountReader.GetInt64(2) != 1 || accountReader.GetString(3) != context.Account.ExternalAccountId)
        { await transaction.CommitAsync(ct); return; }
        await accountReader.DisposeAsync();

        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using (var title = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementTitles(Provider,ExternalTitleId,PlatformVariant,Title,SourceKind,FirstObservedAtUtc,LastObservedAtUtc)
            VALUES($provider,$external,$platform,$title,$source,$now,$now)
            ON CONFLICT(Provider,ExternalTitleId,PlatformVariant) DO UPDATE SET LastObservedAtUtc=excluded.LastObservedAtUtc;
            """, ("$provider", context.Target.Provider), ("$external", context.Target.ExternalTitleId),
            ("$platform", context.Target.PlatformVariant), ("$title", context.Target.Title ?? ""),
            ("$source", context.Target.SourceKind), ("$now", now)))
            await title.ExecuteNonQueryAsync(ct);
        long titleId;
        await using (var titleRead = AchievementCommand(connection, transaction,
            "SELECT Id FROM AchievementTitles WHERE Provider=$provider AND ExternalTitleId=$external AND PlatformVariant=$platform;",
            ("$provider", context.Target.Provider), ("$external", context.Target.ExternalTitleId), ("$platform", context.Target.PlatformVariant)))
            titleId = Convert.ToInt64(await titleRead.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using (var catalog = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementCatalogs(Provider,ScopeId,Locale,CatalogState)
            VALUES($provider,$scope,$locale,'NeverSynced') ON CONFLICT(Provider,ScopeId) DO NOTHING;
            """, ("$provider", context.Target.Provider), ("$scope", context.Target.ScopeId), ("$locale", context.Locale)))
            await catalog.ExecuteNonQueryAsync(ct);
        long catalogId;
        await using (var catalogRead = AchievementCommand(connection, transaction,
            "SELECT Id FROM AchievementCatalogs WHERE Provider=$provider AND ScopeId=$scope;",
            ("$provider", context.Target.Provider), ("$scope", context.Target.ScopeId)))
            catalogId = Convert.ToInt64(await catalogRead.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using (var links = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementCatalogTitles(CatalogId,TitleId,SetRole,IsOfficial,EligibleForCompletion)
            VALUES($catalog,$title,$role,$official,$eligible)
            ON CONFLICT(CatalogId,TitleId) DO UPDATE SET SetRole=excluded.SetRole,
                IsOfficial=excluded.IsOfficial,EligibleForCompletion=excluded.EligibleForCompletion;
            INSERT INTO AchievementAccountTitles(ProviderAccountId,TitleId,FirstSeenAtUtc,LastObservedAtUtc)
            VALUES($account,$title,$now,$now) ON CONFLICT(ProviderAccountId,TitleId) DO UPDATE SET LastObservedAtUtc=excluded.LastObservedAtUtc;
            INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,Mode,LastAttemptUtc,LastErrorCategory)
            VALUES($account,$catalog,$mode,$now,$error)
            ON CONFLICT(ProviderAccountId,CatalogId,Mode) DO UPDATE SET LastAttemptUtc=excluded.LastAttemptUtc,LastErrorCategory=excluded.LastErrorCategory;
            """, ("$catalog", catalogId), ("$title", titleId), ("$role", context.Target.SetRole),
            ("$official", context.Target.IsOfficialSet ? 1 : 0), ("$eligible", context.Target.EligibleForCompletion ? 1 : 0),
            ("$account", context.InternalAccountId),
            ("$now", now), ("$mode", context.Mode), ("$error", category)))
            await links.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<AchievementTitleHistoryItem>> GetAchievementTitleHistoryAsync(
        string? provider = null, string mode = AchievementMode.Default, CancellationToken ct = default)
    {
        if (!AchievementMode.IsValid(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            SELECT title.Provider,title.ExternalTitleId,title.PlatformVariant,title.Title,title.SourceKind,
                   account.ExternalAccountId,account.DisplayName,
                   MAX(COALESCE(sync.LastProgressSuccessUtc,accountTitle.LastObservedAtUtc)),
                   CASE WHEN COUNT(DISTINCT catalog.Id)=0 THEN 'NeverSynced'
                        WHEN COUNT(DISTINCT CASE WHEN sync.ProgressReadState='Current' THEN catalog.Id END)=COUNT(DISTINCT catalog.Id) THEN 'Current'
                        ELSE COALESCE(MAX(sync.ProgressReadState),'Partial') END,
                   COUNT(DISTINCT CASE WHEN state.State='Unlocked' THEN definition.Id END),
                   COUNT(DISTINCT definition.Id),binding.GameId,binding.GameCopyId
            FROM AchievementAccountTitles accountTitle
            JOIN ProviderAccounts account ON account.Id=accountTitle.ProviderAccountId
            JOIN AchievementTitles title ON title.Id=accountTitle.TitleId
            LEFT JOIN AchievementCatalogTitles catalogTitle ON catalogTitle.TitleId=title.Id
            LEFT JOIN AchievementCatalogs catalog ON catalog.Id=catalogTitle.CatalogId
            LEFT JOIN AchievementDefinitions definition ON definition.CatalogId=catalog.Id AND definition.IsActive=1
            LEFT JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id AND state.ProviderAccountId=account.Id AND state.Mode=$mode
            LEFT JOIN AchievementSyncStates sync ON sync.CatalogId=catalog.Id AND sync.ProviderAccountId=account.Id AND sync.Mode=$mode
            LEFT JOIN AchievementTitleBindings binding ON binding.TitleId=title.Id
            WHERE ($provider IS NULL OR title.Provider=$provider)
              AND account.ExternalAccountId=COALESCE(
                (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
            GROUP BY title.Id,account.Id,binding.GameId,binding.GameCopyId
            ORDER BY MAX(accountTitle.LastObservedAtUtc) DESC,title.Title COLLATE NOCASE LIMIT 30;
            """, ("$provider", provider), ("$mode", mode));
        var result = new List<AchievementTitleHistoryItem>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var total = reader.GetInt32(10);
            var unlocked = reader.GetInt32(9);
            var status = reader.GetString(8);
            var percent = total == 0 || status != "Current" ? -1d : 100d * unlocked / total;
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), ParseDate(reader.IsDBNull(7) ? null : reader.GetString(7)), status,
                unlocked, total, percent, reader.IsDBNull(11) ? null : reader.GetInt64(11), reader.IsDBNull(12) ? null : reader.GetInt64(12)));
        }
        return result;
    }

    public async Task<AchievementCopyView> GetAchievementTitleViewAsync(string provider, string externalTitleId,
        string platformVariant, string mode = AchievementMode.Default, CancellationToken ct = default)
    {
        if (!AchievementMode.IsValid(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        await using var connection = await OpenAsync(ct);
        long titleId;
        long? accountId;
        string? accountExternalId;
        string accountName;
        bool isConnected;
        await using (var title = AchievementCommand(connection, null, """
            SELECT t.Id,a.Id,a.ExternalAccountId,a.DisplayName,COALESCE(a.IsActive,0)
            FROM AchievementTitles t
            LEFT JOIN ProviderAccounts a ON a.Provider=t.Provider AND a.ExternalAccountId=COALESCE(
                (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||t.Provider),
                (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=t.Provider AND active.IsActive=1 LIMIT 1))
            WHERE t.Provider=$provider AND t.ExternalTitleId=$external AND t.PlatformVariant=$platform;
            """, ("$provider", provider), ("$external", externalTitleId), ("$platform", platformVariant)))
        await using (var reader = await title.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return new(provider, "No se encontró el título de logros.", "", null, null, false, []);
            titleId = reader.GetInt64(0);
            accountId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            accountExternalId = reader.IsDBNull(2) ? null : reader.GetString(2);
            accountName = reader.IsDBNull(3) ? "" : reader.GetString(3);
            isConnected = !reader.IsDBNull(4) && reader.GetInt64(4) == 1;
        }

        var catalogs = new List<(long Id, string CatalogState, string ProgressState, DateTimeOffset? ProgressAt)>();
        await using (var readCatalogs = AchievementCommand(connection, null, """
            SELECT catalog.Id,catalog.CatalogState,COALESCE(sync.ProgressReadState,'NeverSynced'),sync.LastProgressSuccessUtc
            FROM AchievementCatalogTitles link JOIN AchievementCatalogs catalog ON catalog.Id=link.CatalogId
            LEFT JOIN AchievementSyncStates sync ON sync.CatalogId=catalog.Id AND sync.ProviderAccountId=$account AND sync.Mode=$mode
            WHERE link.TitleId=$title ORDER BY catalog.CatalogObservedAtUtc DESC,catalog.Id;
            """, ("$title", titleId), ("$account", accountId), ("$mode", mode)))
        await using (var reader = await readCatalogs.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                catalogs.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), ParseDate(reader.IsDBNull(3) ? null : reader.GetString(3))));

        var achievements = new List<LauncherLess.Desktop.Models.GameAchievement>();
        var awards = new List<AchievementAward>();
        foreach (var catalog in catalogs)
        {
            await using (var read = AchievementCommand(connection, null, """
                SELECT c.ScopeId,d.SetId,d.ExternalId,d.LockedName,d.UnlockedName,d.LockedDescription,d.UnlockedDescription,
                    d.LockedIconUrl,d.UnlockedIconUrl,d.IsSecret,d.ExperiencePoints,d.Tier,d.RarityPercent,
                    s.State,s.Progress,s.ProgressTarget,s.UnlockedAtUtc,s.ObservedAtUtc,d.ScoreValue,d.ScoreUnit
                FROM AchievementDefinitions d JOIN AchievementCatalogs c ON c.Id=d.CatalogId
                LEFT JOIN AchievementPlayerStates s ON s.DefinitionId=d.Id AND s.ProviderAccountId=$account AND s.Mode=$mode
                WHERE d.CatalogId=$catalog AND d.IsActive=1
                ORDER BY COALESCE(s.State,'Unknown')='Unlocked' DESC,d.LockedName COLLATE NOCASE;
                """, ("$account", accountId), ("$mode", mode), ("$catalog", catalog.Id)))
            await using (var reader = await read.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                {
                    var state = reader.IsDBNull(13) ? AchievementState.Unknown : reader.GetString(13);
                    var unlocked = state == AchievementState.Unlocked;
                    var secret = reader.GetInt64(9) == 1;
                    var setId = reader.GetString(1);
                    var external = reader.GetString(2);
                    var name = secret && !unlocked ? Services.LocalizationService.Translate("Logro oculto") : reader.GetString(unlocked ? 4 : 3);
                    var description = secret && !unlocked ? Services.LocalizationService.Translate("Desbloquea este logro secreto.") : reader.GetString(unlocked ? 6 : 5);
                    var iconIndex = unlocked ? 8 : 7;
                    var icon = secret && !unlocked || reader.IsDBNull(iconIndex) ? null : reader.GetString(iconIndex);
                    achievements.Add(new($"{catalog.Id}:{setId}:{external}", name, description, icon, unlocked,
                        ParseDate(reader.IsDBNull(16) || !unlocked ? null : reader.GetString(16)), secret, provider, state,
                        reader.IsDBNull(14) ? null : reader.GetInt64(14), reader.IsDBNull(15) ? null : reader.GetInt64(15),
                        reader.IsDBNull(10) ? null : reader.GetInt32(10), reader.IsDBNull(11) ? null : reader.GetString(11),
                        reader.IsDBNull(12) ? null : reader.GetDouble(12), true,
                        ParseDate(reader.IsDBNull(17) ? null : reader.GetString(17)),
                        reader.IsDBNull(18) ? null : reader.GetInt32(18), reader.IsDBNull(19) ? null : reader.GetString(19)));
                }
            if (accountId is not null)
            {
                await using var readAwards = AchievementCommand(connection, null, """
                    SELECT SetId,AwardType,UnlockedAtUtc FROM AchievementPlayerAwards
                    WHERE ProviderAccountId=$account AND CatalogId=$catalog ORDER BY AwardType COLLATE NOCASE;
                    """, ("$account", accountId.Value), ("$catalog", catalog.Id));
                await using var reader = await readAwards.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) awards.Add(new(reader.GetString(0), reader.GetString(1), ParseDate(reader.IsDBNull(2) ? null : reader.GetString(2))));
            }
        }
        var catalogComplete = catalogs.Count > 0 && catalogs.All(item => item.CatalogState is "Supported" or "Unsupported");
        var progressComplete = accountId is not null && catalogs.Count > 0
            && catalogs.All(item => item.ProgressState is "Current" or "Unsupported");
        var status = accountId is null ? $"Conecta {provider} para consultar este título."
            : !catalogComplete ? "El catálogo aún no está sincronizado."
            : catalogs.Any(item => item.ProgressState == "Private") ? "El perfil es privado."
            : catalogs.Any(item => item.ProgressState == "NotExposed") ? "El proveedor no expone el progreso de este título."
            : progressComplete ? "Current" : "El progreso está incompleto.";
        var lastSynced = catalogs.Where(item => item.ProgressAt is not null).Select(item => item.ProgressAt).Max();
        return new(provider, status, accountName, accountExternalId, lastSynced, false, achievements,
            isConnected, catalogComplete, progressComplete, awards);
    }

    public async Task BindAchievementTitleAsync(string provider, string externalTitleId, string platformVariant,
        long? gameId, long? gameCopyId, string matchSource = "UserConfirmed", CancellationToken ct = default)
    {
        if ((gameId is null) == (gameCopyId is null))
            throw new ArgumentException("Selecciona un juego o una copia para vincular el título.");
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        long titleId;
        long revision;
        await using (var read = AchievementCommand(connection, transaction, """
            SELECT Id,AssociationRevision FROM AchievementTitles
            WHERE Provider=$provider AND ExternalTitleId=$external AND PlatformVariant=$platform;
            """, ("$provider", provider), ("$external", externalTitleId), ("$platform", platformVariant)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("No se encontró el título de logros seleccionado.");
            titleId = reader.GetInt64(0); revision = reader.GetInt64(1) + 1;
        }
        if (gameCopyId is not null)
        {
            await using var copyCheck = AchievementCommand(connection, transaction,
                "SELECT GameId FROM GameCopies WHERE Id=$copy;", ("$copy", gameCopyId.Value));
            var linkedGame = await copyCheck.ExecuteScalarAsync(ct);
            if (linkedGame is null or DBNull) throw new InvalidOperationException("La copia local ya no existe.");
            if (gameId is not null && Convert.ToInt64(linkedGame, CultureInfo.InvariantCulture) != gameId.Value)
                throw new InvalidOperationException("La copia seleccionada pertenece a otro juego.");
            gameId = Convert.ToInt64(linkedGame, CultureInfo.InvariantCulture);
        }
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using (var binding = AchievementCommand(connection, transaction, """
            INSERT INTO AchievementTitleBindings(TitleId,GameId,GameCopyId,MatchSource,MatchConfidence,AssociationRevision,UpdatedAtUtc)
            VALUES($title,$game,$copy,$source,'Confirmed',$revision,$now)
            ON CONFLICT(TitleId) DO UPDATE SET GameId=excluded.GameId,GameCopyId=excluded.GameCopyId,
                MatchSource=excluded.MatchSource,MatchConfidence='Confirmed',AssociationRevision=excluded.AssociationRevision,UpdatedAtUtc=excluded.UpdatedAtUtc;
            UPDATE AchievementTitles SET AssociationRevision=$revision WHERE Id=$title;
            INSERT OR IGNORE INTO AchievementCatalogCopies(GameCopyId,CatalogId)
                SELECT $copy,link.CatalogId FROM AchievementCatalogTitles link WHERE link.TitleId=$title AND $copy IS NOT NULL;
            """, ("$title", titleId), ("$game", gameId), ("$copy", gameCopyId), ("$source", matchSource),
            ("$revision", revision), ("$now", now)))
            await binding.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
