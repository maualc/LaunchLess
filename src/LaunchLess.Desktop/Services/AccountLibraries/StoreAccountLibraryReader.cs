using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Friends;
using LaunchLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Reads an account library with the web session of a store's sign-in page, for the stores whose library comes from
/// their web pages (GOG, EA, Ubisoft, Battle.net and Rockstar). Session data is used in memory for requests to the
/// store, and rotated cookies returned by the store are written back to the WebView2 profile so saved sessions stay alive.
/// </summary>
public static class StoreAccountLibraryReader
{
    public static bool Supports(string provider) => provider is "GOG" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar";

    public static Uri LoginUri(string provider) => provider switch
    {
        "GOG" => new("https://www.gog.com/account/"),
        "EA" => new("https://www.ea.com/login"),
        "Ubisoft" => UbisoftAccountClient.LoginUri,
        "BattleNet" => BattleNetAccountClient.LoginUri,
        "Rockstar" => RockstarAccountClient.LoginUri,
        _ => throw new ArgumentException("Proveedor no compatible.", nameof(provider))
    };

    public static bool IsSignInRequired(Exception error) =>
        error is AccountLibrarySignInRequiredException
        || error is AccountLibraryException { Code: "Http401" or "Http403" }
        || error is InvalidOperationException && error.Message.StartsWith("Inicia sesión en GOG", StringComparison.Ordinal);

    /// <summary>
    /// Reads the library. <paramref name="interactive"/> is set while the person is signing in: the page they are on
    /// is never navigated away from. A background read may first refresh the session on the store's own pages.
    /// </summary>
    public static async Task<AccountLibrarySnapshot> ReadAsync(
        string provider,
        CoreWebView2 core,
        bool interactive,
        CancellationToken ct,
        IProgress<int>? progress = null,
        Func<UbisoftWebSession, CancellationToken, Task>? onUbisoftSessionUpdated = null,
        Func<string, IReadOnlyList<StoredWebCookie>, CancellationToken, Task>? onBattleNetCookiesUpdated = null,
        IReadOnlyList<StoredWebCookie>? seedBattleNetCookies = null)
    {
        switch (provider)
        {
            case "GOG":
            {
                using var session = await CreateSessionAsync(core, "https://www.gog.com/", "gog.com");
                try { return await new AccountLibraryClient(session.Client).ReadGogAsync(ct, progress); }
                finally { await session.PersistAsync(core); }
            }
            case "EA":
            {
                try
                {
                    using var session = await CreateSessionAsync(core, EaAccountClient.TokenUrl, "ea.com", includeAllPaths: true);
                    try { return await new EaAccountClient(session.Client).ReadAsync(ct, progress); }
                    finally { await session.PersistAsync(core); }
                }
                catch (AccountLibrarySignInRequiredException) when (!interactive)
                {
                    await TryRefreshEaSessionInBrowserAsync(core, ct);
                    using var retry = await CreateSessionAsync(core, EaAccountClient.TokenUrl, "ea.com", includeAllPaths: true);
                    try { return await new EaAccountClient(retry.Client).ReadAsync(ct, progress); }
                    finally { await retry.PersistAsync(core); }
                }
            }
            case "BattleNet":
            {
                if (!interactive)
                {
                    // The account pages renew their short-lived SESSION cookie via OAuth redirects; wait for the redirect chain to settle.
                    return await ReadBattleNetBackgroundAsync(core, ct, progress, onBattleNetCookiesUpdated, seedBattleNetCookies);
                }
                return await ReadBattleNetSessionAsync(core, ct, progress, onBattleNetCookiesUpdated);
            }
            case "Ubisoft":
            {
                var session = await ReadUbisoftSessionAsync(core, interactive, ct)
                    ?? throw new AccountLibrarySignInRequiredException(UbisoftAccountClient.SignInRequiredMessage);
                var latestSession = session;
                using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
                var snapshot = await new UbisoftAccountClient(http).ReadAsync(session, ct, progress, (updated, token) =>
                {
                    latestSession = updated;
                    return onUbisoftSessionUpdated is not null ? onUbisoftSessionUpdated(updated, token) : Task.CompletedTask;
                });
                if (onUbisoftSessionUpdated is not null)
                    await onUbisoftSessionUpdated(latestSession, ct);
                return snapshot;
            }
            case "Rockstar":
            {
                var bearer = await ReadRockstarBearerTokenAsync(core, interactive, ct);
                if (bearer is null)
                    throw new AccountLibrarySignInRequiredException(RockstarAccountClient.SignInRequiredMessage);
                using var session = await CreateSessionAsync(core, "https://www.rockstargames.com/", "rockstargames.com", includeAllPaths: true);
                try { return await new RockstarAccountClient(session.Client).ReadAsync(bearer, ct, progress); }
                finally { await session.PersistAsync(core); }
            }
            default: throw new ArgumentException("Proveedor no compatible.", nameof(provider));
        }
    }

