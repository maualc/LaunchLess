using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using System.Collections.Concurrent;
using System.Globalization;

namespace LauncherLess.Desktop.Services;

public sealed class SteamIntegrationService(LibraryStore store, SteamWebApiClient api)
{
    private const int MetadataImportBatchSize = 8;
    private readonly ConcurrentDictionary<(long GameId, uint AppId), SemaphoreSlim> _metadataLocks = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gameMatchLocks = new();

    public Task<IReadOnlyList<SteamOwnedGame>> ReadApiLibraryAsync(string apiKey, string steamId, CancellationToken ct) =>
        api.GetOwnedGamesAsync(apiKey, steamId, ct);

    public Task<uint?> FindExactAppIdByTitleAsync(string title, CancellationToken cancellationToken = default) =>
        api.FindExactAppIdByTitleAsync(title, cancellationToken);

    public Task<SteamStoreMetadata?> GetStoreMetadataAsync(uint appId, CancellationToken cancellationToken = default) =>
        api.GetStoreMetadataAsync(appId, cancellationToken);

    public async Task<SteamSyncReport> SyncLibraryAsync(
        string apiKey,
        string steamId,
        CancellationToken cancellationToken = default, IProgress<int>? progress = null)
    {
        ValidateCredentials(apiKey, steamId);
        progress?.Report(0);
        var games = await api.GetOwnedGamesAsync(apiKey, steamId, cancellationToken);
        progress?.Report(25);
        return await ImportLibrarySnapshotAsync(games, steamId, cancellationToken, progress);
    }

    public async Task<SteamSyncReport> ImportLibrarySnapshotAsync(
        IReadOnlyList<SteamOwnedGame> games,
        string steamId,
        CancellationToken cancellationToken = default, IProgress<int>? progress = null)
    {
        var report = await SaveLibrarySnapshotAsync(games, steamId, cancellationToken);
        progress?.Report(50);
        return await EnrichLibraryMetadataAsync(report, cancellationToken, progress);
    }

    public async Task<SteamSyncReport> SyncLibraryWithAccessTokenAsync(string accessToken, string steamId, CancellationToken ct = default, IProgress<int>? progress = null)
    {
        progress?.Report(0);
        var games = await api.GetOwnedGamesWithAccessTokenAsync(accessToken, steamId, ct);
        progress?.Report(25);
        return await ImportLibrarySnapshotAsync(games, steamId, ct, progress);
    }

    public async Task<SteamSyncReport> SaveLibrarySnapshotAsync(
        IReadOnlyList<SteamOwnedGame> games,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        ValidateSteamId(steamId);
        var report = await store.UpsertSteamGamesAsync(games, steamId, cancellationToken);
        await store.EnsureAchievementAccountAsync(new AchievementAccount("Steam", steamId, steamId), cancellationToken);
        return report;
    }

