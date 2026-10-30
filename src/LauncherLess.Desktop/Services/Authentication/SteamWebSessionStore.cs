using LauncherLess.Desktop.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Authentication;

public sealed class SteamWebSessionStore(LibraryStore store)
{
    private const string PreferenceKey = "steam.webSession.protected.v1";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/SteamWebSession/v1");

    public async Task SaveAsync(SteamWebSessionValidation validation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(validation);
        if (!validation.LibraryAvailable || !validation.PlaytimeAvailable)
            throw new InvalidOperationException("Steam no ha confirmado las capacidades necesarias para guardar esta sesión.");
        var candidate = validation.Candidate;
        if (!IsValidAccountId(candidate.AccountId) || !IsValidToken(candidate.AuthorizationToken)
            || !IsValidProfileId(candidate.ProfileId) || !AreValidCommunityCookies(candidate.CommunityCookies))
            throw new InvalidOperationException("La sesión web de Steam no se puede guardar porque está incompleta.");

        SteamWebSessionCandidate? previous = null;
        try { previous = await GetAsync(ct); }
        catch (CryptographicException) { }

        var payload = new SteamWebSessionPayload
        {
            AccountId = candidate.AccountId,
            DisplayName = candidate.DisplayName,
            AuthorizationToken = candidate.AuthorizationToken,
            ProfileId = candidate.ProfileId,
            LibraryAvailable = true,
            PlaytimeAvailable = true,
            AchievementsAvailable = candidate.AchievementsAvailable,
            CommunityCookies = candidate.CommunityCookies.ToList(),
            VerifiedAtUtc = DateTimeOffset.UtcNow
        };
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await store.SetPreferencesAsync(new Dictionary<string, string>
        {
            [PreferenceKey] = Convert.ToBase64String(encrypted),
            ["steam.libraryAuth.method"] = "web"
        }, ct); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
        if (previous is not null && !string.Equals(previous.ProfileId, candidate.ProfileId, StringComparison.Ordinal))
            TryDeleteWebProfile(previous.ProfileId);
    }

    public async Task<SteamWebSessionCandidate?> GetAsync(CancellationToken ct = default)
    {
        var value = await store.GetPreferenceAsync(PreferenceKey, ct);
        if (string.IsNullOrWhiteSpace(value)) return null;
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(value); }
        catch (FormatException) { return null; }
        byte[] plain;
        try { plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
        try
        {
            var payload = JsonSerializer.Deserialize<SteamWebSessionPayload>(plain);
            if (payload is null || !IsValidAccountId(payload.AccountId) || !IsValidToken(payload.AuthorizationToken)
                || !payload.LibraryAvailable || !payload.PlaytimeAvailable || !IsValidProfileId(payload.ProfileId)
                || !AreValidCommunityCookies(payload.CommunityCookies ?? [])) return null;
            return new SteamWebSessionCandidate(payload.AccountId, payload.DisplayName ?? string.Empty, payload.AuthorizationToken,
                payload.ProfileId, payload.AchievementsAvailable ? payload.CommunityCookies : []);
        }
        catch (JsonException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public Task RemoveAsync(CancellationToken ct = default) => store.DeletePreferencesAsync([PreferenceKey, "steam.libraryAuth.method"], ct);

    public async Task RemoveAllAsync(CancellationToken ct = default)
    {
        SteamWebSessionCandidate? previous = null;
        try { previous = await GetAsync(ct); }
        catch (CryptographicException) { }
        await store.DeletePreferencesAsync([PreferenceKey, "steam.apiKey.protected", "steam.id", "steam.libraryAuth.method"], ct);
        if (previous is not null) TryDeleteWebProfile(previous.ProfileId);
    }

    public Task<string?> GetActiveMethodAsync(CancellationToken ct = default) => store.GetPreferenceAsync("steam.libraryAuth.method", ct);

    public static string PreferenceName => PreferenceKey;

    private static bool IsValidAccountId(string value) => value.Length == 17
        && ulong.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0;

    private static bool IsValidToken(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096
        && !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);

    private static bool IsValidProfileId(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 64
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool AreValidCommunityCookies(IReadOnlyCollection<SteamCommunityCookie> cookies) =>
        cookies.Count <= 100 && cookies.Sum(cookie => (long)(cookie?.Name.Length ?? 0) + (cookie?.Value.Length ?? 0)) <= 32_768
        && cookies.All(SteamCommunityCookie.IsValid);

    private static void TryDeleteWebProfile(string profileId)
    {
        if (!IsValidProfileId(profileId)) return;
        var root = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "WebProfiles", "Steam"));
        var target = Path.GetFullPath(Path.Combine(root, profileId));
        if (!target.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        try { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed class SteamWebSessionPayload
    {
        public SteamWebSessionPayload() { }
        public string AccountId { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public string AuthorizationToken { get; set; } = string.Empty;
        public string ProfileId { get; set; } = string.Empty;
        public bool LibraryAvailable { get; set; }
        public bool PlaytimeAvailable { get; set; }
        public bool AchievementsAvailable { get; set; }
        public List<SteamCommunityCookie>? CommunityCookies { get; set; }
        public DateTimeOffset VerifiedAtUtc { get; set; }
    }
}
