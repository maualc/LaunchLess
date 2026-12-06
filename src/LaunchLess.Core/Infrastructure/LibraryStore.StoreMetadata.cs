using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<StoreMetadataImportTarget>> GetStoreMetadataImportTargetsAsync(
        string store,
        int limit = 30,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT copy.GameId,copy.ExternalId
            FROM GameCopies copy
            LEFT JOIN GameStoreMetadataSync state
                ON state.GameId=copy.GameId AND state.Store=copy.Store AND state.ExternalId=copy.ExternalId
            WHERE copy.Store=$store AND (state.GameId IS NULL OR state.NextAttemptAtUtc<=$now
                OR COALESCE((SELECT Value FROM Preferences WHERE Key='metadata.locale.'||copy.Store||'.'||copy.GameId||'.'||copy.ExternalId),'')<>$locale)
            ORDER BY CASE WHEN state.GameId IS NULL THEN 0 ELSE 1 END,
                copy.PlaytimeSeconds DESC,copy.LastPlayedAtUtc DESC,copy.GameId
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$store", store);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$locale", Services.LocalizationService.CurrentCode);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        var result = new List<StoreMetadataImportTarget>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new StoreMetadataImportTarget(reader.GetInt64(0), reader.GetString(1)));
        return result;
    }

    public async Task<IReadOnlyList<NonSteamMetadataImportTarget>> GetNonSteamMetadataImportTargetsAsync(
        int limit = 15,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH NonSteamGames AS (
                SELECT g.Id AS GameId,
                       g.Title AS Title,
                       (SELECT c.SourceTitle FROM GameCopies c
                        WHERE c.GameId=g.Id AND c.IsRetired=0 AND c.SourceTitle IS NOT NULL AND c.SourceTitle<>''
                        ORDER BY c.PlaytimeSeconds DESC, c.Id LIMIT 1) AS SourceTitle,
                       COALESCE(
                           (SELECT m.AssociatedExternalId FROM GameMetadata m
                            WHERE m.GameId=g.Id AND m.AssociatedProvider='Steam' AND m.AssociationApprovedAtUtc IS NOT NULL LIMIT 1),
                           (SELECT s.ExternalId FROM GameStoreMetadataSync s
                            WHERE s.GameId=g.Id AND s.Store='Steam'
                            ORDER BY COALESCE(s.LastSuccessAtUtc, s.LastAttemptAtUtc) DESC LIMIT 1),
                           (SELECT f.ProviderId FROM GameMetadataFields f
                            WHERE f.GameId=g.Id AND f.Source='Steam' AND f.ProviderId IS NOT NULL LIMIT 1),
                           (SELECT b.ExternalProductId FROM MediaSourceBindings b
                            WHERE b.GameId=g.Id AND b.Provider='Steam' LIMIT 1)
                       ) AS ResolvedAppId,
                       COALESCE((SELECT MAX(c.PlaytimeSeconds) FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0), 0) AS MaxPlaytime,
                       COALESCE((SELECT MAX(c.LastPlayedAtUtc) FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0), '') AS LastPlayed
                FROM Games g
                WHERE NOT EXISTS (SELECT 1 FROM GameCopies sc WHERE sc.GameId=g.Id AND sc.Store='Steam' AND sc.IsRetired=0)
            )
            SELECT n.GameId, n.Title, n.SourceTitle, n.ResolvedAppId
            FROM NonSteamGames n
            LEFT JOIN GameStoreMetadataSync steamSync
                ON steamSync.GameId=n.GameId AND steamSync.Store='Steam' AND steamSync.ExternalId=n.ResolvedAppId
            WHERE (
                n.ResolvedAppId IS NOT NULL AND (
                    steamSync.GameId IS NULL
                    OR steamSync.NextAttemptAtUtc <= $now
                    OR COALESCE((SELECT Value FROM Preferences WHERE Key='metadata.locale.Steam.'||n.GameId||'.'||n.ResolvedAppId), '') <> $locale
                )
            ) OR (
                n.ResolvedAppId IS NULL AND NOT EXISTS (
                    SELECT 1 FROM GameStoreMetadataSync matchSync
                    WHERE matchSync.GameId=n.GameId AND matchSync.Store='SteamMatch' AND matchSync.NextAttemptAtUtc > $now
                )
            )
            ORDER BY CASE WHEN n.ResolvedAppId IS NOT NULL THEN 0 ELSE 1 END,
                     n.MaxPlaytime DESC, n.LastPlayed DESC, n.GameId
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$locale", Services.LocalizationService.CurrentCode);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        var result = new List<NonSteamMetadataImportTarget>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new NonSteamMetadataImportTarget(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return result;
    }

    public async Task<uint?> GetResolvedSteamAppIdAsync(long gameId, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) return null;
        await using var connection = await OpenAsync(cancellationToken);

        await using (var steamCopies = connection.CreateCommand())
        {
            steamCopies.CommandText = "SELECT DISTINCT ExternalId FROM GameCopies WHERE GameId=$game AND Store='Steam' AND IsRetired=0 LIMIT 2;";
            steamCopies.Parameters.AddWithValue("$game", gameId);
            var ids = new List<string>(2);
            await using var reader = await steamCopies.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                ids.Add(reader.GetString(0));
            if (ids.Count == 1 && TryParseSteamAppId(ids[0], out var copyAppId))
                return copyAppId;
        }

        await using var lookup = connection.CreateCommand();
        lookup.CommandText = """
            SELECT COALESCE(
                (SELECT AssociatedExternalId FROM GameMetadata
                 WHERE GameId=$game AND AssociatedProvider='Steam' AND AssociationApprovedAtUtc IS NOT NULL LIMIT 1),
                (SELECT ExternalId FROM GameStoreMetadataSync
                 WHERE GameId=$game AND Store='Steam' AND LastSuccessAtUtc IS NOT NULL
                 ORDER BY LastSuccessAtUtc DESC LIMIT 1),
                (SELECT ProviderId FROM GameMetadataFields
                 WHERE GameId=$game AND Source='Steam' AND ProviderId IS NOT NULL LIMIT 1),
                (SELECT ExternalProductId FROM MediaSourceBindings
                 WHERE GameId=$game AND Provider='Steam' LIMIT 1)
            );
            """;
        lookup.Parameters.AddWithValue("$game", gameId);
        var value = await lookup.ExecuteScalarAsync(cancellationToken) as string;
        return TryParseSteamAppId(value, out var resolved) ? resolved : null;
    }

    public async Task<bool> IsSteamTitleMatchDueAsync(long gameId, string normalizedTitle, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0 || string.IsNullOrWhiteSpace(normalizedTitle)) return false;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT NextAttemptAtUtc FROM GameStoreMetadataSync WHERE GameId=$game AND Store='SteamMatch' AND ExternalId=$title;";
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$title", normalizedTitle);
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        return value is null || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var nextAttempt)
            || nextAttempt <= DateTimeOffset.UtcNow;
    }

    private static bool TryParseSteamAppId(string? value, out uint appId)
    {
        appId = 0;
        return !string.IsNullOrWhiteSpace(value)
            && uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out appId)
            && appId > 0;
    }

    public async Task<bool> IsStoreMetadataImportDueAsync(long gameId, string store, string externalId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT NextAttemptAtUtc FROM GameStoreMetadataSync
            WHERE GameId=$game AND Store=$store AND ExternalId=$external
                AND EXISTS(SELECT 1 FROM Preferences WHERE Key='metadata.locale.'||$store||'.'||$game||'.'||$external AND Value=$locale);
            """;
        command.Parameters.AddWithValue("$locale", Services.LocalizationService.CurrentCode);
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$store", store);
        command.Parameters.AddWithValue("$external", externalId);
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        return value is null || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var nextAttempt)
            || nextAttempt <= DateTimeOffset.UtcNow;
    }

    public async Task<bool> SaveSteamStoreMetadataAsync(
        long gameId,
        SteamStoreMetadata metadata,
        CancellationToken cancellationToken = default,
        bool requireSteamCopy = true)
    {
        var appId = metadata.AppId.ToString(CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        var nowText = now.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            if (requireSteamCopy)
            {
                exists.CommandText = "SELECT COUNT(*) FROM GameCopies WHERE GameId=$game AND Store='Steam' AND ExternalId=$external;";
                exists.Parameters.AddWithValue("$game", gameId);
                exists.Parameters.AddWithValue("$external", appId);
            }
            else
            {
                exists.CommandText = "SELECT COUNT(*) FROM Games WHERE Id=$game;";
                exists.Parameters.AddWithValue("$game", gameId);
            }
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
                return false;
        }

        await using (var ensure = connection.CreateCommand())
        {
            ensure.Transaction = transaction;
            ensure.CommandText = "INSERT OR IGNORE INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES($game,0,$now);";
            ensure.Parameters.AddWithValue("$game", gameId);
            ensure.Parameters.AddWithValue("$now", nowText);
            await ensure.ExecuteNonQueryAsync(cancellationToken);
        }

        await GetAutomaticMetadataRulesAsync(connection, transaction, gameId, "Steam", cancellationToken);
        var changedFields = 0;
        var preserveIgdb = !requireSteamCopy;
        foreach (var (field, value) in metadata.Fields)
        {
            if (field == GameMetadataField.UserRating || string.IsNullOrWhiteSpace(value)) continue;
            string? normalized;
            try { normalized = MetadataValueCodec.Normalize(field, value); }
            catch (ArgumentException) { continue; }
            if (normalized is null) continue;
            await using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = """
                    INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride)
                    VALUES($game,$field,$value,'Steam',$provider,$observed,0)
                    ON CONFLICT(GameId,Field) DO UPDATE SET Value=excluded.Value,Source=excluded.Source,
                        ProviderId=excluded.ProviderId,ObservedAtUtc=excluded.ObservedAtUtc,IsManualOverride=0,ProviderKey=NULL
                    WHERE GameMetadataFields.IsManualOverride=0
                        AND metadata_allows($field,COALESCE(GameMetadataFields.ProviderKey,GameMetadataFields.Source),
                            GameMetadataFields.PinnedProvider,COALESCE(GameMetadataFields.Value,'')<>'',
                            $preserveIgdb=0 OR GameMetadataFields.Source<>'Igdb')=1
                        AND (GameMetadataFields.Value IS NOT excluded.Value OR GameMetadataFields.Source<>'Steam'
                             OR GameMetadataFields.ProviderId IS NOT excluded.ProviderId);
                    """;
            save.Parameters.AddWithValue("$game", gameId);
            save.Parameters.AddWithValue("$field", field.ToString());
            save.Parameters.AddWithValue("$value", normalized);
            save.Parameters.AddWithValue("$provider", appId);
            save.Parameters.AddWithValue("$observed", nowText);
            save.Parameters.AddWithValue("$preserveIgdb", preserveIgdb ? 1 : 0);
            changedFields += await save.ExecuteNonQueryAsync(cancellationToken);
        }

        if (changedFields > 0)
        {
            await using var revision = connection.CreateCommand();
            revision.Transaction = transaction;
            revision.CommandText = "UPDATE GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$now WHERE GameId=$game;";
            revision.Parameters.AddWithValue("$game", gameId);
            revision.Parameters.AddWithValue("$now", nowText);
            await revision.ExecuteNonQueryAsync(cancellationToken);
        }
        if (!requireSteamCopy)
        {
            await using var clearMiss = connection.CreateCommand();
            clearMiss.Transaction = transaction;
            clearMiss.CommandText = "DELETE FROM GameStoreMetadataSync WHERE GameId=$game AND Store='SteamMatch';";
            clearMiss.Parameters.AddWithValue("$game", gameId);
            await clearMiss.ExecuteNonQueryAsync(cancellationToken);
        }
        await SaveStoreMetadataSyncStateAsync(connection, transaction, gameId, "Steam", appId, succeeded: true, errorCategory: null, TimeSpan.FromDays(30), now, cancellationToken, metadata.Locale);
        await using (var controller = connection.CreateCommand())
        {
            controller.Transaction = transaction;
            controller.CommandText = "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
            controller.Parameters.AddWithValue("$key", "controller.support.Steam." + appId);
            controller.Parameters.AddWithValue("$value", metadata.ControllerSupport.ToString());
            await controller.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return changedFields > 0;
    }

    public async Task<bool> SaveSteamMetadataMediaAsync(
        long gameId,
        Services.SteamAutofillMedia media,
        CancellationToken cancellationToken = default,
        bool explicitMatch = false)
    {
        ArgumentNullException.ThrowIfNull(media);
        var coverPath = File.Exists(media.LocalCoverPath) ? Path.GetFullPath(media.LocalCoverPath!) : null;
        var backgroundPath = File.Exists(media.LocalBackgroundPath) ? Path.GetFullPath(media.LocalBackgroundPath!) : null;
        var logoPath = File.Exists(media.LocalLogoPath) ? Path.GetFullPath(media.LocalLogoPath!) : null;
        if (media.AppId == 0 || (!explicitMatch && coverPath is null && backgroundPath is null && logoPath is null)) return false;

        var appId = media.AppId.ToString(CultureInfo.InvariantCulture);
        var nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT COUNT(*) FROM Games WHERE Id=$game;";
            exists.Parameters.AddWithValue("$game", gameId);
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
                return false;
        }

        var boundAppId = await ScalarAsync(connection, transaction,
            "SELECT ExternalProductId FROM MediaSourceBindings WHERE GameId=$game AND Provider='Steam';",
            cancellationToken, ("$game", gameId)) as string;
        if (boundAppId != appId && !explicitMatch) return false;

        var changed = 0;
        if (boundAppId != appId)
        {
            await using var bind = connection.CreateCommand();
            bind.Transaction = transaction;
            bind.CommandText = """
                INSERT INTO MediaSourceBindings(GameId,Provider,ExternalProductId,Revision,ConfirmedAtUtc)
                VALUES($game,'Steam',$app,1,$now)
                ON CONFLICT(GameId,Provider) DO UPDATE SET ExternalProductId=excluded.ExternalProductId,
                    Revision=MediaSourceBindings.Revision+1,ConfirmedAtUtc=excluded.ConfirmedAtUtc;
                """;
            if (boundAppId is not null)
            {
                bind.CommandText += """

                    DELETE FROM GameMetadataMedia WHERE GameId=$game AND Source='Steam' AND IsManual=0 AND PinnedProvider IS NULL;
                    DELETE FROM GameMediaLinks WHERE GameId=$game AND Provider='Steam' AND GameCopyId IS NULL
                        AND ExternalProductId<>$app AND IsPinned=0;
                    """;
            }
            bind.Parameters.AddWithValue("$game", gameId);
            bind.Parameters.AddWithValue("$app", appId);
            bind.Parameters.AddWithValue("$now", nowText);
            changed += await bind.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var ensure = connection.CreateCommand())
        {
            ensure.Transaction = transaction;
            ensure.CommandText = "INSERT OR IGNORE INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES($game,0,$now);";
            ensure.Parameters.AddWithValue("$game", gameId);
            ensure.Parameters.AddWithValue("$now", nowText);
            await ensure.ExecuteNonQueryAsync(cancellationToken);
        }

        await GetAutomaticMetadataRulesAsync(connection, transaction, gameId, "Steam", cancellationToken);
        if (coverPath is not null)
        {
            changed += await UpsertSteamMetadataMediaAsync(
                connection, transaction, gameId, MetadataImageRole.Cover,
                coverPath, null, appId, nowText, scrim: MetadataImagePresentation.Standard.Scrim, cancellationToken);
        }

        if (backgroundPath is not null)
        {
            changed += await UpsertSteamMetadataMediaAsync(
                connection, transaction, gameId, MetadataImageRole.Background,
                backgroundPath, media.BackgroundSourceUrl, appId, nowText, scrim: 0.0, cancellationToken);
        }

        if (logoPath is not null)
        {
            changed += await UpsertSteamMetadataMediaAsync(
                connection, transaction, gameId, MetadataImageRole.Logo,
                logoPath, media.LogoSourceUrl, appId, nowText, scrim: MetadataImagePresentation.Standard.Scrim, cancellationToken);
        }

        if (changed > 0)
        {
            await using var revision = connection.CreateCommand();
            revision.Transaction = transaction;
            revision.CommandText = "UPDATE GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$now WHERE GameId=$game;";
            revision.Parameters.AddWithValue("$game", gameId);
            revision.Parameters.AddWithValue("$now", nowText);
            await revision.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return changed > 0;
    }

    private static async Task<int> UpsertSteamMetadataMediaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long gameId,
        MetadataImageRole role,
        string localPath,
        string? providerUrl,
        string appId,
        string nowText,
        double scrim,
        CancellationToken cancellationToken)
    {
        await using var save = connection.CreateCommand();
        save.Transaction = transaction;
        save.CommandText = """
            INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderId)
            VALUES($game,$role,$path,'Steam',$url,0,$now,0.5,0.5,1.0,$scrim,$provider)
            ON CONFLICT(GameId,Role) DO UPDATE SET
                LocalPath=excluded.LocalPath,
                Source=excluded.Source,
                ProviderUrl=excluded.ProviderUrl,
                IsManual=0,
                UpdatedAtUtc=excluded.UpdatedAtUtc,
                ProviderKey=NULL,
                ProviderId=excluded.ProviderId
            WHERE GameMetadataMedia.IsManual=0
                AND metadata_allows($role,COALESCE(GameMetadataMedia.ProviderKey,GameMetadataMedia.Source),
                    GameMetadataMedia.PinnedProvider,1,1)=1
                AND (GameMetadataMedia.PinnedProvider IS NULL OR GameMetadataMedia.ProviderId IS NULL
                    OR GameMetadataMedia.ProviderId=excluded.ProviderId)
                AND (GameMetadataMedia.LocalPath IS NOT excluded.LocalPath
                     OR GameMetadataMedia.Source<>'Steam'
                     OR (excluded.ProviderUrl IS NOT NULL AND GameMetadataMedia.ProviderUrl IS NOT excluded.ProviderUrl));
            """;
        save.Parameters.AddWithValue("$game", gameId);
        save.Parameters.AddWithValue("$role", role.ToString());
        save.Parameters.AddWithValue("$path", localPath);
        save.Parameters.AddWithValue("$url", (object?)providerUrl ?? DBNull.Value);
        save.Parameters.AddWithValue("$now", nowText);
        save.Parameters.AddWithValue("$scrim", scrim);
        save.Parameters.AddWithValue("$provider", appId);
        return await save.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordStoreMetadataImportAttemptAsync(long gameId, string store, string externalId,
        string? errorCategory, TimeSpan retryAfter, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await SaveStoreMetadataSyncStateAsync(connection, transaction, gameId, store, externalId,
            succeeded: false, errorCategory, retryAfter, DateTimeOffset.UtcNow, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task SaveStoreMetadataSyncStateAsync(SqliteConnection connection, SqliteTransaction transaction,
        long gameId, string store, string externalId, bool succeeded, string? errorCategory, TimeSpan retryAfter,
        DateTimeOffset attemptedAt, CancellationToken cancellationToken, string locale = "")
    {
        var attempted = attemptedAt.ToString("O", CultureInfo.InvariantCulture);
        var next = attemptedAt.Add(retryAfter).ToString("O", CultureInfo.InvariantCulture);
        await using var save = connection.CreateCommand();
        save.Transaction = transaction;
        save.CommandText = """
            INSERT INTO GameStoreMetadataSync(GameId,Store,ExternalId,LastAttemptAtUtc,NextAttemptAtUtc,LastSuccessAtUtc,LastErrorCategory)
            VALUES($game,$store,$external,$attempted,$next,$success,$error)
            ON CONFLICT(GameId,Store,ExternalId) DO UPDATE SET LastAttemptAtUtc=excluded.LastAttemptAtUtc,
                NextAttemptAtUtc=excluded.NextAttemptAtUtc,
                LastSuccessAtUtc=COALESCE(excluded.LastSuccessAtUtc,GameStoreMetadataSync.LastSuccessAtUtc),
                LastErrorCategory=excluded.LastErrorCategory;
            """;
        save.Parameters.AddWithValue("$game", gameId);
        save.Parameters.AddWithValue("$store", store);
        save.Parameters.AddWithValue("$external", externalId);
        save.Parameters.AddWithValue("$attempted", attempted);
        save.Parameters.AddWithValue("$next", next);
        save.Parameters.AddWithValue("$success", succeeded ? attempted : DBNull.Value);
        save.Parameters.AddWithValue("$error", succeeded ? DBNull.Value : (object?)errorCategory ?? "Unavailable");
        await save.ExecuteNonQueryAsync(cancellationToken);
        await using var language = connection.CreateCommand();
        language.Transaction = transaction;
        language.CommandText = "INSERT INTO Preferences(Key,Value) VALUES($key,$locale) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
        language.Parameters.AddWithValue("$key", $"metadata.locale.{store}.{gameId}.{externalId}");
        language.Parameters.AddWithValue("$locale", string.IsNullOrWhiteSpace(locale) ? Services.LocalizationService.CurrentCode : locale);
        await language.ExecuteNonQueryAsync(cancellationToken);
    }
}