    public async Task<SteamSyncReport> EnrichLibraryMetadataAsync(SteamSyncReport report, CancellationToken cancellationToken = default, IProgress<int>? progress = null, int batchSize = MetadataImportBatchSize)
    {
        var steamTargets = await store.GetStoreMetadataImportTargetsAsync("Steam", batchSize, cancellationToken);
        var nonSteamBudget = steamTargets.Count < batchSize ? batchSize - steamTargets.Count : Math.Min(4, Math.Max(1, batchSize / 2));
        var nonSteamTargets = await store.GetNonSteamMetadataImportTargetsAsync(nonSteamBudget, cancellationToken);
        if (nonSteamTargets.Count > 0 && steamTargets.Count + nonSteamTargets.Count > batchSize)
            steamTargets = steamTargets.Take(Math.Max(1, batchSize - nonSteamTargets.Count)).ToArray();

        var totalWork = Math.Max(1, steamTargets.Count + nonSteamTargets.Count);
        var updated = 0;
        var finished = 0;
        await Parallel.ForEachAsync(steamTargets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (target, ct) =>
        {
            if (await EnsureSteamStoreMetadataAsync(target.GameId, target.ExternalId, ct, requireSteamCopy: true))
                Interlocked.Increment(ref updated);
            progress?.Report(50 + Interlocked.Increment(ref finished) * 50 / totalWork);
        });
        await Parallel.ForEachAsync(nonSteamTargets, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken }, async (target, ct) =>
        {
            if (await EnsureSteamStoreMetadataForNonSteamTargetAsync(target, ct))
                Interlocked.Increment(ref updated);
            progress?.Report(50 + Interlocked.Increment(ref finished) * 50 / totalWork);
        });
        progress?.Report(100);
        var pending = (await store.GetStoreMetadataImportTargetsAsync("Steam", 1, cancellationToken)).Count > 0
            || (await store.GetNonSteamMetadataImportTargetsAsync(1, cancellationToken)).Count > 0;
        return report with { MetadataGamesUpdated = updated, HasPendingMetadata = pending };
    }

    public async Task<(uint? AppId, bool Updated)> EnsureSteamStoreMetadataForGameAsync(
        Game game,
        GameCopy? selectedCopy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var resolved = await ResolveSteamAppIdAsync(game, selectedCopy, cancellationToken);
        if (resolved is not { } match) return (null, false);
        var updated = await EnsureSteamStoreMetadataAsync(
            game.Id,
            match.AppId.ToString(CultureInfo.InvariantCulture),
            cancellationToken,
            requireSteamCopy: match.HasSteamCopy);
        return (match.AppId, updated);
    }

    public async Task<(uint AppId, bool HasSteamCopy)?> ResolveSteamAppIdAsync(
        Game game,
        GameCopy? selectedCopy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (selectedCopy is { Store: "Steam", IsRetired: false } && selectedCopy.GameId == game.Id
            && TryParseAppId(selectedCopy.ExternalId, out var selectedAppId))
            return (selectedAppId, true);

        var activeSteamIds = game.SourceCopies
            .Where(copy => copy.Store == "Steam" && !copy.IsRetired)
            .Select(copy => copy.ExternalId)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        if (activeSteamIds.Length == 1 && TryParseAppId(activeSteamIds[0], out var copyAppId))
            return (copyAppId, true);

        var candidates = CollectTitleCandidates(game, selectedCopy);
        var matched = await ResolveNonSteamAppIdAsync(game.Id, candidates, cancellationToken);
        return matched is { } appId ? (appId, false) : null;
    }

    private async Task<bool> EnsureSteamStoreMetadataForNonSteamTargetAsync(NonSteamMetadataImportTarget target, CancellationToken cancellationToken)
    {
        uint appId;
        if (TryParseAppId(target.ResolvedSteamAppId, out var existingAppId))
        {
            appId = existingAppId;
        }
        else
        {
            var candidates = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(target.SourceTitle)) candidates.Add(target.SourceTitle);
            if (!string.IsNullOrWhiteSpace(target.Title)) candidates.Add(target.Title);
            if (await ResolveNonSteamAppIdAsync(target.GameId, candidates, cancellationToken) is not { } resolved)
                return false;
            appId = resolved;
        }

        return await EnsureSteamStoreMetadataAsync(target.GameId, appId.ToString(CultureInfo.InvariantCulture), cancellationToken, requireSteamCopy: false);
    }

    private async Task<uint?> ResolveNonSteamAppIdAsync(long gameId, IReadOnlyList<string> titleCandidates, CancellationToken cancellationToken)
    {
        var gate = _gameMatchLocks.GetOrAdd(gameId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (await store.GetResolvedSteamAppIdAsync(gameId, cancellationToken) is { } persisted)
                return persisted;

            if (titleCandidates.Count == 0) return null;
            var matchKey = SteamStoreAppSearchService.NormalizeTitle(titleCandidates[0]);
            if (matchKey.Length == 0) return null;

            if (!await store.IsSteamTitleMatchDueAsync(gameId, matchKey, cancellationToken))
                return null;

            uint? matchedAppId;
            try
            {
                matchedAppId = await api.FindAppIdByTitlesAsync(titleCandidates, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "SteamMatch", matchKey,
                    "Unavailable", TimeSpan.FromHours(6), cancellationToken);
                return null;
            }

            if (matchedAppId is null)
            {
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "SteamMatch", matchKey,
                    "NoSteamMatch", TimeSpan.FromDays(7), cancellationToken);
                return null;
            }

            return matchedAppId;
        }
        finally
        {
            gate.Release();
        }
    }

    private static IReadOnlyList<string> CollectTitleCandidates(Game game, GameCopy? selectedCopy)
    {
        var result = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var normalized = SteamStoreAppSearchService.NormalizeTitle(value);
            if (normalized.Length == 0 || !seen.Add(normalized)) return;
            result.Add(value.Trim());
        }

        if (selectedCopy is { IsRetired: false } && selectedCopy.GameId == game.Id)
            Add(selectedCopy.SourceTitle);
        Add(game.Title);
        foreach (var copy in game.SourceCopies)
        {
            if (!copy.IsRetired) Add(copy.SourceTitle);
        }
        return result;
    }

    private static bool TryParseAppId(string? externalId, out uint appId)
    {
        appId = 0;
        return !string.IsNullOrWhiteSpace(externalId)
            && uint.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out appId)
            && appId > 0;
    }

    public async Task<bool> EnsureSteamStoreMetadataAsync(long gameId, string externalId, CancellationToken cancellationToken = default, bool requireSteamCopy = true)
    {
        if (!TryParseAppId(externalId, out var appId))
            return false;

        var gate = _metadataLocks.GetOrAdd((gameId, appId), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!await store.IsStoreMetadataImportDueAsync(gameId, "Steam", appId.ToString(CultureInfo.InvariantCulture), cancellationToken)
                && (await store.GetPreferenceAsync("controller.support.Steam." + appId, cancellationToken) is not null
                    || await store.GetPreferenceAsync("controller.backfill.Steam." + appId, cancellationToken) is not null))
                return false;
            await store.SetPreferenceAsync("controller.backfill.Steam." + appId, "true", cancellationToken);

            SteamStoreMetadata? metadata;
            try
            {
                metadata = await api.GetStoreMetadataAsync(appId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "Steam", appId.ToString(CultureInfo.InvariantCulture),
                    "Unavailable", TimeSpan.FromHours(6), cancellationToken);
                return false;
            }

            if (metadata is null)
            {
                await store.RecordStoreMetadataImportAttemptAsync(gameId, "Steam", appId.ToString(CultureInfo.InvariantCulture),
                    "NoStoreData", TimeSpan.FromDays(30), cancellationToken);
                return false;
            }
            return await store.SaveSteamStoreMetadataAsync(gameId, metadata, cancellationToken, requireSteamCopy);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AchievementSyncSnapshot> GetAchievementSnapshotAsync(GameCopy copy, string apiKey, string steamId, CancellationToken cancellationToken = default)
    {
        ValidateCredentials(apiKey, steamId);
        if (copy.Store != "Steam" || !uint.TryParse(copy.ExternalId, out var appId))
            throw new InvalidOperationException("La copia seleccionada no tiene un AppID de Steam válido.");
        return await api.GetAchievementSnapshotAsync(apiKey, steamId, appId, cancellationToken);
    }

    public async Task<int> SyncAchievementsAsync(
        long gameId,
        uint appId,
        string apiKey,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        ValidateCredentials(apiKey, steamId);
        var achievements = await api.GetAchievementsAsync(apiKey, steamId, appId, cancellationToken);
        await store.SaveSteamAchievementsAsync(gameId, appId, achievements, cancellationToken);
        return achievements.Count(achievement => achievement.IsUnlocked);
    }

    public static void ValidateCredentials(string apiKey, string steamId)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Escribe tu clave Web API de Steam.");
        }

        if (apiKey.Length > 256 || apiKey.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("La clave Web API de Steam no tiene un formato válido.");
        }

        ValidateSteamId(steamId);
    }

    public static void ValidateSteamId(string steamId)
    {
        if (steamId.Length != 17 || !ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId) || numericId == 0)
        {
            throw new InvalidOperationException("Escribe tu SteamID64 de 17 dígitos.");
        }
    }
}

