using LauncherLess.Desktop.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services.Media;

internal static partial class MusicArtworkService
{
    private const int MaximumCacheEntries = 64;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly SemaphoreSlim MusicBrainzGate = new(1);
    private static readonly ConcurrentDictionary<CacheKey, BitmapSource> Cache = new();
    private static long _lastMusicBrainzSearch;

    private readonly record struct CacheKey(string Path, long LastWriteUtcTicks, bool Online);

    static MusicArtworkService()
    {
        var version = typeof(MusicArtworkService).Assembly.GetName().Version?.ToString(3) ?? "1";
        Client.DefaultRequestHeaders.UserAgent.ParseAdd($"LauncherLess/{version} (+https://github.com/maualc/LauncherLess)");
    }

    public static async Task<BitmapSource?> LoadAsync(LocalMusicTrack track, bool online, CancellationToken cancellationToken)
    {
        if (track.IsAmbient || !track.IsAvailable) return null;

        var cacheKey = BuildCacheKey(track.Path, online);
        if (cacheKey is { } key && Cache.TryGetValue(key, out var cached)) return cached;
        if (!online && cacheKey is { } offlineKey && Cache.TryGetValue(offlineKey with { Online = false }, out var embeddedCached))
            return embeddedCached;

        var tags = AudioTagReader.ReadArtwork(track.Path);
        if (Decode(tags.Picture) is { } embedded)
        {
            StoreCache(cacheKey, embedded);
            return embedded;
        }
        if (!online || SearchTerms(track, tags.Track) is not { } terms) return null;

        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(TimeSpan.FromSeconds(14));
        var token = overall.Token;

        var cover = await TryLoadFromMusicBrainzAsync(terms.Artist, terms.Title, tags.Album, token).ConfigureAwait(false)
            ?? await TryLoadFromItunesAsync(terms.Artist, terms.Title, tags.Album, token).ConfigureAwait(false)
            ?? await TryLoadFromDeezerAsync(terms.Artist, terms.Title, tags.Album, token).ConfigureAwait(false);

        if (cover is not null) StoreCache(cacheKey, cover);
        return cover;
    }

