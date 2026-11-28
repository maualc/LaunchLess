using LaunchLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.Metadata;

/// <summary>
/// Stores the optional SteamGridDB API key locally encrypted with Windows DPAPI (per-user),
/// following the same security boundaries as IgdbCredentialStore.
/// </summary>
public sealed class SteamGridDbCredentialStore(LibraryStore store)
{
    private const string EntropyScope = "SteamGridDBCredential/v1";
    private const string ApiKeyPreference = "metadata.steamgriddb.apiKey.protected";

    public async Task SaveAsync(string apiKey, CancellationToken ct = default)
    {
        apiKey = apiKey.Trim();
        if (apiKey.Length is < 10 or > 256 || apiKey.Any(char.IsControl))
            throw new ArgumentException("La clave API de SteamGridDB no es válida.", nameof(apiKey));

        var plain = Encoding.UTF8.GetBytes(apiKey);
        byte[] protectedKey;
        try { protectedKey = DataProtectionHelper.Protect(plain, EntropyScope); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try
        {
            await store.SetPreferenceAsync(ApiKeyPreference, Convert.ToBase64String(protectedKey), ct);
        }
        finally { CryptographicOperations.ZeroMemory(protectedKey); }
    }

    public async Task<bool> HasKeyAsync(CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(await store.GetPreferenceAsync(ApiKeyPreference, ct));

    public async Task<string?> GetKeyAsync(CancellationToken ct = default)
    {
        var encoded = await store.GetPreferenceAsync(ApiKeyPreference, ct);
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        byte[] protectedKey;
        try { protectedKey = Convert.FromBase64String(encoded); }
        catch (FormatException) { return null; }
        byte[] plain;
        try { plain = DataProtectionHelper.Unprotect(protectedKey, EntropyScope); }
        catch (CryptographicException) { CryptographicOperations.ZeroMemory(protectedKey); return null; }
        try { return Encoding.UTF8.GetString(plain); }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(protectedKey);
        }
    }

    public Task RemoveAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync([ApiKeyPreference], ct);
}
