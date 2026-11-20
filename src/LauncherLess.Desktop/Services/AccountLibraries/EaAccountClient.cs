using LauncherLess.Desktop.Models;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Reads the games of an EA account with the web session of ea.com: the session yields an access token and the EA app's
/// own service lists the products the account owns. Subscription-only (EA Play, Game Pass) and trial products are left out.
/// </summary>
public sealed class EaAccountClient(HttpClient http)
{
    public const string SignInRequiredMessage = "Inicia sesión en EA antes de importar.";
    internal const string TokenUrl = "https://accounts.ea.com/connect/auth?client_id=ORIGIN_JS_SDK&response_type=token&redirect_uri=nucleus:rest&prompt=none";
    internal const string ServiceUrl = "https://service-aggregation-layer.juno.ea.com/graphql";
    private const int PageSize = 100;
    private const int MaximumPages = 50;

    private const string IdentityQuery = "query GetUserPlayer { me { pd player { pd displayName } } }";

    private const string OwnedGamesQuery = """
        query getOwnedGames($next: String, $limit: Int, $type: [GameProductType!]!, $storefronts: [UserGameProductStorefront!], $platforms: [GamePlatform!]!) {
          me {
            pd
            ownedGameProducts(storefronts: $storefronts, paging: {limit: $limit, next: $next}, productFound: true, orderBy: {field: NAME, direction: ASC}, type: $type, downloadableOnly: false, platforms: $platforms) {
              next
              totalCount
              items {
                originOfferId
                status
                product {
                  id
                  name
                  gameSlug
                  trialDetails { trialType }
                  baseItem(availabilities: [VISIBLE]) { title baseGameSlug gameType }
                  gameProductUser(storefronts: $storefronts) { ownershipMethods status gameProductUserTrial { trialTimeRemainingSeconds } }
                }
              }
            }
          }
        }
        """;

