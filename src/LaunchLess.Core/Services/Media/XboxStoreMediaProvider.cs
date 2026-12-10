using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Offers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Media;

internal sealed record XboxStoreTrailer(Uri Manifest, string? Caption, string? PreviewImage);
internal sealed record XboxStoreMedia(string ProductId, string? CoverUrl, string? BackgroundUrl,
    IReadOnlyList<string> Screenshots, XboxStoreTrailer? Trailer);

internal sealed class XboxStoreMediaProvider(HttpClient? http = null) : IGameMediaProvider, IDisposable
{
    public const string ProviderName = "Xbox";
    internal const string CatalogEndpoint = "https://displaycatalog.mp.microsoft.com/v7.0/products";
    public const string ImageHost = "store-images.s-microsoft.com";
    public const string TrailerHost = "cdn.trailers.xboxservices.com";
    private const string MicrosoftAssetPath = "/is/content/microsoftassets/";
    private const string PublicTrailerPath = "/trailers/00000000-0000-0000-0000-000000000000" + MicrosoftAssetPath;
    private const string PackagePrefix = "pfn:";
    private const string TitlePrefix = "title:";
    private const string AssetGuid = @"[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}";
    private static readonly Regex TrailerFile = new(@"\A" + AssetGuid + @"-AVS\.mpd\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrailerSegment = new(@"\A_media_/[a-f0-9]{3}/" + AssetGuid + @"-(?:stream|audio)\.mp4\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PackageFamily = new(@"\A[a-zA-Z0-9][a-zA-Z0-9.-]{2,49}_[a-zA-Z0-9]{13}\z", RegexOptions.CultureInvariant);
    private readonly HttpClient _http = http ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("xbox-media"));
    private readonly ConcurrentDictionary<(string Identity, string Market, string Language),
        (XboxStoreMedia? Media, DateTimeOffset FreshUntil)> _cache = new();

