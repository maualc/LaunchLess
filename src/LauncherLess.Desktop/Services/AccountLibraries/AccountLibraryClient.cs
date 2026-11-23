using LauncherLess.Desktop.Models;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.AccountLibraries;

public sealed class AccountLibraryClient(HttpClient http)
{
    public async Task<AccountLibrarySnapshot> ReadGogAsync(CancellationToken ct, IProgress<int>? progress = null)
    {
        progress?.Report(0);
        using var account = await GetAsync("https://menu.gog.com/v1/account/basic", ct);
        var root = account.RootElement;
        if (!root.TryGetProperty("isLoggedIn", out var logged) || logged.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("Inicia sesión en GOG antes de importar.");
        var id = Id(root, "userId"); var name = Text(root, "username");
        if (id.Length == 0 || name.Length == 0) throw new InvalidOperationException("GOG no devolvió la identidad de la cuenta.");
        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.Ordinal);
        int pages = 1;
        for (var page = 1; page <= pages; page++)
        {
            using var json = await GetAsync($"https://www.gog.com/account/getFilteredProducts?hiddenFlag=0&mediaType=1&sortBy=title&page={page}", ct);
            var value = json.RootElement;
            if (!value.TryGetProperty("totalPages", out var count) || !count.TryGetInt32(out var total) || total is < 0 or > 1000
                || !value.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("GOG devolvió una biblioteca incompleta. Los datos guardados se conservan.");
            if (page > 1 && pages != total) throw new InvalidOperationException("La biblioteca GOG cambió de tamaño durante la lectura. Vuelve a intentar.");
            pages = total;
            progress?.Report(page * 70 / Math.Max(1, pages));
            foreach (var product in products.EnumerateArray())
            {
                var gameId = Id(product, "id"); var title = Text(product, "title");
                if (gameId.Length == 0 || title.Length == 0 || games.ContainsKey(gameId))
                    throw new InvalidOperationException("GOG devolvió un juego sin identidad o repetido.");
                games.Add(gameId, new(gameId, title, $"goggalaxy://openGameView/{Uri.EscapeDataString(gameId)}", CoverUrl: Image(Text(product, "image"))));
            }
        }
        // Stats are optional enrichment. A failed stats endpoint never removes acquired games.
        try
        {
            var statsPages = 1;
            for (var page = 1; page <= statsPages; page++)
            {
                using var stats = await GetAsync($"https://www.gog.com/u/{Uri.EscapeDataString(name)}/games/stats?sort=recent_playtime&order=desc&page={page}", ct);
                var r = stats.RootElement;
                if (!r.TryGetProperty("pages", out var p) || !p.TryGetInt32(out statsPages) || statsPages is < 0 or > 1000) break;
                progress?.Report(70 + page * 30 / Math.Max(1, statsPages));
                foreach (var item in r.GetProperty("_embedded").GetProperty("items").EnumerateArray())
                {
                    var gameId = Id(item.GetProperty("game"), "id");
                    if (!games.TryGetValue(gameId, out var game) || !item.TryGetProperty("stats", out var values) || values.ValueKind != JsonValueKind.Object
                        || !values.TryGetProperty(id, out var own)) continue;
                    long? seconds = own.TryGetProperty("playtime", out var minutes) && minutes.TryGetInt64(out var m) && m >= 0 && m <= long.MaxValue / 60 ? m * 60 : null;
                    games[gameId] = game with { PlaytimeSeconds = seconds, LastPlayedAtUtc = Date(own, "lastSession") };
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException or KeyNotFoundException or OperationCanceledException) { }
        progress?.Report(100);
        return new("GOG", id, name, games.Values.ToArray());
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendAsync(request, ct);
    }
    private Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken ct) => SendJsonAsync(http, request, ct);

    /// <summary>Sends a request and reads its JSON answer, refusing failures and answers larger than 16 MB.</summary>
    internal static async Task<JsonDocument> SendJsonAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new AccountLibraryException($"La tienda respondió HTTP {(int)response.StatusCode}. Vuelve a iniciar sesión o reintenta más tarde.", $"Http{(int)response.StatusCode}");
        if (response.Content.Headers.ContentLength > 16 * 1024 * 1024) throw new InvalidOperationException("La respuesta supera el tamaño previsto.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct); using var buffer = new MemoryStream();
        var bytes = new byte[32768]; int read;
        while ((read = await stream.ReadAsync(bytes, ct)) > 0)
        {
            if (buffer.Length + read > 16 * 1024 * 1024) throw new InvalidOperationException("La respuesta supera el tamaño previsto.");
            await buffer.WriteAsync(bytes.AsMemory(0, read), ct);
        }
        return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
    }
    internal static string Text(JsonElement root, string property) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    internal static string Id(JsonElement root, string property) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) ? value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "" : "";
    private static DateTimeOffset? Date(JsonElement root, string property) => DateTimeOffset.TryParse(Text(root, property), out var date) ? date : null;
    private static string? Image(string value)
    {
        if (value.StartsWith("//")) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            && !GameArtworkResolver.IsExtensionlessGogAssetUrl(value) ? value : null;
    }
}

public sealed class AccountLibraryException(string message, string code) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>The store page answered without a signed-in account: the sign-in has to be completed (or repeated) first.</summary>
public sealed class AccountLibrarySignInRequiredException(string message) : InvalidOperationException(message);
