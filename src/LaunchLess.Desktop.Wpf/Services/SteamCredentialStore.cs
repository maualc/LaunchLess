using LaunchLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services;

public sealed class SteamCredentialStore(LibraryStore store)
{
    private const string EntropyScope = "SteamCredential/v1";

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
            protectedKey = DataProtectionHelper.Protect(plainKey, EntropyScope);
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
        var plainKey = DataProtectionHelper.Unprotect(protectedKey, EntropyScope);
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

    /// <summary>
    /// Resolves the SteamID64 of the currently connected Steam account, regardless of whether the user connected via
    /// Steam Web Session, API key, or an active Steam provider account record.
    /// </summary>
    public async Task<string?> GetConnectedSteamIdAsync(CancellationToken cancellationToken = default)
    {
        var method = await store.GetPreferenceAsync("steam.libraryAuth.method", cancellationToken);
        string? webAccountId = null;
        try { webAccountId = (await new Authentication.SteamWebSessionStore(store).GetAsync(cancellationToken))?.AccountId; }
        catch (CryptographicException) { }

        var apiSteamId = await GetSteamIdAsync(cancellationToken);
        var ordered = string.Equals(method, "web", StringComparison.OrdinalIgnoreCase)
            ? new[] { webAccountId, apiSteamId }
            : new[] { apiSteamId, webAccountId };
        foreach (var candidate in ordered)
            if (IsValidSteamId64(candidate)) return candidate;

        var providerAccountId = await store.GetActiveProviderAccountExternalIdAsync("Steam", cancellationToken);
        return IsValidSteamId64(providerAccountId) ? providerAccountId : null;
    }

    private static bool IsValidSteamId64(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length is >= 15 and <= 20 && value.All(char.IsAsciiDigit);

    public Task RemoveAsync(CancellationToken cancellationToken = default) =>
        store.DeletePreferencesAsync(["steam.apiKey.protected", "steam.id", "steam.libraryAuth.method"], cancellationToken);

    public Task RemoveAllAsync(CancellationToken cancellationToken = default) =>
        store.DeletePreferencesAsync(["steam.apiKey.protected", "steam.id", "steam.libraryAuth.method", "steam.webSession.protected.v1"], cancellationToken);
}
