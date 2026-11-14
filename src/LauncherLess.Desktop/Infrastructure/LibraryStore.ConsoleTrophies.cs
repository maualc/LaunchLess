using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    // One local read for the console overview, scoped to the same account and latest
    // catalog as the progress cards. No per-game queries or provider network calls.
    public async Task<IReadOnlyList<ConsoleTrophyEntry>> GetConsoleTrophiesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = AchievementCommand(connection, null, """
            WITH Accounts AS MATERIALIZED (
                SELECT provider.Store AS Provider,(
                    SELECT a.Id FROM ProviderAccounts a
                    LEFT JOIN Preferences p ON p.Key='achievement.profile.' || provider.Store
                    WHERE a.Provider=provider.Store
                    ORDER BY CASE WHEN a.ExternalAccountId=p.Value THEN 0 WHEN a.IsActive=1 THEN 1 ELSE 2 END,a.Id DESC LIMIT 1
                ) AS AccountId FROM (SELECT DISTINCT Store FROM GameCopies WHERE Store IN ('Steam','Epic')) provider
            )
            SELECT copy.GameId,copy.Id,d.Id,copy.Store,d.ExternalId,d.LockedName,d.UnlockedName,
                   d.LockedDescription,d.UnlockedDescription,d.LockedIconUrl,d.UnlockedIconUrl,
                   d.IsSecret,d.RarityPercent,s.State,s.UnlockedAtUtc,d.Tier
            FROM GameCopies copy
            JOIN Accounts account ON account.Provider=copy.Store
            JOIN AchievementCatalogs catalog ON catalog.Id=(
                SELECT c.Id FROM AchievementCatalogCopies link
                JOIN AchievementCatalogs c ON c.Id=link.CatalogId
                WHERE link.GameCopyId=copy.Id AND c.Provider=copy.Store
                ORDER BY c.CatalogObservedAtUtc DESC LIMIT 1
            )
            JOIN AchievementDefinitions d ON d.CatalogId=catalog.Id AND d.IsActive=1
            LEFT JOIN AchievementPlayerStates s ON s.DefinitionId=d.Id AND s.ProviderAccountId=account.AccountId AND s.Mode='Default';
            """);
        var result = new List<ConsoleTrophyEntry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var state = reader.IsDBNull(13) ? AchievementState.Unknown : reader.GetString(13);
            var unlocked = state == AchievementState.Unlocked;
            var secret = reader.GetInt64(11) == 1;
            var concealed = secret && !unlocked;
            var icon = unlocked ? 10 : 9;
            var achievement = new GameAchievement(reader.GetString(4),
                concealed ? Services.LocalizationService.Translate("Logro oculto") : reader.GetString(unlocked ? 6 : 5),
                concealed ? Services.LocalizationService.Translate("Desbloquea este logro secreto.") : reader.GetString(unlocked ? 8 : 7),
                concealed || reader.IsDBNull(icon) ? null : reader.GetString(icon), unlocked,
                unlocked && !reader.IsDBNull(14) ? ParseDate(reader.GetString(14)) : null, secret,
                reader.GetString(3), state, Tier: reader.IsDBNull(15) ? null : reader.GetString(15), RarityPercent: reader.IsDBNull(12) ? null : reader.GetDouble(12));
            result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), achievement));
        }
        return result;
    }
}

public sealed record ConsoleTrophyEntry(long GameId, long CopyId, long DefinitionId, GameAchievement Achievement);
