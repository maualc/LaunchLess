using LauncherLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;

namespace LauncherLess.Desktop.Services;

public sealed class SteamCredentialStore(LibraryStore store)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/SteamCredential/v1");

    public async Task SaveAsync(string apiKey, string steamId, CancellationToken cancellationToken = default)
    {
        SteamIntegrationService.ValidateCredentials(apiKey, steamId);
        Authentication.SteamWebSessionCandidate? webSession = null;
        try { webSession = await new Authentication.SteamWebSessionStore(store).GetAsync(cancellationToken); }
        catch (CryptographicException) { }
        var plainKey = Encoding.UTF8.GetBytes(apiKey);
        byte[] protectedKey;
        try
        {
            protectedKey = ProtectedData.Protect(plainKey, Entropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainKey);
        }

        try
        {
            await store.SetPreferencesAsync(new Dictionary<string, string>
            {
                ["steam.apiKey.protected"] = Convert.ToBase64String(protectedKey),
                ["steam.id"] = steamId,
                ["steam.libraryAuth.method"] = webSession?.AccountId == steamId ? "web" : "api"
            }, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedKey);
        }
    }

    public async Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default)
    {
        var stored = await store.GetPreferenceAsync("steam.apiKey.protected", cancellationToken);
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        var protectedKey = Convert.FromBase64String(stored);
        var plainKey = ProtectedData.Unprotect(protectedKey, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(plainKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainKey);
            CryptographicOperations.ZeroMemory(protectedKey);
        }
    }

    public Task<string?> GetSteamIdAsync(CancellationToken cancellationToken = default) =>
        store.GetPreferenceAsync("steam.id", cancellationToken);

    public Task RemoveAsync(CancellationToken cancellationToken = default) =>
        store.DeletePreferencesAsync(["steam.apiKey.protected", "steam.id", "steam.libraryAuth.method"], cancellationToken);

    public Task RemoveAllAsync(CancellationToken cancellationToken = default) =>
        store.DeletePreferencesAsync(["steam.apiKey.protected", "steam.id", "steam.libraryAuth.method", "steam.webSession.protected.v1"], cancellationToken);
}
