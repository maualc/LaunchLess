using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using HtmlAgilityPack;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Reads Steam achievement progress either from the authenticated Steam Community SSR page (with session cookies)
/// or from Steam Community's public XML stats endpoint (no API key or cookies required for public profiles),
/// then enriches localized strings and global rarity percentages.
/// </summary>
public sealed class CoreSteamCommunityAchievementClient(HttpClient? httpClient = null)
{
    private static readonly Uri CookieScope = new("https://steamcommunity.com/");
    private const int MaximumPageBytes = 12 * 1024 * 1024;
    private static readonly HttpClient PublicHttp = new(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    /// <summary>
    /// Reads achievements from the signed-in user's Steam Community SSR page using stored Community cookies.
    /// </summary>
    public async Task<AchievementSyncSnapshot> GetAchievementSnapshotAsync(
        CoreSteamWebSession session,
        uint appId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.AchievementsAvailable)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                "The Steam web session does not contain Steam Community cookies. Reconnect Steam.");
        if (!ulong.TryParse(session.AccountId, NumberStyles.None, CultureInfo.InvariantCulture, out var accountId) || accountId == 0)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                "The Steam web session does not have a valid SteamID64.");
        if (appId == 0)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "The selected copy does not have a valid Steam AppID.");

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

        var pageUri = new Uri($"https://steamcommunity.com/profiles/{accountId.ToString(CultureInfo.InvariantCulture)}/stats/{appId.ToString(CultureInfo.InvariantCulture)}?tab=achievements&l={language}");
        using var request = new HttpRequestMessage(HttpMethod.Get, pageUri);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        request.Headers.AcceptLanguage.ParseAdd(locale);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is not { } finalUri || !IsSteamCommunityUri(finalUri))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam redirected the request outside Steam Community.");
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new CoreSteamConnectionRequiredException("Steam Community rejected the session. Reconnect Steam.");
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable,
                $"Steam Community responded with HTTP {(int)response.StatusCode}.");
        }

        var html = await ReadBoundedAsync(response.Content, MaximumPageBytes, ct).ConfigureAwait(false);
        var snapshot = ParseAchievementPage(html, session.AccountId, appId, locale);
        try { snapshot = await LocalizeAsync(snapshot, appId, locale, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return await CoreSteamAchievementRarity.EnrichAsync(snapshot, appId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Public Steam Community XML fallback (<c>/profiles/{steamId}/stats/{appId}/achievements/?xml=1</c>).
    /// Works for public profiles even when neither a Steam Web API key nor Community cookies are configured.
    /// </summary>
    public async Task<AchievementSyncSnapshot> GetPublicXmlAchievementSnapshotAsync(
        string steamId,
        uint appId,
        CancellationToken ct = default)
    {
        if (!CoreSteamCredentialStore.IsValidSteamId64(steamId))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                "A valid 17-digit SteamID64 is required to query public Steam Community achievements.");
        if (appId == 0)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "The selected copy does not have a valid Steam AppID.");

        var locale = LocalizationService.CurrentCode;
        var language = LocalizationService.SteamLanguage;
        var xmlUri = new Uri($"https://steamcommunity.com/profiles/{steamId}/stats/{appId.ToString(CultureInfo.InvariantCulture)}/achievements/?xml=1&l={Uri.EscapeDataString(language)}");

        var client = httpClient ?? PublicHttp;
        using var request = new HttpRequestMessage(HttpMethod.Get, xmlUri);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/xml"));

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is not { } finalUri || !IsSteamCommunityUri(finalUri))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam redirected the XML request outside Steam Community.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.RateLimited,
                "Steam Community temporarily rate-limited XML achievement requests.");
        if (!response.IsSuccessStatusCode)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable,
                $"Steam Community XML endpoint responded with HTTP {(int)response.StatusCode}.");

        var xmlText = await ReadBoundedAsync(response.Content, MaximumPageBytes, ct).ConfigureAwait(false);
        var snapshot = ParsePublicXml(xmlText, steamId, appId, locale);
        try { snapshot = await LocalizeAsync(snapshot, appId, locale, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return await CoreSteamAchievementRarity.EnrichAsync(snapshot, appId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads localized achievement titles and descriptions from Steam's public <c>IPlayerService/GetGameAchievements/v1</c>.
    /// </summary>
    public async Task<AchievementSyncSnapshot> LocalizeAsync(
        AchievementSyncSnapshot snapshot,
        uint appId,
        string locale,
        CancellationToken ct = default)
    {
        if (snapshot.Catalog.Definitions.Count == 0)
            return snapshot;

        var language = locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? "spanish" : "english";
        var uri = new Uri($"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?appid={appId.ToString(CultureInfo.InvariantCulture)}&language={language}");
        using var response = await (httpClient ?? PublicHttp).GetAsync(uri, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!json.RootElement.TryGetProperty("response", out var body)
            || !body.TryGetProperty("achievements", out var achievements)
            || achievements.ValueKind != JsonValueKind.Array)
        {
            return snapshot;
        }

        var texts = new Dictionary<string, (string Name, string Description)>(StringComparer.Ordinal);
        foreach (var item in achievements.EnumerateArray())
        {
            var id = ReadString(item, "internal_name");
            var name = ReadString(item, "localized_name");
            if (id.Length == 0 || name.Length == 0)
                continue;
            texts.TryAdd(id, (name, ReadString(item, "localized_desc")));
        }

        if (snapshot.Catalog.Definitions.Any(item => !texts.ContainsKey(item.ExternalId)))
            return snapshot;

        var localizedDefs = snapshot.Catalog.Definitions.Select(item =>
        {
            var text = texts[item.ExternalId];
            return item with
            {
                UnlockedName = text.Name,
                UnlockedDescription = text.Description,
                LockedName = item.IsSecret ? item.LockedName : text.Name,
                LockedDescription = item.IsSecret ? item.LockedDescription : text.Description
            };
        }).ToArray();

        return snapshot with { Catalog = snapshot.Catalog with { Locale = locale, Definitions = localizedDefs } };
    }

    internal static AchievementSyncSnapshot ParsePublicXml(string xml, string expectedSteamId, uint appId, string locale)
    {
        var scope = appId.ToString(CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        var account = new AchievementAccount("Steam", expectedSteamId, expectedSteamId);

        XDocument document;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024
            };
            using var stringReader = new StringReader(xml);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            document = XDocument.Load(xmlReader);
        }
        catch (XmlException ex)
        {
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community returned invalid XML for achievements.", ex);
        }

        var root = document.Root;
        if (root is null)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community returned an empty XML document.");

        var errorText = root.Element("error")?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            var isPrivate = errorText.Contains("private", StringComparison.OrdinalIgnoreCase)
                || errorText.Contains("not public", StringComparison.OrdinalIgnoreCase);
            var isUnsupported = errorText.Contains("no stats", StringComparison.OrdinalIgnoreCase)
                || errorText.Contains("not found", StringComparison.OrdinalIgnoreCase);
            var status = isPrivate ? "Private" : isUnsupported ? "Unsupported" : "PrivateOrUnavailable";
            return new AchievementSyncSnapshot(
                new AchievementCatalogSnapshot("Steam", scope, locale, [], IsComplete: isUnsupported, now, isUnsupported ? "Unsupported" : "Partial"),
                new AchievementProgressSnapshot("Steam", scope, account, [], [], IsComplete: false, status, now));
        }

        var returnedSteamId = root.Element("player")?.Element("steamID64")?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(returnedSteamId) && !string.Equals(returnedSteamId, expectedSteamId, StringComparison.Ordinal))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "Steam Community XML returned achievement progress for a different profile.");

        var privacy = root.Element("privacyState")?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(privacy) && !string.Equals(privacy, "public", StringComparison.OrdinalIgnoreCase))
        {
            return new AchievementSyncSnapshot(
                new AchievementCatalogSnapshot("Steam", scope, locale, [], IsComplete: false, now, "Partial"),
                new AchievementProgressSnapshot("Steam", scope, account, [], [], IsComplete: false, "Private", now));
        }

        var achievementsEl = root.Element("achievements");
        if (achievementsEl is null)
        {
            return new AchievementSyncSnapshot(
                new AchievementCatalogSnapshot("Steam", scope, locale, [], IsComplete: true, now, "Unsupported"),
                new AchievementProgressSnapshot("Steam", scope, account, [], [], IsComplete: false, "Unsupported", now));
        }

        var definitions = new List<AchievementDefinition>();
        var states = new List<AchievementPlayerState>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in achievementsEl.Elements("achievement"))
        {
            var apiName = item.Element("apiname")?.Value?.Trim() ?? "";
            if (apiName.Length == 0 || !seen.Add(apiName))
                continue;

            var name = item.Element("name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                name = apiName;
            var description = item.Element("description")?.Value?.Trim() ?? "";
            var unlockedIcon = SafeHttps(item.Element("iconClosed")?.Value);
            var lockedIcon = SafeHttps(item.Element("iconOpen")?.Value) ?? unlockedIcon;
            var closedAttr = item.Attribute("closed")?.Value?.Trim();
            var isUnlocked = string.Equals(closedAttr, "1", StringComparison.Ordinal)
                || string.Equals(closedAttr, "true", StringComparison.OrdinalIgnoreCase);

            DateTimeOffset? unlockedAt = null;
            var rawTimestamp = item.Element("unlockTimestamp")?.Value?.Trim();
            if (isUnlocked && long.TryParse(rawTimestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix) && unix > 0)
                unlockedAt = FromUnix(unix);

            definitions.Add(new AchievementDefinition(
                apiName,
                null,
                name,
                name,
                description,
                description,
                lockedIcon,
                unlockedIcon ?? lockedIcon,
                IsSecret: false,
                IsBase: true));

            states.Add(new AchievementPlayerState(
                apiName,
                null,
                isUnlocked ? AchievementState.Unlocked : AchievementState.Locked,
                null,
                null,
                unlockedAt));
        }

        var statusCode = definitions.Count == 0 ? "Unsupported" : "Supported";
        var catalog = new AchievementCatalogSnapshot("Steam", scope, locale, definitions, IsComplete: true, now, statusCode);
        var progress = new AchievementProgressSnapshot(
            "Steam",
            scope,
            account,
            states,
            [],
            IsComplete: definitions.Count > 0,
            definitions.Count == 0 ? "Unsupported" : "Current",
            now);

        return new AchievementSyncSnapshot(catalog, progress);
    }

    private static CookieContainer BuildCookieContainer(IReadOnlyList<CoreSteamCommunityCookie> source)
    {
        var container = new CookieContainer();
        foreach (var item in source)
        {
            if (!CoreSteamCommunityCookie.IsValid(item))
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                    "The Steam Community session contains an invalid cookie.");
            try
            {
                container.Add(new Cookie(item.Name, item.Value, item.Path, item.Domain)
                {
                    Secure = item.IsSecure,
                    HttpOnly = item.IsHttpOnly
                });
            }
            catch (Exception ex) when (ex is CookieException or ArgumentException)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                    "Steam Community rejected a saved session cookie.", ex);
            }
        }

        if (!container.GetCookies(CookieScope).Cast<Cookie>().Any(cookie =>
                string.Equals(cookie.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)))
        {
            throw new CoreSteamConnectionRequiredException("The Steam Community session expired. Reconnect Steam.");
        }

        return container;
    }

    private static AchievementSyncSnapshot ParseAchievementPage(string html, string expectedSteamId, uint appId, string locale)
    {
        var htmlDocument = new HtmlDocument();
        htmlDocument.LoadHtml(html);
        var stateNode = htmlDocument.DocumentNode.SelectSingleNode("//script[@id='valve-ssr-data']");
        if (stateNode is null || stateNode.InnerHtml.Length == 0)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community did not include achievement data in the page.");

        using var pageState = JsonDocument.Parse(stateNode.InnerHtml);
        var root = pageState.RootElement;
        if (!root.TryGetProperty("UserConfig", out var userConfig)
            || !userConfig.TryGetProperty("logged_in", out var loggedIn) || loggedIn.ValueKind != JsonValueKind.True
            || !string.Equals(ReadScalar(userConfig, "steamid"), expectedSteamId, StringComparison.Ordinal))
        {
            throw new CoreSteamConnectionRequiredException("Steam Community did not authenticate the connected account.");
        }

        if (!root.TryGetProperty("renderContext", out var renderContext)
            || !renderContext.TryGetProperty("queryData", out var queryData))
        {
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community changed the format of its achievement page.");
        }

        using var queries = ParseQueryData(queryData);
        var schema = FindQuery(queries.RootElement, appId, "schema_v2", null);
        var player = FindQuery(queries.RootElement, appId, "user_achievements", expectedSteamId);
        if (schema is null || player is null)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community did not return both catalog and progress for this game.");

        var definitions = ParseDefinitions(schema.Value, appId, out var schemaComplete, out var internalKeyMap);
        if (!schemaComplete)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community returned an incomplete achievement catalog.");

        var scope = appId.ToString(CultureInfo.InvariantCulture);
        var catalogStatus = definitions.Count == 0 ? "Unsupported" : "Supported";
        var catalog = new AchievementCatalogSnapshot("Steam", scope, locale, definitions, IsComplete: true, DateTimeOffset.UtcNow, catalogStatus);
        if (definitions.Count == 0)
        {
            return new AchievementSyncSnapshot(catalog,
                new AchievementProgressSnapshot("Steam", scope, new("Steam", expectedSteamId, expectedSteamId), [], [], false, "Unsupported", DateTimeOffset.UtcNow));
        }

        if (!player.Value.TryGetProperty("appid", out var playerAppId) || !TryReadUInt32(playerAppId, out var actualAppId) || actualAppId != appId
            || !string.Equals(ReadScalar(player.Value, "steamid"), expectedSteamId, StringComparison.Ordinal))
        {
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "Steam Community returned progress for another account or game.");
        }

        if (!player.Value.TryGetProperty("schema_hash", out var schemaHash) || !HasNonZeroSchemaHash(schemaHash))
        {
            return new AchievementSyncSnapshot(catalog,
                new AchievementProgressSnapshot("Steam", scope, new("Steam", expectedSteamId, expectedSteamId), [], [], false, "PrivateOrUnavailable", DateTimeOffset.UtcNow));
        }

        var statesByKey = ParsePlayerStates(player.Value, internalKeyMap, out var statesCompatible);
        if (!statesCompatible)
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community returned incompatible achievement states.");

        var definitionIds = definitions.Select(d => d.ExternalId).ToHashSet(StringComparer.Ordinal);
        if (statesByKey.Keys.Any(id => !definitionIds.Contains(id)))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                "Steam Community returned states that do not match the catalog.");

        var orderedStates = definitions.Select(d => statesByKey.TryGetValue(d.ExternalId, out var state)
            ? state
            : new AchievementPlayerState(d.ExternalId, null, AchievementState.Locked, null, null, null)).ToArray();

        return new AchievementSyncSnapshot(catalog,
            new AchievementProgressSnapshot("Steam", scope, new("Steam", expectedSteamId, expectedSteamId),
                orderedStates, [], IsComplete: true, "Current", DateTimeOffset.UtcNow, AwardsComplete: true));
    }

    private static List<AchievementDefinition> ParseDefinitions(
        JsonElement schema,
        uint appId,
        out bool complete,
        out Dictionary<string, string> internalKeyMap)
    {
        complete = false;
        internalKeyMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!schema.TryGetProperty("appid", out var appIdValue) || !TryReadUInt32(appIdValue, out var actualAppId) || actualAppId != appId
            || !schema.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<AchievementDefinition>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("achievements", out var achievementList)
                || achievementList.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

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
                result.Add(new AchievementDefinition(
                    id,
                    null,
                    hidden ? "Logro secreto" : name,
                    name,
                    hidden ? "Desbloquea este logro para revelar su descripción." : description,
                    description,
                    lockedIcon,
                    achievedIcon,
                    hidden,
                    true));
            }
        }

        complete = true;
        return result;
    }

    private static Dictionary<string, AchievementPlayerState> ParsePlayerStates(
        JsonElement player,
        IReadOnlyDictionary<string, string> internalKeyMap,
        out bool compatible)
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
                    id = internalKeyMap.TryGetValue(internalKey, out var apiName) ? apiName : internalKey;
                }
                else if (internalKeyMap.TryGetValue(id, out var apiName))
                {
                    id = apiName;
                }

                if (id.Length == 0) { compatible = false; continue; }
                if (TryReadState(id, item, out var state)) result[id] = state;
                else compatible = false;
            }
        }
        else
        {
            compatible = false;
        }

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
            else
            {
                return false;
            }
        }
        else if (!TryReadFlagValue(value, out unlocked))
        {
            return false;
        }

        state = new AchievementPlayerState(id, null, unlocked ? AchievementState.Unlocked : AchievementState.Locked, progress, target, unlockedAt);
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
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, "Steam Community returned an empty achievement payload.");
        return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
    }

    private static JsonElement? FindQuery(JsonElement queryData, uint appId, string queryName, string? steamId)
    {
        if (!queryData.TryGetProperty("queries", out var queries) || queries.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var query in queries.EnumerateArray())
        {
            if (!query.TryGetProperty("queryKey", out var key) || key.ValueKind != JsonValueKind.Array || key.GetArrayLength() < 3)
                continue;
            var values = key.EnumerateArray().ToArray();
            if (!string.Equals(ReadJsonScalar(values[0]), "achievements", StringComparison.Ordinal)
                || !uint.TryParse(ReadJsonScalar(values[1]), NumberStyles.None, CultureInfo.InvariantCulture, out var queryAppId)
                || queryAppId != appId
                || !string.Equals(ReadJsonScalar(values[2]), queryName, StringComparison.Ordinal))
            {
                continue;
            }
            if (steamId is not null && (values.Length < 4 || !string.Equals(ReadJsonScalar(values[3]), steamId, StringComparison.Ordinal)))
                continue;
            if (query.TryGetProperty("state", out var state) && state.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                return data.Clone();
        }
        return null;
    }

    private static string? CommunityIcon(uint appId, string filename)
    {
        if (filename.Length is 0 or > 240 || filename.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            return null;
        return $"https://cdn.fastly.steamstatic.com/steamcommunity/public/images/apps/{appId.ToString(CultureInfo.InvariantCulture)}/{Uri.EscapeDataString(filename)}";
    }

    private static string? SafeHttps(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    private static bool IsSteamCommunityUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && (uri.IsDefaultPort || uri.Port == 443)
        && (uri.Host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase));

    private static async Task<string> ReadBoundedAsync(HttpContent content, int maximumBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > maximumBytes)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol,
                    "Steam Community returned a response exceeding the size limit.");
            output.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static bool HasNonZeroSchemaHash(JsonElement value) =>
        (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number > 0)
        || (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0);

    private static bool TryReadFlag(JsonElement value, IReadOnlyList<string> names, out bool result)
    {
        foreach (var name in names)
        {
            if (value.TryGetProperty(name, out var field) && TryReadFlagValue(field, out result))
                return true;
        }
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
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
            {
                result = parsed > 0;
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
        {
            if (value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out result))
                return true;
        }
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
