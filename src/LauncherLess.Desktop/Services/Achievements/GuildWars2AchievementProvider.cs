using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Achievements;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Achievements;

public sealed record GuildWars2Credentials(string ApiKey, string AccountId, string AccountName);

/// <summary>Protects the ArenaNet API key for the current Windows user.</summary>
public sealed class GuildWars2CredentialStore(LibraryStore store)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherLess/GuildWars2Credential/v1");
    private const string Prefix = "achievements.guildwars2.";

    public async Task SaveAsync(string apiKey, string accountId, string accountName, CancellationToken ct = default)
    {
        var plain = Encoding.UTF8.GetBytes(apiKey);
        byte[] protectedValue;
        try { protectedValue = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try
        {
            await store.SetPreferencesAsync(new Dictionary<string, string>
            {
                [Prefix + "apiKey.protected"] = Convert.ToBase64String(protectedValue),
                [Prefix + "accountId"] = accountId,
                [Prefix + "accountName"] = accountName
            }, ct);
        }
        finally { CryptographicOperations.ZeroMemory(protectedValue); }
    }

    public async Task<GuildWars2Credentials?> GetAsync(CancellationToken ct = default)
    {
        var protectedText = await store.GetPreferenceAsync(Prefix + "apiKey.protected", ct);
        var accountId = await store.GetPreferenceAsync(Prefix + "accountId", ct);
        var accountName = await store.GetPreferenceAsync(Prefix + "accountName", ct);
        if (string.IsNullOrWhiteSpace(protectedText) || string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(accountName)) return null;
        var protectedValue = Convert.FromBase64String(protectedText);
        var plain = ProtectedData.Unprotect(protectedValue, Entropy, DataProtectionScope.CurrentUser);
        try { return new(Encoding.UTF8.GetString(plain), accountId, accountName); }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(protectedValue); }
    }

    public Task RemoveAsync(CancellationToken ct = default) => store.DeletePreferencesAsync([
        Prefix + "apiKey.protected", Prefix + "accountId", Prefix + "accountName"], ct);
}

public sealed record GuildWars2AccountAchievement(long Id, bool? Done, long? Current, long? Maximum,
    int? CompletedBits, long? Repeated);

public sealed class GuildWars2ApiClient(HttpClient http)
{
    private static readonly Uri ApiBase = new("https://api.guildwars2.com/v2/");
    private const int PageSize = 200;
    private const int MaximumPages = 1000;
    private const int MaximumAchievements = 200_000;

    public async Task<JsonDocument> GetTokenInfoAsync(string apiKey, CancellationToken ct = default) =>
        (await GetJsonAsync("tokeninfo", apiKey, null, ct)).Document;

    public async Task<JsonDocument> GetAccountAsync(string apiKey, CancellationToken ct = default) =>
        (await GetJsonAsync("account", apiKey, null, ct)).Document;

    public async Task<JsonDocument> GetAllAchievementsAsync(string apiKey, string locale, CancellationToken ct = default)
    {
        var language = locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? "es"
            : locale.StartsWith("de", StringComparison.OrdinalIgnoreCase) ? "de"
            : locale.StartsWith("fr", StringComparison.OrdinalIgnoreCase) ? "fr"
            : locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";
        var result = await GetJsonAsync($"achievements?ids=all&lang={language}", apiKey, null, ct);
        if (result.Document.RootElement.ValueKind != JsonValueKind.Array)
        { result.Document.Dispose(); throw Protocol("Guild Wars 2 devolvió un catálogo de logros con formato incompatible."); }
        if (result.Document.RootElement.GetArrayLength() > MaximumAchievements)
        { result.Document.Dispose(); throw Protocol("El catálogo de Guild Wars 2 supera el límite de seguridad."); }
        return result.Document;
    }

