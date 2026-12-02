using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Epic;
using Microsoft.Web.WebView2.Core;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Storefronts;

public sealed class StorefrontValidation
{
    public required string Provider { get; init; }
    public required string AccountId { get; init; }
    public required string DisplayName { get; init; }
    public SteamWebSessionValidation? Steam { get; init; }
    public EpicAuthenticationResult? Epic { get; init; }
    public AccountLibrarySnapshot? Gog { get; init; }
    /// <summary>The library read while connecting EA, Ubisoft or Battle.net.</summary>
    public AccountLibrarySnapshot? AccountLibrary { get; init; }
    /// <summary>The Ubisoft session (including remember-me ticket) captured while connecting Ubisoft Connect.</summary>
    public UbisoftWebSession? UbisoftSession { get; init; }
    /// <summary>The Battle.net cookies captured while connecting Battle.net.</summary>
    public IReadOnlyList<StoredWebCookie>? BattleNetCookies { get; init; }
    /// <summary>The Xbox OAuth session captured while connecting Xbox / PC Game Pass.</summary>
    public XboxStoredSession? XboxSession { get; init; }
    /// <summary>The itch.io API key session captured while connecting itch.io.</summary>
    public ItchStoredSession? ItchSession { get; init; }
}

public sealed class StorefrontSignInRequiredException() : InvalidOperationException("Completa el acceso en la página oficial y pulsa Validar sesión.");

public sealed class StorefrontAccountService(SteamWebApiClient steam, EpicApiClient epic)
{
    internal const string SteamConfigurationScript = "(() => { const n=document.querySelector('#application_config'); return n?JSON.stringify({userInfo:n.getAttribute('data-userinfo')||'',storeUserConfig:n.getAttribute('data-store_user_config')||''}):null; })()";

