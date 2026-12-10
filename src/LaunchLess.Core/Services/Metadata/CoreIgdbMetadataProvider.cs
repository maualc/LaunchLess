using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;

namespace LaunchLess.Core.Services.Metadata;

public sealed record CoreIgdbSimilarGame(string ExternalId, string Title, string? CoverUrl = null);

public sealed record CoreIgdbRichDetails(
    MetadataCandidate Candidate,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Themes,
    IReadOnlyList<string> ScreenshotUrls,
    IReadOnlyList<MediaCandidate> Trailers,
    IReadOnlyList<CoreIgdbSimilarGame> SimilarGames);

/// <summary>
/// Cross-platform IGDB v4 metadata and promotional media provider (Twitch OAuth client credentials,
/// rate-limited requests, Steam external ID matching, artwork/screenshots/trailers/similar games).
/// </summary>
public sealed partial class CoreIgdbMetadataProvider : IGameMetadataProvider, IGameMediaProvider, IDisposable
{
    private const string AuthEndpoint = "https://id.twitch.tv/oauth2/token";
    private const string GamesEndpoint = "https://api.igdb.com/v4/games";
    private const string GameVideosEndpoint = "https://api.igdb.com/v4/game_videos";
    private const string ExternalGamesEndpoint = "https://api.igdb.com/v4/external_games";
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan MaxAutomaticRetryAfter = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private static readonly CoreHttpRequestScheduler Scheduler = new(2, TimeSpan.FromMilliseconds(340));

    private static readonly string SearchFields =
        "fields id,name,version_title,game_type,summary,storyline,first_release_date,rating,total_rating,aggregated_rating," +
        "platforms.name,platforms.abbreviation,platforms.alternative_name,genres.name,themes.name,alternative_names.name," +
        "involved_companies.developer,involved_companies.publisher,involved_companies.company.name," +
        "cover.image_id,artworks.image_id,screenshots.image_id," +
        "version_parent.summary,version_parent.storyline,version_parent.first_release_date,version_parent.rating,version_parent.total_rating,version_parent.aggregated_rating," +
        "version_parent.genres.name,version_parent.themes.name," +
        "version_parent.involved_companies.developer,version_parent.involved_companies.publisher,version_parent.involved_companies.company.name," +
        "version_parent.cover.image_id,version_parent.artworks.image_id,version_parent.screenshots.image_id;";

    private static readonly string RichFields =
        "fields id,name,version_title,game_type,summary,storyline,first_release_date,rating,total_rating,aggregated_rating," +
        "platforms.name,platforms.abbreviation,platforms.alternative_name,genres.name,themes.name,alternative_names.name," +
        "involved_companies.developer,involved_companies.publisher,involved_companies.company.name," +
        "cover.image_id,artworks.image_id,screenshots.image_id,videos.name,videos.video_id," +
        "similar_games.id,similar_games.name,similar_games.cover.image_id," +
        "version_parent.summary,version_parent.storyline,version_parent.first_release_date,version_parent.rating,version_parent.total_rating,version_parent.aggregated_rating," +
        "version_parent.genres.name,version_parent.themes.name," +
        "version_parent.involved_companies.developer,version_parent.involved_companies.publisher,version_parent.involved_companies.company.name," +
        "version_parent.cover.image_id,version_parent.artworks.image_id,version_parent.screenshots.image_id;";

