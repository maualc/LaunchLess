using LauncherLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;

namespace LauncherLess.Desktop.Services;

public sealed class SteamCredentialStore(LibraryStore store)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/SteamCredential/v1");

    public async Task SaveAsync(string apiKey, string steamId, CancellationToken cancellationToken = default)
    {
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
            await store.SetPreferenceAsync("steam.apiKey.protected", Convert.ToBase64String(protectedKey), cancellationToken);
            await store.SetPreferenceAsync("steam.id", steamId, cancellationToken);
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
        store.DeletePreferencesAsync(["steam.apiKey.protected", "steam.id"], cancellationToken);
}
