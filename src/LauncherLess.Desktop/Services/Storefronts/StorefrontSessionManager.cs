using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services.Authentication;
using Microsoft.Web.WebView2.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Storefronts;

public sealed class StorefrontSessionManager(LibraryStore store, string? profileRoot = null) : IDisposable
{
    private readonly Dictionary<string, StorefrontSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<CoreWebView2Environment>> _environments = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _profileRoot = Path.GetFullPath(profileRoot ?? LauncherLess.Desktop.Infrastructure.AppDataPaths.WebProfilesRoot);
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/StorefrontSessions/v1");

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        foreach (var definition in StorefrontDefinition.All) await GetAsync(definition.Id, ct);
    }

    public static string ProfilePath(string provider, string profile, string? profileRoot = null)
    {
        var id = StorefrontDefinition.All.FirstOrDefault(s => s.Id.Equals(provider, StringComparison.OrdinalIgnoreCase))?.Id
            ?? ConnectionProviderRegistry.Find(provider)?.Id
            ?? throw new ArgumentException("Tienda no compatible.", nameof(provider));
        if (string.IsNullOrEmpty(profile) || profile.Length > 64 || profile.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Perfil web no válido.", nameof(profile));
        var root = Path.GetFullPath(Path.Combine(profileRoot ?? LauncherLess.Desktop.Infrastructure.AppDataPaths.WebProfilesRoot, id));
        return Path.GetFullPath(profile == "default" ? root : Path.Combine(root, profile));
    }

    internal string GetProfilePath(string provider, string profile) => ProfilePath(provider, profile, _profileRoot);

    public async Task<StorefrontSession> GetAsync(string provider, CancellationToken ct = default)
    {
        provider = StorefrontDefinition.Get(provider).Id;
        if (_sessions.TryGetValue(provider, out var existing)) return existing;
        var saved = await store.GetPreferenceAsync(Key(provider), ct);
        var session = TryReadSavedSession(provider, saved);
        if (session is null)
        {
            SteamWebSessionCandidate? steam = null;
            try { if (provider == "Steam") steam = await new SteamWebSessionStore(store).GetAsync(ct); }
            catch (CryptographicException) { }
            // Adopt the existing UDF without copying Chromium databases or cookies.
            var previous = await store.GetStorefrontAccountAsync(provider, ct);
            session = new(1, provider, steam?.ProfileId ?? (provider == "Epic" ? "sign-in" : "default"), steam?.AccountId ?? previous?.AccountId,
                steam?.DisplayName ?? previous?.Name, null);
        }
        // Persist adoption before library credentials can be replaced or disconnected.
        if (saved is null) await SaveAsync(session, ct);
        else _sessions[provider] = session;
        return session;
    }

    internal async Task<string?> TryGetSavedProfileIdAsync(string provider, CancellationToken ct = default)
    {
        provider = StorefrontDefinition.Get(provider).Id;
        if (_sessions.TryGetValue(provider, out var existing)) return existing.ProfileId;
        var saved = await store.GetPreferenceAsync(Key(provider), ct);
        return TryReadSavedSession(provider, saved)?.ProfileId;
    }

    private StorefrontSession? TryReadSavedSession(string provider, string? saved)
    {
        if (saved is null) return null;
        try
        {
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(saved), Entropy, DataProtectionScope.CurrentUser);
            StorefrontSession? session;
            try { session = JsonSerializer.Deserialize<StorefrontSession>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (session is not { Version: 1 } || session.Provider != provider) return null;
            _ = GetProfilePath(provider, session.ProfileId);
            return session;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException or ArgumentException) { return null; }
    }

    public Task<CoreWebView2Environment> EnvironmentAsync(string provider, string profile)
    {
        var path = GetProfilePath(provider, profile);
        if (_environments.TryGetValue(path, out var pending) && !pending.IsFaulted && !pending.IsCanceled) return pending;
        Directory.CreateDirectory(path);
        return _environments[path] = CoreWebView2Environment.CreateAsync(userDataFolder: path);
    }

    public void InvalidateEnvironment(string provider, string profile) => _environments.Remove(GetProfilePath(provider, profile));

    public async Task SelectProfileAsync(string provider, string profile, CancellationToken ct)
    {
        _ = GetProfilePath(provider, profile);
        var session = await GetAsync(provider, ct);
        await SaveAsync(session with { ProfileId = profile, Fingerprint = null, NeedsVerification = false }, ct);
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

    public void Dispose() => _environments.Clear();

}

public sealed record StorefrontSession(int Version, string Provider, string ProfileId, string? AccountId, string? DisplayName, string? Fingerprint, bool NeedsVerification = false);
