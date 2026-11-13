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
        var targets = await store.GetStoreMetadataImportTargetsAsync("Steam", batchSize, cancellationToken);
        var updated = 0;
        var finished = 0;
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (target, ct) =>
        {
            if (await EnsureSteamStoreMetadataAsync(target.GameId, target.ExternalId, ct))
                Interlocked.Increment(ref updated);
            progress?.Report(50 + Interlocked.Increment(ref finished) * 50 / Math.Max(1, targets.Count));
        });
        progress?.Report(100);
        var pending = (await store.GetStoreMetadataImportTargetsAsync("Steam", 1, cancellationToken)).Count > 0;
        return report with { MetadataGamesUpdated = updated, HasPendingMetadata = pending };
    }

    public async Task<bool> EnsureSteamStoreMetadataAsync(long gameId, string externalId, CancellationToken cancellationToken = default)
    {
        if (!uint.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0)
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
            return await store.SaveSteamStoreMetadataAsync(gameId, metadata, cancellationToken);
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

