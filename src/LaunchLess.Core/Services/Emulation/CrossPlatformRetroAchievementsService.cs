using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record RetroAchievementsSyncSummary(
    string DisplayName,
    string AccountId,
    string Mode,
    int RecentGamesCount,
    int IndexedHashesCount);

/// <summary>
/// Cross-platform RetroAchievements Web API service and encrypted credential store
/// (Secret Service on Linux, DPAPI on Windows via <see cref="ISecretProtector"/>).
/// Supports account validation, Softcore/Hardcore preference, recent activity lookup,
/// and console ROM hash index caching in <see cref="LibraryStore"/>.
/// </summary>
public sealed class CrossPlatformRetroAchievementsService(HttpClient http, LibraryStore store, ISecretProtector protector)
{
    public static readonly Uri ApiKeysUri = new("https://retroachievements.org/settings");
    private static readonly Uri ApiBase = new("https://retroachievements.org/API/");
    private const string SecretPurpose = "RetroAchievementsCredential/v1";
    private const string UserPref = "achievements.retroachievements.username";
    private const string KeyPref = "achievements.retroachievements.apiKey.protected";
    private const string AccountIdPref = "achievements.retroachievements.accountId";
    private const string ModePref = "achievements.retroachievements.mode";

    public async Task<AchievementAccount> ConnectAsync(string userName, string apiKey, CancellationToken ct = default)
    {
        var cleanUser = userName?.Trim() ?? "";
        var cleanKey = apiKey?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(cleanUser) || string.IsNullOrWhiteSpace(cleanKey))
            throw new ArgumentException("Enter both your RetroAchievements username and Web API key.");

