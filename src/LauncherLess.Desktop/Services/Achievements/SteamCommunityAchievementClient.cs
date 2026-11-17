using HtmlAgilityPack;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Services.Authentication;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Achievements;

/// <summary>
/// Reads progress from the signed-in user's Steam Community page and localized definitions
/// from Steam's public catalog. Community cookies are never sent to the catalog host.
/// </summary>
public sealed class SteamCommunityAchievementClient(HttpClient? httpClient = null)
{
    private static readonly Uri CookieScope = new("https://steamcommunity.com/");
    private const int MaximumPageBytes = 12 * 1024 * 1024;

    public async Task<AchievementSyncSnapshot> GetAchievementSnapshotAsync(
        SteamWebSessionCandidate session, uint appId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.AchievementsAvailable)
            throw new InvalidOperationException("La sesión de Steam no contiene una autorización de Steam Community. Vuelve a conectar Steam desde la página oficial.");
        if (!ulong.TryParse(session.AccountId, NumberStyles.None, CultureInfo.InvariantCulture, out var accountId) || accountId == 0)
            throw new InvalidOperationException("La sesión de Steam no tiene un SteamID válido.");
        if (appId == 0) throw new InvalidOperationException("La copia seleccionada no tiene un AppID de Steam válido.");

        var locale = LocalizationService.CurrentCode;
        var language = LocalizationService.SteamLanguage;
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            UseCookies = true,
            CookieContainer = BuildCookieContainer(session.CommunityCookies)
        };
        var client = httpClient ?? new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        using var ownedClient = httpClient is null ? client : null;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        client.DefaultRequestHeaders.AcceptLanguage.Clear();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(locale);

        var pageUri = new Uri($"https://steamcommunity.com/profiles/{accountId.ToString(CultureInfo.InvariantCulture)}/stats/{appId.ToString(CultureInfo.InvariantCulture)}?tab=achievements&l={language}");
        using var response = await client.GetAsync(pageUri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.RequestMessage?.RequestUri is not { } finalUri || !IsSteamCommunityUri(finalUri))
            throw new InvalidOperationException("Steam redirigió la consulta fuera de Steam Community. No se enviaron cookies a ese destino.");
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ProviderConnectionRequiredException("Steam Community rechazó la sesión. Vuelve a conectar Steam desde la página oficial; los logros guardados se conservan.");
            throw new InvalidOperationException($"Steam Community respondió con el código HTTP {(int)response.StatusCode}. Los logros guardados se conservan.");
        }

        var html = await ReadBoundedAsync(response.Content, MaximumPageBytes, ct);
        var snapshot = ParseAchievementPage(html, session.AccountId, appId, locale);
        try { snapshot = await new SteamAchievementCatalogClient(httpClient).LocalizeAsync(snapshot, appId, locale, ct); }
        catch (Exception error) when (error is not OperationCanceledException) { }
        return await SteamAchievementRarity.EnrichAsync(snapshot, appId, ct);
    }

    private static CookieContainer BuildCookieContainer(IReadOnlyList<SteamCommunityCookie> source)
    {
        var container = new CookieContainer();
        foreach (var item in source)
        {
            if (!SteamCommunityCookie.IsValid(item))
                throw new InvalidOperationException("La sesión de Steam Community contiene una cookie inválida. Vuelve a conectar Steam.");
            try
            {
                container.Add(new Cookie(item.Name, item.Value, item.Path, item.Domain)
                {
                    Secure = item.IsSecure,
                    HttpOnly = item.IsHttpOnly
                });
            }
            catch (Exception exception) when (exception is CookieException or ArgumentException)
            {
                throw new InvalidOperationException("Steam Community no aceptó una cookie de sesión guardada. Vuelve a conectar Steam.");
            }
        }
        if (!container.GetCookies(CookieScope).Cast<Cookie>().Any(cookie =>
                string.Equals(cookie.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("La sesión de Steam Community ha caducado. Vuelve a conectar Steam desde la página oficial.");
        return container;
    }

    private static AchievementSyncSnapshot ParseAchievementPage(string html, string expectedSteamId, uint appId, string locale)
    {
        var htmlDocument = new HtmlDocument();
        htmlDocument.LoadHtml(html);
        var stateNode = htmlDocument.DocumentNode.SelectSingleNode("//script[@id='valve-ssr-data']");
        if (stateNode is null || stateNode.InnerHtml.Length == 0)
            throw new InvalidOperationException("Steam Community no incluyó los datos de logros. La sesión puede haber caducado o Steam puede haber cambiado su página.");

        using var pageState = JsonDocument.Parse(stateNode.InnerHtml);
        var root = pageState.RootElement;
        if (!root.TryGetProperty("UserConfig", out var userConfig)
            || !userConfig.TryGetProperty("logged_in", out var loggedIn) || loggedIn.ValueKind != JsonValueKind.True
            || !string.Equals(ReadScalar(userConfig, "steamid"), expectedSteamId, StringComparison.Ordinal))
            throw new ProviderConnectionRequiredException("Steam Community no autenticó la cuenta conectada. Vuelve a iniciar sesión; no se guardaron datos de otra cuenta.");

        if (!root.TryGetProperty("renderContext", out var renderContext)
            || !renderContext.TryGetProperty("queryData", out var queryData))
            throw new InvalidOperationException("Steam Community cambió el formato de sus datos de logros. Los datos guardados se conservan.");
        using var queries = ParseQueryData(queryData);
        var schema = FindQuery(queries.RootElement, appId, "schema_v2", null);
        var player = FindQuery(queries.RootElement, appId, "user_achievements", expectedSteamId);
        if (schema is null || player is null)
            throw new InvalidOperationException("Steam Community no devolvió el catálogo y el progreso para este juego. Comprueba que el juego tenga logros y vuelve a intentarlo.");

        var definitions = ParseDefinitions(schema.Value, appId, out var schemaComplete, out var internalKeyMap);
        if (!schemaComplete)
            throw new InvalidOperationException("Steam Community devolvió un catálogo incompleto. Los logros guardados se conservan.");

        var scope = appId.ToString(CultureInfo.InvariantCulture);
        var catalogStatus = definitions.Count == 0 ? "Unsupported" : "Supported";
        var catalog = new AchievementCatalogSnapshot("Steam", scope, locale, definitions,
            IsComplete: true, DateTimeOffset.UtcNow, catalogStatus);
        if (definitions.Count == 0)
        {
            return new AchievementSyncSnapshot(catalog,
                new AchievementProgressSnapshot("Steam", scope, new("Steam", expectedSteamId, expectedSteamId),
                    [], [], false, "Unsupported", DateTimeOffset.UtcNow));
        }

        if (!player.Value.TryGetProperty("appid", out var playerAppId) || !TryReadUInt32(playerAppId, out var actualAppId) || actualAppId != appId
            || !string.Equals(ReadScalar(player.Value, "steamid"), expectedSteamId, StringComparison.Ordinal))
            throw new InvalidOperationException("Steam Community devolvió progreso de otra cuenta o de otro juego. No se guardaron esos datos.");

        if (!player.Value.TryGetProperty("schema_hash", out var schemaHash) || !HasNonZeroSchemaHash(schemaHash))
        {
            return new AchievementSyncSnapshot(catalog,
                new AchievementProgressSnapshot("Steam", scope, new("Steam", expectedSteamId, expectedSteamId),
                    [], [], false, "PrivateOrUnavailable", DateTimeOffset.UtcNow));
        }

        var statesByKey = ParsePlayerStates(player.Value, internalKeyMap, out var statesCompatible);
        if (!statesCompatible)
            throw new InvalidOperationException("Steam Community devolvió estados de logros incompatibles. Los datos guardados se conservan.");

        // The Community payload's schema_hash is the server's completeness marker. It includes
        // sparse unlocked maps, so absent entries are locked only when that marker is nonzero.
        var definitionIds = definitions.Select(definition => definition.ExternalId).ToHashSet(StringComparer.Ordinal);
        if (statesByKey.Keys.Any(id => !definitionIds.Contains(id)))
            throw new InvalidOperationException("Steam Community devolvió estados que no coinciden con el catálogo. Los datos guardados se conservan.");
        var knownStates = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        foreach (var definition in definitions)
            knownStates[definition.ExternalId] = statesByKey.TryGetValue(definition.ExternalId, out var state)
                ? state
                : new(definition.ExternalId, null, AchievementState.Locked, null, null, null);
        return new AchievementSyncSnapshot(catalog,
            new AchievementProgressSnapshot("Steam", scope, new("Steam", expectedSteamId, expectedSteamId),
                definitions.Select(definition => knownStates[definition.ExternalId]).ToArray(), [], true, "Current",
                DateTimeOffset.UtcNow, AwardsComplete: true));
    }

    private static List<AchievementDefinition> ParseDefinitions(JsonElement schema, uint appId, out bool complete,
        out Dictionary<string, string> internalKeyMap)
    {
        complete = false;
        internalKeyMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!schema.TryGetProperty("appid", out var appIdValue) || !TryReadUInt32(appIdValue, out var actualAppId) || actualAppId != appId
            || !schema.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<AchievementDefinition>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("achievements", out var achievementList)
                || achievementList.ValueKind != JsonValueKind.Array) return [];
            foreach (var item in achievementList.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return [];
                var id = ReadString(item, "api_name");
                if (id.Length == 0 || !ids.Add(id)) return [];
                var internalKey = ReadScalar(item, "internal_key");
                if (internalKey.Length > 0) internalKeyMap[internalKey] = id;
                var hidden = ReadBoolean(item, "hidden");
                var name = ReadString(item, "name");
                if (name.Length == 0) name = "Logro";
                var description = ReadString(item, "description");
                var achievedIcon = CommunityIcon(appId, ReadString(item, "icon_achieved"));
                var lockedIcon = CommunityIcon(appId, ReadString(item, "icon_unachieved"));
                result.Add(new AchievementDefinition(id, null,
                    hidden ? "Logro secreto" : name, name,
                    hidden ? "Desbloquea este logro para revelar su descripción." : description, description,
                    lockedIcon, achievedIcon, hidden, true));
            }
        }
        complete = true;
        return result;
    }

    private static Dictionary<string, AchievementPlayerState> ParsePlayerStates(JsonElement player,
        IReadOnlyDictionary<string, string> internalKeyMap, out bool compatible)
    {
        compatible = true;
        var result = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        if (!player.TryGetProperty("achievements", out var values)) { compatible = false; return result; }
        if (values.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in values.EnumerateObject())
            {
                var externalId = internalKeyMap.TryGetValue(property.Name, out var apiName) ? apiName : property.Name;
                if (TryReadState(externalId, property.Value, out var state)) result[externalId] = state;
                else compatible = false;
            }
        }
        else if (values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { compatible = false; continue; }
                var id = ReadScalar(item, "api_name");
                if (id.Length == 0)
                {
                    var internalKey = ReadScalar(item, "internal_key");
                    if (internalKeyMap.TryGetValue(internalKey, out var apiName)) id = apiName;
                    else id = internalKey;
                }
                else if (internalKeyMap.TryGetValue(id, out var apiName)) id = apiName;
                if (id.Length == 0) { compatible = false; continue; }
                if (TryReadState(id, item, out var state)) result[id] = state;
                else compatible = false;
            }
        }
        else compatible = false;
        return result;
    }

    private static bool TryReadState(string id, JsonElement value, out AchievementPlayerState state)
    {
        state = default!;
        bool unlocked;
        DateTimeOffset? unlockedAt = null;
        long? progress = null;
        long? target = null;
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (TryReadFlag(value, ["achieved", "unlocked", "completed", "is_achieved", "is_unlocked"], out unlocked))
            {
                var time = ReadInt64(value, "unlock_time", "unlocktime", "unlocked_at", "achieved_at");
                if (unlocked && time > 0) unlockedAt = FromUnix(time);
                progress = ReadNullableInt64(value, "progress", "current_progress", "value");
                target = ReadNullableInt64(value, "max_progress", "progress_target", "target");
            }
            else if (TryReadLong(value, ["unlock_time", "unlocktime", "unlocked_at", "achieved_at"], out var time))
            {
                unlocked = time > 0;
                if (unlocked) unlockedAt = FromUnix(time);
            }
            else return false;
        }
        else if (!TryReadFlagValue(value, out unlocked)) return false;

        state = new AchievementPlayerState(id, null, unlocked ? AchievementState.Unlocked : AchievementState.Locked,
            progress, target, unlockedAt);
        return true;
    }

    private static JsonDocument ParseQueryData(JsonElement queryData)
    {
        var json = queryData.ValueKind switch
        {
            JsonValueKind.String => queryData.GetString(),
            JsonValueKind.Object => queryData.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("Steam Community devolvió una respuesta de logros vacía.");
        return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
    }

    private static JsonElement? FindQuery(JsonElement queryData, uint appId, string queryName, string? steamId)
    {
        if (!queryData.TryGetProperty("queries", out var queries) || queries.ValueKind != JsonValueKind.Array) return null;
        foreach (var query in queries.EnumerateArray())
        {
            if (!query.TryGetProperty("queryKey", out var key) || key.ValueKind != JsonValueKind.Array
                || key.GetArrayLength() < 3) continue;
            var values = key.EnumerateArray().ToArray();
            if (!string.Equals(ReadJsonScalar(values[0]), "achievements", StringComparison.Ordinal)
                || !uint.TryParse(ReadJsonScalar(values[1]), NumberStyles.None, CultureInfo.InvariantCulture, out var queryAppId)
                || queryAppId != appId || !string.Equals(ReadJsonScalar(values[2]), queryName, StringComparison.Ordinal)) continue;
            if (steamId is not null && (values.Length < 4 || !string.Equals(ReadJsonScalar(values[3]), steamId, StringComparison.Ordinal))) continue;
            if (query.TryGetProperty("state", out var state) && state.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object) return data.Clone();
        }
        return null;
    }

    private static string? CommunityIcon(uint appId, string filename)
    {
        if (filename.Length is 0 or > 240 || filename.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
            return null;
        return $"https://cdn.fastly.steamstatic.com/steamcommunity/public/images/apps/{appId.ToString(CultureInfo.InvariantCulture)}/{Uri.EscapeDataString(filename)}";
    }

    private static bool IsSteamCommunityUri(Uri uri) => uri.Scheme == Uri.UriSchemeHttps
        && (uri.IsDefaultPort || uri.Port == 443)
        && (uri.Host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase));

    private static async Task<string> ReadBoundedAsync(HttpContent content, int maximumBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (output.Length + read > maximumBytes)
                throw new InvalidOperationException("Steam Community devolvió una página demasiado grande. Los logros guardados se conservan.");
            output.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(output.ToArray());
    }

    private static bool HasNonZeroSchemaHash(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number > 0
        || value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var textNumber) && textNumber > 0;

    private static bool TryReadFlag(JsonElement value, IReadOnlyList<string> names, out bool result)
    {
        foreach (var name in names)
            if (value.TryGetProperty(name, out var field) && TryReadFlagValue(field, out result)) return true;
        result = false;
        return false;
    }

    private static bool TryReadFlagValue(JsonElement value, out bool result)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            result = value.ValueKind == JsonValueKind.True;
            return true;
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0)
        {
            result = number > 0;
            return true;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (bool.TryParse(text, out result)) return true;
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stringNumber) && stringNumber >= 0)
            {
                result = stringNumber > 0;
                return true;
            }
            if (string.Equals(text, "unlocked", StringComparison.OrdinalIgnoreCase)) { result = true; return true; }
            if (string.Equals(text, "locked", StringComparison.OrdinalIgnoreCase)) { result = false; return true; }
        }
        result = false;
        return false;
    }

    private static bool TryReadLong(JsonElement value, IReadOnlyList<string> names, out long result)
    {
        foreach (var name in names)
            if (value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out result)) return true;
        result = 0;
        return false;
    }

    private static long ReadInt64(JsonElement value, params string[] names) =>
        TryReadLong(value, names, out var result) ? result : 0;

    private static long? ReadNullableInt64(JsonElement value, params string[] names) =>
        TryReadLong(value, names, out var result) ? result : null;

    private static DateTimeOffset? FromUnix(long timestamp)
    {
        if (timestamp <= 0) return null;
        try { return DateTimeOffset.FromUnixTimeSeconds(timestamp); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static string ReadString(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result) && result.ValueKind == JsonValueKind.String
            ? result.GetString() ?? string.Empty
            : string.Empty;

    private static string ReadScalar(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result) ? ReadJsonScalar(result) : string.Empty;

    private static string ReadJsonScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Number => value.GetRawText(),
        _ => string.Empty
    };

    private static bool TryReadUInt32(JsonElement value, out uint result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out result);
    }

    private static bool ReadBoolean(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result) && result.ValueKind == JsonValueKind.True;
}
