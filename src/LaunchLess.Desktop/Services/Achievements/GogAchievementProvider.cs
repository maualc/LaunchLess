using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Friends;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Achievements;

/// <summary>
/// Reads GOG Galaxy achievements from gameplay.gog.com using the saved GOG web sign-in.
/// Resolves each game's Galaxy clientId from GOG's content-system build metadata when it differs from the product id.
/// </summary>
public sealed class GogAchievementProvider(
    Func<CancellationToken, Task<GogWebAccess?>> readAccess,
    HttpClient http) : IAchievementProvider
{
    internal const string AchievementsUrlTemplate = "https://gameplay.gog.com/clients/{0}/users/{1}/achievements?locale={2}";
    internal const string BuildsUrlTemplate = "https://content-system.gog.com/products/{0}/os/windows/builds?generation=2";

    private readonly SemaphoreSlim _accessGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string?> _clientIdCache = new(StringComparer.Ordinal);
    private GogWebAccess? _access;

    public string Provider => "GOG";
    public bool CanHandle(GameCopy copy) => copy.Store == Provider;

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(copy);
        var scopeId = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(copy.ExternalId) || string.IsNullOrWhiteSpace(scopeId))
            throw new AchievementProviderException(AchievementSyncFailureKind.Association, "La copia de GOG no tiene un identificador válido.");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var access = await GetAccessAsync(forceRefresh: attempt > 0, ct);
            try
            {
                return await ReadWithAccessAsync(copy, scopeId, access, ct);
            }
            catch (AchievementProviderException error) when (error.Kind == AchievementSyncFailureKind.Authentication && attempt == 0)
            {
                _access = null;
            }
        }
        throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La sesión de GOG ha caducado. Vuelve a conectar GOG.");
    }

    private async Task<GogWebAccess> GetAccessAsync(bool forceRefresh, CancellationToken ct)
    {
        await _accessGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _access is not null && _access.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2))
                return _access;

            GogWebAccess? fresh;
            try { fresh = await readAccess(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ProviderConnectionRequiredException error)
            { throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, error.Message, error); }
            catch (Exception error) when (error is HttpRequestException or IOException)
            { throw new AchievementProviderException(AchievementSyncFailureKind.Network, "No se pudo consultar la sesión de GOG.", error); }
            catch (Exception error)
            { throw new AchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, error.Message, error); }

            if (fresh is null)
                throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "Conecta GOG desde Conexiones para cargar tus logros.");

            _access = fresh;
            return fresh;
        }
        finally
        {
            _accessGate.Release();
        }
    }

    private async Task<AchievementSyncSnapshot> ReadWithAccessAsync(GameCopy copy, string scopeId, GogWebAccess access, CancellationToken ct)
    {
        var locale = LocalizationService.CurrentCode;
        var gogLocale = MapGogLocale(locale);
        var now = DateTimeOffset.UtcNow;
        var account = new AchievementAccount(Provider, access.UserId, "GOG");

        var productId = copy.ExternalId.Trim();
        var (definitions, states) = await FetchAchievementsForClientAsync(productId, access, gogLocale, ct);

        if (definitions.Count == 0)
        {
            var resolvedClientId = await ResolveClientIdAsync(productId, ct);
            if (!string.IsNullOrWhiteSpace(resolvedClientId) && !string.Equals(resolvedClientId, productId, StringComparison.Ordinal))
                (definitions, states) = await FetchAchievementsForClientAsync(resolvedClientId, access, gogLocale, ct);
        }

        if (definitions.Count == 0)
            return UnsupportedSnapshot(scopeId, locale, account, now);

        var catalog = new AchievementCatalogSnapshot(Provider, scopeId, locale, definitions, IsComplete: true, now, Status: "Supported");
        var progress = new AchievementProgressSnapshot(Provider, scopeId, account, states, [], IsComplete: true, Status: "Current", now);
        return new AchievementSyncSnapshot(catalog, progress);
    }

    private async Task<(IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States)> FetchAchievementsForClientAsync(
        string clientId,
        GogWebAccess access,
        string gogLocale,
        CancellationToken ct)
    {
        var url = string.Format(CultureInfo.InvariantCulture, AchievementsUrlTemplate,
            Uri.EscapeDataString(clientId), Uri.EscapeDataString(access.UserId), Uri.EscapeDataString(gogLocale));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Accept-Language", gogLocale);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return ([], []);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La sesión de GOG ha caducado. Vuelve a conectar GOG.");
        if ((int)response.StatusCode == 429)
            throw new AchievementProviderException(AchievementSyncFailureKind.RateLimited, "GOG limitó temporalmente las consultas de logros.");
        if ((int)response.StatusCode >= 500)
            throw new AchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, $"GOG devolvió HTTP {(int)response.StatusCode}.");
        if (!response.IsSuccessStatusCode)
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, $"GOG devolvió HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "La respuesta de logros de GOG supera el tamaño previsto.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct);
        return ParseAchievements(document.RootElement);
    }

    private async Task<string?> ResolveClientIdAsync(string productId, CancellationToken ct)
    {
        if (_clientIdCache.TryGetValue(productId, out var cached)) return cached;

        string? resolved = null;
        try
        {
            var buildsUrl = string.Format(CultureInfo.InvariantCulture, BuildsUrlTemplate, Uri.EscapeDataString(productId));
            using var buildsReq = new HttpRequestMessage(HttpMethod.Get, buildsUrl);
            buildsReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            buildsReq.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));

            using var buildsResp = await http.SendAsync(buildsReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (buildsResp.IsSuccessStatusCode)
            {
                await using var stream = await buildsResp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct);
                if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        var metaLink = AccountLibraryClient.Text(item, "link");
                        if (!Uri.TryCreate(metaLink, UriKind.Absolute, out var metaUri)
                            || metaUri.Scheme != Uri.UriSchemeHttps
                            || !metaUri.Host.EndsWith(".gog.com", StringComparison.OrdinalIgnoreCase))
                            continue;
                        resolved = await ReadClientIdFromBuildMetaAsync(metaUri, ct);
                        if (!string.IsNullOrWhiteSpace(resolved)) break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or IOException)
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
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024) return null;

        var payload = await response.Content.ReadAsByteArrayAsync(ct);
        var json = TryDecodeJsonOrZlib(payload);
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var clientId = AccountLibraryClient.Id(document.RootElement, "clientId").Trim();
        return clientId.Length > 0 ? clientId : null;
    }

    internal static string? TryDecodeJsonOrZlib(byte[] payload)
    {
        if (payload.Length == 0) return null;
        var direct = Encoding.UTF8.GetString(payload).TrimStart();
        if (direct.StartsWith('{')) return direct;

        try
        {
            using var input = new MemoryStream(payload);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            var decoded = Encoding.UTF8.GetString(output.ToArray()).TrimStart();
            return decoded.StartsWith('{') ? decoded : null;
        }
        catch (InvalidDataException) { return null; }
    }

    internal static (IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States) ParseAchievements(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return ([], []);

        var definitions = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        var states = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = FirstNonEmpty(
                AccountLibraryClient.Id(item, "achievement_key"),
                AccountLibraryClient.Id(item, "achievement_id"),
                AccountLibraryClient.Id(item, "id"));
            if (id.Length == 0) continue;

            var name = AccountLibraryClient.Text(item, "name").Trim();
            if (name.Length == 0) name = id;
            var description = AccountLibraryClient.Text(item, "description").Trim();
            var unlockedIcon = Https(FirstNonEmpty(AccountLibraryClient.Text(item, "image_url_unlocked"), AccountLibraryClient.Text(item, "imageUrlUnlocked")));
            var lockedIcon = Https(FirstNonEmpty(AccountLibraryClient.Text(item, "image_url_locked"), AccountLibraryClient.Text(item, "imageUrlLocked")));
            var isSecret = item.TryGetProperty("visible", out var visible) && visible.ValueKind == JsonValueKind.False;

            double? rarity = null;
            if (item.TryGetProperty("rarity", out var rawRarity)
                && ((rawRarity.ValueKind == JsonValueKind.Number && rawRarity.TryGetDouble(out var parsedRarity))
                    || (rawRarity.ValueKind == JsonValueKind.String && double.TryParse(rawRarity.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsedRarity)))
                && parsedRarity is >= 0 and <= 100)
            {
                rarity = parsedRarity;
            }

            DateTimeOffset? unlockedAt = null;
            var rawDate = AccountLibraryClient.Text(item, "date_unlocked").Trim();
            if (rawDate.Length > 0
                && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate)
                && parsedDate.Year >= 1971)
            {
                unlockedAt = parsedDate;
            }
            var unlocked = unlockedAt is not null;

            definitions.TryAdd(id, new AchievementDefinition(
                id, SetId: null, name, name, description, description,
                LockedIconUrl: lockedIcon ?? unlockedIcon, UnlockedIconUrl: unlockedIcon ?? lockedIcon,
                IsSecret: isSecret, IsBase: true, RarityPercent: rarity));
            states[id] = new AchievementPlayerState(id, SetId: null, unlocked ? "Unlocked" : "Locked", null, null, unlockedAt);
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

    private static string? Https(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    private static AchievementSyncSnapshot UnsupportedSnapshot(string scopeId, string locale, AchievementAccount account, DateTimeOffset now) =>
        new(
            new AchievementCatalogSnapshot("GOG", scopeId, locale, [], IsComplete: true, now, Status: "Unsupported"),
            new AchievementProgressSnapshot("GOG", scopeId, account, [], [], IsComplete: true, Status: "Unsupported", now));
}
