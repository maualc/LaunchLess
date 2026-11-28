using LaunchLess.Desktop.Models;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Metadata;

public sealed record SteamGridDbGame(long Id, string Name, int? ReleaseYear, bool Verified);

public sealed record SteamGridDbAsset(
    long Id,
    MetadataImageRole Role,
    string Url,
    string ThumbUrl,
    int Width,
    int Height,
    string Style,
    string Author);

/// <summary>
/// Client for the official SteamGridDB v2 REST API (covers/grids, heroes, logos, icons).
/// Requires a user-provided API key stored locally via DPAPI.
/// </summary>
public sealed class SteamGridDbService : IDisposable
{
    private const string ApiBase = "https://www.steamgriddb.com/api/v2";
    private readonly SteamGridDbCredentialStore _credentials;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SteamGridDbService(SteamGridDbCredentialStore credentials, HttpClient? httpClient = null)
    {
        _credentials = credentials;
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = TimeSpan.FromSeconds(20);
    }

    public Task<bool> HasApiKeyAsync(CancellationToken ct = default) => _credentials.HasKeyAsync(ct);
    public Task SaveApiKeyAsync(string apiKey, CancellationToken ct = default) => _credentials.SaveAsync(apiKey, ct);
    public Task RemoveApiKeyAsync(CancellationToken ct = default) => _credentials.RemoveAsync(ct);

    public async Task<IReadOnlyList<SteamGridDbGame>> SearchGamesAsync(string query, CancellationToken ct = default)
    {
        query = (query ?? string.Empty).Trim();
        if (query.Length == 0) return [];
        using var doc = await GetJsonAsync($"/search/autocomplete/{Uri.EscapeDataString(query)}", ct);
        return ParseGames(doc.RootElement);
    }

    public async Task<SteamGridDbGame?> FindBySteamAppIdAsync(string steamAppId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(steamAppId) || !steamAppId.All(char.IsDigit)) return null;
        try
        {
            using var doc = await GetJsonAsync($"/games/steam/{steamAppId}", ct);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            return ParseGame(data);
        }
        catch (MetadataProviderException) { return null; }
    }

    public async Task<IReadOnlyList<SteamGridDbAsset>> GetAssetsAsync(long steamGridDbGameId, MetadataImageRole role, CancellationToken ct = default)
    {
        var path = role switch
        {
            MetadataImageRole.Cover => $"/grids/game/{steamGridDbGameId}?dimensions=600x900,342x482&types=static&nsfw=false",
            MetadataImageRole.Background => $"/heroes/game/{steamGridDbGameId}?types=static&nsfw=false",
            MetadataImageRole.Logo => $"/logos/game/{steamGridDbGameId}?types=static&nsfw=false",
            MetadataImageRole.Icon => $"/icons/game/{steamGridDbGameId}?types=static&nsfw=false",
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        using var doc = await GetJsonAsync(path, ct);
        return ParseAssets(doc.RootElement, role);
    }

    internal static IReadOnlyList<SteamGridDbGame> ParseGames(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SteamGridDbGame>();
        foreach (var item in data.EnumerateArray())
        {
            var game = ParseGame(item);
            if (game is not null) list.Add(game);
        }
        return list;
    }

    private static SteamGridDbGame? ParseGame(JsonElement item)
    {
        if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) return null;
        var name = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return null;
        int? year = null;
        if (item.TryGetProperty("release_date", out var relEl) && relEl.ValueKind == JsonValueKind.Number && relEl.TryGetInt64(out var unix) && unix > 0)
            year = DateTimeOffset.FromUnixTimeSeconds(unix).Year;
        var verified = item.TryGetProperty("verified", out var verEl) && verEl.ValueKind == JsonValueKind.True;
        return new SteamGridDbGame(id, name, year, verified);
    }

    internal static IReadOnlyList<SteamGridDbAsset> ParseAssets(JsonElement root, MetadataImageRole role)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SteamGridDbAsset>();
        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) continue;
            var url = item.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() : null;
            var thumb = item.TryGetProperty("thumb", out var thumbEl) && thumbEl.ValueKind == JsonValueKind.String ? thumbEl.GetString() : url;
            if (string.IsNullOrWhiteSpace(url)) continue;
            // LaunchLess validates png/jpg/bmp/gif; skip unsupported formats like webp/ico when possible.
            var lowerUrl = url.ToLowerInvariant();
            if (!lowerUrl.EndsWith(".png", StringComparison.Ordinal)
                && !lowerUrl.EndsWith(".jpg", StringComparison.Ordinal)
                && !lowerUrl.EndsWith(".jpeg", StringComparison.Ordinal))
                continue;
            var width = item.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w) ? w : 0;
            var height = item.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h) ? h : 0;
            var style = item.TryGetProperty("style", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
            var author = item.TryGetProperty("author", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                && aEl.TryGetProperty("name", out var anEl) && anEl.ValueKind == JsonValueKind.String
                ? anEl.GetString() ?? ""
                : "";
            list.Add(new SteamGridDbAsset(id, role, url, thumb ?? url, width, height, style, author));
        }
        return list;
    }

    private async Task<JsonDocument> GetJsonAsync(string relativePath, CancellationToken ct)
    {
        var apiKey = await _credentials.GetKeyAsync(ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials, "Configura tu clave API de SteamGridDB antes de buscar arte.");

        using var request = new HttpRequestMessage(HttpMethod.Get, ApiBase + relativePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MetadataProviderException(MetadataProviderFailure.Authentication, "SteamGridDB rechazó la clave API. Comprueba que sea válida.");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "No se encontraron coincidencias en SteamGridDB.");
        if (!response.IsSuccessStatusCode)
            throw new MetadataProviderException(MetadataProviderFailure.ServiceUnavailable, $"SteamGridDB respondió HTTP {(int)response.StatusCode}.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        try { return await JsonDocument.ParseAsync(stream, cancellationToken: ct); }
        catch (JsonException error)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "SteamGridDB devolvió una respuesta no válida.", error);
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
