using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Authentication;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Storefronts;

namespace LaunchLess.Platform.Linux.Cef;

#region Storefront Profile & Session Models

public sealed record CefStorefrontProfile(
    string Provider,
    string DisplayName,
    string ProfileKey,
    Uri LoginUri,
    Uri StoreUri,
    Uri? RefreshUri,
    Uri? ChatUri,
    IReadOnlyList<string> CookieDomains,
    string SessionPreferenceKey,
    string SessionEntropyScope);

public sealed record LinuxStorefrontSession(
    int Version,
    string Provider,
    string ProfileId,
    string? AccountId,
    string? DisplayName,
    DateTimeOffset UpdatedAtUtc,
    bool NeedsVerification = false);

public sealed record LinuxStoredWebCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    bool Secure,
    bool HttpOnly,
    DateTimeOffset? ExpiresUtc,
    CefCookieSameSite SameSite = CefCookieSameSite.Unspecified);

public sealed record LinuxUbisoftWebSession(
    string UserId,
    string Name,
    string Ticket,
    string SessionId,
    string? RememberMeTicket,
    DateTimeOffset? ExpiresAtUtc = null)
{
    public override string ToString() => $"LinuxUbisoftWebSession {{ UserId = {UserId}, Name = {Name} }}";
    public bool HasTicket => !string.IsNullOrWhiteSpace(Ticket) && !string.IsNullOrWhiteSpace(SessionId);
    public bool IsTicketFresh(DateTimeOffset nowUtc, TimeSpan margin) =>
        HasTicket && (ExpiresAtUtc is null || ExpiresAtUtc.Value > nowUtc + margin);
}

public sealed record LinuxBattleNetStoredSession(string AccountId, IReadOnlyList<LinuxStoredWebCookie> Cookies)
{
    public override string ToString() => $"LinuxBattleNetStoredSession {{ AccountId = {AccountId}, Cookies = {Cookies.Count} }}";
}

public sealed record LinuxRockstarStoredSession(string AccountId, string DisplayName, string BearerToken, DateTimeOffset? ExpiresAtUtc)
{
    public override string ToString() => $"LinuxRockstarStoredSession {{ AccountId = {AccountId}, DisplayName = {DisplayName} }}";
}

public sealed record LinuxEaStoredSession(string AccountId, string DisplayName, IReadOnlyList<LinuxStoredWebCookie> Cookies)
{
    public override string ToString() => $"LinuxEaStoredSession {{ AccountId = {AccountId}, Cookies = {Cookies.Count} }}";
}

public sealed class CefStorefrontSignInRequiredException(string provider, string message) : InvalidOperationException(message)
{
    public string Provider { get; } = provider;
}

#endregion

/// <summary>
/// Linux CEF Off-Screen Rendering (OSR) equivalent of Windows <c>StoreAccountLibraryReader</c>,
/// <c>StorefrontSessionManager</c>, and <c>SteamWebSessionParser</c>.
/// Supports isolated storefront web login, authenticated library capture, HttpOnly cookie sync,
/// encrypted persistence via <see cref="ISecretProtector"/>, and Steam Web / Steam Chat capture
/// for EA, Ubisoft, Battle.net, Rockstar, and Steam.
/// </summary>
public sealed class CefStorefrontWebCapture : IDisposable
{
    public const string StorefrontSessionScope = "StorefrontSessions/v1";
    public const string EaSessionPreferenceKey = "ea.webSession.protected.v1";
    public const string EaSessionScope = "EaWebSession/v1";
    public const string UbisoftSessionPreferenceKey = AccountLibraryPreferenceKeys.UbisoftSession;
    public const string UbisoftSessionScope = "UbisoftWebSession/v1";
    public const string BattleNetSessionPreferenceKey = AccountLibraryPreferenceKeys.BattleNetSession;
    public const string BattleNetSessionScope = "BattleNetWebSession/v1";
    public const string RockstarSessionPreferenceKey = "rockstar.webSession.protected.v1";
    public const string RockstarSessionScope = "RockstarWebSession/v1";
    public const string SteamSessionPreferenceKey = CoreSteamCredentialStore.WebSessionPreferenceKey;
    public const string SteamSessionScope = "SteamWebSession/v1";

    public static readonly Uri SteamChatUri = new("https://steamcommunity.com/chat/");

    private const string BrowserUserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36";

    // EA GraphQL & token endpoints (matching Windows EaAccountClient)
    internal const string EaTokenUrl = "https://accounts.ea.com/connect/auth?client_id=ORIGIN_JS_SDK&response_type=token&redirect_uri=nucleus:rest&prompt=none";
    internal const string EaGraphQlUrl = "https://service-aggregation-layer.juno.ea.com/graphql";

    // Ubisoft Connect endpoints (matching Windows UbisoftAccountClient)
    public const string UbisoftSignInAppId = "b8fde481-327d-4031-85ce-7c10a202a700";
    internal static readonly string[] UbisoftLibraryAppIds =
    [
        "f68a4bb5-608a-4ff2-8123-be8ef797e0a6",
        "82b650c0-6cb3-40c0-9f41-25a53b62b206"
    ];
    internal const string UbisoftGraphQlUrl = "https://public-ubiservices.ubi.com/v1/profiles/me/uplay/graphql";
    internal const string UbisoftSessionsUrl = "https://public-ubiservices.ubi.com/v3/profiles/sessions";
    internal const string UbisoftStatscardUrlTemplate = "https://public-ubiservices.ubi.com/v1/profiles/{0}/statscard?spaceId={1}";

    // Battle.net endpoints (matching Windows BattleNetAccountClient)
    internal const string BattleNetStatusUrl = "https://account.battle.net/api/";
    internal const string BattleNetGamesUrl = "https://account.battle.net/api/games-and-subs";
    internal const string BattleNetClassicGamesUrl = "https://account.battle.net/api/classic-games";

    // Rockstar endpoints (matching Windows RockstarAccountClient)
    internal const string RockstarBearerCookieName = "BearerToken";
    internal const string RockstarUserJsonUrl = "https://www.rockstargames.com/auth/get-user.json";
    internal const string RockstarProfileUrl = "https://scapi.rockstargames.com/profile/getprofile";
    internal const string RockstarBasicProfileUrl = "https://scapi.rockstargames.com/profile/getbasicprofile";
    internal const string RockstarProfileByNicknameTemplate = "https://scapi.rockstargames.com/profile/getprofile?nickname={0}&maxFriends=3";
    internal const string RockstarProfileByIdTemplate = "https://scapi.rockstargames.com/profile/getprofile?rockstarId={0}&maxFriends=3";
    internal const string RockstarSessionVerifyUrl = "https://scapi.rockstargames.com/friends/getFriendsFiltered?onlineService=sc&nickname=&pageIndex=0&pageSize=1";
    internal const string RockstarRefreshAccessUrl = "https://socialclub.rockstargames.com/connect/refreshaccess";

    public static IReadOnlyList<CefStorefrontProfile> Profiles { get; } =
    [
        new CefStorefrontProfile(
            Provider: "EA",
            DisplayName: "EA",
            ProfileKey: "storefront-ea",
            LoginUri: new Uri("https://myaccount.ea.com/cp-ui/aboutme/index"),
            StoreUri: new Uri("https://www.ea.com/games"),
            RefreshUri: new Uri("https://www.ea.com/"),
            ChatUri: null,
            CookieDomains: ["ea.com"],
            SessionPreferenceKey: EaSessionPreferenceKey,
            SessionEntropyScope: EaSessionScope),
        new CefStorefrontProfile(
            Provider: "Ubisoft",
            DisplayName: "Ubisoft Connect",
            ProfileKey: "storefront-ubisoft",
            LoginUri: new Uri("https://connect.ubisoft.com/login?appId=" + UbisoftSignInAppId
                + "&genomeId=fbd6791c-a6c6-4206-a75e-77234080b87b&lang=en-US&nextUrl=https:%2F%2Fconnect.ubisoft.com%2Fready"),
            StoreUri: new Uri("https://store.ubisoft.com/"),
            RefreshUri: null,
            ChatUri: null,
            CookieDomains: ["ubisoft.com", "ubi.com"],
            SessionPreferenceKey: UbisoftSessionPreferenceKey,
            SessionEntropyScope: UbisoftSessionScope),
        new CefStorefrontProfile(
            Provider: "BattleNet",
            DisplayName: "Battle.net",
            ProfileKey: "storefront-battlenet",
            LoginUri: new Uri("https://account.battle.net/"),
            StoreUri: new Uri("https://shop.battle.net/"),
            RefreshUri: new Uri("https://account.battle.net/oauth2/authorization/account-settings"),
            ChatUri: null,
            CookieDomains: ["battle.net", "blizzard.com"],
            SessionPreferenceKey: BattleNetSessionPreferenceKey,
            SessionEntropyScope: BattleNetSessionScope),
        new CefStorefrontProfile(
            Provider: "Rockstar",
            DisplayName: "Rockstar Games",
            ProfileKey: "storefront-rockstar",
            LoginUri: new Uri("https://signin.rockstargames.com/signin/user-form?cid=rsg&returnUrl=%2F"),
            StoreUri: new Uri("https://store.rockstargames.com/view-all-games"),
            RefreshUri: new Uri("https://www.rockstargames.com/"),
            ChatUri: null,
            CookieDomains: ["rockstargames.com"],
            SessionPreferenceKey: RockstarSessionPreferenceKey,
            SessionEntropyScope: RockstarSessionScope),
        new CefStorefrontProfile(
            Provider: "Steam",
            DisplayName: "Steam",
            ProfileKey: "storefront-steam",
            LoginUri: new Uri("https://store.steampowered.com/login/"),
            StoreUri: new Uri("https://store.steampowered.com/"),
            RefreshUri: new Uri("https://store.steampowered.com/"),
            ChatUri: SteamChatUri,
            CookieDomains: ["steampowered.com", "steamcommunity.com"],
            SessionPreferenceKey: SteamSessionPreferenceKey,
            SessionEntropyScope: SteamSessionScope)
    ];

