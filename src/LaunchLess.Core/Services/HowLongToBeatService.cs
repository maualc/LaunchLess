using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services;

public sealed record HltbSearchResult(
    string HltbGameId,
    string Title,
    int? MainStoryMinutes,
    int? MainExtraMinutes,
    int? CompletionistMinutes,
    double Similarity);

/// <summary>
/// Queries the HowLongToBeat site search and caches durations locally in SQLite.
/// </summary>
public sealed class HowLongToBeatService : IDisposable
{
    private const string BaseUrl = "https://howlongtobeat.com";
    private const string SearchPath = "/api/search/site";
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(30);

    private readonly LibraryStore _store;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    public HowLongToBeatService(LibraryStore store, HttpClient? httpClient = null)
    {
        _store = store;
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public Task<GameHowLongToBeat?> GetCachedAsync(long gameId, CancellationToken ct = default) =>
        _store.GetHowLongToBeatAsync(gameId, ct);

    public Task<IReadOnlyDictionary<long, GameHowLongToBeat>> GetCachedMapAsync(IEnumerable<long> gameIds, CancellationToken ct = default) =>
        _store.GetHowLongToBeatMapAsync(gameIds, ct);

    public Task SaveManualAsync(long gameId, string title, int? mainMinutes, int? mainExtraMinutes, int? completionistMinutes, CancellationToken ct = default) =>
        _store.SaveHowLongToBeatAsync(new GameHowLongToBeat(
            gameId, null, title, mainMinutes, mainExtraMinutes, completionistMinutes, DateTimeOffset.UtcNow), ct);

    public async Task<GameHowLongToBeat?> GetOrFetchAsync(long gameId, string gameTitle, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            var cached = await _store.GetHowLongToBeatAsync(gameId, ct);
            if (cached is not null && DateTimeOffset.UtcNow - cached.ObservedAtUtc < CacheTtl)
                return cached;
        }

        var results = await SearchAsync(gameTitle, ct);
        var best = SelectBestMatch(gameTitle, results);
        if (best is null)
            return await _store.GetHowLongToBeatAsync(gameId, ct);

        var entry = new GameHowLongToBeat(
            gameId,
            best.HltbGameId,
            best.Title,
            best.MainStoryMinutes,
            best.MainExtraMinutes,
            best.CompletionistMinutes,
            DateTimeOffset.UtcNow);
        await _store.SaveHowLongToBeatAsync(entry, ct);
        return entry;
    }

    public async Task<IReadOnlyList<HltbSearchResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var cleaned = CleanQuery(title);
        if (string.IsNullOrWhiteSpace(cleaned)) return [];

        var terms = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var payload = new
        {
            searchType = "games",
            searchTerms = terms,
            searchPage = 1,
            size = 12,
            searchOptions = new
            {
                games = new
                {
                    userId = 0,
                    platform = "",
                    sortCategory = "popular",
                    rangeCategory = "main",
                    rangeTime = new { min = (int?)null, max = (int?)null },
                    gameplay = new { perspective = "", flow = "", genre = "" },
                    year = "",
                    modifier = ""
                },
                users = new { sortCategory = "postcount" },
                lists = new { sortCategory = "follows" },
                filter = "",
                sort = 0,
                randomizer = 0
            },
            useCache = true
        };

        var authToken = await FetchSearchTokenAsync(ct);
        using var request = CreateRequest(HttpMethod.Post, BaseUrl + SearchPath);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("x-auth-token", authToken);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return ParseSearchResponse(title, await response.Content.ReadAsStringAsync(ct));
    }

    internal static IReadOnlyList<HltbSearchResult> ParseSearchResponse(string queryTitle, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return [];

            var normalizedQuery = NormalizeForSimilarity(queryTitle);
            var results = new List<HltbSearchResult>();
            foreach (var item in data.EnumerateArray())
            {
                var name = item.TryGetProperty("game_name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString() ?? string.Empty
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var id = item.TryGetProperty("game_id", out var idEl)
                    ? idEl.ValueKind == JsonValueKind.Number
                        ? idEl.GetInt64().ToString(CultureInfo.InvariantCulture)
                        : idEl.GetString() ?? string.Empty
                    : string.Empty;

                var mainMinutes = SecondsToMinutes(ReadLong(item, "comp_main"));
                var extraMinutes = SecondsToMinutes(ReadLong(item, "comp_plus"));
                var compMinutes = SecondsToMinutes(ReadLong(item, "comp_100"));
                var similarity = ComputeSimilarity(normalizedQuery, NormalizeForSimilarity(name));
                results.Add(new HltbSearchResult(id, name, mainMinutes, extraMinutes, compMinutes, similarity));
            }
            return results.OrderByDescending(r => r.Similarity).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static HltbSearchResult? SelectBestMatch(string queryTitle, IReadOnlyList<HltbSearchResult> results)
    {
        if (results.Count == 0) return null;
        var best = results.OrderByDescending(r => r.Similarity).First();
        return best.Similarity >= 0.45 ? best : null;
    }

    private async Task<string> FetchSearchTokenAsync(CancellationToken ct)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var request = CreateRequest(HttpMethod.Get, $"{BaseUrl}{SearchPath}/init?t={timestamp}");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (body.RootElement.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String
            && token.GetString() is { Length: > 0 } value)
            return value;

        throw new HttpRequestException("HowLongToBeat did not provide a search token.");
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
        req.Headers.TryAddWithoutValidation("Referer", BaseUrl + "/");
        return req;
    }

    private static long ReadLong(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value)) return 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed) ? parsed : 0;
    }

    private static int? SecondsToMinutes(long seconds) =>
        seconds > 0 ? (int)Math.Round(seconds / 60d, MidpointRounding.AwayFromZero) : null;

    internal static string CleanQuery(string title)
    {
        var cleaned = Regex.Replace(title ?? string.Empty, @"[™®©]", "", RegexOptions.CultureInvariant);
        cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
        return cleaned;
    }

    internal static string NormalizeForSimilarity(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        return Regex.Replace(sb.ToString(), @"\s+", " ", RegexOptions.CultureInvariant).Trim();
    }

    internal static double ComputeSimilarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        if (a == b) return 1.0;
        var aTokens = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var bTokens = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var intersection = aTokens.Intersect(bTokens, StringComparer.Ordinal).Count();
        var union = aTokens.Union(bTokens, StringComparer.Ordinal).Count();
        var jaccard = union == 0 ? 0d : (double)intersection / union;
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))
            return Math.Max(jaccard, 0.85);
        return jaccard;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
