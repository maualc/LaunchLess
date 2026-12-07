using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Achievements;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Achievements;

public sealed record RetroAchievementsCredentials(string UserName, string ApiKey, string AccountId);

/// <summary>Stores the RA Web API key with the same per-Windows-user protection used by Steam.</summary>
public sealed class RetroAchievementsCredentialStore(LibraryStore store)
{
    private const string EntropyScope = "RetroAchievementsCredential/v1";

    public async Task SaveAsync(string userName, string apiKey, string accountId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(accountId))
            throw new ArgumentException("El usuario, la clave API y la identidad validada son obligatorios.");
        var plain = Encoding.UTF8.GetBytes(apiKey);
        byte[] protectedValue;
        try { protectedValue = DataProtectionHelper.Protect(plain, EntropyScope); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try
        {
            await store.SetPreferencesAsync(new Dictionary<string, string>
            {
                ["achievements.retroachievements.username"] = userName.Trim(),
                ["achievements.retroachievements.apiKey.protected"] = Convert.ToBase64String(protectedValue),
                ["achievements.retroachievements.accountId"] = accountId
            }, ct);
        }
        finally { CryptographicOperations.ZeroMemory(protectedValue); }
    }

    public async Task<RetroAchievementsCredentials?> GetAsync(CancellationToken ct = default)
    {
        var userName = await store.GetPreferenceAsync("achievements.retroachievements.username", ct);
        var protectedText = await store.GetPreferenceAsync("achievements.retroachievements.apiKey.protected", ct);
        var accountId = await store.GetPreferenceAsync("achievements.retroachievements.accountId", ct);
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(protectedText) || string.IsNullOrWhiteSpace(accountId))
            return null;
        var protectedValue = Convert.FromBase64String(protectedText);
        var plain = DataProtectionHelper.Unprotect(protectedValue, EntropyScope);
        try { return new(userName, Encoding.UTF8.GetString(plain), accountId); }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(protectedValue);
        }
    }

    public Task RemoveAsync(CancellationToken ct = default) => store.DeletePreferencesAsync([
        "achievements.retroachievements.username", "achievements.retroachievements.apiKey.protected",
        "achievements.retroachievements.accountId"], ct);
}

public sealed class RetroAchievementsApiClient(HttpClient http)
{
    private static readonly Uri ApiBase = new("https://retroachievements.org/API/");

    public async Task<JsonDocument> GetUserProfileAsync(string userName, string apiKey, CancellationToken ct = default) =>
        await GetAsync("API_GetUserProfile.php", apiKey, [("u", userName)], ct);

    public async Task<JsonDocument> GetUserSummaryAsync(string userId, string apiKey, int recentGames = 100, CancellationToken ct = default) =>
        await GetAsync("API_GetUserSummary.php", apiKey,
            [("u", userId), ("g", recentGames.ToString(CultureInfo.InvariantCulture)), ("a", "0")], ct);

    public async Task<JsonDocument> GetGameInfoAndUserProgressAsync(string userId, string gameId, string apiKey,
        CancellationToken ct = default) =>
        await GetAsync("API_GetGameInfoAndUserProgress.php", apiKey, [("u", userId), ("g", gameId), ("a", "1")], ct);

    public async Task<JsonDocument> GetGameListAsync(int consoleId, string apiKey, bool onlyWithAchievements = false,
        bool includeHashes = true, CancellationToken ct = default) =>
        await GetAsync("API_GetGameList.php", apiKey,
            [
                ("i", consoleId.ToString(CultureInfo.InvariantCulture)),
                ("f", onlyWithAchievements ? "1" : "0"),
                ("h", includeHashes ? "1" : "0")
            ], ct);

    private async Task<JsonDocument> GetAsync(string path, string apiKey, IReadOnlyList<(string Name, string Value)> parameters,
        CancellationToken ct)
    {
        var query = string.Join("&", parameters.Append(("y", apiKey)).Select(item =>
            $"{Uri.EscapeDataString(item.Item1)}={Uri.EscapeDataString(item.Item2)}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, path + "?" + query));
        request.Headers.UserAgent.ParseAdd("LaunchLess/achievement-sync");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == (HttpStatusCode)429)
            throw new AchievementProviderException(AchievementSyncFailureKind.RateLimited,
                "RetroAchievements ha limitado temporalmente las consultas.", retryAfter: GetRetryAfter(response));
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication,
                "RetroAchievements no pudo validar la conexión. Comprueba el nombre exacto de tu perfil y que uses la Web API key de la sección Keys; el token Connect API es distinto.");
        if (!response.IsSuccessStatusCode)
            throw new AchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable,
                $"RetroAchievements respondió HTTP {(int)response.StatusCode}.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        JsonDocument document;
        try { document = await JsonDocument.ParseAsync(stream, cancellationToken: ct); }
        catch (JsonException exception)
        { throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "RetroAchievements devolvió JSON no válido.", exception); }
        if (document.RootElement.ValueKind == JsonValueKind.Object && TryGet(document.RootElement, "Error", out var error))
        {
            var message = error.GetString() ?? "Error remoto";
            document.Dispose();
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, $"RetroAchievements: {message}");
        }
        return document;
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var value = response.Headers.RetryAfter;
        if (value?.Delta is { } delta) return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        if (value?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }
        return null;
    }

    internal static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                { value = property.Value; return true; }
        value = default;
        return false;
    }

    internal static string? String(JsonElement element, string name) =>
        TryGet(element, name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    internal static long? Number(JsonElement element, string name) =>
        TryGet(element, name, out var value) && long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result : null;

    internal static DateTimeOffset? Date(JsonElement element, string name)
    {
        var value = String(element, name);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result)
            ? result : null;
    }
}

