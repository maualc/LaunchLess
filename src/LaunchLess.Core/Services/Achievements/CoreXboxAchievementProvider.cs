using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Cross-platform Xbox Live achievement provider (including Gamerscore and global rarity percentage)
/// reading <c>achievements.xboxlive.com</c> using a <see cref="CoreXboxSession"/>.
/// </summary>
public sealed class CoreXboxAchievementProvider(
    Func<CancellationToken, Task<CoreXboxSession?>> readSession,
    HttpClient http,
    Func<CancellationToken, Task>? invalidateSession = null) : ICoreAchievementProvider, IDisposable
{
    internal const string AchievementsUrlTemplate = "https://achievements.xboxlive.com/users/xuid({0})/achievements?titleId={1}&maxItems=1000";

    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private CoreXboxSession? _cachedSession;

    public string Provider => "Xbox";

    public bool CanHandle(GameCopy copy) => string.Equals(copy.Store, Provider, StringComparison.Ordinal);

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        var titleId = ExtractTitleId(copy);
        var scopeId = titleId ?? copy.ExternalId;
        if (string.IsNullOrWhiteSpace(scopeId))
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association, "The Xbox copy does not have a valid title identifier.");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var session = await GetSessionAsync(forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            try
            {
                return await ReadWithSessionAsync(titleId, scopeId, session, ct).ConfigureAwait(false);
            }
            catch (CoreAchievementProviderException error) when (error.Kind == AchievementSyncFailureKind.Authentication && attempt == 0)
            {
                _cachedSession = null;
                if (invalidateSession is not null)
                    await invalidateSession(ct).ConfigureAwait(false);
            }
        }

        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "The Xbox session expired. Reconnect Xbox.");
    }

    private async Task<CoreXboxSession> GetSessionAsync(bool forceRefresh, CancellationToken ct)
    {
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cachedSession is not null && _cachedSession.XstsExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(5))
                return _cachedSession;

            CoreXboxSession? fresh;
            try { fresh = await readSession(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (CoreAchievementProviderException) { throw; }
            catch (UnauthorizedAccessException error)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, error.Message, error);
            }
            catch (Exception error) when (error is HttpRequestException or IOException)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Network, "Could not query the Xbox session.", error);
            }
            catch (Exception error)
            {
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, error.Message, error);
            }

            if (fresh is null)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "Connect Xbox from Connections to load achievements.");

            _cachedSession = fresh;
            return fresh;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task<AchievementSyncSnapshot> ReadWithSessionAsync(string? titleId, string scopeId, CoreXboxSession session, CancellationToken ct)
    {
        var locale = LocalizationService.CurrentCode;
        var now = DateTimeOffset.UtcNow;
        var account = new AchievementAccount(Provider, session.Xuid, string.IsNullOrWhiteSpace(session.Gamertag) ? "Xbox" : session.Gamertag);

        if (string.IsNullOrWhiteSpace(titleId))
            return UnsupportedSnapshot(scopeId, locale, account, now);

        var definitions = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        var states = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        string? continuationToken = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);

        for (var page = 0; page < 10; page++)
        {
            var url = string.Format(
                CultureInfo.InvariantCulture,
                AchievementsUrlTemplate,
                Uri.EscapeDataString(session.Xuid),
                Uri.EscapeDataString(titleId));
            if (!string.IsNullOrWhiteSpace(continuationToken))
                url += "&continuationToken=" + Uri.EscapeDataString(continuationToken);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyXboxHeaders(request, session, contractVersion: "2", locale);

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication, "The Xbox session expired. Reconnect Xbox.");
            if ((int)response.StatusCode == 429)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.RateLimited, "Xbox temporarily rate-limited achievement requests.");
            if (response.StatusCode == HttpStatusCode.NotFound)
                return UnsupportedSnapshot(scopeId, locale, account, now);
            if ((int)response.StatusCode >= 500)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.ServiceUnavailable, $"Xbox returned HTTP {(int)response.StatusCode}.");
            if (!response.IsSuccessStatusCode)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, $"Xbox returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
                throw new CoreAchievementProviderException(AchievementSyncFailureKind.Protocol, "Xbox achievement response exceeds maximum size.");

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct).ConfigureAwait(false);

            var (pageDefs, pageStates, nextToken) = ParseAchievementsPage(document.RootElement);
            foreach (var def in pageDefs) definitions.TryAdd(def.ExternalId, def);
            foreach (var state in pageStates)
            {
                if (!states.TryGetValue(state.ExternalId, out var existing) || (state.State == AchievementState.Unlocked && existing.State != AchievementState.Unlocked))
                    states[state.ExternalId] = state;
            }

            if (string.IsNullOrWhiteSpace(nextToken) || !seenTokens.Add(nextToken))
                break;
            continuationToken = nextToken;
        }

        if (definitions.Count == 0)
            return UnsupportedSnapshot(scopeId, locale, account, now);

        var catalog = new AchievementCatalogSnapshot(Provider, scopeId, locale, definitions.Values.ToArray(), IsComplete: true, now, Status: "Supported");
        var progress = new AchievementProgressSnapshot(Provider, scopeId, account, states.Values.ToArray(), [], IsComplete: true, Status: "Current", now);
        return new AchievementSyncSnapshot(catalog, progress);
    }

    internal static void ApplyXboxHeaders(HttpRequestMessage request, CoreXboxSession session, string contractVersion, string locale)
    {
        request.Headers.TryAddWithoutValidation("Authorization", $"XBL3.0 x={session.UserHash};{session.XstsToken}");
        request.Headers.Add("x-xbl-contract-version", contractVersion);
        request.Headers.Add("x-xbl-client-name", "XboxApp");
        request.Headers.Add("x-xbl-client-type", "UWA");
        request.Headers.Add("x-xbl-client-version", "39.39.22001.0");
        request.Headers.AcceptLanguage.ParseAdd(string.IsNullOrWhiteSpace(locale) ? "en-US" : locale);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Achievements"));
    }

    internal static (IReadOnlyList<AchievementDefinition> Definitions, IReadOnlyList<AchievementPlayerState> States, string? ContinuationToken)
        ParseAchievementsPage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("achievements", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return ([], [], null);
        }

        string? nextToken = null;
        if (root.TryGetProperty("pagingInfo", out var paging) && paging.ValueKind == JsonValueKind.Object)
        {
            var token = ReadText(paging, "continuationToken").Trim();
            if (token.Length > 0) nextToken = token;
        }

        var definitions = new List<AchievementDefinition>();
        var states = new List<AchievementPlayerState>();

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = ReadId(item, "id").Trim();
            if (id.Length == 0) continue;

            var name = ReadText(item, "name").Trim();
            if (name.Length == 0) name = id;
            var description = ReadText(item, "description").Trim();
            var lockedDescription = ReadText(item, "lockedDescription").Trim();
            if (lockedDescription.Length == 0) lockedDescription = description;

            var isSecret = item.TryGetProperty("isSecret", out var secretProp) && secretProp.ValueKind == JsonValueKind.True;
            var progressState = ReadText(item, "progressState").Trim();
            var unlocked = progressState.Equals("Achieved", StringComparison.OrdinalIgnoreCase);

            DateTimeOffset? unlockedAt = null;
            if (unlocked && item.TryGetProperty("progression", out var progression) && progression.ValueKind == JsonValueKind.Object)
            {
                var rawTime = ReadText(progression, "timeUnlocked").Trim();
                if (rawTime.Length > 0
                    && DateTimeOffset.TryParse(rawTime, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                    && parsed.Year >= 2000)
                {
                    unlockedAt = parsed;
                }
            }

            string? iconUrl = null;
            if (item.TryGetProperty("mediaAssets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var assetUrl = ReadText(asset, "url").Trim();
                    if (Uri.TryCreate(assetUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                    {
                        iconUrl = uri.AbsoluteUri;
                        if (ReadText(asset, "type").Equals("Icon", StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
            }

            int? gamerscore = null;
            if (item.TryGetProperty("rewards", out var rewards) && rewards.ValueKind == JsonValueKind.Array)
            {
                foreach (var reward in rewards.EnumerateArray())
                {
                    if (reward.ValueKind != JsonValueKind.Object) continue;
                    if (!ReadText(reward, "type").Equals("Gamerscore", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var rawScore = ReadId(reward, "value").Trim();
                    if (int.TryParse(rawScore, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedScore) && parsedScore >= 0)
                    {
                        gamerscore = parsedScore;
                        break;
                    }
                }
            }

            double? rarityPercent = null;
            if (item.TryGetProperty("rarity", out var rarity) && rarity.ValueKind == JsonValueKind.Object
                && rarity.TryGetProperty("currentPercentage", out var rawPct)
                && rawPct.ValueKind == JsonValueKind.Number
                && rawPct.TryGetDouble(out var pct)
                && pct is >= 0 and <= 100)
            {
                rarityPercent = pct;
            }

            definitions.Add(new AchievementDefinition(
                id,
                SetId: null,
                UnlockedName: name,
                LockedName: isSecret ? string.Empty : name,
                UnlockedDescription: description,
                LockedDescription: lockedDescription,
                LockedIconUrl: iconUrl,
                UnlockedIconUrl: iconUrl,
                IsSecret: isSecret,
                IsBase: true,
                RarityPercent: rarityPercent,
                ScoreValue: gamerscore,
                ScoreUnit: gamerscore is > 0 ? "G" : null));

            states.Add(new AchievementPlayerState(
                id,
                SetId: null,
                State: unlocked ? AchievementState.Unlocked : AchievementState.Locked,
                Progress: null,
                ProgressTarget: null,
                UnlockedAtUtc: unlockedAt));
        }

        return (definitions, states, nextToken);
    }

    internal static string? ExtractTitleId(GameCopy copy)
    {
        foreach (var candidate in new[] { copy.ProviderNamespace, copy.ExternalId })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var clean = candidate.Trim();
            if (clean.StartsWith("xbox:", StringComparison.OrdinalIgnoreCase))
                clean = clean["xbox:".Length..];
            else if (clean.StartsWith("xbox-title:", StringComparison.OrdinalIgnoreCase))
                clean = clean["xbox-title:".Length..];
            if (clean.Length > 0 && clean.All(char.IsAsciiDigit))
                return clean;
        }
        return null;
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
            new AchievementCatalogSnapshot("Xbox", scopeId, locale, [], IsComplete: true, now, Status: "Unsupported"),
            new AchievementProgressSnapshot("Xbox", scopeId, account, [], [], IsComplete: true, Status: "Unsupported", now));

    public void Dispose() => _sessionGate.Dispose();
}
