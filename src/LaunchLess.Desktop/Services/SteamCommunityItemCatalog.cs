using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services;

/// <summary>An avatar (or frame) that Steam sells with points for a game, shown as a picture for a local profile.</summary>
public sealed record SteamAvatarItem(uint AppId, string DefinitionId, string Title, string? SmallImage, string? LargeImage, bool Animated)
{
    /// <summary>The file shown while browsing: the still picture when there is one.</summary>
    public string? PreviewFile => LargeImage ?? SmallImage;
    /// <summary>The animated GIF file name when the item exposes one in either small or large slot.</summary>
    public string? GifFile => IsGifFile(SmallImage) ? SmallImage : IsGifFile(LargeImage) ? LargeImage : null;
    private static bool IsGifFile(string? file) => file is not null && file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
}

public sealed record SteamCommunityItemPage(IReadOnlyList<SteamAvatarItem> Items, string? NextCursor, int Total);

/// <summary>What a Steam account wears on its profile: the avatar that moves and the frame around it, when it has them.</summary>
public sealed record SteamEquippedItems(SteamAvatarItem? AnimatedAvatar, SteamAvatarItem? AvatarFrame);

public static partial class SteamCommunityItemParser
{
    /// <summary>The <c>community_item_class</c> values of the points shop that matter here.</summary>
    public const int AnimatedAvatarClass = 15, AvatarFrameClass = 14;

