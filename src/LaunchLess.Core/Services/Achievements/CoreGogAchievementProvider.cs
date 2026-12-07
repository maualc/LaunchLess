using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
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
/// Cross-platform GOG Galaxy achievement provider reading <c>gameplay.gog.com</c> and resolving
/// Galaxy client IDs from <c>content-system.gog.com</c> build metadata when needed.
/// </summary>
public sealed class CoreGogAchievementProvider(
    Func<CancellationToken, Task<CoreGogWebAccess?>> readAccess,
    HttpClient http) : ICoreAchievementProvider, IDisposable
{
    internal const string AchievementsUrlTemplate = "https://gameplay.gog.com/clients/{0}/users/{1}/achievements?locale={2}";
    internal const string BuildsUrlTemplate = "https://content-system.gog.com/products/{0}/os/windows/builds?generation=2";

    private readonly SemaphoreSlim _accessGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string?> _clientIdCache = new(StringComparer.Ordinal);
    private CoreGogWebAccess? _access;

    public string Provider => "GOG";

    public bool CanHandle(GameCopy copy) => string.Equals(copy.Store, Provider, StringComparison.Ordinal);

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        var scopeId = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(copy.ExternalId) || string.IsNullOrWhiteSpace(scopeId))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "The GOG copy does not have a valid product identifier.");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var access = await GetAccessAsync(forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            try
            {
                return await ReadWithAccessAsync(copy, scopeId, access, ct).ConfigureAwait(false);
            }
            catch (CoreAchievementProviderException ex) when (ex.Kind == AchievementSyncFailureKind.Authentication && attempt == 0)
            {
                _access = null;
            }
        }

        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
            "The GOG session expired. Reconnect GOG.");
    }

    private async Task<CoreGogWebAccess> GetAccessAsync(bool forceRefresh, CancellationToken ct)
    {
        await _accessGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _access is not null && _access.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2))
                return _access;

            CoreGogWebAccess? fresh;
            try { fresh = await readAccess(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (CoreAchievementProviderException) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Network, "Could not query the GOG session.", ex);
            }
            catch (Exception ex)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, ex.Message, ex);
            }

            if (fresh is null)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                    "Connect GOG from Connections to load achievements.");

            _access = fresh;
            return fresh;
        }
        finally
        {
            _accessGate.Release();
        }
    }

    private async Task<AchievementSyncSnapshot> ReadWithAccessAsync(
        GameCopy copy,
        string scopeId,
        CoreGogWebAccess access,
        CancellationToken ct)
    {
        var locale = LocalizationService.CurrentCode;
        var gogLocale = MapGogLocale(locale);
        var now = DateTimeOffset.UtcNow;
        var account = new AchievementAccount(Provider, access.UserId, "GOG");

        var productId = copy.ExternalId.Trim();
        var (definitions, states) = await FetchAchievementsForClientAsync(productId, access, gogLocale, ct).ConfigureAwait(false);

        if (definitions.Count == 0)
        {
            var resolvedClientId = await ResolveClientIdAsync(productId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolvedClientId) && !string.Equals(resolvedClientId, productId, StringComparison.Ordinal))
                (definitions, states) = await FetchAchievementsForClientAsync(resolvedClientId, access, gogLocale, ct).ConfigureAwait(false);
        }

        if (definitions.Count == 0)
            return UnsupportedSnapshot(scopeId, locale, account, now);

        var catalog = new AchievementCatalogSnapshot(Provider, scopeId, locale, definitions, IsComplete: true, now, Status: "Supported");
        var progress = new AchievementProgressSnapshot(Provider, scopeId, account, states, [], IsComplete: true, Status: "Current", now);
        return new AchievementSyncSnapshot(catalog, progress);
    }

    private async Task<(IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States)> FetchAchievementsForClientAsync(
        string clientId,
        CoreGogWebAccess access,
        string gogLocale,
        CancellationToken ct)
    {
        var url = string.Format(
            CultureInfo.InvariantCulture,
            AchievementsUrlTemplate,
            Uri.EscapeDataString(clientId),
            Uri.EscapeDataString(access.UserId),
            Uri.EscapeDataString(gogLocale));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Accept-Language", gogLocale);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return ([], []);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "The GOG session expired. Reconnect GOG.");
        if ((int)response.StatusCode == 429)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.RateLimited, "GOG temporarily rate-limited achievement requests.");
        if ((int)response.StatusCode >= 500)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, $"GOG returned HTTP {(int)response.StatusCode}.");
        if (!response.IsSuccessStatusCode)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, $"GOG returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, "GOG achievement response exceeds maximum size.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct).ConfigureAwait(false);
        return ParseAchievements(document.RootElement);
    }

    private async Task<string?> ResolveClientIdAsync(string productId, CancellationToken ct)
    {
        if (_clientIdCache.TryGetValue(productId, out var cached))
            return cached;

        string? resolved = null;
        try
        {
            var buildsUrl = string.Format(CultureInfo.InvariantCulture, BuildsUrlTemplate, Uri.EscapeDataString(productId));
            using var buildsReq = new HttpRequestMessage(HttpMethod.Get, buildsUrl);
            buildsReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            buildsReq.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));

            using var buildsResp = await http.SendAsync(buildsReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (buildsResp.IsSuccessStatusCode)
            {
                await using var stream = await buildsResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        var metaLink = ReadText(item, "link");
                        if (!Uri.TryCreate(metaLink, UriKind.Absolute, out var metaUri)
                            || metaUri.Scheme != Uri.UriSchemeHttps
                            || !metaUri.Host.EndsWith(".gog.com", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        resolved = await ReadClientIdFromBuildMetaAsync(metaUri, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(resolved))
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or IOException)
        {
            return null;
        }

        _clientIdCache[productId] = resolved;
        return resolved;
    }

    private async Task<string?> ReadClientIdFromBuildMetaAsync(Uri metaUri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, metaUri);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            return null;

        var payload = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var json = TryDecodeJsonOrZlib(payload);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var clientId = ReadId(document.RootElement, "clientId").Trim();
        return clientId.Length > 0 ? clientId : null;
    }

    internal static string? TryDecodeJsonOrZlib(byte[] payload)
    {
        if (payload.Length == 0)
            return null;
        var direct = Encoding.UTF8.GetString(payload).TrimStart();
        if (direct.StartsWith('{'))
            return direct;

        try
        {
            using var input = new MemoryStream(payload);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            var decoded = Encoding.UTF8.GetString(output.ToArray()).TrimStart();
            return decoded.StartsWith('{') ? decoded : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal static (IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States) ParseAchievements(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return ([], []);
        }

        var definitions = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        var states = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var id = FirstNonEmpty(ReadId(item, "achievement_key"), ReadId(item, "achievement_id"), ReadId(item, "id"));
            if (id.Length == 0)
                continue;

            var name = ReadText(item, "name").Trim();
            if (name.Length == 0) name = id;
            var description = ReadText(item, "description").Trim();
            var unlockedIcon = Https(FirstNonEmpty(ReadText(item, "image_url_unlocked"), ReadText(item, "imageUrlUnlocked")));
            var lockedIcon = Https(FirstNonEmpty(ReadText(item, "image_url_locked"), ReadText(item, "imageUrlLocked")));
            var isSecret = item.TryGetProperty("visible", out var visible) && visible.ValueKind == JsonValueKind.False;

            double? rarity = null;
            if (item.TryGetProperty("rarity", out var rawRarity)
                && ((rawRarity.ValueKind == JsonValueKind.Number && rawRarity.TryGetDouble(out var parsedRarity))
                    || (rawRarity.ValueKind == JsonValueKind.String
                        && double.TryParse(rawRarity.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsedRarity)))
                && parsedRarity is >= 0 and <= 100)
            {
                rarity = parsedRarity;
            }

            DateTimeOffset? unlockedAt = null;
            var rawDate = ReadText(item, "date_unlocked").Trim();
            if (rawDate.Length > 0
                && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate)
                && parsedDate.Year >= 1971)
            {
                unlockedAt = parsedDate;
            }

            var unlocked = unlockedAt is not null;
            definitions.TryAdd(id, new AchievementDefinition(
                id,
                SetId: null,
                name,
                name,
                description,
                description,
                LockedIconUrl: lockedIcon ?? unlockedIcon,
                UnlockedIconUrl: unlockedIcon ?? lockedIcon,
                IsSecret: isSecret,
                IsBase: true,
                RarityPercent: rarity));

            states[id] = new AchievementPlayerState(id, SetId: null, unlocked ? AchievementState.Unlocked : AchievementState.Locked, null, null, unlockedAt);
        }

        return (definitions.Values.ToArray(), states.Values.ToArray());
    }

    internal static string MapGogLocale(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "en-US";
        var normalized = code.Trim();
        return normalized.Contains('-') ? normalized : normalized.ToLowerInvariant() switch
        {
            "es" => "es-ES",
            "fr" => "fr-FR",
            "de" => "de-DE",
            "it" => "it-IT",
            "pt" => "pt-BR",
            "pl" => "pl-PL",
            "ru" => "ru-RU",
            "ja" => "ja-JP",
            "ko" => "ko-KR",
            "zh" => "zh-CN",
            _ => "en-US"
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

    private static string? Https(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal))
            value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;

    private static AchievementSyncSnapshot UnsupportedSnapshot(string scopeId, string locale, AchievementAccount account, DateTimeOffset now) =>
        new(
            new AchievementCatalogSnapshot("GOG", scopeId, locale, [], IsComplete: true, now, Status: "Unsupported"),
            new AchievementProgressSnapshot("GOG", scopeId, account, [], [], IsComplete: true, Status: "Unsupported", now));

    public void Dispose() => _accessGate.Dispose();
}
