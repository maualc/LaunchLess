using LauncherLess.Desktop.Models;
using System.Globalization;
using System.Net.Http;
using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public sealed partial class SteamWebApiClient(HttpClient? httpClient = null) : IDisposable
{
    private readonly SteamStoreAppSearchService _storeAppSearch = new();
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private readonly bool _ownsClient = httpClient is null;

    public async Task<IReadOnlyList<SteamOwnedGame>> GetOwnedGamesAsync(
        string apiKey,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        var input = JsonSerializer.Serialize(new
        {
            steamid = ulong.Parse(steamId, CultureInfo.InvariantCulture),
            include_appinfo = true,
            include_played_free_games = true
        });
        var uri = BuildUri("IPlayerService", "GetOwnedGames", 1, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["input_json"] = input
        });
        using var document = await GetJsonAsync(uri, cancellationToken);
        return ParseOwnedGames(document, requireCompleteResponse: true);
    }

    public async Task<IReadOnlyList<SteamOwnedGame>> GetOwnedGamesWithAccessTokenAsync(
        string accessToken,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        if (steamId.Length != 17 || !ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId) || numericId == 0)
            throw new InvalidOperationException("Steam devolvió un SteamID64 no válido. Vuelve a iniciar sesión.");
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096
            || accessToken.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
            throw new InvalidOperationException("La sesión web de Steam no tiene un formato válido. Vuelve a conectar Steam.");
        var input = JsonSerializer.Serialize(new
        {
            steamid = ulong.Parse(steamId, CultureInfo.InvariantCulture),
            include_appinfo = true,
            include_played_free_games = true
        });
        var uri = BuildUri("IPlayerService", "GetOwnedGames", 1, new Dictionary<string, string>
        {
            ["access_token"] = accessToken,
            ["input_json"] = input
        });
        using var document = await GetJsonAsync(uri, cancellationToken, webSession: true);
        var owned = ParseOwnedGames(document, requireCompleteResponse: true);
        var games = await IncludeFamilyGamesAsync(owned, accessToken, steamId, cancellationToken);
        return await ApplyParentalSettingsAsync(games, accessToken, steamId, cancellationToken);
    }

    private static IReadOnlyList<SteamOwnedGame> ParseOwnedGames(JsonDocument document, bool requireCompleteResponse)
    {
        if (!document.RootElement.TryGetProperty("response", out var response))
        {
            throw new InvalidOperationException(requireCompleteResponse
                ? "Steam no devolvió una respuesta completa de biblioteca. Revisa la privacidad del perfil y vuelve a conectar Steam."
                : "Steam no devolvió una biblioteca. Comprueba que el perfil permite ver los detalles de los juegos y que la clave API es correcta.");
        }

        if (!response.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Array)
        {
            // Protobuf JSON can omit an empty repeated field, including for family-only accounts.
            if (!response.TryGetProperty("games", out _)
                && response.TryGetProperty("game_count", out var emptyCount)
                && emptyCount.ValueKind == JsonValueKind.Number && emptyCount.TryGetInt32(out var count) && count == 0)
                return [];
            if (requireCompleteResponse)
                throw new InvalidOperationException("Steam devolvió una biblioteca incompleta. Los juegos guardados se conservan; vuelve a conectar Steam más tarde.");
            return [];
        }
        if (requireCompleteResponse
            && (!response.TryGetProperty("game_count", out var gameCount) || !gameCount.TryGetInt32(out var declaredCount)
                || declaredCount < 0 || declaredCount != games.GetArrayLength()))
            throw new InvalidOperationException("Steam devolvió un recuento de biblioteca incompleto. Los datos guardados se conservan; vuelve a conectar Steam más tarde.");

        var result = new List<SteamOwnedGame>();
        foreach (var item in games.EnumerateArray())
        {
            var appId = ReadUInt32(item, "appid");
            var name = ReadString(item, "name");
            if (appId == 0 || string.IsNullOrWhiteSpace(name))
            {
                if (requireCompleteResponse)
                    throw new InvalidOperationException("Steam devolvió un juego incompleto. La biblioteca guardada se conserva; vuelve a conectar Steam más tarde.");
                continue;
            }

            var playtimeMinutes = ReadInt64(item, "playtime_forever");
            if (requireCompleteResponse && (!item.TryGetProperty("playtime_forever", out var playtime)
                || playtime.ValueKind != JsonValueKind.Number || !playtime.TryGetInt64(out playtimeMinutes)
                || playtimeMinutes < 0 || playtimeMinutes > long.MaxValue / 60))
                throw new InvalidOperationException("Steam no devolvió las horas de todos los juegos. La biblioteca guardada se conserva; vuelve a conectar más tarde.");

            var lastPlayedSeconds = ReadInt64(item, "rtime_last_played");
            var iconHash = ReadString(item, "img_icon_url");
            DateTimeOffset? lastPlayed = lastPlayedSeconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(lastPlayedSeconds)
                : null;
            result.Add(new SteamOwnedGame(
                appId,
                name,
                Math.Max(0, playtimeMinutes) * 60,
                lastPlayed,
                string.IsNullOrWhiteSpace(iconHash)
                    ? null
                    : $"https://media.steampowered.com/steamcommunity/public/images/apps/{appId}/{Uri.EscapeDataString(iconHash)}.jpg"));
        }

        return result;
    }

    public async Task<SteamStoreMetadata?> GetStoreMetadataAsync(uint appId, CancellationToken cancellationToken = default)
    {
        if (appId == 0) throw new ArgumentOutOfRangeException(nameof(appId));
        var country = LocalizationService.ProviderRegion.TwoLetterISORegionName;
        var language = StoreLanguage(LocalizationService.ProviderCulture.TwoLetterISOLanguageName);
        var uri = new Uri($"https://store.steampowered.com/api/appdetails?appids={appId.ToString(CultureInfo.InvariantCulture)}&cc={Uri.EscapeDataString(country)}&l={Uri.EscapeDataString(language)}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var document = await GetJsonAsync(uri, timeout.Token);
        var key = appId.ToString(CultureInfo.InvariantCulture);
        if (!document.RootElement.TryGetProperty(key, out var result) || result.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Steam no devolvió la ficha de este juego.");
        if (!result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        if (!string.Equals(ReadString(data, "type"), "game", StringComparison.OrdinalIgnoreCase)) return null;

        var fields = new Dictionary<GameMetadataField, string?>();
        var description = HtmlToPlainText(ReadString(data, "about_the_game"));
        if (description.Length == 0) description = HtmlToPlainText(ReadString(data, "short_description"));
        if (description.Length > 20_000) description = description[..20_000].TrimEnd();
        if (description.Length > 0) fields[GameMetadataField.Description] = description;

        var releaseDate = ReadReleaseDate(data);
        if (releaseDate is not null) fields[GameMetadataField.ReleaseDate] = releaseDate;

        var genres = ReadNameArray(data, "genres", "description");
        if (genres.Length > 0) fields[GameMetadataField.Genres] = string.Join(Environment.NewLine, genres);
        var developers = ReadStringArray(data, "developers");
        if (developers.Length > 0) fields[GameMetadataField.Developers] = string.Join(Environment.NewLine, developers);
        var publishers = ReadStringArray(data, "publishers");
        if (publishers.Length > 0) fields[GameMetadataField.Publishers] = string.Join(Environment.NewLine, publishers);
        if (data.TryGetProperty("metacritic", out var metacritic)
            && metacritic.ValueKind == JsonValueKind.Object
            && metacritic.TryGetProperty("score", out var score)
            && score.TryGetInt32(out var rating)
            && rating is >= 0 and <= 100)
            fields[GameMetadataField.ProviderRating] = rating.ToString(CultureInfo.InvariantCulture);
        var support = ControllerSupport.Unknown;
        if (data.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
        {
            var ids = categories.EnumerateArray().Where(c => c.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number).Select(c => c.GetProperty("id").GetInt32()).ToArray();
            support = ids.Contains(28) ? ControllerSupport.Full : ids.Contains(18) ? ControllerSupport.Partial : ControllerSupport.Unknown;
        }
        return new SteamStoreMetadata(appId, fields, support);
    }

    public Task<uint?> FindExactAppIdByTitleAsync(string title, CancellationToken cancellationToken = default) =>
        _storeAppSearch.FindExactAppIdByTitleAsync(title, cancellationToken);

    private static string? ReadReleaseDate(JsonElement data)
    {
        if (!data.TryGetProperty("release_date", out var release) || release.ValueKind != JsonValueKind.Object) return null;
        var value = ReadString(release, "date").Trim();
        if (value.Length == 0) return null;
        foreach (var culture in new[] { CultureInfo.CurrentUICulture, CultureInfo.GetCultureInfo("en-US"), CultureInfo.InvariantCulture })
            if (DateTime.TryParse(value, culture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
                return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return null;
    }

    private static string[] ReadNameArray(JsonElement data, string property, string nameProperty)
    {
        if (!data.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray().Select(value => ReadString(value, nameProperty)).Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray();
    }

    private static string[] ReadStringArray(JsonElement data, string property)
    {
        if (!data.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString() ?? string.Empty)
            .Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray();
    }

    private static string HtmlToPlainText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, "<(script|style)\\b[^>]*>.*?</\\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        text = Regex.Replace(text, "</?(p|div|br|li|h[1-6]|tr)\\b[^>]*>", Environment.NewLine, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ').Replace("\r", string.Empty);
        text = Regex.Replace(text, "[ \\t]+", " ");
        text = Regex.Replace(text, " *\\n *", Environment.NewLine);
        text = Regex.Replace(text, "\\n{3,}", Environment.NewLine + Environment.NewLine);
        return text.Trim();
    }

    private static string StoreLanguage(string language) => language.ToLowerInvariant() switch
    {
        "es" => "spanish", "fr" => "french", "de" => "german", "it" => "italian", "pt" => "portuguese",
        "ru" => "russian", "ja" => "japanese", "ko" => "koreana", "zh" => "schinese", "pl" => "polish",
        "nl" => "dutch", "sv" => "swedish", "da" => "danish", "fi" => "finnish", "no" => "norwegian",
        "tr" => "turkish", "cs" => "czech", "hu" => "hungarian", "ro" => "romanian", "uk" => "ukrainian",
        _ => "english"
    };

    public async Task<IReadOnlyList<SteamAchievementDefinition>> GetAchievementsAsync(
        string apiKey,
        string steamId,
        uint appId,
        CancellationToken cancellationToken = default)
    {
        var schemaUri = BuildUri("ISteamUserStats", "GetSchemaForGame", 2, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["appid"] = appId.ToString(CultureInfo.InvariantCulture),
            ["l"] = "spanish"
        });
        var playerUri = BuildUri("ISteamUserStats", "GetPlayerAchievements", 1, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["steamid"] = steamId,
            ["appid"] = appId.ToString(CultureInfo.InvariantCulture),
            ["l"] = "spanish"
        });

        using var schemaDocument = await GetJsonAsync(schemaUri, cancellationToken);
        using var playerDocument = await GetJsonAsync(playerUri, cancellationToken);
        if (!schemaDocument.RootElement.TryGetProperty("game", out var game)
            || !game.TryGetProperty("availableGameStats", out var stats)
            || !stats.TryGetProperty("achievements", out var definitions)
            || definitions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        if (!playerDocument.RootElement.TryGetProperty("playerstats", out var playerStats)
            || !playerStats.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True)
        {
            throw new InvalidOperationException("Steam no ha publicado los logros de este juego para el perfil indicado. Comprueba su privacidad y que el juego tenga logros compatibles.");
        }

        var unlocked = new Dictionary<string, (bool IsUnlocked, DateTimeOffset? UnlockedAt)>(StringComparer.Ordinal);
        if (playerStats.TryGetProperty("achievements", out var playerAchievements)
            && playerAchievements.ValueKind == JsonValueKind.Array)
        {
            foreach (var achievement in playerAchievements.EnumerateArray())
            {
                var apiName = ReadString(achievement, "apiname");
                if (apiName.Length == 0)
                {
                    continue;
                }

                var isUnlocked = ReadInt64(achievement, "achieved") == 1;
                var unlockedAt = ReadInt64(achievement, "unlocktime");
                unlocked[apiName] = (isUnlocked, isUnlocked && unlockedAt > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(unlockedAt)
                    : null);
            }
        }

        return definitions.EnumerateArray()
            .Select(definition =>
            {
                var apiName = ReadString(definition, "name");
                var isSecret = ReadInt64(definition, "hidden") == 1;
                var hasPlayerState = unlocked.TryGetValue(apiName, out var playerState);
                var isUnlocked = hasPlayerState && playerState.IsUnlocked;
                var unlockedAt = hasPlayerState ? playerState.UnlockedAt : null;
                var visibleName = isSecret && !isUnlocked
                    ? "Logro secreto"
                    : ReadString(definition, "displayName");
                var description = isSecret && !isUnlocked
                    ? "Desbloquea este logro para revelar su descripción."
                    : ReadString(definition, "description");
                var icon = ReadString(definition, isUnlocked ? "icon" : "icongray");

                return new SteamAchievementDefinition(
                    apiName,
                    visibleName.Length == 0 ? "Logro" : visibleName,
                    description,
                    string.IsNullOrWhiteSpace(icon) ? null : icon,
                    isUnlocked,
                    unlockedAt,
                    isSecret);
            })
            .ToArray();
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CancellationToken cancellationToken, bool allowUnavailablePlayerStats = false, bool webSession = false)
    {
        using var response = await GetResponseWithRetryAsync(uri, cancellationToken);
        // Steam can return HTTP 200 with a failed unified-service result. Never
        // interpret that response as a successfully emptied family library.
        if (response.IsSuccessStatusCode && response.Headers.TryGetValues("X-eresult", out var results)
            && results.FirstOrDefault() is { } result && result != "1")
        {
            if (result is "5" or "15" or "63" or "65")
                throw new ProviderConnectionRequiredException("Steam rechazó la sesión. Vuelve a conectar Steam desde Conexiones.");
            if (result == "84") throw new HttpRequestException("Steam limitó temporalmente las consultas. Vuelve a intentarlo más tarde.", null, HttpStatusCode.TooManyRequests);
            throw new InvalidOperationException("Steam no pudo completar la consulta. Los datos guardados se conservan.");
        }
        if (!response.IsSuccessStatusCode)
        {
            // Steam uses 400/403 for unavailable per-game statistics as well as access failures.
            // Accept only the documented playerstats failure shape, never an HTML key rejection.
            if (allowUnavailablePlayerStats && response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Forbidden)
            {
                try
                {
                    await using var errorStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    var unavailable = await JsonDocument.ParseAsync(errorStream, cancellationToken: cancellationToken);
                    if (unavailable.RootElement.ValueKind == JsonValueKind.Object
                        && unavailable.RootElement.TryGetProperty("playerstats", out var stats)
                        && stats.ValueKind == JsonValueKind.Object
                        && stats.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
                        return unavailable;
                    unavailable.Dispose();
                }
                catch (JsonException) { }
            }
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                if (webSession)
                    throw new ProviderConnectionRequiredException("La sesión web de Steam ha caducado o ya no permite consultar la biblioteca. Vuelve a conectar Steam desde la página oficial.");
                throw new ProviderConnectionRequiredException($"Steam rechazó el acceso (HTTP {(int)response.StatusCode}). Sustituye la clave Web API desde Conexiones y comprueba los permisos del perfil.");
            }
            if (webSession && response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                throw new ProviderConnectionRequiredException("Steam ya no acepta esta sesión web. Vuelve a conectar Steam desde la página oficial; la biblioteca guardada se conserva.");
            throw new HttpRequestException($"Steam respondió con el código HTTP {(int)response.StatusCode}. Vuelve a intentarlo más tarde.", null, response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        try
        {
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Steam devolvió una respuesta que LauncherLess no pudo interpretar.");
        }
    }

    private async Task<HttpResponseMessage> GetResponseWithRetryAsync(Uri uri, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (attempt >= 2 || (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500))
                return response;
            var delay = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } retryAt ? retryAt - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(2 << attempt));
            // Leave long throttles to the persisted queue instead of blocking the connection UI.
            if (delay > TimeSpan.FromSeconds(30)) return response;
            response.Dispose();
            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, ct);
        }
    }

    private static Uri BuildUri(string service, string method, int version, IReadOnlyDictionary<string, string> parameters)
    {
        var query = string.Join("&", parameters.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return new Uri($"https://api.steampowered.com/{service}/{method}/v{version}/?{query}");
    }

    private static string ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long ReadInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result)
            ? result
            : 0;

    private static uint ReadUInt32(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetUInt32(out var result)
            ? result
            : 0;

    public void Dispose()
    {
        _storeAppSearch.Dispose();
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