    // The ways of owning a product that only last while a subscription does.
    private static readonly HashSet<string> SubscriptionMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "VAULT", "XGP_VAULT", "STEAM_VAULT", "STEAM_SUBSCRIPTION", "EPIC_VAULT"
    };

    public async Task<AccountLibrarySnapshot> ReadAsync(CancellationToken ct, IProgress<int>? progress = null)
    {
        progress?.Report(0);
        var token = await GetAccessTokenAsync(ct);
        using var identity = await QueryAsync(token, IdentityQuery, null, ct);
        var me = identity.RootElement.GetProperty("data").GetProperty("me");
        var accountId = AccountLibraryClient.Id(me, "pd");
        var player = me.TryGetProperty("player", out var p) ? p : default;
        var name = AccountLibraryClient.Text(player, "displayName");
        if (accountId.Length == 0) throw new InvalidOperationException("EA no devolvió la identidad de la cuenta.");
        if (name.Length == 0) name = "EA";

        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.Ordinal);
        var next = "0";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var received = 0;
        var expected = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaximumPages || !seen.Add(next))
                throw new InvalidOperationException("EA devolvió una biblioteca incompleta. Los datos guardados se conservan.");
            var variables = new Dictionary<string, object?>
            {
                ["next"] = next, ["limit"] = PageSize,
                ["type"] = new[] { "DIGITAL_FULL_GAME", "PACKAGED_FULL_GAME" },
                ["storefronts"] = new[] { "EA" }, ["platforms"] = new[] { "PC" }
            };
            using var document = await QueryAsync(token, OwnedGamesQuery, variables, ct);
            var owned = document.RootElement.GetProperty("data").GetProperty("me");
            if (AccountLibraryClient.Id(owned, "pd") is { Length: > 0 } pageAccount && pageAccount != accountId)
                throw new InvalidOperationException("La sesión de EA cambió de cuenta durante la lectura. Vuelve a intentarlo.");
            if (!owned.TryGetProperty("ownedGameProducts", out var products) || products.ValueKind != JsonValueKind.Object
                || !products.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("EA devolvió una biblioteca incompleta. Los datos guardados se conservan.");
            foreach (var item in items.EnumerateArray())
                if (MapItem(item) is { } game) games.TryAdd(game.Id, game);
            received += items.GetArrayLength();
            if (products.TryGetProperty("totalCount", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var value))
                expected = Math.Max(expected, value);
            next = AccountLibraryClient.Text(products, "next");
            progress?.Report(expected > 0 ? Math.Min(99, received * 100 / expected) : 99);
            if (next.Length == 0) break;
            if (items.GetArrayLength() == 0)
                throw new InvalidOperationException("EA devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        }
        if (received < expected)
            throw new InvalidOperationException("EA devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        progress?.Report(100);
        return new("EA", accountId, name, games.Values.ToArray());
    }

    /// <summary>The library entry of an owned product, or null for trials, disabled entitlements, subscription-only games and add-ons.</summary>
    internal static AccountLibraryGame? MapItem(JsonElement item)
    {
        var offerId = AccountLibraryClient.Text(item, "originOfferId");
        if (offerId.Length == 0 || !item.TryGetProperty("product", out var product) || product.ValueKind != JsonValueKind.Object) return null;
        if (product.TryGetProperty("trialDetails", out var trial) && trial.ValueKind == JsonValueKind.Object
            && AccountLibraryClient.Text(trial, "trialType").Length > 0) return null;
        var baseItem = product.TryGetProperty("baseItem", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
        var gameType = AccountLibraryClient.Text(baseItem, "gameType");
        if (gameType.Length > 0 && !gameType.Equals("BASE_GAME", StringComparison.OrdinalIgnoreCase)) return null;
        if (product.TryGetProperty("gameProductUser", out var user) && user.ValueKind == JsonValueKind.Object)
        {
            if (AccountLibraryClient.Text(user, "status").Equals("DISABLED", StringComparison.OrdinalIgnoreCase)) return null;
            if (user.TryGetProperty("gameProductUserTrial", out var userTrial) && userTrial.ValueKind == JsonValueKind.Object) return null;
            if (user.TryGetProperty("ownershipMethods", out var methods) && methods.ValueKind == JsonValueKind.Array && methods.GetArrayLength() > 0
                && methods.EnumerateArray().All(method => method.ValueKind == JsonValueKind.String && SubscriptionMethods.Contains(method.GetString()!)))
                return null;
        }
        var title = AccountLibraryClient.Text(baseItem, "title");
        if (title.Length == 0) title = AccountLibraryClient.Text(product, "name");
        if (title.Length == 0) return null;
        var slug = AccountLibraryClient.Text(baseItem, "baseGameSlug");
        if (slug.Length == 0) slug = AccountLibraryClient.Text(product, "gameSlug");
        if (slug.Length == 0) slug = offerId;
        return new("ea-game:" + slug, title.Trim(), LaunchUri(offerId));
    }

    public static string LaunchUri(string offerId) => $"origin2://game/launch?offerIds={Uri.EscapeDataString(offerId)}&autoDownload=1";

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, TokenUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var document = await AccountLibraryClient.SendJsonAsync(http, request, ct);
        var token = AccountLibraryClient.Text(document.RootElement, "access_token");
        if (token.Length > 0) return token;
        var error = AccountLibraryClient.Text(document.RootElement, "error");
        if (error.Length > 0) throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        throw new InvalidOperationException("EA no devolvió un acceso válido. Vuelve a intentarlo.");
    }

    private async Task<JsonDocument> QueryAsync(string token, string query, object? variables, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ServiceUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        JsonDocument document;
        try { document = await AccountLibraryClient.SendJsonAsync(http, request, ct); }
        catch (AccountLibraryException error) when (error.Code is "Http401" or "Http403")
        { throw new AccountLibrarySignInRequiredException(SignInRequiredMessage); }
        if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var unauthenticated = errors.EnumerateArray().Any(error => error.TryGetProperty("extensions", out var extensions)
                && AccountLibraryClient.Text(extensions, "code") is "UNAUTHENTICATED" or "FORBIDDEN");
            var hasData = document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("me", out var me) && me.ValueKind == JsonValueKind.Object;
            document.Dispose();
            if (unauthenticated) throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
            if (!hasData) throw new InvalidOperationException("EA devolvió un error al leer la biblioteca. Los datos guardados se conservan.");
            // A partial answer would hide owned games; the whole read is refused.
            throw new InvalidOperationException("EA devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        }
        if (!document.RootElement.TryGetProperty("data", out var root) || root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("me", out var account) || account.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        }
        return document;
    }
}
