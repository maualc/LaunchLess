using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Epic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Epic;

public sealed partial class EpicApiClient
{
    private static readonly Uri StoreGraphQl = new("https://launcher.store.epicgames.com/graphql");

    private const string CatalogQuery = """
        query Achievement($sandboxId: String!, $locale: String!) {
          Achievement { productAchievementsRecordBySandbox(sandboxId: $sandboxId, locale: $locale) {
            sandboxId totalAchievements totalProductXP
            achievementSets { achievementSetId isBase totalAchievements totalXP }
            platinumRarity { percent }
            achievements { achievement { name hidden isBase unlockedDisplayName lockedDisplayName unlockedDescription lockedDescription unlockedIconLink lockedIconLink XP tier { name } rarity { percent } } }
          } }
        }
        """;

    private const string PlayerQuery = """
        query PlayerAchievement($epicAccountId: String!, $sandboxId: String!) {
          PlayerAchievement { playerAchievementGameRecordsBySandbox(epicAccountId: $epicAccountId, sandboxId: $sandboxId) {
            records { totalXP totalUnlocked
              playerAwards { awardType unlockedDateTime achievementSetId }
              playerAchievements { playerAchievement { sandboxId epicAccountId unlocked progress XP unlockDate achievementName isBase achievementSetId } }
            }
          } }
        }
        """;

