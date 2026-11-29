using LaunchLess.Desktop.Models;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Reads the games of a Battle.net account from the pages of account.battle.net with its web session: the current
/// games and the classic ones. Battle.net gives no hours; the games are named through <see cref="BattleNetCatalog"/>.
/// </summary>
public sealed class BattleNetAccountClient(HttpClient http)
{
    public const string SignInRequiredMessage = "Inicia sesión en Battle.net antes de importar.";
    public static readonly Uri LoginUri = new("https://account.battle.net/");
    public static readonly Uri SessionRefreshUri = new("https://account.battle.net/oauth2/authorization/account-settings");
    internal const string StatusUrl = "https://account.battle.net/api/";
    internal const string GamesUrl = "https://account.battle.net/api/games-and-subs";
    internal const string ClassicGamesUrl = "https://account.battle.net/api/classic-games";

    // Game accounts in these states give no access to the game.
    private static readonly string[] InactiveStates = ["TRIAL", "BANNED", "SUSPENDED", "CLOSED", "CANCELLED", "EXPIRED", "LOCKED"];

    public async Task<AccountLibrarySnapshot> ReadAsync(CancellationToken ct, IProgress<int>? progress = null)
    {
        progress?.Report(0);
        string accountId, name;
        using (var status = await GetAsync(StatusUrl, ct))
        {
            var root = status.RootElement;
            if (!root.TryGetProperty("authenticated", out var signedIn) || signedIn.ValueKind != JsonValueKind.True)
                throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
            accountId = AccountLibraryClient.Id(root, "accountId");
            name = FindBattleTag(root) ?? "Battle.net";
        }
        if (accountId.Length == 0) throw new InvalidOperationException("Battle.net no devolvió la identidad de la cuenta.");
        progress?.Report(30);
        using var games = await GetAsync(GamesUrl, ct);
        progress?.Report(65);
        using var classics = await GetAsync(ClassicGamesUrl, ct);
        var snapshot = Parse(accountId, name, games.RootElement, classics.RootElement);
        progress?.Report(100);
        return snapshot;
    }

    internal static AccountLibrarySnapshot Parse(string accountId, string name, JsonElement gamesRoot, JsonElement classicsRoot)
    {
        if (!gamesRoot.TryGetProperty("gameAccounts", out var accounts) || accounts.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Battle.net devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        var result = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts.EnumerateArray())
        {
            var title = AccountLibraryClient.Text(account, "localizedGameName").Trim();
            if (!long.TryParse(AccountLibraryClient.Id(account, "titleId"), out var titleId) || title.Length == 0) continue;
            var state = AccountLibraryClient.Text(account, "gameAccountStatus");
            if (InactiveStates.Any(inactive => state.Contains(inactive, StringComparison.OrdinalIgnoreCase))) continue;
            var product = BattleNetCatalog.FindByTitleId(titleId, title);
            var game = product is null
                ? new AccountLibraryGame("bnet-title:" + titleId, title, "battlenet://")
                : new AccountLibraryGame(product.ExternalId, product.Name, "battlenet://" + product.Code);
            result.TryAdd(game.Id, game);
        }
        if (classicsRoot.ValueKind == JsonValueKind.Object && classicsRoot.TryGetProperty("classicGames", out var classics) && classics.ValueKind == JsonValueKind.Array)
        {
            foreach (var classic in classics.EnumerateArray())
            {
                var title = AccountLibraryClient.Text(classic, "localizedGameName").Trim();
                var icon = AccountLibraryClient.Text(classic, "regionalGameFranchiseIconFilename");
                if (ClassicProduct(title, icon, result) is { } product)
                    result.TryAdd(product.ExternalId, new(product.ExternalId, product.Name, "battlenet://"));
            }
        }
        else throw new InvalidOperationException("Battle.net devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        return new("BattleNet", accountId, name, result.Values.ToArray());
    }

    // A classic key names its game, and its expansion as a second key of the same franchise.
    private static BattleNetProduct? ClassicProduct(string title, string icon, IReadOnlyDictionary<string, AccountLibraryGame> found)
    {
        var key = BattleNetCatalog.TitleKey(title);
        var classics = BattleNetCatalog.Products.Where(product => product.IsClassic).ToArray();
        if (classics.FirstOrDefault(product => BattleNetCatalog.TitleKey(product.Name) == key) is { } named) return named;
        var franchise = icon.Contains("warcraft-iii", StringComparison.OrdinalIgnoreCase) || key.Contains("warcraftiii", StringComparison.Ordinal) ? "W3C"
            : icon.Contains("diablo-ii", StringComparison.OrdinalIgnoreCase) || key.Contains("diabloii", StringComparison.Ordinal) ? "D2" : null;
        if (franchise is null) return null;
        var family = classics.Where(product => product.Code.StartsWith(franchise, StringComparison.Ordinal)).ToArray();
        return family.FirstOrDefault(product => !found.ContainsKey(product.ExternalId));
    }

    private static string? FindBattleTag(JsonElement root)
    {
        foreach (var property in new[] { "battleTag", "battletag", "battleTagName" })
            if (AccountLibraryClient.Text(root, property) is { Length: > 0 } tag) return tag;
        return null;
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UbisoftAccountClient.BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Referer", "https://account.battle.net/games");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try { return await AccountLibraryClient.SendJsonAsync(http, request, ct); }
        catch (AccountLibraryException error) when (error.Code is "Http401" or "Http403" or "Http302")
        { throw new AccountLibrarySignInRequiredException(SignInRequiredMessage); }
    }
}
