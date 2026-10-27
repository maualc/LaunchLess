using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;

namespace LauncherLess.Desktop.Services;

public sealed class SteamIntegrationService(LibraryStore store, SteamWebApiClient api)
{
    public async Task<SteamSyncReport> SyncLibraryAsync(
        string apiKey,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        ValidateCredentials(apiKey, steamId);
        var games = await api.GetOwnedGamesAsync(apiKey, steamId, cancellationToken);
        var report = await store.UpsertSteamGamesAsync(games, cancellationToken);
        await store.EnsureAchievementAccountAsync(new AchievementAccount("Steam", steamId, steamId), cancellationToken);
        return report;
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

        if (steamId.Length != 17 || !ulong.TryParse(steamId, out var numericId) || numericId == 0)
        {
            throw new InvalidOperationException("Escribe tu SteamID64 de 17 dígitos.");
        }
    }
}