    public async Task<StorefrontValidation> ValidateAsync(StorefrontWebViewHost host, bool begin, CancellationToken ct)
    {
        var core = host.RequireCore();
        switch (host.Store.Id)
        {
            case "Steam":
            {
                if (!host.Store.Owns(new Uri(core.Source)) || new Uri(core.Source).Host.EndsWith("steamcommunity.com", StringComparison.OrdinalIgnoreCase))
                    await NavigateAsync(core, host.Store.Home, ct);
                var source = core.Source;
                var configuration = await core.ExecuteScriptAsync(SteamConfigurationScript);
                ct.ThrowIfCancellationRequested();
                if (core.Source != source || !host.Store.Owns(new Uri(core.Source))) throw new StorefrontSignInRequiredException();
                var raw = JsonSerializer.Deserialize<string>(configuration);
                if (string.IsNullOrWhiteSpace(raw)) throw new StorefrontSignInRequiredException();
                using var json = JsonDocument.Parse(raw);
                var storeLoginCookie = await SteamWebSessionParser.ReadStoreLoginSecureCookieAsync(core);
                ct.ThrowIfCancellationRequested();
                var parsed = SteamWebSessionParser.Parse(
                    json.RootElement.GetProperty("userInfo").GetString(),
                    json.RootElement.GetProperty("storeUserConfig").GetString(),
                    host.ProfileId,
                    storeLoginCookie);
                if (parsed.Candidate is not { } candidate) throw new StorefrontSignInRequiredException();
                var validation = await new SteamWebSessionService(steam).VerifyAsync(candidate, ct);
                // Verify Community identity on its own page before attaching cookies to the connector.
                try
                {
                    await NavigateAsync(core, new Uri("https://steamcommunity.com/my/"), ct);
                    if (Uri.TryCreate(core.Source, UriKind.Absolute, out var community) && StoreWebViewHost.IsAllowedOfficialPage("Steam", community)
                        && (community.Host == "steamcommunity.com" || community.Host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase)))
                    {
                        var encoded = await core.ExecuteScriptAsync(SteamWebSessionParser.ReadCommunityIdentityScript);
                        var text = JsonSerializer.Deserialize<string>(encoded);
                        if (core.Source == community.AbsoluteUri
                            && SteamWebSessionParser.VerifyCommunityIdentityPayload(text, candidate.AccountId))
                        {
                            var cookies = (await core.CookieManager.GetCookiesAsync("https://steamcommunity.com/"))
                                .Select(c => new SteamCommunityCookie { Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path, IsSecure = c.IsSecure, IsHttpOnly = c.IsHttpOnly })
                                .Where(SteamCommunityCookie.IsValid).OrderBy(c => c.Name == "steamLoginSecure" ? 0 : 1).Take(100).ToArray();
                            if (cookies.Any(c => string.Equals(c.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)
                                && SteamWebSessionParser.TryExtractAccessTokenFromSteamLoginSecure(c.Value, candidate.AccountId, out _)))
                                validation = validation.WithCandidate(candidate.WithCommunityCookies(cookies));
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is InvalidOperationException or JsonException or TimeoutException or System.Runtime.InteropServices.COMException) { }
                return new() { Provider = "Steam", AccountId = candidate.AccountId, DisplayName = candidate.DisplayName, Steam = validation };
            }
            case "Epic":
            {
                if (begin) await NavigateAsync(core, new Uri("https://www.epicgames.com/id/api/redirect?clientId=34a02cf8f4414e29b15921876da36f9a&responseType=code"), ct);
                if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var page) || !host.Store.Owns(page)) throw new StorefrontSignInRequiredException();
                var serialized = await core.ExecuteScriptAsync("document.body?.innerText || ''");
                ct.ThrowIfCancellationRequested();
                if (core.Source != page.AbsoluteUri) throw new StorefrontSignInRequiredException();
                var body = JsonSerializer.Deserialize<string>(serialized) ?? "";
                if (!EpicAuthorizationCapture.TryGetCodeFromRedirectResponse(page, body, out var code)
                    && !EpicAuthorizationCapture.TryGetCodeFromLoginPage(page, body, out code)) throw new StorefrontSignInRequiredException();
                var result = await new EpicAuthenticationService(epic).AuthenticateAsync(code, ct: ct);
                return new() { Provider = "Epic", AccountId = result.Session.AccountId, DisplayName = result.Session.DisplayName, Epic = result };
            }
            case "GOG":
            {
                using var http = await CreateGogClientAsync(core);
                AccountLibrarySnapshot snapshot;
                try { snapshot = await new AccountLibraryClient(http).ReadGogAsync(ct); }
                catch (InvalidOperationException e) when (e.Message.StartsWith("Inicia sesión en GOG", StringComparison.Ordinal))
                { throw new StorefrontSignInRequiredException(); }
                return new() { Provider = "GOG", AccountId = snapshot.AccountId, DisplayName = snapshot.DisplayName, Gog = snapshot };
            }
            default: throw new ArgumentException("Tienda no compatible.");
        }
    }

    public static async Task<HttpClient> CreateGogClientAsync(CoreWebView2 core)
    {
        var cookies = new CookieContainer();
        foreach (var c in await core.CookieManager.GetCookiesAsync("https://www.gog.com/"))
            if (c.Domain.TrimStart('.').Equals("gog.com", StringComparison.OrdinalIgnoreCase) || c.Domain.EndsWith(".gog.com", StringComparison.OrdinalIgnoreCase))
                cookies.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain) { Secure = c.IsSecure, HttpOnly = c.IsHttpOnly });
        return new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public static async Task NavigateAsync(CoreWebView2 core, Uri uri, CancellationToken ct)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CoreWebView2NavigationCompletedEventArgs> handler = (_, e) =>
        {
            if (e.IsSuccess) completed.TrySetResult();
            else completed.TrySetException(new InvalidOperationException("No se pudo cargar la página de verificación. Vuelve a intentarlo."));
        };
        core.NavigationCompleted += handler;
        try { core.Navigate(uri.AbsoluteUri); await completed.Task.WaitAsync(TimeSpan.FromSeconds(30), ct); }
        finally { core.NavigationCompleted -= handler; }
    }
}
