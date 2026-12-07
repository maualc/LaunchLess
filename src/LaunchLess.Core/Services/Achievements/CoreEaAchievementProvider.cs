using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Cross-platform EA app achievement provider reading EA's Juno GraphQL service
/// using a <see cref="CoreEaWebAccess"/> bearer token.
/// </summary>
public sealed class CoreEaAchievementProvider(
    Func<CancellationToken, Task<CoreEaWebAccess?>> readAccess,
    HttpClient http) : ICoreAchievementProvider, IDisposable
{
    internal const string GraphQlUrl = CoreEaFriendSource.GraphQlUrl;

    private const string IdentityQuery = "query GetUserPlayer { me { pd player { pd psd displayName } } }";

    private const string OwnedOffersQuery = """
        query GetOwnedGameProducts($next: String, $limit: Int, $type: [GameProductType!]!, $storefronts: [UserGameProductStorefront!], $platforms: [GamePlatform!]!) {
          me {
            ownedGameProducts(storefronts: $storefronts, paging: {limit: $limit, next: $next}, productFound: true, type: $type, downloadableOnly: false, platforms: $platforms) {
              next
              items {
                originOfferId
                product {
                  gameSlug
                  baseItem(availabilities: [VISIBLE]) { baseGameSlug gameType }
                }
              }
            }
          }
        }
        """;

    private const string AchievementsQuery = """
        query GetAchievements($offerId: String!, $playerPsd: String!, $locale: Locale!) {
          achievements(
            offerId: $offerId
            playerPsd: $playerPsd
            showHidden: true
            locale: $locale
          ) {
            id
            achievements {
              id
              name
              description
              awardCount
              date
            }
          }
        }
        """;

    private readonly SemaphoreSlim _accessGate = new(1, 1);
    private CoreEaWebAccess? _access;
    private string? _displayName;
    private string? _offerMapAccountId;
    private ConcurrentDictionary<string, string>? _slugToOfferId;

    public string Provider => "EA";
    public bool CanHandle(GameCopy copy) => string.Equals(copy.Store, Provider, StringComparison.Ordinal);

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        var scopeId = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(scopeId))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association, "The EA copy does not have a valid identifier.");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var access = await GetAccessAsync(forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            try
            {
                return await ReadWithAccessAsync(copy, scopeId, access, ct).ConfigureAwait(false);
            }
            catch (CoreAchievementProviderException error) when (error.Kind == AchievementSyncFailureKind.Authentication && attempt == 0)
            {
                _access = null;
            }
        }

        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "The EA session expired. Reconnect EA.");
    }

    private async Task<CoreEaWebAccess> GetAccessAsync(bool forceRefresh, CancellationToken ct)
    {
        await _accessGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _access is not null && _access.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2)
                && !string.IsNullOrWhiteSpace(_access.PlayerPsd))
            {
                return _access;
            }

            CoreEaWebAccess? fresh;
            try { fresh = await readAccess(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (CoreAchievementProviderException) { throw; }
            catch (UnauthorizedAccessException error)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, error.Message, error);
            }
            catch (Exception error) when (error is HttpRequestException or IOException)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Network, "Could not query the EA session.", error);
            }
            catch (Exception error)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, error.Message, error);
            }

            if (fresh is null)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "Connect EA from Connections to load achievements.");

            if (string.IsNullOrWhiteSpace(fresh.PlayerPsd))
            {
                var (psd, displayName) = await ReadPlayerPsdAsync(fresh.AccessToken, ct).ConfigureAwait(false);
                fresh = fresh with { PlayerPsd = psd };
                if (!string.IsNullOrWhiteSpace(displayName)) _displayName = displayName;
            }

            if (string.IsNullOrWhiteSpace(fresh.PlayerPsd))
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, "EA did not return the player identifier required to read achievements.");

            if (!string.Equals(_offerMapAccountId, fresh.AccountId, StringComparison.OrdinalIgnoreCase))
            {
                _offerMapAccountId = fresh.AccountId;
                _slugToOfferId = null;
            }

            _access = fresh;
            return fresh;
        }
        finally
        {
            _accessGate.Release();
        }
    }

    private async Task<AchievementSyncSnapshot> ReadWithAccessAsync(GameCopy copy, string scopeId, CoreEaWebAccess access, CancellationToken ct)
    {
        var locale = LocalizationService.CurrentCode;
        var offerId = ExtractOfferId(copy) ?? await ResolveOfferIdBySlugAsync(copy, access, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var account = new AchievementAccount(Provider, access.AccountId, string.IsNullOrWhiteSpace(_displayName) ? "EA" : _displayName);

        if (string.IsNullOrWhiteSpace(offerId))
            return UnsupportedSnapshot(scopeId, locale, account, now);

        var eaLocale = MapEaLocale(locale);
        JsonDocument document;
        try
        {
            document = await PostGraphQlAsync(access.AccessToken, AchievementsQuery,
                new Dictionary<string, object?> { ["offerId"] = offerId, ["playerPsd"] = access.PlayerPsd, ["locale"] = eaLocale }, ct).ConfigureAwait(false);
        }
        catch (CoreAchievementProviderException error) when (error.Kind == AchievementSyncFailureKind.Protocol && eaLocale != "US")
        {
            document = await PostGraphQlAsync(access.AccessToken, AchievementsQuery,
                new Dictionary<string, object?> { ["offerId"] = offerId, ["playerPsd"] = access.PlayerPsd, ["locale"] = "US" }, ct).ConfigureAwait(false);
        }

        using (document)
        {
            var (definitions, states) = ParseAchievements(document.RootElement);
            if (definitions.Count == 0)
                return UnsupportedSnapshot(scopeId, locale, account, now);

            var catalog = new AchievementCatalogSnapshot(Provider, scopeId, locale, definitions, IsComplete: true, now, Status: "Supported");
            var progress = new AchievementProgressSnapshot(Provider, scopeId, account, states, [], IsComplete: true, Status: "Current", now);
            return new AchievementSyncSnapshot(catalog, progress);
        }
    }

    private async Task<(string? Psd, string? DisplayName)> ReadPlayerPsdAsync(string token, CancellationToken ct)
    {
        using var document = await PostGraphQlAsync(token, IdentityQuery, null, ct).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("me", out var me) || me.ValueKind != JsonValueKind.Object
            || !me.TryGetProperty("player", out var player) || player.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        var psd = ReadId(player, "psd");
        var name = ReadText(player, "displayName");
        return (psd.Length > 0 ? psd : null, name.Length > 0 ? name : null);
    }

    private async Task<string?> ResolveOfferIdBySlugAsync(GameCopy copy, CoreEaWebAccess access, CancellationToken ct)
    {
        var slug = ExtractSlug(copy);
        if (string.IsNullOrWhiteSpace(slug)) return null;

        if (_slugToOfferId is null)
        {
            var map = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var next = "0";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 0; page < 25 && seen.Add(next); page++)
            {
                using var document = await PostGraphQlAsync(access.AccessToken, OwnedOffersQuery, new Dictionary<string, object?>
                {
                    ["next"] = next,
                    ["limit"] = 100,
                    ["type"] = new[] { "DIGITAL_FULL_GAME", "PACKAGED_FULL_GAME" },
                    ["storefronts"] = new[] { "EA" },
                    ["platforms"] = new[] { "PC" }
                }, ct).ConfigureAwait(false);
                if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                    || !data.TryGetProperty("me", out var me) || me.ValueKind != JsonValueKind.Object
                    || !me.TryGetProperty("ownedGameProducts", out var products) || products.ValueKind != JsonValueKind.Object
                    || !products.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    break;
                }

                foreach (var item in items.EnumerateArray())
                {
                    var offer = ReadText(item, "originOfferId").Trim();
                    if (offer.Length == 0 || !item.TryGetProperty("product", out var product) || product.ValueKind != JsonValueKind.Object) continue;
                    var baseItem = product.TryGetProperty("baseItem", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
                    var gameType = ReadText(baseItem, "gameType");
                    if (gameType.Length > 0 && !gameType.Equals("BASE_GAME", StringComparison.OrdinalIgnoreCase)) continue;
                    var baseSlug = ReadText(baseItem, "baseGameSlug").Trim();
                    var productSlug = ReadText(product, "gameSlug").Trim();
                    if (baseSlug.Length > 0) map.TryAdd(baseSlug, offer);
                    if (productSlug.Length > 0) map.TryAdd(productSlug, offer);
                }

                next = ReadText(products, "next");
                if (next.Length == 0 || items.GetArrayLength() == 0) break;
            }
            _slugToOfferId = map;
        }

        return _slugToOfferId.TryGetValue(slug, out var resolved) ? resolved : null;
    }

    private async Task<JsonDocument> PostGraphQlAsync(string token, string query, object? variables, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "The EA session expired. Reconnect EA.");
        if ((int)response.StatusCode == 429)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.RateLimited, "EA temporarily rate-limited achievement requests.");
        if ((int)response.StatusCode >= 500)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, $"EA returned HTTP {(int)response.StatusCode}.");
        if (!response.IsSuccessStatusCode)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, $"EA returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, "EA achievement response exceeds maximum size.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct).ConfigureAwait(false);
        CheckGraphQlErrors(document);
        return document;
    }

    private static void CheckGraphQlErrors(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() == 0)
            return;
        var unauthorized = false;
        var forbidden = false;
        foreach (var error in errors.EnumerateArray())
        {
            var code = error.TryGetProperty("extensions", out var ext) ? ReadText(ext, "code") : string.Empty;
            var message = ReadText(error, "message");
            if (code is "UNAUTHENTICATED" || message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) || message.Contains("token", StringComparison.OrdinalIgnoreCase))
                unauthorized = true;
            if (code is "FORBIDDEN" || message.Contains("forbidden", StringComparison.OrdinalIgnoreCase))
                forbidden = true;
        }
        document.Dispose();
        if (unauthorized || forbidden)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "The EA session expired. Reconnect EA.");
        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, "EA returned an error while reading achievements.");
    }

    internal static (IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States) ParseAchievements(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("achievements", out var sets) || sets.ValueKind != JsonValueKind.Array)
        {
            return ([], []);
        }

        var definitions = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        var states = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        foreach (var set in sets.EnumerateArray())
        {
            if (set.ValueKind != JsonValueKind.Object) continue;
            var setId = ReadId(set, "id");
            if (!set.TryGetProperty("achievements", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = ReadId(item, "id").Trim();
                if (id.Length == 0) continue;

                var name = ReadText(item, "name").Trim();
                if (name.Length == 0) name = id;
                var description = ReadText(item, "description").Trim();
                var awardCount = 0;
                if (item.TryGetProperty("awardCount", out var rawAward))
                {
                    if (rawAward.ValueKind == JsonValueKind.Number) rawAward.TryGetInt32(out awardCount);
                    else if (rawAward.ValueKind == JsonValueKind.String) int.TryParse(rawAward.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out awardCount);
                }
                var unlocked = awardCount > 0;
                DateTimeOffset? unlockedAt = null;
                if (unlocked)
                {
                    var rawDate = ReadText(item, "date").Trim();
                    if (rawDate.Length > 0
                        && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                        && parsed.Year >= 1971)
                    {
                        unlockedAt = parsed;
                    }
                }

                var normalizedSet = setId.Length > 0 ? setId : null;
                definitions.TryAdd(id, new AchievementDefinition(
                    id, normalizedSet, name, name, description, description,
                    LockedIconUrl: null, UnlockedIconUrl: null, IsSecret: false, IsBase: true));

                var state = new AchievementPlayerState(id, normalizedSet, unlocked ? AchievementState.Unlocked : AchievementState.Locked, null, null, unlockedAt);
                if (!states.TryGetValue(id, out var existing) || (state.State == AchievementState.Unlocked && existing.State != AchievementState.Unlocked))
                    states[id] = state;
            }
        }

        return (definitions.Values.ToArray(), states.Values.ToArray());
    }

    internal static string? ExtractOfferId(GameCopy copy)
    {
        if (Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals("origin2", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(uri.Query))
        {
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var key = Uri.UnescapeDataString(part[..eq]);
                if (!key.Equals("offerIds", StringComparison.OrdinalIgnoreCase) && !key.Equals("offerId", StringComparison.OrdinalIgnoreCase))
                    continue;
                var value = Uri.UnescapeDataString(part[(eq + 1)..]);
                var first = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(first)) return first;
            }
        }
        if (LooksLikeOfferId(copy.ExternalId)) return copy.ExternalId.Trim();
        if (LooksLikeOfferId(copy.CatalogItemId)) return copy.CatalogItemId!.Trim();
        return null;
    }

    private static bool LooksLikeOfferId(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (value.StartsWith("Origin.OFR.", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("OFB-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("DR:", StringComparison.OrdinalIgnoreCase));

    private static string? ExtractSlug(GameCopy copy)
    {
        foreach (var candidate in new[] { copy.CatalogItemId, copy.ExternalId })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (candidate.StartsWith("ea-game:", StringComparison.OrdinalIgnoreCase))
            {
                var slug = candidate["ea-game:".Length..].Trim();
                if (slug.Length > 0 && !LooksLikeOfferId(slug)) return slug;
            }
        }
        return null;
    }

    internal static string MapEaLocale(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "US";
        var normalized = code.Trim();
        var dash = normalized.IndexOf('-');
        var region = dash >= 0 && dash + 1 < normalized.Length ? normalized[(dash + 1)..].ToUpperInvariant() : normalized.ToUpperInvariant();
        return region switch
        {
            "ES" => "ES",
            "US" or "GB" or "EN" => "US",
            "FR" => "FR",
            "DE" => "DE",
            "IT" => "IT",
            "BR" => "BR",
            "PT" => "PT",
            "PL" => "PL",
            "RU" => "RU",
            "JP" or "JA" => "JP",
            "KR" or "KO" => "KR",
            "CN" => "CN",
            "TW" => "TW",
            "MX" => "MX",
            "NL" => "NL",
            _ => "US"
        };
    }

    private static string ReadText(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string ReadId(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.Number
                ? value.GetRawText()
                : value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty
            : string.Empty;

    private static AchievementSyncSnapshot UnsupportedSnapshot(string scopeId, string locale, AchievementAccount account, DateTimeOffset now) =>
        new(
            new AchievementCatalogSnapshot("EA", scopeId, locale, [], IsComplete: true, now, Status: "Unsupported"),
            new AchievementProgressSnapshot("EA", scopeId, account, [], [], IsComplete: true, Status: "Unsupported", now));

    public void Dispose() => _accessGate.Dispose();
}
