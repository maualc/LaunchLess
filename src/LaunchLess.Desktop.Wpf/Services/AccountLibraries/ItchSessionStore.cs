using LaunchLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

public sealed record ItchStoredSession(string AccountId, string DisplayName, string ApiKey, bool WindowsOnly = true)
{
    public override string ToString() => $"ItchStoredSession {{ AccountId = {AccountId}, DisplayName = {DisplayName}, WindowsOnly = {WindowsOnly} }}";
}

/// <summary>
/// Persists the user's itch.io API key encrypted with DPAPI in the active profile's device credentials
/// store so background and manual library syncs work without storing plaintext credentials.
/// </summary>
public sealed class ItchSessionStore(LibraryStore store)
{
    public const string PreferenceKey = Storefronts.AccountLibraryPreferenceKeys.ItchSession;
    private const string EntropyScope = "ItchAccountSession/v1";

    private sealed record StoredPayload(int Version, string AccountId, string DisplayName, string ApiKey, bool WindowsOnly);

    public async Task<ItchStoredSession?> GetAsync(CancellationToken ct = default)
    {
        var saved = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(saved)) return null;
        try
        {
            var plain = DataProtectionHelper.Unprotect(Convert.FromBase64String(saved), EntropyScope);
            StoredPayload? payload;
            try { payload = JsonSerializer.Deserialize<StoredPayload>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (payload is not { Version: 1 }
                || string.IsNullOrWhiteSpace(payload.AccountId)
                || string.IsNullOrWhiteSpace(payload.ApiKey))
                return null;
            return new ItchStoredSession(
                payload.AccountId.Trim(),
                string.IsNullOrWhiteSpace(payload.DisplayName) ? "itch.io" : payload.DisplayName.Trim(),
                payload.ApiKey.Trim(),
                payload.WindowsOnly);
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    public async Task SaveAsync(ItchStoredSession session, CancellationToken ct = default)
    {
        if (session is null || string.IsNullOrWhiteSpace(session.AccountId) || string.IsNullOrWhiteSpace(session.ApiKey))
            return;
        var payload = new StoredPayload(
            1,
            session.AccountId.Trim(),
            string.IsNullOrWhiteSpace(session.DisplayName) ? "itch.io" : session.DisplayName.Trim(),
            session.ApiKey.Trim(),
            session.WindowsOnly);
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] encrypted;
        try { encrypted = DataProtectionHelper.Protect(plain, EntropyScope); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await store.SetPreferenceAsync(PreferenceKey, Convert.ToBase64String(encrypted), ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync([PreferenceKey], ct);
}
