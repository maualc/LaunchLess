using LauncherLess.Desktop.Models.Epic;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<EpicEnrichmentResult> ApplyEpicEnrichmentAsync(string externalAccount, IReadOnlyDictionary<string,long>? times,
        IReadOnlyList<EpicMediaUpdate> media, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var account = EpicCommand(connection, transaction, "SELECT Id FROM ProviderAccounts WHERE Provider='Epic' AND ExternalAccountId=$external AND IsActive=1;", ("$external", externalAccount));
        var accountValue = await account.ExecuteScalarAsync(ct);
        if (accountValue is null) throw new EpicApiException(EpicFailure.Authentication, "La cuenta de Epic cambió. Vuelve a sincronizar antes de actualizar sus horas.");
        var accountId = Convert.ToInt64(accountValue, CultureInfo.InvariantCulture);
        var copies = new List<(long Id,string Artifact)>();
        await using (var query = EpicCommand(connection, transaction, "SELECT c.Id,COALESCE(c.ArtifactId,c.ExternalId) FROM GameCopies c JOIN GameCopyOwnership o ON o.GameCopyId=c.Id WHERE o.AccountId=$account AND o.IsPresent=1 AND c.Store='Epic';", ("$account",accountId)))
        {
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) copies.Add((reader.GetInt64(0),reader.GetString(1)));
        }
        var updated = 0; var images = 0; var pending = times is null ? 1 : 0; var unavailable = 0; var now = UtcNow();
        foreach (var copy in copies)
        {
            if (times is not null && times.TryGetValue(copy.Artifact, out var seconds))
            {
                await using var counter = EpicCommand(connection, transaction, """
                    UPDATE GameCopyOwnership SET PlaytimeSeconds=$seconds,PlaytimeObservedAtUtc=$now WHERE AccountId=$account AND GameCopyId=$copy;
                    UPDATE GameCopies SET PlaytimeSeconds=$seconds,PlaytimeObservedAtUtc=$now,PlaytimeState='Available' WHERE Id=$copy;
                    """, ("$seconds",Math.Max(0,seconds)),("$now",now),("$account",accountId),("$copy",copy.Id));
                await counter.ExecuteNonQueryAsync(ct); updated++;
            }
            else
            {
                unavailable++;
                await using var stale = EpicCommand(connection, transaction, "UPDATE GameCopies SET PlaytimeState=CASE WHEN PlaytimeObservedAtUtc IS NULL THEN 'Unknown' ELSE 'Stale' END WHERE Id=$copy;",("$copy",copy.Id));
                await stale.ExecuteNonQueryAsync(ct);
            }
        }
        foreach (var item in media)
        {
            await using var command = EpicCommand(connection, transaction, """
                UPDATE GameCopies SET CoverUrl=COALESCE($coverUrl,CoverUrl),BackgroundUrl=COALESCE($backgroundUrl,BackgroundUrl),
                   CoverCachePath=COALESCE($cover,CoverCachePath),BackgroundCachePath=COALESCE($background,BackgroundCachePath)
                WHERE Store='Epic' AND ProviderNamespace=$namespace AND CatalogItemId=$catalog AND ArtifactId=$artifact
                  AND EXISTS(SELECT 1 FROM GameCopyOwnership o WHERE o.AccountId=$account AND o.GameCopyId=GameCopies.Id AND o.IsPresent=1);
                """,("$coverUrl",item.CoverUrl),("$backgroundUrl",item.BackgroundUrl),("$cover",item.CoverPath),("$background",item.BackgroundPath),
                ("$namespace",item.Item.Namespace),("$catalog",item.Item.CatalogItemId),("$artifact",item.Item.AppName),("$account",accountId));
            await command.ExecuteNonQueryAsync(ct);
            if (item.CoverPath is not null || item.BackgroundPath is not null) images++;
            if (item.CoverPath is null) pending++;
            if (item.BackgroundPath is null) pending++;
        }
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return new EpicEnrichmentResult(updated,images,pending,unavailable);
    }
}
