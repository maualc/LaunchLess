using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.AccountLibraries;
using LauncherLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Authentication;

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

    /// <summary>The library of an EA, Ubisoft or Battle.net account, read with the sign-in saved by its connection.</summary>
    public async Task<AccountLibrarySnapshot> ReadAccountLibraryAsync(string provider, string expectedAccount, CancellationToken ct)
    {
        var name = ConnectionProviderRegistry.Find(provider)?.Name ?? provider;
        try
        {
            var snapshot = await WithProfileAsync(provider, "library-sign-in",
                core => StoreAccountLibraryReader.ReadAsync(provider, core, interactive: false, ct), ct);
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
            var result = SteamWebSessionParser.Parse(config.RootElement.GetProperty("userInfo").GetString(),
                config.RootElement.GetProperty("storeUserConfig").GetString(), expected.ProfileId);
            if (result.Candidate is not { } candidate || candidate.AccountId != expected.AccountId)
                throw new ProviderConnectionRequiredException("La sesión de Steam ha caducado o pertenece a otra cuenta. Vuelve a conectar Steam.");
            // Existing Community authorization remains scoped to the same verified account.
            candidate = candidate.WithCommunityCookies(expected.CommunityCookies);
            return await new SteamWebSessionService(api).VerifyAsync(candidate, ct);
        }, ct);

    private async Task<T> WithProfileAsync<T>(string provider, string profile, Func<CoreWebView2, Task<T>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = StorefrontSessionManager.ProfilePath(provider, profile, profileRoot);
        if (!Directory.Exists(path)) throw new ProviderConnectionRequiredException($"Vuelve a conectar {provider} para actualizar la biblioteca.");
        using var lease = WebProfileLifetime.Acquire(provider, profile);
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: path);
        ct.ThrowIfCancellationRequested();
        var controller = await environment.CreateCoreWebView2ControllerAsync(parentWindow());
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