    private static CacheKey? BuildCacheKey(string path, bool online)
    {
        try
        {
            var normalized = Path.GetFullPath(path).ToUpperInvariant();
            var ticks = File.GetLastWriteTimeUtc(path).Ticks;
            return new CacheKey(normalized, ticks, online);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void StoreCache(CacheKey? key, BitmapSource image)
    {
        if (key is not { } valid) return;
        if (Cache.Count >= MaximumCacheEntries) Cache.Clear();
        Cache[valid] = image;
    }

    private static async Task<BitmapSource?> TryLoadFromMusicBrainzAsync(string artist, string title, string? album, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        try
        {
            var query = $"recording:\"{EscapeQuery(title)}\" AND artist:\"{EscapeQuery(artist)}\" AND status:official";
            var uri = $"https://musicbrainz.org/ws/2/recording/?fmt=json&limit=15&query={Uri.EscapeDataString(query)}";
            using var result = await SearchMusicBrainzAsync(uri, token).ConfigureAwait(false);
            if (result is null) return null;
            foreach (var location in FindCoverLocations(result.RootElement, artist, title, album))
            {
                token.ThrowIfCancellationRequested();
                var entity = location.IsReleaseGroup ? "release-group" : "release";
                var coverUri = new Uri($"https://coverartarchive.org/{entity}/{location.Id:D}/front-250");
                if (await DownloadAndDecodeImageAsync(coverUri, token).ConfigureAwait(false) is { } cover)
                    return cover;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
            or InvalidOperationException or FormatException) { }
        return null;
    }

    private static async Task<BitmapSource?> TryLoadFromItunesAsync(string artist, string title, string? album, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        try
        {
            var term = $"{artist} {title}";
            var uri = $"https://itunes.apple.com/search?media=music&entity=song&limit=10&term={Uri.EscapeDataString(term)}";
            using var result = await GetJsonAsync(uri, token).ConfigureAwait(false);
            if (result is null) return null;
            foreach (var coverUri in FindItunesArtworkUrls(result.RootElement, artist, title, album))
            {
                token.ThrowIfCancellationRequested();
                if (await DownloadAndDecodeImageAsync(coverUri, token).ConfigureAwait(false) is { } cover)
                    return cover;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
            or InvalidOperationException or FormatException) { }
        return null;
    }

    private static async Task<BitmapSource?> TryLoadFromDeezerAsync(string artist, string title, string? album, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        try
        {
            var term = $"{artist} {title}";
            var uri = $"https://api.deezer.com/search?limit=10&q={Uri.EscapeDataString(term)}";
            using var result = await GetJsonAsync(uri, token).ConfigureAwait(false);
            if (result is null) return null;
            foreach (var coverUri in FindDeezerArtworkUrls(result.RootElement, artist, title, album))
            {
                token.ThrowIfCancellationRequested();
                if (await DownloadAndDecodeImageAsync(coverUri, token).ConfigureAwait(false) is { } cover)
                    return cover;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
            or InvalidOperationException or FormatException) { }
        return null;
    }

    private static async Task<BitmapSource?> DownloadAndDecodeImageAsync(Uri uri, CancellationToken token)
    {
        using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > AudioTagReader.MaximumArtworkBytes) return null;
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(stream, AudioTagReader.MaximumArtworkBytes, token).ConfigureAwait(false);
        return Decode(bytes);
    }

    private static async Task<JsonDocument?> GetJsonAsync(string uri, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(stream, 1024 * 1024, token).ConfigureAwait(false);
        return bytes is null ? null : JsonDocument.Parse(bytes);
    }

    internal static IEnumerable<CoverLocation> FindCoverLocations(JsonElement result, string artist, string title, string? albumTag)
    {
        if (!result.TryGetProperty("recordings", out var recordings) || recordings.ValueKind != JsonValueKind.Array) return [];
        var matchingRecordings = recordings.EnumerateArray().Where(recording =>
            TitleMatchesCore(ReadString(recording, "title"), title)
            && recording.TryGetProperty("artist-credit", out var credits)
            && credits.ValueKind == JsonValueKind.Array
            && credits.EnumerateArray().Any(credit => ArtistMatches(ReadString(credit, "name"), artist)))
            .ToArray();
        var candidates = matchingRecordings
            .Where(recording => recording.TryGetProperty("releases", out var rels) && rels.ValueKind == JsonValueKind.Array)
            .SelectMany(recording => recording.GetProperty("releases").EnumerateArray()
                .Where(release => ReadString(release, "status") is not { } status
                    || string.Equals(status, "Official", StringComparison.OrdinalIgnoreCase))
                .Select(release => new CoverCandidate(
                    ReadString(recording, "id"), ReadString(release, "id"),
                    release.TryGetProperty("release-group", out var group) ? ReadString(group, "id") : null,
                    MusicTrackTitleCleaner.Clean(ReadString(release, "title")).Normalize(),
                    recording.TryGetProperty("length", out var length) && length.ValueKind == JsonValueKind.Number
                        && length.TryGetInt32(out var duration) ? duration : null)))
            .Where(item => item.Recording is not null && item.Album.Length > 0)
            .ToArray();

        var album = MusicTrackTitleCleaner.Clean(albumTag).Normalize();
        if (album.Length > 0)
            candidates = candidates.Where(item => string.Equals(item.Album, album, StringComparison.OrdinalIgnoreCase)).ToArray();

        var recordingCount = candidates.Select(item => item.Recording).Distinct().Count();
        if (recordingCount > 1)
        {
            // The same track can have separate recording IDs across editions of one album.
            var commonAlbums = candidates.GroupBy(item => item.Album, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Select(item => item.Recording).Distinct().Count() == recordingCount)
                .Take(2).ToArray();
            if (commonAlbums.Length != 1) return [];
            candidates = commonAlbums[0].ToArray();
            if (candidates.Any(item => item.Duration is null or <= 0)) return [];
            var lengths = candidates.Select(item => item.Duration!.Value).ToArray();
            if (lengths.Max() - lengths.Min() > 2000) return [];
        }

        return candidates.OrderByDescending(item => Matches(item.Album, title))
            .SelectMany(item => new[]
            {
                new CoverLocation(Guid.TryParse(item.ReleaseGroup, out var group) ? group : Guid.Empty, IsReleaseGroup: true),
                new CoverLocation(Guid.TryParse(item.Release, out var release) ? release : Guid.Empty, IsReleaseGroup: false)
            })
            .Where(location => location.Id != Guid.Empty)
            .Distinct().Take(6);
    }

    internal static IEnumerable<Uri> FindItunesArtworkUrls(JsonElement result, string artist, string title, string? albumTag)
    {
        if (!result.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var album = MusicTrackTitleCleaner.Clean(albumTag).Normalize();
        var scored = new List<(int Score, int Order, Uri HighRes, Uri? Fallback)>();
        var index = 0;
        foreach (var item in results.EnumerateArray())
        {
            index++;
            var candidateArtist = ReadString(item, "artistName");
            var candidateTitle = ReadString(item, "trackName");
            var candidateAlbum = ReadString(item, "collectionName");
            var rawArtwork = ReadString(item, "artworkUrl100") ?? ReadString(item, "artworkUrl60");
            if (string.IsNullOrWhiteSpace(rawArtwork)) continue;
            if (!TryCreateAllowedArtworkUri(rawArtwork, ".mzstatic.com", out var originalUri)) continue;

            var score = ScoreCatalogMatch(candidateArtist, candidateTitle, candidateAlbum, artist, title, album);
            if (score <= 0) continue;

            var upgradedText = ItunesArtworkSizeRegex().Replace(originalUri.AbsoluteUri, "/300x300bb.");
            var highResUri = TryCreateAllowedArtworkUri(upgradedText, ".mzstatic.com", out var upgraded) ? upgraded : originalUri;
            scored.Add((score, index, highResUri, highResUri == originalUri ? null : originalUri));
        }

        return scored
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Order)
            .SelectMany(entry => entry.Fallback is null ? new[] { entry.HighRes } : new[] { entry.HighRes, entry.Fallback })
            .Distinct()
            .Take(4);
    }

    internal static IEnumerable<Uri> FindDeezerArtworkUrls(JsonElement result, string artist, string title, string? albumTag)
    {
        if (!result.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        var album = MusicTrackTitleCleaner.Clean(albumTag).Normalize();
        var scored = new List<(int Score, int Order, Uri Artwork)>();
        var index = 0;
        foreach (var item in items.EnumerateArray())
        {
            index++;
            var candidateArtist = item.TryGetProperty("artist", out var artistObj) && artistObj.ValueKind == JsonValueKind.Object
                ? ReadString(artistObj, "name")
                : null;
            var candidateTitle = ReadString(item, "title");
            var candidateShortTitle = ReadString(item, "title_short");
            string? candidateAlbum = null;
            string? rawArtwork = null;
            if (item.TryGetProperty("album", out var albumObj) && albumObj.ValueKind == JsonValueKind.Object)
            {
                candidateAlbum = ReadString(albumObj, "title");
                rawArtwork = ReadString(albumObj, "cover_medium") ?? ReadString(albumObj, "cover_big") ?? ReadString(albumObj, "cover");
            }
            if (string.IsNullOrWhiteSpace(rawArtwork)) continue;
            if (!TryCreateAllowedArtworkUri(rawArtwork, ".dzcdn.net", out var artworkUri)) continue;

            var score = ScoreCatalogMatch(candidateArtist, candidateTitle, candidateAlbum, artist, title, album);
            if (score <= 0 && !string.IsNullOrWhiteSpace(candidateShortTitle))
            {
                var shortScore = ScoreCatalogMatch(candidateArtist, candidateShortTitle, candidateAlbum, artist, title, album);
                if (shortScore > 0) score = Math.Max(1, shortScore - 15);
            }
            if (score <= 0) continue;

            scored.Add((score, index, artworkUri));
        }

        return scored
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Order)
            .Select(entry => entry.Artwork)
            .Distinct()
            .Take(4);
    }

    private static int ScoreCatalogMatch(
        string? candidateArtist,
        string? candidateTitle,
        string? candidateAlbum,
        string targetArtist,
        string targetTitle,
        string targetAlbum)
    {
        if (string.IsNullOrWhiteSpace(candidateArtist) || string.IsNullOrWhiteSpace(candidateTitle)) return 0;

        var artistScore = ScoreArtistMatch(candidateArtist, targetArtist);
        if (artistScore <= 0) return 0;

        var titleScore = ScoreTitleMatch(candidateTitle, targetTitle);
        if (titleScore <= 0) return 0;

        var score = artistScore + titleScore;
        if (!string.IsNullOrWhiteSpace(targetAlbum) && !string.IsNullOrWhiteSpace(candidateAlbum)
            && Matches(candidateAlbum, targetAlbum))
            score += 35;

        // Avoid karaoke/tribute/ringtone covers unless the user's track explicitly asks for them.
        if (HasUnrequestedVariant(candidateTitle, candidateArtist, targetTitle, targetArtist, BlockedVariantRegex()))
            return 0;

        // Prefer the original recording over remixes/acoustic/live editions unless requested.
        if (HasUnrequestedVariant(candidateTitle, candidateAlbum, targetTitle, targetAlbum, AlternateVersionRegex()))
            score -= 40;

        return Math.Max(1, score);
    }

    private static int ScoreArtistMatch(string candidateArtist, string targetArtist)
    {
        var normCandidate = NormalizeForMatch(StripCollaborators(candidateArtist));
        var normTarget = NormalizeForMatch(StripCollaborators(targetArtist));
        if (normCandidate.Length == 0 || normTarget.Length == 0) return 0;
        if (string.Equals(normCandidate, normTarget, StringComparison.OrdinalIgnoreCase)) return 100;

        var candidateParts = SplitArtistTokens(candidateArtist);
        var targetParts = SplitArtistTokens(targetArtist);
        if (targetParts.Length > 0 && candidateParts.Any(part => targetParts.Any(t => string.Equals(part, t, StringComparison.OrdinalIgnoreCase))))
            return 85;
        return 0;
    }

    private static bool ArtistMatches(string? candidateArtist, string targetArtist) =>
        !string.IsNullOrWhiteSpace(candidateArtist) && ScoreArtistMatch(candidateArtist, targetArtist) > 0;

    private static int ScoreTitleMatch(string candidateTitle, string targetTitle)
    {
        var exactCandidate = NormalizeForMatch(candidateTitle);
        var exactTarget = NormalizeForMatch(targetTitle);
        if (exactCandidate.Length == 0 || exactTarget.Length == 0) return 0;
        if (string.Equals(exactCandidate, exactTarget, StringComparison.OrdinalIgnoreCase)) return 120;

        var coreCandidate = NormalizeForMatch(StripCollaborators(candidateTitle));
        var coreTarget = NormalizeForMatch(StripCollaborators(targetTitle));
        if (coreCandidate.Length > 0 && string.Equals(coreCandidate, coreTarget, StringComparison.OrdinalIgnoreCase))
            return 110;

        var baseCandidate = NormalizeForMatch(StripTrailingParentheticals(StripCollaborators(candidateTitle)));
        var baseTarget = NormalizeForMatch(StripTrailingParentheticals(StripCollaborators(targetTitle)));
        if (baseCandidate.Length > 0 && string.Equals(baseCandidate, baseTarget, StringComparison.OrdinalIgnoreCase))
            return 90;

        return 0;
    }

    private static bool TitleMatchesCore(string? candidateTitle, string targetTitle)
    {
        if (string.IsNullOrWhiteSpace(candidateTitle)) return false;
        if (Matches(candidateTitle, targetTitle)) return true;
        var coreCandidate = NormalizeForMatch(StripCollaborators(candidateTitle));
        var coreTarget = NormalizeForMatch(StripCollaborators(targetTitle));
        return coreCandidate.Length > 0 && string.Equals(coreCandidate, coreTarget, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasUnrequestedVariant(string? candidateA, string? candidateB, string targetA, string? targetB, Regex pattern)
    {
        var candidateHas = (!string.IsNullOrWhiteSpace(candidateA) && pattern.IsMatch(candidateA))
            || (!string.IsNullOrWhiteSpace(candidateB) && pattern.IsMatch(candidateB));
        if (!candidateHas) return false;
        var targetHas = pattern.IsMatch(targetA) || (!string.IsNullOrWhiteSpace(targetB) && pattern.IsMatch(targetB));
        return !targetHas;
    }

    private static string[] SplitArtistTokens(string value) =>
        ArtistSeparatorRegex()
            .Split(StripCollaborators(value))
            .Select(NormalizeForMatch)
            .Where(token => token.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string StripCollaborators(string value)
    {
        var cleaned = BracketedCollaboratorRegex().Replace(value, " ");
        cleaned = TrailingCollaboratorRegex().Replace(cleaned, string.Empty);
        return cleaned.Trim();
    }

    private static string StripTrailingParentheticals(string value)
    {
        var current = value.Trim();
        var previous = string.Empty;
        while (!string.Equals(current, previous, StringComparison.Ordinal))
        {
            previous = current;
            current = TrailingParentheticalRegex().Replace(current, string.Empty).Trim();
        }
        return current;
    }

    private static string NormalizeForMatch(string? value)
    {
        var cleaned = MusicTrackTitleCleaner.Clean(value);
        if (cleaned.Length == 0) return string.Empty;
        var decomposed = cleaned.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var previousSpace = true;
        foreach (var ch in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
                previousSpace = false;
            }
            else if (!previousSpace)
            {
                builder.Append(' ');
                previousSpace = true;
            }
        }
        return builder.ToString().Trim();
    }

    private static bool TryCreateAllowedArtworkUri(string rawUrl, string requiredHostSuffix, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!parsed.Host.EndsWith(requiredHostSuffix, StringComparison.OrdinalIgnoreCase)) return false;
        uri = parsed;
        return true;
    }

    internal readonly record struct CoverLocation(Guid Id, bool IsReleaseGroup);
    private sealed record CoverCandidate(string? Recording, string? Release, string? ReleaseGroup, string Album, int? Duration);

    private static async Task<JsonDocument?> SearchMusicBrainzAsync(string uri, CancellationToken token)
    {
        await MusicBrainzGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_lastMusicBrainzSearch != 0)
            {
                var delay = TimeSpan.FromMilliseconds(1050) - Stopwatch.GetElapsedTime(_lastMusicBrainzSearch);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
            }
            _lastMusicBrainzSearch = Stopwatch.GetTimestamp();
            return await GetJsonAsync(uri, token).ConfigureAwait(false);
        }
        finally { MusicBrainzGate.Release(); }
    }

    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, int maximum, CancellationToken token)
    {
        using var content = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (content.Length + read > maximum) return null;
            content.Write(buffer, 0, read);
        }
        return content.ToArray();
    }

    internal static (string Artist, string Title)? SearchTerms(LocalMusicTrack track, AudioTrackTags tags)
    {
        var artist = MusicTrackTitleCleaner.Clean(tags.Artist);
        var title = MusicTrackTitleCleaner.Clean(tags.Title);
        var fromFile = MusicTrackTitleCleaner.Clean(MusicTrackTitleCleaner.GetFileNameTitle(track.Path));
        var candidates = new[] { title, fromFile };
        foreach (var candidate in candidates)
        {
            var separator = candidate.IndexOf(" - ", StringComparison.Ordinal);
            if (separator <= 0) continue;
            var prefix = candidate[..separator].Trim();
            if (artist.Length == 0) artist = prefix;
            if (title.Length == 0 || (candidate == title && Matches(prefix, artist)))
                title = candidate[(separator + 3)..].Trim();
        }
        artist = StripCollaborators(artist);
        title = SoundtrackSuffix().Replace(title, "").Trim();
        title = StripCollaborators(title);
        return artist.Length > 0 && title.Length > 0 ? (artist, title) : null;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Matches(string? value, string target) =>
        string.Equals(MusicTrackTitleCleaner.Clean(value).Normalize(), target.Normalize(), StringComparison.OrdinalIgnoreCase);

    private static string EscapeQuery(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    internal static BitmapSource? Decode(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 8) return null;
        var jpeg = bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF });
        var png = bytes.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        if (!jpeg && !png) return null;
        try
        {
            using var source = new MemoryStream(bytes, writable: false);
            var frame = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if (frame.PixelWidth is < 1 or > 4096 || frame.PixelHeight is < 1 or > 4096) return null;
            source.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = source;
            // Keep at least 250px on the shorter side when available so trimming letterbox bars and square-cropping stays crisp.
            var minSide = Math.Min(frame.PixelWidth, frame.PixelHeight);
            var maxSide = Math.Max(frame.PixelWidth, frame.PixelHeight);
            if (minSide > 250 || maxSide > 640)
            {
                var scale = Math.Min(250.0 / Math.Max(1, minSide), 640.0 / Math.Max(1, maxSide));
                if (frame.PixelWidth >= frame.PixelHeight)
                    image.DecodePixelWidth = Math.Max(1, (int)Math.Round(frame.PixelWidth * scale));
                else
                    image.DecodePixelHeight = Math.Max(1, (int)Math.Round(frame.PixelHeight * scale));
            }
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return NormalizeSquareCover(image);
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static BitmapSource NormalizeSquareCover(BitmapSource image)
    {
        var width = image.PixelWidth;
        var height = image.PixelHeight;
        if (width < 8 || height < 8) return image;

        BitmapSource bgra = image.Format == PixelFormats.Bgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

        var stride = width * 4;
        var pixels = new byte[height * stride];
        bgra.CopyPixels(pixels, stride, 0);

        var left = 0;
        var top = 0;
        var right = width - 1;
        var bottom = height - 1;

        TrimTransparentMargins(pixels, width, height, ref left, ref top, ref right, ref bottom);
        TrimSymmetricBars(pixels, width, ref left, ref top, ref right, ref bottom);

        var trimmedWidth = right - left + 1;
        var trimmedHeight = bottom - top + 1;
        var side = Math.Min(trimmedWidth, trimmedHeight);
        var cropX = left + (trimmedWidth - side) / 2;
        var cropY = top + (trimmedHeight - side) / 2;

        var needsDpiFix = Math.Abs(image.DpiX - 96) > 0.5 || Math.Abs(image.DpiY - 96) > 0.5;
        if (cropX == 0 && cropY == 0 && side == width && side == height && !needsDpiFix)
            return image;

        var croppedStride = side * 4;
        var cropped = new byte[side * croppedStride];
        for (var row = 0; row < side; row++)
            Buffer.BlockCopy(pixels, (cropY + row) * stride + cropX * 4, cropped, row * croppedStride, croppedStride);

        var normalized = BitmapSource.Create(side, side, 96, 96, PixelFormats.Bgra32, null, cropped, croppedStride);
        normalized.Freeze();
        return normalized;
    }

    private static void TrimTransparentMargins(byte[] pixels, int width, int height, ref int left, ref int top, ref int right, ref int bottom)
    {
        var stride = width * 4;
        var newTop = top;
        while (newTop <= bottom && IsTransparentRow(pixels, stride, newTop, left, right)) newTop++;
        var newBottom = bottom;
        while (newBottom >= newTop && IsTransparentRow(pixels, stride, newBottom, left, right)) newBottom--;
        if (newBottom - newTop + 1 < 8) return;

        var newLeft = left;
        while (newLeft <= right && IsTransparentColumn(pixels, stride, newLeft, newTop, newBottom)) newLeft++;
        var newRight = right;
        while (newRight >= newLeft && IsTransparentColumn(pixels, stride, newRight, newTop, newBottom)) newRight--;
        if (newRight - newLeft + 1 < 8) return;

        left = newLeft;
        top = newTop;
        right = newRight;
        bottom = newBottom;
    }

    private static bool IsTransparentRow(byte[] pixels, int stride, int y, int left, int right)
    {
        var count = right - left + 1;
        var maxOpaque = Math.Max(0, count / 50); // allow up to 2% noise pixels
        var opaque = 0;
        var rowOffset = y * stride;
        for (var x = left; x <= right; x++)
        {
            if (pixels[rowOffset + x * 4 + 3] >= 24 && ++opaque > maxOpaque) return false;
        }
        return true;
    }

    private static bool IsTransparentColumn(byte[] pixels, int stride, int x, int top, int bottom)
    {
        var count = bottom - top + 1;
        var maxOpaque = Math.Max(0, count / 50);
        var opaque = 0;
        var xOffset = x * 4 + 3;
        for (var y = top; y <= bottom; y++)
        {
            if (pixels[y * stride + xOffset] >= 24 && ++opaque > maxOpaque) return false;
        }
        return true;
    }

    private static void TrimSymmetricBars(byte[] pixels, int width, ref int left, ref int top, ref int right, ref int bottom)
    {
        var stride = width * 4;
        var h = bottom - top + 1;
        var w = right - left + 1;

        // Horizontal letterbox bars (top & bottom, e.g. 16:9 thumbnail embedded inside 4:3 or 1:1).
        if (h >= 24 && TryGetUniformRowColor(pixels, stride, top, left, right, out var topB, out var topG, out var topR)
            && IsUniformRowColor(pixels, stride, bottom, left, right, topB, topG, topR))
        {
            var topBars = 0;
            while (top + topBars <= bottom && IsUniformRowColor(pixels, stride, top + topBars, left, right, topB, topG, topR))
                topBars++;
            var bottomBars = 0;
            while (bottom - bottomBars >= top + topBars && IsUniformRowColor(pixels, stride, bottom - bottomBars, left, right, topB, topG, topR))
                bottomBars++;

            var minBar = Math.Max(3, (int)(h * 0.04));
            var maxDelta = Math.Max(4, (int)(Math.Max(topBars, bottomBars) * 0.25));
            var remaining = h - topBars - bottomBars;
            if (topBars >= minBar && bottomBars >= minBar
                && Math.Abs(topBars - bottomBars) <= maxDelta
                && remaining >= Math.Max(16, (int)(h * 0.45)))
            {
                top += topBars;
                bottom -= bottomBars;
                h = remaining;
            }
        }

        // Vertical pillarbox bars (left & right).
        if (w >= 24 && TryGetUniformColumnColor(pixels, stride, left, top, bottom, out var leftB, out var leftG, out var leftR)
            && IsUniformColumnColor(pixels, stride, right, top, bottom, leftB, leftG, leftR))
        {
            var leftBars = 0;
            while (left + leftBars <= right && IsUniformColumnColor(pixels, stride, left + leftBars, top, bottom, leftB, leftG, leftR))
                leftBars++;
            var rightBars = 0;
            while (right - rightBars >= left + leftBars && IsUniformColumnColor(pixels, stride, right - rightBars, top, bottom, leftB, leftG, leftR))
                rightBars++;

            var minBar = Math.Max(3, (int)(w * 0.04));
            var maxDelta = Math.Max(4, (int)(Math.Max(leftBars, rightBars) * 0.25));
            var remaining = w - leftBars - rightBars;
            if (leftBars >= minBar && rightBars >= minBar
                && Math.Abs(leftBars - rightBars) <= maxDelta
                && remaining >= Math.Max(16, (int)(w * 0.45)))
            {
                left += leftBars;
                right -= rightBars;
            }
        }
    }

    private static bool TryGetUniformRowColor(byte[] pixels, int stride, int y, int left, int right, out byte b, out byte g, out byte r)
    {
        var mid = left + (right - left) / 2;
        var offset = y * stride + mid * 4;
        b = pixels[offset];
        g = pixels[offset + 1];
        r = pixels[offset + 2];
        if (pixels[offset + 3] < 240) return false;
        return IsUniformRowColor(pixels, stride, y, left, right, b, g, r);
    }

    private static bool IsUniformRowColor(byte[] pixels, int stride, int y, int left, int right, byte refB, byte refG, byte refR)
    {
        const int tolerance = 20;
        var count = right - left + 1;
        var maxOutliers = Math.Max(1, count / 33); // allow up to ~3% JPEG noise pixels
        var outliers = 0;
        var rowOffset = y * stride;
        for (var x = left; x <= right; x++)
        {
            var i = rowOffset + x * 4;
            if (pixels[i + 3] < 240
                || Math.Abs(pixels[i] - refB) > tolerance
                || Math.Abs(pixels[i + 1] - refG) > tolerance
                || Math.Abs(pixels[i + 2] - refR) > tolerance)
            {
                if (++outliers > maxOutliers) return false;
            }
        }
        return true;
    }

    private static bool TryGetUniformColumnColor(byte[] pixels, int stride, int x, int top, int bottom, out byte b, out byte g, out byte r)
    {
        var mid = top + (bottom - top) / 2;
        var offset = mid * stride + x * 4;
        b = pixels[offset];
        g = pixels[offset + 1];
        r = pixels[offset + 2];
        if (pixels[offset + 3] < 240) return false;
        return IsUniformColumnColor(pixels, stride, x, top, bottom, b, g, r);
    }

    private static bool IsUniformColumnColor(byte[] pixels, int stride, int x, int top, int bottom, byte refB, byte refG, byte refR)
    {
        const int tolerance = 20;
        var count = bottom - top + 1;
        var maxOutliers = Math.Max(1, count / 33);
        var outliers = 0;
        var xOffset = x * 4;
        for (var y = top; y <= bottom; y++)
        {
            var i = y * stride + xOffset;
            if (pixels[i + 3] < 240
                || Math.Abs(pixels[i] - refB) > tolerance
                || Math.Abs(pixels[i + 1] - refG) > tolerance
                || Math.Abs(pixels[i + 2] - refR) > tolerance)
            {
                if (++outliers > maxOutliers) return false;
            }
        }
        return true;
    }

    [GeneratedRegex(@"\s+(?:GTA\s*(?:6|VI)|Grand Theft Auto\s*(?:6|VI))\s+Soundtrack$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SoundtrackSuffix();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+[^\)\]]+[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketedCollaboratorRegex();

    [GeneratedRegex(@"\s+(?:feat\.?|ft\.?|featuring|with)\s+.+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingCollaboratorRegex();

    [GeneratedRegex(@"\s*[\(\[][^\)\]]+[\)\]]$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingParentheticalRegex();

    [GeneratedRegex(@"\s*(?:,|&|\band\b|\bwith\b|\bx\b|/|\+|;)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtistSeparatorRegex();

    [GeneratedRegex(@"/\d+x\d+bb\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItunesArtworkSizeRegex();

    [GeneratedRegex(@"\b(?:karaoke|tribute|ringtone|lullaby|8-?bit|midi|music\s+box|made\s+famous\s+by|originally\s+performed\s+by)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BlockedVariantRegex();

    [GeneratedRegex(@"\b(?:remix|acoustic|live|instrumental|sped\s+up|slowed|reverb|chopped|screwed|nightcore)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlternateVersionRegex();
}
