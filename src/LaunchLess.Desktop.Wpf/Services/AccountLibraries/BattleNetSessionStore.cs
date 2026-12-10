using LaunchLess.Desktop.Infrastructure;
using Microsoft.Web.WebView2.Core;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

public sealed record StoredWebCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    bool Secure,
    bool HttpOnly,
    DateTime? ExpiresUtc,
    CoreWebView2CookieSameSiteKind? SameSite = null);

public sealed record BattleNetStoredSession(string AccountId, IReadOnlyList<StoredWebCookie> Cookies)
{
    public override string ToString() => $"BattleNetStoredSession {{ AccountId = {AccountId}, Cookies = {Cookies.Count} }}";
}

/// <summary>
/// Persists authenticated Battle.net cookies (including session-scoped account.battle.net cookies that Chromium drops
/// on process exit) encrypted with DPAPI in the active profile's library database so restarts and updates stay signed in.
/// </summary>
public sealed class BattleNetSessionStore(LibraryStore store)
{
    public const string PreferenceKey = Storefronts.AccountLibraryPreferenceKeys.BattleNetSession;
    private const string EntropyScope = "BattleNetWebSession/v1";

    private sealed record StoredPayload(int Version, string AccountId, List<StoredWebCookie> Cookies);

    public async Task<BattleNetStoredSession?> GetAsync(CancellationToken ct = default)
    {
        var saved = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(saved)) return null;
        try
        {
            var plain = DataProtectionHelper.Unprotect(Convert.FromBase64String(saved), EntropyScope);
            StoredPayload? payload;
            try { payload = JsonSerializer.Deserialize<StoredPayload>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (payload is not { Version: 1, Cookies.Count: > 0 } || string.IsNullOrWhiteSpace(payload.AccountId))
                return null;
            var now = DateTime.UtcNow;
            var valid = payload.Cookies
                .Where(cookie => !string.IsNullOrWhiteSpace(cookie.Name)
                    && !string.IsNullOrWhiteSpace(cookie.Domain)
                    && IsBattleNetDomain(cookie.Domain)
                    && (cookie.ExpiresUtc is null || cookie.ExpiresUtc.Value > now))
                .ToArray();
            return valid.Length > 0 ? new BattleNetStoredSession(payload.AccountId, valid) : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    public async Task SaveAsync(string accountId, IReadOnlyList<StoredWebCookie> cookies, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountId) || cookies is null || cookies.Count == 0) return;
        var now = DateTime.UtcNow;
        var filtered = cookies
            .Where(cookie => !string.IsNullOrWhiteSpace(cookie.Name)
                && !string.IsNullOrWhiteSpace(cookie.Domain)
                && IsBattleNetDomain(cookie.Domain)
                && (cookie.ExpiresUtc is null || cookie.ExpiresUtc.Value > now))
            .GroupBy(cookie => (cookie.Name, Domain: cookie.Domain.ToLowerInvariant(), Path: string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path))
            .Select(group => group.Last())
            .Take(128)
            .ToList();
        if (filtered.Count == 0) return;

        var payload = new StoredPayload(1, accountId, filtered);
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] encrypted;
        try { encrypted = DataProtectionHelper.Protect(plain, EntropyScope); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await store.SetPreferenceAsync(PreferenceKey, Convert.ToBase64String(encrypted), ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync([PreferenceKey], ct);

    public static bool IsBattleNetDomain(string domain) =>
        StoreAccountLibraryReader.MatchesDomain(domain, "battle.net")
        || StoreAccountLibraryReader.MatchesDomain(domain, "blizzard.com");

    internal static CookieContainer CreateCookieContainer() => new(
        CookieContainer.DefaultCookieLimit, CookieContainer.DefaultCookieLimit, CookieContainer.DefaultCookieLengthLimit);

    public static CookieContainer CreateCookieContainer(IReadOnlyList<StoredWebCookie> cookies)
    {
        var container = CreateCookieContainer();
        var now = DateTime.UtcNow;
        foreach (var item in cookies)
        {
            if (string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Domain) || !IsBattleNetDomain(item.Domain))
                continue;
            if (item.ExpiresUtc is { } exp && exp <= now) continue;
            try
            {
                var cookie = new Cookie(item.Name, item.Value, string.IsNullOrEmpty(item.Path) ? "/" : item.Path, item.Domain)
                {
                    Secure = item.Secure,
                    HttpOnly = item.HttpOnly
                };
                if (item.ExpiresUtc is { } expires) cookie.Expires = expires;
                container.Add(cookie);
            }
            catch (CookieException) { }
        }
        return container;
    }

    internal static IReadOnlyList<StoredWebCookie> MergeRefreshedCookies(
        IReadOnlyList<StoredWebCookie> saved, IReadOnlyList<StoredWebCookie> sent, IReadOnlyList<StoredWebCookie> refreshed)
    {
        var comparer = StoreAccountLibraryReader.CookieKeyComparer.Instance;
        var sentKeys = sent.Select(CookieKey).ToHashSet(comparer);
        var savedCookies = saved.ToDictionary(CookieKey, comparer);
        var updated = refreshed.Select(cookie => savedCookies.TryGetValue(CookieKey(cookie), out var original)
            ? cookie with { SameSite = original.SameSite }
            : cookie);
        // A cookie missing from the HTTP jar only means deletion if the jar accepted it in the first place.
        return updated.Concat(saved.Where(cookie => !sentKeys.Contains(CookieKey(cookie))))
            .DistinctBy(CookieKey, comparer).ToArray();
    }

    private static (string Name, string Domain, string Path) CookieKey(StoredWebCookie cookie) =>
        (cookie.Name, cookie.Domain, string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path);

    public static IReadOnlyList<StoredWebCookie> ExtractFromContainer(CookieContainer container)
    {
        var now = DateTime.UtcNow;
        var list = new List<StoredWebCookie>();
        foreach (Cookie cookie in container.GetAllCookies())
        {
            if (cookie.Expired || string.IsNullOrWhiteSpace(cookie.Name) || !IsBattleNetDomain(cookie.Domain))
                continue;
            DateTime? expiresUtc = cookie.Expires > DateTime.MinValue ? cookie.Expires.ToUniversalTime() : null;
            if (expiresUtc is { } exp && exp <= now) continue;
            list.Add(new StoredWebCookie(
                cookie.Name,
                cookie.Value,
                cookie.Domain,
                string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
                cookie.Secure,
                cookie.HttpOnly,
                expiresUtc));
        }
        return list;
    }
}
