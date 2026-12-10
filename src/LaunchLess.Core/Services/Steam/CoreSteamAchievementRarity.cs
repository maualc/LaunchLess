using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Steam;

/// <summary>
/// Fetches and persists public Steam global achievement rarity percentages without sending any session cookies.
/// </summary>
public static class CoreSteamAchievementRarity
{
    private static readonly HttpClient PublicClient = new(new HttpClientHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public static async Task<IReadOnlyDictionary<string, double>> GetGlobalPercentagesAsync(
        uint appId,
        CancellationToken ct = default,
        HttpClient? client = null)
    {
        if (appId == 0)
            return new Dictionary<string, double>(StringComparer.Ordinal);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            using var response = await (client ?? PublicClient).GetAsync(
                $"https://api.steampowered.com/ISteamUserStats/GetGlobalAchievementPercentagesForApp/v2/?gameid={appId.ToString(CultureInfo.InvariantCulture)}",
                HttpCompletionOption.ResponseHeadersRead,
                token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, token).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload);
            return ParsePercentages(document.RootElement);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            // Optional public metadata must not block saving authoritative unlocks.
            return new Dictionary<string, double>(StringComparer.Ordinal);
        }
    }

    public static async Task<AchievementSyncSnapshot> EnrichAsync(
        AchievementSyncSnapshot snapshot,
        uint appId,
        CancellationToken ct = default,
        HttpClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Catalog.Definitions.Count == 0)
            return snapshot;

        var percentages = await GetGlobalPercentagesAsync(appId, ct, client).ConfigureAwait(false);
        if (percentages.Count == 0)
            return snapshot;

        return snapshot with
        {
            Catalog = snapshot.Catalog with
            {
                Definitions = snapshot.Catalog.Definitions
                    .Select(definition => percentages.TryGetValue(definition.ExternalId, out var percent)
                        ? definition with { RarityPercent = percent }
                        : definition)
                    .ToArray()
            }
        };
    }

    public static async Task<(int Updated, int Pending)> BackfillAsync(
        LibraryStore store,
        CancellationToken ct = default,
        HttpClient? client = null,
        IReadOnlySet<uint>? appIds = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var targets = (await store.GetSteamCatalogsMissingRarityAsync(ct).ConfigureAwait(false))
            .Where(target => appIds is null || appIds.Contains(target.AppId))
            .ToArray();

        var updated = 0;
        foreach (var batch in targets.Chunk(4))
        {
            var results = await Task.WhenAll(batch.Select(async target =>
                (Target: target, Percentages: await GetGlobalPercentagesAsync(target.AppId, ct, client).ConfigureAwait(false))))
                .ConfigureAwait(false);

            foreach (var result in results)
            {
                if (result.Percentages.Count > 0)
                    updated += await store.FillSteamAchievementRarityAsync(result.Target.CatalogId, result.Percentages, ct).ConfigureAwait(false);
            }
        }

        var remaining = (await store.GetSteamCatalogsMissingRarityAsync(ct).ConfigureAwait(false)).Count;
        return (updated, remaining);
    }

    internal static IReadOnlyDictionary<string, double> ParsePercentages(JsonElement root)
    {
        var percentages = new Dictionary<string, double>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("achievementpercentages", out var container)
            || container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty("achievements", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return percentages;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("name", out var nameEl)
                || nameEl.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("percent", out var percentEl))
            {
                continue;
            }

            var name = nameEl.GetString();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var raw = percentEl.ValueKind == JsonValueKind.String ? percentEl.GetString() : percentEl.ToString();
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && value is >= 0 and <= 100)
            {
                percentages[name] = value;
            }
        }

        return percentages;
    }
}
