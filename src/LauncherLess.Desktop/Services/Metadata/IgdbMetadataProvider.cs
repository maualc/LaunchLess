using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Media;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Metadata;

public sealed class IgdbMetadataProvider : IGameMetadataProvider, IGameMediaProvider, IDisposable
{
    private const string AuthEndpoint = "https://id.twitch.tv/oauth2/token";
    private const string GamesEndpoint = "https://api.igdb.com/v4/games";
    private const string GameVideosEndpoint = "https://api.igdb.com/v4/game_videos";
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan MaxAutomaticRetryAfter = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private static readonly HttpRequestScheduler Scheduler = new(2, TimeSpan.FromMilliseconds(340));
    private static readonly string SearchFields = "fields id,name,version_title,summary,first_release_date,rating,platforms.name,genres.name,involved_companies.developer,involved_companies.publisher,involved_companies.company.name,cover.image_id,artworks.image_id;";
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly IgdbCredentialStore _credentials;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, IReadOnlyList<MetadataCandidate> Results)> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, MetadataCandidate Result)> _detailsCache = new(StringComparer.Ordinal);
    private string? _accessToken;
    private string? _tokenClientId;
    private DateTimeOffset _tokenExpiresAtUtc;

    public IgdbMetadataProvider(IgdbCredentialStore credentials, HttpClient? httpClient = null)
    {
        _credentials = credentials;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        _ownsHttp = httpClient is null;
        _http.Timeout = TimeSpan.FromSeconds(25);
    }

    public string Name => "IGDB";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        var title = query.Title.Trim();
        if (title.Length < 2 || title.Length > 120 || title.Any(char.IsControl)) throw new ArgumentException("Escribe un título de entre 2 y 120 caracteres.", nameof(query));
        var key = $"{title}\n{query.Platform?.Trim()}\n{query.Year}";
        if (_searchCache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow) return cached.Results;

        var escapedTitle = title.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var body = $"{SearchFields} search \"{escapedTitle}\"; limit 30;";
        using var document = await QueryGamesAsync(body, cancellationToken);
        var candidates = document.RootElement.EnumerateArray().Select(ParseCandidate).ToArray();
        if (!string.IsNullOrWhiteSpace(query.Platform))
            candidates = candidates.Where(candidate => PlatformMatches(query.Platform, candidate.Platforms)).ToArray();
        if (query.Year is { } year)
            candidates = candidates.Where(candidate => candidate.ReleaseDate?.Year == year).ToArray();
        IReadOnlyList<MetadataCandidate> result = candidates;
        _searchCache[key] = (DateTimeOffset.UtcNow + CacheDuration, result);
        return result;
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "La coincidencia de IGDB ya no es válida.");
        if (_detailsCache.TryGetValue(externalId, out var cached) && cached.Expires > DateTimeOffset.UtcNow) return cached.Result;
        var body = $"{SearchFields} where id = {id}; limit 1;";
        using var document = await QueryGamesAsync(body, cancellationToken);
        if (document.RootElement.GetArrayLength() == 0) throw new MetadataProviderException(MetadataProviderFailure.NotFound, "IGDB ya no devuelve esa coincidencia.");
        var candidate = ParseCandidate(document.RootElement[0]);
        _detailsCache[externalId] = (DateTimeOffset.UtcNow + CacheDuration, candidate);
        return candidate;
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, "IGDB", StringComparison.Ordinal)
            || !long.TryParse(context.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var gameId)
            || gameId <= 0)
            throw new InvalidDataException("La asociación IGDB de esta galería no es válida.");

        using var document = await QueryAsync(GamesEndpoint,
            $"fields id,screenshots.id,screenshots.image_id; where id = {gameId}; limit 1;", cancellationToken);
        if (document.RootElement.GetArrayLength() == 0) return Array.Empty<MediaCandidate>();
        var game = document.RootElement[0];
        if (!string.Equals(GetId(game), context.ExternalProductId, StringComparison.Ordinal))
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió capturas para otra asociación.");
        if (!game.TryGetProperty("screenshots", out var screenshots) || screenshots.ValueKind != JsonValueKind.Array)
            return Array.Empty<MediaCandidate>();

        var candidates = new List<MediaCandidate>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var screenshot in screenshots.EnumerateArray())
        {
            var mediaId = GetId(screenshot);
            var imageId = GetString(screenshot, "image_id");
            if (mediaId.Length == 0 || imageId.Length is 0 or > 128
                || !imageId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
                || !seen.Add(mediaId)) continue;
            candidates.Add(new MediaCandidate(GameMediaKind.PromotionalScreenshot, "IGDB", context.ExternalProductId,
                mediaId, new Uri(ImageUrl(imageId, "screenshot_huge")), candidates.Count));
            if (candidates.Count == 6) break;
        }
        return candidates;
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindVideoCandidatesAsync(
        MediaQueryContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, "IGDB", StringComparison.Ordinal)
            || !long.TryParse(context.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var gameId)
            || gameId <= 0)
            throw new InvalidDataException("La asociación IGDB de este vídeo no es válida.");

        using var document = await QueryAsync(GameVideosEndpoint,
            $"fields id,game,name,video_id; where game = {gameId}; limit 30;", cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<MediaCandidate>();

        var candidates = new List<MediaCandidate>(Math.Min(12, document.RootElement.GetArrayLength()));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var video in document.RootElement.EnumerateArray())
        {
            if (GetReferenceId(video, "game") != context.ExternalProductId) continue;
            var videoId = GetString(video, "video_id");
            if (!YouTubeTrailerService.TryNormalizeVideoId("https://youtu.be/" + videoId, out videoId)
                || !seen.Add(videoId)) continue;

            var name = new string(GetString(video, "name").Where(character => !char.IsControl(character)).ToArray()).Trim();
            if (name.Length > 180) name = name[..180];
            candidates.Add(new MediaCandidate(GameMediaKind.Trailer, "IGDB", context.ExternalProductId,
                videoId, YouTubeTrailerService.CreateWatchUri(videoId), candidates.Count,
                name.Length == 0 ? null : name));
            if (candidates.Count == 12) break;
        }
        return candidates;
    }

    private async Task<JsonDocument> QueryGamesAsync(string query, CancellationToken cancellationToken)
        => await QueryAsync(GamesEndpoint, query, cancellationToken);

    private async Task<JsonDocument> QueryAsync(string endpoint, string query, CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("Client-ID", _tokenClientId ?? throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials, "Configura el Client ID y el Client Secret de IGDB para buscar en línea."));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent(query, Encoding.UTF8, "text/plain");
        using var response = await SendWithRetryAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
        {
            _accessToken = null;
            throw new MetadataProviderException(MetadataProviderFailure.Authentication, "IGDB rechazó la aplicación. Comprueba sus credenciales.");
        }
        if (!response.IsSuccessStatusCode) throw ClassifyResponse(response.StatusCode);
        var bytes = await ReadBoundedAsync(response, cancellationToken);
        try { return JsonDocument.Parse(bytes); }
        catch (JsonException exception) { throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió una respuesta no válida.", exception); }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && _tokenExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1)) return _accessToken;
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && _tokenExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1)) return _accessToken;
            using var credentials = await _credentials.GetAsync(cancellationToken);
            if (credentials is null) throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials, "Configura el Client ID y el Client Secret de IGDB para buscar en línea.");

            var secretString = new string(credentials.ClientSecret);
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = credentials.ClientId,
                ["client_secret"] = secretString,
                ["grant_type"] = "client_credentials"
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, AuthEndpoint) { Content = content };
            using var response = await SendWithRetryAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new MetadataProviderException(MetadataProviderFailure.Authentication, "IGDB rechazó las credenciales. Comprueba el Client ID y el Client Secret.");
            if (!response.IsSuccessStatusCode) throw ClassifyResponse(response.StatusCode);
            var bytes = await ReadBoundedAsync(response, cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(bytes);
                if (!document.RootElement.TryGetProperty("access_token", out var tokenProperty)
                    || tokenProperty.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(tokenProperty.GetString()))
                    throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB no devolvió un token válido.");
                _accessToken = tokenProperty.GetString();
                _tokenClientId = credentials.ClientId;
                var lifetime = document.RootElement.TryGetProperty("expires_in", out var expiresProperty) && expiresProperty.TryGetInt32(out var seconds)
                    ? Math.Clamp(seconds, 60, 86_400) : 3_600;
                _tokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(lifetime);
                return _accessToken!;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (JsonException exception)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió una respuesta de autenticación no válida.", exception);
        }
        finally { _tokenLock.Release(); }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var lease = await Scheduler.EnterAsync(cancellationToken);
            using var retryRequest = CloneRequest(request);
            HttpResponseMessage response;
            try { response = await _http.SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (HttpRequestException exception)
            {
                if (attempt >= 2) throw new MetadataProviderException(MetadataProviderFailure.Network, "No se pudo conectar con IGDB.", exception);
                await Task.Delay(TimeSpan.FromMilliseconds(300 * (attempt + 1)), cancellationToken);
                continue;
            }

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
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
                await Task.Delay(delay.Value, cancellationToken);
                continue;
            }
            return response;
        }
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var header in request.Headers) clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (request.Content is not null)
        {
            var bytes = request.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            clone.Content = new ByteArrayContent(bytes);
            foreach (var header in request.Content.Headers) clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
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

    public void ResetAccessToken()
    {
        _accessToken = null;
        _tokenClientId = null;
        _tokenExpiresAtUtc = DateTimeOffset.MinValue;
        _searchCache.Clear();
        _detailsCache.Clear();
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes) throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La respuesta de IGDB supera el tamaño permitido.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBytes) throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La respuesta de IGDB supera el tamaño permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    private static MetadataCandidate ParseCandidate(JsonElement game)
    {
        var id = GetId(game);
        var title = GetString(game, "name");
        if (id.Length == 0 || title.Length == 0) throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "IGDB devolvió un juego sin identidad o título.");
        var release = game.TryGetProperty("first_release_date", out var releaseElement) && releaseElement.TryGetInt64(out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix) : (DateTimeOffset?)null;
        var platforms = ReadNames(game, "platforms");
        var genres = ReadNames(game, "genres");
        var companies = ReadCompanies(game);
        var rating = game.TryGetProperty("rating", out var ratingElement) && ratingElement.TryGetDouble(out var number)
            ? number.ToString("0.#", CultureInfo.InvariantCulture) : null;
        var fields = new Dictionary<GameMetadataField, string?>
        {
            [GameMetadataField.Description] = GetString(game, "summary") is { Length: > 0 } summary ? summary : null,
            [GameMetadataField.ReleaseDate] = release?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            [GameMetadataField.Genres] = genres.Count == 0 ? null : string.Join(Environment.NewLine, genres),
            [GameMetadataField.Developers] = companies.Developers.Count == 0 ? null : string.Join(Environment.NewLine, companies.Developers),
            [GameMetadataField.Publishers] = companies.Publishers.Count == 0 ? null : string.Join(Environment.NewLine, companies.Publishers),
            [GameMetadataField.ProviderRating] = rating
        };
        var images = new Dictionary<MetadataImageRole, string?>();
        var cover = GetImageId(game, "cover");
        if (cover is not null)
        {
            images[MetadataImageRole.Cover] = ImageUrl(cover, "t_cover_big");
            images[MetadataImageRole.Icon] = ImageUrl(cover, "t_thumb");
        }
        var backgrounds = GetImageIds(game, "artworks").Select(imageId => ImageUrl(imageId, "t_1080p"))
            .Distinct(StringComparer.Ordinal).Take(12).ToArray();
        if (backgrounds.Length > 0) images[MetadataImageRole.Background] = backgrounds[0];
        return new MetadataCandidate("IGDB", id, title, platforms, release, fields, images, GetString(game, "version_title"))
        {
            BackgroundImageCandidates = backgrounds
        };
    }

    private static string GetString(JsonElement element, string property) => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static string GetId(JsonElement element)
    {
        if (!element.TryGetProperty("id", out var value)) return string.Empty;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var numeric)) return numeric.ToString(CultureInfo.InvariantCulture);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    }

    private static string GetReferenceId(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return string.Empty;
        if (value.ValueKind == JsonValueKind.Object) return GetId(value);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var numeric))
            return numeric.ToString(CultureInfo.InvariantCulture);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    }

    private static IReadOnlyList<string> ReadNames(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray().Select(item => GetString(item, "name")).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray();
    }

    private static (IReadOnlyList<string> Developers, IReadOnlyList<string> Publishers) ReadCompanies(JsonElement game)
    {
        if (!game.TryGetProperty("involved_companies", out var values) || values.ValueKind != JsonValueKind.Array) return ([], []);
        var developers = new List<string>(); var publishers = new List<string>();
        foreach (var item in values.EnumerateArray())
        {
            var name = item.TryGetProperty("company", out var company) ? GetString(company, "name") : string.Empty;
            if (name.Length == 0) continue;
            if (item.TryGetProperty("developer", out var developer) && developer.ValueKind == JsonValueKind.True) developers.Add(name);
            if (item.TryGetProperty("publisher", out var publisher) && publisher.ValueKind == JsonValueKind.True) publishers.Add(name);
        }
        return (developers.Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray(), publishers.Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray());
    }

    private static string? GetImageId(JsonElement game, string property, bool firstArray = false)
    {
        if (!game.TryGetProperty(property, out var value)) return null;
        if (firstArray)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0) return null;
            value = value[0];
        }
        var id = GetString(value, "image_id");
        return id.Length is > 0 and <= 128 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-') ? id : null;
    }

    private static IReadOnlyList<string> GetImageIds(JsonElement game, string property)
    {
        if (!game.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray().Select(item => GetString(item, "image_id"))
            .Where(id => id.Length is > 0 and <= 128 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
            .Distinct(StringComparer.Ordinal).Take(12).ToArray();
    }

    private static string ImageUrl(string imageId, string size) => $"https://images.igdb.com/igdb/image/upload/{size}/{imageId}.jpg";

    private static bool PlatformMatches(string? requested, IReadOnlyList<string> available)
    {
        if (string.IsNullOrWhiteSpace(requested)) return true;
        var normalized = requested.Trim();
        if (normalized.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            return available.Any(name => name.Contains("Windows", StringComparison.OrdinalIgnoreCase) || name.Equals("PC (Microsoft Windows)", StringComparison.OrdinalIgnoreCase));
        return available.Any(name => name.Contains(normalized, StringComparison.OrdinalIgnoreCase) || normalized.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _tokenLock.Dispose();
        if (_ownsHttp) _http.Dispose();
        ResetAccessToken();
    }
}

internal sealed class HttpRequestScheduler(int concurrency, TimeSpan minimumInterval)
{
    private readonly SemaphoreSlim _slots = new(concurrency, concurrency);
    private readonly SemaphoreSlim _rateLock = new(1, 1);
    private long _lastRequestTimestamp;

    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken);
        try
        {
            await _rateLock.WaitAsync(cancellationToken);
            try
            {
                if (_lastRequestTimestamp != 0)
                {
                    var elapsed = Stopwatch.GetElapsedTime(_lastRequestTimestamp);
                    var remaining = minimumInterval - elapsed;
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, cancellationToken);
                }
                _lastRequestTimestamp = Stopwatch.GetTimestamp();
            }
            finally { _rateLock.Release(); }
            return new SchedulerLease(_slots);
        }
        catch { _slots.Release(); throw; }
    }

    private sealed class SchedulerLease(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;
        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