    private readonly LibraryStore _store;
    private readonly ISecretProtector _protector;
    private readonly Func<CookieContainer?, HttpClient> _httpClientFactory;
    private readonly CoreSteamCredentialStore _steamCredentials;

    public CefStorefrontWebCapture(
        LibraryStore store,
        ISecretProtector protector,
        Func<CookieContainer?, HttpClient>? httpClientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(protector);
        _store = store;
        _protector = protector;
        _steamCredentials = new CoreSteamCredentialStore(store, protector);
        _httpClientFactory = httpClientFactory ?? CreateDefaultHttpClient;
    }

    public static CefStorefrontProfile GetProfile(string provider) =>
        FindProfile(provider) ?? throw new ArgumentException($"Unsupported CEF storefront provider '{provider}'.", nameof(provider));

    public static CefStorefrontProfile? FindProfile(string provider) =>
        Profiles.FirstOrDefault(p => p.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));

    public static bool Supports(string provider) => FindProfile(provider) is not null;

    /// <summary>Evaluates whether a navigation inside a storefront CEF session is allowed by <see cref="StoreNavigationPolicy"/>.</summary>
    public static StoreNavigationDecision EvaluateNavigation(string provider, Uri? destination) =>
        StoreNavigationPolicy.Classify(provider, destination);

    public static bool CanCheckSignIn(string provider, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || EvaluateNavigation(provider, uri) != StoreNavigationDecision.AllowOfficialPage)
            return false;
        var path = uri.AbsolutePath;
        if (path.Contains("login", StringComparison.OrdinalIgnoreCase)
            || path.Contains("signin", StringComparison.OrdinalIgnoreCase)
            || path.Contains("challenge", StringComparison.OrdinalIgnoreCase)) return false;
        return provider switch
        {
            "Steam" => uri.Host is "store.steampowered.com" or "steamcommunity.com",
            "Ubisoft" => uri.Host == "connect.ubisoft.com" && path.StartsWith("/ready", StringComparison.OrdinalIgnoreCase),
            "EA" => uri.Host is "myaccount.ea.com" or "www.ea.com",
            "BattleNet" => uri.Host == "account.battle.net",
            "Rockstar" => uri.Host is "socialclub.rockstargames.com" or "www.rockstargames.com" or "signin.rockstargames.com",
            _ => false
        };
    }

    public static Func<Uri, bool> CreateNavigationFilter(string provider) =>
        uri => EvaluateNavigation(provider, uri) is StoreNavigationDecision.AllowOfficialPage
            or StoreNavigationDecision.OpenVerifiedFederatedPopup
            or StoreNavigationDecision.CaptureAuthorization;

    /// <summary>
    /// Opens an isolated CEF OSR browser session for the requested storefront (login, store browsing, or Steam Chat).
    /// </summary>
    public Task<CefWebSession> OpenStorefrontSessionAsync(
        CefOffscreenRuntime runtime,
        string provider,
        Uri? initialUri = null,
        int width = 1280,
        int height = 800,
        float scaleFactor = 1.0f,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var profile = GetProfile(provider);
        return runtime.CreateSessionAsync(
            profile.ProfileKey,
            initialUri ?? profile.LoginUri,
            width,
            height,
            scaleFactor,
            CreateNavigationFilter(profile.Provider),
            ct);
    }

    /// <summary>Opens Steam Chat inside the shared isolated <c>storefront-steam</c> CEF profile.</summary>
    public Task<CefWebSession> OpenSteamChatSessionAsync(
        CefOffscreenRuntime runtime,
        int width = 1280,
        int height = 800,
        float scaleFactor = 1.0f,
        CancellationToken ct = default) =>
        OpenStorefrontSessionAsync(runtime, "Steam", SteamChatUri, width, height, scaleFactor, ct);

    #region Capture & Import Entry Points

    /// <summary>
    /// Captures the authenticated library from an active <see cref="ICefWebSession"/> for EA, Ubisoft, Battle.net, or Rockstar,
    /// persists encrypted session metadata in <see cref="LibraryStore"/> via <see cref="ISecretProtector"/>,
    /// and imports/updates owned games into <see cref="LibraryStore"/>.
    /// </summary>
    public async Task<AccountLibraryReport> CaptureAndImportStorefrontAsync(
        string provider,
        ICefWebSession session,
        bool interactive = true,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var profile = GetProfile(provider);
        if (profile.Provider.Equals("Steam", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use CaptureSteamWebSessionAsync for Steam web sessions.", nameof(provider));

        var snapshot = profile.Provider switch
        {
            "EA" => await CaptureEaAsync(session, interactive, progress, ct).ConfigureAwait(false),
            "Ubisoft" => await CaptureUbisoftAsync(session, interactive, progress, ct).ConfigureAwait(false),
            "BattleNet" => await CaptureBattleNetAsync(session, interactive, progress, ct).ConfigureAwait(false),
            "Rockstar" => await CaptureRockstarAsync(session, interactive, progress, ct).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unsupported storefront provider '{provider}'.", nameof(provider))
        };

        await SaveStorefrontSessionMetadataAsync(
            new LinuxStorefrontSession(1, profile.Provider, profile.ProfileKey, snapshot.AccountId, snapshot.DisplayName, DateTimeOffset.UtcNow),
            ct).ConfigureAwait(false);

        return await _store.ApplyAccountLibraryAsync(snapshot, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Captures an authenticated Steam web session from a CEF session (reading <c>#application_config</c> and
    /// HttpOnly <c>steamLoginSecure</c> / <c>steamcommunity.com</c> cookies) and persists it via
    /// <see cref="CoreSteamCredentialStore"/> using the same preference keys as Windows.
    /// </summary>
    public async Task<CoreSteamWebSession> CaptureSteamWebSessionAsync(
        ICefWebSession session,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var profile = GetProfile("Steam");

        var probeJson = await session.EvaluateJavaScriptAsync(SteamConfigProbeScript, ct: ct).ConfigureAwait(false);
        var allCookies = await session.GetCookiesAsync(url: null, includeHttpOnly: true, ct: ct).ConfigureAwait(false);
        var parsed = ParseSteamWebSession(probeJson, allCookies, profile.ProfileKey)
            ?? throw new CefStorefrontSignInRequiredException("Steam", "Sign in to Steam before capturing the web session.");

        await _steamCredentials.SaveWebSessionAsync(parsed, ct).ConfigureAwait(false);
        await SaveStorefrontSessionMetadataAsync(
            new LinuxStorefrontSession(1, "Steam", profile.ProfileKey, parsed.AccountId, parsed.DisplayName, DateTimeOffset.UtcNow),
            ct).ConfigureAwait(false);

        return parsed;
    }

    /// <summary>Returns whether the active CEF Steam session already carries a valid <c>steamLoginSecure</c> cookie for Steam Chat.</summary>
    public static async Task<bool> IsSteamChatAuthenticatedAsync(ICefWebSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var cookies = await session.GetCookiesAsync("https://steamcommunity.com/", includeHttpOnly: true, ct).ConfigureAwait(false);
        return cookies.Any(c =>
            string.Equals(c.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)
            && MatchesDomain(c.Domain, "steamcommunity.com")
            && TryParseSteamLoginSecure(c.Value, out _, out _));
    }

    #endregion

    #region Encrypted Session Metadata Storage (ISecretProtector)

    public static string StorefrontSessionPreferenceKey(string provider) =>
        $"storefront.{provider.Trim().ToLowerInvariant()}.session.protected.v1";

    public async Task<LinuxStorefrontSession?> GetStorefrontSessionMetadataAsync(string provider, CancellationToken ct = default)
    {
        var profile = GetProfile(provider);
        return await UnprotectJsonPreferenceAsync<LinuxStorefrontSession>(
            StorefrontSessionPreferenceKey(profile.Provider), StorefrontSessionScope, ct).ConfigureAwait(false);
    }

    public Task SaveStorefrontSessionMetadataAsync(LinuxStorefrontSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ProtectJsonPreferenceAsync(StorefrontSessionPreferenceKey(session.Provider), StorefrontSessionScope, session, ct);
    }

    public Task<LinuxUbisoftWebSession?> GetSavedUbisoftSessionAsync(CancellationToken ct = default) =>
        UnprotectJsonPreferenceAsync<LinuxUbisoftWebSession>(UbisoftSessionPreferenceKey, UbisoftSessionScope, ct);

    public Task SaveUbisoftSessionAsync(LinuxUbisoftWebSession session, CancellationToken ct = default) =>
        ProtectJsonPreferenceAsync(UbisoftSessionPreferenceKey, UbisoftSessionScope, session, ct);

    public Task<LinuxBattleNetStoredSession?> GetSavedBattleNetSessionAsync(CancellationToken ct = default) =>
        UnprotectJsonPreferenceAsync<LinuxBattleNetStoredSession>(BattleNetSessionPreferenceKey, BattleNetSessionScope, ct);

    public Task SaveBattleNetSessionAsync(string accountId, IReadOnlyList<LinuxStoredWebCookie> cookies, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var filtered = cookies
            .Where(c => !string.IsNullOrWhiteSpace(c.Name)
                && (MatchesDomain(c.Domain, "battle.net") || MatchesDomain(c.Domain, "blizzard.com"))
                && (c.ExpiresUtc is null || c.ExpiresUtc > now))
            .Take(128)
            .ToArray();
        return ProtectJsonPreferenceAsync(
            BattleNetSessionPreferenceKey,
            BattleNetSessionScope,
            new LinuxBattleNetStoredSession(accountId, filtered),
            ct);
    }

    public Task<LinuxRockstarStoredSession?> GetSavedRockstarSessionAsync(CancellationToken ct = default) =>
        UnprotectJsonPreferenceAsync<LinuxRockstarStoredSession>(RockstarSessionPreferenceKey, RockstarSessionScope, ct);

    public Task SaveRockstarSessionAsync(LinuxRockstarStoredSession session, CancellationToken ct = default) =>
        ProtectJsonPreferenceAsync(RockstarSessionPreferenceKey, RockstarSessionScope, session, ct);

    public Task<LinuxEaStoredSession?> GetSavedEaSessionAsync(CancellationToken ct = default) =>
        UnprotectJsonPreferenceAsync<LinuxEaStoredSession>(EaSessionPreferenceKey, EaSessionScope, ct);

    public Task SaveEaSessionAsync(string accountId, string displayName, IReadOnlyList<LinuxStoredWebCookie> cookies, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var filtered = cookies
            .Where(c => !string.IsNullOrWhiteSpace(c.Name)
                && MatchesDomain(c.Domain, "ea.com")
                && (c.ExpiresUtc is null || c.ExpiresUtc > now))
            .Take(128)
            .ToArray();
        return ProtectJsonPreferenceAsync(
            EaSessionPreferenceKey,
            EaSessionScope,
            new LinuxEaStoredSession(accountId, displayName, filtered),
            ct);
    }

    public async Task DisconnectStorefrontAsync(string provider, CefOffscreenRuntime? runtime = null, CancellationToken ct = default)
    {
        var profile = GetProfile(provider);
        await _store.DeletePreferencesAsync([
            profile.SessionPreferenceKey,
            StorefrontSessionPreferenceKey(profile.Provider)
        ], ct).ConfigureAwait(false);

        if (profile.Provider.Equals("Steam", StringComparison.OrdinalIgnoreCase))
            await _steamCredentials.RemoveWebSessionAsync(ct).ConfigureAwait(false);
        else
            await _store.DisconnectAccountLibraryAsync(profile.Provider, ct).ConfigureAwait(false);

        if (runtime is not null)
            await runtime.ClearProfileDataAsync(profile.ProfileKey, ct).ConfigureAwait(false);
    }

    private async Task ProtectJsonPreferenceAsync<T>(string key, string scope, T payload, CancellationToken ct)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] encrypted;
        try { encrypted = await _protector.ProtectAsync(plain, scope, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await _store.SetPreferenceAsync(key, Convert.ToBase64String(encrypted), ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    private async Task<T?> UnprotectJsonPreferenceAsync<T>(string key, string scope, CancellationToken ct) where T : class
    {
        var saved = await _store.GetPreferenceAsync(key, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(saved)) return null;
        try
        {
            var plain = await _protector.UnprotectAsync(Convert.FromBase64String(saved), scope, ct).ConfigureAwait(false);
            try { return JsonSerializer.Deserialize<T>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    #endregion

    #region EA Capture

    private const string EaIdentityQuery = "query GetUserPlayer { me { pd player { pd psd displayName } } }";
    private const string EaOwnedGamesQuery = """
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
    private const string EaRecentGamesQuery = """
        query GetRecentGames($gameSlugs: [String!]!) {
          me {
            recentGames(gameSlugs: $gameSlugs) {
              items {
                gameSlug
                lastSessionEndDate
                totalPlayTimeSeconds
              }
            }
          }
        }
        """;

    private static readonly HashSet<string> EaSubscriptionMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "VAULT", "XGP_VAULT", "STEAM_VAULT", "STEAM_SUBSCRIPTION", "EPIC_VAULT"
    };

    private async Task<AccountLibrarySnapshot> CaptureEaAsync(
        ICefWebSession session,
        bool interactive,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        try
        {
            return await CaptureEaCoreAsync(session, progress, ct).ConfigureAwait(false);
        }
        catch (CefStorefrontSignInRequiredException) when (!interactive)
        {
            await session.NavigateAndWaitAsync(new Uri("https://www.ea.com/"), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            await Task.Delay(1200, ct).ConfigureAwait(false);
            return await CaptureEaCoreAsync(session, progress, ct).ConfigureAwait(false);
        }
    }

    private async Task<AccountLibrarySnapshot> CaptureEaCoreAsync(ICefWebSession session, IProgress<int>? progress, CancellationToken ct)
    {
        progress?.Report(5);
        var (cookies, initialMap) = await BuildCookieContainerFromSessionAsync(session, ["ea.com"], ct).ConfigureAwait(false);
        using var http = _httpClientFactory(cookies);
        try
        {
            using var tokenReq = new HttpRequestMessage(HttpMethod.Get, EaTokenUrl);
            tokenReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var tokenDoc = await SendJsonAsync(http, tokenReq, "EA", ct).ConfigureAwait(false);
            var accessToken = Text(tokenDoc.RootElement, "access_token");
            if (accessToken.Length == 0)
                throw new CefStorefrontSignInRequiredException("EA", "Sign in to EA before importing.");

            using var idDoc = await QueryEaGraphQlAsync(http, accessToken, EaIdentityQuery, null, ct).ConfigureAwait(false);
            var me = idDoc.RootElement.GetProperty("data").GetProperty("me");
            var accountId = Id(me, "pd");
            var displayName = me.TryGetProperty("player", out var p) ? Text(p, "displayName") : "";
            if (accountId.Length == 0) throw new InvalidOperationException("EA did not return account identity.");
            if (displayName.Length == 0) displayName = "EA";

            var games = new Dictionary<string, AccountLibraryGame>(StringComparer.Ordinal);
            var slugToGameIds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var next = "0";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 0; page < 50; page++)
            {
                if (!seen.Add(next)) throw new InvalidOperationException("EA returned a duplicate library cursor.");
                var variables = new Dictionary<string, object?>
                {
                    ["next"] = next,
                    ["limit"] = 100,
                    ["type"] = new[] { "DIGITAL_FULL_GAME", "PACKAGED_FULL_GAME" },
                    ["storefronts"] = new[] { "EA" },
                    ["platforms"] = new[] { "PC" }
                };
                using var doc = await QueryEaGraphQlAsync(http, accessToken, EaOwnedGamesQuery, variables, ct).ConfigureAwait(false);
                var (pageGames, nextCursor, pageSlugs) = ParseEaOwnedGamesPage(doc.RootElement);
                foreach (var g in pageGames) games.TryAdd(g.Id, g);
                foreach (var (slug, gameIds) in pageSlugs)
                {
                    if (!slugToGameIds.TryGetValue(slug, out var list)) slugToGameIds[slug] = list = [];
                    foreach (var gid in gameIds)
                        if (!list.Contains(gid, StringComparer.Ordinal)) list.Add(gid);
                }
                progress?.Report(Math.Min(75, 15 + page * 15));
                if (string.IsNullOrEmpty(nextCursor)) break;
                next = nextCursor;
            }

            // Optional playtime enrichment
            foreach (var chunk in slugToGameIds.Keys.Chunk(25))
            {
                try
                {
                    using var recentDoc = await QueryEaGraphQlAsync(http, accessToken, EaRecentGamesQuery,
                        new Dictionary<string, object?> { ["gameSlugs"] = chunk }, ct).ConfigureAwait(false);
                    foreach (var (slug, seconds, lastPlayed) in ParseEaRecentGames(recentDoc.RootElement))
                    {
                        if (!slugToGameIds.TryGetValue(slug, out var targetIds)) continue;
                        foreach (var gid in targetIds)
                        {
                            if (!games.TryGetValue(gid, out var existing)) continue;
                            games[gid] = existing with
                            {
                                PlaytimeSeconds = seconds ?? existing.PlaytimeSeconds,
                                LastPlayedAtUtc = lastPlayed ?? existing.LastPlayedAtUtc
                            };
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            await PersistChangedCookiesToSessionAsync(session, cookies, initialMap, ["ea.com"], "https://www.ea.com/", ct).ConfigureAwait(false);
            await SaveEaSessionAsync(accountId, displayName, ExtractStoredCookies(cookies, ["ea.com"]), ct).ConfigureAwait(false);
            progress?.Report(100);
            return new AccountLibrarySnapshot("EA", accountId, displayName, games.Values.ToArray());
        }
        finally
        {
            await PersistChangedCookiesToSessionAsync(session, cookies, initialMap, ["ea.com"], "https://www.ea.com/", ct).ConfigureAwait(false);
        }
    }

    internal static (List<AccountLibraryGame> Games, string NextCursor, Dictionary<string, List<string>> Slugs) ParseEaOwnedGamesPage(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("me", out var me) || me.ValueKind != JsonValueKind.Object
            || !me.TryGetProperty("ownedGameProducts", out var products) || products.ValueKind != JsonValueKind.Object
            || !products.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("EA returned an incomplete library page.");

        var games = new List<AccountLibraryGame>();
        var slugs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            var offerId = Text(item, "originOfferId");
            if (offerId.Length == 0 || !item.TryGetProperty("product", out var product) || product.ValueKind != JsonValueKind.Object) continue;
            if (product.TryGetProperty("trialDetails", out var trial) && trial.ValueKind == JsonValueKind.Object
                && Text(trial, "trialType").Length > 0) continue;
            var baseItem = product.TryGetProperty("baseItem", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
            var gameType = Text(baseItem, "gameType");
            if (gameType.Length > 0 && !gameType.Equals("BASE_GAME", StringComparison.OrdinalIgnoreCase)) continue;
            if (product.TryGetProperty("gameProductUser", out var user) && user.ValueKind == JsonValueKind.Object)
            {
                if (Text(user, "status").Equals("DISABLED", StringComparison.OrdinalIgnoreCase)) continue;
                if (user.TryGetProperty("gameProductUserTrial", out var userTrial) && userTrial.ValueKind == JsonValueKind.Object) continue;
                if (user.TryGetProperty("ownershipMethods", out var methods) && methods.ValueKind == JsonValueKind.Array && methods.GetArrayLength() > 0
                    && methods.EnumerateArray().All(m => m.ValueKind == JsonValueKind.String && EaSubscriptionMethods.Contains(m.GetString()!)))
                    continue;
            }
            var title = Text(baseItem, "title");
            if (title.Length == 0) title = Text(product, "name");
            if (title.Length == 0) continue;
            var slug = Text(baseItem, "baseGameSlug");
            if (slug.Length == 0) slug = Text(product, "gameSlug");
            if (slug.Length == 0) slug = offerId;
            var gameId = "ea-game:" + slug;
            games.Add(new AccountLibraryGame(gameId, title.Trim(), $"origin2://game/launch?offerIds={Uri.EscapeDataString(offerId)}&autoDownload=1"));

            foreach (var candidate in new[] { Text(product, "gameSlug").Trim(), Text(baseItem, "baseGameSlug").Trim() })
            {
                if (candidate.Length == 0) continue;
                if (!slugs.TryGetValue(candidate, out var list)) slugs[candidate] = list = [];
                if (!list.Contains(gameId, StringComparer.Ordinal)) list.Add(gameId);
            }
        }
        return (games, Text(products, "next"), slugs);
    }

    internal static IReadOnlyList<(string GameSlug, long? PlaytimeSeconds, DateTimeOffset? LastPlayedAtUtc)> ParseEaRecentGames(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("me", out var me) || me.ValueKind != JsonValueKind.Object
            || !me.TryGetProperty("recentGames", out var recent) || recent.ValueKind != JsonValueKind.Object
            || !recent.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        var results = new List<(string, long?, DateTimeOffset?)>();
        foreach (var item in items.EnumerateArray())
        {
            var slug = Text(item, "gameSlug").Trim();
            if (slug.Length == 0) continue;
            long? seconds = null;
            if (item.TryGetProperty("totalPlayTimeSeconds", out var raw)
                && ((raw.ValueKind == JsonValueKind.Number && raw.TryGetInt64(out var parsedLong) && parsedLong >= 0)
                    || (raw.ValueKind == JsonValueKind.String && long.TryParse(raw.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedLong) && parsedLong >= 0)))
                seconds = parsedLong;
            var lastPlayed = ParseUtcDate(Text(item, "lastSessionEndDate"));
            if (seconds is not null || lastPlayed is not null)
                results.Add((slug, seconds, lastPlayed));
        }
        return results;
    }

    private static async Task<JsonDocument> QueryEaGraphQlAsync(HttpClient http, string token, string query, object? variables, CancellationToken ct)
    {
        var payload = variables is null
            ? JsonSerializer.Serialize(new { query })
            : JsonSerializer.Serialize(new { query, variables });
        using var req = new HttpRequestMessage(HttpMethod.Post, EaGraphQlUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await SendJsonAsync(http, req, "EA", ct).ConfigureAwait(false);
    }

    #endregion

    #region Ubisoft Capture

    internal const string UbisoftStorageScript = """
        (() => {
          try {
            let login = null, remember = null;
            for (let i = 0; i < localStorage.length; i++) {
              const key = localStorage.key(i);
              if (/loginData$/i.test(key)) login = localStorage.getItem(key);
              else if (/rememberMe$/i.test(key)) remember = localStorage.getItem(key);
            }
            return JSON.stringify({ login, remember });
          } catch (e) { return null; }
        })()
        """;

    private const string UbisoftOwnedGamesQuery = """
        query AllGames {
          viewer {
            id
            ownedGames: games(filterBy: {isOwned: true}) {
              totalCount
              nodes {
                id
                spaceId
                name
                viewer { meta { id ownedPlatformGroups { id name type } } }
              }
            }
          }
        }
        """;

    private async Task<AccountLibrarySnapshot> CaptureUbisoftAsync(
        ICefWebSession session,
        bool interactive,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        progress?.Report(5);
        var webSession = await ReadUbisoftSessionFromBrowserAsync(session, interactive, ct).ConfigureAwait(false)
            ?? await GetSavedUbisoftSessionAsync(ct).ConfigureAwait(false)
            ?? throw new CefStorefrontSignInRequiredException("Ubisoft", "Sign in to Ubisoft Connect before importing.");

        using var http = _httpClientFactory(null);
        var current = webSession;
        foreach (var appId in UbisoftLibraryAppIds)
        {
            if (current.IsTicketFresh(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)))
            {
                try
                {
                    using var doc = await QueryUbisoftGraphQlAsync(http, appId, current.Ticket, current.SessionId, ct).ConfigureAwait(false);
                    await SaveUbisoftSessionAsync(current, ct).ConfigureAwait(false);
                    progress?.Report(100);
                    return ParseUbisoftLibrary(doc.RootElement, current);
                }
                catch (CefStorefrontSignInRequiredException) { }

                try
                {
                    var exchanged = await CreateUbisoftSessionAsync(http, appId, "Ubi_v1 t=" + current.Ticket, null, ct).ConfigureAwait(false);
                    using var doc = await QueryUbisoftGraphQlAsync(http, appId, exchanged.Ticket, exchanged.SessionId, ct).ConfigureAwait(false);
                    await SaveUbisoftSessionAsync(current, ct).ConfigureAwait(false);
                    progress?.Report(100);
                    return ParseUbisoftLibrary(doc.RootElement, current);
                }
                catch (CefStorefrontSignInRequiredException) { }
            }

            if (!string.IsNullOrWhiteSpace(current.RememberMeTicket))
            {
                try
                {
                    var renewed = await CreateUbisoftSessionAsync(http, appId, "rm_v1 t=" + current.RememberMeTicket, new { rememberMe = true }, ct).ConfigureAwait(false);
                    current = current with
                    {
                        UserId = renewed.UserId.Length > 0 ? renewed.UserId : current.UserId,
                        Name = renewed.Name.Length > 0 ? renewed.Name : current.Name,
                        Ticket = renewed.Ticket,
                        SessionId = renewed.SessionId,
                        RememberMeTicket = renewed.RememberMeTicket ?? current.RememberMeTicket,
                        ExpiresAtUtc = renewed.ExpiresAtUtc ?? DateTimeOffset.UtcNow.AddHours(2)
                    };
                    await SaveUbisoftSessionAsync(current, ct).ConfigureAwait(false);
                    using var doc = await QueryUbisoftGraphQlAsync(http, appId, current.Ticket, current.SessionId, ct).ConfigureAwait(false);
                    progress?.Report(100);
                    return ParseUbisoftLibrary(doc.RootElement, current);
                }
                catch (CefStorefrontSignInRequiredException) { }
            }
        }

        throw new CefStorefrontSignInRequiredException("Ubisoft", "Sign in to Ubisoft Connect before importing.");
    }

    private static async Task<LinuxUbisoftWebSession?> ReadUbisoftSessionFromBrowserAsync(ICefWebSession session, bool interactive, CancellationToken ct)
    {
        if (!Uri.TryCreate(session.CurrentUrl, UriKind.Absolute, out var currentUri)
            || !currentUri.Host.Equals("connect.ubisoft.com", StringComparison.OrdinalIgnoreCase))
        {
            if (interactive) return null;
            await session.NavigateAndWaitAsync(GetProfile("Ubisoft").LoginUri, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }

        var raw = await session.EvaluateJavaScriptAsync(UbisoftStorageScript, ct: ct).ConfigureAwait(false);
        return ParseUbisoftStoragePayload(raw);
    }

    public static LinuxUbisoftWebSession? ParseUbisoftStoragePayload(string? storagePayloadJson)
    {
        if (string.IsNullOrWhiteSpace(storagePayloadJson) || storagePayloadJson.Length > 64 * 1024)
            return null;
        try
        {
            using var stored = JsonDocument.Parse(storagePayloadJson);
            var root = stored.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var login = root.TryGetProperty("login", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            var remember = root.TryGetProperty("remember", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return ParseUbisoftLoginData(login, remember);
        }
        catch (JsonException) { return null; }
    }

    public static LinuxUbisoftWebSession? ParseUbisoftLoginData(string? loginData, string? rememberMe = null)
    {
        if (string.IsNullOrWhiteSpace(loginData) || loginData.Length > 64 * 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(loginData);
            var root = doc.RootElement;
            var ticket = Text(root, "ticket");
            var sessionId = Text(root, "sessionId");
            var userId = Text(root, "userId");
            if (userId.Length == 0) return null;
            var name = Text(root, "nameOnPlatform");
            var remember = Text(root, "rememberMeTicket");
            if (remember.Length == 0 && !string.IsNullOrWhiteSpace(rememberMe) && rememberMe.Length < 16 * 1024)
            {
                try
                {
                    using var remDoc = JsonDocument.Parse(rememberMe);
                    remember = remDoc.RootElement.ValueKind == JsonValueKind.String
                        ? remDoc.RootElement.GetString() ?? ""
                        : Text(remDoc.RootElement, "rememberMeTicket");
                }
                catch (JsonException) { remember = rememberMe.Trim('"'); }
            }
            if ((ticket.Length == 0 || sessionId.Length == 0) && remember.Length == 0) return null;
            var expiration = ParseUtcDate(Text(root, "expiration"));
            return new LinuxUbisoftWebSession(userId, name.Length > 0 ? name : "Ubisoft", ticket, sessionId,
                remember.Length > 0 ? remember : null, expiration);
        }
        catch (JsonException) { return null; }
    }

    internal static AccountLibrarySnapshot ParseUbisoftLibrary(JsonElement root, LinuxUbisoftWebSession session)
    {
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("viewer", out var viewer) || viewer.ValueKind != JsonValueKind.Object
            || !viewer.TryGetProperty("ownedGames", out var owned) || owned.ValueKind != JsonValueKind.Object
            || !owned.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Ubisoft returned an incomplete library response.");

        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes.EnumerateArray())
        {
            var spaceId = Id(node, "spaceId");
            if (spaceId.Length == 0) spaceId = Id(node, "id");
            var title = Text(node, "name").Trim();
            if (spaceId.Length == 0 || title.Length == 0 || !UbisoftOwnsOnPc(node)) continue;
            games.TryAdd("uplay-space:" + spaceId, new AccountLibraryGame("uplay-space:" + spaceId, title, "uplay://"));
        }
        return new AccountLibrarySnapshot("Ubisoft", session.UserId, session.Name, games.Values.ToArray());
    }

    private static bool UbisoftOwnsOnPc(JsonElement node)
    {
        if (!node.TryGetProperty("viewer", out var viewer) || viewer.ValueKind != JsonValueKind.Object
            || !viewer.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("ownedPlatformGroups", out var groups)) return false;
        return ReadUbisoftPlatformTypes(groups).Any(t => t.Equals("PC", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> ReadUbisoftPlatformTypes(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().SelectMany(ReadUbisoftPlatformTypes),
        JsonValueKind.Object => [Text(value, "type")],
        _ => []
    };

    private static async Task<JsonDocument> QueryUbisoftGraphQlAsync(HttpClient http, string appId, string ticket, string sessionId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, UbisoftGraphQlUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { operationName = "AllGames", query = UbisoftOwnedGamesQuery, variables = new { } }),
                Encoding.UTF8, "application/json")
        };
        AddUbisoftHeaders(req, appId, "Ubi_v1 t=" + ticket);
        req.Headers.Add("Ubi-SessionId", sessionId);
        return await SendJsonAsync(http, req, "Ubisoft", ct).ConfigureAwait(false);
    }

    private static async Task<LinuxUbisoftWebSession> CreateUbisoftSessionAsync(HttpClient http, string appId, string authorization, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, UbisoftSessionsUrl)
        {
            Content = new StringContent(body is null ? "{}" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        AddUbisoftHeaders(req, appId, authorization);
        using var doc = await SendJsonAsync(http, req, "Ubisoft", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var ticket = Text(root, "ticket");
        var sid = Text(root, "sessionId");
        if (ticket.Length == 0 || sid.Length == 0)
            throw new CefStorefrontSignInRequiredException("Ubisoft", "Ubisoft rejected the session.");
        var userId = Text(root, "userId");
        if (userId.Length == 0) userId = Text(root, "profileId");
        var name = Text(root, "nameOnPlatform");
        var remember = Text(root, "rememberMeTicket");
        return new LinuxUbisoftWebSession(userId, name, ticket, sid, remember.Length > 0 ? remember : null, ParseUtcDate(Text(root, "expiration")));
    }

    private static void AddUbisoftHeaders(HttpRequestMessage request, string appId, string authorization)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.Add("Ubi-AppId", appId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Origin", "https://connect.ubisoft.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://connect.ubisoft.com/");
    }

    #endregion

    #region Battle.net Capture

    private static readonly string[] BattleNetInactiveStates =
        ["TRIAL", "BANNED", "SUSPENDED", "CLOSED", "CANCELLED", "EXPIRED", "LOCKED"];

    private sealed record BattleNetTitleEntry(string Code, long? TitleId, string Name, bool IsClassic = false);

    private static readonly BattleNetTitleEntry[] BattleNetKnownProducts =
    [
        new("WoW", 5730135, "World of Warcraft"),
        new("D3", 17459, "Diablo III"),
        new("S2", 21298, "StarCraft II"),
        new("S1", 21297, "StarCraft"),
        new("WTCG", 1465140039, "Hearthstone"),
        new("Hero", 1214607983, "Heroes of the Storm"),
        new("Pro", 5272175, "Overwatch 2"),
        new("VIPR", 1447645266, "Call of Duty: Black Ops 4"),
        new("ODIN", 1329875278, "Call of Duty: Modern Warfare"),
        new("LAZR", 1279351378, "Call of Duty: Modern Warfare 2 Campaign Remastered"),
        new("ZEUS", 1514493267, "Call of Duty: Black Ops Cold War"),
        new("FORE", 1179603525, "Call of Duty: Vanguard"),
        new("AUKS", 1096108883, "Call of Duty: Modern Warfare II"),
        new("PNTA", 1096108883, "Call of Duty: Modern Warfare III"),
        new("W3", 22323, "Warcraft III: Reforged"),
        new("W1", 1463898673, "Warcraft: Orcs & Humans"),
        new("W2", 1462911566, "Warcraft II: Battle.net Edition"),
        new("W1R", 5714258, "Warcraft: Remastered"),
        new("W2R", 5714514, "Warcraft II: Remastered"),
        new("GRY", 4674137, "Warcraft Rumble"),
        new("WLBY", 1464615513, "Crash Bandicoot 4: It's About Time"),
        new("OSI", 5198665, "Diablo II: Resurrected"),
        new("D1", 1146246220, "Diablo"),
        new("Fen", 4613486, "Diablo IV"),
        new("ANBS", 1095647827, "Diablo Immortal"),
        new("RTRO", 1381257807, "Blizzard Arcade Collection"),
        new("ARIS", 1095911763, "DOOM: The Dark Ages"),
        new("SCOR", 1396920146, "Sea of Thieves"),
        new("ARK", 4280907, "The Outer Worlds 2"),
        new("LBRA", 1279414849, "Tony Hawk's Pro Skater 3 + 4"),
        new("AQUA", 1095849281, "Avowed"),
        new("D2", null, "Diablo II", IsClassic: true),
        new("D2X", null, "Diablo II: Lord of Destruction", IsClassic: true),
        new("W3C", null, "Warcraft III: Reign of Chaos", IsClassic: true),
        new("W3CX", null, "Warcraft III: The Frozen Throne", IsClassic: true)
    ];

    private async Task<AccountLibrarySnapshot> CaptureBattleNetAsync(
        ICefWebSession session,
        bool interactive,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        if (!interactive)
        {
            var saved = await GetSavedBattleNetSessionAsync(ct).ConfigureAwait(false);
            if (saved is { Cookies.Count: > 0 })
                await SeedCookiesIntoSessionAsync(session, saved.Cookies, "https://account.battle.net/", ct).ConfigureAwait(false);
        }

        try
        {
            return await CaptureBattleNetCoreAsync(session, progress, ct).ConfigureAwait(false);
        }
        catch (CefStorefrontSignInRequiredException) when (!interactive)
        {
            var profile = GetProfile("BattleNet");
            await session.NavigateAndWaitAsync(profile.RefreshUri ?? profile.LoginUri, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            await Task.Delay(1200, ct).ConfigureAwait(false);
            return await CaptureBattleNetCoreAsync(session, progress, ct).ConfigureAwait(false);
        }
    }

    private async Task<AccountLibrarySnapshot> CaptureBattleNetCoreAsync(ICefWebSession session, IProgress<int>? progress, CancellationToken ct)
    {
        progress?.Report(5);
        var domains = new[] { "battle.net", "blizzard.com" };
        var (cookies, initialMap) = await BuildCookieContainerFromSessionAsync(session, domains, ct).ConfigureAwait(false);
        using var http = _httpClientFactory(cookies);
        try
        {
            string accountId, name;
            using (var statusDoc = await GetBattleNetJsonAsync(http, BattleNetStatusUrl, ct).ConfigureAwait(false))
            {
                var root = statusDoc.RootElement;
                if (!root.TryGetProperty("authenticated", out var auth) || auth.ValueKind != JsonValueKind.True)
                    throw new CefStorefrontSignInRequiredException("BattleNet", "Sign in to Battle.net before importing.");
                accountId = Id(root, "accountId");
                name = FirstNonEmpty(Text(root, "battleTag"), Text(root, "battletag"), Text(root, "battleTagName"));
                if (name.Length == 0) name = "Battle.net";
            }
            if (accountId.Length == 0) throw new InvalidOperationException("Battle.net did not return account identity.");

            progress?.Report(35);
            using var gamesDoc = await GetBattleNetJsonAsync(http, BattleNetGamesUrl, ct).ConfigureAwait(false);
            progress?.Report(70);
            using var classicsDoc = await GetBattleNetJsonAsync(http, BattleNetClassicGamesUrl, ct).ConfigureAwait(false);

            var snapshot = ParseBattleNetLibrary(accountId, name, gamesDoc.RootElement, classicsDoc.RootElement);
            await PersistChangedCookiesToSessionAsync(session, cookies, initialMap, domains, "https://account.battle.net/", ct).ConfigureAwait(false);
            await SaveBattleNetSessionAsync(accountId, ExtractStoredCookies(cookies, domains), ct).ConfigureAwait(false);
            progress?.Report(100);
            return snapshot;
        }
        finally
        {
            await PersistChangedCookiesToSessionAsync(session, cookies, initialMap, domains, "https://account.battle.net/", ct).ConfigureAwait(false);
        }
    }

    internal static AccountLibrarySnapshot ParseBattleNetLibrary(string accountId, string name, JsonElement gamesRoot, JsonElement classicsRoot)
    {
        if (!gamesRoot.TryGetProperty("gameAccounts", out var accounts) || accounts.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Battle.net returned an incomplete library response.");

        var result = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts.EnumerateArray())
        {
            var title = Text(account, "localizedGameName").Trim();
            if (!long.TryParse(Id(account, "titleId"), out var titleId) || title.Length == 0) continue;
            var state = Text(account, "gameAccountStatus");
            if (BattleNetInactiveStates.Any(s => state.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;

            var matched = FindBattleNetByTitleId(titleId, title);
            var game = matched is null
                ? new AccountLibraryGame("bnet-title:" + titleId, title, "battlenet://")
                : new AccountLibraryGame("bnet:" + matched.Code, matched.Name, "battlenet://" + matched.Code);
            result.TryAdd(game.Id, game);
        }

        if (classicsRoot.ValueKind == JsonValueKind.Object
            && classicsRoot.TryGetProperty("classicGames", out var classics)
            && classics.ValueKind == JsonValueKind.Array)
        {
            foreach (var classic in classics.EnumerateArray())
            {
                var title = Text(classic, "localizedGameName").Trim();
                var icon = Text(classic, "regionalGameFranchiseIconFilename");
                if (FindBattleNetClassic(title, icon, result) is { } product)
                    result.TryAdd("bnet:" + product.Code, new AccountLibraryGame("bnet:" + product.Code, product.Name, "battlenet://"));
            }
        }
        else
        {
            throw new InvalidOperationException("Battle.net returned an incomplete classic games list.");
        }

        return new AccountLibrarySnapshot("BattleNet", accountId, name, result.Values.ToArray());
    }

    private static BattleNetTitleEntry? FindBattleNetByTitleId(long titleId, string accountTitle)
    {
        var candidates = BattleNetKnownProducts.Where(p => p.TitleId == titleId).ToArray();
        if (candidates.Length <= 1) return candidates.FirstOrDefault();
        var key = NormalizeTitleKey(accountTitle);
        var exact = candidates.Where(p => NormalizeTitleKey(p.Name) == key).ToArray();
        return exact.Length == 1 ? exact[0] : null;
    }

    private static BattleNetTitleEntry? FindBattleNetClassic(string title, string icon, IReadOnlyDictionary<string, AccountLibraryGame> found)
    {
        var key = NormalizeTitleKey(title);
        var classics = BattleNetKnownProducts.Where(p => p.IsClassic).ToArray();
        if (classics.FirstOrDefault(p => NormalizeTitleKey(p.Name) == key) is { } named) return named;
        var franchise = icon.Contains("warcraft-iii", StringComparison.OrdinalIgnoreCase) || key.Contains("warcraftiii", StringComparison.Ordinal) ? "W3C"
            : icon.Contains("diablo-ii", StringComparison.OrdinalIgnoreCase) || key.Contains("diabloii", StringComparison.Ordinal) ? "D2" : null;
        if (franchise is null) return null;
        return classics.FirstOrDefault(p => p.Code.StartsWith(franchise, StringComparison.Ordinal) && !found.ContainsKey("bnet:" + p.Code));
    }

    private static async Task<JsonDocument> GetBattleNetJsonAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://account.battle.net/games");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await SendJsonAsync(http, req, "BattleNet", ct).ConfigureAwait(false);
    }

    #endregion

    #region Rockstar Capture

    private static readonly Dictionary<string, (string CanonicalId, string Title)> RockstarKnownTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gta5"] = ("gta5", "Grand Theft Auto V"),
        ["gtav"] = ("gta5", "Grand Theft Auto V"),
        ["grandtheftautov"] = ("gta5", "Grand Theft Auto V"),
        ["gta5_gen9"] = ("gta5_gen9", "Grand Theft Auto V Enhanced"),
        ["gtav_gen9"] = ("gta5_gen9", "Grand Theft Auto V Enhanced"),
        ["rdr2"] = ("rdr2", "Red Dead Redemption 2"),
        ["reddeadredemption2"] = ("rdr2", "Red Dead Redemption 2"),
        ["rdr"] = ("rdr", "Red Dead Redemption"),
        ["lanoire"] = ("lanoire", "L.A. Noire"),
        ["mp3"] = ("mp3", "Max Payne 3"),
        ["gta4"] = ("gta4", "Grand Theft Auto IV: The Complete Edition"),
        ["gtasa"] = ("gtasa", "Grand Theft Auto: San Andreas"),
        ["gtavc"] = ("gtavc", "Grand Theft Auto: Vice City"),
        ["gta3"] = ("gta3", "Grand Theft Auto III"),
        ["bully"] = ("bully", "Bully: Scholarship Edition")
    };

    private static readonly HashSet<string> RockstarConsolePlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "ps3", "ps4", "ps5", "playstation", "psn",
        "xbox", "xbox360", "xboxone", "xboxsx", "xboxseriesx", "xboxseriess", "xbl",
        "switch", "nintendoswitch", "stadia", "ios", "android", "mobile"
    };

    private async Task<AccountLibrarySnapshot> CaptureRockstarAsync(
        ICefWebSession session,
        bool interactive,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        progress?.Report(5);
        var (cookies, initialMap) = await BuildCookieContainerFromSessionAsync(session, ["rockstargames.com"], ct).ConfigureAwait(false);
        var allCookies = await session.GetCookiesAsync(url: null, includeHttpOnly: true, ct).ConfigureAwait(false);
        var bearer = FindValidRockstarBearer(allCookies, requireMargin: !interactive);

        if (bearer is null && !interactive)
        {
            await session.NavigateAndWaitAsync(new Uri("https://www.rockstargames.com/"), TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            await Task.Delay(1000, ct).ConfigureAwait(false);
            allCookies = await session.GetCookiesAsync(url: null, includeHttpOnly: true, ct).ConfigureAwait(false);
            bearer = FindValidRockstarBearer(allCookies, requireMargin: false);
        }

        if (bearer is null)
            throw new CefStorefrontSignInRequiredException("Rockstar", "Sign in to Rockstar Games before importing.");

        var (jwtId, jwtName, jwtExp) = ParseRockstarJwtMetadata(bearer);
        var accountId = jwtId ?? "";
        var displayName = jwtName ?? "";
        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);

        using var http = _httpClientFactory(cookies);
        try
        {
            using (var userDoc = await TryGetRockstarJsonAsync(http, RockstarUserJsonUrl, bearer, sendAmc: false, throwOnAuth: false, ct).ConfigureAwait(false))
            {
                if (userDoc is not null)
                {
                    CollectRockstarGames(userDoc.RootElement, games);
                    if (accountId.Length == 0) accountId = Id(userDoc.RootElement, "rockstarId");
                    if (displayName.Length == 0) displayName = Text(userDoc.RootElement, "nickname");
                }
            }

            progress?.Report(45);
            var urls = new List<string>();
            if (displayName.Length > 0)
                urls.Add(string.Format(CultureInfo.InvariantCulture, RockstarProfileByNicknameTemplate, Uri.EscapeDataString(displayName)));
            if (accountId.Length > 0)
                urls.Add(string.Format(CultureInfo.InvariantCulture, RockstarProfileByIdTemplate, Uri.EscapeDataString(accountId)));
            urls.Add(RockstarBasicProfileUrl);
            urls.Add(RockstarProfileUrl);

            foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using var doc = await TryGetRockstarJsonAsync(http, url, bearer, sendAmc: true, throwOnAuth: true, ct).ConfigureAwait(false);
                if (doc is null) continue;
                CollectRockstarGames(doc.RootElement, games);
                if (games.Count > 0) break;
            }

            if (accountId.Length == 0) accountId = displayName.Length > 0 ? displayName : "me";
            if (displayName.Length == 0) displayName = "Rockstar Games";

            await SaveRockstarSessionAsync(new LinuxRockstarStoredSession(accountId, displayName, bearer, jwtExp), ct).ConfigureAwait(false);
            await PersistChangedCookiesToSessionAsync(session, cookies, initialMap, ["rockstargames.com"], "https://www.rockstargames.com/", ct).ConfigureAwait(false);
            progress?.Report(100);
            return new AccountLibrarySnapshot("Rockstar", accountId, displayName, games.Values.ToArray());
        }
        finally
        {
            await PersistChangedCookiesToSessionAsync(session, cookies, initialMap, ["rockstargames.com"], "https://www.rockstargames.com/", ct).ConfigureAwait(false);
        }
    }

    public static bool IsValidRockstarBearerToken(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length is >= 32 and <= 8192
        && value.All(ch => ch > 0x20 && ch < 0x7F);

    public static (string? AccountId, string? DisplayName, DateTimeOffset? ExpiresAtUtc) ParseRockstarJwtMetadata(string bearerToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken)) return (null, null, null);
        var parts = bearerToken.Split('.');
        if (parts.Length < 2) return (null, null, null);
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            var id = FirstNonEmpty(Id(root, "nameid"), Id(root, "sub"), Id(root, "rockstarId"));
            var name = FirstNonEmpty(Text(root, "unique_name"), Text(root, "name"), Text(root, "nickname"));
            DateTimeOffset? exp = root.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out var unix) && unix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
            return (id.Length > 0 ? id : null, name.Length > 0 ? name : null, exp);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return (null, null, null);
        }
    }

    internal static void CollectRockstarGames(JsonElement root, Dictionary<string, AccountLibraryGame> games)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        CollectRockstarContainer(root, games);
        if (root.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in accounts.EnumerateArray())
            {
                CollectRockstarContainer(entry, games);
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("rockstarAccount", out var acc))
                    CollectRockstarContainer(acc, games);
            }
        }
        foreach (var nested in new[] { "user", "data" })
            if (root.TryGetProperty(nested, out var child) && child.ValueKind == JsonValueKind.Object)
                CollectRockstarContainer(child, games);
    }

    private static void CollectRockstarContainer(JsonElement container, Dictionary<string, AccountLibraryGame> games)
    {
        if (container.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in new[] { "gamesOwned", "ownedGames", "games", "titles", "recentGames" })
        {
            if (!container.TryGetProperty(prop, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in list.EnumerateArray())
            {
                if (MapRockstarGameItem(item) is { } mapped)
                    games.TryAdd(mapped.Id, mapped);
            }
        }
    }

    private static AccountLibraryGame? MapRockstarGameItem(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var raw = item.GetString()?.Trim() ?? "";
            if (raw.Length == 0) return null;
            var (id, title) = ResolveRockstarCanonical(raw, raw);
            return id.Length == 0 ? null : new AccountLibraryGame(id, title, $"rockstar://game/{Uri.EscapeDataString(id)}");
        }
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (item.TryGetProperty("isOwned", out var owned) && owned.ValueKind == JsonValueKind.False) return null;
        var platform = FirstNonEmpty(Text(item, "platform"), Text(item, "platformName"), Text(item, "platformCode"));
        if (platform.Length > 0 && RockstarConsolePlatforms.Contains(NormalizeTitleKey(platform))) return null;

        var rawSlug = FirstNonEmpty(Text(item, "name"), Text(item, "slug"), Text(item, "titleCode"), Id(item, "id"));
        var rawTitle = FirstNonEmpty(Text(item, "title"), Text(item, "displayName"), Text(item, "gameName"), rawSlug);
        var (canonicalId, displayTitle) = ResolveRockstarCanonical(rawSlug, rawTitle);
        if (canonicalId.Length == 0 || displayTitle.Length == 0) return null;

        long? playtimeSeconds = null;
        if (item.TryGetProperty("totalPlaytimeSeconds", out var s) && s.TryGetInt64(out var sec) && sec >= 0)
            playtimeSeconds = sec;
        else if (item.TryGetProperty("playtimeMinutes", out var m) && m.TryGetInt64(out var min) && min >= 0)
            playtimeSeconds = min * 60L;

        var lastPlayed = ParseUtcDate(FirstNonEmpty(Text(item, "lastPlayed"), Text(item, "lastPlayedUtc")));
        return new AccountLibraryGame(canonicalId, displayTitle, $"rockstar://game/{Uri.EscapeDataString(canonicalId)}",
            PlaytimeSeconds: playtimeSeconds, LastPlayedAtUtc: lastPlayed);
    }

    private static (string CanonicalId, string Title) ResolveRockstarCanonical(string rawSlug, string rawTitle)
    {
        foreach (var candidate in new[] { rawSlug, rawTitle })
        {
            var key = NormalizeTitleKey(candidate);
            if (key.Length > 0 && RockstarKnownTitles.TryGetValue(key, out var known))
                return known;
        }
        var slug = new string((rawSlug.Length > 0 ? rawSlug : rawTitle).Trim().ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        return (slug, (rawTitle.Length > 0 ? rawTitle : rawSlug).Trim());
    }

    private static string? FindValidRockstarBearer(IReadOnlyList<CefCookie> cookies, bool requireMargin)
    {
        var threshold = requireMargin ? DateTimeOffset.UtcNow.AddMinutes(1) : DateTimeOffset.UtcNow;
        foreach (var cookie in cookies)
        {
            if (!string.Equals(cookie.Name, RockstarBearerCookieName, StringComparison.Ordinal)
                || !MatchesDomain(cookie.Domain, "rockstargames.com")
                || !IsValidRockstarBearerToken(cookie.Value))
                continue;
            var (_, _, exp) = ParseRockstarJwtMetadata(cookie.Value);
            if (exp is { } expires && expires <= threshold) continue;
            return cookie.Value;
        }
        return null;
    }

    private static async Task<JsonDocument?> TryGetRockstarJsonAsync(HttpClient http, string url, string bearer, bool sendAmc, bool throwOnAuth, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        if (sendAmc) req.Headers.TryAddWithoutValidation("X-AMC", "true");
        req.Headers.TryAddWithoutValidation("Referer", "https://www.rockstargames.com/");
        req.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (throwOnAuth && resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Found)
            throw new CefStorefrontSignInRequiredException("Rockstar", "Sign in to Rockstar Games before importing.");
        if (!resp.IsSuccessStatusCode) return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct).ConfigureAwait(false);
    }

    #endregion

    #region Steam Web & Steam Chat Capture

    internal const string SteamConfigProbeScript = """
        (() => {
          try {
            const cfg = document.querySelector('#application_config');
            if (!cfg) return null;
            return JSON.stringify({
              userInfo: cfg.getAttribute('data-userinfo') || '',
              storeConfig: cfg.getAttribute('data-store_user_config') || ''
            });
          } catch (e) { return null; }
        })()
        """;

    public static CoreSteamWebSession? ParseSteamWebSession(
        string? probePayloadJson,
        IReadOnlyList<CefCookie> cookies,
        string profileId = "storefront-steam")
    {
        string? userInfoJson = null;
        string? storeConfigJson = null;
        if (!string.IsNullOrWhiteSpace(probePayloadJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(probePayloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    userInfoJson = Text(doc.RootElement, "userInfo");
                    storeConfigJson = Text(doc.RootElement, "storeConfig");
                }
            }
            catch (JsonException) { }
        }

        // Extract steamLoginSecure from store or community cookies (including HttpOnly!)
        var loginSecure = cookies
            .Where(c => string.Equals(c.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)
                && (MatchesDomain(c.Domain, "steampowered.com") || MatchesDomain(c.Domain, "steamcommunity.com"))
                && TryParseSteamLoginSecure(c.Value, out _, out _))
            .OrderBy(c => MatchesDomain(c.Domain, "store.steampowered.com") ? 0 : 1)
            .Select(c => c.Value)
            .FirstOrDefault();

        string accountId = "";
        string displayName = "";
        string token = "";

        if (!string.IsNullOrWhiteSpace(userInfoJson))
        {
            try
            {
                using var userDoc = JsonDocument.Parse(userInfoJson);
                var user = userDoc.RootElement;
                if (user.TryGetProperty("logged_in", out var li) && li.ValueKind == JsonValueKind.False)
                    return null;
                accountId = Id(user, "steamid");
                if (accountId.Length == 0 && uint.TryParse(Id(user, "accountid"), NumberStyles.None, CultureInfo.InvariantCulture, out var acc32) && acc32 > 0)
                    accountId = (76561197960265728UL + acc32).ToString(CultureInfo.InvariantCulture);
                displayName = FirstNonEmpty(Text(user, "account_name"), Text(user, "persona_name"));
            }
            catch (JsonException) { }
        }

        if (!string.IsNullOrWhiteSpace(storeConfigJson))
        {
            try
            {
                using var cfgDoc = JsonDocument.Parse(storeConfigJson);
                token = Text(cfgDoc.RootElement, "webapi_token");
            }
            catch (JsonException) { }
        }

        if (TryParseSteamLoginSecure(loginSecure, out var cookieSteamId, out var cookieToken))
        {
            if (accountId.Length == 0) accountId = cookieSteamId;
            if (token.Length == 0 && string.Equals(accountId, cookieSteamId, StringComparison.Ordinal))
                token = cookieToken;
        }

        if (!CoreSteamCredentialStore.IsValidSteamId64(accountId) || string.IsNullOrWhiteSpace(token) || token.Length < 16)
            return null;

        var communityCookies = cookies
            .Where(c => MatchesDomain(c.Domain, "steamcommunity.com"))
            .Select(c => new CoreSteamCommunityCookie
            {
                Name = c.Name,
                Value = c.Value,
                Domain = c.Domain.TrimStart('.'),
                Path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path,
                IsSecure = c.Secure,
                IsHttpOnly = c.HttpOnly
            })
            .Where(CoreSteamCommunityCookie.IsValid)
            .Take(100)
            .ToArray();

        return new CoreSteamWebSession(accountId, displayName, token, profileId, communityCookies, DateTimeOffset.UtcNow);
    }

    public static bool TryParseSteamLoginSecure(string? cookieValue, out string steamId64, out string accessToken)
    {
        steamId64 = string.Empty;
        accessToken = string.Empty;
        if (string.IsNullOrWhiteSpace(cookieValue) || cookieValue.Length > 8192 || cookieValue.Any(char.IsControl))
            return false;

        string sep;
        var idx = cookieValue.IndexOf("%7C%7C", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) sep = "%7C%7C";
        else
        {
            idx = cookieValue.IndexOf("||", StringComparison.Ordinal);
            if (idx < 0) return false;
            sep = "||";
        }

        var rawId = cookieValue[..idx];
        var rawToken = cookieValue[(idx + sep.Length)..];
        if (!CoreSteamCredentialStore.IsValidSteamId64(rawId) || string.IsNullOrWhiteSpace(rawToken))
            return false;

        string decoded;
        try { decoded = Uri.UnescapeDataString(rawToken); }
        catch (UriFormatException) { return false; }

        if (decoded.Length is < 16 or > 4096 || decoded.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return false;

        steamId64 = rawId;
        accessToken = decoded;
        return true;
    }

    #endregion

    #region Cookie Bridge & HTTP Helpers

    public static bool MatchesDomain(string? cookieDomain, string storeDomain)
    {
        if (string.IsNullOrWhiteSpace(cookieDomain) || string.IsNullOrWhiteSpace(storeDomain)) return false;
        var normalized = cookieDomain.TrimStart('.');
        return normalized.Equals(storeDomain, StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("." + storeDomain, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(CookieContainer Container, Dictionary<(string Name, string Domain, string Path), string> Initial)> BuildCookieContainerFromSessionAsync(
        ICefWebSession session,
        IReadOnlyList<string> domains,
        CancellationToken ct)
    {
        var container = new CookieContainer(CookieContainer.DefaultCookieLimit, CookieContainer.DefaultCookieLimit, CookieContainer.DefaultCookieLengthLimit);
        var initial = new Dictionary<(string Name, string Domain, string Path), string>();
        var now = DateTimeOffset.UtcNow;
        var rawCookies = await session.GetCookiesAsync(url: null, includeHttpOnly: true, ct: ct).ConfigureAwait(false);

        foreach (var cookie in rawCookies)
        {
            if (string.IsNullOrWhiteSpace(cookie.Name) || !domains.Any(d => MatchesDomain(cookie.Domain, d))) continue;
            if (cookie.ExpiresUtc is { } exp && exp <= now) continue;
            try
            {
                var path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path;
                var net = new Cookie(cookie.Name, cookie.Value, path, cookie.Domain)
                {
                    Secure = cookie.Secure,
                    HttpOnly = cookie.HttpOnly
                };
                if (cookie.ExpiresUtc is { } expires) net.Expires = expires.UtcDateTime;
                container.Add(net);
                initial[(cookie.Name, cookie.Domain.ToLowerInvariant(), path)] = cookie.Value;
            }
            catch (CookieException) { }
        }
        return (container, initial);
    }

    private static async Task PersistChangedCookiesToSessionAsync(
        ICefWebSession session,
        CookieContainer container,
        Dictionary<(string Name, string Domain, string Path), string> initial,
        IReadOnlyList<string> domains,
        string targetUrl,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (Cookie cookie in container.GetAllCookies())
        {
            if (cookie.Expired || string.IsNullOrWhiteSpace(cookie.Name) || !domains.Any(d => MatchesDomain(cookie.Domain, d)))
                continue;
            if (cookie.Expires > DateTime.MinValue && cookie.Expires.ToUniversalTime() <= now) continue;
            var path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path;
            var key = (cookie.Name, cookie.Domain.ToLowerInvariant(), path);
            if (initial.TryGetValue(key, out var prev) && string.Equals(prev, cookie.Value, StringComparison.Ordinal))
                continue;

            var cefCookie = new CefCookie(
                cookie.Name,
                cookie.Value,
                cookie.Domain,
                path,
                cookie.Secure,
                cookie.HttpOnly,
                cookie.Expires > DateTime.MinValue ? new DateTimeOffset(cookie.Expires.ToUniversalTime(), TimeSpan.Zero) : null);
            try { await session.SetCookieAsync(targetUrl, cefCookie, ct).ConfigureAwait(false); }
            catch { }
        }
    }

    private static async Task SeedCookiesIntoSessionAsync(
        ICefWebSession session,
        IReadOnlyList<LinuxStoredWebCookie> cookies,
        string targetUrl,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var c in cookies)
        {
            if (c.ExpiresUtc is { } exp && exp <= now) continue;
            try
            {
                await session.SetCookieAsync(targetUrl, new CefCookie(
                    c.Name, c.Value, c.Domain, string.IsNullOrEmpty(c.Path) ? "/" : c.Path,
                    c.Secure, c.HttpOnly, c.ExpiresUtc, c.SameSite), ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static IReadOnlyList<LinuxStoredWebCookie> ExtractStoredCookies(CookieContainer container, IReadOnlyList<string> domains)
    {
        var now = DateTime.UtcNow;
        var list = new List<LinuxStoredWebCookie>();
        foreach (Cookie c in container.GetAllCookies())
        {
            if (c.Expired || string.IsNullOrWhiteSpace(c.Name) || !domains.Any(d => MatchesDomain(c.Domain, d))) continue;
            DateTimeOffset? exp = c.Expires > DateTime.MinValue ? new DateTimeOffset(c.Expires.ToUniversalTime(), TimeSpan.Zero) : null;
            if (exp is { } e && e <= now) continue;
            list.Add(new LinuxStoredWebCookie(c.Name, c.Value, c.Domain, string.IsNullOrEmpty(c.Path) ? "/" : c.Path, c.Secure, c.HttpOnly, exp));
        }
        return list;
    }

    private static HttpClient CreateDefaultHttpClient(CookieContainer? cookies) =>
        new(new HttpClientHandler
        {
            CookieContainer = cookies ?? new CookieContainer(),
            UseCookies = cookies is not null,
            AllowAutoRedirect = false
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

    private static async Task<JsonDocument> SendJsonAsync(HttpClient http, HttpRequestMessage request, string provider, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Found)
            throw new CefStorefrontSignInRequiredException(provider, $"Sign in to {provider} before importing.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{provider} returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > 16 * 1024 * 1024)
            throw new InvalidOperationException($"{provider} response exceeds maximum supported size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 64 }, ct).ConfigureAwait(false);
    }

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

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    private static DateTimeOffset? ParseUtcDate(string raw) =>
        !string.IsNullOrWhiteSpace(raw)
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
        && parsed.Year >= 2000 ? parsed : null;

    private static string NormalizeTitleKey(string value) =>
        new(value.Trim().ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());

    #endregion

    public void Dispose()
    {
    }
}
