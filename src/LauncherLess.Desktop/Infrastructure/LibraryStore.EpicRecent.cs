using LauncherLess.Desktop.Services.Epic;
using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<int> ApplyEpicRecentGamesAsync(string externalAccountId, IReadOnlyList<EpicRecentGame> recentGames, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(externalAccountId) || recentGames.Count == 0) return 0;
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var account = EpicCommand(connection, transaction,
            "SELECT Id FROM ProviderAccounts WHERE Provider='Epic' AND ExternalAccountId=$external AND IsActive=1;", ("$external", externalAccountId));
        var accountValue = await account.ExecuteScalarAsync(ct);
        if (accountValue is null) return 0;
        var accountId = Convert.ToInt64(accountValue, CultureInfo.InvariantCulture);
        var updated = 0;
        foreach (var recent in recentGames)
        {
            ct.ThrowIfCancellationRequested();
            var playedAt = recent.LastPlayedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            long? copyId = null;
            string? currentPlayedAt = null;
            await using (var find = EpicCommand(connection, transaction, """
                SELECT c.Id,o.LastPlayedAtUtc FROM GameCopies c
                JOIN GameCopyOwnership o ON o.GameCopyId=c.Id AND o.AccountId=$account AND o.IsPresent=1
                WHERE c.Store='Epic' AND c.ProviderNamespace=$namespace AND c.CatalogItemId=$catalog AND c.ArtifactId=$app
                LIMIT 2;
                """, ("$account", accountId), ("$namespace", recent.Namespace), ("$catalog", recent.CatalogItemId), ("$app", recent.AppName)))
            {
                await using var reader = await find.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct)) { copyId = reader.GetInt64(0); currentPlayedAt = reader.IsDBNull(1) ? null : reader.GetString(1); }
                if (await reader.ReadAsync(ct)) copyId = null;
            }
            if (copyId is null) continue;
            if (currentPlayedAt is not null && string.CompareOrdinal(currentPlayedAt, playedAt) >= 0) continue;

            await using var save = EpicCommand(connection, transaction, """
                UPDATE GameCopyOwnership
                SET LastPlayedAtUtc=CASE WHEN LastPlayedAtUtc IS NULL OR LastPlayedAtUtc<$played THEN $played ELSE LastPlayedAtUtc END
                WHERE AccountId=$account AND GameCopyId=$copy;
                UPDATE GameCopies
                SET LastPlayedAtUtc=(SELECT LastPlayedAtUtc FROM GameCopyOwnership WHERE AccountId=$account AND GameCopyId=$copy)
                WHERE Id=$copy;
                """, ("$played", playedAt), ("$account", accountId), ("$copy", copyId.Value));
            await save.ExecuteNonQueryAsync(ct);
            updated++;
        }
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return updated;
    }
}
