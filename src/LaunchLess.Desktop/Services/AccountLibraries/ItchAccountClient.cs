using LaunchLess.Desktop.Models;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Reads the owned games (purchases and claimed download keys) of an itch.io account via the
/// official itch.io API v2 (api.itch.io/profile and api.itch.io/profile/owned-keys).
/// Excludes non-game items (tools, assets, comics, books, soundtracks) and optionally filters to Windows titles.
/// </summary>
public sealed class ItchAccountClient(HttpClient http)
{
    public const string SignInRequiredMessage = "Introduce una clave API válida de itch.io antes de importar.";
    public static readonly Uri ApiKeysUri = new("https://itch.io/user/settings/api-keys");
    internal const string ProfileUrl = "https://api.itch.io/profile";
    internal const string OwnedKeysUrlTemplate = "https://api.itch.io/profile/owned-keys?page={0}";
    private const int MaximumPages = 100;

    public async Task<AccountLibrarySnapshot> ReadAsync(
        string apiKey,
        CancellationToken ct,
        IProgress<int>? progress = null,
        bool windowsOnly = true)
    {
        var cleanKey = apiKey?.Trim() ?? "";
        if (cleanKey.Length < 10 || cleanKey.Length > 512 || cleanKey.Any(char.IsWhiteSpace))
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);

        progress?.Report(5);
        string accountId, displayName;
        using (var profileDoc = await GetAsync(ProfileUrl, cleanKey, ct))
        {
            (accountId, displayName) = ParseProfile(profileDoc.RootElement);
        }

