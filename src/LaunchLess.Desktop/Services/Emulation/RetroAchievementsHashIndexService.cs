using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Achievements;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record RaIndexSyncResult(bool Available, bool UsedCache, int HashCount, string? Notice = null);

public sealed class RetroAchievementsHashIndexService(
    LibraryStore store,
    RetroAchievementsApiClient api,
    RetroAchievementsCredentialStore credentials)
{
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromDays(7);

    public async Task<RaIndexSyncResult> EnsureConsoleIndexAsync(
        int consoleId,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (consoleId <= 0)
            return new RaIndexSyncResult(false, false, 0, "Sistema sin identificador de RetroAchievements.");

        var cachedAt = await store.GetRetroAchievementsConsoleCacheTimestampAsync(consoleId, ct);
        if (!forceRefresh && cachedAt is not null && DateTimeOffset.UtcNow - cachedAt.Value < DefaultCacheTtl)
            return new RaIndexSyncResult(true, UsedCache: true, 0);

        RetroAchievementsCredentials? saved;
        try { saved = await credentials.GetAsync(ct); }
        catch (Exception error) when (error is FormatException or System.Security.Cryptography.CryptographicException) { saved = null; }

        if (saved is null)
        {
            return cachedAt is not null
                ? new RaIndexSyncResult(true, UsedCache: true, 0, "RetroAchievements no está conectado; se usa el índice local guardado.")
                : new RaIndexSyncResult(false, UsedCache: false, 0, "Conecta RetroAchievements para identificar ROMs automáticamente.");
        }

        try
        {
            using var document = await api.GetGameListAsync(consoleId, saved.ApiKey, onlyWithAchievements: false, includeHashes: true, ct);
            var entries = ParseGameList(consoleId, document.RootElement);
            await store.SaveRetroAchievementsHashIndexAsync(consoleId, entries, ct);
            return new RaIndexSyncResult(true, UsedCache: false, entries.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            if (cachedAt is not null)
                return new RaIndexSyncResult(true, UsedCache: true, 0,
                    $"No se pudo actualizar el índice de RetroAchievements ({error.Message}); se usa la caché local.");
            return new RaIndexSyncResult(false, UsedCache: false, 0,
                $"No se pudo consultar el índice de RetroAchievements: {error.Message}");
        }
    }

    public static IReadOnlyList<RetroAchievementsHashEntry> ParseGameList(int consoleId, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("RetroAchievements devolvió un catálogo de juegos no válido.");
        var now = DateTimeOffset.UtcNow;
        var entries = new List<RetroAchievementsHashEntry>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = RetroAchievementsApiClient.Number(item, "ID");
            var title = RetroAchievementsApiClient.String(item, "Title");
            if (id is null || id.Value <= 0 || string.IsNullOrWhiteSpace(title)) continue;
            if (!RetroAchievementsApiClient.TryGet(item, "Hashes", out var hashes) || hashes.ValueKind != JsonValueKind.Array)
                continue;

            var numAchievements = (int)Math.Clamp(RetroAchievementsApiClient.Number(item, "NumAchievements") ?? 0, 0, int.MaxValue);
            var points = (int)Math.Clamp(RetroAchievementsApiClient.Number(item, "Points") ?? 0, 0, int.MaxValue);
            var iconUrl = BuildRaMediaUrl(RetroAchievementsApiClient.String(item, "ImageIcon"));
            var boxArtUrl = BuildRaMediaUrl(RetroAchievementsApiClient.String(item, "ImageBoxArt")) ?? iconUrl;
            var gameIdText = id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            foreach (var hashNode in hashes.EnumerateArray())
            {
                if (hashNode.ValueKind != JsonValueKind.String) continue;
                var hash = hashNode.GetString()!.Trim().ToLowerInvariant();
                if (hash.Length != 32 || !hash.All(Uri.IsHexDigit)) continue;
                entries.Add(new RetroAchievementsHashEntry(
                    consoleId, hash, gameIdText, title.Trim(), iconUrl, boxArtUrl, numAchievements, points, now));
            }
        }
        return entries;
    }

    public static string? BuildRaMediaUrl(string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute)) return null;
        var trimmed = relativeOrAbsolute.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return trimmed;
        if (trimmed.StartsWith('/')) return "https://media.retroachievements.org" + trimmed;
        return null;
    }
}
