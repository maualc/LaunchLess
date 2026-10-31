using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services.Authentication;
using Microsoft.Web.WebView2.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;

namespace LauncherLess.Desktop.Services.Storefronts;

public sealed class StorefrontSessionManager(LibraryStore store) : IDisposable
{
    private readonly Dictionary<string, StorefrontSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<CoreWebView2Environment>> _environments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _blocked = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _syncTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentBag<CancellationTokenSource> _retiredTokens = [];
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/StorefrontSessions/v1");
    public event Action<string>? Changed;
    public bool CanSynchronize(string provider) => !_blocked.ContainsKey(provider);
    public CancellationToken SynchronizationToken(string provider) => !CanSynchronize(provider)
        ? new CancellationToken(true) : _syncTokens.GetOrAdd(provider, _ => new CancellationTokenSource()).Token;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        foreach (var definition in StorefrontDefinition.All) await GetAsync(definition.Id, ct);
    }

    public static string ProfilePath(string provider, string profile)
    {
        var id = StorefrontDefinition.Get(provider).Id;
        if (string.IsNullOrEmpty(profile) || profile.Length > 64 || profile.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Perfil web no válido.", nameof(profile));
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "WebProfiles", id);
        return Path.GetFullPath(profile == "default" ? root : Path.Combine(root, profile));
    }

    public async Task<StorefrontSession> GetAsync(string provider, CancellationToken ct = default)
    {
        provider = StorefrontDefinition.Get(provider).Id;
        if (_sessions.TryGetValue(provider, out var existing)) return existing;
        var saved = await store.GetPreferenceAsync(Key(provider), ct);
        StorefrontSession? session = null;
        if (saved is not null)
        {
            try
            {
                var plain = ProtectedData.Unprotect(Convert.FromBase64String(saved), Entropy, DataProtectionScope.CurrentUser);
                try { session = JsonSerializer.Deserialize<StorefrontSession>(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
                if (session is not { Version: 1 } || session.Provider != provider) session = null;
                if (session is not null) _ = ProfilePath(provider, session.ProfileId);
            }
            catch (Exception e) when (e is CryptographicException or FormatException or JsonException or ArgumentException) { session = null; }
        }
        if (session is null)
        {
            SteamWebSessionCandidate? steam = null;
            var unreadableLegacySession = false;
            try { if (provider == "Steam") steam = await new SteamWebSessionStore(store).GetAsync(ct); }
            catch (CryptographicException) { unreadableLegacySession = true; }
            // Adopt the existing UDF without copying Chromium databases or cookies.
            var previous = await store.GetStorefrontAccountAsync(provider, ct);
            session = new(1, provider, steam?.ProfileId ?? (provider == "Epic" ? "sign-in" : "default"), steam?.AccountId ?? previous?.AccountId,
                steam?.DisplayName ?? previous?.Name, null, saved is not null || unreadableLegacySession);
        }
        _sessions[provider] = session;
        if (session.NeedsVerification) _blocked.TryAdd(provider, 0);
        return session;
    }

    public Task<CoreWebView2Environment> EnvironmentAsync(string provider, string profile)
    {
        var path = ProfilePath(provider, profile);
        if (_environments.TryGetValue(path, out var pending) && !pending.IsFaulted && !pending.IsCanceled) return pending;
        Directory.CreateDirectory(path);
        return _environments[path] = CoreWebView2Environment.CreateAsync(userDataFolder: path);
    }

    public void InvalidateEnvironment(string provider, string profile) => _environments.Remove(ProfilePath(provider, profile));

    public async Task RequireVerificationAsync(string provider, CancellationToken ct = default)
    {
        var session = await GetAsync(provider, ct);
        if (_blocked.TryAdd(provider, 0))
        {
            if (_syncTokens.TryGetValue(provider, out var cancellation)) cancellation.Cancel();
            Changed?.Invoke(provider);
        }
        if (!session.NeedsVerification) await SaveAsync(session with { NeedsVerification = true }, ct);
    }

    public async Task ObserveAsync(string provider, CoreWebView2 core, CancellationToken ct)
    {
        var session = await GetAsync(provider, ct);
        var fingerprint = await FingerprintAsync(provider, core);
        ct.ThrowIfCancellationRequested();
        if (session.Fingerprint != fingerprint) await RequireVerificationAsync(provider, ct);
    }

    public async Task BindAsync(string provider, string profile, string accountId, string name, CoreWebView2 core, CancellationToken ct)
    {
        _ = ProfilePath(provider, profile);
        var session = new StorefrontSession(1, StorefrontDefinition.Get(provider).Id, profile, accountId, name, await FingerprintAsync(provider, core));
        await SaveAsync(session, ct);
        if (_syncTokens.TryRemove(provider, out var previousToken)) { previousToken.Cancel(); _retiredTokens.Add(previousToken); }
        _blocked.TryRemove(provider, out _);
        Changed?.Invoke(provider);
    }

    public async Task SelectProfileAsync(string provider, string profile, CancellationToken ct)
    {
        _ = ProfilePath(provider, profile);
        var session = await GetAsync(provider, ct);
        await SaveAsync(session with { ProfileId = profile, Fingerprint = null, NeedsVerification = true }, ct);
        _blocked.TryAdd(provider, 0);
        Changed?.Invoke(provider);
    }

    public async Task ForgetAsync(string provider, CancellationToken ct, bool resetProfile = false)
    {
        var session = await GetAsync(provider, ct);
        await SaveAsync(session with { ProfileId = resetProfile ? "guest-" + Guid.NewGuid().ToString("N") : session.ProfileId,
            AccountId = null, DisplayName = null, Fingerprint = null, NeedsVerification = true }, ct);
        _blocked.TryAdd(provider, 0);
        Changed?.Invoke(provider);
    }

    private async Task SaveAsync(StorefrontSession session, CancellationToken ct)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(session);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await store.SetPreferenceAsync(Key(session.Provider), Convert.ToBase64String(encrypted), ct); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
        _sessions[session.Provider] = session;
    }

    private static string Key(string provider) => $"storefront.{provider.ToLowerInvariant()}.session.protected.v1";

    public static async Task<string> FingerprintAsync(string provider, CoreWebView2 core, bool includeRelated = true)
    {
        var cookies = (await core.CookieManager.GetCookiesAsync(StorefrontDefinition.Get(provider).Home.AbsoluteUri)).ToList();
        if (includeRelated && provider is "Steam" or "Epic")
            cookies.AddRange(await core.CookieManager.GetCookiesAsync(provider == "Steam" ? "https://steamcommunity.com/" : "https://www.epicgames.com/id/"));
        var relevant = cookies.Where(c => IsAuthenticationCookie(provider, c.Name))
            .DistinctBy(c => (c.Domain, c.Path, c.Name))
            .OrderBy(c => c.Domain, StringComparer.Ordinal).ThenBy(c => c.Path, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => c.Domain + "\n" + c.Path + "\n" + c.Name + "\n" + c.Value);
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", relevant));
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static bool IsAuthenticationCookie(string provider, string name) => provider switch
    {
        "Steam" => name.Equals("steamLoginSecure", StringComparison.OrdinalIgnoreCase),
        "Epic" => name.StartsWith("EPIC_SSO", StringComparison.OrdinalIgnoreCase) || name.Equals("EPIC_BEARER_TOKEN", StringComparison.OrdinalIgnoreCase),
        "GOG" => name.StartsWith("gog-al", StringComparison.OrdinalIgnoreCase) || name.StartsWith("gog_auth", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public void Dispose()
    {
        foreach (var source in _syncTokens.Values.Concat(_retiredTokens)) { source.Cancel(); source.Dispose(); }
        _syncTokens.Clear();
    }
}

public sealed record StorefrontSession(int Version, string Provider, string ProfileId, string? AccountId, string? DisplayName, string? Fingerprint, bool NeedsVerification = false);
