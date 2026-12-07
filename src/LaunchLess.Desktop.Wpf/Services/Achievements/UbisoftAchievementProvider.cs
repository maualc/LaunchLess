using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services.AccountLibraries;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Achievements;

/// <summary>
/// Reads Ubisoft Connect achievements from UbiServices GraphQL using the saved connect.ubisoft.com web sign-in.
/// Re-issues the web ticket for the Ubisoft Connect desktop application via PUT /v3/profiles/sessions so the browser's
/// saved session stays intact.
/// </summary>
public sealed class UbisoftAchievementProvider(
    Func<CancellationToken, Task<UbisoftWebSession?>> readSession,
    HttpClient http,
    Func<UbisoftWebSession, CancellationToken, Task>? onSessionUpdated = null,
    Func<CancellationToken, Task>? onSessionInvalidated = null) : IAchievementProvider
{
    internal const string ClientAppId = UbisoftAccountClient.DesktopClientApplication;
    internal const string SessionsUrl = UbisoftAccountClient.SessionsUrl;
    internal const string EntitlementsUrl = "https://api-ubiservices.ubi.com/v1/profiles/me/global/ubiconnect/entitlement/api/entitlements";
    internal const string GraphQlUrl = UbisoftAccountClient.ServiceUrl;

    private const string AchievementsQuery = """
        query GetAchievements($spaceId: String!, $productId: Int) {
          game(spaceId: $spaceId) {
            id
            name
            viewer {
              meta {
                id
                achievements(productId: $productId) {
                  totalCount
                  completedCount
                  nodes {
                    id
                    achievementId
                    title
                    description
                    icon
                    viewer { meta { id completionDate isCompleted } }
                  }
                }
              }
            }
          }
        }
        """;

    private sealed record ActiveSession(string UserId, string DisplayName, string Ticket, string SessionId, DateTimeOffset ExpiresAtUtc, string? RememberMeTicket = null);

    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly SemaphoreSlim _entitlementsGate = new(1, 1);
    private ActiveSession? _active;
    private string? _entitlementsUserId;
    private Dictionary<string, IReadOnlyList<long>>? _spaceToProducts;
    private Dictionary<long, string>? _productToSpace;

    public string Provider => "Ubisoft";
    public bool CanHandle(GameCopy copy) => copy.Store == Provider;

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(copy);
        var scopeId = copy.ProviderNamespace ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(scopeId))
            throw new AchievementProviderException(AchievementSyncFailureKind.Association, "La copia de Ubisoft Connect no tiene un identificador válido.");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var session = await GetActiveSessionAsync(forceRefresh: attempt > 0, ct);
                return await ReadWithSessionAsync(copy, scopeId, session, ct);
            }
            catch (AchievementProviderException error) when (error.Kind == AchievementSyncFailureKind.Authentication && attempt == 0)
            {
                _active = null;
                if (onSessionInvalidated is not null)
                    await onSessionInvalidated(ct);
            }
        }
        throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La sesión de Ubisoft Connect ha caducado. Vuelve a conectar Ubisoft Connect.");
    }

    private async Task<ActiveSession> GetActiveSessionAsync(bool forceRefresh, CancellationToken ct)
    {
        await _sessionGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _active is not null && _active.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2))
                return _active;

            UbisoftWebSession? web;
            try { web = await readSession(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ProviderConnectionRequiredException error)
            { throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, error.Message, error); }
            catch (Exception error) when (error is HttpRequestException or IOException)
            { throw new AchievementProviderException(AchievementSyncFailureKind.Network, "No se pudo consultar la sesión de Ubisoft Connect.", error); }
            catch (Exception error)
            { throw new AchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, error.Message, error); }

            if (web is null)
                throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "Conecta Ubisoft Connect desde Conexiones para cargar tus logros.");

            ActiveSession? exchanged = null;
            if (web.IsTicketFresh(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)))
            {
                exchanged = await TryCreateClientSessionAsync(HttpMethod.Put, "ubi_v1 t=" + web.Ticket, web.SessionId, new { rememberMe = false }, web, ct)
                    ?? await TryCreateClientSessionAsync(HttpMethod.Post, "Ubi_v1 t=" + web.Ticket, null, new { }, web, ct);
            }
            if (exchanged is null && web.RememberMeTicket is { Length: > 0 } remember)
            {
                exchanged = await TryCreateClientSessionAsync(HttpMethod.Post, "rm_v1 t=" + remember, null, new { rememberMe = true }, web, ct);
                if (exchanged is not null && onSessionUpdated is not null)
                {
                    await onSessionUpdated(web with
                    {
                        UserId = exchanged.UserId,
                        Name = exchanged.DisplayName,
                        Ticket = exchanged.Ticket,
                        SessionId = exchanged.SessionId,
                        RememberMeTicket = exchanged.RememberMeTicket is { Length: > 0 } rotated ? rotated : remember,
                        ExpiresAtUtc = exchanged.ExpiresAtUtc
                    }, ct);
                }
            }
            exchanged ??= web.HasTicket
                ? new ActiveSession(web.UserId, web.Name, web.Ticket, web.SessionId, web.ExpiresAtUtc ?? DateTimeOffset.UtcNow.AddHours(1), web.RememberMeTicket)
                : throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La sesión de Ubisoft Connect ha caducado. Vuelve a conectar Ubisoft Connect.");

            if (!string.Equals(_entitlementsUserId, exchanged.UserId, StringComparison.OrdinalIgnoreCase))
            {
                _entitlementsUserId = exchanged.UserId;
                _spaceToProducts = null;
                _productToSpace = null;
            }

            _active = exchanged;
            return exchanged;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task<ActiveSession?> TryCreateClientSessionAsync(
        HttpMethod method,
        string authorization,
        string? sessionId,
        object body,
        UbisoftWebSession fallback,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, SessionsUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        AddHeaders(request, authorization, sessionId, locale: null);
        request.Headers.TryAddWithoutValidation("Ubi-RequestedPlatformType", "uplay");
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct);
            var root = document.RootElement;
            var ticket = AccountLibraryClient.Text(root, "ticket").Trim();
            var sid = AccountLibraryClient.Text(root, "sessionId").Trim();
            if (ticket.Length == 0 || sid.Length == 0) return null;
            var userId = FirstNonEmpty(AccountLibraryClient.Text(root, "userId"), AccountLibraryClient.Text(root, "profileId"), fallback.UserId);
            var displayName = FirstNonEmpty(AccountLibraryClient.Text(root, "nameOnPlatform"), fallback.Name, "Ubisoft");
            var remember = AccountLibraryClient.Text(root, "rememberMeTicket").Trim();
            var expires = DateTimeOffset.TryParse(AccountLibraryClient.Text(root, "expiration"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed : DateTimeOffset.UtcNow.AddHours(2);
            return new ActiveSession(userId, displayName, ticket, sid, expires, remember.Length > 0 ? remember : null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<AchievementSyncSnapshot> ReadWithSessionAsync(GameCopy copy, string scopeId, ActiveSession session, CancellationToken ct)
    {
        var locale = LocalizationService.CurrentCode;
        var now = DateTimeOffset.UtcNow;
        var account = new AchievementAccount(Provider, session.UserId, session.DisplayName);

        var (spaceId, candidateProductIds) = await ResolveGameIdentityAsync(copy, session, ct);
        if (string.IsNullOrWhiteSpace(spaceId))
            return UnsupportedSnapshot(scopeId, locale, account, now);

        var ubiLocale = MapUbisoftLocale(locale);
        var localesToTry = string.Equals(ubiLocale, "en-US", StringComparison.OrdinalIgnoreCase)
            ? new[] { "en-US" }
            : new[] { ubiLocale, "en-US" };

        var anyCleanEmpty = false;
        AchievementProviderException? lastProtocolError = null;
        foreach (var queryLocale in localesToTry)
        {
            foreach (var candidateProductId in candidateProductIds)
            {
                try
                {
                    var (definitions, states, found) = await QueryAchievementsAsync(session, spaceId, candidateProductId, queryLocale, ct);
                    if (definitions.Count > 0)
                    {
                        var catalog = new AchievementCatalogSnapshot(Provider, scopeId, locale, definitions, IsComplete: true, now, Status: "Supported");
                        var progress = new AchievementProgressSnapshot(Provider, scopeId, account, states, [], IsComplete: true, Status: "Current", now);
                        return new AchievementSyncSnapshot(catalog, progress);
                    }
                    if (found) anyCleanEmpty = true;
                }
                catch (AchievementProviderException error) when (error.Kind == AchievementSyncFailureKind.Protocol)
                {
                    lastProtocolError ??= error;
                }
            }
            // If every candidate returned clean empty / NOT_FOUND in the preferred locale, only retry en-US
            // if a protocol error occurred or if multiple entitlements might depend on fallback locale.
            if (anyCleanEmpty && lastProtocolError is null && string.Equals(queryLocale, "en-US", StringComparison.OrdinalIgnoreCase))
                break;
        }

        if (!anyCleanEmpty && lastProtocolError is not null)
            throw lastProtocolError;

        return UnsupportedSnapshot(scopeId, locale, account, now);
    }

    private async Task<(IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States, bool CleanResponse)> QueryAchievementsAsync(
        ActiveSession session,
        string spaceId,
        long? productId,
        string ubiLocale,
        CancellationToken ct)
    {
        var variables = productId is { } pid
            ? new Dictionary<string, object?> { ["spaceId"] = spaceId, ["productId"] = pid }
            : new Dictionary<string, object?> { ["spaceId"] = spaceId };

        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { operationName = "GetAchievements", query = AchievementsQuery, variables }),
                Encoding.UTF8, "application/json")
        };
        AddHeaders(request, "ubi_v1 t=" + session.Ticket, session.SessionId, ubiLocale);

        using var document = await SendJsonAsync(request, ct);
        var hasErrors = document.RootElement.TryGetProperty("errors", out var errors)
            && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0;
        if (hasErrors)
        {
            var authError = errors.EnumerateArray().Any(error =>
                error.TryGetProperty("extensions", out var ext)
                && AccountLibraryClient.Text(ext, "code") is "UNAUTHORIZED_APPLICATION" or "INVALID_TICKET" or "UNAUTHENTICATED" or "UNAUTHORIZED" or "MISSING_HEADER");
            if (authError)
                throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La sesión de Ubisoft Connect ha caducado. Vuelve a conectar Ubisoft Connect.");
        }

        // Parse data first so non-fatal partial GraphQL errors do not discard valid achievement nodes.
        var (definitions, states) = ParseAchievements(document.RootElement);
        if (definitions.Count > 0)
            return (definitions, states, true);

        if (hasErrors)
        {
            var allNotFound = errors.EnumerateArray().All(error =>
                error.TryGetProperty("extensions", out var ext)
                && AccountLibraryClient.Text(ext, "code").Equals("NOT_FOUND", StringComparison.OrdinalIgnoreCase));
            if (allNotFound) return ([], [], true);

            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "Ubisoft Connect devolvió un error al consultar los logros.");
        }

        return ([], [], true);
    }

    private async Task<(string? SpaceId, IReadOnlyList<long?> CandidateProductIds)> ResolveGameIdentityAsync(GameCopy copy, ActiveSession session, CancellationToken ct)
    {
        var spaceId = ExtractSpaceId(copy.ExternalId) ?? ExtractSpaceId(copy.CatalogItemId);
        var explicitProductId = ParseProductId(copy.ExternalId) ?? ParseProductId(copy.CatalogItemId);

        await EnsureEntitlementsAsync(session, ct);
        if (spaceId is null && explicitProductId is { } pid && _productToSpace is not null && _productToSpace.TryGetValue(pid, out var resolvedSpace))
            spaceId = resolvedSpace;

        var candidates = new List<long?>();
        if (explicitProductId is { } explicitPid)
            candidates.Add(explicitPid);

        if (spaceId is not null && _spaceToProducts is not null && _spaceToProducts.TryGetValue(spaceId, out var entitledProducts))
        {
            foreach (var entitledPid in entitledProducts)
            {
                if (!candidates.Contains(entitledPid))
                    candidates.Add(entitledPid);
            }
        }

        // Always keep a null productId fallback last: some Ubisoft titles expose achievements by spaceId alone
        // or when an account owns multiple editions/subscriptions for the same spaceId.
        candidates.Add(null);

        return (spaceId, candidates);
    }

    private async Task EnsureEntitlementsAsync(ActiveSession session, CancellationToken ct)
    {
        if (_spaceToProducts is not null && _productToSpace is not null) return;
        await _entitlementsGate.WaitAsync(ct);
        try
        {
            if (_spaceToProducts is not null && _productToSpace is not null) return;
            using var request = new HttpRequestMessage(HttpMethod.Get, EntitlementsUrl);
            AddHeaders(request, "ubi_v1 t=" + session.Ticket, session.SessionId, "en-US");
            using var document = await SendJsonAsync(request, ct);
            var (spaceToProducts, productToSpace) = ParseEntitlements(document.RootElement);
            _spaceToProducts = spaceToProducts;
            _productToSpace = productToSpace;
        }
        catch (AchievementProviderException error) when (error.Kind == AchievementSyncFailureKind.Authentication) { throw; }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or AchievementProviderException)
        {
            // Leave maps null so a later refresh can retry; continue with whatever spaceId/productId the copy already carries.
        }
        finally
        {
            _entitlementsGate.Release();
        }
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication, "La sesión de Ubisoft Connect ha caducado. Vuelve a conectar Ubisoft Connect.");
        if ((int)response.StatusCode == 429)
            throw new AchievementProviderException(AchievementSyncFailureKind.RateLimited, "Ubisoft Connect limitó temporalmente las consultas de logros.");
        if ((int)response.StatusCode >= 500)
            throw new AchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, $"Ubisoft Connect devolvió HTTP {(int)response.StatusCode}.");
        if (!response.IsSuccessStatusCode)
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, $"Ubisoft Connect devolvió HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol, "La respuesta de logros de Ubisoft Connect supera el tamaño previsto.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct);
    }

    private static void AddHeaders(HttpRequestMessage request, string authorization, string? sessionId, string? locale)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", UbisoftAccountClient.BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.Add("Ubi-AppId", ClientAppId);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (!string.IsNullOrWhiteSpace(sessionId)) request.Headers.Add("Ubi-SessionId", sessionId);
        if (!string.IsNullOrWhiteSpace(locale)) request.Headers.TryAddWithoutValidation("Ubi-LocaleCode", locale);
    }

    internal static (Dictionary<string, IReadOnlyList<long>> SpaceToProducts, Dictionary<long, string> ProductToSpace) ParseEntitlements(JsonElement root)
    {
        var rankedBySpace = new Dictionary<string, List<(int Priority, long ProductId)>>(StringComparer.OrdinalIgnoreCase);
        var productToSpace = new Dictionary<long, string>();
        if (!TryGetEntitlementEntries(root, out var entries))
            return (new Dictionary<string, IReadOnlyList<long>>(StringComparer.OrdinalIgnoreCase), productToSpace);

        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var type = ReadTextIgnoreCase(entry, "type");
            if (type.Length > 0 && !type.Equals("game", StringComparison.OrdinalIgnoreCase)) continue;
            var spaceId = ReadTextIgnoreCase(entry, "spaceId").Trim();
            if (spaceId.Length == 0) continue;
            if (!long.TryParse(ReadIdIgnoreCase(entry, "productId"), NumberStyles.None, CultureInfo.InvariantCulture, out var productId) || productId <= 0)
                continue;

            productToSpace.TryAdd(productId, spaceId);

            // Prefer active owned entitlements over expired/disabled/trial/subscription editions when multiple
            // productIds share one spaceId (common across Assassin's Creed editions and Ubisoft+ history).
            var accessLevel = ReadTextIgnoreCase(entry, "accessLevel");
            var availability = ReadTextIgnoreCase(entry, "availability");
            var inactive = availability.Equals("expired", StringComparison.OrdinalIgnoreCase)
                || availability.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                || availability.Equals("revoked", StringComparison.OrdinalIgnoreCase);
            var owned = accessLevel.Length == 0 || accessLevel.Equals("owned", StringComparison.OrdinalIgnoreCase);
            var priority = !inactive && owned ? 0 : !inactive ? 1 : owned ? 2 : 3;

            if (!rankedBySpace.TryGetValue(spaceId, out var list))
                rankedBySpace[spaceId] = list = [];
            list.Add((priority, productId));
        }

        var spaceToProducts = new Dictionary<string, IReadOnlyList<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (spaceId, list) in rankedBySpace)
        {
            spaceToProducts[spaceId] = list
                .OrderBy(item => item.Priority)
                .Select(item => item.ProductId)
                .Distinct()
                .ToArray();
        }
        return (spaceToProducts, productToSpace);
    }

    private static bool TryGetEntitlementEntries(JsonElement root, out JsonElement entries)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            entries = root;
            return true;
        }
        if (root.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(root, "entitlements", out var raw))
        {
            if (raw.ValueKind == JsonValueKind.Array)
            {
                entries = raw;
                return true;
            }
            if (raw.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(raw, "nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                entries = nodes;
                return true;
            }
        }
        entries = default;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string property, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(property, out value)) return true;
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(property, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string ReadTextIgnoreCase(JsonElement obj, string property) =>
        TryGetPropertyIgnoreCase(obj, property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string ReadIdIgnoreCase(JsonElement obj, string property) =>
        TryGetPropertyIgnoreCase(obj, property, out var value)
            ? value.ValueKind == JsonValueKind.Number ? value.GetRawText()
            : value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : ""
            : "";

    internal static (IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States) ParseAchievements(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("game", out var game) || game.ValueKind != JsonValueKind.Object
            || !game.TryGetProperty("viewer", out var viewer) || viewer.ValueKind != JsonValueKind.Object
            || !viewer.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("achievements", out var achievements) || achievements.ValueKind != JsonValueKind.Object
            || !achievements.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return ([], []);

        var definitions = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        var states = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            var id = FirstNonEmpty(AccountLibraryClient.Id(node, "achievementId"), AccountLibraryClient.Id(node, "id"));
            if (id.Length == 0 || id == "0") continue;

            var title = AccountLibraryClient.Text(node, "title").Trim();
            if (title.Length == 0) title = id;
            var description = AccountLibraryClient.Text(node, "description").Trim();
            var icon = Https(AccountLibraryClient.Text(node, "icon"));

            var unlocked = false;
            DateTimeOffset? unlockedAt = null;
            if (node.TryGetProperty("viewer", out var nodeViewer) && nodeViewer.ValueKind == JsonValueKind.Object
                && nodeViewer.TryGetProperty("meta", out var nodeMeta) && nodeMeta.ValueKind == JsonValueKind.Object)
            {
                unlocked = nodeMeta.TryGetProperty("isCompleted", out var completed) && completed.ValueKind == JsonValueKind.True;
                if (unlocked)
                {
                    var rawDate = AccountLibraryClient.Text(nodeMeta, "completionDate").Trim();
                    if (rawDate.Length > 0
                        && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                        && parsed.Year >= 1971)
                    {
                        unlockedAt = parsed;
                    }
                }
            }

            definitions.TryAdd(id, new AchievementDefinition(
                id, SetId: null, title, title, description, description,
                LockedIconUrl: icon, UnlockedIconUrl: icon, IsSecret: false, IsBase: true));
            states[id] = new AchievementPlayerState(id, SetId: null, unlocked ? "Unlocked" : "Locked", null, null, unlockedAt);
        }

        return (definitions.Values.ToArray(), states.Values.ToArray());
    }

    internal static string? ExtractSpaceId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        const string prefix = "uplay-space:";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var spaceId = value[prefix.Length..].Trim();
        return spaceId.Length > 0 ? spaceId : null;
    }

    internal static long? ParseProductId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.StartsWith("uplay:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["uplay:".Length..].Trim();
        return long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed : null;
    }

    internal static string MapUbisoftLocale(string? code)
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
            new AchievementCatalogSnapshot("Ubisoft", scopeId, locale, [], IsComplete: true, now, Status: "Unsupported"),
            new AchievementProgressSnapshot("Ubisoft", scopeId, account, [], [], IsComplete: true, Status: "Unsupported", now));
}
