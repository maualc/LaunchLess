using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Storefronts;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxXboxSession(
    string Xuid,
    string Gamertag,
    string UserHash,
    string XstsToken,
    DateTimeOffset XstsExpiresAtUtc,
    string RefreshToken)
{
    public override string ToString() => $"LinuxXboxSession {{ Xuid = {Xuid}, Gamertag = {Gamertag} }}";
}

public sealed record LinuxXboxStoredSession(string Xuid, string Gamertag, string RefreshToken)
{
    public override string ToString() => $"LinuxXboxStoredSession {{ Xuid = {Xuid}, Gamertag = {Gamertag} }}";
}

/// <summary>
/// Cross-platform Linux Microsoft / Xbox Live OAuth client. Supports loopback OAuth (with PKCE) and
/// redirect-code exchange against <c>login.live.com</c>, XBL/XSTS token exchange, TitleHub PC library
/// reading, PC Game Pass tagging, UserStats playtime enrichment, and encrypted session storage via
/// <see cref="ISecretProtector"/> in <see cref="LibraryStore"/>.
/// </summary>
public sealed class LinuxXboxAccountClient(HttpClient http, LibraryStore store, ISecretProtector protector)
{
    public const string ClientId = "000000004C12AE6F";
    public const string Scope = "service::user.auth.xboxlive.com::MBI_SSL";
    public const string PreferenceKey = AccountLibraryPreferenceKeys.XboxSession;
    private const string EntropyScope = "XboxAccountSession/v1";

    public static readonly Uri DesktopRedirectUri = new("https://login.live.com/oauth20_desktop.srf");
    public static Uri DesktopLoginUri => BuildAuthorizeUri(DesktopRedirectUri);

    internal const string AuthorizeBaseUrl = "https://login.live.com/oauth20_authorize.srf";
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

    private sealed record StoredPayload(int Version, string Xuid, string Gamertag, string RefreshToken);

