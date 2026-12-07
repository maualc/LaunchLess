using LaunchLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Persists the Ubisoft Connect web session (including the rotating remember-me ticket) encrypted with DPAPI in the
/// active profile's library database so restarts and app updates do not require re-authenticating in WebView2.
/// </summary>
public sealed class UbisoftSessionStore(LibraryStore store)
{
    public const string PreferenceKey = Storefronts.AccountLibraryPreferenceKeys.UbisoftSession;
    private const string EntropyScope = "UbisoftWebSession/v1";

    private sealed record StoredSession(
        int Version,
        string UserId,
        string Name,
        string Ticket,
        string SessionId,
        string? RememberMeTicket,
        DateTimeOffset? ExpiresAtUtc);

    public async Task<UbisoftWebSession?> GetAsync(CancellationToken ct = default)
    {
        var saved = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(saved)) return null;
        try
        {
            var plain = DataProtectionHelper.Unprotect(Convert.FromBase64String(saved), EntropyScope);
            StoredSession? stored;
            try { stored = JsonSerializer.Deserialize<StoredSession>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (stored is not { Version: 1 } || string.IsNullOrWhiteSpace(stored.UserId))
                return null;
            var hasTicket = !string.IsNullOrWhiteSpace(stored.Ticket) && !string.IsNullOrWhiteSpace(stored.SessionId);
            var hasRemember = !string.IsNullOrWhiteSpace(stored.RememberMeTicket);
            if (!hasTicket && !hasRemember) return null;
            return new UbisoftWebSession(
                stored.UserId,
                string.IsNullOrWhiteSpace(stored.Name) ? "Ubisoft" : stored.Name,
                stored.Ticket ?? "",
                stored.SessionId ?? "",
                hasRemember ? stored.RememberMeTicket : null,
                stored.ExpiresAtUtc);
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    public async Task SaveAsync(UbisoftWebSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.UserId)) return;
        var existing = await GetAsync(ct).ConfigureAwait(false);
        var remember = !string.IsNullOrWhiteSpace(session.RememberMeTicket)
            ? session.RememberMeTicket
            : existing is not null && string.Equals(existing.UserId, session.UserId, StringComparison.OrdinalIgnoreCase)
                ? existing.RememberMeTicket
                : null;
        var ticket = !string.IsNullOrWhiteSpace(session.Ticket) ? session.Ticket
            : existing is not null && string.Equals(existing.UserId, session.UserId, StringComparison.OrdinalIgnoreCase)
                ? existing.Ticket : "";
        var sessionId = !string.IsNullOrWhiteSpace(session.SessionId) ? session.SessionId
            : existing is not null && string.Equals(existing.UserId, session.UserId, StringComparison.OrdinalIgnoreCase)
                ? existing.SessionId : "";
        var expiresAtUtc = session.ExpiresAtUtc
            ?? (existing is not null && string.Equals(existing.UserId, session.UserId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.Ticket, ticket, StringComparison.Ordinal)
                ? existing.ExpiresAtUtc : null);
        if (string.IsNullOrWhiteSpace(ticket) && string.IsNullOrWhiteSpace(remember)) return;

        var payload = new StoredSession(1, session.UserId, string.IsNullOrWhiteSpace(session.Name) ? "Ubisoft" : session.Name,
            ticket, sessionId, remember, expiresAtUtc);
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
