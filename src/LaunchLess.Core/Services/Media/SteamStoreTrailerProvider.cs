using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Media;

public sealed record SteamPlayableTrailer(
    string MediaId,
    string DisplayName,
    Uri PlayableUri,
    Uri? ThumbnailUri,
    string Format);

public sealed class SteamStoreTrailerProvider : IGameMediaProvider, IDisposable
{
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private const int MaximumTrailers = 12;
    private const string TrailerHost = "video.akamai.steamstatic.com";
    private static readonly string[] ApprovedVideoHosts =
    [
        "video.akamai.steamstatic.com",
        "video.fastly.steamstatic.com",
        "video.cloudflare.steamstatic.com",
        "cdn.akamai.steamstatic.com",
        "cdn.fastly.steamstatic.com",
        "cdn.cloudflare.steamstatic.com",
        "cdn.steamstatic.com",
        "shared.akamai.steamstatic.com",
        "shared.fastly.steamstatic.com",
        "shared.cloudflare.steamstatic.com",
        "shared.steamstatic.com",
        "steamcdn-a.akamaihd.net",
        "media.steampowered.com"
    ];
    private static readonly ConcurrentDictionary<uint, IReadOnlyList<SteamPlayableTrailer>> PlayableCache = new();
    private readonly HttpClient _http;
    private readonly SteamStoreAppSearchService _appSearch;
    private readonly bool _ownsHttp;

    public SteamStoreTrailerProvider(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LaunchLess/1.0 (+https://github.com/maualc/LaunchLess)");
        _appSearch = new SteamStoreAppSearchService(_http);
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, "Steam", StringComparison.Ordinal)
            || !uint.TryParse(context.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId)
            || appId == 0)
            throw new InvalidDataException("Steam trailers require a confirmed Steam AppID.");