    public async Task<IReadOnlyList<GuildWars2AccountAchievement>> GetAccountAchievementsAsync(string apiKey, CancellationToken ct = default)
    {
        var entries = new List<GuildWars2AccountAchievement>();
        var seen = new HashSet<long>();
        int? expectedPages = null;
        int? expectedResults = null;
        for (var page = 0; page < MaximumPages; page++)
        {
            using var response = await GetJsonAsync($"account/achievements?page={page}&page_size={PageSize}", apiKey, PageSize, ct);
            if (response.Document.RootElement.ValueKind != JsonValueKind.Array)
                throw Protocol("Guild Wars 2 devolvió una página de progreso con formato incompatible.");
            if (response.PageTotal is { } pageTotal)
            {
                if (expectedPages is not null && expectedPages != pageTotal) throw Protocol("La paginación de Guild Wars 2 cambió durante la lectura.");
                expectedPages = pageTotal;
            }
            if (response.ResultTotal is { } resultTotal)
            {
                if (expectedResults is not null && expectedResults != resultTotal) throw Protocol("El total de progreso de Guild Wars 2 cambió durante la lectura.");
                expectedResults = resultTotal;
            }

            var count = 0;
            foreach (var item in response.Document.RootElement.EnumerateArray())
            {
                count++;
                var id = Number(item, "id");
                if (id is null || id <= 0 || !seen.Add(id.Value))
                    throw Protocol("Guild Wars 2 repitió o no identificó un logro durante la paginación.");
                bool? done = TryGet(item, "done", out var doneElement) && doneElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? doneElement.GetBoolean() : null;
                var current = Number(item, "current");
                var maximum = Number(item, "max");
                int? bits = null;
                if (TryGet(item, "bits", out var bitElement) && bitElement.ValueKind == JsonValueKind.Array)
                    bits = bitElement.GetArrayLength();
                entries.Add(new(id.Value, done, current, maximum, bits, Number(item, "repeated")));
                if (entries.Count > MaximumAchievements) throw Protocol("El progreso de Guild Wars 2 supera el límite de seguridad.");
            }

            if (expectedPages is { } knownPages)
            {
                if (count == 0 && page < knownPages) throw Protocol("Guild Wars 2 devolvió una página vacía antes del final anunciado.");
                if (page + 1 >= knownPages) break;
            }
            else if (count < PageSize) break;
        }
        if (expectedPages is null && entries.Count >= MaximumPages * PageSize)
            throw Protocol("La paginación de Guild Wars 2 superó el límite configurado.");
        if (expectedPages is { } pageCount && pageCount > MaximumPages)
            throw Protocol("Guild Wars 2 anunció demasiadas páginas de progreso.");
        if (expectedResults is { } total && total != entries.Count)
            throw Protocol("La paginación de Guild Wars 2 no coincide con el total anunciado.");
        return entries;
    }

    private async Task<PageResponse> GetJsonAsync(string path, string? apiKey, int? pageSize, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, path));
        request.Headers.UserAgent.ParseAdd("LauncherLess/achievement-sync");
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.Authorization = new("Bearer", apiKey);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == (HttpStatusCode)429)
            throw new AchievementProviderException(AchievementSyncFailureKind.RateLimited,
                "Guild Wars 2 ha limitado temporalmente las consultas.", retryAfter: RetryAfter(response));
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AchievementProviderException(AchievementSyncFailureKind.Permission,
                "La clave de Guild Wars 2 no tiene permisos para leer cuenta y progresión, o ha sido revocada.");
        if (response.StatusCode == HttpStatusCode.PartialContent)
            throw Protocol("Guild Wars 2 indicó que la respuesta contiene solo parte de los datos solicitados.");
        if (!response.IsSuccessStatusCode)
            throw new AchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable,
                $"Guild Wars 2 respondió HTTP {(int)response.StatusCode}.", retryAfter: RetryAfter(response));

        var pageTotal = HeaderInt(response, "X-Page-Total");
        var resultTotal = HeaderInt(response, "X-Result-Total");
        var maximumBytes = pageSize is null ? 32 * 1024 * 1024 : 8 * 1024 * 1024;
        if (response.Content.Headers.ContentLength is > 0 and var contentLength && contentLength > maximumBytes)
            throw Protocol("La respuesta de Guild Wars 2 supera el límite de tamaño permitido.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        var totalBytes = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            totalBytes += read;
            if (totalBytes > maximumBytes) throw Protocol("La respuesta de Guild Wars 2 supera el límite de tamaño permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        try { return new(JsonDocument.Parse(output.ToArray()), pageTotal, resultTotal); }
        catch (JsonException exception) { throw new AchievementProviderException(AchievementSyncFailureKind.Protocol,
            "Guild Wars 2 devolvió JSON no válido.", exception); }
    }

    private static int? HeaderInt(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        if (response.Headers.RetryAfter?.Date is { } date)
        { var delay = date - DateTimeOffset.UtcNow; return delay > TimeSpan.Zero ? delay : TimeSpan.Zero; }
        return null;
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default; return false;
    }

    private static long? Number(JsonElement element, string name) => TryGet(element, name, out var value)
        && long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;
    private static AchievementProviderException Protocol(string message) => new(AchievementSyncFailureKind.Protocol, message);
    private sealed record PageResponse(JsonDocument Document, int? PageTotal, int? ResultTotal) : IDisposable
    { public void Dispose() => Document.Dispose(); }
}

