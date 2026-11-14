using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using LauncherLess.Desktop.Models.Achievements;

namespace LauncherLess.Desktop.Services.Achievements;

/// <summary>Reads localized text independently of the Community session's language.</summary>
public sealed class SteamAchievementCatalogClient(HttpClient? httpClient = null)
{
    private static readonly HttpClient PublicHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<AchievementSyncSnapshot> LocalizeAsync(AchievementSyncSnapshot snapshot, uint appId,
        string locale, CancellationToken ct)
    {
        if (snapshot.Catalog.Definitions.Count == 0) return snapshot;
        var language = locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? "spanish" : "english";
        var uri = new Uri($"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?appid={appId.ToString(CultureInfo.InvariantCulture)}&language={language}");
        using var response = await (httpClient ?? PublicHttp).GetAsync(uri, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!json.RootElement.TryGetProperty("response", out var body)
            || !body.TryGetProperty("achievements", out var achievements) || achievements.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Steam no devolvió los textos localizados de los logros. Se conservan los datos guardados.");
        var texts = new Dictionary<string, (string Name, string Description)>(StringComparer.Ordinal);
        foreach (var item in achievements.EnumerateArray())
        {
            var id = Text(item, "internal_name");
            var name = Text(item, "localized_name");
            if (id.Length == 0 || name.Length == 0 || !texts.TryAdd(id, (name, Text(item, "localized_desc"))))
                throw new InvalidOperationException("Steam devolvió textos de logros incompletos o repetidos.");
        }
        if (snapshot.Catalog.Definitions.Any(item => !texts.ContainsKey(item.ExternalId)))
            throw new InvalidOperationException("Los textos localizados de Steam no coinciden con el catálogo. Se conservan los datos guardados.");
        var definitions = snapshot.Catalog.Definitions.Select(item =>
        {
            var text = texts[item.ExternalId];
            return item with
            {
                UnlockedName = text.Name, UnlockedDescription = text.Description,
                LockedName = item.IsSecret ? item.LockedName : text.Name,
                LockedDescription = item.IsSecret ? item.LockedDescription : text.Description
            };
        }).ToArray();
        return snapshot with { Catalog = snapshot.Catalog with { Locale = locale, Definitions = definitions } };
    }

    private static string Text(JsonElement item, string key) => item.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