    internal static string? CatalogIdentity(string? catalogItemId, string externalId)
    {
        var catalogId = catalogItemId?.Trim() ?? "";
        var storeId = externalId.StartsWith("xbox-store:", StringComparison.OrdinalIgnoreCase) ? externalId["xbox-store:".Length..].Trim() : "";
        var family = externalId.StartsWith("xbox-pfn:", StringComparison.OrdinalIgnoreCase) ? externalId["xbox-pfn:".Length..].Trim() : "";
        if (IsProductId(catalogId)) return catalogId.ToUpperInvariant();
        if (IsProductId(storeId)) return storeId.ToUpperInvariant();
        if (PackageFamily.IsMatch(catalogId)) return PackagePrefix + catalogId;
        if (PackageFamily.IsMatch(family)) return PackagePrefix + family;
        return externalId.StartsWith("xbox:", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(externalId.AsSpan("xbox:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var titleId)
            && titleId != 0 ? TitlePrefix + titleId.ToString(CultureInfo.InvariantCulture) : null;
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        if (context.Provider != ProviderName) return [];
        var media = await FetchAsync(context.ExternalProductId, cancellationToken);
        return media?.Screenshots.Select((url, index) => new MediaCandidate(GameMediaKind.PromotionalScreenshot,
            ProviderName, context.ExternalProductId, new Uri(url).AbsolutePath, new Uri(url), index)).ToArray() ?? [];
    }

    internal XboxStoreMedia? GetCachedMedia(string identity)
    {
        var key = CacheKey(identity);
        return _cache.TryGetValue(key, out var cached) && cached.FreshUntil > DateTimeOffset.UtcNow ? cached.Media : null;
    }

    internal async Task<XboxStoreMedia?> FetchAsync(string identity, CancellationToken cancellationToken)
    {
        var key = CacheKey(identity);
        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(key, out var cached) && cached.FreshUntil > now) return cached.Media;

        var endpoint = CatalogEndpoint;
        var query = new List<KeyValuePair<string, string>>
        {
            new("market", key.Market), new("languages", key.Language == "en-us" ? "en-us" : key.Language + ",en-us")
        };
        if (IsProductId(identity)) query.Add(new("bigIds", identity));
        else if (LookupDetails(identity) is { } lookup)
        {
            endpoint += "/lookup";
            query.AddRange([new("alternateId", lookup.Type), new("value", lookup.Value), new("top", "10"), new("fieldsTemplate", "Details")]);
        }
        else return null;

        var (status, body) = await OfferHttp.GetBytesAsync(_http, OfferHttp.WithQuery(endpoint, query), null, cancellationToken);
        if (status is not (HttpStatusCode.OK or HttpStatusCode.NotFound))
            throw new HttpRequestException("Microsoft Store did not provide the product media.", null, status);
        var media = status == HttpStatusCode.OK ? ParseCatalog(body, identity) : null;
        if (_cache.Count >= 128 && !_cache.ContainsKey(key))
            _cache.TryRemove(_cache.MinBy(pair => pair.Value.FreshUntil).Key, out _);
        _cache[key] = (media, now.AddMinutes(45));
        return media;
    }

    internal async Task<AccountLibrarySnapshot> FillLibraryArtworkAsync(AccountLibrarySnapshot snapshot, CancellationToken cancellationToken)
    {
        var missing = snapshot.Games.Select((game, index) => (Game: game, Index: index, Identity: CatalogIdentity(game.CatalogItemId, game.Id)))
            .Where(item => item.Identity is not null
                && (string.IsNullOrWhiteSpace(item.Game.CoverUrl) || string.IsNullOrWhiteSpace(item.Game.BackgroundUrl)))
            .GroupBy(item => item.Identity!, StringComparer.Ordinal).ToArray();
        if (missing.Length == 0) return snapshot;

        var artwork = new ConcurrentDictionary<string, XboxStoreMedia>(StringComparer.Ordinal);
        using var lookupBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lookupBudget.CancelAfter(TimeSpan.FromSeconds(10));
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = lookupBudget.Token };
        try
        {
            var batches = missing.Select(group => group.Key).Where(IsProductId).Chunk(15)
                .Concat(missing.Select(group => group.Key).Where(identity => !IsProductId(identity)).Select(identity => new[] { identity }));
            await Parallel.ForEachAsync(batches, options, async (batch, token) =>
            {
                try
                {
                    if (batch.Length == 1)
                    {
                        if (await FetchAsync(batch[0], token) is { } media) artwork[batch[0]] = media;
                        return;
                    }

                    var key = CacheKey("");
                    var languages = key.Language == "en-us" ? "en-us" : key.Language + ",en-us";
                    var url = OfferHttp.WithQuery(CatalogEndpoint,
                        [new("market", key.Market), new("languages", languages), new("bigIds", string.Join(',', batch))]);
                    var (status, body) = await OfferHttp.GetBytesAsync(_http, url, null, token);
                    if (status != HttpStatusCode.OK) return;
                    using var document = JsonDocument.Parse(body);
                    var products = ReadArray(document.RootElement, "Products")
                        .Where(product => ReadText(product, "ProductId") is { } id && batch.Contains(id, StringComparer.OrdinalIgnoreCase))
                        .GroupBy(product => ReadText(product, "ProductId")!.ToUpperInvariant(), StringComparer.Ordinal);
                    foreach (var group in products)
                        if (group.Count() == 1 && ParseProduct(group.Single(), group.Key) is { } media) artwork[group.Key] = media;
                }
                catch (Exception error) when (error is HttpRequestException or OfferApiException or JsonException or IOException)
                {
                    AppDiagnosticsLog.Warning(nameof(XboxStoreMediaProvider), "Microsoft Store artwork unavailable during library import", error);
                }
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        cancellationToken.ThrowIfCancellationRequested();

        var games = snapshot.Games.ToArray();
        foreach (var group in missing)
        {
            if (!artwork.TryGetValue(group.Key, out var media)) continue;
            foreach (var (game, index, _) in group)
                games[index] = game with
                {
                    CoverUrl = string.IsNullOrWhiteSpace(game.CoverUrl) ? media.CoverUrl : game.CoverUrl,
                    BackgroundUrl = string.IsNullOrWhiteSpace(game.BackgroundUrl) ? media.BackgroundUrl : game.BackgroundUrl
                };
        }
        return snapshot with { Games = games };
    }

    internal static XboxStoreMedia? ParseCatalog(byte[] json, string identity)
    {
        using var document = JsonDocument.Parse(json);
        var products = ReadArray(document.RootElement, "Products").Where(product => MatchesProduct(product, identity)).Take(2).ToArray();
        if (products.Length != 1) return null;

        return ParseProduct(products[0], ReadText(products[0], "ProductId")!.ToUpperInvariant());
    }

    private static XboxStoreMedia? ParseProduct(JsonElement product, string productId)
    {
        var localized = ReadArray(product, "LocalizedProperties").Select(properties => ParseMedia(productId, properties)).ToArray();
        if (localized.Length == 0) return null;
        return new XboxStoreMedia(productId,
            localized.Select(item => item.CoverUrl).FirstOrDefault(url => url is not null),
            localized.Select(item => item.BackgroundUrl).FirstOrDefault(url => url is not null),
            localized.Select(item => item.Screenshots).FirstOrDefault(images => images.Count != 0) ?? [],
            localized.Select(item => item.Trailer).FirstOrDefault(trailer => trailer is not null));
    }

    private static XboxStoreMedia ParseMedia(string productId, JsonElement properties)
    {
        var images = ReadArray(properties, "Images").ToArray();
        string? Find(int width, params string[] purposes) => purposes
            .SelectMany(purpose => images.Where(image => ReadText(image, "ImagePurpose") == purpose))
            .Select(image => ImageUrl(image, width)).FirstOrDefault(url => url is not null);
        var desktop = images.Where(image => ReadText(image, "ImagePurpose") == "Screenshot")
            .Select(image => (Url: ImageUrl(image, 1280), Position: ReadText(image, "ImagePositionInfo") ?? ""))
            .Where(item => item.Url is not null).ToArray();
        var desktopShots = desktop.Where(item => item.Position.StartsWith("Desktop/", StringComparison.OrdinalIgnoreCase)).ToArray();
        var screenshots = (desktopShots.Length > 0 ? desktopShots : desktop)
            .OrderBy(item => int.TryParse(item.Position.AsSpan(item.Position.LastIndexOf('/') + 1), out var order) ? order : int.MaxValue)
            .Select(item => item.Url!).Distinct(StringComparer.Ordinal).ToArray();
        var trailer = ReadArray(properties, "CMSVideos")
            .OrderByDescending(item => string.Equals(ReadText(item, "VideoPurpose"), "HeroTrailer", StringComparison.OrdinalIgnoreCase))
            .Select(ParseTrailer).FirstOrDefault(video => video is not null);
        return new XboxStoreMedia(productId, Find(720, "Poster", "BrandedKeyArt", "BoxArt"),
            Find(1920, "SuperHeroArt", "TitledHeroArt") ?? trailer?.PreviewImage, screenshots, trailer);
    }

    private static XboxStoreTrailer? ParseTrailer(JsonElement entry)
    {
        if (!Uri.TryCreate(ReadText(entry, "DASH"), UriKind.Absolute, out var uri)) return null;
        if (IsSecureResource(uri, "cdn-dynmedia-1.microsoft.com")
            && uri.Query.Length == 0 && uri.AbsolutePath.StartsWith(MicrosoftAssetPath, StringComparison.Ordinal))
        {
            // Xbox's public player serves these Microsoft assets through its own CDN with CORS enabled.
            var file = uri.AbsolutePath[MicrosoftAssetPath.Length..];
            uri = new Uri("https://" + TrailerHost + PublicTrailerPath + file);
        }
        if (!IsApprovedTrailerManifest(uri)) return null;
        var preview = entry.TryGetProperty("PreviewImage", out var image) ? ImageUrl(image, 1920) : null;
        return new XboxStoreTrailer(uri, ReadText(entry, "Caption"), preview);
    }

    internal static bool IsApprovedTrailerManifest(Uri uri) => IsSecureResource(uri, TrailerHost)
        && uri.Query.Length == 0 && uri.AbsolutePath.StartsWith(PublicTrailerPath, StringComparison.Ordinal)
        && TrailerFile.IsMatch(uri.AbsolutePath[PublicTrailerPath.Length..]);

    internal static bool IsApprovedTrailerSegment(Uri uri) => IsSecureResource(uri, TrailerHost)
        && uri.Query is "" or "?utm_medium=fmp4_dash" && uri.AbsolutePath.StartsWith(PublicTrailerPath, StringComparison.Ordinal)
        && TrailerSegment.IsMatch(uri.AbsolutePath[PublicTrailerPath.Length..]);

    private static bool IsSecureResource(Uri uri, string host) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase);

    private static string? ImageUrl(JsonElement image, int width)
    {
        var text = ReadText(image, "Uri");
        if (text?.StartsWith("//", StringComparison.Ordinal) == true) text = "https:" + text;
        return XboxOfferParsing.SafeImage(text, width) is { } approved && IsApprovedImageUri(new Uri(approved)) ? approved : null;
    }

    internal static bool IsApprovedImageUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443 && string.IsNullOrEmpty(uri.UserInfo) && uri.IdnHost.Equals(ImageHost, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/image/", StringComparison.Ordinal);

    private static bool MatchesProduct(JsonElement product, string identity)
    {
        var id = ReadText(product, "ProductId");
        if (!IsProductId(id)) return false;
        if (IsProductId(identity)) return string.Equals(id, identity, StringComparison.OrdinalIgnoreCase);
        if (LookupDetails(identity) is not { } lookup) return false;
        if (lookup.Type == "PackageFamilyName" && product.TryGetProperty("Properties", out var properties)
            && string.Equals(ReadText(properties, "PackageFamilyName"), lookup.Value, StringComparison.OrdinalIgnoreCase)) return true;
        return ReadArray(product, "AlternateIds").Any(alternate =>
            string.Equals(ReadText(alternate, "IdType"), lookup.Type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ReadText(alternate, "Value"), lookup.Value, StringComparison.OrdinalIgnoreCase));
    }

    private static (string Type, string Value)? LookupDetails(string identity)
    {
        if (identity.StartsWith(PackagePrefix, StringComparison.Ordinal) && PackageFamily.IsMatch(identity[PackagePrefix.Length..]))
            return ("PackageFamilyName", identity[PackagePrefix.Length..]);
        if (identity.StartsWith(TitlePrefix, StringComparison.Ordinal)
            && uint.TryParse(identity.AsSpan(TitlePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var titleId) && titleId != 0)
            return ("XboxTitleId", titleId.ToString(CultureInfo.InvariantCulture));
        return null;
    }

    private static bool IsProductId(string? value) =>
        value is { Length: 12 } && value.All(char.IsAsciiLetterOrDigit) && value.Any(char.IsAsciiLetter);

    private static IEnumerable<JsonElement> ReadArray(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];

    private static string? ReadText(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static (string Identity, string Market, string Language) CacheKey(string identity)
    {
        var windowsLanguage = LocalizationService.ProviderCulture.Name;
        var language = string.IsNullOrEmpty(windowsLanguage) ? LocalizationService.CurrentCode : windowsLanguage;
        return (identity, LocalizationService.ProviderRegion.TwoLetterISORegionName, language.ToLowerInvariant());
    }

    public void Dispose() { if (http is null) _http.Dispose(); }
}
