using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Authentication;

/// <summary>Reads the established browser profile without opening a sign-in window.</summary>
public sealed class SavedStoreSessionReader(Func<IntPtr> parentWindow, string? profileRoot = null)
{
    public async Task<AccountLibrarySnapshot> ReadGogAsync(string expectedAccount, CancellationToken ct, string alternateProfile = "default")
    {
        foreach (var profile in new[] { "library-sign-in", alternateProfile }.Distinct(StringComparer.Ordinal))
        {
            try { return await ReadGogProfileAsync(profile, expectedAccount, ct); }
            catch (Exception error) when (SyncFailureClassifier.Classify(error) == SyncFailureCategory.Authentication) { }
        }
        throw new ProviderConnectionRequiredException("Vuelve a conectar GOG para actualizar la biblioteca.");
    }

    private Task<AccountLibrarySnapshot> ReadGogProfileAsync(string profile, string expectedAccount, CancellationToken ct) =>
        WithProfileAsync("GOG", profile, async core =>
        {
            using var http = await StorefrontAccountService.CreateGogClientAsync(core);
            AccountLibrarySnapshot snapshot;
            try { snapshot = await new AccountLibraryClient(http).ReadGogAsync(ct); }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Inicia sesión en GOG", StringComparison.Ordinal))
            { throw new ProviderConnectionRequiredException("Vuelve a conectar GOG para actualizar la biblioteca."); }
            if (snapshot.AccountId != expectedAccount)
                throw new ProviderConnectionRequiredException("La sesión guardada de GOG pertenece a otra cuenta. Vuelve a conectar GOG.");
            return snapshot;
        }, ct);

    /// <summary>
    /// The access of the saved GOG sign-in (the one gog.com gives its own pages), for the friends of the account. It is kept in
    /// memory only, until it expires.
    /// </summary>
    public async Task<Friends.GogWebAccess> ReadGogWebAccessAsync(string expectedAccount, CancellationToken ct, string alternateProfile = "default")
    {
        foreach (var profile in new[] { "library-sign-in", alternateProfile }.Distinct(StringComparer.Ordinal))
        {
            try
            {
                return await WithProfileAsync("GOG", profile, async core =>
                {
                    using var http = await StorefrontAccountService.CreateGogClientAsync(core);
                    using var response = await http.GetAsync("https://menu.gog.com/v1/account/basic", ct);
                    if (!response.IsSuccessStatusCode) throw new ProviderConnectionRequiredException("Vuelve a conectar GOG.");
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    var access = Friends.GogFriendSource.ParseWebAccess(document.RootElement)
                        ?? throw new ProviderConnectionRequiredException("Vuelve a conectar GOG.");
                    if (access.UserId != expectedAccount) throw new ProviderConnectionRequiredException("La sesión guardada de GOG pertenece a otra cuenta.");
                    return access;
                }, ct);
            }
            catch (Exception error) when (error is ProviderConnectionRequiredException
                || SyncFailureClassifier.Classify(error) == SyncFailureCategory.Authentication) { }
        }
        throw new ProviderConnectionRequiredException("Vuelve a conectar GOG.");
    }

    /// <summary>The access of the saved EA sign-in (the Bearer token of accounts.ea.com), for the friends and achievements of the account.</summary>
    public async Task<Friends.EaWebAccess> ReadEaWebAccessAsync(string expectedAccount, CancellationToken ct)
    {
        try
        {
            var access = await WithProfileAsync("EA", "library-sign-in", async core =>
            {
                try
                {
                    using var session = await StoreAccountLibraryReader.CreateSessionAsync(core, EaAccountClient.TokenUrl, "ea.com", includeAllPaths: true);
                    try { return await new EaAccountClient(session.Client).ReadWebAccessAsync(ct); }
                    finally { await session.PersistAsync(core); }
                }
                catch (AccountLibrarySignInRequiredException)
                {
                    await StoreAccountLibraryReader.TryRefreshEaSessionInBrowserAsync(core, ct);
                    using var retry = await StoreAccountLibraryReader.CreateSessionAsync(core, EaAccountClient.TokenUrl, "ea.com", includeAllPaths: true);
                    try { return await new EaAccountClient(retry.Client).ReadWebAccessAsync(ct); }
                    finally { await retry.PersistAsync(core); }
                }
            }, ct);
            if (!string.Equals(access.AccountId, expectedAccount, StringComparison.OrdinalIgnoreCase))
                throw new ProviderConnectionRequiredException("La sesión guardada de EA pertenece a otra cuenta. Vuelve a conectar EA.");
            return access;
        }
        catch (Exception error) when (error is ProviderConnectionRequiredException || StoreAccountLibraryReader.IsSignInRequired(error))
        {
            throw new ProviderConnectionRequiredException("Vuelve a conectar EA.");
        }
    }

