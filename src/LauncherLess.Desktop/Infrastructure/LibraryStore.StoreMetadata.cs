using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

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

    public async Task<bool> SaveSteamStoreMetadataAsync(long gameId, SteamStoreMetadata metadata, CancellationToken cancellationToken = default)
    {
        var appId = metadata.AppId.ToString(CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        var nowText = now.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT COUNT(*) FROM GameCopies WHERE GameId=$game AND Store='Steam' AND ExternalId=$external;";
            exists.Parameters.AddWithValue("$game", gameId);
            exists.Parameters.AddWithValue("$external", appId);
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

        var changedFields = 0;
        foreach (var (field, value) in metadata.Fields)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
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
                    ProviderId=excluded.ProviderId,ObservedAtUtc=excluded.ObservedAtUtc,IsManualOverride=0
                WHERE GameMetadataFields.IsManualOverride=0
                    AND (GameMetadataFields.Value IS NOT excluded.Value OR GameMetadataFields.Source<>'Steam'
                         OR GameMetadataFields.ProviderId IS NOT excluded.ProviderId);
                """;
            save.Parameters.AddWithValue("$game", gameId);
            save.Parameters.AddWithValue("$field", field.ToString());
            save.Parameters.AddWithValue("$value", normalized);
            save.Parameters.AddWithValue("$provider", appId);
            save.Parameters.AddWithValue("$observed", nowText);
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
