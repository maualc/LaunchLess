using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace LauncherLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private sealed record ProfileHealthSnapshot(
        int InstalledGames,
        int FavoriteGames,
        int PlayedGames,
        int CollectionsCount,
        int CapturesCount,
        long LongestSessionSeconds,
        long AverageSessionSeconds,
        int ActivePlayDaysLastYear,
        int CurrentStreakDays,
        int BestStreakDays);

    private sealed record ProfileAchievementSnapshot(
        IReadOnlyList<ProfileAchievementGameSummary> TopGames,
        IReadOnlyList<ProfileAchievementGameSummary> ClosestToCompletion,
        IReadOnlyList<ProfileAchievementGameSummary> CompletedGames,
        int GamesWithAchievementsCount,
        double AverageCompletion);

    private sealed record ProfileTrophyCounts(
        int GoldUnlocked, int GoldTotal,
        int SilverUnlocked, int SilverTotal,
        int BronzeUnlocked, int BronzeTotal);

    private static async Task<IReadOnlyList<ProfilePlaytimeGame>> GetMostPlayedOverallAsync(
        SqliteConnection connection,
        string profileId,
        bool scoped,
        IReadOnlyDictionary<long, LocalGameActivity> localActivity,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = RankedQuery + """

            WHERE Playtime > 0
              AND COALESCE(personal.IsHidden, g.IsHidden) = 0
              AND (NOT EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id)
                   OR EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0))
              AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
            ORDER BY Playtime DESC, LastPlayed DESC, g.Title COLLATE NOCASE
            LIMIT 8;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
        var games = await ReadGamesAsync(command, cancellationToken);
        if (games.Count == 0) return [];
        var maxSeconds = Math.Max(1L, games[0].PlaytimeSeconds);
        var result = new List<ProfilePlaytimeGame>(games.Count);
        for (var index = 0; index < games.Count; index++)
        {
            var game = games[index];
            localActivity.TryGetValue(game.Id, out var local);
            var storeSeconds = game.Copies.Where(copy => !copy.IsRetired).Sum(copy => Math.Max(0L, copy.PlaytimeSeconds));
            var barRatio = Math.Clamp((double)game.PlaytimeSeconds / maxSeconds, 0.04d, 1d);
            result.Add(new ProfilePlaytimeGame(
                index + 1,
                game,
                game.PlaytimeSeconds,
                local?.TrackedSeconds ?? 0L,
                storeSeconds,
                local?.SessionCount ?? 0,
                barRatio));
        }
        return result;
    }

    private static async Task<IReadOnlyList<Game>> GetRecentlyPlayedOverallAsync(
        SqliteConnection connection,
        string profileId,
        bool scoped,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = RankedQuery + """

            WHERE LastPlayed IS NOT NULL
              AND COALESCE(personal.IsHidden, g.IsHidden) = 0
              AND (NOT EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id)
                   OR EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0))
              AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
            ORDER BY LastPlayed DESC, Playtime DESC, g.Title COLLATE NOCASE
            LIMIT 6;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
        return await ReadGamesAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyDictionary<long, Game>> ReadGamesByIdsAsync(
        SqliteConnection connection,
        string profileId,
        IReadOnlyCollection<long> gameIds,
        CancellationToken cancellationToken)
    {
        if (gameIds.Count == 0) return new Dictionary<long, Game>();
        var distinct = gameIds.Distinct().ToArray();
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$profile", profileId);
        var placeholders = new List<string>(distinct.Length);
        for (var i = 0; i < distinct.Length; i++)
        {
            var param = $"$gid{i}";
            placeholders.Add(param);
            command.Parameters.AddWithValue(param, distinct[i]);
        }
        command.CommandText = RankedQuery + $"\nWHERE g.Id IN ({string.Join(",", placeholders)});";
        var games = await ReadGamesAsync(command, cancellationToken);
        return games.ToDictionary(game => game.Id);
    }

    private static async Task<ProfileAchievementSnapshot> GetAchievementGameSummariesAsync(
        SqliteConnection connection,
        string profileId,
        bool scoped,
        CancellationToken cancellationToken)
    {
        var copyScope = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId)" : "";
        var retroScope = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=COALESCE(binding.GameId,boundCopy.GameId))" : "";

        await using var command = AchievementCommand(connection, null, $"""
            WITH ActiveAccounts AS (
                SELECT account.Id, account.Provider
                FROM ProviderAccounts account
                WHERE account.ExternalAccountId = COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                    (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
            ),
            CopyGameProgress AS (
                SELECT copy.GameId AS GameId,
                       catalog.Provider AS Provider,
                       COUNT(DISTINCT definition.Id) AS TotalCount,
                       COUNT(DISTINCT CASE WHEN state.State='Unlocked' THEN definition.Id END) AS UnlockedCount,
                       MAX(CASE WHEN state.State='Unlocked' THEN state.UnlockedAtUtc END) AS LastUnlockedAtUtc
                FROM GameCopies copy
                JOIN AchievementCatalogCopies link ON link.GameCopyId=copy.Id
                JOIN AchievementCatalogs catalog ON catalog.Id=link.CatalogId
                JOIN ActiveAccounts account ON account.Provider=catalog.Provider
                JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id
                     AND sync.Mode='Default' AND sync.ProgressReadState='Current'
                JOIN AchievementDefinitions definition ON definition.CatalogId=catalog.Id AND definition.IsActive=1
                LEFT JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id
                     AND state.ProviderAccountId=account.Id AND state.Mode='Default'
                WHERE copy.IsRetired=0 {copyScope}
                GROUP BY copy.GameId, catalog.Provider
            ),
            RetroGameProgress AS (
                SELECT COALESCE(binding.GameId, boundCopy.GameId) AS GameId,
                       catalog.Provider AS Provider,
                       COUNT(DISTINCT definition.Id) AS TotalCount,
                       COUNT(DISTINCT CASE WHEN state.State='Unlocked' THEN definition.Id END) AS UnlockedCount,
                       MAX(CASE WHEN state.State='Unlocked' THEN state.UnlockedAtUtc END) AS LastUnlockedAtUtc
                FROM AchievementCatalogTitles catalogTitle
                JOIN AchievementCatalogs catalog ON catalog.Id=catalogTitle.CatalogId AND catalog.Provider='RetroAchievements'
                JOIN AchievementTitles title ON title.Id=catalogTitle.TitleId
                JOIN AchievementTitleBindings binding ON binding.TitleId=title.Id
                LEFT JOIN GameCopies boundCopy ON boundCopy.Id=binding.GameCopyId
                JOIN ActiveAccounts account ON account.Provider=catalog.Provider
                JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id
                     AND sync.Mode IN ('Softcore','Hardcore') AND sync.ProgressReadState='Current'
                JOIN AchievementDefinitions definition ON definition.CatalogId=catalog.Id AND definition.IsActive=1
                LEFT JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id
                     AND state.ProviderAccountId=account.Id AND state.Mode=sync.Mode
                WHERE catalogTitle.SetRole='Main' AND catalogTitle.IsOfficial=1
                  AND COALESCE(binding.GameId, boundCopy.GameId) IS NOT NULL {retroScope}
                GROUP BY COALESCE(binding.GameId, boundCopy.GameId), catalog.Provider
            ),
            Combined AS (
                SELECT GameId, Provider, TotalCount, UnlockedCount, LastUnlockedAtUtc FROM CopyGameProgress
                UNION ALL
                SELECT GameId, Provider, TotalCount, UnlockedCount, LastUnlockedAtUtc FROM RetroGameProgress
            )
            SELECT GameId, Provider, MAX(TotalCount) AS TotalCount, MAX(UnlockedCount) AS UnlockedCount, MAX(LastUnlockedAtUtc)
            FROM Combined
            WHERE TotalCount > 0 AND UnlockedCount > 0
            GROUP BY GameId, Provider;
            """);

        var rawRows = new List<(long GameId, string Provider, int Total, int Unlocked, DateTimeOffset? LastUnlocked)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var gameId = reader.GetInt64(0);
                var provider = reader.GetString(1);
                var total = reader.GetInt32(2);
                var unlocked = Math.Min(total, reader.GetInt32(3));
                var last = ParseDate(reader.IsDBNull(4) ? null : reader.GetString(4));
                rawRows.Add((gameId, provider, total, unlocked, last));
            }
        }

        if (rawRows.Count == 0)
            return new ProfileAchievementSnapshot([], [], [], 0, 0d);

        // Deduplicate by GameId keeping the provider entry with highest unlocked count / completion
        var perGame = rawRows
            .GroupBy(row => row.GameId)
            .Select(group => group
                .OrderByDescending(row => row.Unlocked)
                .ThenByDescending(row => (double)row.Unlocked / Math.Max(1, row.Total))
                .First())
            .ToArray();

        var gamesWithAchievements = perGame.Length;
        var averageCompletion = perGame.Average(row => Math.Clamp((double)row.Unlocked / Math.Max(1, row.Total), 0d, 1d));

        var topRaw = perGame
            .OrderByDescending(row => row.Unlocked)
            .ThenByDescending(row => (double)row.Unlocked / Math.Max(1, row.Total))
            .ThenByDescending(row => row.LastUnlocked ?? DateTimeOffset.MinValue)
            .Take(7)
            .ToArray();

        var closestRaw = perGame
            .Where(row => row.Unlocked > 0 && row.Unlocked < row.Total)
            .OrderByDescending(row => (double)row.Unlocked / Math.Max(1, row.Total))
            .ThenByDescending(row => row.Unlocked)
            .ThenByDescending(row => row.LastUnlocked ?? DateTimeOffset.MinValue)
            .Take(7)
            .ToArray();

        var completedRaw = perGame
            .Where(row => row.Total > 0 && row.Unlocked >= row.Total)
            .OrderByDescending(row => row.Total)
            .ThenByDescending(row => row.LastUnlocked ?? DateTimeOffset.MinValue)
            .Take(7)
            .ToArray();

        var neededIds = topRaw.Select(r => r.GameId)
            .Concat(closestRaw.Select(r => r.GameId))
            .Concat(completedRaw.Select(r => r.GameId))
            .Distinct()
            .ToArray();

        var gamesById = await ReadGamesByIdsAsync(connection, profileId, neededIds, cancellationToken);

        static IReadOnlyList<ProfileAchievementGameSummary> Materialize(
            IEnumerable<(long GameId, string Provider, int Total, int Unlocked, DateTimeOffset? LastUnlocked)> items,
            IReadOnlyDictionary<long, Game> lookup) =>
            items.Where(item => lookup.ContainsKey(item.GameId))
                .Select(item => new ProfileAchievementGameSummary(lookup[item.GameId], item.Provider, item.Unlocked, item.Total, item.LastUnlocked))
                .ToArray();

        return new ProfileAchievementSnapshot(
            Materialize(topRaw, gamesById),
            Materialize(closestRaw, gamesById),
            Materialize(completedRaw, gamesById),
            gamesWithAchievements,
            averageCompletion);
    }

    private static async Task<IReadOnlyList<AchievementRecentUnlock>> GetRarestAchievementUnlocksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        bool scoped = false)
    {
        var scopeFilter = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId)" : "";
        await using var command = AchievementCommand(connection, null, $"""
            SELECT game.Id, game.Title, definition.UnlockedName, catalog.Provider,
                   COALESCE(MAX(state.UnlockedAtUtc), MAX(state.ObservedAtUtc)),
                   definition.UnlockedIconUrl, definition.RarityPercent
            FROM AchievementPlayerStates state
            JOIN AchievementDefinitions definition ON definition.Id=state.DefinitionId AND definition.IsActive=1
            JOIN AchievementCatalogs catalog ON catalog.Id=definition.CatalogId
            JOIN ProviderAccounts account ON account.Id=state.ProviderAccountId
            JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id
                 AND sync.Mode='Default' AND sync.ProgressReadState='Current'
            JOIN AchievementCatalogCopies link ON link.CatalogId=catalog.Id
            JOIN GameCopies copy ON copy.Id=link.GameCopyId AND copy.IsRetired=0
            JOIN Games game ON game.Id=copy.GameId
            WHERE state.State='Unlocked' AND state.Mode='Default'
              AND definition.RarityPercent IS NOT NULL AND definition.RarityPercent > 0 AND definition.RarityPercent <= 100
              {scopeFilter}
              AND account.ExternalAccountId=COALESCE(
                (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
            GROUP BY account.Id, catalog.Id, definition.Id, game.Id
            ORDER BY definition.RarityPercent ASC, COALESCE(MAX(state.UnlockedAtUtc), MAX(state.ObservedAtUtc)) DESC
            LIMIT 6;
            """);
        var result = new List<AchievementRecentUnlock>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var date = ParseDate(reader.IsDBNull(4) ? null : reader.GetString(4)) ?? DateTimeOffset.UtcNow;
            result.Add(new AchievementRecentUnlock(
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                date,
                reader.GetInt64(0),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetDouble(6)));
        }
        return result;
    }

    private static async Task<ProfileTrophyCounts> GetAchievementTrophyCountsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        bool scoped = false)
    {
        var copyScope = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=copy.GameId)" : "";
        var retroScope = scoped ? "AND EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=COALESCE(binding.GameId,boundCopy.GameId))" : "";
        await using var command = AchievementCommand(connection, null, $"""
            WITH ActiveAccounts AS (
                SELECT account.Id, account.Provider
                FROM ProviderAccounts account
                WHERE account.ExternalAccountId=COALESCE(
                    (SELECT Value FROM Preferences WHERE Key='achievement.profile.'||account.Provider),
                    (SELECT active.ExternalAccountId FROM ProviderAccounts active WHERE active.Provider=account.Provider AND active.IsActive=1 LIMIT 1))
            ),
            ScopedDefinitions AS (
                SELECT definition.Id AS DefinitionId,
                       catalog.Provider AS Provider,
                       definition.Tier AS Tier,
                       definition.RarityPercent AS RarityPercent,
                       MAX(CASE WHEN state.State='Unlocked' THEN 1 ELSE 0 END) AS IsUnlocked
                FROM GameCopies copy
                JOIN AchievementCatalogCopies link ON link.GameCopyId=copy.Id
                JOIN AchievementCatalogs catalog ON catalog.Id=link.CatalogId
                JOIN ActiveAccounts account ON account.Provider=catalog.Provider
                JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id
                     AND sync.Mode='Default' AND sync.ProgressReadState='Current'
                JOIN AchievementDefinitions definition ON definition.CatalogId=catalog.Id AND definition.IsActive=1
                LEFT JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id
                     AND state.ProviderAccountId=account.Id AND state.Mode='Default'
                WHERE copy.IsRetired=0 {copyScope}
                GROUP BY definition.Id
                UNION ALL
                SELECT definition.Id AS DefinitionId,
                       catalog.Provider AS Provider,
                       definition.Tier AS Tier,
                       definition.RarityPercent AS RarityPercent,
                       MAX(CASE WHEN state.State='Unlocked' THEN 1 ELSE 0 END) AS IsUnlocked
                FROM AchievementCatalogTitles catalogTitle
                JOIN AchievementCatalogs catalog ON catalog.Id=catalogTitle.CatalogId AND catalog.Provider='RetroAchievements'
                JOIN AchievementTitles title ON title.Id=catalogTitle.TitleId
                JOIN AchievementTitleBindings binding ON binding.TitleId=title.Id
                LEFT JOIN GameCopies boundCopy ON boundCopy.Id=binding.GameCopyId
                JOIN ActiveAccounts account ON account.Provider=catalog.Provider
                JOIN AchievementSyncStates sync ON sync.ProviderAccountId=account.Id AND sync.CatalogId=catalog.Id
                     AND sync.Mode IN ('Softcore','Hardcore') AND sync.ProgressReadState='Current'
                JOIN AchievementDefinitions definition ON definition.CatalogId=catalog.Id AND definition.IsActive=1
                LEFT JOIN AchievementPlayerStates state ON state.DefinitionId=definition.Id
                     AND state.ProviderAccountId=account.Id AND state.Mode=sync.Mode
                WHERE catalogTitle.SetRole='Main' AND catalogTitle.IsOfficial=1
                  AND COALESCE(binding.GameId, boundCopy.GameId) IS NOT NULL {retroScope}
                GROUP BY definition.Id
            ),
            DistinctDefinitions AS (
                SELECT DefinitionId,
                       MAX(Provider) AS Provider,
                       MAX(Tier) AS Tier,
                       MAX(RarityPercent) AS RarityPercent,
                       MAX(IsUnlocked) AS IsUnlocked
                FROM ScopedDefinitions
                GROUP BY DefinitionId
            ),
            Graded AS (
                SELECT IsUnlocked,
                       CASE
                           WHEN Provider='Epic' AND LOWER(TRIM(COALESCE(Tier,'')))='gold' THEN 'Gold'
                           WHEN Provider='Epic' AND LOWER(TRIM(COALESCE(Tier,'')))='silver' THEN 'Silver'
                           WHEN Provider='Epic' AND LOWER(TRIM(COALESCE(Tier,'')))='bronze' THEN 'Bronze'
                           WHEN RarityPercent >= 0 AND RarityPercent < 5 THEN 'Gold'
                           WHEN RarityPercent >= 5 AND RarityPercent < 25 THEN 'Silver'
                           WHEN RarityPercent >= 25 AND RarityPercent <= 100 THEN 'Bronze'
                           ELSE ''
                       END AS Grade
                FROM DistinctDefinitions
            )
            SELECT
                COALESCE(SUM(CASE WHEN Grade='Gold' AND IsUnlocked=1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Grade='Gold' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Grade='Silver' AND IsUnlocked=1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Grade='Silver' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Grade='Bronze' AND IsUnlocked=1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Grade='Bronze' THEN 1 ELSE 0 END), 0)
            FROM Graded;
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new ProfileTrophyCounts(0, 0, 0, 0, 0, 0);
        return new ProfileTrophyCounts(
            reader.GetInt32(0), reader.GetInt32(1),
            reader.GetInt32(2), reader.GetInt32(3),
            reader.GetInt32(4), reader.GetInt32(5));
    }

    private static async Task<IReadOnlyList<ProfileStoreBreakdown>> GetStoreBreakdownAsync(
        SqliteConnection connection,
        string profileId,
        bool scoped,
        int gamesTotal,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH StoreRows AS (
                SELECT c.Store AS Store,
                       c.GameId AS GameId,
                       COALESCE(c.PlaytimeSeconds, 0) AS PlaytimeSeconds,
                       CASE WHEN c.InstallState='Installed' THEN 1 ELSE 0 END AS IsInstalled
                FROM GameCopies c
                JOIN Games g ON g.Id=c.GameId
                LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
                WHERE c.IsRetired=0 AND COALESCE(personal.IsHidden, g.IsHidden)=0
                  AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
                UNION ALL
                SELECT 'Equipo' AS Store,
                       g.Id AS GameId,
                       0 AS PlaytimeSeconds,
                       0 AS IsInstalled
                FROM Games g
                LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
                WHERE COALESCE(personal.IsHidden, g.IsHidden)=0
                  AND NOT EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id)
                  AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
            )
            SELECT Store,
                   COUNT(DISTINCT GameId) AS GameCount,
                   COALESCE(SUM(PlaytimeSeconds), 0) AS TotalPlaytime,
                   COUNT(DISTINCT CASE WHEN IsInstalled=1 THEN GameId END) AS InstalledCount
            FROM StoreRows
            GROUP BY Store
            ORDER BY GameCount DESC, TotalPlaytime DESC, Store COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);

        var rows = new List<(string Store, int Count, long Playtime, int Installed)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3)));
        }

        if (rows.Count == 0) return [];
        var maxCount = Math.Max(1, rows.Max(row => row.Count));
        var denominator = Math.Max(1, gamesTotal);
        return rows.Take(8)
            .Select(row => new ProfileStoreBreakdown(
                row.Store,
                row.Count,
                row.Playtime,
                row.Installed,
                Math.Clamp((double)row.Count / maxCount, 0.05d, 1d),
                Math.Clamp((double)row.Count * 100d / denominator, 0d, 100d)))
            .ToArray();
    }

    private static async Task<(IReadOnlyList<ProfileTagStat> Items, bool FromTags)> GetTopGenresAsync(
        SqliteConnection connection,
        string profileId,
        bool scoped,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, (string Display, int Count)>(StringComparer.OrdinalIgnoreCase);

        await using (var genreCommand = connection.CreateCommand())
        {
            genreCommand.CommandText = """
                SELECT f.Value
                FROM GameMetadataFields f
                JOIN Games g ON g.Id=f.GameId
                LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
                WHERE f.Field='Genres' AND f.Value IS NOT NULL AND TRIM(f.Value)<>''
                  AND COALESCE(personal.IsHidden, g.IsHidden)=0
                  AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id));
                """;
            genreCommand.Parameters.AddWithValue("$profile", profileId);
            genreCommand.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
            await using var reader = await genreCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                AccumulateTokens(reader.GetString(0), counts);
        }

        var fromTags = false;
        if (counts.Count == 0)
        {
            fromTags = true;
            await using var tagCommand = connection.CreateCommand();
            tagCommand.CommandText = """
                SELECT COALESCE(personal.Tags, g.Tags)
                FROM Games g
                LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
                WHERE COALESCE(personal.IsHidden, g.IsHidden)=0
                  AND TRIM(COALESCE(personal.Tags, g.Tags, ''))<>''
                  AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id));
                """;
            tagCommand.Parameters.AddWithValue("$profile", profileId);
            tagCommand.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
            await using var reader = await tagCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                AccumulateTokens(reader.GetString(0), counts);
        }

        if (counts.Count == 0) return ([], false);

        var ordered = counts.Values
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Display, StringComparer.CurrentCultureIgnoreCase)
            .Take(8)
            .ToArray();
        var max = Math.Max(1, ordered[0].Count);
        var items = ordered
            .Select(item => new ProfileTagStat(item.Display, item.Count, Math.Clamp((double)item.Count / max, 0.08d, 1d)))
            .ToArray();
        return (items, fromTags);

        static void AccumulateTokens(string raw, Dictionary<string, (string Display, int Count)> target)
        {
            var seenInGame = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in ExtractTokens(raw))
            {
                var cleaned = token.Trim().Trim('"', '\'', '[', ']').Trim();
                if (cleaned.Length == 0 || !seenInGame.Add(cleaned)) continue;
                if (target.TryGetValue(cleaned, out var current))
                    target[cleaned] = (current.Display, current.Count + 1);
                else
                    target[cleaned] = (cleaned, 1);
            }
        }

        static IEnumerable<string> ExtractTokens(string raw)
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith('['))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<string[]>(trimmed);
                    if (parsed is { Length: > 0 })
                        return parsed.Where(item => !string.IsNullOrWhiteSpace(item));
                }
                catch (JsonException)
                {
                    // Fall back to delimiter splitting for malformed bracketed strings.
                }
            }

            return trimmed.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }

    private static async Task<ProfileHealthSnapshot> GetLibraryHealthAndHabitsAsync(
        SqliteConnection connection,
        string profileId,
        bool scoped,
        CancellationToken cancellationToken)
    {
        int installed, favorites, played, collections, captures;
        long longestSession, avgSession;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM Games g
                     LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
                     WHERE COALESCE(personal.IsHidden, g.IsHidden)=0
                       AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
                       AND EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0 AND c.InstallState='Installed')),
                    (SELECT COUNT(*) FROM Games g
                     LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
                     WHERE COALESCE(personal.IsHidden, g.IsHidden)=0 AND COALESCE(personal.IsFavorite, g.IsFavorite)=1
                       AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))),
                    (SELECT COUNT(*) FROM Games g
                     LEFT JOIN ProfileGameState personal ON personal.GameId=g.Id AND personal.ProfileId=$profile
                     WHERE COALESCE(personal.IsHidden, g.IsHidden)=0
                       AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=g.Id))
                       AND (EXISTS(SELECT 1 FROM GameCopies c WHERE c.GameId=g.Id AND c.IsRetired=0 AND c.PlaytimeSeconds > 0)
                            OR EXISTS(SELECT 1 FROM PlaySessions s WHERE s.GameId=g.Id AND s.ProfileId=$profile
                                      AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds > 0))),
                    (SELECT COUNT(*) FROM ProfileCollections WHERE ProfileId=$profile),
                    (SELECT COUNT(*) FROM MediaAssets WHERE Kind IN ('PersonalScreenshot','PersonalClip') AND Availability='LocalReady'),
                    COALESCE((SELECT MAX(s.DurationSeconds) FROM PlaySessions s
                              WHERE s.ProfileId=$profile AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds > 0
                                AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=s.GameId))), 0),
                    COALESCE((SELECT CAST(ROUND(AVG(s.DurationSeconds)) AS INTEGER) FROM PlaySessions s
                              WHERE s.ProfileId=$profile AND s.State IN ('Running','Finished','Interrupted') AND s.DurationSeconds > 0
                                AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=s.GameId))), 0);
                """;
            command.Parameters.AddWithValue("$profile", profileId);
            command.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            installed = reader.GetInt32(0);
            favorites = reader.GetInt32(1);
            played = reader.GetInt32(2);
            collections = reader.GetInt32(3);
            captures = reader.GetInt32(4);
            longestSession = reader.GetInt64(5);
            avgSession = reader.GetInt64(6);
        }

        // Compute active play days in last 365 days & current/best daily streaks
        var sessionDates = new SortedSet<DateOnly>();
        await using (var datesCommand = connection.CreateCommand())
        {
            datesCommand.CommandText = """
                SELECT StartedAtUtc FROM PlaySessions
                WHERE ProfileId=$profile AND State IN ('Running','Finished','Interrupted') AND DurationSeconds > 0
                  AND ($scopeEnabled=0 OR EXISTS(SELECT 1 FROM ProfileScope scope WHERE scope.Id=PlaySessions.GameId));
                """;
            datesCommand.Parameters.AddWithValue("$profile", profileId);
            datesCommand.Parameters.AddWithValue("$scopeEnabled", scoped ? 1 : 0);
            await using var reader = await datesCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var parsed = ParseDate(reader.IsDBNull(0) ? null : reader.GetString(0));
                if (parsed is not null)
                    sessionDates.Add(DateOnly.FromDateTime(parsed.Value.ToLocalTime().Date));
            }
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var yearCutoff = today.AddDays(-365);
        var activeDaysLastYear = sessionDates.Count(date => date >= yearCutoff);

        var bestStreak = 0;
        var currentRun = 0;
        DateOnly? previous = null;
        foreach (var day in sessionDates)
        {
            if (previous is not null && day == previous.Value.AddDays(1)) currentRun++;
            else currentRun = 1;
            if (currentRun > bestStreak) bestStreak = currentRun;
            previous = day;
        }

        var currentStreak = 0;
        if (sessionDates.Count > 0)
        {
            var anchor = sessionDates.Contains(today) ? today
                : sessionDates.Contains(today.AddDays(-1)) ? today.AddDays(-1)
                : (DateOnly?)null;
            while (anchor is not null && sessionDates.Contains(anchor.Value))
            {
                currentStreak++;
                anchor = anchor.Value.AddDays(-1);
            }
        }

        return new ProfileHealthSnapshot(
            installed, favorites, played, collections, captures,
            longestSession, avgSession, activeDaysLastYear, currentStreak, bestStreak);
    }
}
