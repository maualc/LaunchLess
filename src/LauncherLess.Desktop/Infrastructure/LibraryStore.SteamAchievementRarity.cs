using System.Globalization;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<(long CatalogId, uint AppId)>> GetSteamCatalogsMissingRarityAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            SELECT catalog.Id,catalog.ScopeId FROM AchievementCatalogs catalog
            WHERE catalog.Provider='Steam'
              AND EXISTS(SELECT 1 FROM AchievementCatalogCopies link WHERE link.CatalogId=catalog.Id)
              AND EXISTS(SELECT 1 FROM AchievementDefinitions d WHERE d.CatalogId=catalog.Id AND d.IsActive=1 AND d.RarityPercent IS NULL)
            ORDER BY catalog.Id;
            """);
        var targets = new List<(long, uint)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (uint.TryParse(reader.GetString(1), NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                targets.Add((reader.GetInt64(0), appId));
        return targets;
    }

    // Global rarity is public catalog metadata. Updating it must not touch player
    // states, account selection, unlock dates or synchronization freshness.
    public async Task<int> FillSteamAchievementRarityAsync(long catalogId, IReadOnlyDictionary<string, double> percentages,
        CancellationToken ct = default)
    {
        if (percentages.Count == 0) return 0;
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        var updated = 0;
        foreach (var (externalId, percent) in percentages)
        {
            if (percent is not (>= 0 and <= 100)) continue;
            await using var command = AchievementCommand(connection, transaction, """
                UPDATE AchievementDefinitions SET RarityPercent=$percent
                WHERE CatalogId=$catalog AND ExternalId=$external AND IsActive=1 AND RarityPercent IS NULL
                  AND EXISTS(SELECT 1 FROM AchievementCatalogs catalog WHERE catalog.Id=$catalog AND catalog.Provider='Steam');
                """, ("$percent", percent), ("$catalog", catalogId), ("$external", externalId));
            updated += await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return updated;
    }
}