    /// <summary>The saved BearerToken cookie of rockstargames.com, renewed silently from its persistent browser profile when expired.</summary>
    public async Task<string?> ReadRockstarBearerTokenAsync(CancellationToken ct, bool forceRefresh = false)
    {
        try
        {
            return await WithProfileAsync("Rockstar", "library-sign-in",
                core => StoreAccountLibraryReader.ReadRockstarBearerTokenAsync(core, interactive: false, ct, forceRefresh), ct);
        }
        catch (Exception error) when (error is ProviderConnectionRequiredException || StoreAccountLibraryReader.IsSignInRequired(error))
        {
            return null;
        }
    }

    /// <summary>The saved web session of connect.ubisoft.com, for the friends of the account.</summary>
    public async Task<UbisoftWebSession> ReadUbisoftSessionAsync(string expectedAccount, CancellationToken ct)
    {
        try
        {
            var session = await WithProfileAsync("Ubisoft", "library-sign-in", async core =>
                await StoreAccountLibraryReader.ReadUbisoftSessionAsync(core, interactive: false, ct)
                ?? throw new AccountLibrarySignInRequiredException(UbisoftAccountClient.SignInRequiredMessage), ct);
            if (!string.Equals(session.UserId, expectedAccount, StringComparison.OrdinalIgnoreCase))
                throw new ProviderConnectionRequiredException("La sesión guardada de Ubisoft Connect pertenece a otra cuenta. Vuelve a conectar Ubisoft Connect.");
            return session;
        }
        catch (Exception error) when (error is ProviderConnectionRequiredException || StoreAccountLibraryReader.IsSignInRequired(error))
        {
            throw new ProviderConnectionRequiredException("Vuelve a conectar Ubisoft Connect.");
        }
    }

    /// <summary>The library of an EA, Ubisoft or Battle.net account, read with the sign-in saved by its connection.</summary>
    public async Task<AccountLibrarySnapshot> ReadAccountLibraryAsync(
        string provider,
        string expectedAccount,
        CancellationToken ct,
        Func<UbisoftWebSession, CancellationToken, Task>? onUbisoftSessionUpdated = null,
        Func<string, IReadOnlyList<StoredWebCookie>, CancellationToken, Task>? onBattleNetCookiesUpdated = null,
        IReadOnlyList<StoredWebCookie>? seedBattleNetCookies = null)
    {
        var name = ConnectionProviderRegistry.Find(provider)?.Name ?? provider;
        try
        {
            var snapshot = await WithProfileAsync(provider, "library-sign-in",
                core => StoreAccountLibraryReader.ReadAsync(
                    provider,
                    core,
                    interactive: false,
                    ct,
                    onUbisoftSessionUpdated: onUbisoftSessionUpdated,
                    onBattleNetCookiesUpdated: onBattleNetCookiesUpdated is null ? null : (accountId, cookies, token) =>
                        string.Equals(accountId, expectedAccount, StringComparison.OrdinalIgnoreCase)
                            ? onBattleNetCookiesUpdated(accountId, cookies, token) : Task.CompletedTask,
                    seedBattleNetCookies: seedBattleNetCookies), ct,
                allowCreate: provider == "BattleNet" && seedBattleNetCookies is { Count: > 0 });
            if (!string.Equals(snapshot.AccountId, expectedAccount, StringComparison.OrdinalIgnoreCase))
                throw new ProviderConnectionRequiredException($"La sesión guardada de {name} pertenece a otra cuenta. Vuelve a conectar {name}.");
            return snapshot;
        }
        catch (Exception error) when (StoreAccountLibraryReader.IsSignInRequired(error))
        {
            throw new ProviderConnectionRequiredException($"Vuelve a conectar {name} para actualizar la biblioteca.");
        }
    }