        progress?.Report(20);
        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);

        for (var page = 1; page <= MaximumPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var url = string.Format(CultureInfo.InvariantCulture, OwnedKeysUrlTemplate, page);
            using var pageDoc = await GetAsync(url, cleanKey, ct);
            var (pageGames, rawCount, perPage, totalCount) = ParseOwnedKeysPage(pageDoc.RootElement, windowsOnly);

            foreach (var game in pageGames)
                games.TryAdd(game.Id, game);

            if (totalCount is > 0 && perPage is > 0)
            {
                var totalPages = Math.Min(MaximumPages, (int)Math.Ceiling((double)totalCount.Value / perPage.Value));
                progress?.Report(20 + Math.Min(75, page * 75 / Math.Max(1, totalPages)));
                if (page >= totalPages) break;
            }
            else
            {
                progress?.Report(Math.Min(95, 20 + page * 10));
            }

            if (rawCount == 0) break;
            if (perPage is > 0 && rawCount < perPage.Value) break;
        }

        progress?.Report(100);
        return new AccountLibrarySnapshot("Itch", accountId, displayName, games.Values.ToArray());
    }

    public static string LaunchUri(string gameId) => $"itch://games/{Uri.EscapeDataString(gameId)}";

    internal static (string AccountId, string DisplayName) ParseProfile(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        if (HasApiErrors(root, out var authError))
            throw authError
                ? new AccountLibrarySignInRequiredException(SignInRequiredMessage)
                : new InvalidOperationException("itch.io no devolvió un perfil válido.");

        if (!root.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);

        var id = AccountLibraryClient.Id(user, "id").Trim();
        var displayName = AccountLibraryClient.Text(user, "display_name").Trim();
        if (displayName.Length == 0) displayName = AccountLibraryClient.Text(user, "username").Trim();
        if (id.Length == 0)
            throw new InvalidOperationException("itch.io no devolvió la identidad de la cuenta.");
        if (displayName.Length == 0) displayName = "itch.io";
        return (id, displayName);
    }

    internal static (IReadOnlyList<AccountLibraryGame> Games, int RawKeyCount, int? PerPage, int? TotalCount)
        ParseOwnedKeysPage(JsonElement root, bool windowsOnly)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("itch.io devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        if (HasApiErrors(root, out var authError))
            throw authError
                ? new AccountLibrarySignInRequiredException(SignInRequiredMessage)
                : new InvalidOperationException("itch.io devolvió un error al leer la biblioteca.");

        if (!root.TryGetProperty("owned_keys", out var ownedKeys) || ownedKeys.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("itch.io devolvió una biblioteca incompleta. Los datos guardados se conservan.");

        int? perPage = root.TryGetProperty("per_page", out var pp) && pp.ValueKind == JsonValueKind.Number && pp.TryGetInt32(out var parsedPp) ? parsedPp : null;
        int? totalCount = root.TryGetProperty("total_count", out var tc) && tc.ValueKind == JsonValueKind.Number && tc.TryGetInt32(out var parsedTc) ? parsedTc : null;

        var rawCount = 0;
        var games = new List<AccountLibraryGame>();
        foreach (var entry in ownedKeys.EnumerateArray())
        {
            rawCount++;
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty("game", out var game) || game.ValueKind != JsonValueKind.Object) continue;

            var gameId = AccountLibraryClient.Id(game, "id").Trim();
            if (gameId.Length == 0) gameId = AccountLibraryClient.Id(entry, "game_id").Trim();
            var title = AccountLibraryClient.Text(game, "title").Trim();
            if (gameId.Length == 0 || title.Length == 0) continue;

            var classification = AccountLibraryClient.Text(game, "classification").Trim();
            if (!ItchInstalledGameScanner.IsGameClassification(classification)) continue;

            if (windowsOnly && !IsWindowsCompatibleGame(game)) continue;

            var cover = SafeHttpsUrl(AccountLibraryClient.Text(game, "still_cover_url"))
                ?? SafeHttpsUrl(AccountLibraryClient.Text(game, "cover_url"));

            games.Add(new AccountLibraryGame(
                "itch:" + gameId,
                title,
                LaunchUri(gameId),
                PlaytimeSeconds: null,
                LastPlayedAtUtc: null,
                CoverUrl: cover,
                InstallDirectory: null,
                ProviderNamespace: gameId,
                CatalogItemId: AccountLibraryClient.Id(entry, "id") is { Length: > 0 } keyId ? keyId : null));
        }

        return (games, rawCount, perPage, totalCount);
    }

    internal static bool IsWindowsCompatibleGame(JsonElement game)
    {
        if (game.ValueKind != JsonValueKind.Object) return false;

        if (game.TryGetProperty("p_windows", out var pWin))
        {
            if (pWin.ValueKind == JsonValueKind.True) return true;
            if (pWin.ValueKind == JsonValueKind.False) return false;
        }

        if (game.TryGetProperty("platforms", out var platforms))
        {
            if (platforms.ValueKind == JsonValueKind.Array)
            {
                var sawAny = false;
                foreach (var p in platforms.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.String) continue;
                    sawAny = true;
                    if (string.Equals(p.GetString()?.Trim(), "windows", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                if (sawAny) return false;
            }
            else if (platforms.ValueKind == JsonValueKind.Object)
            {
                if (platforms.TryGetProperty("windows", out var winObj) && winObj.ValueKind != JsonValueKind.Null && winObj.ValueKind != JsonValueKind.False)
                    return true;
                if (platforms.EnumerateObject().Any()) return false;
            }
        }

        // If the API omits platform flags completely, allow downloadable game types ("default") while excluding web-only ("html").
        var gameType = AccountLibraryClient.Text(game, "type").Trim();
        return !gameType.Equals("html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasApiErrors(JsonElement root, out bool isAuthError)
    {
        isAuthError = false;
        if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() == 0)
            return false;
        foreach (var err in errors.EnumerateArray())
        {
            var text = err.ValueKind == JsonValueKind.String ? err.GetString() ?? "" : "";
            if (text.Contains("invalid key", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
                || text.Contains("expired", StringComparison.OrdinalIgnoreCase)
                || text.Contains("revoked", StringComparison.OrdinalIgnoreCase)
                || text.Contains("scope", StringComparison.OrdinalIgnoreCase))
            {
                isAuthError = true;
            }
        }
        return true;
    }

    private static string? SafeHttpsUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal)) trimmed = "https:" + trimmed;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri : null;
    }

    private async Task<JsonDocument> GetAsync(string url, string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));
        try
        {
            return await AccountLibraryClient.SendJsonAsync(http, request, ct);
        }
        catch (AccountLibraryException error) when (error.Code is "Http401" or "Http403")
        {
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        }
    }
}