    public async Task<AchievementSyncSnapshot> GetAchievementSnapshotAsync(EpicSession session, string sandboxId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sandboxId)) throw new EpicApiException(EpicFailure.Protocol, "No se pudo identificar el ámbito de logros de Epic.");
        var locale = LocalizationService.CurrentCode;
        var accountDisplayName = string.IsNullOrWhiteSpace(session.DisplayName) ? session.AccountId : session.DisplayName;
        var catalogRoot = await SendGraphQlAsync(session, CatalogQuery, new { sandboxId, locale }, ct);
        using (catalogRoot)
        {
            var product = Required(catalogRoot.RootElement, "data", "Achievement", "productAchievementsRecordBySandbox");
            if (product.ValueKind == JsonValueKind.Null || Text(product, "sandboxId").Length == 0)
                return new(new AchievementCatalogSnapshot("Epic", sandboxId, locale, [], false, DateTimeOffset.UtcNow, "NotExposed"),
                    new AchievementProgressSnapshot("Epic", sandboxId, new("Epic", session.AccountId, accountDisplayName), [], [], false, "NotExposed", DateTimeOffset.UtcNow));
            if (!string.Equals(Text(product, "sandboxId"), sandboxId, StringComparison.OrdinalIgnoreCase))
                throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió logros de otro producto.");
            if (!product.TryGetProperty("achievements", out var definitionsJson) || definitionsJson.ValueKind != JsonValueKind.Array)
                throw new EpicApiException(EpicFailure.Protocol, "Epic no devolvió el catálogo de logros completo.");

            var definitions = new List<AchievementDefinition>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edge in definitionsJson.EnumerateArray())
            {
                var value = Required(edge, "achievement");
                var id = Text(value, "name");
                if (id.Length == 0 || !keys.Add(id)) throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió identificadores de logro vacíos o repetidos.");
                var tier = value.TryGetProperty("tier", out var tierJson) ? Text(tierJson, "name") : "";
                var rarity = value.TryGetProperty("rarity", out var rarityJson) ? AchievementNumber(rarityJson, "percent") : null;
                definitions.Add(new AchievementDefinition(id, null,
                    Text(value, "lockedDisplayName"), Text(value, "unlockedDisplayName"),
                    Text(value, "lockedDescription"), Text(value, "unlockedDescription"),
                    PublicImage(value, "lockedIconLink"), PublicImage(value, "unlockedIconLink"),
                    Boolean(value, "hidden"), Boolean(value, "isBase"), Integer(value, "XP"),
                    tier.Length == 0 ? null : tier, rarity));
            }
            var expected = Integer(product, "totalAchievements");
            var catalogComplete = expected == definitions.Count;
            var catalog = new AchievementCatalogSnapshot("Epic", sandboxId, locale, definitions,
                catalogComplete, DateTimeOffset.UtcNow, catalogComplete ? "Supported" : "Partial");

            var playerRoot = await SendGraphQlAsync(session, PlayerQuery,
                new { epicAccountId = session.AccountId, sandboxId }, ct);
            using (playerRoot)
            {
                var records = Required(playerRoot.RootElement, "data", "PlayerAchievement", "playerAchievementGameRecordsBySandbox", "records");
                if (records.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                    throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió el progreso de logros en un formato incompatible.");
                if (records.ValueKind == JsonValueKind.Null || records.GetArrayLength() == 0)
                    return new AchievementSyncSnapshot(catalog,
                        new AchievementProgressSnapshot("Epic", sandboxId, new("Epic", session.AccountId, accountDisplayName), [], [], false,
                            catalog.Status == "Unsupported" ? "Unsupported" : "NotExposed", DateTimeOffset.UtcNow));

                var states = new Dictionary<(string Set, string Id), AchievementPlayerState>();
                var awards = new Dictionary<(string Set, string Type), AchievementAward>();
                foreach (var record in records.EnumerateArray())
                {
                    if (record.TryGetProperty("playerAwards", out var awardsJson) && awardsJson.ValueKind == JsonValueKind.Array)
                    foreach (var awardJson in awardsJson.EnumerateArray())
                    {
                        var awardType = Text(awardJson, "awardType");
                        if (awardType.Length == 0) continue;
                        var setId = Text(awardJson, "achievementSetId");
                        awards[(setId, awardType)] = new(setId, awardType, ReadProviderDate(awardJson, "unlockedDateTime"));
                    }

                    if (!record.TryGetProperty("playerAchievements", out var playerList) || playerList.ValueKind == JsonValueKind.Null)
                        continue;
                    if (playerList.ValueKind != JsonValueKind.Array)
                        throw new EpicApiException(EpicFailure.Protocol, "Epic omitió el progreso del jugador para un conjunto de logros.");
                    foreach (var edge in playerList.EnumerateArray())
                    {
                        var player = Required(edge, "playerAchievement");
                        var returnedAccount = Text(player, "epicAccountId");
                        var returnedSandbox = Text(player, "sandboxId");
                        if (returnedAccount.Length > 0 && !string.Equals(returnedAccount, session.AccountId, StringComparison.OrdinalIgnoreCase)
                            || returnedSandbox.Length > 0 && !string.Equals(returnedSandbox, sandboxId, StringComparison.OrdinalIgnoreCase))
                            throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió progreso de otra cuenta o producto.");
                        var id = Text(player, "achievementName");
                        if (id.Length == 0) throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió un logro de jugador sin identidad.");
                        var setId = Text(player, "achievementSetId");
                        var state = new AchievementPlayerState(id, setId, Boolean(player, "unlocked") ? AchievementState.Unlocked : AchievementState.Locked,
                            Integer64(player, "progress"), null, ReadProviderDate(player, "unlockDate"));
                        if (!states.TryAdd((setId, id), state)) throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió progreso repetido para un logro.");
                    }
                }

                // Epic does not include set identity on the catalog definition in this response.
                // It is safe to normalize progress by achievement name only after uniqueness was checked above.
                var normalizedStates = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
                foreach (var state in states.Values)
                    if (!normalizedStates.TryAdd(state.ExternalId, state with { SetId = "" }))
                        throw new EpicApiException(EpicFailure.Protocol, "Epic repitió el identificador de un logro en varios conjuntos.");
                // EGS may return only earned achievements. The authoritative total permits
                // completing the missing locked entries only when the entire earned set is accounted for.
                if (catalogComplete && records.GetArrayLength() > 0
                    && records.EnumerateArray().All(record => Integer(record, "totalUnlocked") is not null)
                    && records.EnumerateArray().Sum(record => (long)Integer(record, "totalUnlocked")!.Value) == normalizedStates.Values.Count(state => state.State == AchievementState.Unlocked)
                    && normalizedStates.Keys.All(keys.Contains))
                    foreach (var definition in definitions)
                        normalizedStates.TryAdd(definition.ExternalId, new(definition.ExternalId, "", AchievementState.Locked, null, null, null));
                var unsupported = catalogComplete && definitions.Count == 0;
                var progressComplete = !unsupported && catalogComplete && definitions.All(definition => normalizedStates.ContainsKey(definition.ExternalId));
                var status = unsupported ? "Unsupported" : progressComplete ? "Current" : "Partial";
                return new AchievementSyncSnapshot(catalog,
                    new AchievementProgressSnapshot("Epic", sandboxId, new("Epic", session.AccountId, accountDisplayName),
                        normalizedStates.Values.ToArray(), awards.Values.ToArray(), progressComplete, status, DateTimeOffset.UtcNow,
                        records.EnumerateArray().All(record => record.TryGetProperty("playerAwards", out var playerAwards) && playerAwards.ValueKind == JsonValueKind.Array)));
            }
        }
    }

    private async Task<JsonDocument> SendGraphQlAsync(EpicSession session, string query, object variables, CancellationToken ct, string? protocolErrorMessage = null)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, StoreGraphQl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            request.Headers.UserAgent.ParseAdd("EpicGamesLauncher/0.7 LaunchLess");
            request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json");
            try
            {
                var json = await SendJsonAsync(request, ct);
                if (json.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                {
                    var errorText = errors.EnumerateArray().Select(error => error.ValueKind == JsonValueKind.Object
                        ? string.Join(" ", Text(error, "message"), error.TryGetProperty("extensions", out var ext) ? Text(ext, "code") : "") : "")
                        .FirstOrDefault(value => value.Length > 0) ?? "";
                    json.Dispose();
                    if (errorText.Contains("auth", StringComparison.OrdinalIgnoreCase)
                        || errorText.Contains("token", StringComparison.OrdinalIgnoreCase)
                        || errorText.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
                        throw new EpicApiException(EpicFailure.Authentication, "La sesión de Epic caducó. Se intentará renovarla antes de sincronizar de nuevo.");
                    AppDiagnosticsLog.Warning("EpicApiClient", $"Epic GraphQL returned error: {errorText}");
                    throw new EpicApiException(EpicFailure.Protocol, protocolErrorMessage ?? "Epic no permitió leer los logros de este producto. Se conservan los datos guardados.");
                }
                return json;
            }
            catch (EpicApiException exception) when (exception.IsTransient && attempt < 2)
            {
                var delay = TimeSpan.FromMilliseconds(_options.RetryBaseDelay.TotalMilliseconds * (attempt + 1));
                await Task.Delay(delay, ct);
            }
        }
        throw new EpicApiException(EpicFailure.Service, "Epic no completó la consulta de logros. Se conservan los datos anteriores.") { IsTransient = true };
    }

    private static JsonElement Required(JsonElement element, params string[] path)
    {
        foreach (var name in path)
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
                throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió una respuesta de logros incompleta. Se conservan los datos guardados.");
        return element;
    }

    private static string? PublicImage(JsonElement value, string property)
    {
        var text = Text(value, property);
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? text : null;
    }

    private static bool Boolean(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field) && field.ValueKind == JsonValueKind.True;
    private static int? Integer(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field) && field.TryGetInt32(out var result) ? result : null;
    private static long? Integer64(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field) && field.TryGetInt64(out var result) ? result : null;
    private static double? AchievementNumber(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field) && field.TryGetDouble(out var result) ? result : null;

    private static DateTimeOffset? ReadProviderDate(JsonElement value, string property)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var field)) return null;
        if (field.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(field.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)) return date;
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var epoch))
            try { return epoch > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(epoch) : DateTimeOffset.FromUnixTimeSeconds(epoch); } catch (ArgumentOutOfRangeException) { return null; }
        return null;
    }
}