    public static Uri BuildAuthorizeUri(Uri redirectUri, string? codeChallenge = null, string? state = null)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        var query = new StringBuilder();
        query.Append("client_id=").Append(Uri.EscapeDataString(ClientId));
        query.Append("&response_type=code");
        query.Append("&scope=").Append(Uri.EscapeDataString(Scope));
        query.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri.AbsoluteUri));
        query.Append("&display=touch&prompt=select_account");
        if (!string.IsNullOrWhiteSpace(codeChallenge))
            query.Append("&code_challenge=").Append(Uri.EscapeDataString(codeChallenge)).Append("&code_challenge_method=S256");
        if (!string.IsNullOrWhiteSpace(state))
            query.Append("&state=").Append(Uri.EscapeDataString(state));
        return new Uri(AuthorizeBaseUrl + "?" + query);
    }

    public static bool TryGetAuthorizationCode(Uri callback, out string code)
    {
        code = "";
        if (callback is null || !callback.IsAbsoluteUri) return false;
        var isDesktopRedirect = callback.Scheme == Uri.UriSchemeHttps
            && callback.Host.Equals(DesktopRedirectUri.Host, StringComparison.OrdinalIgnoreCase)
            && callback.AbsolutePath.Equals(DesktopRedirectUri.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        var isLoopback = callback.IsLoopback && callback.Scheme == Uri.UriSchemeHttp;
        if (!isDesktopRedirect && !isLoopback) return false;
        var value = HttpUtility.ParseQueryString(callback.Query)["code"];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048) return false;
        code = value.Trim();
        return true;
    }

    public static (string Verifier, string Challenge) CreatePkcePair()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var verifier = Base64UrlEncode(bytes);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return (verifier, Base64UrlEncode(hash));
    }

    public async Task<bool> HasSavedSessionAsync(CancellationToken ct = default) =>
        await GetSavedSessionAsync(ct).ConfigureAwait(false) is not null;

    public async Task<LinuxXboxStoredSession?> GetSavedSessionAsync(CancellationToken ct = default)
    {
        var saved = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(saved)) return null;
        try
        {
            var plain = await protector.UnprotectAsync(Convert.FromBase64String(saved), EntropyScope, ct).ConfigureAwait(false);
            StoredPayload? payload;
            try { payload = JsonSerializer.Deserialize<StoredPayload>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (payload is not { Version: 1 } || string.IsNullOrWhiteSpace(payload.Xuid) || string.IsNullOrWhiteSpace(payload.RefreshToken))
                return null;
            return new LinuxXboxStoredSession(
                payload.Xuid.Trim(),
                string.IsNullOrWhiteSpace(payload.Gamertag) ? "Xbox" : payload.Gamertag.Trim(),
                payload.RefreshToken.Trim());
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    public async Task SaveSessionAsync(LinuxXboxSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var payload = new StoredPayload(
            1,
            session.Xuid.Trim(),
            string.IsNullOrWhiteSpace(session.Gamertag) ? "Xbox" : session.Gamertag.Trim(),
            session.RefreshToken.Trim());
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] encrypted;
        try { encrypted = await protector.ProtectAsync(plain, EntropyScope, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await store.SetPreferenceAsync(PreferenceKey, Convert.ToBase64String(encrypted), ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await store.DisconnectAccountLibraryAsync("Xbox", ct).ConfigureAwait(false);
        await store.DeletePreferencesAsync([PreferenceKey], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an interactive loopback OAuth + PKCE sign-in via <see cref="LinuxLoopbackOAuthListener"/>,
    /// exchanges the authorization code for Xbox Live / XSTS tokens, persists the encrypted refresh token,
    /// and syncs the PC library into <see cref="LibraryStore"/>.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public async Task<AccountLibraryReport> ConnectWithLoopbackAsync(
        LinuxLoopbackOAuthListener listener,
        int loopbackPort = 0,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(listener);
        var (verifier, challenge) = CreatePkcePair();
        var state = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        var callbackPrefix = new Uri($"http://127.0.0.1:{loopbackPort}/xbox/callback");
        var authorizeUri = BuildAuthorizeUri(callbackPrefix, challenge, state);

        var received = await listener.AuthenticateAsync(authorizeUri, callbackPrefix, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Xbox sign-in was canceled or did not complete.");

        var query = HttpUtility.ParseQueryString(received.Query);
        var returnedState = query["state"];
        if (!string.Equals(returnedState, state, StringComparison.Ordinal))
            throw new InvalidOperationException("Xbox sign-in state mismatch. Try signing in again.");
        if (!TryGetAuthorizationCode(received, out var code))
            throw new InvalidOperationException("Xbox did not return an authorization code.");

        var actualRedirect = new Uri($"{received.Scheme}://{received.Authority}{received.AbsolutePath}");
        return await ConnectWithCodeAsync(code, actualRedirect, verifier, progress, ct).ConfigureAwait(false);
    }

    public Task<AccountLibraryReport> ConnectWithCallbackUriAsync(Uri callbackUri, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (!TryGetAuthorizationCode(callbackUri, out var code))
            throw new ArgumentException("Paste the full sign-in redirect address returned by Microsoft/Xbox.", nameof(callbackUri));
        var redirect = new Uri($"{callbackUri.Scheme}://{callbackUri.Authority}{callbackUri.AbsolutePath}");
        return ConnectWithCodeAsync(code, redirect, codeVerifier: null, progress, ct);
    }

    public async Task<AccountLibraryReport> ConnectWithCodeAsync(
        string code,
        Uri? redirectUri = null,
        string? codeVerifier = null,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var session = await ExchangeCodeAsync(code, redirectUri ?? DesktopRedirectUri, codeVerifier, ct).ConfigureAwait(false);
        await SaveSessionAsync(session, ct).ConfigureAwait(false);
        var snapshot = await ReadLibraryAsync(session, ct, progress).ConfigureAwait(false);
        return await store.ApplyAccountLibraryAsync(snapshot, ct).ConfigureAwait(false);
    }

    public async Task<AccountLibraryReport> SyncSavedAsync(IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var saved = await GetSavedSessionAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Sign in to Xbox before syncing the library.");
        var session = await RefreshSessionAsync(saved.RefreshToken, ct).ConfigureAwait(false);
        if (!string.Equals(session.RefreshToken, saved.RefreshToken, StringComparison.Ordinal)
            || !string.Equals(session.Gamertag, saved.Gamertag, StringComparison.Ordinal))
        {
            await SaveSessionAsync(session, ct).ConfigureAwait(false);
        }
        var snapshot = await ReadLibraryAsync(session, ct, progress).ConfigureAwait(false);
        return await store.ApplyAccountLibraryAsync(snapshot, ct).ConfigureAwait(false);
    }

    public async Task<LinuxXboxSession> ExchangeCodeAsync(string code, Uri? redirectUri = null, string? codeVerifier = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Sign in to Xbox before importing.");
        var form = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["code"] = code.Trim(),
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = (redirectUri ?? DesktopRedirectUri).AbsoluteUri,
            ["scope"] = Scope
        };
        if (!string.IsNullOrWhiteSpace(codeVerifier))
            form["code_verifier"] = codeVerifier;
        var (access, refresh) = await RequestMsaTokensAsync(form, ct).ConfigureAwait(false);
        return await AuthorizeAsync(access, refresh, ct).ConfigureAwait(false);
    }

    public async Task<LinuxXboxSession> RefreshSessionAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new InvalidOperationException("Sign in to Xbox before importing.");
        var (access, refresh) = await RequestMsaTokensAsync(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["refresh_token"] = refreshToken.Trim(),
            ["grant_type"] = "refresh_token",
            ["redirect_uri"] = DesktopRedirectUri.AbsoluteUri,
            ["scope"] = Scope
        }, ct).ConfigureAwait(false);
        return await AuthorizeAsync(access, refresh, ct).ConfigureAwait(false);
    }

    public async Task<AccountLibrarySnapshot> ReadLibraryAsync(
        LinuxXboxSession session,
        CancellationToken ct = default,
        IProgress<int>? progress = null,
        string? market = null,
        string? locale = null)
    {
        if (session is null || string.IsNullOrWhiteSpace(session.Xuid) || string.IsNullOrWhiteSpace(session.XstsToken))
            throw new InvalidOperationException("Sign in to Xbox before importing.");

        progress?.Report(10);
        var resolvedLocale = string.IsNullOrWhiteSpace(locale) ? LocalizationService.CurrentCode : locale;
        var resolvedMarket = string.IsNullOrWhiteSpace(market) ? ResolveMarketFromLocale(resolvedLocale) : market.ToUpperInvariant();

        using var titleDoc = await GetTitleHubAsync(session, resolvedLocale, ct).ConfigureAwait(false);
        progress?.Report(45);

        var gamePassIds = await TryReadGamePassProductIdsAsync(resolvedMarket, resolvedLocale, ct).ConfigureAwait(false);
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
            var minutesByTitleId = await TryReadMinutesPlayedAsync(session, titleIds, ct).ConfigureAwait(false);
            if (minutesByTitleId.Count > 0)
            {
                for (var i = 0; i < parsed.Count; i++)
                {
                    var game = parsed[i];
                    if (game.ProviderNamespace is { } tid && minutesByTitleId.TryGetValue(tid, out var minutes) && minutes >= 0)
                        parsed[i] = game with { PlaytimeSeconds = checked(minutes * 60L) };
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
            throw new InvalidOperationException("Xbox returned an incomplete library. Saved data was preserved.");

        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in titles.EnumerateArray())
        {
            if (title.ValueKind != JsonValueKind.Object) continue;
            var name = Text(title, "name").Trim();
            var titleId = Id(title, "titleId").Trim();
            if (name.Length == 0 || titleId.Length == 0 || !titleId.All(char.IsAsciiDigit)) continue;

            var type = Text(title, "type").Trim();
            var mediaType = Text(title, "mediaItemType").Trim();
            if (!IsGameType(type, mediaType)) continue;
            if (!IsPcTitle(title)) continue;

            var pfn = NormalizePfn(Text(title, "pfn"));
            var storeId = TryExtractStoreId(title);
            var externalId = "xbox:" + titleId;

            DateTimeOffset? lastPlayed = null;
            if (title.TryGetProperty("titleHistory", out var history) && history.ValueKind == JsonValueKind.Object)
            {
                var rawLast = Text(history, "lastTimePlayed").Trim();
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

            var entry = new AccountLibraryGame(
                externalId,
                name,
                LaunchUri(storeId ?? titleId),
                PlaytimeSeconds: null,
                LastPlayedAtUtc: lastPlayed,
                CoverUrl: coverUrl,
                InstallDirectory: null,
                ProviderNamespace: titleId,
                CatalogItemId: storeId ?? pfn,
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
                if (!Text(stat, "name").Equals("MinutesPlayed", StringComparison.OrdinalIgnoreCase)) continue;
                var titleId = Id(stat, "titleid").Trim();
                if (titleId.Length == 0) titleId = Id(stat, "titleId").Trim();
                var rawValue = Id(stat, "value").Trim();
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

    internal static LinuxXboxSession ParseXsts(JsonElement root, string refresh)
    {
        var token = Text(root, "Token");
        if (!root.TryGetProperty("DisplayClaims", out var displayClaims)
            || !displayClaims.TryGetProperty("xui", out var xui)
            || xui.ValueKind != JsonValueKind.Array || xui.GetArrayLength() == 0)
            throw new InvalidOperationException("Xbox did not authorize the session.");
        var claims = xui[0];
        var uhs = Text(claims, "uhs");
        var xuid = Text(claims, "xid");
        if (token.Length == 0 || uhs.Length == 0)
            throw new InvalidOperationException("Xbox did not authorize the session.");
        var notAfter = DateTimeOffset.TryParse(Text(root, "NotAfter"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiry)
            ? expiry : DateTimeOffset.UtcNow.AddHours(4);
        return new LinuxXboxSession(xuid.Length == 0 ? "me" : xuid, Text(claims, "gtg"), uhs, token, notAfter, refresh);
    }

    private async Task<(string Access, string Refresh)> RequestMsaTokensAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Sign in to Xbox again; Microsoft rejected the authorization code or session.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Microsoft returned HTTP {(int)response.StatusCode}.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct).ConfigureAwait(false);
        var access = Text(document.RootElement, "access_token");
        var refresh = Text(document.RootElement, "refresh_token");
        if (access.Length == 0 || refresh.Length == 0)
            throw new InvalidOperationException("Microsoft did not return a complete Xbox token response.");
        return (access, refresh);
    }

    private async Task<LinuxXboxSession> AuthorizeAsync(string msaAccess, string refresh, CancellationToken ct)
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
        using (var userDoc = await SendXboxJsonAsync(user, ct).ConfigureAwait(false))
            userToken = Text(userDoc.RootElement, "Token");
        if (userToken.Length == 0)
            throw new InvalidOperationException("Xbox did not return a user authentication token.");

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
        using var xstsDoc = await SendXboxJsonAsync(xsts, ct).ConfigureAwait(false);
        return ParseXsts(xstsDoc.RootElement, refresh);
    }

    private async Task<JsonDocument> GetTitleHubAsync(LinuxXboxSession session, string locale, CancellationToken ct)
    {
        var url = string.Format(CultureInfo.InvariantCulture, TitleHubUrlTemplate, Uri.EscapeDataString(session.Xuid));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyXboxHeaders(request, session, "2", locale);
        return await SendXboxJsonAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<HashSet<string>> TryReadGamePassProductIdsAsync(string market, string locale, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var url = $"{GamePassListEndpoint}?id={GamePassPcListId}&language={Uri.EscapeDataString(locale)}&market={Uri.EscapeDataString(market)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 4 * 1024 * 1024) return set;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            foreach (var id in XboxOfferParsing.ParsePassIds(bytes))
                set.Add(id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException) { }
        return set;
    }

    private async Task<Dictionary<string, long>> TryReadMinutesPlayedAsync(LinuxXboxSession session, IReadOnlyList<string> titleIds, CancellationToken ct)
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
                ApplyXboxHeaders(request, session, "2", LocalizationService.CurrentCode);
                using var doc = await SendXboxJsonAsync(request, ct).ConfigureAwait(false);
                foreach (var (tid, value) in ParseMinutesPlayed(doc.RootElement))
                    minutes[tid] = value;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
            {
                break;
            }
        }
        return minutes;
    }

    private static void ApplyXboxHeaders(HttpRequestMessage request, LinuxXboxSession session, string contractVersion, string locale)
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
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Sign in to Xbox again; your session expired.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Xbox returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > 16 * 1024 * 1024)
            throw new InvalidOperationException("The Xbox response exceeds the maximum supported size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 64 }, ct).ConfigureAwait(false);
    }

    private static bool IsGameType(string type, string mediaItemType) =>
        type.Equals("Game", StringComparison.OrdinalIgnoreCase)
        || (type.Length == 0 && mediaItemType.Equals("Game", StringComparison.OrdinalIgnoreCase));

    private static bool IsPcTitle(JsonElement title)
    {
        if (!title.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var device in devices.EnumerateArray())
        {
            if (device.ValueKind == JsonValueKind.String && PcDevices.Contains(device.GetString()?.Trim() ?? ""))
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

    private static string? TryExtractStoreId(JsonElement title)
    {
        if (title.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in new[] { "productId", "storeId" })
            {
                var value = Text(detail, prop).Trim();
                if (IsValidStoreId(value)) return value.ToUpperInvariant();
            }
            if (detail.TryGetProperty("availabilities", out var availabilities) && availabilities.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in availabilities.EnumerateArray())
                {
                    var id = Text(entry, "ProductId").Trim();
                    if (id.Length == 0) id = Text(entry, "productId").Trim();
                    if (IsValidStoreId(id)) return id.ToUpperInvariant();
                }
            }
        }
        var topLevel = Text(title, "productId").Trim();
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
                var type = Text(image, "type").Trim();
                var url = SafeHttpsImage(Text(image, "url"));
                if (url is null) continue;
                if (type is "Poster" or "BoxArt" && cover is null) cover = url;
                else if (type is "SuperHeroArt" or "TitledHeroArt" or "BrandedKeyArt" && background is null) background = url;
            }
        }
        cover ??= SafeHttpsImage(Text(title, "displayImage"));
        return (cover, background);
    }

    private static string? SafeHttpsImage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal)) trimmed = "https:" + trimmed;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri : null;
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

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Text(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? "" : "";

    private static string Id(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(property, out var val)) return "";
        return val.ValueKind switch
        {
            JsonValueKind.Number => val.GetRawText(),
            JsonValueKind.String => val.GetString() ?? "",
            _ => ""
        };
    }
}