        using var doc = await GetAsync("API_GetUserProfile.php", cleanKey, [("u", cleanUser)], ct).ConfigureAwait(false);
        var accountId = ReadString(doc.RootElement, "ULID");
        var displayName = ReadString(doc.RootElement, "User");
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(displayName))
            throw new InvalidOperationException("RetroAchievements could not validate the username or Web API key.");

        var protectedKey = await ProtectAsync(cleanKey, ct).ConfigureAwait(false);
        await store.SetPreferencesAsync(new Dictionary<string, string>
        {
            [UserPref] = displayName,
            [KeyPref] = protectedKey,
            [AccountIdPref] = accountId
        }, ct).ConfigureAwait(false);

        var account = new AchievementAccount("RetroAchievements", accountId, displayName);
        await store.EnsureAchievementAccountAsync(account, ct).ConfigureAwait(false);
        return account;
    }

    public async Task<AchievementAccount?> GetSavedAccountAsync(CancellationToken ct = default)
    {
        var user = await store.GetPreferenceAsync(UserPref, ct).ConfigureAwait(false);
        var key = await store.GetPreferenceAsync(KeyPref, ct).ConfigureAwait(false);
        var id = await store.GetPreferenceAsync(AccountIdPref, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(id))
            return null;
        return new AchievementAccount("RetroAchievements", id, user);
    }

    public async Task<string> GetPreferredModeAsync(CancellationToken ct = default)
    {
        var saved = await store.GetPreferenceAsync(ModePref, ct).ConfigureAwait(false);
        return string.Equals(saved, AchievementMode.Hardcore, StringComparison.OrdinalIgnoreCase)
            ? AchievementMode.Hardcore
            : AchievementMode.Softcore;
    }

    public Task SetPreferredModeAsync(string mode, CancellationToken ct = default)
    {
        var normalized = string.Equals(mode, AchievementMode.Hardcore, StringComparison.OrdinalIgnoreCase)
            ? AchievementMode.Hardcore
            : AchievementMode.Softcore;
        return store.SetPreferenceAsync(ModePref, normalized, ct);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await store.DisconnectAchievementProviderAsync("RetroAchievements", ct).ConfigureAwait(false);
        await store.DeletePreferencesAsync([UserPref, KeyPref, AccountIdPref], ct).ConfigureAwait(false);
    }

    public async Task<RetroAchievementsSyncSummary> SyncSummaryAndHashIndexAsync(
        IReadOnlyCollection<int>? consoleIdsToIndex = null,
        CancellationToken ct = default)
    {
        var saved = await GetSavedAccountAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Connect a RetroAchievements account first.");
        var rawKey = await store.GetPreferenceAsync(KeyPref, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("RetroAchievements API key is missing. Reconnect the account.");
        var apiKey = await UnprotectAsync(rawKey, ct).ConfigureAwait(false);

        // Validate identity hasn't changed before pulling progress
        using (var profileDoc = await GetAsync("API_GetUserProfile.php", apiKey, [("u", saved.DisplayName)], ct).ConfigureAwait(false))
        {
            var actualId = ReadString(profileDoc.RootElement, "ULID");
            if (!string.Equals(actualId, saved.ExternalAccountId, StringComparison.Ordinal))
                throw new InvalidOperationException("RetroAchievements identity changed. Reconnect your account.");
        }

        var recentCount = 0;
        using (var summaryDoc = await GetAsync("API_GetUserSummary.php", apiKey,
            [("u", saved.ExternalAccountId), ("g", "50"), ("a", "0")], ct).ConfigureAwait(false))
        {
            if (TryGet(summaryDoc.RootElement, "RecentlyPlayed", out var recent) && recent.ValueKind == JsonValueKind.Array)
                recentCount = recent.GetArrayLength();
        }

        var indexed = 0;
        if (consoleIdsToIndex is { Count: > 0 })
        {
            foreach (var consoleId in consoleIdsToIndex.Where(id => id > 0).Distinct())
            {
                ct.ThrowIfCancellationRequested();
                using var listDoc = await GetAsync("API_GetGameList.php", apiKey,
                    [("i", consoleId.ToString(CultureInfo.InvariantCulture)), ("f", "0"), ("h", "1")], ct).ConfigureAwait(false);
                var entries = ParseGameList(consoleId, listDoc.RootElement);
                await store.SaveRetroAchievementsHashIndexAsync(consoleId, entries, ct).ConfigureAwait(false);
                indexed += entries.Count;
            }
        }

        var mode = await GetPreferredModeAsync(ct).ConfigureAwait(false);
        var backlogSync = new RetroAchievementsBacklogSyncService(store);
        if (await backlogSync.IsEnabledAsync(ct).ConfigureAwait(false))
        {
            var boundTargets = await store.GetBoundRetroAchievementsTargetsAsync(ct).ConfigureAwait(false);
            foreach (var target in boundTargets)
            {
                try { await backlogSync.ApplyIfEnabledForCopyIdAsync(target.GameId, target.GameCopyId, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLog.Warning("CrossPlatformRetroAchievements", $"Auto-backlog check skipped for RA target {target.ExternalTitleId}.", ex);
                }
            }
        }
        return new RetroAchievementsSyncSummary(saved.DisplayName, saved.ExternalAccountId, mode, recentCount, indexed);
    }

    internal static IReadOnlyList<RetroAchievementsHashEntry> ParseGameList(int consoleId, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return [];
        var now = DateTimeOffset.UtcNow;
        var entries = new List<RetroAchievementsHashEntry>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = ReadNumber(item, "ID");
            var title = ReadString(item, "Title");
            if (id is null or <= 0 || string.IsNullOrWhiteSpace(title)) continue;
            if (!TryGet(item, "Hashes", out var hashes) || hashes.ValueKind != JsonValueKind.Array) continue;

            var numAchievements = (int)Math.Clamp(ReadNumber(item, "NumAchievements") ?? 0, 0, int.MaxValue);
            var points = (int)Math.Clamp(ReadNumber(item, "Points") ?? 0, 0, int.MaxValue);
            var icon = BuildMediaUrl(ReadString(item, "ImageIcon"));
            var boxArt = BuildMediaUrl(ReadString(item, "ImageBoxArt")) ?? icon;
            var gameId = id.Value.ToString(CultureInfo.InvariantCulture);

            foreach (var h in hashes.EnumerateArray())
            {
                if (h.ValueKind != JsonValueKind.String) continue;
                var hash = h.GetString()!.Trim().ToLowerInvariant();
                if (hash.Length != 32 || !hash.All(Uri.IsHexDigit)) continue;
                entries.Add(new RetroAchievementsHashEntry(
                    consoleId, hash, gameId, title.Trim(), icon, boxArt, numAchievements, points, now));
            }
        }
        return entries;
    }

    private async Task<JsonDocument> GetAsync(string path, string apiKey, IReadOnlyList<(string Name, string Value)> parameters, CancellationToken ct)
    {
        var query = string.Join("&", parameters.Append(("y", apiKey))
            .Select(p => $"{Uri.EscapeDataString(p.Item1)}={Uri.EscapeDataString(p.Item2)}"));
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, path + "?" + query));
        req.Headers.UserAgent.ParseAdd("LaunchLess/retroachievements");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == (HttpStatusCode)429)
            throw new InvalidOperationException("RetroAchievements rate limit reached. Try again shortly.");
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("RetroAchievements rejected the username or Web API key.");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"RetroAchievements returned HTTP {(int)resp.StatusCode}.");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && TryGet(doc.RootElement, "Error", out var err))
        {
            var message = err.GetString() ?? "Remote error";
            doc.Dispose();
            throw new InvalidOperationException($"RetroAchievements: {message}");
        }
        return doc;
    }

    private async Task<string> ProtectAsync(string plainText, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            var cipher = await protector.ProtectAsync(bytes, SecretPurpose, ct).ConfigureAwait(false);
            try { return Convert.ToBase64String(cipher); }
            finally { CryptographicOperations.ZeroMemory(cipher); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<string> UnprotectAsync(string base64, CancellationToken ct)
    {
        var cipher = Convert.FromBase64String(base64);
        try
        {
            var plain = await protector.UnprotectAsync(cipher, SecretPurpose, ct).ConfigureAwait(false);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(cipher); }
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
        => TryGet(element, name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;

    private static long? ReadNumber(JsonElement element, string name)
        => TryGet(element, name, out var v) && long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string? BuildMediaUrl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return trimmed;
        return trimmed.StartsWith('/') ? "https://media.retroachievements.org" + trimmed : null;
    }
}