/// <summary>Official RetroAchievements API adapter for history, catalog, and mode-specific progress.</summary>
public sealed class RetroAchievementsAchievementProvider(
    RetroAchievementsApiClient api,
    RetroAchievementsCredentialStore credentials,
    LibraryStore store) : IAchievementTargetProvider, IAchievementTitleDiscoverySource, IAchievementIdentityService
{
    private readonly ConcurrentDictionary<string, JsonDocument> _pendingReads = new(StringComparer.Ordinal);
    public string Provider => "RetroAchievements";

    public async Task<AchievementAccount> ConnectAsync(string userName, string apiKey, CancellationToken ct = default)
    {
        var profile = await api.GetUserProfileAsync(userName.Trim(), apiKey, ct);
        using (profile)
        {
            var accountId = RetroAchievementsApiClient.String(profile.RootElement, "ULID");
            var displayName = RetroAchievementsApiClient.String(profile.RootElement, "User");
            if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(displayName))
                throw new AchievementProviderException(AchievementSyncFailureKind.Authentication,
                    "RetroAchievements no pudo validar el usuario o la clave Web API.");
            var account = new AchievementAccount(Provider, accountId, displayName);
            await credentials.SaveAsync(userName, apiKey, accountId, ct);
            await store.EnsureAchievementAccountAsync(account, ct);
            return account;
        }
    }

    public async Task<AchievementAccount> ValidateIdentityAsync(CancellationToken ct)
    {
        var saved = await credentials.GetAsync(ct)
            ?? throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "Conecta una cuenta de RetroAchievements.");
        var profile = await api.GetUserProfileAsync(saved.UserName, saved.ApiKey, ct);
        using (profile)
        {
            var accountId = RetroAchievementsApiClient.String(profile.RootElement, "ULID");
            var name = RetroAchievementsApiClient.String(profile.RootElement, "User");
            if (accountId != saved.AccountId || string.IsNullOrWhiteSpace(name))
                throw new AchievementProviderException(AchievementSyncFailureKind.Authentication,
                    "La identidad de RetroAchievements ya no coincide con la conexión guardada. Reconecta la cuenta.");
            return new(Provider, accountId, name);
        }
    }

    public async Task<AchievementAccount?> GetSavedAccountAsync(CancellationToken ct = default)
    {
        var saved = await credentials.GetAsync(ct);
        return saved is null ? null : new(Provider, saved.AccountId, saved.UserName);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        await store.DisconnectAchievementProviderAsync(Provider, ct);
        await credentials.RemoveAsync(ct);
    }

    public async Task<IReadOnlyList<AchievementTarget>> DiscoverTitlesAsync(AchievementAccount account, CancellationToken ct)
    {
        var auth = await RequireAccountAsync(account, ct);
        using var summary = await api.GetUserSummaryAsync(account.ExternalAccountId, auth.ApiKey, ct: ct);
        if (!RetroAchievementsApiClient.TryGet(summary.RootElement, "RecentlyPlayed", out var recent)
            || recent.ValueKind != JsonValueKind.Array)
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol,
                "La respuesta de RetroAchievements no incluye el historial reciente esperado.");
        var result = new List<AchievementTarget>();
        foreach (var game in recent.EnumerateArray())
        {
            var id = RetroAchievementsApiClient.Number(game, "GameID");
            var title = RetroAchievementsApiClient.String(game, "Title");
            if (id is null or <= 0 || string.IsNullOrWhiteSpace(title)) continue;
            var system = RetroAchievementsApiClient.String(game, "ConsoleID")
                ?? RetroAchievementsApiClient.String(game, "ConsoleName") ?? "";
            result.Add(new(Provider, id.Value.ToString(CultureInfo.InvariantCulture), id.Value.ToString(CultureInfo.InvariantCulture),
                system, title, SourceKind: "Remote"));
        }
        return result;
    }

    public async Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct)
    {
        EnsureContext(context);
        var auth = await RequireAccountAsync(context.Account, ct);
        var cacheKey = CacheKey(context);
        if (_pendingReads.TryRemove(cacheKey, out var prior)) prior.Dispose();
        var document = await api.GetGameInfoAndUserProgressAsync(context.Account.ExternalAccountId,
            context.Target.ExternalTitleId, auth.ApiKey, ct);
        var root = document.RootElement;
        var actualId = RetroAchievementsApiClient.Number(root, "ID");
        if (actualId is not null && actualId.Value.ToString(CultureInfo.InvariantCulture) != context.Target.ExternalTitleId)
        { document.Dispose(); throw new AchievementProviderException(AchievementSyncFailureKind.Association, "La respuesta de RetroAchievements pertenece a otro juego."); }
        if (!RetroAchievementsApiClient.TryGet(root, "Achievements", out var items) || items.ValueKind != JsonValueKind.Object)
        { document.Dispose(); throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "El catálogo de RetroAchievements está incompleto."); }

        var definitions = new List<AchievementDefinition>();
        foreach (var property in items.EnumerateObject())
        {
            var achievement = property.Value;
            var id = RetroAchievementsApiClient.Number(achievement, "ID")?.ToString(CultureInfo.InvariantCulture) ?? property.Name;
            var title = RetroAchievementsApiClient.String(achievement, "Title") ?? "Logro sin nombre";
            var description = RetroAchievementsApiClient.String(achievement, "Description") ?? "";
            var badge = RetroAchievementsApiClient.String(achievement, "BadgeName");
            var icon = string.IsNullOrWhiteSpace(badge) ? null : $"https://i.retroachievements.org/Badge/{badge.PadLeft(5, '0')}.png";
            definitions.Add(new(id, "main", title, title, description, description, icon, icon,
                false, true, Tier: RetroAchievementsApiClient.String(achievement, "type"),
                ScoreValue: checked((int)Math.Clamp(RetroAchievementsApiClient.Number(achievement, "Points") ?? 0, 0, int.MaxValue)),
                ScoreUnit: "puntos RetroAchievements"));
        }
        var expected = RetroAchievementsApiClient.Number(root, "NumAchievements");
        var complete = expected is not null && expected.Value == definitions.Count;
        if (!complete)
        { document.Dispose(); throw new AchievementProviderException(AchievementSyncFailureKind.Protocol,
            "RetroAchievements devolvió un catálogo parcial; se conserva el conjunto anterior."); }
        _pendingReads[cacheKey] = document;
        var isMainSet = RetroAchievementsApiClient.Number(root, "ParentGameID") is null or 0;
        return new(Provider, context.Target.ScopeId, context.Locale, definitions, true, DateTimeOffset.UtcNow,
            definitions.Count == 0 ? "Unsupported" : "Supported", isMainSet ? "Main" : "Subset",
            IsOfficialSet: true, EligibleForCompletion: isMainSet);
    }

    public async Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context,
        AchievementCatalogSnapshot catalog, CancellationToken ct)
    {
        EnsureContext(context);
        var cacheKey = CacheKey(context);
        if (!_pendingReads.TryRemove(cacheKey, out var document))
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Falta el documento del juego utilizado para leer el catálogo de RetroAchievements.");
        try
        {
            var root = document.RootElement;
            if (!RetroAchievementsApiClient.TryGet(root, "Achievements", out var items) || items.ValueKind != JsonValueKind.Object)
                throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "Faltan estados de logro en la respuesta de RetroAchievements.");
            var states = new List<AchievementPlayerState>();
            foreach (var property in items.EnumerateObject())
            {
                var achievement = property.Value;
                var id = RetroAchievementsApiClient.Number(achievement, "ID")?.ToString(CultureInfo.InvariantCulture) ?? property.Name;
                var earnedField = context.Mode == AchievementMode.Hardcore ? "DateEarnedHardcore" : "DateEarned";
                var unlockedAt = RetroAchievementsApiClient.Date(achievement, earnedField);
                states.Add(new(id, "main", unlockedAt is null ? AchievementState.Locked : AchievementState.Unlocked,
                    null, null, unlockedAt));
            }
            var account = await RequireAccountAsync(context.Account, ct);
            return new(Provider, catalog.ScopeId, new(Provider, context.Account.ExternalAccountId, context.Account.DisplayName), states, [],
                states.Count == catalog.Definitions.Count, "Current", DateTimeOffset.UtcNow, AwardsComplete: false, Mode: context.Mode);
        }
        finally { document.Dispose(); }
    }

    private async Task<RetroAchievementsCredentials> RequireAccountAsync(AchievementAccount account, CancellationToken ct)
    {
        var saved = await credentials.GetAsync(ct)
            ?? throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "Conecta una cuenta de RetroAchievements.");
        if (saved.AccountId != account.ExternalAccountId)
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La cuenta de RetroAchievements cambió durante la sincronización.");
        return saved;
    }

    private static void EnsureContext(AchievementSyncContext context)
    {
        if (context.Target.Provider != "RetroAchievements" || context.Account.Provider != "RetroAchievements"
            || !AchievementMode.IsValid(context.Mode) || context.Mode == AchievementMode.Default)
            throw new AchievementProviderException(AchievementSyncFailureKind.Association,
                "RetroAchievements requiere una modalidad Softcore o Hardcore y un título RA válido.");
    }

    private static string CacheKey(AchievementSyncContext context) =>
        $"{context.Account.ExternalAccountId}\0{context.Target.ScopeId}\0{context.Mode}";
}