    internal static async Task TryRefreshEaSessionInBrowserAsync(CoreWebView2 core, CancellationToken ct)
    {
        try { await StorefrontAccountService.NavigateAsync(core, new Uri("https://www.ea.com/"), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException) { }

        // Give ea.com's silent SSO script a brief moment to refresh sid/remid cookies in the WebView2 cookie jar.
        try { await Task.Delay(1500, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
    }

    private const string BattleNetLoginFormCheckScript = """
        (() => {
          try {
            const el = document.querySelector('input[type="password"], #password, #accountName');
            return el !== null && el.offsetParent !== null ? 'login-form' : 'other';
          } catch (e) { return 'other'; }
        })()
        """;

    private static async Task<AccountLibrarySnapshot> ReadBattleNetSessionAsync(
        CoreWebView2 core,
        CancellationToken ct,
        IProgress<int>? progress,
        Func<string, IReadOnlyList<StoredWebCookie>, CancellationToken, Task>? onCookiesUpdated)
    {
        using var session = await CreateSessionAsync(core, "https://account.battle.net/", "battle.net", includeAllPaths: true, additionalDomain: "blizzard.com");
        AccountLibrarySnapshot snapshot;
        try { snapshot = await new BattleNetAccountClient(session.Client).ReadAsync(ct, progress); }
        finally { await session.PersistAsync(core); }
        if (onCookiesUpdated is not null)
            await onCookiesUpdated(snapshot.AccountId, await CaptureBattleNetCookiesAsync(core), ct);
        return snapshot;
    }

    private static async Task<AccountLibrarySnapshot> ReadBattleNetBackgroundAsync(
        CoreWebView2 core,
        CancellationToken ct,
        IProgress<int>? progress,
        Func<string, IReadOnlyList<StoredWebCookie>, CancellationToken, Task>? onCookiesUpdated,
        IReadOnlyList<StoredWebCookie>? seedCookies)
    {
        // Restore missing cookies before even the first request so it can also use saved SSO state.
        if (seedCookies is { Count: > 0 })
            await SeedMissingBattleNetCookiesAsync(core, seedCookies);
        try { return await ReadBattleNetSessionAsync(core, ct, progress, onCookiesUpdated); }
        catch (AccountLibrarySignInRequiredException) { }

        var requiresSignIn = false;
        foreach (var targetUri in new[] { BattleNetAccountClient.SessionRefreshUri, new Uri("https://account.battle.net/overview") })
        {
            try { await StorefrontAccountService.NavigateAsync(core, targetUri, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException) { }

            var loginFormPolls = 0;
            // OAuth redirects through oauth.battle.net / *.account.battle.net/login can use JS redirects after the first NavigationCompleted.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt > 0) await Task.Delay(750, ct);

                var current = Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) ? uri : null;
                var isOAuthCallback = current is not null
                    && current.AbsolutePath.Contains("/oauth2/", StringComparison.OrdinalIgnoreCase);
                var onAccountRoot = current is not null
                    && current.Host.Equals("account.battle.net", StringComparison.OrdinalIgnoreCase)
                    && !current.AbsolutePath.Contains("/login", StringComparison.OrdinalIgnoreCase);

                if (!onAccountRoot)
                {
                    var onLoginPath = current is not null
                        && current.AbsolutePath.Contains("/login", StringComparison.OrdinalIgnoreCase)
                        && !isOAuthCallback;
                    if (onLoginPath && attempt >= 3)
                    {
                        var hasForm = false;
                        try
                        {
                            var probe = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(BattleNetLoginFormCheckScript));
                            hasForm = string.Equals(probe, "login-form", StringComparison.Ordinal);
                        }
                        catch (Exception error) when (error is InvalidOperationException or JsonException or System.Runtime.InteropServices.COMException) { }
                        loginFormPolls = hasForm ? loginFormPolls + 1 : 0;
                        if (loginFormPolls >= 5)
                        {
                            requiresSignIn = true;
                            break;
                        }
                    }
                    else loginFormPolls = 0;
                    if (attempt < 17) continue;
                }
                else loginFormPolls = 0;

                try { return await ReadBattleNetSessionAsync(core, ct, progress, onCookiesUpdated); }
                catch (AccountLibrarySignInRequiredException)
                {
                    if (onAccountRoot && attempt >= 5) break;
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (requiresSignIn) throw new AccountLibrarySignInRequiredException(BattleNetAccountClient.SignInRequiredMessage);
        throw new TimeoutException(LocalizationService.Translate("La tienda tardó demasiado en responder. Vuelve a intentar la importación."));
    }

    internal static async Task<IReadOnlyList<StoredWebCookie>> CaptureBattleNetCookiesAsync(CoreWebView2 core)
    {
        var nowUtc = DateTime.UtcNow;
        var result = new List<StoredWebCookie>();
        try
        {
            var rawCookies = await core.CookieManager.GetCookiesAsync("");
            foreach (var cookie in rawCookies)
            {
                if (string.IsNullOrWhiteSpace(cookie.Name) || !BattleNetSessionStore.IsBattleNetDomain(cookie.Domain))
                    continue;
                DateTime? expiresUtc = !cookie.IsSession && cookie.Expires > DateTime.MinValue
                    ? cookie.Expires.ToUniversalTime()
                    : null;
                if (expiresUtc is { } exp && exp <= nowUtc) continue;
                result.Add(new StoredWebCookie(
                    cookie.Name,
                    cookie.Value,
                    cookie.Domain,
                    string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
                    cookie.IsSecure,
                    cookie.IsHttpOnly,
                    expiresUtc,
                    cookie.SameSite));
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        return result;
    }

    private static async Task SeedMissingBattleNetCookiesAsync(CoreWebView2 core, IReadOnlyList<StoredWebCookie> seedCookies)
    {
        try
        {
            var existing = await core.CookieManager.GetCookiesAsync("");
            var existingKeys = new HashSet<(string Name, string Domain, string Path)>(CookieKeyComparer.Instance);
            foreach (var item in existing)
            {
                if (!BattleNetSessionStore.IsBattleNetDomain(item.Domain)) continue;
                existingKeys.Add((item.Name, item.Domain, string.IsNullOrEmpty(item.Path) ? "/" : item.Path));
            }
            var nowUtc = DateTime.UtcNow;
            var addedAny = false;
            foreach (var seed in seedCookies)
            {
                if (!BattleNetSessionStore.IsBattleNetDomain(seed.Domain)) continue;
                if (seed.ExpiresUtc is { } exp && exp <= nowUtc) continue;
                var path = string.IsNullOrEmpty(seed.Path) ? "/" : seed.Path;
                if (existingKeys.Contains((seed.Name, seed.Domain, path))) continue;
                var webCookie = core.CookieManager.CreateCookie(seed.Name, seed.Value, seed.Domain, path);
                webCookie.IsSecure = seed.Secure;
                webCookie.IsHttpOnly = seed.HttpOnly;
                if (seed.ExpiresUtc is { } expires) webCookie.Expires = expires;
                if (seed.SameSite is { } sameSite) webCookie.SameSite = sameSite;
                core.CookieManager.AddOrUpdateCookie(webCookie);
                addedAny = true;
            }
            if (addedAny) _ = await core.CookieManager.GetCookiesAsync("https://account.battle.net/");
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException) { }
    }

    internal static async Task<string?> ReadRockstarBearerTokenAsync(CoreWebView2 core, bool interactive, CancellationToken ct, bool forceRefresh = false)
    {
        var (currentValid, anyExisting) = await FindRockstarBearerCookieAsync(core, requireMargin: !interactive);
        if (!forceRefresh && currentValid is not null) return currentValid;
        if (interactive) return currentValid;

        // 1. Fast silent refresh using Rockstar's refreshaccess endpoint with the persistent WebView2 cookies.
        if (anyExisting is not null)
        {
            var refreshed = await TryRefreshRockstarAccessTokenHttpAsync(core, anyExisting, ct);
            if (refreshed is not null) return refreshed;
        }

        // 2. Load rockstargames.com so the frontend silently renews the ~5-minute BearerToken from the long-lived rsso cookie.
        var fromHome = await NavigateAndPollRockstarBearerAsync(core, RockstarAccountClient.SessionRefreshUri, 6, ct);
        if (fromHome is not null) return fromHome;

        // 3. Visit signin.rockstargames.com directly: when the persistent rsso/RMT session is valid it auto-redirects with a fresh BearerToken.
        return await NavigateAndPollRockstarBearerAsync(core, RockstarAccountClient.LoginUri, 8, ct);
    }

    private static async Task<string?> NavigateAndPollRockstarBearerAsync(CoreWebView2 core, Uri target, int maxAttempts, CancellationToken ct)
    {
        try { await StorefrontAccountService.NavigateAsync(core, target, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException) { }

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(750, ct);
            ct.ThrowIfCancellationRequested();
            var (valid, _) = await FindRockstarBearerCookieAsync(core, requireMargin: true);
            if (valid is not null) return valid;
        }
        return null;
    }

    private static async Task<string?> TryRefreshRockstarAccessTokenHttpAsync(CoreWebView2 core, string previousToken, CancellationToken ct)
    {
        try
        {
            using var session = await CreateSessionAsync(core, "https://socialclub.rockstargames.com/", "rockstargames.com", includeAllPaths: true);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://socialclub.rockstargames.com/connect/refreshaccess")
                {
                    Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("accessToken", previousToken)])
                };
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                request.Headers.TryAddWithoutValidation("Referer", "https://www.rockstargames.com/");
                request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));

                using var response = await session.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) return null;

                var body = await response.Content.ReadAsStringAsync(ct);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        var candidate = AccountLibraryClient.Text(doc.RootElement, "accessToken");
                        if (candidate.Length == 0) candidate = AccountLibraryClient.Text(doc.RootElement, "token");
                        if (RockstarAuthorization.IsValidBearerToken(candidate))
                        {
                            var (_, _, exp) = RockstarFriendSource.ParseJwtMetadata(candidate);
                            if (exp is null || exp > DateTimeOffset.UtcNow.AddMinutes(1))
                                return candidate;
                        }
                    }
                    catch (JsonException) { }
                }
            }
            finally
            {
                await session.PersistAsync(core);
            }

