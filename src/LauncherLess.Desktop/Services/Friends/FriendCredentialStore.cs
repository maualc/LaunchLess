using LauncherLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Friends;

/// <summary>The saved sign-in of a platform connected only for its friends (Xbox, PlayStation).</summary>
public sealed class FriendCredential
{
    public string AccountId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset RefreshExpiresAtUtc { get; set; } = DateTimeOffset.MaxValue;
}

/// <summary>
/// Keeps those sign-ins protected for the Windows user (DPAPI) in the profile's library. Nothing of them is written to logs,
/// and disconnecting removes them.
/// </summary>
public sealed class FriendCredentialStore(LibraryStore store)
{
    private static string Key(string provider) => "friends." + provider.ToLowerInvariant() + ".protected.v1";
    private static byte[] Entropy(string provider) => Encoding.UTF8.GetBytes("LauncherLess/Friends/" + provider + "/v1");

    public async Task SaveAsync(string provider, FriendCredential credential, CancellationToken ct = default)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(credential);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, Entropy(provider), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await store.SetPreferenceAsync(Key(provider), Convert.ToBase64String(encrypted), ct); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public async Task<FriendCredential?> GetAsync(string provider, CancellationToken ct = default)
    {
        var value = await store.GetPreferenceAsync(Key(provider), ct);
        if (string.IsNullOrWhiteSpace(value)) return null;
        byte[] plain;
        try { plain = ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy(provider), DataProtectionScope.CurrentUser); }
        catch (Exception error) when (error is CryptographicException or FormatException) { return null; }
        try
        {
            var credential = JsonSerializer.Deserialize<FriendCredential>(plain);
            return credential is { RefreshToken.Length: > 0 } ? credential : null;
        }
        catch (JsonException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public Task RemoveAsync(string provider, CancellationToken ct = default) => store.DeletePreferencesAsync([Key(provider)], ct);
}
