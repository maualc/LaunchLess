using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Friends;
using LaunchLess.Desktop.Services.Offers;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Authenticates with Microsoft / Xbox Live (reusing the official Xbox app OAuth flow) and reads the
/// user's PC Xbox library (TitleHub), PC Game Pass membership tags, and playtime stats (UserStats).
/// Console-only titles and non-game Windows apps are filtered out.
/// </summary>
public sealed class XboxAccountClient(HttpClient http)
{
    public const string SignInRequiredMessage = "Inicia sesión en Xbox antes de importar.";
    internal const string TokenUrl = "https://login.live.com/oauth20_token.srf";
    internal const string UserAuthUrl = "https://user.auth.xboxlive.com/user/authenticate";
    internal const string XstsAuthUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    internal const string TitleHubUrlTemplate = "https://titlehub.xboxlive.com/users/xuid({0})/titles/titlehistory/decoration/achievement,image,detail,scid";
    internal const string UserStatsBatchUrl = "https://userstats.xboxlive.com/batch";
    private const string GamePassListEndpoint = "https://catalog.gamepass.com/sigls/v2";
    private const string GamePassPcListId = "fdd9e2a7-0fee-49f6-ad69-4354098401ff";

    private static readonly HashSet<string> PcDevices = new(StringComparer.OrdinalIgnoreCase)
    {
        "PC", "Win32", "WindowsOneCore", "Windows"
    };

    public async Task<XboxSession> ExchangeCodeAsync(string code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        var (access, refresh) = await RequestMsaTokensAsync(new Dictionary<string, string>
        {
            ["client_id"] = XboxAuthorization.ClientId,
            ["code"] = code,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = XboxAuthorization.RedirectUri.AbsoluteUri,
            ["scope"] = XboxAuthorization.Scope
        }, ct);
        return await AuthorizeAsync(access, refresh, ct);
    }

    public async Task<XboxSession> RefreshSessionAsync(string refreshToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        var (access, refresh) = await RequestMsaTokensAsync(new Dictionary<string, string>
        {
            ["client_id"] = XboxAuthorization.ClientId,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
            ["redirect_uri"] = XboxAuthorization.RedirectUri.AbsoluteUri,
            ["scope"] = XboxAuthorization.Scope
        }, ct);
        return await AuthorizeAsync(access, refresh, ct);
    }

    public async Task<AccountLibrarySnapshot> ReadLibraryAsync(
        XboxSession session,
        CancellationToken ct,
        IProgress<int>? progress = null,
        string? market = null,
        string? locale = null)
    {
        if (session is null || string.IsNullOrWhiteSpace(session.Xuid) || string.IsNullOrWhiteSpace(session.XstsToken))
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);

        progress?.Report(10);
        var resolvedLocale = string.IsNullOrWhiteSpace(locale) ? LocalizationService.CurrentCode : locale;
        var resolvedMarket = string.IsNullOrWhiteSpace(market) ? ResolveMarketFromLocale(resolvedLocale) : market.ToUpperInvariant();

        using var titleDoc = await GetTitleHubAsync(session, resolvedLocale, ct);
        progress?.Report(45);

        var gamePassIds = await TryReadGamePassProductIdsAsync(resolvedMarket, resolvedLocale, ct);
        progress?.Report(65);

        var parsed = ParseTitleHub(titleDoc.RootElement, gamePassIds);
        if (parsed.Count > 0)
        {
            var titleIds = parsed
                .Select(item => item.ProviderNamespace)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var minutesByTitleId = await TryReadMinutesPlayedAsync(session, titleIds, ct);
            if (minutesByTitleId.Count > 0)
            {
                for (var i = 0; i < parsed.Count; i++)
                {
                    var game = parsed[i];
                    if (game.ProviderNamespace is { } tid && minutesByTitleId.TryGetValue(tid, out var minutes) && minutes >= 0)
                    {
                        parsed[i] = game with { PlaytimeSeconds = checked(minutes * 60L) };
                    }
                }
            }
        }