    private static readonly HashSet<string> NonPlatformFilterLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "equipo", "este equipo", "emulador", "steam", "epic", "epic games", "gog",
        "amazon", "amazon games", "ea", "ea app", "ubisoft", "ubisoft connect",
        "battlenet", "battle.net", "rockstar", "rockstar games", "itch", "itch.io",
        "otro", "other", "desconocida", "unknown", "all", "todos"
    };

    private static readonly string[][] PlatformAliasGroups =
    [
        ["windows", "pc", "pc (microsoft windows)", "microsoft windows", "win", "win32", "win64", "dos", "ms-dos"],
        ["mac", "macos", "os x", "mac os"],
        ["linux", "steamos"],
        ["nes", "nintendo entertainment system", "famicom", "family computer"],
        ["snes", "super nintendo", "super nintendo entertainment system", "super famicom", "sfc"],
        ["n64", "nintendo 64"],
        ["gb", "game boy", "gameboy"],
        ["gbc", "game boy color", "gameboy color"],
        ["gba", "game boy advance", "gameboy advance"],
        ["nds", "ds", "nintendo ds", "nintendo dsi"],
        ["3ds", "n3ds", "nintendo 3ds", "new nintendo 3ds"],
        ["gamecube", "gc", "ngc", "nintendo gamecube"],
        ["wii", "nintendo wii"],
        ["wii u", "wiiu", "nintendo wii u"],
        ["switch", "ns", "nintendo switch"],
        ["ps1", "psx", "ps", "playstation", "playstation 1", "sony playstation"],
        ["ps2", "playstation 2", "sony playstation 2"],
        ["ps3", "playstation 3", "sony playstation 3"],
        ["ps4", "playstation 4", "sony playstation 4"],
        ["ps5", "playstation 5", "sony playstation 5"],
        ["psp", "playstation portable"],
        ["ps vita", "vita", "psvita", "playstation vita"],
        ["mega drive", "megadrive", "genesis", "md", "sega mega drive", "sega genesis", "mega drive / genesis", "sega mega drive/genesis"],
        ["master system", "mastersystem", "sms", "sega master system", "sega master system/mark iii"],
        ["game gear", "gamegear", "gg", "sega game gear"],
        ["saturn", "sat", "sega saturn"],
        ["dreamcast", "dc", "sega dreamcast"],
        ["sega cd", "segacd", "mega-cd", "mega cd", "scd", "sega cd 32x"],
        ["pc engine", "pcengine", "pce", "turbografx-16", "turbografx 16", "pc engine / turbografx-16", "turbografx-16/pc engine"],
        ["atari 2600", "atari2600", "2600"],
        ["xbox", "microsoft xbox"],
        ["xbox 360", "x360", "xbox360"],
        ["xbox one", "xbone", "xone"],
        ["xbox series", "xbox series x|s", "xbox series x", "xbox series s", "series x|s"],
        ["android"],
        ["ios", "iphone", "ipad"]
    ];

    private static readonly HashSet<int> SecondaryGameTypes = [1, 5, 6, 7, 13, 14]; // DLC, Mod, Episode, Season, Pack, Update

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly CoreIgdbCredentialStore _credentials;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, IReadOnlyList<MetadataCandidate> Results)> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, MetadataCandidate Result)> _detailsCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, (DateTimeOffset Expires, string? IgdbGameId)> _steamExternalIdCache = new();

    public CoreIgdbMetadataProvider(CoreIgdbCredentialStore credentials, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        _credentials = credentials;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = TimeSpan.FromSeconds(25);
    }

    public string Name => "IGDB";
    public string Id => "IGDB";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var rawTitle = query.Title.Trim();
        if (rawTitle.Length < 2 || rawTitle.Length > 120 || rawTitle.Any(char.IsControl))
            throw new ArgumentException("Escribe un título de entre 2 y 120 caracteres.", nameof(query));

        var cleanedTitle = CleanSearchTitle(rawTitle);
        var effectiveTitle = cleanedTitle.Length >= 2 ? cleanedTitle : rawTitle;
        var key = $"{effectiveTitle}\n{query.Platform?.Trim()}\n{query.Year}";
        if (_searchCache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Results;

        var candidates = await SearchTermFilteredAsync(effectiveTitle, query.Platform, query.Year, cancellationToken).ConfigureAwait(false);
        if (candidates.Length == 0)
        {
            foreach (var fallback in BuildFallbackSearchTitles(effectiveTitle))
            {
                candidates = await SearchTermFilteredAsync(fallback, query.Platform, query.Year, cancellationToken).ConfigureAwait(false);
                if (candidates.Length > 0) break;
            }
        }

        IReadOnlyList<MetadataCandidate> result = RankCandidates(candidates, effectiveTitle, query.Platform);
        if (_searchCache.Count >= 512) _searchCache.Clear();
        _searchCache[key] = (DateTimeOffset.UtcNow + CacheDuration, result);
        return result;
    }

    public async Task<MetadataCandidate?> FindBestMatchAsync(
        IReadOnlyList<string> titles,
        string? platform = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(titles);
        var cleanedTargets = new List<(string SearchTerm, string Normalized)>();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in titles)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 256 || raw.Any(char.IsControl)) continue;
            var cleaned = CleanSearchTitle(raw);
            if (cleaned.Length < 2) continue;
            if (cleaned.Length > 120) cleaned = cleaned[..120].Trim();
            var normalized = SteamStoreAppSearchService.NormalizeTitle(cleaned);
            if (normalized.Length < 2 || !seenTargets.Add(normalized)) continue;
            cleanedTargets.Add((cleaned, normalized));
        }

        if (cleanedTargets.Count == 0) return null;

        var allTargetNormalized = cleanedTargets.Select(t => t.Normalized).ToArray();
        var allowSecondaryTypes = cleanedTargets.Any(t => LooksLikeSecondaryRelease(t.Normalized));
        var pool = new Dictionary<string, MetadataCandidate>(StringComparer.Ordinal);

        async Task QueryIntoPoolAsync(string term)
        {
            var raw = await SearchRawAsync(term, cancellationToken).ConfigureAwait(false);
            foreach (var candidate in raw)
                pool.TryAdd(candidate.ExternalId, candidate);
        }

        foreach (var (term, _) in cleanedTargets.Take(2))
        {
            await QueryIntoPoolAsync(term).ConfigureAwait(false);
            if (SelectHighConfidenceMatch(pool.Values, allTargetNormalized, platform, allowSecondaryTypes) is { } match)
                return match;
        }

        foreach (var (term, _) in cleanedTargets.Take(2))
        {
            foreach (var fallback in BuildFallbackSearchTitles(term).Take(2))
            {
                var normalizedFallback = SteamStoreAppSearchService.NormalizeTitle(fallback);
                if (normalizedFallback.Length < 4 || !seenTargets.Add(normalizedFallback)) continue;
                await QueryIntoPoolAsync(fallback).ConfigureAwait(false);
                if (SelectHighConfidenceMatch(pool.Values, allTargetNormalized, platform, allowSecondaryTypes) is { } match)
                    return match;
            }
        }

        return SelectHighConfidenceMatch(pool.Values, allTargetNormalized, platform, allowSecondaryTypes);
    }

    /// <summary>
    /// Resolves an IGDB game directly from its Steam AppID via IGDB v4 <c>/external_games</c>
    /// (external game source/category 1 = Steam).
    /// </summary>
    public async Task<MetadataCandidate?> FindBySteamAppIdAsync(uint steamAppId, CancellationToken cancellationToken = default)
    {
        if (steamAppId == 0) return null;
        string? igdbGameId;
        if (_steamExternalIdCache.TryGetValue(steamAppId, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
        {
            igdbGameId = cached.IgdbGameId;
        }
        else
        {
            var appIdText = steamAppId.ToString(CultureInfo.InvariantCulture);
            var query = $"fields game,uid; where category = 1 & uid = \"{appIdText}\"; limit 5;";
            using var doc = await QueryAsync(ExternalGamesEndpoint, query, cancellationToken).ConfigureAwait(false);
            igdbGameId = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in doc.RootElement.EnumerateArray())
                {
                    var uid = GetString(entry, "uid").Trim();
                    if (!string.Equals(uid, appIdText, StringComparison.Ordinal)) continue;
                    var gameRef = GetReferenceId(entry, "game");
                    if (long.TryParse(gameRef, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    {
                        igdbGameId = parsed.ToString(CultureInfo.InvariantCulture);
                        break;
                    }
                }
            }

            if (_steamExternalIdCache.Count >= 512) _steamExternalIdCache.Clear();
            _steamExternalIdCache[steamAppId] = (DateTimeOffset.UtcNow + CacheDuration, igdbGameId);
        }

        if (string.IsNullOrWhiteSpace(igdbGameId)) return null;
        return await GetDetailsAsync(igdbGameId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "La coincidencia de IGDB ya no es válida.");
        if (_detailsCache.TryGetValue(externalId, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Result;

        var body = $"{SearchFields} where id = {id}; limit 1;";
        using var document = await QueryGamesAsync(body, cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "IGDB ya no devuelve esa coincidencia.");

        var candidate = ParseCandidate(document.RootElement[0]);
        if (_detailsCache.Count >= 512) _detailsCache.Clear();
        _detailsCache[externalId] = (DateTimeOffset.UtcNow + CacheDuration, candidate);
        return candidate;
    }

    public async Task<CoreIgdbRichDetails> GetRichDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "La coincidencia de IGDB ya no es válida.");

        var body = $"{RichFields} where id = {id}; limit 1;";
        using var document = await QueryGamesAsync(body, cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "IGDB ya no devuelve esa coincidencia.");

        var game = document.RootElement[0];
        var candidate = ParseCandidate(game);
        if (_detailsCache.Count >= 512) _detailsCache.Clear();
        _detailsCache[externalId] = (DateTimeOffset.UtcNow + CacheDuration, candidate);

        var genres = ReadNames(game, "genres");
        var themes = ReadNames(game, "themes");
        var screenshotUrls = GetImageIds(game, "screenshots")
            .Select(imageId => ImageUrl(imageId, "t_screenshot_huge"))
            .ToArray();

        var trailers = new List<MediaCandidate>();
        if (game.TryGetProperty("videos", out var videos) && videos.ValueKind == JsonValueKind.Array)
        {
            var seenVideos = new HashSet<string>(StringComparer.Ordinal);
            foreach (var video in videos.EnumerateArray())
            {
                var videoId = GetString(video, "video_id").Trim();
                if (!IsValidYouTubeVideoId(videoId) || !seenVideos.Add(videoId)) continue;
                var name = SanitizeSingleLine(GetString(video, "name"), 180);
                trailers.Add(new MediaCandidate(
                    GameMediaKind.Trailer,
                    "IGDB",
                    externalId,
                    videoId,
                    CreateYouTubeWatchUri(videoId),
                    trailers.Count,
                    name.Length == 0 ? null : name));
                if (trailers.Count == 12) break;
            }
        }

        var similarGames = new List<CoreIgdbSimilarGame>();
        if (game.TryGetProperty("similar_games", out var similar) && similar.ValueKind == JsonValueKind.Array)
        {
            var seenSimilar = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in similar.EnumerateArray())
            {
                var simId = GetId(item);
                var simTitle = GetString(item, "name").Trim();
                if (simId.Length == 0 || simTitle.Length == 0 || !seenSimilar.Add(simId)) continue;
                var coverId = GetImageId(item, "cover");
                similarGames.Add(new CoreIgdbSimilarGame(
                    simId,
                    simTitle,
                    coverId is not null ? ImageUrl(coverId, "t_cover_big") : null));
                if (similarGames.Count == 20) break;
            }
        }

        return new CoreIgdbRichDetails(candidate, genres, themes, screenshotUrls, trailers, similarGames);
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, "IGDB", StringComparison.Ordinal)
            || !long.TryParse(context.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var gameId)
            || gameId <= 0)
            throw new InvalidDataException("La asociación IGDB de esta galería no es válida.");

        using var document = await QueryAsync(GamesEndpoint,
            $"fields id,screenshots.id,screenshots.image_id; where id = {gameId}; limit 1;", cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            return [];

        var game = document.RootElement[0];
        if (!string.Equals(GetId(game), context.ExternalProductId, StringComparison.Ordinal))
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió capturas para otra asociación.");
        if (!game.TryGetProperty("screenshots", out var screenshots) || screenshots.ValueKind != JsonValueKind.Array)
            return [];

        var candidates = new List<MediaCandidate>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var screenshot in screenshots.EnumerateArray())
        {
            var mediaId = GetId(screenshot);
            var imageId = GetString(screenshot, "image_id");
            if (mediaId.Length == 0 || imageId.Length is 0 or > 128
                || !imageId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
                || !seen.Add(mediaId))
                continue;

            candidates.Add(new MediaCandidate(
                GameMediaKind.PromotionalScreenshot,
                "IGDB",
                context.ExternalProductId,
                mediaId,
                new Uri(ImageUrl(imageId, "t_screenshot_huge")),
                candidates.Count));
            if (candidates.Count == 6) break;
        }
        return candidates;
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindVideoCandidatesAsync(
        MediaQueryContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, "IGDB", StringComparison.Ordinal)
            || !long.TryParse(context.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var gameId)
            || gameId <= 0)
            throw new InvalidDataException("La asociación IGDB de este vídeo no es válida.");

        using var document = await QueryAsync(GameVideosEndpoint,
            $"fields id,game,name,video_id; where game = {gameId}; limit 30;", cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];

        var candidates = new List<MediaCandidate>(Math.Min(12, document.RootElement.GetArrayLength()));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var video in document.RootElement.EnumerateArray())
        {
            if (GetReferenceId(video, "game") != context.ExternalProductId) continue;
            var videoId = GetString(video, "video_id").Trim();
            if (!IsValidYouTubeVideoId(videoId) || !seen.Add(videoId)) continue;

            var name = SanitizeSingleLine(GetString(video, "name"), 180);
            candidates.Add(new MediaCandidate(
                GameMediaKind.Trailer,
                "IGDB",
                context.ExternalProductId,
                videoId,
                CreateYouTubeWatchUri(videoId),
                candidates.Count,
                name.Length == 0 ? null : name));
            if (candidates.Count == 12) break;
        }
        return candidates;
    }

    public void ResetAccessToken()
    {
        _credentials.ClearCachedToken();
        _searchCache.Clear();
        _detailsCache.Clear();
        _steamExternalIdCache.Clear();
    }

    private async Task<MetadataCandidate[]> SearchTermFilteredAsync(
        string term,
        string? platform,
        int? year,
        CancellationToken cancellationToken)
    {
        var candidates = await SearchRawAsync(term, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(platform) && !IsNonPlatformFilter(platform))
            candidates = candidates.Where(candidate => PlatformMatches(platform, candidate)).ToArray();
        if (year is { } targetYear)
            candidates = candidates.Where(candidate => candidate.ReleaseDate?.Year == targetYear).ToArray();
        return candidates;
    }

    private async Task<MetadataCandidate[]> SearchRawAsync(string title, CancellationToken cancellationToken)
    {
        var escapedTitle = title.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var body = $"{SearchFields} search \"{escapedTitle}\"; limit 30;";
        using var document = await QueryGamesAsync(body, cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        return document.RootElement.EnumerateArray().Select(ParseCandidate).ToArray();
    }

    private Task<JsonDocument> QueryGamesAsync(string query, CancellationToken cancellationToken) =>
        QueryAsync(GamesEndpoint, query, cancellationToken);

    private async Task<JsonDocument> QueryAsync(string endpoint, string query, CancellationToken cancellationToken)
    {
        for (var authAttempt = 0; authAttempt < 2; authAttempt++)
        {
            var hadCachedToken = _credentials.TryGetCachedToken(out _, out _);
            var (token, clientId) = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("Client-ID", clientId);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(query, Encoding.UTF8, "text/plain");

            using var response = await SendWithRetryAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && hadCachedToken && authAttempt == 0)
            {
                _credentials.ClearCachedToken();
                continue;
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _credentials.ClearCachedToken();
                throw new MetadataProviderException(MetadataProviderFailure.Authentication, "IGDB rechazó la aplicación. Comprueba sus credenciales.");
            }
            if (!response.IsSuccessStatusCode) throw ClassifyResponse(response.StatusCode);

            var bytes = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
            try
            {
                return JsonDocument.Parse(bytes);
            }
            catch (JsonException exception)
            {
                throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió una respuesta no válida.", exception);
            }
        }

        throw new MetadataProviderException(MetadataProviderFailure.Authentication, "IGDB rechazó la aplicación. Comprueba sus credenciales.");
    }

    private async Task<(string Token, string ClientId)> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_credentials.TryGetCachedToken(out var cachedToken, out var cachedClientId))
            return (cachedToken, cachedClientId);

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_credentials.TryGetCachedToken(out cachedToken, out cachedClientId))
                return (cachedToken, cachedClientId);

            using var credentials = await _credentials.GetAsync(cancellationToken).ConfigureAwait(false);
            if (credentials is null)
                throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials, "Configura el Client ID y el Client Secret de IGDB para buscar en línea.");

            var secretString = new string(credentials.ClientSecret);
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = credentials.ClientId,
                ["client_secret"] = secretString,
                ["grant_type"] = "client_credentials"
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, AuthEndpoint) { Content = content };
            using var response = await SendWithRetryAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new MetadataProviderException(MetadataProviderFailure.Authentication, "IGDB rechazó las credenciales. Comprueba el Client ID y el Client Secret.");
            if (!response.IsSuccessStatusCode) throw ClassifyResponse(response.StatusCode);

            var bytes = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
            try
            {
                using var document = JsonDocument.Parse(bytes);
                if (!document.RootElement.TryGetProperty("access_token", out var tokenProperty)
                    || tokenProperty.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(tokenProperty.GetString()))
                    throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB no devolvió un token válido.");

                var accessToken = tokenProperty.GetString()!;
                var lifetime = document.RootElement.TryGetProperty("expires_in", out var expiresProperty) && expiresProperty.TryGetInt32(out var seconds)
                    ? Math.Clamp(seconds, 60, 86_400)
                    : 3_600;
                _credentials.CacheToken(credentials.ClientId, accessToken, DateTimeOffset.UtcNow.AddSeconds(lifetime));
                return (accessToken, credentials.ClientId);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (JsonException exception)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió una respuesta de autenticación no válida.", exception);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var bodyBytes = request.Content is not null
            ? await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var contentHeaders = request.Content?.Headers.ToArray();

        for (var attempt = 0; ; attempt++)
        {
            using var lease = await Scheduler.EnterAsync(cancellationToken).ConfigureAwait(false);
            using var retryRequest = CloneRequest(request, bodyBytes, contentHeaders);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException exception)
            {
                if (attempt >= 2)
                    throw new MetadataProviderException(MetadataProviderFailure.Network, "Tiempo de espera agotado al conectar con IGDB.", exception);
                await Task.Delay(TimeSpan.FromMilliseconds(350 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException exception)
            {
                if (attempt >= 2)
                    throw new MetadataProviderException(MetadataProviderFailure.Network, "No se pudo conectar con IGDB.", exception);
                await Task.Delay(TimeSpan.FromMilliseconds(300 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                response.Dispose();
                throw new MetadataProviderException(MetadataProviderFailure.ServiceUnavailable, "IGDB respondió con una redirección inesperada.");
            }

            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 2)
            {
                var delay = RetryDelay(response, attempt);
                if (delay is null)
                {
                    var failure = ClassifyResponse(response.StatusCode);
                    response.Dispose();
                    throw failure;
                }
                response.Dispose();
                await Task.Delay(delay.Value, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return response;
        }
    }

    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage request,
        byte[]? bodyBytes,
        KeyValuePair<string, IEnumerable<string>>[]? contentHeaders)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var header in request.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

        if (bodyBytes is not null)
        {
            clone.Content = new ByteArrayContent(bodyBytes);
            if (contentHeaders is not null)
            {
                foreach (var header in contentHeaders)
                    clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
        return clone;
    }

    private static TimeSpan? RetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            if (delta > MaxAutomaticRetryAfter) return null;
            return delta < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : delta;
        }
        if (retryAfter?.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            if (remaining > MaxAutomaticRetryAfter) return null;
            return remaining < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : remaining;
        }
        return TimeSpan.FromMilliseconds(500 * (attempt + 1));
    }

    private static MetadataProviderException ClassifyResponse(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.TooManyRequests => new(MetadataProviderFailure.RateLimited, "IGDB está limitando las búsquedas. Espera un momento e inténtalo de nuevo."),
        HttpStatusCode.NotFound => new(MetadataProviderFailure.NotFound, "IGDB no encontró esa coincidencia."),
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new(MetadataProviderFailure.Authentication, "IGDB rechazó la aplicación. Comprueba sus credenciales."),
        _ => new(MetadataProviderFailure.ServiceUnavailable, "IGDB no está disponible ahora mismo.")
    };

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La respuesta de IGDB supera el tamaño permitido.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBytes)
                throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La respuesta de IGDB supera el tamaño permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    internal static MetadataCandidate ParseCandidate(JsonElement game)
    {
        var id = GetId(game);
        var title = GetString(game, "name");
        if (id.Length == 0 || title.Length == 0)
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió un juego sin identidad o título.");

        var hasVersionParent = game.TryGetProperty("version_parent", out var versionParent)
            && versionParent.ValueKind == JsonValueKind.Object;

        var release = ReadReleaseDate(game) ?? (hasVersionParent ? ReadReleaseDate(versionParent) : null);
        var (platforms, platformAliases) = ReadPlatforms(game);
        var genres = ReadNames(game, "genres");
        if (genres.Count == 0 && hasVersionParent) genres = ReadNames(versionParent, "genres");
        if (genres.Count == 0) genres = ReadNames(game, "themes");
        if (genres.Count == 0 && hasVersionParent) genres = ReadNames(versionParent, "themes");

        var companies = ReadCompanies(game);
        if (hasVersionParent && (companies.Developers.Count == 0 || companies.Publishers.Count == 0))
        {
            var parentCompanies = ReadCompanies(versionParent);
            companies = (
                companies.Developers.Count > 0 ? companies.Developers : parentCompanies.Developers,
                companies.Publishers.Count > 0 ? companies.Publishers : parentCompanies.Publishers);
        }

        var summary = FirstNonEmpty(
            GetString(game, "summary"),
            GetString(game, "storyline"),
            hasVersionParent ? GetString(versionParent, "summary") : string.Empty,
            hasVersionParent ? GetString(versionParent, "storyline") : string.Empty);

        var ratingNumber = ReadBestRating(game) ?? (hasVersionParent ? ReadBestRating(versionParent) : null);
        var rating = ratingNumber is { } number ? number.ToString("0.#", CultureInfo.InvariantCulture) : null;

        var fields = new Dictionary<GameMetadataField, string?>
        {
            [GameMetadataField.Description] = summary,
            [GameMetadataField.ReleaseDate] = release?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            [GameMetadataField.Genres] = genres.Count == 0 ? null : string.Join(Environment.NewLine, genres),
            [GameMetadataField.Developers] = companies.Developers.Count == 0 ? null : string.Join(Environment.NewLine, companies.Developers),
            [GameMetadataField.Publishers] = companies.Publishers.Count == 0 ? null : string.Join(Environment.NewLine, companies.Publishers),
            [GameMetadataField.ProviderRating] = rating
        };

        var images = new Dictionary<MetadataImageRole, string?>();
        var cover = GetImageId(game, "cover") ?? (hasVersionParent ? GetImageId(versionParent, "cover") : null);
        if (cover is not null)
        {
            images[MetadataImageRole.Cover] = ImageUrl(cover, "t_cover_big_2x");
            images[MetadataImageRole.Icon] = ImageUrl(cover, "t_thumb");
        }

        var artworkBackgrounds = GetImageIds(game, "artworks")
            .Concat(hasVersionParent ? GetImageIds(versionParent, "artworks") : [])
            .Distinct(StringComparer.Ordinal)
            .Select(imageId => ImageUrl(imageId, "t_1080p"))
            .Take(12)
            .ToArray();

        string[] backgrounds = artworkBackgrounds.Length > 0
            ? artworkBackgrounds
            : GetImageIds(game, "screenshots")
                .Concat(hasVersionParent ? GetImageIds(versionParent, "screenshots") : [])
                .Distinct(StringComparer.Ordinal)
                .Select(imageId => ImageUrl(imageId, "t_screenshot_huge"))
                .Take(12)
                .ToArray();

        if (backgrounds.Length > 0) images[MetadataImageRole.Background] = backgrounds[0];

        var altNames = ReadNames(game, "alternative_names");
        var gameType = ReadGameType(game);

        return new MetadataCandidate("IGDB", id, title, platforms, release, fields, images, GetString(game, "version_title"))
        {
            BackgroundImageCandidates = backgrounds,
            AlternativeNames = altNames,
            PlatformAliases = platformAliases,
            GameType = gameType,
            HasVersionParent = hasVersionParent || (game.TryGetProperty("version_parent", out var rawParent) && rawParent.ValueKind == JsonValueKind.Number)
        };
    }

    private static bool IsValidYouTubeVideoId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && YouTubeVideoIdRegex().IsMatch(id);

    private static Uri CreateYouTubeWatchUri(string videoId) =>
        new("https://www.youtube.com/watch?v=" + Uri.EscapeDataString(videoId), UriKind.Absolute);

    private static string SanitizeSingleLine(string value, int maxLength)
    {
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return cleaned.Length > maxLength ? cleaned[..maxLength] : cleaned;
    }

    private static DateTimeOffset? ReadReleaseDate(JsonElement game) =>
        game.TryGetProperty("first_release_date", out var releaseElement) && releaseElement.TryGetInt64(out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : null;

    private static double? ReadBestRating(JsonElement game)
    {
        foreach (var property in new[] { "rating", "total_rating", "aggregated_rating" })
        {
            if (game.TryGetProperty(property, out var element) && element.TryGetDouble(out var number)
                && double.IsFinite(number) && number is >= 0 and <= 100)
                return number;
        }
        return null;
    }

    private static int? ReadGameType(JsonElement game)
    {
        if (game.TryGetProperty("game_type", out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var numeric)) return numeric;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var objId)) return objId;
        }
        if (game.TryGetProperty("category", out var legacy) && legacy.ValueKind == JsonValueKind.Number && legacy.TryGetInt32(out var legacyId))
            return legacyId;
        return null;
    }

    private static string? FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
        {
            var trimmed = value.Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return null;
    }

    private static string GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string GetId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("id", out var value)) return string.Empty;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var numeric)) return numeric.ToString(CultureInfo.InvariantCulture);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    }

    private static string GetReferenceId(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return string.Empty;
        if (value.ValueKind == JsonValueKind.Object) return GetId(value);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var numeric))
            return numeric.ToString(CultureInfo.InvariantCulture);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    }

    private static (IReadOnlyList<string> Names, IReadOnlyList<string> Aliases) ReadPlatforms(JsonElement element)
    {
        if (!element.TryGetProperty("platforms", out var values) || values.ValueKind != JsonValueKind.Array)
            return ([], []);
        var names = new List<string>();
        var aliases = new List<string>();
        foreach (var item in values.EnumerateArray())
        {
            var name = GetString(item, "name").Trim();
            if (name.Length > 0)
            {
                names.Add(name);
                aliases.Add(name);
            }
            var abbreviation = GetString(item, "abbreviation").Trim();
            if (abbreviation.Length > 0) aliases.Add(abbreviation);
            var alternative = GetString(item, "alternative_name").Trim();
            if (alternative.Length > 0) aliases.Add(alternative);
        }
        return (
            names.Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray(),
            aliases.Distinct(StringComparer.OrdinalIgnoreCase).Take(120).ToArray());
    }

    private static IReadOnlyList<string> ReadNames(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray()
            .Select(item => GetString(item, "name").Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();
    }

    private static (IReadOnlyList<string> Developers, IReadOnlyList<string> Publishers) ReadCompanies(JsonElement game)
    {
        if (!game.TryGetProperty("involved_companies", out var values) || values.ValueKind != JsonValueKind.Array) return ([], []);
        var developers = new List<string>();
        var publishers = new List<string>();
        foreach (var item in values.EnumerateArray())
        {
            var name = item.TryGetProperty("company", out var company) ? GetString(company, "name").Trim() : string.Empty;
            if (name.Length == 0) continue;
            if (item.TryGetProperty("developer", out var developer) && developer.ValueKind == JsonValueKind.True) developers.Add(name);
            if (item.TryGetProperty("publisher", out var publisher) && publisher.ValueKind == JsonValueKind.True) publishers.Add(name);
        }
        return (
            developers.Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray(),
            publishers.Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray());
    }

    private static string? GetImageId(JsonElement game, string property)
    {
        if (!game.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(value, "image_id");
        return id.Length is > 0 and <= 128 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-') ? id : null;
    }

    private static IReadOnlyList<string> GetImageIds(JsonElement game, string property)
    {
        if (!game.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray()
            .Select(item => GetString(item, "image_id"))
            .Where(id => id.Length is > 0 and <= 128 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
            .Distinct(StringComparer.Ordinal)
            .Take(12)
            .ToArray();
    }

    private static string ImageUrl(string imageId, string size) =>
        $"https://images.igdb.com/igdb/image/upload/{size}/{imageId}.jpg";

    public static string CleanSearchTitle(string title)
    {
        var cleaned = title
            .Replace("™", string.Empty, StringComparison.Ordinal)
            .Replace("®", string.Empty, StringComparison.Ordinal)
            .Replace("©", string.Empty, StringComparison.Ordinal);
        cleaned = RomBracketTagRegex().Replace(cleaned, " ");
        cleaned = RomParentheticalTagRegex().Replace(cleaned, " ");
        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();
        return cleaned.TrimEnd('-', ':', '|', ' ');
    }

    internal static IReadOnlyList<string> BuildFallbackSearchTitles(string cleanedTitle)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cleanedTitle };

        void Add(string candidate)
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length >= 3 && seen.Add(trimmed))
                results.Add(trimmed);
        }

        foreach (var candidate in SteamStoreAppSearchService.BuildFallbackCandidates(cleanedTitle))
            Add(candidate);

        var normalized = SteamStoreAppSearchService.NormalizeTitle(cleanedTitle);
        if (TryReplaceTrailingArabicNumeral(normalized, out var romanized))
            Add(romanized);

        foreach (var separator in new[] { " - ", ": " })
        {
            var index = cleanedTitle.IndexOf(separator, StringComparison.Ordinal);
            if (index >= 5)
            {
                var prefix = cleanedTitle[..index].Trim();
                if (prefix.Length >= 5) Add(prefix);
            }
        }

        return results;
    }

    private static bool TryReplaceTrailingArabicNumeral(string normalized, out string replaced)
    {
        foreach (var (arabic, roman) in new[] { (" 2", " ii"), (" 3", " iii"), (" 4", " iv"), (" 5", " v"), (" 6", " vi") })
        {
            if (normalized.EndsWith(arabic, StringComparison.Ordinal))
            {
                var stem = normalized[..^arabic.Length];
                if (stem.Replace(" ", "", StringComparison.Ordinal).Length >= 4)
                {
                    replaced = stem + roman;
                    return true;
                }
            }
        }
        replaced = string.Empty;
        return false;
    }

    private static IReadOnlyList<MetadataCandidate> RankCandidates(
        IReadOnlyList<MetadataCandidate> candidates,
        string queryTitle,
        string? requestedPlatform)
    {
        if (candidates.Count <= 1) return candidates;
        var normalizedQuery = SteamStoreAppSearchService.NormalizeTitle(queryTitle);
        var strippedQuery = StripEditionSuffixes(normalizedQuery);
        var hasPlatformFilter = !string.IsNullOrWhiteSpace(requestedPlatform) && !IsNonPlatformFilter(requestedPlatform);

        return candidates
            .Select((candidate, index) => (Candidate: candidate, Index: index, Score: ScoreCandidate(candidate, normalizedQuery, strippedQuery, requestedPlatform, hasPlatformFilter)))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Candidate)
            .ToArray();
    }

    private static int ScoreCandidate(
        MetadataCandidate candidate,
        string normalizedQuery,
        string strippedQuery,
        string? requestedPlatform,
        bool hasPlatformFilter)
    {
        var score = 0;
        var normalizedTitle = SteamStoreAppSearchService.NormalizeTitle(candidate.Title);
        var strippedTitle = StripEditionSuffixes(normalizedTitle);

        if (normalizedTitle == normalizedQuery) score += 120;
        else if (candidate.AlternativeNames.Any(alt => SteamStoreAppSearchService.NormalizeTitle(alt) == normalizedQuery)) score += 95;
        else if (strippedQuery.Length >= 4 && strippedTitle == strippedQuery) score += 80;
        else if (normalizedTitle.StartsWith(normalizedQuery + " ", StringComparison.Ordinal) || normalizedTitle.Contains(normalizedQuery, StringComparison.Ordinal)) score += 30;

        if (hasPlatformFilter && PlatformMatches(requestedPlatform, candidate)) score += 25;

        if (candidate.GameType is { } gameType)
        {
            if (SecondaryGameTypes.Contains(gameType)) score -= 30;
            else if (gameType is 0 or 8 or 9 or 10 or 11) score += 18;
        }
        if (!candidate.HasVersionParent) score += 5;

        if (candidate.Images.ContainsKey(MetadataImageRole.Cover)) score += 8;
        if (candidate.Images.ContainsKey(MetadataImageRole.Background)) score += 5;
        if (!string.IsNullOrWhiteSpace(candidate.Fields.GetValueOrDefault(GameMetadataField.Description))) score += 5;
        if (!string.IsNullOrWhiteSpace(candidate.Fields.GetValueOrDefault(GameMetadataField.ProviderRating))) score += 2;
        return score;
    }

    internal static MetadataCandidate? SelectHighConfidenceMatch(
        IEnumerable<MetadataCandidate> pool,
        IReadOnlyList<string> targetNormalizedTitles,
        string? platform,
        bool allowSecondaryTypes)
    {
        var targets = targetNormalizedTitles.Where(t => t.Length >= 2).Distinct(StringComparer.Ordinal).ToArray();
        if (targets.Length == 0) return null;
        var strippedTargets = targets.Select(StripEditionSuffixes).Where(t => t.Replace(" ", "", StringComparison.Ordinal).Length >= 4).Distinct(StringComparer.Ordinal).ToArray();
        var hasPlatform = !string.IsNullOrWhiteSpace(platform) && !IsNonPlatformFilter(platform);

        var scored = new List<(MetadataCandidate Candidate, int Tier, bool PlatformMatched, int Quality)>();
        foreach (var candidate in pool)
        {
            if (!allowSecondaryTypes && candidate.GameType is { } gt && SecondaryGameTypes.Contains(gt))
                continue;

            var normalizedTitle = SteamStoreAppSearchService.NormalizeTitle(candidate.Title);
            if (normalizedTitle.Length == 0) continue;

            var tier = 0;
            if (targets.Contains(normalizedTitle, StringComparer.Ordinal))
                tier = 3;
            else if (candidate.AlternativeNames.Any(alt => targets.Contains(SteamStoreAppSearchService.NormalizeTitle(alt), StringComparer.Ordinal)))
                tier = 2;
            else if (strippedTargets.Length > 0 && strippedTargets.Contains(StripEditionSuffixes(normalizedTitle), StringComparer.Ordinal))
                tier = 1;

            if (tier == 0) continue;

            var platformMatched = !hasPlatform || candidate.Platforms.Count == 0 || PlatformMatches(platform, candidate);
            if (hasPlatform && !platformMatched) continue;

            var quality = 0;
            if (candidate.GameType is null or 0) quality += 20;
            else if (candidate.GameType is 8 or 9 or 10 or 11) quality += 12;
            if (!candidate.HasVersionParent) quality += 6;
            if (candidate.Images.ContainsKey(MetadataImageRole.Cover)) quality += 5;
            if (candidate.Images.ContainsKey(MetadataImageRole.Background)) quality += 3;
            if (!string.IsNullOrWhiteSpace(candidate.Fields.GetValueOrDefault(GameMetadataField.Description))) quality += 4;
            if (candidate.ReleaseDate is not null) quality += 2;
            if (hasPlatform && candidate.Platforms.Count > 0 && PlatformMatches(platform, candidate)) quality += 10;

            scored.Add((candidate, tier, platformMatched, quality));
        }

        if (scored.Count == 0) return null;

        var topTier = scored.Max(item => item.Tier);
        var topCandidates = scored.Where(item => item.Tier == topTier).ToArray();
        if (topCandidates.Length == 1) return topCandidates[0].Candidate;

        var mainGames = topCandidates.Where(item => item.Candidate.GameType is null or 0 && !item.Candidate.HasVersionParent).ToArray();
        if (mainGames.Length == 1) return mainGames[0].Candidate;

        var ordered = (mainGames.Length > 0 ? mainGames : topCandidates)
            .OrderByDescending(item => item.Quality)
            .ToArray();
        var years = ordered.Select(item => item.Candidate.ReleaseDate?.Year).Where(y => y.HasValue).Distinct().ToArray();
        if (years.Length <= 1) return ordered[0].Candidate;

        return null;
    }

    private static string StripEditionSuffixes(string normalized)
    {
        var fallbacks = SteamStoreAppSearchService.BuildFallbackCandidates(normalized);
        var stripped = fallbacks.LastOrDefault(candidate =>
            !candidate.EndsWith(" 2", StringComparison.Ordinal)
            && !candidate.EndsWith(" 3", StringComparison.Ordinal)
            && !candidate.EndsWith(" 4", StringComparison.Ordinal)
            && !candidate.EndsWith(" 6", StringComparison.Ordinal));
        return string.IsNullOrWhiteSpace(stripped) ? normalized : stripped;
    }

    private static bool LooksLikeSecondaryRelease(string normalized) =>
        normalized.Contains(" dlc", StringComparison.Ordinal)
        || normalized.Contains(" soundtrack", StringComparison.Ordinal)
        || normalized.Contains(" expansion", StringComparison.Ordinal)
        || normalized.Contains(" season pass", StringComparison.Ordinal)
        || normalized.Contains(" episode ", StringComparison.Ordinal)
        || normalized.EndsWith(" mod", StringComparison.Ordinal);

    internal static bool IsNonPlatformFilter(string? requested) =>
        string.IsNullOrWhiteSpace(requested) || NonPlatformFilterLabels.Contains(requested.Trim());

    internal static bool PlatformMatches(string? requested, MetadataCandidate candidate) =>
        PlatformMatches(requested, candidate.PlatformAliases.Count > 0 ? candidate.PlatformAliases : candidate.Platforms);

    internal static bool PlatformMatches(string? requested, IReadOnlyList<string> available)
    {
        if (IsNonPlatformFilter(requested)) return true;
        var normalized = requested!.Trim();
        var requestedGroup = FindPlatformAliasGroup(normalized);
        foreach (var item in available)
        {
            if (item.Equals(normalized, StringComparison.OrdinalIgnoreCase)
                || item.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || normalized.Contains(item, StringComparison.OrdinalIgnoreCase))
                return true;

            if (requestedGroup is not null)
            {
                var itemGroup = FindPlatformAliasGroup(item);
                if (ReferenceEquals(requestedGroup, itemGroup))
                    return true;
            }
        }
        return false;
    }

    private static string[]? FindPlatformAliasGroup(string value)
    {
        var trimmed = value.Trim();
        foreach (var group in PlatformAliasGroups)
        {
            foreach (var alias in group)
            {
                if (trimmed.Equals(alias, StringComparison.OrdinalIgnoreCase))
                    return group;
            }
        }
        foreach (var group in PlatformAliasGroups)
        {
            foreach (var alias in group)
            {
                if (alias.Length >= 4 && trimmed.Contains(alias, StringComparison.OrdinalIgnoreCase))
                    return group;
            }
        }
        return null;
    }

    [GeneratedRegex(@"\[[^\]]*\]", RegexOptions.CultureInvariant)]
    private static partial Regex RomBracketTagRegex();

    [GeneratedRegex(@"\((?:USA|Europe|Japan|World|UK|Spain|France|Germany|Italy|Korea|Australia|Brazil|Asia|EUR|JPN|US|EU|JP|Rev\s*[\w.]+|v\d[\d.]*|Disc\s*\d+|Disk\s*\d+|CD\s*\d+|Proto|Beta|Demo|Sample|Unl|En(?:,[A-Za-z]{2})+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RomParentheticalTagRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{11}\z", RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeVideoIdRegex();

    public void Dispose()
    {
        _tokenLock.Dispose();
        if (_ownsHttp) _http.Dispose();
        ResetAccessToken();
    }
}

internal sealed class CoreHttpRequestScheduler(int concurrency, TimeSpan minimumInterval)
{
    private readonly SemaphoreSlim _slots = new(concurrency, concurrency);
    private readonly SemaphoreSlim _rateLock = new(1, 1);
    private long _lastRequestTimestamp;

    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _rateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_lastRequestTimestamp != 0)
                {
                    var elapsed = Stopwatch.GetElapsedTime(_lastRequestTimestamp);
                    var remaining = minimumInterval - elapsed;
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
                }
                _lastRequestTimestamp = Stopwatch.GetTimestamp();
            }
            finally
            {
                _rateLock.Release();
            }
            return new SchedulerLease(_slots);
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    private sealed class SchedulerLease(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;
        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
