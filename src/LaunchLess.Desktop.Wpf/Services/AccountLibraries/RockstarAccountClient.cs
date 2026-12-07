using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Friends;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Reads the PC games associated with a Rockstar Games account using the web session Bearer token
/// of rockstargames.com (SCAPI profile and auth endpoints).
/// </summary>
public sealed class RockstarAccountClient(HttpClient http)
{
    public const string SignInRequiredMessage = "Inicia sesión en Rockstar Games antes de importar.";
    public static readonly Uri LoginUri = RockstarAuthorization.LoginUri;
    public static readonly Uri SessionRefreshUri = new("https://www.rockstargames.com/");
    internal const string ProfileUrl = "https://scapi.rockstargames.com/profile/getprofile";
    internal const string BasicProfileUrl = "https://scapi.rockstargames.com/profile/getbasicprofile";
    internal const string ProfileByNicknameUrlTemplate = "https://scapi.rockstargames.com/profile/getprofile?nickname={0}&maxFriends=3";
    internal const string ProfileByRockstarIdUrlTemplate = "https://scapi.rockstargames.com/profile/getprofile?rockstarId={0}&maxFriends=3";
    internal const string SessionVerifyUrl = "https://scapi.rockstargames.com/friends/getFriendsFiltered?onlineService=sc&nickname=&pageIndex=0&pageSize=1";
    internal const string UserJsonUrl = "https://www.rockstargames.com/auth/get-user.json";

