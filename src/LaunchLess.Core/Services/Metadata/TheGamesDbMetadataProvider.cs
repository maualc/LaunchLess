using LaunchLess.Desktop.Models;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Metadata;

/// <summary>
/// Opt-in official TheGamesDB v1 metadata provider for classic/retro console games.
/// Requires the user's own public API key; returns boxart, overview, and release date.
/// </summary>
public sealed class TheGamesDbMetadataProvider(HttpClient http, RetroScraperCredentialStore credentials) : IGameMetadataProvider
{
    private static readonly Uri ApiBase = new("https://api.thegamesdb.net/v1/");
    public string Name => "TheGamesDB";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        var creds = await credentials.GetTheGamesDbAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials,
                "Configura tu clave API de TheGamesDB en Metadatos / Emulación para usar este proveedor.");

        var url = new Uri(ApiBase,
            $"Games/ByGameName?apikey={Uri.EscapeDataString(creds.ApiKey)}&name={Uri.EscapeDataString(query.Title.Trim())}&fields=overview,publishers,developers,genres&include=boxart");
        using var doc = await SendAsync(url, cancellationToken).ConfigureAwait(false);
        return ParseGamesResponse(doc.RootElement);
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        var creds = await credentials.GetTheGamesDbAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials,
                "Configura tu clave API de TheGamesDB para consultar los detalles del juego.");

        var url = new Uri(ApiBase,
            $"Games/ByGameID?apikey={Uri.EscapeDataString(creds.ApiKey)}&id={Uri.EscapeDataString(externalId.Trim())}&fields=overview,publishers,developers,genres&include=boxart");
        using var doc = await SendAsync(url, cancellationToken).ConfigureAwait(false);
        return ParseGamesResponse(doc.RootElement).FirstOrDefault()
            ?? throw new MetadataProviderException(MetadataProviderFailure.NotFound, "No se encontró el juego en TheGamesDB.");
    }

    private async Task<JsonDocument> SendAsync(Uri url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("LaunchLess/retro-metadata");
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MetadataProviderException(MetadataProviderFailure.Authentication, "Clave API de TheGamesDB no válida.");
        if (response.StatusCode == (HttpStatusCode)429)
            throw new MetadataProviderException(MetadataProviderFailure.RateLimited, "Límite temporal alcanzado en TheGamesDB.");
        if (!response.IsSuccessStatusCode)
            throw new MetadataProviderException(MetadataProviderFailure.ServiceUnavailable, $"TheGamesDB respondió HTTP {(int)response.StatusCode}.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try { return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false); }
        catch (JsonException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "TheGamesDB devolvió JSON no válido.", ex);
        }
    }

    internal static IReadOnlyList<MetadataCandidate> ParseGamesResponse(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data)
            || !data.TryGetProperty("games", out var games)
            || games.ValueKind != JsonValueKind.Array)
            return [];

        string boxartBase = "";
        JsonElement boxartMap = default;
        if (root.TryGetProperty("include", out var inc)
            && inc.TryGetProperty("boxart", out var boxart))
        {
            if (boxart.TryGetProperty("base_url", out var bu) && bu.TryGetProperty("medium", out var med))
                boxartBase = med.GetString() ?? "";
            boxart.TryGetProperty("data", out boxartMap);
        }

        var list = new List<MetadataCandidate>();
        foreach (var g in games.EnumerateArray())
        {
            var id = g.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
            var title = g.TryGetProperty("game_title", out var tEl) ? tEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;

            var fields = new Dictionary<GameMetadataField, string?>();
            if (g.TryGetProperty("overview", out var ov) && ov.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ov.GetString()))
                fields[GameMetadataField.Description] = ov.GetString();

            DateTimeOffset? release = null;
            if (g.TryGetProperty("release_date", out var rd) && rd.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(rd.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                release = parsed;
                fields[GameMetadataField.ReleaseDate] = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            var images = new Dictionary<MetadataImageRole, string?>();
            if (boxartMap.ValueKind == JsonValueKind.Object && boxartMap.TryGetProperty(id, out var imgs) && imgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in imgs.EnumerateArray())
                {
                    var side = img.TryGetProperty("side", out var sEl) ? sEl.GetString() : null;
                    var fname = img.TryGetProperty("filename", out var fEl) ? fEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(fname) && string.Equals(side, "front", StringComparison.OrdinalIgnoreCase))
                    {
                        var fullUrl = fname.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? fname : boxartBase + fname;
                        if (fullUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            images[MetadataImageRole.Cover] = fullUrl;
                            break;
                        }
                    }
                }
            }

            list.Add(new MetadataCandidate("TheGamesDB", id, title, [], release, fields, images));
        }

        return list;
    }
}
