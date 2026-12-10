using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Core.Services.Steam;

/// <summary>
/// A Steam Community session cookie stored encrypted via <see cref="ISecretProtector"/>.
/// Does not override <see cref="object.ToString"/> so cookie values are never formatted into logs.
/// </summary>
public sealed class CoreSteamCommunityCookie
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Domain { get; set; } = "steamcommunity.com";
    public string Path { get; set; } = "/";
    public bool IsSecure { get; set; } = true;
    public bool IsHttpOnly { get; set; }

    public static bool IsValid(CoreSteamCommunityCookie? cookie)
    {
        if (cookie is null
            || string.IsNullOrWhiteSpace(cookie.Name)
            || string.IsNullOrEmpty(cookie.Value)
            || string.IsNullOrWhiteSpace(cookie.Domain)
            || string.IsNullOrWhiteSpace(cookie.Path)
            || cookie.Name.Length > 128
            || cookie.Value.Length > 8192
            || cookie.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            || cookie.Value.Any(char.IsControl)
            || cookie.Path.Length > 512
            || !cookie.Path.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        var host = cookie.Domain.TrimStart('.');
        return host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Authenticated Steam Web session containing the account ID, JWT/access token, and optional Community cookies.
/// </summary>
public sealed class CoreSteamWebSession
{
    public CoreSteamWebSession(
        string accountId,
        string displayName,
        string authorizationToken,
        string profileId = "default",
        IReadOnlyList<CoreSteamCommunityCookie>? communityCookies = null,
        DateTimeOffset? verifiedAtUtc = null)
    {
        AccountId = accountId;
        DisplayName = displayName;
        AuthorizationToken = authorizationToken;
        ProfileId = string.IsNullOrWhiteSpace(profileId) ? "default" : profileId;
        CommunityCookies = communityCookies?.ToArray() ?? [];
        VerifiedAtUtc = verifiedAtUtc ?? DateTimeOffset.UtcNow;
    }

    public string AccountId { get; }
    public string DisplayName { get; }
    public string AuthorizationToken { get; }
    public string ProfileId { get; }
    public IReadOnlyList<CoreSteamCommunityCookie> CommunityCookies { get; }
    public DateTimeOffset VerifiedAtUtc { get; }

    public bool AchievementsAvailable => CommunityCookies.Any(cookie =>
        string.Equals(cookie.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)
        && CoreSteamCommunityCookie.IsValid(cookie));
}

/// <summary>
/// Cross-platform encrypted credential store for Steam Web API keys, SteamID64, and optional Steam web sessions.
/// Normalizes legacy <c>steam.openid.id</c> entries into <c>steam.id</c>.
/// </summary>
public sealed class CoreSteamCredentialStore(LibraryStore store, ISecretProtector protector)
{
    public const string SteamIdPreferenceKey = "steam.id";
    public const string LegacyOpenIdPreferenceKey = "steam.openid.id";
    public const string ApiKeyPreferenceKey = "steam.apiKey.protected";
    public const string WebSessionPreferenceKey = "steam.webSession.protected";
    public const string LegacyWebSessionPreferenceKey = "steam.webSession.protected.v1";
    public const string AuthMethodPreferenceKey = "steam.libraryAuth.method";

    private const string ApiKeyScope = "SteamCredential/v1";
    private const string WebSessionScope = "SteamWebSession/v1";

    public async Task SaveAsync(string apiKey, string steamId, CancellationToken ct = default)
    {
        var cleanKey = apiKey?.Trim() ?? string.Empty;
        var cleanSteamId = steamId?.Trim() ?? string.Empty;
        CoreSteamIntegrationService.ValidateCredentials(cleanKey, cleanSteamId);

        CoreSteamWebSession? existingSession = null;
        try { existingSession = await GetWebSessionAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        var protectedKey = await ProtectStringAsync(cleanKey, ApiKeyScope, ct).ConfigureAwait(false);
        await store.SetPreferencesAsync(new Dictionary<string, string>
        {
            [ApiKeyPreferenceKey] = protectedKey,
            [SteamIdPreferenceKey] = cleanSteamId,
            [AuthMethodPreferenceKey] = string.Equals(existingSession?.AccountId, cleanSteamId, StringComparison.Ordinal) ? "web" : "api"
        }, ct).ConfigureAwait(false);

        await CleanupLegacySteamIdAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveSteamIdAsync(string steamId, CancellationToken ct = default)
    {
        var cleanSteamId = steamId?.Trim() ?? string.Empty;
        CoreSteamIntegrationService.ValidateSteamId(cleanSteamId);
        await store.SetPreferenceAsync(SteamIdPreferenceKey, cleanSteamId, ct).ConfigureAwait(false);
        await CleanupLegacySteamIdAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> GetApiKeyAsync(CancellationToken ct = default)
    {
        var stored = await store.GetPreferenceAsync(ApiKeyPreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stored))
            return null;

        return await UnprotectStringAsync(stored, ApiKeyScope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads <c>steam.id</c>, falling back to legacy <c>steam.openid.id</c> and normalizing it to <c>steam.id</c>.
    /// </summary>
    public async Task<string?> GetSteamIdAsync(CancellationToken ct = default)
    {
        var steamId = await store.GetPreferenceAsync(SteamIdPreferenceKey, ct).ConfigureAwait(false);
        if (IsValidSteamId64(steamId))
            return steamId!.Trim();

        var legacyId = await store.GetPreferenceAsync(LegacyOpenIdPreferenceKey, ct).ConfigureAwait(false);
        if (!IsValidSteamId64(legacyId))
            return string.IsNullOrWhiteSpace(steamId) ? null : steamId.Trim();

        var normalized = legacyId!.Trim();
        try
        {
            await store.SetPreferenceAsync(SteamIdPreferenceKey, normalized, ct).ConfigureAwait(false);
            await store.DeletePreferencesAsync([LegacyOpenIdPreferenceKey], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Normalization failure must not block reading the resolved SteamID64.
        }

        return normalized;
    }

    /// <summary>
    /// Resolves the active SteamID64 across web session, saved API/OpenID preference, and active provider account.
    /// </summary>
    public async Task<string?> GetConnectedSteamIdAsync(CancellationToken ct = default)
    {
        var method = await GetActiveMethodAsync(ct).ConfigureAwait(false);
        string? webAccountId = null;
        try { webAccountId = (await GetWebSessionAsync(ct).ConfigureAwait(false))?.AccountId; }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        var apiSteamId = await GetSteamIdAsync(ct).ConfigureAwait(false);
        var ordered = string.Equals(method, "web", StringComparison.OrdinalIgnoreCase)
            ? new[] { webAccountId, apiSteamId }
            : new[] { apiSteamId, webAccountId };

        foreach (var candidate in ordered)
        {
            if (IsValidSteamId64(candidate))
                return candidate!.Trim();
        }

        var providerAccountId = await store.GetActiveProviderAccountExternalIdAsync("Steam", ct).ConfigureAwait(false);
        return IsValidSteamId64(providerAccountId) ? providerAccountId!.Trim() : null;
    }

    public async Task SaveWebSessionAsync(CoreSteamWebSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!IsValidSteamId64(session.AccountId))
            throw new InvalidOperationException("Steam web session does not contain a valid SteamID64.");
        if (!IsValidToken(session.AuthorizationToken))
            throw new InvalidOperationException("Steam web session token format is invalid.");
        if (!AreValidCommunityCookies(session.CommunityCookies))
            throw new InvalidOperationException("Steam web session contains invalid Community cookies.");

        var payload = new WebSessionPayload
        {
            AccountId = session.AccountId.Trim(),
            DisplayName = session.DisplayName?.Trim() ?? string.Empty,
            AuthorizationToken = session.AuthorizationToken.Trim(),
            ProfileId = string.IsNullOrWhiteSpace(session.ProfileId) ? "default" : session.ProfileId.Trim(),
            LibraryAvailable = true,
            PlaytimeAvailable = true,
            AchievementsAvailable = session.AchievementsAvailable,
            CommunityCookies = session.CommunityCookies.ToList(),
            VerifiedAtUtc = session.VerifiedAtUtc
        };

        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] encrypted;
        try
        {
            encrypted = await protector.ProtectAsync(plain, WebSessionScope, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        try
        {
            await store.SetPreferencesAsync(new Dictionary<string, string>
            {
                [WebSessionPreferenceKey] = Convert.ToBase64String(encrypted),
                [SteamIdPreferenceKey] = payload.AccountId,
                [AuthMethodPreferenceKey] = "web"
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
        }

        await CleanupLegacySteamIdAsync(ct).ConfigureAwait(false);
    }

    public async Task<CoreSteamWebSession?> GetWebSessionAsync(CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync(WebSessionPreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            raw = await store.GetPreferenceAsync(LegacyWebSessionPreferenceKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(raw); }
        catch (FormatException) { return null; }

        byte[] plain;
        try { plain = await protector.UnprotectAsync(encrypted, WebSessionScope, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }

        try
        {
            var payload = JsonSerializer.Deserialize<WebSessionPayload>(plain);
            if (payload is null
                || !IsValidSteamId64(payload.AccountId)
                || !IsValidToken(payload.AuthorizationToken)
                || !AreValidCommunityCookies(payload.CommunityCookies ?? []))
            {
                return null;
            }

            var cookies = payload.AchievementsAvailable
                ? (IReadOnlyList<CoreSteamCommunityCookie>)(payload.CommunityCookies ?? [])
                : [];

            return new CoreSteamWebSession(
                payload.AccountId,
                payload.DisplayName ?? string.Empty,
                payload.AuthorizationToken,
                payload.ProfileId,
                cookies,
                payload.VerifiedAtUtc == default ? DateTimeOffset.UtcNow : payload.VerifiedAtUtc);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public Task<string?> GetActiveMethodAsync(CancellationToken ct = default) =>
        store.GetPreferenceAsync(AuthMethodPreferenceKey, ct);

    public Task RemoveAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync([ApiKeyPreferenceKey, SteamIdPreferenceKey, LegacyOpenIdPreferenceKey, AuthMethodPreferenceKey], ct);

    public Task RemoveWebSessionAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync([WebSessionPreferenceKey, LegacyWebSessionPreferenceKey, AuthMethodPreferenceKey], ct);

    public Task RemoveAllAsync(CancellationToken ct = default) =>
        store.DeletePreferencesAsync(
            [
                ApiKeyPreferenceKey,
                SteamIdPreferenceKey,
                LegacyOpenIdPreferenceKey,
                AuthMethodPreferenceKey,
                WebSessionPreferenceKey,
                LegacyWebSessionPreferenceKey,
                "steam.libraryAuth.needsReconnect"
            ], ct);

    public static bool IsValidSteamId64(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        return trimmed.Length == 17
            && ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)
            && numeric > 0;
    }

    private async Task CleanupLegacySteamIdAsync(CancellationToken ct)
    {
        var legacy = await store.GetPreferenceAsync(LegacyOpenIdPreferenceKey, ct).ConfigureAwait(false);
        if (legacy is not null)
            await store.DeletePreferencesAsync([LegacyOpenIdPreferenceKey], ct).ConfigureAwait(false);
    }

    private async Task<string> ProtectStringAsync(string plainText, string scope, CancellationToken ct)
    {
        var plain = Encoding.UTF8.GetBytes(plainText);
        byte[] cipher;
        try
        {
            cipher = await protector.ProtectAsync(plain, scope, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        try
        {
            return Convert.ToBase64String(cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cipher);
        }
    }

    private async Task<string> UnprotectStringAsync(string base64, string scope, CancellationToken ct)
    {
        var cipher = Convert.FromBase64String(base64);
        byte[] plain;
        try
        {
            plain = await protector.UnprotectAsync(cipher, scope, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cipher);
        }

        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static bool IsValidToken(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 4096
        && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static bool AreValidCommunityCookies(IReadOnlyCollection<CoreSteamCommunityCookie> cookies) =>
        cookies.Count <= 100
        && cookies.Sum(c => (long)(c?.Name.Length ?? 0) + (c?.Value.Length ?? 0)) <= 32_768
        && cookies.All(CoreSteamCommunityCookie.IsValid);

    private sealed class WebSessionPayload
    {
        public string AccountId { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public string AuthorizationToken { get; set; } = string.Empty;
        public string ProfileId { get; set; } = "default";
        public bool LibraryAvailable { get; set; }
        public bool PlaytimeAvailable { get; set; }
        public bool AchievementsAvailable { get; set; }
        public List<CoreSteamCommunityCookie>? CommunityCookies { get; set; }
        public DateTimeOffset VerifiedAtUtc { get; set; }
    }
}
