using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Infrastructure;

namespace LauncherLess.Desktop.Services.Achievements;

public static class SteamAchievementRarity
{
    // Community session cookies must never be sent to the public Web API.
    private static readonly HttpClient PublicClient = new(new HttpClientHandler { UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(10) };

    public static async Task<AchievementSyncSnapshot> EnrichAsync(AchievementSyncSnapshot snapshot, uint appId,
        CancellationToken ct = default, HttpClient? client = null)
    {
        if (snapshot.Catalog.Definitions.Count == 0) return snapshot;
        var percentages = await ReadAsync(appId, ct, client);
        if (percentages.Count == 0) return snapshot;
        return snapshot with { Catalog = snapshot.Catalog with
        {
            Definitions = snapshot.Catalog.Definitions.Select(definition => percentages.TryGetValue(definition.ExternalId, out var percent)
                ? definition with { RarityPercent = percent } : definition).ToArray()
        } };
    }

    public static async Task<(int Updated, int Pending)> BackfillAsync(LibraryStore store,
        CancellationToken ct = default, HttpClient? client = null, IReadOnlySet<uint>? appIds = null)
    {
        var targets = (await store.GetSteamCatalogsMissingRarityAsync(ct))
            .Where(target => appIds is null || appIds.Contains(target.AppId)).ToArray();
        var updated = 0;
        foreach (var batch in targets.Chunk(4))
        {
            var results = await Task.WhenAll(batch.Select(async target =>
                (Target: target, Percentages: await ReadAsync(target.AppId, ct, client))));
            foreach (var result in results)
                updated += await store.FillSteamAchievementRarityAsync(result.Target.CatalogId, result.Percentages, ct);
        }
        return (updated, (await store.GetSteamCatalogsMissingRarityAsync(ct)).Count);
    }

    private static async Task<IReadOnlyDictionary<string, double>> ReadAsync(uint appId,
        CancellationToken ct, HttpClient? client)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            using var response = await (client ?? PublicClient).GetAsync(
                $"https://api.steampowered.com/ISteamUserStats/GetGlobalAchievementPercentagesForApp/v2/?gameid={appId.ToString(CultureInfo.InvariantCulture)}",
                HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, token);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("achievementpercentages", out var root)
                || root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("achievements", out var items)
                || items.ValueKind != JsonValueKind.Array) return new Dictionary<string, double>();
            var percentages = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name)
                    || name.ValueKind != JsonValueKind.String || !item.TryGetProperty("percent", out var percent)) continue;
                var raw = percent.ValueKind == JsonValueKind.String ? percent.GetString() : percent.ToString();
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 100)
                    percentages[name.GetString()!] = value;
            }
            return percentages;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            // Optional public metadata must not prevent saving authoritative unlocks.
            return new Dictionary<string, double>();
        }
    }
}
