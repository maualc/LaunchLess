using LaunchLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

public sealed record XboxStoredSession(string Xuid, string Gamertag, string RefreshToken)
{
    public override string ToString() => $"XboxStoredSession {{ Xuid = {Xuid}, Gamertag = {Gamertag} }}";
}

/// <summary>
/// Persists the Microsoft/Xbox Live OAuth refresh token for the connected Xbox account encrypted with DPAPI
/// in the active profile's device credentials store so library and achievement syncs survive restarts.
/// </summary>
public sealed class XboxSessionStore(LibraryStore store)
{
    public const string PreferenceKey = Storefronts.AccountLibraryPreferenceKeys.XboxSession;
    private const string EntropyScope = "XboxAccountSession/v1";

    private sealed record StoredPayload(int Version, string Xuid, string Gamertag, string RefreshToken);

    public async Task<XboxStoredSession?> GetAsync(CancellationToken ct = default)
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
                || string.IsNullOrWhiteSpace(payload.Xuid)
                || string.IsNullOrWhiteSpace(payload.RefreshToken))
                return null;
            return new XboxStoredSession(
                payload.Xuid.Trim(),
                string.IsNullOrWhiteSpace(payload.Gamertag) ? "Xbox" : payload.Gamertag.Trim(),
                payload.RefreshToken.Trim());
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    public async Task SaveAsync(XboxStoredSession session, CancellationToken ct = default)
    {
        if (session is null || string.IsNullOrWhiteSpace(session.Xuid) || string.IsNullOrWhiteSpace(session.RefreshToken))
            return;
        var payload = new StoredPayload(
            1,
            session.Xuid.Trim(),
            string.IsNullOrWhiteSpace(session.Gamertag) ? "Xbox" : session.Gamertag.Trim(),
            session.RefreshToken.Trim());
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