            var (valid, _) = await FindRockstarBearerCookieAsync(core, requireMargin: true);
            return valid;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }

    private static async Task<(string? ValidToken, string? AnyToken)> FindRockstarBearerCookieAsync(CoreWebView2 core, bool requireMargin)
    {
        var threshold = requireMargin ? DateTimeOffset.UtcNow.AddMinutes(1) : DateTimeOffset.UtcNow;
        string? anyToken = null;
        foreach (var origin in RockstarAuthorization.CookieOrigins)
        {
            var cookies = await core.CookieManager.GetCookiesAsync(origin);
            foreach (var cookie in cookies)
            {
                if (!string.Equals(cookie.Name, RockstarAuthorization.BearerCookieName, StringComparison.Ordinal)
                    || !RockstarAuthorization.IsValidBearerToken(cookie.Value))
                    continue;
                anyToken ??= cookie.Value;
                var (_, _, expiresAt) = RockstarFriendSource.ParseJwtMetadata(cookie.Value);
                if (expiresAt is { } exp && exp <= threshold) continue;
                return (cookie.Value, anyToken);
            }
        }
        return (null, anyToken);
    }

    private const string UbisoftStorageScript = """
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

    internal static async Task<UbisoftWebSession?> ReadUbisoftSessionAsync(CoreWebView2 core, bool interactive, CancellationToken ct)
    {
        static bool OnConnect(CoreWebView2 view) => Uri.TryCreate(view.Source, UriKind.Absolute, out var page)
            && page.Scheme == Uri.UriSchemeHttps && page.Host.Equals("connect.ubisoft.com", StringComparison.OrdinalIgnoreCase);
        static bool OnReadyPage(CoreWebView2 view) => Uri.TryCreate(view.Source, UriKind.Absolute, out var page)
            && page.Scheme == Uri.UriSchemeHttps && page.Host.Equals("connect.ubisoft.com", StringComparison.OrdinalIgnoreCase)
            && page.AbsolutePath.StartsWith("/ready", StringComparison.OrdinalIgnoreCase);

        if (!OnConnect(core))
        {
            if (interactive) return null;
            try { await StorefrontAccountService.NavigateAsync(core, UbisoftAccountClient.LoginUri, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException) { }
        }
        // A remembered sign-in moves on to /ready by itself and writes a fresh loginData ticket.
        // Do not immediately return a stale expired loginData on attempt 0 before the page finishes auto-redirecting.
        UbisoftWebSession? fallbackWithRemember = null;
        UbisoftWebSession? fallbackAny = null;
        var maxAttempts = interactive ? 1 : 12;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000, ct);
            if (!OnConnect(core)) continue;
            var source = core.Source;
            var raw = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(UbisoftStorageScript));
            ct.ThrowIfCancellationRequested();
            if (core.Source != source || string.IsNullOrWhiteSpace(raw)) continue;
            using var stored = JsonDocument.Parse(raw);
            var login = stored.RootElement.TryGetProperty("login", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            var remember = stored.RootElement.TryGetProperty("remember", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            if (UbisoftWebSession.Parse(login, remember) is not { } session) continue;
            if (interactive) return session;
            fallbackAny = session;
            if (!string.IsNullOrWhiteSpace(session.RememberMeTicket)) fallbackWithRemember = session;
            var fresh = session.IsTicketFresh(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2));
            if (fresh && (OnReadyPage(core) || attempt >= 1))
                return session;
            // If we already landed on /ready and have a remember-me ticket, no need to wait all 12 seconds.
            if (OnReadyPage(core) && fallbackWithRemember is not null && attempt >= 3)
                return fallbackWithRemember;
        }
        return fallbackWithRemember ?? fallbackAny;
    }

    /// <summary>An HTTP client carrying the browser cookies of one store domain (and its subdomains) only.</summary>
    public static async Task<HttpClient> CreateClientAsync(CoreWebView2 core, string address, string domain, bool includeAllPaths = false)
    {
        var session = await CreateSessionAsync(core, address, domain, includeAllPaths);
        return session.Client;
    }

    internal static async Task<StoreCookieSession> CreateSessionAsync(
        CoreWebView2 core,
        string address,
        string domain,
        bool includeAllPaths = false,
        string? additionalDomain = null)
    {
        var isBattleNet = domain == "battle.net";
        var cookies = isBattleNet ? BattleNetSessionStore.CreateCookieContainer() : new CookieContainer();
        var initial = new Dictionary<(string Name, string Domain, string Path), (string Value, DateTime Expires)>(CookieKeyComparer.Instance);
        var battleNetSameSite = isBattleNet
            ? new Dictionary<(string Name, string Domain, string Path), CoreWebView2CookieSameSiteKind>(CookieKeyComparer.Instance)
            : null;
        var nowUtc = DateTime.UtcNow;
        // Passing "" to GetCookiesAsync includes sub-path cookies (such as EA's /connect remid/sid) while staying filtered strictly to the store domain.
        var rawCookies = await core.CookieManager.GetCookiesAsync(includeAllPaths ? "" : address);
        foreach (var cookie in rawCookies)
        {
            if (!MatchesDomain(cookie.Domain, domain)
                && (additionalDomain is null || !MatchesDomain(cookie.Domain, additionalDomain))) continue;
            if (!cookie.IsSession && cookie.Expires > DateTime.MinValue && cookie.Expires.ToUniversalTime() <= nowUtc) continue;
            // A cookie .NET cannot represent is left out; the page keeps it for itself.
            try
            {
                var path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path;
                var expires = !cookie.IsSession && cookie.Expires > DateTime.MinValue ? cookie.Expires.ToUniversalTime() : DateTime.MinValue;
                var netCookie = new Cookie(cookie.Name, cookie.Value, path, cookie.Domain)
                {
                    Secure = cookie.IsSecure,
                    HttpOnly = cookie.IsHttpOnly
                };
                if (expires > DateTime.MinValue) netCookie.Expires = expires;
                cookies.Add(netCookie);
                initial[(cookie.Name, cookie.Domain, path)] = (cookie.Value, expires);
                if (battleNetSameSite is not null) battleNetSameSite[(cookie.Name, cookie.Domain, path)] = cookie.SameSite;
            }
            catch (CookieException) { }
        }
        var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        return new StoreCookieSession(client, cookies, initial, domain, address, additionalDomain, battleNetSameSite);
    }

    internal static bool MatchesDomain(string cookieDomain, string storeDomain)
    {
        var normalized = cookieDomain.TrimStart('.');
        return normalized.Equals(storeDomain, StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("." + storeDomain, StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<Cookie> FindChangedCookies(
        CookieCollection current,
        IReadOnlyDictionary<(string Name, string Domain, string Path), (string Value, DateTime Expires)> initial,
        string domain,
        DateTime nowUtc,
        string? additionalDomain = null)
    {
        var changed = new List<Cookie>();
        foreach (Cookie cookie in current)
        {
            if (cookie.Expired || string.IsNullOrEmpty(cookie.Name)
                || (!MatchesDomain(cookie.Domain, domain) && (additionalDomain is null || !MatchesDomain(cookie.Domain, additionalDomain)))) continue;
            var expiresUtc = cookie.Expires > DateTime.MinValue ? cookie.Expires.ToUniversalTime() : DateTime.MinValue;
            if (expiresUtc > DateTime.MinValue && expiresUtc <= nowUtc) continue;
            var path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path;
            var key = (cookie.Name, cookie.Domain, path);
            if (initial.TryGetValue(key, out var previous)
                && string.Equals(previous.Value, cookie.Value, StringComparison.Ordinal)
                && Math.Abs((previous.Expires - expiresUtc).TotalSeconds) < 2)
                continue;
            changed.Add(cookie);
        }
        return changed;
    }

    internal sealed class CookieKeyComparer : IEqualityComparer<(string Name, string Domain, string Path)>
    {
        public static readonly CookieKeyComparer Instance = new();
        public bool Equals((string Name, string Domain, string Path) x, (string Name, string Domain, string Path) y) =>
            StringComparer.Ordinal.Equals(x.Name, y.Name)
            && StringComparer.OrdinalIgnoreCase.Equals(x.Domain, y.Domain)
            && StringComparer.Ordinal.Equals(x.Path, y.Path);
        public int GetHashCode((string Name, string Domain, string Path) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Name),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Domain),
                StringComparer.Ordinal.GetHashCode(obj.Path));
    }

    internal sealed class StoreCookieSession(
        HttpClient client,
        CookieContainer cookies,
        Dictionary<(string Name, string Domain, string Path), (string Value, DateTime Expires)> initial,
        string domain,
        string flushAddress,
        string? additionalDomain,
        IReadOnlyDictionary<(string Name, string Domain, string Path), CoreWebView2CookieSameSiteKind>? originalSameSite) : IDisposable
    {
        public HttpClient Client { get; } = client;

        public async Task PersistAsync(CoreWebView2 core)
        {
            try
            {
                var updated = FindChangedCookies(cookies.GetAllCookies(), initial, domain, DateTime.UtcNow, additionalDomain);
                if (updated.Count == 0) return;
                foreach (var cookie in updated)
                {
                    var path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path;
                    var webCookie = core.CookieManager.CreateCookie(cookie.Name, cookie.Value, cookie.Domain, path);
                    webCookie.IsSecure = cookie.Secure;
                    webCookie.IsHttpOnly = cookie.HttpOnly;
                    if (originalSameSite?.TryGetValue((cookie.Name, cookie.Domain, path), out var sameSite) == true)
                        webCookie.SameSite = sameSite;
                    if (cookie.Expires > DateTime.MinValue)
                        webCookie.Expires = cookie.Expires.ToUniversalTime();
                    core.CookieManager.AddOrUpdateCookie(webCookie);
                }
                // Force a round-trip through Chromium's CookieManager so rotated cookies flush before the WebView closes.
                _ = await core.CookieManager.GetCookiesAsync(flushAddress);
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException) { }
        }

        public void Dispose() => Client.Dispose();
    }
}