    // Steam names these files after a 40-character hash
    [GeneratedRegex("^[0-9a-f]{40}\\.(gif|jpg|jpeg|png|webp)$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();

    private static readonly string[] Hosts = ["shared.akamai.steamstatic.com", "shared.fastly.steamstatic.com", "cdn.akamai.steamstatic.com", "cdn.fastly.steamstatic.com"];

    public static bool IsValidFileName(string? name) => name is not null && FileNamePattern().IsMatch(name);

    internal static string? NormalizeFileName(string? value, uint appId)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var candidate = value.Trim().TrimStart('/');
        var prefix = $"items/{appId.ToString(CultureInfo.InvariantCulture)}/";
        if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            candidate = candidate[prefix.Length..];
        return IsValidFileName(candidate) ? candidate : null;
    }

    public static bool IsTrustedImageHost(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && string.IsNullOrEmpty(uri.UserInfo)
        && Hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

    internal static int HostCount => Hosts.Length;

    /// <summary>The address of an item picture on Steam's community assets, or null for a name that is not one of its files.</summary>
    public static Uri? ImageUri(uint appId, string? file, int hostIndex = 0)
    {
        if (appId == 0 || !IsValidFileName(file) || hostIndex < 0 || hostIndex >= Hosts.Length) return null;
        // the older address of these pictures (/steamcommunity/public/images/items/) answers 404 for recent items
        return new Uri($"https://{Hosts[hostIndex]}/community_assets/images/items/{appId.ToString(CultureInfo.InvariantCulture)}/{file}");
    }

    /// <summary>Reads an answer of <c>ILoyaltyRewardsService/QueryRewardItems</c>; null when it is not one.</summary>
    public static SteamCommunityItemPage? ParseRewardItems(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            if (!document.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object) return null;
            var items = new List<SteamAvatarItem>();
            if (response.TryGetProperty("definitions", out var definitions) && definitions.ValueKind == JsonValueKind.Array)
            {
                foreach (var definition in definitions.EnumerateArray())
                {
                    if (definition.ValueKind != JsonValueKind.Object) continue;
                    if (definition.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.False) continue;
                    if (!TryReadUInt(definition, "appid", out var appId) || appId == 0) continue;
                    var defId = ReadScalar(definition, "defid");
                    if (defId is null || !definition.TryGetProperty("community_item_data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                    var small = ReadString(data, "item_image_small");
                    var large = ReadString(data, "item_image_large");
                    if (!IsValidFileName(small)) small = null;
                    if (!IsValidFileName(large)) large = null;
                    if (small is null && large is null) continue;
                    var title = ReadString(data, "item_title") ?? ReadString(data, "item_name") ?? defId;
                    var animated = data.TryGetProperty("animated", out var flag) && flag.ValueKind == JsonValueKind.True;
                    items.Add(new SteamAvatarItem(appId, defId, title.Length > 120 ? title[..120] : title, small, large, animated));
                }
            }
            var cursor = ReadString(response, "next_cursor");
            var total = response.TryGetProperty("total_count", out var count) && count.TryGetInt32(out var value) ? value : items.Count;
            return new SteamCommunityItemPage(items, string.IsNullOrEmpty(cursor) ? null : cursor, total);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads an answer of <c>IPlayerService/GetProfileItemsEquipped</c>; null when it is not one.</summary>
    public static SteamEquippedItems? ParseEquipped(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            if (!document.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object) return null;
            return new SteamEquippedItems(ReadEquipped(response, "animated_avatar"), ReadEquipped(response, "avatar_frame"));
        }
        catch (JsonException) { return null; }
    }

    private static SteamAvatarItem? ReadEquipped(JsonElement response, string name)
    {
        // an empty object means nothing is worn
        if (!response.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Object) return null;
        if (!TryReadUInt(item, "appid", out var appId) || appId == 0) return null;
        var small = NormalizeFileName(ReadString(item, "image_small"), appId);
        var large = NormalizeFileName(ReadString(item, "image_large"), appId);
        if (small is null && large is null) return null;
        var id = ReadScalar(item, "communityitemid") ?? ReadScalar(item, "defid") ?? "equipped";
        var title = ReadString(item, "item_title") ?? ReadString(item, "name") ?? id;
        return new SteamAvatarItem(appId, id, title, small, large, true);
    }

    private static string? ReadString(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadScalar(JsonElement parent, string property) =>
        !parent.TryGetProperty(property, out var value) ? null
        : value.ValueKind == JsonValueKind.Number ? value.GetRawText()
        : value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadUInt(JsonElement parent, string property, out uint result)
    {
        result = 0;
        if (!parent.TryGetProperty(property, out var value)) return false;
        return value.ValueKind == JsonValueKind.Number ? value.TryGetUInt32(out result)
            : value.ValueKind == JsonValueKind.String && uint.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out result);
    }
}

/// <summary>
/// The avatars Steam sells with points for the games of the library, and the pictures behind them. Steam is only asked for apps whose
/// answer is older than a week, a game with nothing for sale is remembered too, and a failed request keeps the last answer. Nothing
/// is bought or changed on any account: the pictures are only downloaded to be used as a local profile picture.
/// </summary>
public sealed class SteamCommunityItemCatalog : IDisposable
{
    private const string Endpoint = "https://api.steampowered.com/ILoyaltyRewardsService/QueryRewardItems/v1/";
    private const string EquippedEndpoint = "https://api.steampowered.com/IPlayerService/GetProfileItemsEquipped/v1/";
    private const int AppsPerRequest = 20, PageSize = 100, MaximumPagesPerRequest = 5;
    private const long MaximumGifBytes = 8L * 1024 * 1024, MaximumStillBytes = 2L * 1024 * 1024;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cacheRoot;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _downloads = new(3, 3);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string?>>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private int _disposed;

    public SteamCommunityItemCatalog(string dataRoot, HttpClient? httpClient = null, TimeProvider? timeProvider = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("avatars"));
        _time = timeProvider ?? TimeProvider.System;
        _cacheRoot = Path.Combine(Path.GetFullPath(dataRoot), "Cache", "SteamCommunityItems");
    }

    private sealed record CachedApp(DateTimeOffset FetchedAtUtc, List<SteamAvatarItem> Items);

    /// <summary>The avatars (or frames, with <paramref name="itemClass"/> 14) on sale for the apps, in the order of the apps.</summary>
    public async Task<IReadOnlyList<SteamAvatarItem>> GetItemsAsync(IReadOnlyList<uint> appIds, string language, CancellationToken cancellationToken = default,
        int itemClass = SteamCommunityItemParser.AnimatedAvatarClass)
    {
        var apps = appIds.Where(id => id != 0).Distinct().ToList();
        var byApp = new Dictionary<uint, List<SteamAvatarItem>>();
        var missing = new List<uint>();
        foreach (var app in apps)
        {
            var cached = ReadCache(itemClass, language, app);
            if (cached is not null) byApp[app] = cached.Items;
            if (cached is null || _time.GetUtcNow() - cached.FetchedAtUtc > CacheLifetime) missing.Add(app);
        }
        for (var offset = 0; offset < missing.Count && Volatile.Read(ref _disposed) == 0; offset += AppsPerRequest)
        {
            var batch = missing.Skip(offset).Take(AppsPerRequest).ToList();
            var fresh = await QueryAsync(batch, language, itemClass, cancellationToken).ConfigureAwait(false);
            if (fresh is null) continue; // a failed request keeps what was known
            foreach (var app in batch)
            {
                var items = fresh.TryGetValue(app, out var found) ? found : [];
                byApp[app] = items;
                WriteCache(itemClass, language, app, new CachedApp(_time.GetUtcNow(), items));
            }
        }
        return apps.SelectMany(app => byApp.TryGetValue(app, out var items) ? items : []).ToList();
    }

    private async Task<Dictionary<uint, List<SteamAvatarItem>>?> QueryAsync(IReadOnlyList<uint> apps, string language, int itemClass, CancellationToken cancellationToken)
    {
        var result = new Dictionary<uint, List<SteamAvatarItem>>();
        string? cursor = null;
        for (var page = 0; page < MaximumPagesPerRequest; page++)
        {
            var input = new Dictionary<string, object?>
            {
                ["community_item_classes"] = new[] { itemClass }, ["appids"] = apps, ["count"] = PageSize, ["language"] = language
            };
            if (cursor is not null) input["cursor"] = cursor;
            var uri = new Uri(Endpoint + "?input_json=" + Uri.EscapeDataString(JsonSerializer.Serialize(input)));
            byte[] body;
            try
            {
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                if (response.Content.Headers.ContentLength is > 4 * 1024 * 1024) return null;
                body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested) { return null; }
            var parsed = SteamCommunityItemParser.ParseRewardItems(body);
            if (parsed is null) return null;
            foreach (var item in parsed.Items)
            {
                if (!apps.Contains(item.AppId)) continue;
                if (!result.TryGetValue(item.AppId, out var list)) result[item.AppId] = list = [];
                list.Add(item);
            }
            if (parsed.NextCursor is null || parsed.Items.Count == 0) return result;
            cursor = parsed.NextCursor;
        }
        return result; // a very long list is cut after a few pages: the first ones are plenty for a picker
    }

    /// <summary>What a Steam account wears: its animated avatar and avatar frame. Null when Steam could not be asked.</summary>
    public async Task<SteamEquippedItems?> GetEquippedAsync(string steamId, string language, CancellationToken cancellationToken = default)
    {
        if (steamId.Length is < 15 or > 20 || !steamId.All(char.IsAsciiDigit)) return null;
        try
        {
            var uri = new Uri($"{EquippedEndpoint}?steamid={steamId}&language={Uri.EscapeDataString(language)}");
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 1024 * 1024) return null;
            return SteamCommunityItemParser.ParseEquipped(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested) { return null; }
    }

    /// <summary>The path of the item picture on disk, downloaded when it is not there yet; null when it cannot be had.</summary>
    public async Task<string?> DownloadAsync(SteamAvatarItem item, bool animated, CancellationToken cancellationToken = default)
    {
        var file = animated ? (item.GifFile ?? item.SmallImage) : item.PreviewFile;
        if (file is null || !SteamCommunityItemParser.IsValidFileName(file) || Volatile.Read(ref _disposed) != 0) return null;
        var path = Path.Combine(_cacheRoot, "files", item.AppId.ToString(CultureInfo.InvariantCulture), file);
        try { if (File.Exists(path) && new FileInfo(path).Length > 0) return path; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        // everyone asking for the same picture shares one download (two items can use the same file)
        var shared = _inflight.GetOrAdd(path, key => new Lazy<Task<string?>>(
            () => Task.Run(() => FetchAsync(item, file, key)), LazyThreadSafetyMode.ExecutionAndPublication));
        try { return await shared.Value.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally { if (shared.Value.IsCompleted) _inflight.TryRemove(path, out _); }
    }

    private async Task<string?> FetchAsync(SteamAvatarItem item, string file, string path)
    {
        var cancellationToken = _lifetime.Token;
        var limit = file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? MaximumGifBytes : MaximumStillBytes;
        try
        {
            await _downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                for (var host = 0; host < SteamCommunityItemParser.HostCount; host++)
                {
                    var uri = SteamCommunityItemParser.ImageUri(item.AppId, file, host);
                    if (uri is null) return null;
                    using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NotFound) continue; // the next host may have it
                    if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is { } length && length > limit) return null;
                    var bytes = await ReadBoundedAsync(response, limit, cancellationToken).ConfigureAwait(false);
                    if (bytes is null || !LooksLike(file, bytes)) return null;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
                        File.Move(temporary, path, overwrite: true);
                    }
                    finally { try { File.Delete(temporary); } catch (IOException) { } }
                    return path;
                }
                return null;
            }
            finally { _downloads.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException or OperationCanceledException) { return null; }
    }

    /// <summary>Whether the bytes are the kind of picture the name says they are.</summary>
    public static bool LooksLike(string file, ReadOnlySpan<byte> bytes)
    {
        if (file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return bytes.Length > 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8';
        if (file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)) return bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8;
        if (file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 'P' && bytes[2] == 'N' && bytes[3] == 'G';
        return bytes.Length > 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F';
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, long limit, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > limit) return null;
        }
        return buffer.ToArray();
    }

    private string CachePath(int itemClass, string language, uint app) =>
        Path.Combine(_cacheRoot, itemClass.ToString(CultureInfo.InvariantCulture), new string(language.Where(char.IsAsciiLetter).ToArray()), app.ToString(CultureInfo.InvariantCulture) + ".json");

    private CachedApp? ReadCache(int itemClass, string language, uint app)
    {
        try
        {
            var path = CachePath(itemClass, language, app);
            return File.Exists(path) ? JsonSerializer.Deserialize<CachedApp>(File.ReadAllText(path, Encoding.UTF8)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void WriteCache(int itemClass, string language, uint app, CachedApp value)
    {
        try
        {
            var path = CachePath(itemClass, language, app);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value), Encoding.UTF8);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
