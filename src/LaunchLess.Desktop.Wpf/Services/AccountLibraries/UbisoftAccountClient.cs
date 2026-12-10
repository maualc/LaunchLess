using LaunchLess.Desktop.Models;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>The session the Ubisoft sign-in page leaves in its storage.</summary>
public sealed record UbisoftWebSession(
    string UserId,
    string Name,
    string Ticket,
    string SessionId,
    string? RememberMeTicket,
    DateTimeOffset? ExpiresAtUtc = null)
{
    public override string ToString() => $"UbisoftWebSession {{ UserId = {UserId}, Name = {Name} }}";

    public bool HasTicket => !string.IsNullOrWhiteSpace(Ticket) && !string.IsNullOrWhiteSpace(SessionId);

    public bool IsTicketFresh(DateTimeOffset nowUtc, TimeSpan margin) =>
        HasTicket && (ExpiresAtUtc is null || ExpiresAtUtc.Value > nowUtc + margin);

    /// <summary>Reads the sign-in data of connect.ubisoft.com (the JSON its page keeps under a "…loginData" key).</summary>
    public static UbisoftWebSession? Parse(string? loginData, string? rememberMe = null)
    {
        if (string.IsNullOrWhiteSpace(loginData) || loginData.Length > 64 * 1024) return null;
        try
        {
            using var document = JsonDocument.Parse(loginData);
            var root = document.RootElement;
            var ticket = AccountLibraryClient.Text(root, "ticket");
            var session = AccountLibraryClient.Text(root, "sessionId");
            var user = AccountLibraryClient.Text(root, "userId");
            if (user.Length == 0) return null;
            var name = AccountLibraryClient.Text(root, "nameOnPlatform");
            var remember = AccountLibraryClient.Text(root, "rememberMeTicket");
            if (remember.Length == 0 && !string.IsNullOrWhiteSpace(rememberMe) && rememberMe.Length < 16 * 1024)
            {
                try
                {
                    using var stored = JsonDocument.Parse(rememberMe);
                    remember = stored.RootElement.ValueKind == JsonValueKind.String ? stored.RootElement.GetString() ?? ""
                        : AccountLibraryClient.Text(stored.RootElement, "rememberMeTicket");
                }
                catch (JsonException) { remember = rememberMe.Trim('"'); }
            }
            if ((ticket.Length == 0 || session.Length == 0) && remember.Length == 0) return null;
            DateTimeOffset? expiresAtUtc = null;
            var expirationRaw = AccountLibraryClient.Text(root, "expiration");
            if (expirationRaw.Length > 0 && DateTimeOffset.TryParse(expirationRaw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedExpiration))
                expiresAtUtc = parsedExpiration;
            return new(user, name.Length > 0 ? name : "Ubisoft", ticket, session, remember.Length > 0 ? remember : null, expiresAtUtc);
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// Reads the games of a Ubisoft account with the session of its sign-in page. The library service accepts the
/// applications of Ubisoft's own clients; the session is exchanged for one of them when the sign-in page's is refused.
/// </summary>
public sealed class UbisoftAccountClient(HttpClient http)
{
    public const string SignInRequiredMessage = "Inicia sesión en Ubisoft antes de importar.";
    public const string SignInApplication = "b8fde481-327d-4031-85ce-7c10a202a700";
    public static readonly Uri LoginUri = new("https://connect.ubisoft.com/login?appId=" + SignInApplication
        + "&genomeId=fbd6791c-a6c6-4206-a75e-77234080b87b&lang=en-US&nextUrl=https:%2F%2Fconnect.ubisoft.com%2Fready");
    internal static readonly string[] LibraryApplications = ["f68a4bb5-608a-4ff2-8123-be8ef797e0a6", "82b650c0-6cb3-40c0-9f41-25a53b62b206"];
    internal const string DesktopClientApplication = "f68a4bb5-608a-4ff2-8123-be8ef797e0a6";
    internal const string ClubApplication = "314d4fef-e568-454a-ae06-43e3bece12a6";
    internal const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";
    internal const string ServiceUrl = "https://public-ubiservices.ubi.com/v1/profiles/me/uplay/graphql";
    internal const string SessionsUrl = "https://public-ubiservices.ubi.com/v3/profiles/sessions";
    internal const string StatscardUrlTemplate = "https://public-ubiservices.ubi.com/v1/profiles/{0}/statscard?spaceId={1}";
    private static readonly string[] TotalPlaytimeNames = ["playtime", "time played", "play time", "total play time", "total playtime"];

    private const string OwnedGamesQuery = """
        query AllGames {
          viewer {
            id
            ownedGames: games(filterBy: {isOwned: true}) {
              totalCount
              nodes {
                id
                spaceId
                name
                viewer { meta { id ownedPlatformGroups { id name type } } }
              }
            }
          }
        }
        """;

    public async Task<AccountLibrarySnapshot> ReadAsync(
        UbisoftWebSession session,
        CancellationToken ct,
        IProgress<int>? progress = null,
        Func<UbisoftWebSession, CancellationToken, Task>? onSessionUpdated = null)
    {
        progress?.Report(0);
        var current = session;
        var nowUtc = DateTimeOffset.UtcNow;
        var hasUsableTicket = current.IsTicketFresh(nowUtc, TimeSpan.FromMinutes(1));
        foreach (var application in LibraryApplications)
        {
            if (hasUsableTicket)
            {
                try
                {
                    using var document = await QueryAsync(application, current.Ticket, current.SessionId, ct);
                    return await FinishWithStatsAsync(document, current, application, current.Ticket, current.SessionId, ct, progress, onSessionUpdated);
                }
                catch (AccountLibrarySignInRequiredException) { }
                // A ticket of another Ubisoft application can open a session of this one.
                try
                {
                    var exchanged = await CreateSessionAsync(application, "Ubi_v1 t=" + current.Ticket, null, ct);
                    using var document = await QueryAsync(application, exchanged.Ticket, exchanged.SessionId, ct);
                    return await FinishWithStatsAsync(document, current, application, exchanged.Ticket, exchanged.SessionId, ct, progress, onSessionUpdated);
                }
                catch (AccountLibrarySignInRequiredException) { }
            }
            if (current.RememberMeTicket is { Length: > 0 } remember)
            {
                try
                {
                    var renewed = await CreateSessionAsync(application, "rm_v1 t=" + remember, new { rememberMe = true }, ct);
                    current = current with
                    {
                        UserId = renewed.UserId is { Length: > 0 } uid ? uid : current.UserId,
                        Name = renewed.Name is { Length: > 0 } name ? name : current.Name,
                        Ticket = renewed.Ticket,
                        SessionId = renewed.SessionId,
                        RememberMeTicket = renewed.RememberMeTicket is { Length: > 0 } rotated ? rotated : remember,
                        ExpiresAtUtc = renewed.ExpiresAtUtc ?? DateTimeOffset.UtcNow.AddHours(2)
                    };
                    hasUsableTicket = true;
                    if (onSessionUpdated is not null)
                        await onSessionUpdated(current, ct);
                    using var document = await QueryAsync(application, renewed.Ticket, renewed.SessionId, ct);
                    return await FinishWithStatsAsync(document, current, application, renewed.Ticket, renewed.SessionId, ct, progress, onSessionUpdated);
                }
                catch (AccountLibrarySignInRequiredException) { }
            }
        }
        throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
    }

    private async Task<AccountLibrarySnapshot> FinishWithStatsAsync(
        JsonDocument document,
        UbisoftWebSession session,
        string application,
        string ticket,
        string sessionId,
        CancellationToken ct,
        IProgress<int>? progress,
        Func<UbisoftWebSession, CancellationToken, Task>? onSessionUpdated)
    {
        var snapshot = Parse(document.RootElement, session);
        progress?.Report(50);
        var enriched = await EnrichPlaytimeAsync(snapshot, session, application, ticket, sessionId, ct, progress, onSessionUpdated);
        progress?.Report(100);
        return enriched;
    }

    private async Task<AccountLibrarySnapshot> EnrichPlaytimeAsync(
        AccountLibrarySnapshot snapshot,
        UbisoftWebSession webSession,
        string application,
        string ticket,
        string sessionId,
        CancellationToken ct,
        IProgress<int>? progress,
        Func<UbisoftWebSession, CancellationToken, Task>? onSessionUpdated)
    {
        if (snapshot.Games.Count == 0) return snapshot;

        // Build candidate sessions for statscard: prefer a desktop-client ticket re-issued via PUT /v3/profiles/sessions,
        // then the working AllGames session, then the original web sign-in session, and lazily exchange a Club session
        // (the Ubi-AppId used by Ubisoft's stats service) if earlier candidates are rejected with 401/403.
        var candidates = new List<(string App, string Ticket, string SessionId)>();
        if (await TryReissueDesktopSessionAsync(webSession, ct) is { } desktop)
            candidates.Add((DesktopClientApplication, desktop.Ticket, desktop.SessionId));
        if (!candidates.Any(c => c.App == application && c.Ticket == ticket))
            candidates.Add((application, ticket, sessionId));
        if (!candidates.Any(c => c.App == SignInApplication && c.Ticket == webSession.Ticket))
            candidates.Add((SignInApplication, webSession.Ticket, webSession.SessionId));

        using var clubGate = new SemaphoreSlim(1, 1);
        var clubExchanged = false;
        (string App, string Ticket, string SessionId)? clubCandidate = null;
        async Task<(string App, string Ticket, string SessionId)?> GetClubCandidateAsync()
        {
            if (Volatile.Read(ref clubExchanged)) return clubCandidate;
            await clubGate.WaitAsync(ct);
            try
            {
                if (clubExchanged) return clubCandidate;
                clubCandidate = await TryExchangeClubSessionAsync(webSession, onSessionUpdated, ct);
                Volatile.Write(ref clubExchanged, true);
                return clubCandidate;
            }
            finally { clubGate.Release(); }
        }

        var preferredIndex = 0;
        var updated = new AccountLibraryGame[snapshot.Games.Count];
        var completed = 0;
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = snapshot.Games.Select(async (game, index) =>
        {
            updated[index] = game;
            const string prefix = "uplay-space:";
            if (!game.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
            var spaceId = game.Id[prefix.Length..];
            if (spaceId.Length == 0) return;

            await gate.WaitAsync(ct);
            try
            {
                var start = Volatile.Read(ref preferredIndex);
                var succeeded = false;
                for (var offset = 0; offset < candidates.Count; offset++)
                {
                    var idx = (start + offset) % candidates.Count;
                    var candidate = candidates[idx];
                    try
                    {
                        var stats = await ReadStatscardAsync(snapshot.AccountId, spaceId, candidate.App, candidate.Ticket, candidate.SessionId, ct);
                        Volatile.Write(ref preferredIndex, idx);
                        if (stats.PlaytimeSeconds is not null || stats.LastPlayedAtUtc is not null)
                            updated[index] = game with { PlaytimeSeconds = stats.PlaytimeSeconds, LastPlayedAtUtc = stats.LastPlayedAtUtc };
                        succeeded = true;
                        break;
                    }
                    catch (AccountLibraryException error) when (error.Code is "Http401" or "Http403")
                    {
                        // Try next app/session candidate.
                    }
                }
                if (!succeeded && await GetClubCandidateAsync() is { } club)
                {
                    var stats = await ReadStatscardAsync(snapshot.AccountId, spaceId, club.App, club.Ticket, club.SessionId, ct);
                    if (stats.PlaytimeSeconds is not null || stats.LastPlayedAtUtc is not null)
                        updated[index] = game with { PlaytimeSeconds = stats.PlaytimeSeconds, LastPlayedAtUtc = stats.LastPlayedAtUtc };
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or AccountLibraryException)
            {
                // Playtime stats are optional enrichment; games without stats (e.g. HTTP 412) keep their library entry.
            }
            finally
            {
                gate.Release();
                var done = Interlocked.Increment(ref completed);
                progress?.Report(50 + done * 49 / snapshot.Games.Count);
            }
        });
        await Task.WhenAll(tasks);
        return snapshot with { Games = updated };
    }

    private async Task<(string App, string Ticket, string SessionId)?> TryExchangeClubSessionAsync(
        UbisoftWebSession webSession,
        Func<UbisoftWebSession, CancellationToken, Task>? onSessionUpdated,
        CancellationToken ct)
    {
        try
        {
            var exchanged = await CreateSessionAsync(ClubApplication, "Ubi_v1 t=" + webSession.Ticket, null, ct);
            return (ClubApplication, exchanged.Ticket, exchanged.SessionId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or AccountLibraryException) { }

        if (webSession.RememberMeTicket is { Length: > 0 } remember)
        {
            try
            {
                var renewed = await CreateSessionAsync(ClubApplication, "rm_v1 t=" + remember, new { rememberMe = true }, ct);
                if (onSessionUpdated is not null && renewed.RememberMeTicket is { Length: > 0 } rotated)
                {
                    await onSessionUpdated(webSession with
                    {
                        UserId = renewed.UserId is { Length: > 0 } uid ? uid : webSession.UserId,
                        Name = renewed.Name is { Length: > 0 } name ? name : webSession.Name,
                        RememberMeTicket = rotated
                    }, ct);
                }
                return (ClubApplication, renewed.Ticket, renewed.SessionId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or AccountLibraryException) { }
        }
        return null;
    }

    private async Task<(string Ticket, string SessionId)?> TryReissueDesktopSessionAsync(UbisoftWebSession webSession, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, SessionsUrl)
            {
                Content = new StringContent("""{"rememberMe":false}""", Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.Add("Ubi-AppId", DesktopClientApplication);
            request.Headers.TryAddWithoutValidation("Authorization", "ubi_v1 t=" + webSession.Ticket);
            request.Headers.Add("Ubi-SessionId", webSession.SessionId);
            request.Headers.TryAddWithoutValidation("Ubi-RequestedPlatformType", "uplay");
            using var document = await AccountLibraryClient.SendJsonAsync(http, request, ct);
            var ticket = AccountLibraryClient.Text(document.RootElement, "ticket").Trim();
            var sessionId = AccountLibraryClient.Text(document.RootElement, "sessionId").Trim();
            return ticket.Length > 0 && sessionId.Length > 0 ? (ticket, sessionId) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or AccountLibraryException)
        {
            return null;
        }
    }

    private async Task<(long? PlaytimeSeconds, DateTimeOffset? LastPlayedAtUtc)> ReadStatscardAsync(
        string userId,
        string spaceId,
        string application,
        string ticket,
        string sessionId,
        CancellationToken ct)
    {
        var url = string.Format(System.Globalization.CultureInfo.InvariantCulture, StatscardUrlTemplate,
            Uri.EscapeDataString(userId), Uri.EscapeDataString(spaceId));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", "Ubi_v1 t=" + ticket);
        request.Headers.Add("Ubi-AppId", application);
        request.Headers.Add("Ubi-SessionId", sessionId);
        request.Headers.TryAddWithoutValidation("Ubi-RequestedPlatformType", "uplay");
        request.Headers.TryAddWithoutValidation("Ubi-LocaleCode", "en-GB");
        using var document = await AccountLibraryClient.SendJsonAsync(http, request, ct);
        return ParseStatscards(document.RootElement, spaceId);
    }

    /// <summary>Extracts total playtime (seconds) and last played timestamp from Ubisoft statscards.</summary>
    internal static (long? PlaytimeSeconds, DateTimeOffset? LastPlayedAtUtc) ParseStatscards(JsonElement root, string? spaceId = null)
    {
        JsonElement list;
        if (root.ValueKind == JsonValueKind.Array) list = root;
        // Ubisoft's statscard endpoint returns PascalCase "Statscards"; match case-insensitively.
        else if (root.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(root, "statscards", out var cards) && cards.ValueKind == JsonValueKind.Array) list = cards;
        else return (null, null);

        DateTimeOffset? lastPlayed = null;
        var timeStats = new List<(string StatName, string DisplayName, double Value, string Unit)>();
        var fallbackTimeStats = new List<(string StatName, string DisplayName, double Value, string Unit)>();
        foreach (var card in list.EnumerateArray())
        {
            if (card.ValueKind != JsonValueKind.Object) continue;
            var modifiedRaw = TextIgnoreCase(card, "lastModified");
            if (modifiedRaw.Length > 0
                && DateTimeOffset.TryParse(modifiedRaw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var modified)
                && modified.Year >= 2000)
            {
                if (lastPlayed is null || modified > lastPlayed) lastPlayed = modified;
            }
            var format = TextIgnoreCase(card, "format");
            var statName = TextIgnoreCase(card, "statName");
            var displayName = TextIgnoreCase(card, "displayName");
            var unit = TextIgnoreCase(card, "unit");
            // Known Ubisoft stat bug in Champions of Anteria: reports milliseconds under unit "Hours".
            if (string.Equals(spaceId, "4b20d5ee-461e-4d27-8c56-e258577c5ed3", StringComparison.OrdinalIgnoreCase)
                && statName.Equals("TotalDuration", StringComparison.OrdinalIgnoreCase)
                && unit.Equals("Hours", StringComparison.OrdinalIgnoreCase))
                unit = "Miliseconds";

            if (!TryReadDouble(card, "value", out var value) || value < 0) continue;
            if (format.Equals("LongTimespan", StringComparison.OrdinalIgnoreCase)
                || format.Equals("Timespan", StringComparison.OrdinalIgnoreCase))
            {
                timeStats.Add((statName, displayName, value, unit));
            }
            else if (ConvertToSeconds(value, unit) is not null
                && (displayName.Contains("playtime", StringComparison.OrdinalIgnoreCase)
                    || displayName.Contains("time played", StringComparison.OrdinalIgnoreCase)
                    || displayName.Contains("play time", StringComparison.OrdinalIgnoreCase)
                    || statName.Contains("playtime", StringComparison.OrdinalIgnoreCase)
                    || statName.Contains("timeplayed", StringComparison.OrdinalIgnoreCase)))
            {
                fallbackTimeStats.Add((statName, displayName, value, unit));
            }
        }

        if (timeStats.Count == 0) timeStats = fallbackTimeStats;
        if (timeStats.Count == 0) return (null, lastPlayed);

        var selected = SelectPlaytimeCards(timeStats);
        double? totalSeconds = null;
        foreach (var card in selected)
        {
            var seconds = ConvertToSeconds(card.Value, card.Unit);
            if (seconds is null) continue;
            totalSeconds = totalSeconds is null ? seconds : totalSeconds + seconds;
        }

        long? playtimeSeconds = totalSeconds is { } s && !double.IsNaN(s) && !double.IsInfinity(s) && s >= 0
            ? (long)Math.Floor(s) : null;
        return (playtimeSeconds, lastPlayed);
    }

    private static List<(string StatName, string DisplayName, double Value, string Unit)> SelectPlaytimeCards(
        List<(string StatName, string DisplayName, double Value, string Unit)> timeStats)
    {
        if (timeStats.Count <= 1) return timeStats;

        var exact = timeStats.FirstOrDefault(stat => TotalPlaytimeNames.Contains(stat.DisplayName.Trim(), StringComparer.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(exact.DisplayName)) return [exact];

        if (timeStats.Count == 2)
        {
            var n1 = timeStats[0].StatName.ToLowerInvariant();
            var n2 = timeStats[1].StatName.ToLowerInvariant();
            if ((n1.Contains("pvp") && n2.Contains("pve")) || (n1.Contains("pve") && n2.Contains("pvp"))
                || (n1.Contains("solo") && n2.Contains("coop")) || (n1.Contains("coop") && n2.Contains("solo"))
                || (n1.Contains("single") && n2.Contains("multi")) || (n1.Contains("multi") && n2.Contains("single")))
                return timeStats;
        }

        static int Weight((string StatName, string DisplayName, double Value, string Unit) stat)
        {
            var w = 0;
            foreach (var keyword in new[] { "all", "total", "absolute" })
                if (stat.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                    || stat.StatName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    w++;
            return w;
        }

        var maxWeight = timeStats.Max(Weight);
        return timeStats.Where(stat => Weight(stat) == maxWeight).ToList();
    }

    private static double? ConvertToSeconds(double value, string unit) => unit.Trim().ToLowerInvariant() switch
    {
        "seconds" or "second" => value,
        "minutes" or "minute" => value * 60d,
        "hours" or "hour" => value * 3600d,
        "miliseconds" or "milliseconds" or "millisecond" => value / 1000d,
        _ => null
    };

    private static bool TryReadDouble(JsonElement card, string property, out double value)
    {
        value = 0;
        if (!TryGetPropertyIgnoreCase(card, property, out var raw)) return false;
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out value)) return true;
        if (raw.ValueKind == JsonValueKind.String)
        {
            var text = raw.GetString()?.Trim() ?? "";
            if (text.Length == 0) { value = 0; return true; }
            return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
        }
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

    private static string TextIgnoreCase(JsonElement obj, string property) =>
        TryGetPropertyIgnoreCase(obj, property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>The PC games of the answer. An answer listing fewer games than it counts is refused as incomplete.</summary>
    internal static AccountLibrarySnapshot Parse(JsonElement root, UbisoftWebSession session)
    {
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("viewer", out var viewer) || viewer.ValueKind != JsonValueKind.Object
            || !viewer.TryGetProperty("ownedGames", out var owned) || owned.ValueKind != JsonValueKind.Object
            || !owned.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Ubisoft devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        var viewerId = AccountLibraryClient.Id(viewer, "id");
        if (viewerId.Length > 0 && !viewerId.Equals(session.UserId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La sesión de Ubisoft pertenece a otra cuenta. Vuelve a conectar Ubisoft.");
        if (owned.TryGetProperty("totalCount", out var total) && total.TryGetInt32(out var count) && count > nodes.GetArrayLength())
            throw new InvalidOperationException("Ubisoft devolvió una biblioteca incompleta. Los datos guardados se conservan.");
        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes.EnumerateArray())
        {
            var space = AccountLibraryClient.Id(node, "spaceId");
            if (space.Length == 0) space = AccountLibraryClient.Id(node, "id");
            var title = AccountLibraryClient.Text(node, "name").Trim();
            if (space.Length == 0 || title.Length == 0 || !OwnsOnPc(node)) continue;
            games.TryAdd("uplay-space:" + space, new("uplay-space:" + space, title, "uplay://"));
        }
        return new("Ubisoft", session.UserId, session.Name, games.Values.ToArray());
    }

    private static bool OwnsOnPc(JsonElement node)
    {
        if (!node.TryGetProperty("viewer", out var viewer) || viewer.ValueKind != JsonValueKind.Object
            || !viewer.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("ownedPlatformGroups", out var groups)) return false;
        return PlatformTypes(groups).Any(type => type.Equals("PC", StringComparison.OrdinalIgnoreCase));
    }

    // The groups arrive either as a list of platforms or as a list of lists of platforms.
    private static IEnumerable<string> PlatformTypes(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().SelectMany(PlatformTypes),
        JsonValueKind.Object => [AccountLibraryClient.Text(value, "type")],
        _ => []
    };

    private async Task<JsonDocument> QueryAsync(string application, string ticket, string sessionId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ServiceUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { operationName = "AllGames", query = OwnedGamesQuery, variables = new { } }),
                Encoding.UTF8, "application/json")
        };
        AddHeaders(request, application, "Ubi_v1 t=" + ticket);
        request.Headers.Add("Ubi-SessionId", sessionId);
        JsonDocument document;
        try { document = await AccountLibraryClient.SendJsonAsync(http, request, ct); }
        catch (AccountLibraryException error) when (error.Code is "Http401" or "Http403")
        { throw new AccountLibrarySignInRequiredException(SignInRequiredMessage); }
        if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var authentication = errors.EnumerateArray().Any(error => error.TryGetProperty("extensions", out var extensions)
                && AccountLibraryClient.Text(extensions, "code") is "UNAUTHORIZED_APPLICATION" or "INVALID_TICKET" or "UNAUTHENTICATED" or "UNAUTHORIZED" or "MISSING_HEADER");
            document.Dispose();
            if (authentication) throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
            throw new InvalidOperationException("Ubisoft devolvió un error al leer la biblioteca. Los datos guardados se conservan.");
        }
        return document;
    }

    private sealed record IssuedSession(
        string Ticket,
        string SessionId,
        string? RememberMeTicket,
        DateTimeOffset? ExpiresAtUtc,
        string? UserId,
        string? Name);

    private async Task<IssuedSession> CreateSessionAsync(string application, string authorization, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SessionsUrl)
        {
            Content = new StringContent(body is null ? "{}" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        AddHeaders(request, application, authorization);
        try
        {
            using var document = await AccountLibraryClient.SendJsonAsync(http, request, ct);
            var root = document.RootElement;
            var ticket = AccountLibraryClient.Text(root, "ticket");
            var session = AccountLibraryClient.Text(root, "sessionId");
            if (ticket.Length == 0 || session.Length == 0) throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
            var remember = AccountLibraryClient.Text(root, "rememberMeTicket");
            var userId = AccountLibraryClient.Text(root, "userId");
            if (userId.Length == 0) userId = AccountLibraryClient.Text(root, "profileId");
            var name = AccountLibraryClient.Text(root, "nameOnPlatform");
            DateTimeOffset? expiresAtUtc = DateTimeOffset.TryParse(
                AccountLibraryClient.Text(root, "expiration"),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed : null;
            return new IssuedSession(
                ticket,
                session,
                remember.Length > 0 ? remember : null,
                expiresAtUtc,
                userId.Length > 0 ? userId : null,
                name.Length > 0 ? name : null);
        }
        catch (AccountLibraryException error) when (error.Code is "Http400" or "Http401" or "Http403" or "Http409")
        { throw new AccountLibrarySignInRequiredException(SignInRequiredMessage); }
    }

    private static void AddHeaders(HttpRequestMessage request, string application, string authorization)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.Add("Ubi-AppId", application);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Origin", "https://connect.ubisoft.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://connect.ubisoft.com/");
    }
}
