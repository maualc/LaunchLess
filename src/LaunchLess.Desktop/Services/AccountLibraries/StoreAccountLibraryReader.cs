using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Reads an account library with the web session of a store's sign-in page, for the stores whose library comes from
/// their web pages (GOG, EA, Ubisoft and Battle.net). Session data is used in memory for requests to the store.
/// </summary>
public static class StoreAccountLibraryReader
{
    public static bool Supports(string provider) => provider is "GOG" or "EA" or "Ubisoft" or "BattleNet";

    public static Uri LoginUri(string provider) => provider switch
    {
        "GOG" => new("https://www.gog.com/account/"),
        "EA" => new("https://www.ea.com/login"),
        "Ubisoft" => UbisoftAccountClient.LoginUri,
        "BattleNet" => BattleNetAccountClient.LoginUri,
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
    public static async Task<AccountLibrarySnapshot> ReadAsync(string provider, CoreWebView2 core, bool interactive, CancellationToken ct, IProgress<int>? progress = null)
    {
        switch (provider)
        {
            case "GOG":
            {
                using var http = await CreateClientAsync(core, "https://www.gog.com/", "gog.com");
                return await new AccountLibraryClient(http).ReadGogAsync(ct, progress);
            }
            case "EA":
            {
                using var http = await CreateClientAsync(core, EaAccountClient.TokenUrl, "ea.com", includeAllPaths: true);
                return await new EaAccountClient(http).ReadAsync(ct, progress);
            }
            case "BattleNet":
            {
                if (!interactive)
                {
                    // The account pages renew their sign-in through this page; without it a saved session reads as signed out.
                    try { await StorefrontAccountService.NavigateAsync(core, BattleNetAccountClient.SessionRefreshUri, ct); }
                    catch (InvalidOperationException) { }
                    catch (TimeoutException) { }
                }
                using var http = await CreateClientAsync(core, "https://account.battle.net/", "battle.net");
                return await new BattleNetAccountClient(http).ReadAsync(ct, progress);
            }
            case "Ubisoft":
            {
                var session = await ReadUbisoftSessionAsync(core, interactive, ct)
                    ?? throw new AccountLibrarySignInRequiredException(UbisoftAccountClient.SignInRequiredMessage);
                using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
                return await new UbisoftAccountClient(http).ReadAsync(session, ct, progress);
            }
            default: throw new ArgumentException("Proveedor no compatible.", nameof(provider));
        }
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
        if (!OnConnect(core))
        {
            if (interactive) return null;
            await StorefrontAccountService.NavigateAsync(core, UbisoftAccountClient.LoginUri, ct);
        }
        // A remembered sign-in moves on to the ready page by itself and stores a fresh ticket.
        for (var attempt = 0; attempt < (interactive ? 1 : 10); attempt++)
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
            if (UbisoftWebSession.Parse(login, remember) is { } session) return session;
        }
        return null;
    }

    /// <summary>An HTTP client carrying the browser cookies of one store domain (and its subdomains) only.</summary>
    public static async Task<HttpClient> CreateClientAsync(CoreWebView2 core, string address, string domain, bool includeAllPaths = false)
    {
        var cookies = new CookieContainer();
        var nowUtc = DateTime.UtcNow;
        // Passing "" to GetCookiesAsync includes sub-path cookies (such as EA's /connect remid/sid) while staying filtered strictly to the store domain.
        var rawCookies = await core.CookieManager.GetCookiesAsync(includeAllPaths ? "" : address);
        foreach (var cookie in rawCookies)
        {
            var cookieDomain = cookie.Domain.TrimStart('.');
            if (!cookieDomain.Equals(domain, StringComparison.OrdinalIgnoreCase) && !cookieDomain.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) continue;
            if (!cookie.IsSession && cookie.Expires > DateTime.MinValue && cookie.Expires.ToUniversalTime() <= nowUtc) continue;
            // A cookie .NET cannot represent is left out; the page keeps it for itself.
            try
            {
                var path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path;
                cookies.Add(new Cookie(cookie.Name, cookie.Value, path, cookie.Domain) { Secure = cookie.IsSecure, HttpOnly = cookie.IsHttpOnly });
            }
            catch (CookieException) { }
        }
        return new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    }
}