    private static readonly Dictionary<string, (string CanonicalId, string Title)> KnownTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gta5"] = ("gta5", "Grand Theft Auto V"),
        ["gtav"] = ("gta5", "Grand Theft Auto V"),
        ["grandtheftautov"] = ("gta5", "Grand Theft Auto V"),
        ["gta5_gen9"] = ("gta5_gen9", "Grand Theft Auto V Enhanced"),
        ["gtav_gen9"] = ("gta5_gen9", "Grand Theft Auto V Enhanced"),
        ["gtav_enhanced"] = ("gta5_gen9", "Grand Theft Auto V Enhanced"),
        ["gta5enhanced"] = ("gta5_gen9", "Grand Theft Auto V Enhanced"),
        ["rdr2"] = ("rdr2", "Red Dead Redemption 2"),
        ["reddeadredemption2"] = ("rdr2", "Red Dead Redemption 2"),
        ["rdr"] = ("rdr", "Red Dead Redemption"),
        ["rdr1"] = ("rdr", "Red Dead Redemption"),
        ["reddeadredemption"] = ("rdr", "Red Dead Redemption"),
        ["lanoire"] = ("lanoire", "L.A. Noire"),
        ["lanoirevr"] = ("lanoirevr", "L.A. Noire: The VR Case Files"),
        ["mp3"] = ("mp3", "Max Payne 3"),
        ["maxpayne3"] = ("mp3", "Max Payne 3"),
        ["gta4"] = ("gta4", "Grand Theft Auto IV: The Complete Edition"),
        ["gtaiv"] = ("gta4", "Grand Theft Auto IV: The Complete Edition"),
        ["grandtheftautoiv"] = ("gta4", "Grand Theft Auto IV: The Complete Edition"),
        ["gtasa"] = ("gtasa", "Grand Theft Auto: San Andreas"),
        ["sanandreas"] = ("gtasa", "Grand Theft Auto: San Andreas"),
        ["gtavc"] = ("gtavc", "Grand Theft Auto: Vice City"),
        ["vicecity"] = ("gtavc", "Grand Theft Auto: Vice City"),
        ["gta3"] = ("gta3", "Grand Theft Auto III"),
        ["gtaiii"] = ("gta3", "Grand Theft Auto III"),
        ["bully"] = ("bully", "Bully: Scholarship Edition"),
        ["bullyscholarshipedition"] = ("bully", "Bully: Scholarship Edition"),
        ["gta3unreal"] = ("gta3unreal", "Grand Theft Auto III – The Definitive Edition"),
        ["gtaiii_definitive"] = ("gta3unreal", "Grand Theft Auto III – The Definitive Edition"),
        ["gtavcunreal"] = ("gtavcunreal", "Grand Theft Auto: Vice City – The Definitive Edition"),
        ["gtavc_definitive"] = ("gtavcunreal", "Grand Theft Auto: Vice City – The Definitive Edition"),
        ["gtasaunreal"] = ("gtasaunreal", "Grand Theft Auto: San Andreas – The Definitive Edition"),
        ["gtasa_definitive"] = ("gtasaunreal", "Grand Theft Auto: San Andreas – The Definitive Edition")
    };

    private static readonly HashSet<string> ConsoleOnlyPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "ps3", "ps4", "ps5", "playstation", "playstation3", "playstation4", "playstation5", "psn",
        "xbox", "xbox360", "xboxone", "xboxsx", "xboxseriesx", "xboxseriess", "xbl",
        "switch", "nintendoswitch", "stadia", "ios", "android", "mobile"
    };

    public async Task<AccountLibrarySnapshot> ReadAsync(string bearerToken, CancellationToken ct, IProgress<int>? progress = null)
    {
        if (!RockstarAuthorization.IsValidBearerToken(bearerToken))
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);

        var (jwtAccountId, jwtName, expiresAt) = RockstarFriendSource.ParseJwtMetadata(bearerToken);
        if (expiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);

        progress?.Report(10);
        var accountId = jwtAccountId ?? "";
        var displayName = jwtName ?? "";
        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        var verifiedSession = false;

        // 1. Read rockstargames.com/auth/get-user.json best-effort: it uses the active web session to return nickname/id and sometimes games.
        using (var userDoc = await TryGetOptionalJsonAsync(UserJsonUrl, bearerToken, sendAmcHeader: false, throwOnAuthError: false, ct))
        {
            if (userDoc is not null)
            {
                var root = userDoc.RootElement;
                var loggedOut = root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("logged_in", out var loggedIn)
                    && loggedIn.ValueKind == JsonValueKind.False;
                if (!loggedOut)
                {
                    var (userId, userName) = ExtractIdentityFromUserJson(root);
                    if (accountId.Length == 0 && userId.Length > 0) accountId = userId;
                    if (displayName.Length == 0 && userName.Length > 0) displayName = userName;
                    if (userId.Length > 0 || userName.Length > 0) verifiedSession = true;
                    CollectGamesFromUserJson(root, games);
                }
            }
        }

        progress?.Report(35);

        // 2. Try SCAPI profile endpoints in resilient order; bare /profile/getprofile can return HTTP 404 without query parameters.
        var triedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        async Task TryReadScapiProfileAsync(string url)
        {
            if (!triedUrls.Add(url)) return;
            using var doc = await TryGetScapiJsonAsync(url, bearerToken, ct);
            if (doc is null) return;
            var root = doc.RootElement;
            EnsureStatusOk(root);
            verifiedSession = true;
            var (profileId, profileName) = RockstarFriendSource.ParseOwnProfile(root);
            if (profileId.Length > 0) accountId = profileId;
            if (profileName.Length > 0) displayName = profileName;
            CollectGamesFromProfile(root, games);
        }

        if (displayName.Length > 0)
            await TryReadScapiProfileAsync(string.Format(CultureInfo.InvariantCulture, ProfileByNicknameUrlTemplate, Uri.EscapeDataString(displayName)));

        if ((games.Count == 0 || displayName.Length == 0 || accountId.Length == 0) && accountId.Length > 0)
            await TryReadScapiProfileAsync(string.Format(CultureInfo.InvariantCulture, ProfileByRockstarIdUrlTemplate, Uri.EscapeDataString(accountId)));

        if (games.Count == 0 || displayName.Length == 0 || accountId.Length == 0)
            await TryReadScapiProfileAsync(BasicProfileUrl);

        if (games.Count == 0 || displayName.Length == 0 || accountId.Length == 0)
            await TryReadScapiProfileAsync(ProfileUrl);

        // If a profile endpoint just discovered the nickname and we still have no games, query by nickname once.
        if (games.Count == 0 && displayName.Length > 0)
            await TryReadScapiProfileAsync(string.Format(CultureInfo.InvariantCulture, ProfileByNicknameUrlTemplate, Uri.EscapeDataString(displayName)));

        progress?.Report(75);

        // 3. If no profile endpoint confirmed the token (e.g. SCAPI profile endpoints returned 404), verify the BearerToken
        // against the lightweight friends endpoint so revoked tokens still fail with sign-in required while valid sessions connect.
        if (!verifiedSession)
        {
            using var verifyDoc = await TryGetScapiJsonAsync(SessionVerifyUrl, bearerToken, ct);
            if (verifyDoc is not null)
            {
                EnsureStatusOk(verifyDoc.RootElement);
                verifiedSession = true;
            }
        }

        if (!verifiedSession && accountId.Length == 0)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);

        if (accountId.Length == 0) accountId = displayName.Length > 0 ? displayName : "me";
        if (displayName.Length == 0) displayName = "Rockstar Games";

        progress?.Report(100);
        return new("Rockstar", accountId, displayName, games.Values.ToArray());
    }

    public static string LaunchUri(string gameId) => $"rockstar://game/{Uri.EscapeDataString(gameId)}";

    internal static void CollectGamesFromProfile(JsonElement root, Dictionary<string, AccountLibraryGame> games)
    {
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in accounts.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                CollectGameArraysFromContainer(entry, games);
                if (entry.TryGetProperty("rockstarAccount", out var rockstarAccount) && rockstarAccount.ValueKind == JsonValueKind.Object)
                    CollectGameArraysFromContainer(rockstarAccount, games);
            }
        }

        CollectGameArraysFromContainer(root, games);
    }

    internal static void CollectGamesFromUserJson(JsonElement root, Dictionary<string, AccountLibraryGame> games)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        CollectGameArraysFromContainer(root, games);
        if (root.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            CollectGameArraysFromContainer(user, games);
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            CollectGameArraysFromContainer(data, games);
    }

    private static void CollectGameArraysFromContainer(JsonElement container, Dictionary<string, AccountLibraryGame> games)
    {
        foreach (var property in new[] { "gamesOwned", "ownedGames", "games", "titles", "recentGames" })
        {
            if (!container.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in list.EnumerateArray())
            {
                if (MapGameItem(item) is not { } mapped) continue;
                MergeGame(games, mapped);
            }
        }
    }

    internal static AccountLibraryGame? MapGameItem(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var raw = item.GetString()?.Trim() ?? "";
            if (raw.Length == 0) return null;
            var (id, title) = ResolveCanonicalTitle(raw, raw);
            return id.Length == 0 || title.Length == 0 ? null : new AccountLibraryGame(id, title, LaunchUri(id));
        }

        if (item.ValueKind != JsonValueKind.Object) return null;

        if (item.TryGetProperty("isOwned", out var owned) && owned.ValueKind == JsonValueKind.False)
            return null;

        var platform = FirstNonEmpty(
            AccountLibraryClient.Text(item, "platform"),
            AccountLibraryClient.Text(item, "platformName"),
            AccountLibraryClient.Text(item, "platformCode")).Trim();
        if (platform.Length > 0 && IsConsoleOnlyPlatform(platform))
            return null;

        var rawSlug = FirstNonEmpty(
            AccountLibraryClient.Text(item, "name"),
            AccountLibraryClient.Text(item, "slug"),
            AccountLibraryClient.Text(item, "titleCode"),
            AccountLibraryClient.Text(item, "gameCode"),
            AccountLibraryClient.Id(item, "id")).Trim();
        var rawTitle = FirstNonEmpty(
            AccountLibraryClient.Text(item, "title"),
            AccountLibraryClient.Text(item, "displayName"),
            AccountLibraryClient.Text(item, "gameName"),
            AccountLibraryClient.Text(item, "friendlyName"),
            rawSlug).Trim();

        var (canonicalId, displayTitle) = ResolveCanonicalTitle(rawSlug, rawTitle);
        if (canonicalId.Length == 0 || displayTitle.Length == 0) return null;

        DateTimeOffset? lastPlayed = null;
        foreach (var dateProp in new[] { "lastPlayed", "lastPlayedDate", "lastSessionDate", "lastPlayedUtc" })
        {
            var rawDate = AccountLibraryClient.Text(item, dateProp).Trim();
            if (rawDate.Length > 0
                && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                && parsed.Year >= 2000)
            {
                lastPlayed = parsed;
                break;
            }
        }

        long? playtimeSeconds = null;
        if (TryReadPlaytimeSeconds(item, out var seconds))
            playtimeSeconds = seconds;

        var cover = ResolveCoverUrl(FirstNonEmpty(
            AccountLibraryClient.Text(item, "coverUrl"),
            AccountLibraryClient.Text(item, "boxArt"),
            AccountLibraryClient.Text(item, "image")));

        return new AccountLibraryGame(canonicalId, displayTitle, LaunchUri(canonicalId), playtimeSeconds, lastPlayed, cover);
    }

    private static (string CanonicalId, string Title) ResolveCanonicalTitle(string rawSlug, string rawTitle)
    {
        foreach (var candidate in new[] { rawSlug, rawTitle })
        {
            var key = NormalizeTitleKey(candidate);
            if (key.Length > 0 && KnownTitles.TryGetValue(key, out var known))
                return known;
        }

        var slug = NormalizeSlug(rawSlug.Length > 0 ? rawSlug : rawTitle);
        var title = rawTitle.Length > 0 ? rawTitle : rawSlug;
        return (slug, title.Trim());
    }

    private static bool IsConsoleOnlyPlatform(string platform)
    {
        var normalized = NormalizeTitleKey(platform);
        if (normalized.Length == 0) return false;
        if (normalized is "pc" or "pcros" or "windows" or "win" or "win64" or "rgl" or "rockstar" or "steam" or "epic")
            return false;
        return ConsoleOnlyPlatforms.Contains(normalized);
    }

    private static bool TryReadPlaytimeSeconds(JsonElement item, out long seconds)
    {
        seconds = 0;
        foreach (var (prop, multiplier) in new[]
        {
            ("totalPlaytimeSeconds", 1L),
            ("playtimeSeconds", 1L),
            ("playtimeMinutes", 60L),
            ("playtime", 60L)
        })
        {
            if (!item.TryGetProperty(prop, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number)
            {
                if (value.TryGetInt64(out var parsedLong) && parsedLong >= 0 && parsedLong <= long.MaxValue / multiplier)
                {
                    seconds = parsedLong * multiplier;
                    return true;
                }
                if (value.TryGetDouble(out var parsedDouble) && double.IsFinite(parsedDouble) && parsedDouble >= 0)
                {
                    seconds = (long)Math.Floor(parsedDouble * multiplier);
                    return true;
                }
            }
        }
        return false;
    }

    private static void MergeGame(Dictionary<string, AccountLibraryGame> games, AccountLibraryGame incoming)
    {
        if (!games.TryGetValue(incoming.Id, out var existing))
        {
            games[incoming.Id] = incoming;
            return;
        }
        var playtime = incoming.PlaytimeSeconds is { } nextSeconds
            ? (existing.PlaytimeSeconds is { } prevSeconds ? Math.Max(prevSeconds, nextSeconds) : nextSeconds)
            : existing.PlaytimeSeconds;
        var lastPlayed = incoming.LastPlayedAtUtc is { } nextLast
            ? (existing.LastPlayedAtUtc is { } prevLast && prevLast > nextLast ? prevLast : nextLast)
            : existing.LastPlayedAtUtc;
        games[incoming.Id] = existing with
        {
            PlaytimeSeconds = playtime,
            LastPlayedAtUtc = lastPlayed,
            CoverUrl = existing.CoverUrl ?? incoming.CoverUrl
        };
    }

    private static string? ResolveCoverUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith("//", StringComparison.Ordinal)) raw = "https:" + raw;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    private static string NormalizeTitleKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var chars = value.Trim().ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray();
        return new string(chars);
    }

    private static string NormalizeSlug(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var chars = value.Trim().ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')
            .ToArray();
        return new string(chars).Trim('_');
    }

    private static void EnsureStatusOk(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Rockstar Games no devolvió un perfil válido.");
        if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.False)
            throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
    }

    private static (string AccountId, string DisplayName) ExtractIdentityFromUserJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return ("", "");
        var id = "";
        var name = "";
        void ReadContainer(JsonElement container)
        {
            if (container.ValueKind != JsonValueKind.Object) return;
            if (id.Length == 0) id = FirstNonEmpty(AccountLibraryClient.Id(container, "rockstarId"), AccountLibraryClient.Id(container, "id"));
            if (name.Length == 0) name = FirstNonEmpty(AccountLibraryClient.Text(container, "nickname"), AccountLibraryClient.Text(container, "name"), AccountLibraryClient.Text(container, "displayName"));
        }

        ReadContainer(root);
        foreach (var nested in new[] { "user", "data", "account", "rockstarAccount" })
        {
            if (root.TryGetProperty(nested, out var child) && child.ValueKind == JsonValueKind.Object)
                ReadContainer(child);
        }
        return (id, name);
    }

    private Task<JsonDocument?> TryGetScapiJsonAsync(string url, string bearerToken, CancellationToken ct) =>
        TryGetOptionalJsonAsync(url, bearerToken, sendAmcHeader: true, throwOnAuthError: true, ct);

    private async Task<JsonDocument?> TryGetOptionalJsonAsync(string url, string bearerToken, bool sendAmcHeader, bool throwOnAuthError, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        if (sendAmcHeader) request.Headers.TryAddWithoutValidation("X-AMC", "true");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.rockstargames.com/");
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("AccountLibrary"));

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (throwOnAuthError && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Found)
                throw new AccountLibrarySignInRequiredException(SignInRequiredMessage);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength > 8 * 1024 * 1024) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (AccountLibrarySignInRequiredException) { throw; }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
}