        return await FindCandidatesForAppAsync(appId, cancellationToken);
    }

    internal Task<uint?> FindExactAppIdByTitleAsync(string title, CancellationToken cancellationToken) =>
        _appSearch.FindExactAppIdByTitleAsync(title, cancellationToken);

    public async Task<IReadOnlyList<SteamPlayableTrailer>> FindPlayableTrailersForAppAsync(uint appId, CancellationToken cancellationToken)
    {
        if (appId == 0) return Array.Empty<SteamPlayableTrailer>();
        if (PlayableCache.TryGetValue(appId, out var cached)) return cached;

        var appIdText = appId.ToString(CultureInfo.InvariantCulture);
        var endpoint = new Uri($"https://store.steampowered.com/api/appdetails?appids={appIdText}&cc=us&l=english");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (IsRedirect(response.StatusCode) || !response.IsSuccessStatusCode)
            return Array.Empty<SteamPlayableTrailer>();
        var payload = await ReadBoundedAsync(response, cancellationToken);
        IReadOnlyList<SteamPlayableTrailer> parsed;
        try { parsed = ParsePlayableTrailers(payload, appIdText); }
        catch (JsonException) { return Array.Empty<SteamPlayableTrailer>(); }

        if (parsed.Count > 0) PlayableCache[appId] = parsed;
        return parsed;
    }

    internal static IReadOnlyList<SteamPlayableTrailer> ParsePlayableTrailers(byte[] payload, string appId)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAppId) || parsedAppId == 0)
            return Array.Empty<SteamPlayableTrailer>();
        appId = parsedAppId.ToString(CultureInfo.InvariantCulture);
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 24 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(appId, out var app)
            || app.ValueKind != JsonValueKind.Object
            || !app.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True
            || !app.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("movies", out var movies)
            || movies.ValueKind != JsonValueKind.Array)
            return Array.Empty<SteamPlayableTrailer>();

        var result = new List<SteamPlayableTrailer>(Math.Min(MaximumTrailers, movies.GetArrayLength()));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var movie in movies.EnumerateArray())
        {
            var mediaId = ReadMediaId(movie);
            if (string.IsNullOrEmpty(mediaId) || seen.Contains(mediaId)) continue;

            var displayName = movie.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(displayName)) displayName = $"Steam trailer {result.Count + 1}";
            if (displayName.Length > 160) displayName = displayName[..160];

            Uri? thumb = null;
            if (movie.TryGetProperty("thumbnail", out var thumbEl) && thumbEl.ValueKind == JsonValueKind.String)
                thumb = NormalizeApprovedVideoUri(thumbEl.GetString());

            // Prefer direct MP4/WebM, then HLS (.m3u8, works in every FFmpeg/libmpv without libxml2), then DASH (.mpd).
            (Uri? Uri, string Format) chosen = default;
            if (movie.TryGetProperty("mp4", out var mp4Obj) && mp4Obj.ValueKind == JsonValueKind.Object)
            {
                var u = TryReadQualityUri(mp4Obj, "max") ?? TryReadQualityUri(mp4Obj, "480");
                if (u is not null) chosen = (u, "mp4");
            }
            if (chosen.Uri is null && movie.TryGetProperty("webm", out var webmObj) && webmObj.ValueKind == JsonValueKind.Object)
            {
                var u = TryReadQualityUri(webmObj, "max") ?? TryReadQualityUri(webmObj, "480");
                if (u is not null) chosen = (u, "webm");
            }
            if (chosen.Uri is null && movie.TryGetProperty("hls_h264", out var hlsEl) && hlsEl.ValueKind == JsonValueKind.String)
            {
                var u = NormalizeApprovedVideoUri(hlsEl.GetString());
                if (u is not null) chosen = (u, "hls");
            }
            if (chosen.Uri is null && movie.TryGetProperty("dash_h264", out var dashEl) && dashEl.ValueKind == JsonValueKind.String)
            {
                var u = NormalizeApprovedVideoUri(dashEl.GetString());
                if (u is not null) chosen = (u, "dash");
            }
            if (chosen.Uri is null) continue;

            seen.Add(mediaId);
            result.Add(new SteamPlayableTrailer(mediaId, displayName, chosen.Uri, thumb, chosen.Format ?? "mp4"));
            if (result.Count == MaximumTrailers) break;
        }
        return result;
    }

    private static Uri? TryReadQualityUri(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String
            ? NormalizeApprovedVideoUri(prop.GetString())
            : null;

    private static Uri? NormalizeApprovedVideoUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed[7..];
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        return ApprovedVideoHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase) ? uri : null;
    }

    internal async Task<IReadOnlyList<MediaCandidate>> FindCandidatesForAppAsync(uint appId, CancellationToken cancellationToken)
    {
        if (appId == 0) throw new ArgumentOutOfRangeException(nameof(appId));
        var appIdText = appId.ToString(CultureInfo.InvariantCulture);
        var endpoint = new Uri($"https://store.steampowered.com/api/appdetails?appids={appIdText}&cc=us&l=english");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (IsRedirect(response.StatusCode))
            throw new InvalidDataException("Steam returned an unexpected redirect while looking up trailers.");
        response.EnsureSuccessStatusCode();
        var payload = await ReadBoundedAsync(response, cancellationToken);
        try { return ParseCandidates(payload, appIdText); }
        catch (JsonException exception) { throw new InvalidDataException("Steam returned an invalid trailer list.", exception); }
    }

    internal static IReadOnlyList<MediaCandidate> ParseCandidates(byte[] payload, MediaQueryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ParseCandidates(payload, context.ExternalProductId);
    }

    internal static IReadOnlyList<MediaCandidate> ParseCandidates(byte[] payload, string appId)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAppId) || parsedAppId == 0)
            return Array.Empty<MediaCandidate>();
        appId = parsedAppId.ToString(CultureInfo.InvariantCulture);
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 24 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(appId, out var app)
            || app.ValueKind != JsonValueKind.Object
            || !app.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True
            || !app.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("movies", out var movies)
            || movies.ValueKind != JsonValueKind.Array)
            return Array.Empty<MediaCandidate>();

        var candidates = new List<MediaCandidate>(Math.Min(MaximumTrailers, movies.GetArrayLength()));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var movie in movies.EnumerateArray())
        {
            var mediaId = ReadMediaId(movie);
            if (string.IsNullOrEmpty(mediaId) || seen.Contains(mediaId)) continue;
            var displayName = movie.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString()?.Trim() : null;
            var manifestText = movie.TryGetProperty("dash_h264", out var dash) && dash.ValueKind == JsonValueKind.String
                ? dash.GetString() : null;
            if (!Uri.TryCreate(manifestText, UriKind.Absolute, out var manifest)
                || !IsApprovedManifestUri(manifest, appId)) continue;

            seen.Add(mediaId);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = $"Steam trailer {candidates.Count + 1}";
            if (displayName.Length > 160) displayName = displayName[..160];
            candidates.Add(new MediaCandidate(GameMediaKind.Trailer, "Steam", appId,
                mediaId, manifest, candidates.Count, displayName));
            if (candidates.Count == MaximumTrailers) break;
        }
        return candidates;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    internal static Uri? GetDashFallbackUri(string? source)
    {
        var hls = NormalizeApprovedVideoUri(source);
        if (hls is null || !hls.AbsolutePath.EndsWith("/hls_264_master.m3u8", StringComparison.Ordinal)) return null;

        var parts = hls.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6 || !IsDigits(parts[1])) return null;

        var dash = new Uri(hls, "dash_h264.mpd" + hls.Query);
        return IsApprovedManifestUri(dash, parts[1]) ? dash : null;
    }

    internal static bool IsApprovedManifestUri(Uri uri, string appId)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443
            || uri.HostNameType != UriHostNameType.Dns || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment) || !string.Equals(uri.IdnHost, TrailerHost, StringComparison.OrdinalIgnoreCase)
            || uri.Query.Length > 80 || !IsApprovedTimestampQuery(uri.Query)) return false;

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 6
            && parts[0] == "store_trailers"
            && string.Equals(parts[1], appId, StringComparison.Ordinal)
            && IsDigits(parts[2])
            && parts[3].Length == 40 && parts[3].All(Uri.IsHexDigit)
            && IsDigits(parts[4])
            && string.Equals(parts[5], "dash_h264.mpd", StringComparison.Ordinal);
    }

    internal static bool IsApprovedSegmentUri(Uri uri, Uri manifestUri, string appId)
    {
        if (!IsApprovedManifestUri(manifestUri, appId) || !uri.IsAbsoluteUri || !manifestUri.IsAbsoluteUri
            || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443
            || !string.Equals(uri.IdnHost, TrailerHost, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)
            || uri.Query.Length > 80 || !IsApprovedTimestampQuery(uri.Query)) return false;
        var manifestDirectory = manifestUri.AbsolutePath[..(manifestUri.AbsolutePath.LastIndexOf('/') + 1)];
        if (!uri.AbsolutePath.StartsWith(manifestDirectory + "dash_h264/", StringComparison.Ordinal)) return false;
        var suffix = uri.AbsolutePath[(manifestDirectory.Length + "dash_h264/".Length)..];
        return Regex.IsMatch(suffix, @"^(?:init-stream\d+|chunk-stream\d+-\d{5})\.m4s$", RegexOptions.CultureInvariant);
    }

    private static bool IsApprovedTimestampQuery(string query) => query.Length == 0
        || query.StartsWith("?t=", StringComparison.Ordinal)
            && query.Length is > 3 and <= 80
            && IsDigits(query[3..]);

    private static bool IsDigits(string value) => value.Length is > 0 and <= 20 && value.All(char.IsAsciiDigit);

    private static string? ReadMediaId(JsonElement movie)
    {
        if (movie.ValueKind != JsonValueKind.Object || !movie.TryGetProperty("id", out var id)) return null;
        var value = id.ValueKind switch
        {
            JsonValueKind.Number when id.TryGetInt64(out var number) && number > 0 => number.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String => id.GetString(),
            _ => null
        };
        return !string.IsNullOrWhiteSpace(value) && value.Length <= 24 && value.All(char.IsAsciiDigit) ? value : null;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("Steam's trailer list exceeds the allowed response size.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("Steam's trailer list exceeds the allowed response size.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