    public Task<SteamWebSessionValidation> RenewSteamAsync(SteamWebSessionCandidate expected, SteamWebApiClient api, CancellationToken ct) =>
        WithProfileAsync("Steam", expected.ProfileId, async core =>
        {
            await StorefrontAccountService.NavigateAsync(core, new Uri("https://store.steampowered.com/explore/"), ct);
            if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var source) || !StoreWebViewHost.IsAllowedOfficialPage("Steam", source)
                || !source.Host.Equals("store.steampowered.com", StringComparison.OrdinalIgnoreCase))
                throw new ProviderConnectionRequiredException("Vuelve a conectar Steam desde la página oficial.");
            var serialized = await core.ExecuteScriptAsync(StorefrontAccountService.SteamConfigurationScript);
            ct.ThrowIfCancellationRequested();
            if (core.Source != source.AbsoluteUri)
                throw new ProviderConnectionRequiredException("La sesión de Steam cambió durante la verificación.");
            var json = JsonSerializer.Deserialize<string>(serialized);
            if (string.IsNullOrWhiteSpace(json)) throw new ProviderConnectionRequiredException("Vuelve a conectar Steam desde la página oficial.");
            using var config = JsonDocument.Parse(json);
            var storeLoginCookie = await SteamWebSessionParser.ReadStoreLoginSecureCookieAsync(core);
            ct.ThrowIfCancellationRequested();
            var result = SteamWebSessionParser.Parse(
                config.RootElement.GetProperty("userInfo").GetString(),
                config.RootElement.GetProperty("storeUserConfig").GetString(),
                expected.ProfileId,
                storeLoginCookie);
            if (result.Candidate is not { } candidate || candidate.AccountId != expected.AccountId)
                throw new ProviderConnectionRequiredException("La sesión de Steam ha caducado o pertenece a otra cuenta. Vuelve a conectar Steam.");
            // Existing Community authorization remains scoped to the same verified account.
            candidate = candidate.WithCommunityCookies(expected.CommunityCookies);
            return await new SteamWebSessionService(api).VerifyAsync(candidate, ct);
        }, ct);

    private static readonly TimeSpan WebViewInitializationTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProfileGateTimeout = TimeSpan.FromSeconds(15);

    private async Task<T> WithProfileAsync<T>(string provider, string profile, Func<CoreWebView2, Task<T>> read, CancellationToken ct, bool allowCreate = false)
    {
        ct.ThrowIfCancellationRequested();
        var path = StorefrontSessionManager.ProfilePath(provider, profile, profileRoot);
        if (!allowCreate && !Directory.Exists(path)) throw new ProviderConnectionRequiredException($"Vuelve a conectar {provider} para actualizar la biblioteca.");
        if (WebProfileLifetime.IsInteractiveLeased(path))
            throw new InvalidOperationException($"El perfil web de {provider} está abierto en otra ventana.");
        using var gate = await WebProfileLifetime.TryEnterBackgroundGateAsync(path, ProfileGateTimeout, ct)
            ?? throw new InvalidOperationException($"El perfil web de {provider} está ocupado en este momento.");
        if (WebProfileLifetime.IsInteractiveLeased(path))
            throw new InvalidOperationException($"El perfil web de {provider} está abierto en otra ventana.");
        using var lease = WebProfileLifetime.AcquirePath(path);
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: path).WaitAsync(WebViewInitializationTimeout, ct);
        ct.ThrowIfCancellationRequested();
        var controller = await environment.CreateCoreWebView2ControllerAsync(parentWindow()).WaitAsync(WebViewInitializationTimeout, ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            controller.IsVisible = false;
            var core = controller.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            core.NavigationStarting += (_, args) => args.Cancel = !Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri)
                || !StoreWebViewHost.IsAllowedOfficialPage(provider, uri);
            return await read(core);
        }
        finally { controller.Close(); }
    }
}
