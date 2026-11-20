using LauncherLess.Desktop.Models;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.AccountLibraries;

/// <summary>The session the Ubisoft sign-in page leaves in its storage. It stays in memory only.</summary>
public sealed record UbisoftWebSession(string UserId, string Name, string Ticket, string SessionId, string? RememberMeTicket)
{
    public override string ToString() => $"UbisoftWebSession {{ UserId = {UserId}, Name = {Name} }}";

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
            if (ticket.Length == 0 || session.Length == 0 || user.Length == 0) return null;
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
            return new(user, name.Length > 0 ? name : "Ubisoft", ticket, session, remember.Length > 0 ? remember : null);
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
    internal const string ServiceUrl = "https://public-ubiservices.ubi.com/v1/profiles/me/uplay/graphql";
    internal const string SessionsUrl = "https://public-ubiservices.ubi.com/v3/profiles/sessions";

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

    public async Task<AccountLibrarySnapshot> ReadAsync(UbisoftWebSession session, CancellationToken ct, IProgress<int>? progress = null)
    {
        progress?.Report(0);
        foreach (var application in LibraryApplications)
        {
            try { return Finish(await QueryAsync(application, session.Ticket, session.SessionId, ct), session, progress); }
            catch (AccountLibrarySignInRequiredException) { }
            // A ticket of another Ubisoft application can open a session of this one.
            try
            {
                var exchanged = await CreateSessionAsync(application, "Ubi_v1 t=" + session.Ticket, null, ct);
                return Finish(await QueryAsync(application, exchanged.Ticket, exchanged.SessionId, ct), session, progress);
            }
            catch (AccountLibrarySignInRequiredException) { }
            if (session.RememberMeTicket is { Length: > 0 } remember)
            {
                try
                {
                    var renewed = await CreateSessionAsync(application, "rm_v1 t=" + remember, new { rememberMe = true }, ct);
                    return Finish(await QueryAsync(application, renewed.Ticket, renewed.SessionId, ct), session, progress);
                }
                catch (AccountLibrarySignInRequiredException) { }
            }
        }
        throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
    }

    private static AccountLibrarySnapshot Finish(JsonDocument document, UbisoftWebSession session, IProgress<int>? progress)
    {
        using (document)
        {
            var snapshot = Parse(document.RootElement, session);
            progress?.Report(100);
            return snapshot;
        }
    }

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

    private async Task<(string Ticket, string SessionId)> CreateSessionAsync(string application, string authorization, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SessionsUrl)
        {
            Content = new StringContent(body is null ? "{}" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        AddHeaders(request, application, authorization);
        try
        {
            using var document = await AccountLibraryClient.SendJsonAsync(http, request, ct);
            var ticket = AccountLibraryClient.Text(document.RootElement, "ticket");
            var session = AccountLibraryClient.Text(document.RootElement, "sessionId");
            if (ticket.Length == 0 || session.Length == 0) throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
            return (ticket, session);
        }
        catch (AccountLibraryException error) when (error.Code is "Http400" or "Http401" or "Http403" or "Http409")
        { throw new AccountLibrarySignInRequiredException(SignInRequiredMessage); }
    }

    private static void AddHeaders(HttpRequestMessage request, string application, string authorization)
    {
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.Add("Ubi-AppId", application);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Origin", "https://connect.ubisoft.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://connect.ubisoft.com/");
    }
}