        progress?.Report(100);
        var displayName = string.IsNullOrWhiteSpace(session.Gamertag) ? "Xbox" : session.Gamertag;
        return new AccountLibrarySnapshot("Xbox", session.Xuid, displayName, parsed);
    }

    public static string LaunchUri(string externalIdOrStoreId) =>
        $"xbox://game/{Uri.EscapeDataString(externalIdOrStoreId)}";

    internal static List<AccountLibraryGame> ParseTitleHub(JsonElement root, IReadOnlySet<string>? gamePassProductIds = null)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("titles", out var titles)
            || titles.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Xbox devolvió una biblioteca incompleta. Los datos guardados se conservan.");

        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in titles.EnumerateArray())
        {
            if (title.ValueKind != JsonValueKind.Object) continue;

            var name = AccountLibraryClient.Text(title, "name").Trim();
            var titleId = AccountLibraryClient.Id(title, "titleId").Trim();
            if (name.Length == 0 || titleId.Length == 0 || !titleId.All(char.IsAsciiDigit))
                continue;

            var type = AccountLibraryClient.Text(title, "type").Trim();
            var mediaType = AccountLibraryClient.Text(title, "mediaItemType").Trim();
            if (!IsGameType(type, mediaType)) continue;

            if (!IsPcTitle(title)) continue;

            var pfn = NormalizePfn(AccountLibraryClient.Text(title, "pfn"));
            var storeId = TryExtractStoreId(title);
            var externalId = "xbox:" + titleId;

            DateTimeOffset? lastPlayed = null;
            if (title.TryGetProperty("titleHistory", out var history) && history.ValueKind == JsonValueKind.Object)
            {
                var rawLast = AccountLibraryClient.Text(history, "lastTimePlayed").Trim();
                if (rawLast.Length > 0
                    && DateTimeOffset.TryParse(rawLast, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate)
                    && parsedDate.Year >= 2000)
                {
                    lastPlayed = parsedDate;
                }
            }

            var (coverUrl, backgroundUrl) = ExtractArtwork(title);

            string? managedBy = null;
            if (storeId is not null && gamePassProductIds is not null && gamePassProductIds.Contains(storeId))
                managedBy = "PC Game Pass";
            else if (title.TryGetProperty("gamePass", out var gp) && gp.ValueKind == JsonValueKind.Object
                && gp.TryGetProperty("isGamePass", out var isGp) && isGp.ValueKind == JsonValueKind.True)
                managedBy = "PC Game Pass";

            var evidenceKind = string.Equals(managedBy, "PC Game Pass", StringComparison.OrdinalIgnoreCase)
                ? CopyEvidenceKind.SubscriptionCatalog
                : CopyEvidenceKind.AccountHistoryOnly;

            var catalogItemId = storeId ?? pfn;
            var launchTarget = LaunchUri(storeId ?? titleId);
            var entry = new AccountLibraryGame(
                externalId,
                name,
                launchTarget,
                PlaytimeSeconds: null,
                LastPlayedAtUtc: lastPlayed,
                CoverUrl: coverUrl,
                InstallDirectory: null,
                ProviderNamespace: titleId,
                CatalogItemId: catalogItemId,
                ManagedBy: managedBy,
                BackgroundUrl: backgroundUrl,
                EvidenceKind: evidenceKind);

            if (!games.TryGetValue(externalId, out var existing))
            {
                games[externalId] = entry;
            }
            else
            {
                var mergedManagedBy = existing.ManagedBy ?? entry.ManagedBy;
                var mergedEvidence = existing.EvidenceKind == CopyEvidenceKind.SubscriptionCatalog
                    || entry.EvidenceKind == CopyEvidenceKind.SubscriptionCatalog
                    ? CopyEvidenceKind.SubscriptionCatalog
                    : existing.EvidenceKind ?? entry.EvidenceKind;
                games[externalId] = existing with
                {
                    LastPlayedAtUtc = entry.LastPlayedAtUtc is { } next && (existing.LastPlayedAtUtc is null || next > existing.LastPlayedAtUtc)
                        ? next : existing.LastPlayedAtUtc,
                    CoverUrl = existing.CoverUrl ?? entry.CoverUrl,
                    BackgroundUrl = existing.BackgroundUrl ?? entry.BackgroundUrl,
                    CatalogItemId = existing.CatalogItemId ?? entry.CatalogItemId,
                    ManagedBy = mergedManagedBy,
                    EvidenceKind = mergedEvidence
                };
            }
        }

        return games.Values.ToList();
    }

    internal static Dictionary<string, long> ParseMinutesPlayed(JsonElement root)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("statlistscollection", out var collections)
            || collections.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var collection in collections.EnumerateArray())
        {
            if (collection.ValueKind != JsonValueKind.Object
                || !collection.TryGetProperty("stats", out var stats)
                || stats.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var stat in stats.EnumerateArray())
            {
                if (stat.ValueKind != JsonValueKind.Object) continue;
                var statName = AccountLibraryClient.Text(stat, "name");
                if (!statName.Equals("MinutesPlayed", StringComparison.OrdinalIgnoreCase)) continue;
                var titleId = AccountLibraryClient.Id(stat, "titleid").Trim();
                if (titleId.Length == 0) titleId = AccountLibraryClient.Id(stat, "titleId").Trim();
                var rawValue = AccountLibraryClient.Id(stat, "value").Trim();
                if (titleId.Length == 0 || rawValue.Length == 0) continue;
                if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes >= 0)
                {
                    if (!result.TryGetValue(titleId, out var prev) || minutes > prev)
                        result[titleId] = minutes;
                }
            }
        }

        return result;
    }

    private static bool IsGameType(string type, string mediaItemType)
    {
        if (type.Equals("Game", StringComparison.OrdinalIgnoreCase)) return true;
        if (type.Length == 0 && mediaItemType.Equals("Game", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsPcTitle(JsonElement title)
    {
        if (!title.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var device in devices.EnumerateArray())
        {
            if (device.ValueKind == JsonValueKind.String
                && PcDevices.Contains(device.GetString()?.Trim() ?? ""))
                return true;
        }
        return false;
    }

    private static string? NormalizePfn(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        var bang = trimmed.IndexOf('!');
        if (bang > 0) trimmed = trimmed[..bang];
        return trimmed.Length > 0 ? trimmed : null;
    }

    internal static string? TryExtractStoreId(JsonElement title)
    {
        if (title.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in new[] { "productId", "storeId" })
            {
                var value = AccountLibraryClient.Text(detail, prop).Trim();
                if (IsValidStoreId(value)) return value.ToUpperInvariant();
            }
            if (detail.TryGetProperty("availabilities", out var availabilities) && availabilities.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in availabilities.EnumerateArray())
                {
                    var id = AccountLibraryClient.Text(entry, "ProductId").Trim();
                    if (id.Length == 0) id = AccountLibraryClient.Text(entry, "productId").Trim();
                    if (IsValidStoreId(id)) return id.ToUpperInvariant();
                }
            }
        }
        var topLevel = AccountLibraryClient.Text(title, "productId").Trim();
        return IsValidStoreId(topLevel) ? topLevel.ToUpperInvariant() : null;
    }

    private static bool IsValidStoreId(string? value) =>
        value is { Length: >= 10 and <= 16 } && value.All(char.IsAsciiLetterOrDigit);

    private static (string? CoverUrl, string? BackgroundUrl) ExtractArtwork(JsonElement title)
    {
        string? cover = null;
        string? background = null;

        if (title.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
        {
            foreach (var image in images.EnumerateArray())
            {
                if (image.ValueKind != JsonValueKind.Object) continue;
                var type = AccountLibraryClient.Text(image, "type").Trim();
                var url = SafeHttpsImage(AccountLibraryClient.Text(image, "url"));
                if (url is null) continue;

                if (type is "Poster" or "BoxArt" && cover is null)
                    cover = url;
                else if (type is "SuperHeroArt" or "TitledHeroArt" or "BrandedKeyArt" && background is null)
                    background = url;
            }
        }

        cover ??= SafeHttpsImage(AccountLibraryClient.Text(title, "displayImage"));
        return (cover, background);
    }

    private static string? SafeHttpsImage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal)) trimmed = "https:" + trimmed;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;
    }

    private async Task<(string Access, string Refresh)> RequestMsaTokensAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        if (!response.IsSuccessStatusCode)
            throw new AccountLibraryException($"Microsoft respondió HTTP {(int)response.StatusCode}.", $"Http{(int)response.StatusCode}");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct);
        var root = document.RootElement;
        var access = AccountLibraryClient.Text(root, "access_token");
        var refresh = AccountLibraryClient.Text(root, "refresh_token");
        if (access.Length == 0 || refresh.Length == 0)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
        return (access, refresh);
    }

    private async Task<XboxSession> AuthorizeAsync(string msaAccess, string refresh, CancellationToken ct)
    {
        using var user = new HttpRequestMessage(HttpMethod.Post, UserAuthUrl)
        {
            Content = JsonContent(new
            {
                RelyingParty = "http://auth.xboxlive.com",
                TokenType = "JWT",
                Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "t=" + msaAccess }
            })
        };
        user.Headers.Add("x-xbl-contract-version", "1");
        string userToken;
        using (var userDoc = await SendXboxJsonAsync(user, ct))
            userToken = AccountLibraryClient.Text(userDoc.RootElement, "Token");
        if (userToken.Length == 0)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);

        using var xsts = new HttpRequestMessage(HttpMethod.Post, XstsAuthUrl)
        {
            Content = JsonContent(new
            {
                RelyingParty = "http://xboxlive.com",
                TokenType = "JWT",
                Properties = new { SandboxId = "RETAIL", UserTokens = new[] { userToken } }
            })
        };
        xsts.Headers.Add("x-xbl-contract-version", "1");
        using var xstsDoc = await SendXboxJsonAsync(xsts, ct);
        try { return XboxFriendSource.ParseXsts(xstsDoc.RootElement, refresh); }
        catch (HttpRequestException) { throw new AccountLibrarySignInRequiredException(SignInRequiredMessage); }
    }

    private async Task<JsonDocument> GetTitleHubAsync(XboxSession session, string locale, CancellationToken ct)
    {
        var url = string.Format(CultureInfo.InvariantCulture, TitleHubUrlTemplate, Uri.EscapeDataString(session.Xuid));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyXboxHeaders(request, session, contractVersion: "2", locale);
        return await SendXboxJsonAsync(request, ct);
    }

    private async Task<HashSet<string>> TryReadGamePassProductIdsAsync(string market, string locale, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var url = $"{GamePassListEndpoint}?id={GamePassPcListId}&language={Uri.EscapeDataString(locale)}&market={Uri.EscapeDataString(market)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return set;
            if (response.Content.Headers.ContentLength > 4 * 1024 * 1024) return set;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            foreach (var id in XboxOfferParsing.ParsePassIds(bytes))
                set.Add(id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException) { }
        return set;
    }

    private async Task<Dictionary<string, long>> TryReadMinutesPlayedAsync(XboxSession session, IReadOnlyList<string> titleIds, CancellationToken ct)
    {
        var minutes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var batch in titleIds.Chunk(50))
        {
            try
            {
                var body = new
                {
                    arrangebyfield = "xuid",
                    xuids = new[] { session.Xuid },
                    stats = batch.Select(id => new { name = "MinutesPlayed", titleid = id }).ToArray()
                };
                using var request = new HttpRequestMessage(HttpMethod.Post, UserStatsBatchUrl) { Content = JsonContent(body) };
                ApplyXboxHeaders(request, session, contractVersion: "2", LocalizationService.CurrentCode);
                using var doc = await SendXboxJsonAsync(request, ct);
                foreach (var (tid, value) in ParseMinutesPlayed(doc.RootElement))
                    minutes[tid] = value;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or AccountLibraryException or AccountLibrarySignInRequiredException or JsonException or InvalidOperationException or TaskCanceledException)
            {
                // Playtime enrichment is optional and never fails the library import.
                break;
            }
        }
        return minutes;
    }

    internal static void ApplyXboxHeaders(HttpRequestMessage request, XboxSession session, string contractVersion, string locale)
    {
        request.Headers.TryAddWithoutValidation("Authorization", $"XBL3.0 x={session.UserHash};{session.XstsToken}");
        request.Headers.Add("x-xbl-contract-version", contractVersion);
        request.Headers.Add("x-xbl-client-name", "XboxApp");
        request.Headers.Add("x-xbl-client-type", "UWA");
        request.Headers.Add("x-xbl-client-version", "39.39.22001.0");
        request.Headers.AcceptLanguage.ParseAdd(string.IsNullOrWhiteSpace(locale) ? "en-US" : locale);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));
    }

    private async Task<JsonDocument> SendXboxJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Headers.UserAgent.Count == 0)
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

    private static StringContent JsonContent(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static string ResolveMarketFromLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale)) return "US";
        var dash = locale.IndexOf('-');
        if (dash >= 0 && dash + 1 < locale.Length)
        {
            var region = locale[(dash + 1)..].Trim().ToUpperInvariant();
            if (region.Length == 2 && region.All(char.IsAsciiLetter)) return region;
        }
        return locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? "ES" : "US";
    }
}