/// <summary>Official ArenaNet API adapter for the account-level Guild Wars 2 achievement catalogue.</summary>
public sealed class GuildWars2AchievementProvider(GuildWars2ApiClient api, GuildWars2CredentialStore credentials,
    LibraryStore store) : IAchievementTargetProvider, IAchievementTitleDiscoverySource, IAchievementIdentityService
{
    private const string ScopeId = "account-achievements-v2";
    private const string ExternalTitleId = "guild-wars-2";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<GuildWars2AccountAchievement>> _pendingProgress = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, AchievementCatalogSnapshot Snapshot)> _catalogCache = new(StringComparer.Ordinal);
    public string Provider => "GuildWars2";

    public async Task<AchievementAccount> ConnectAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("Introduce una clave API de Guild Wars 2.", nameof(apiKey));
        using var token = await api.GetTokenInfoAsync(apiKey, ct);
        if (!TryGet(token.RootElement, "permissions", out var permissions) || permissions.ValueKind != JsonValueKind.Array)
            throw new AchievementProviderException(AchievementSyncFailureKind.Permission, "Guild Wars 2 no expuso los permisos de la clave API.");
        var scopes = permissions.EnumerateArray().Select(item => item.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!scopes.Contains("account") || !scopes.Contains("progression"))
            throw new AchievementProviderException(AchievementSyncFailureKind.Permission,
                "La clave necesita los permisos mínimos «account» y «progression» en ArenaNet.");
        using var profile = await api.GetAccountAsync(apiKey, ct);
        var id = String(profile.RootElement, "id");
        var name = String(profile.RootElement, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "Guild Wars 2 no devolvió una identidad de cuenta válida.");
        var account = new AchievementAccount(Provider, id, name);
        await credentials.SaveAsync(apiKey, id, name, ct);
        await store.EnsureAchievementAccountAsync(account, ct);
        return account;
    }

    public async Task<AchievementAccount> ValidateIdentityAsync(CancellationToken ct)
    {
        var saved = await credentials.GetAsync(ct)
            ?? throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "Conecta una cuenta de Guild Wars 2.");
        using var profile = await api.GetAccountAsync(saved.ApiKey, ct);
        var id = String(profile.RootElement, "id");
        var name = String(profile.RootElement, "name");
        if (!string.Equals(id, saved.AccountId, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(name))
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication,
                "La identidad de Guild Wars 2 cambió o la clave fue revocada. Reconecta la cuenta.");
        return new(Provider, id!, name!);
    }

    public async Task<AchievementAccount?> GetSavedAccountAsync(CancellationToken ct = default)
    {
        var saved = await credentials.GetAsync(ct);
        return saved is null ? null : new(Provider, saved.AccountId, saved.AccountName);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        await store.DisconnectAchievementProviderAsync(Provider, ct);
        await credentials.RemoveAsync(ct);
        _pendingProgress.Clear();
    }

    public Task<IReadOnlyList<AchievementTarget>> DiscoverTitlesAsync(AchievementAccount account, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (account.Provider != Provider) throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La cuenta no corresponde a Guild Wars 2.");
        return Task.FromResult<IReadOnlyList<AchievementTarget>>([Target(account.DisplayName)]);
    }

    public async Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct)
    {
        EnsureContext(context);
        var key = context.Locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? "es"
            : context.Locale.StartsWith("de", StringComparison.OrdinalIgnoreCase) ? "de"
            : context.Locale.StartsWith("fr", StringComparison.OrdinalIgnoreCase) ? "fr"
            : context.Locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";
        if (!_catalogCache.TryGetValue(key, out var cached) || DateTimeOffset.UtcNow - cached.At >= TimeSpan.FromDays(7))
        {
            var saved = await RequireCredentialsAsync(context.Account, ct);
            using var document = await api.GetAllAchievementsAsync(saved.ApiKey, key, ct);
            var definitions = new List<AchievementDefinition>(document.RootElement.GetArrayLength());
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var id = String(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                    throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "El catálogo de Guild Wars 2 contiene IDs vacíos o repetidos.");
                var name = String(item, "name") ?? "Logro sin nombre";
                var description = String(item, "description") ?? String(item, "requirement") ?? "";
                var icon = String(item, "icon");
                var secret = HasFlag(item, "Hidden");
                int score = 0;
                long? maximum = null;
                if (TryGet(item, "tiers", out var tiers) && tiers.ValueKind == JsonValueKind.Array)
                    foreach (var tier in tiers.EnumerateArray())
                    {
                        var points = Number(tier, "points") ?? 0;
                        score = (int)Math.Clamp((long)score + points, 0, int.MaxValue);
                        maximum = Number(tier, "count") ?? maximum;
                    }
                definitions.Add(new(id, "gw2", name, name, description, description, icon, icon, secret, true,
                    Tier: String(item, "type"), ScoreValue: score, ScoreUnit: "GW2 AP"));
            }
            cached = (DateTimeOffset.UtcNow, new(Provider, ScopeId, key, definitions, true, DateTimeOffset.UtcNow,
                definitions.Count == 0 ? "Unsupported" : "Supported", "Service", true, false));
            _catalogCache[key] = cached;
        }
        var accountCredentials = await RequireCredentialsAsync(context.Account, ct);
        var accountProgress = await api.GetAccountAchievementsAsync(accountCredentials.ApiKey, ct);
        _pendingProgress[ProgressKey(context)] = accountProgress;
        return cached.Snapshot;
    }

    public async Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context,
        AchievementCatalogSnapshot catalog, CancellationToken ct)
    {
        EnsureContext(context);
        if (!_pendingProgress.TryRemove(ProgressKey(context), out var rows))
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "Falta la página de progreso de Guild Wars 2.");
        var byId = catalog.Definitions.ToDictionary(item => item.ExternalId, StringComparer.Ordinal);
        var stateMap = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        var allRowsKnown = true;
        foreach (var row in rows)
        {
            var id = row.Id.ToString(CultureInfo.InvariantCulture);
            if (!byId.TryGetValue(id, out var definition))
            {
                allRowsKnown = false;
                continue;
            }
            var state = row.Done is null ? AchievementState.Unknown : row.Done.Value ? AchievementState.Unlocked : AchievementState.Locked;
            var current = row.Current ?? row.CompletedBits;
            var target = row.Maximum;
            stateMap[id] = new AchievementPlayerState(id, definition.SetId, state, current, target, null);
        }
        // GW2 /v2/account/achievements omits achievements with zero progress; fill them as Locked when catalog and rows align.
        if (catalog.IsComplete && allRowsKnown)
        {
            foreach (var definition in catalog.Definitions)
                stateMap.TryAdd(definition.ExternalId, new AchievementPlayerState(definition.ExternalId, definition.SetId, AchievementState.Locked, 0, null, null));
        }
        var states = stateMap.Values.ToArray();
        var complete = catalog.IsComplete && allRowsKnown && states.Length == catalog.Definitions.Count;
        var credentials = await RequireCredentialsAsync(context.Account, ct);
        return new(Provider, catalog.ScopeId, new(Provider, context.Account.ExternalAccountId, credentials.AccountName),
            states, [], complete, complete ? "Current" : "Partial", DateTimeOffset.UtcNow, AwardsComplete: false);
    }

    private async Task<GuildWars2Credentials> RequireCredentialsAsync(AchievementAccount account, CancellationToken ct)
    {
        var saved = await credentials.GetAsync(ct)
            ?? throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "Conecta una cuenta de Guild Wars 2.");
        if (!string.Equals(saved.AccountId, account.ExternalAccountId, StringComparison.OrdinalIgnoreCase))
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La cuenta de Guild Wars 2 cambió durante la sincronización.");
        return saved;
    }

    private static AchievementTarget Target(string accountName) => new(Provider: "GuildWars2", ExternalTitleId,
        ScopeId, PlatformVariant: "Account", Title: "Guild Wars 2 · " + accountName,
        SourceKind: "Remote", SetRole: "Service", IsOfficialSet: true, EligibleForCompletion: false);

    private static void EnsureContext(AchievementSyncContext context)
    {
        if (context.Target.Provider != "GuildWars2" || context.Target.ExternalTitleId != ExternalTitleId
            || context.Target.ScopeId != ScopeId || context.Account.Provider != "GuildWars2" || context.Mode != AchievementMode.Default)
            throw new AchievementProviderException(AchievementSyncFailureKind.Association, "El contexto de Guild Wars 2 no corresponde a un perfil de cuenta válido.");
    }

    private static string ProgressKey(AchievementSyncContext context) => $"{context.Account.ExternalAccountId}\0{context.Mode}";
    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default; return false;
    }
    private static string? String(JsonElement element, string name) => TryGet(element, name, out var value)
        && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;
    private static long? Number(JsonElement element, string name) => TryGet(element, name, out var value)
        && long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;
    private static bool HasFlag(JsonElement element, string expected) => TryGet(element, "flags", out var flags)
        && flags.ValueKind == JsonValueKind.Array && flags.EnumerateArray().Any(item => string.Equals(item.GetString(), expected, StringComparison.OrdinalIgnoreCase));
}
