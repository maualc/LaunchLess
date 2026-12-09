using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Epic;

namespace LaunchLess.Platform.Linux;

public sealed partial class LinuxDownloadQueue
{
    private readonly HttpClient _storeHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30) };

    public static Uri GogLoginUri => GogAuthorization.LoginUri;

    public async Task<EpicSyncReport> ConnectEpicAsync(string code, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var report = await EpicConnection.ConnectAsync(code, progress, ct).ConfigureAwait(false);
        return await EnrichEpicLibraryAsync(report, progress, ct).ConfigureAwait(false);
    }

    public async Task<EpicSyncReport> SyncEpicAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var report = await EpicConnection.SyncAsync(progress, ct).ConfigureAwait(false);
        return await EnrichEpicLibraryAsync(report, progress, ct).ConfigureAwait(false);
    }

    public async Task<EpicSyncReport> EnrichEpicLibraryAsync(EpicSyncReport baseReport, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        EpicSession session;
        try { session = await _epic.GetValidAsync(ct: ct).ConfigureAwait(false); }
        catch (EpicApiException) { return baseReport; }

        IReadOnlyDictionary<string, long>? playtimes = null;
        try
        {
            progress?.Report("Reading Epic playtime…");
            playtimes = await _api.GetPlaytimeAsync(session, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (EpicApiException)
        {
            // Playtime enrichment is optional and never fails the library sync.
        }

        var mediaUpdates = new ConcurrentBag<EpicMediaUpdate>();
        try
        {
            var items = await _api.GetLibraryAsync(session, progress: null, ct).ConfigureAwait(false);
            var eligible = items.Where(EpicApiClient.IsLibraryApplication).ToArray();
            await Parallel.ForEachAsync(eligible, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
                async (item, token) =>
                {
                    try
                    {
                        var catalog = await _api.GetCatalogAsync(session, item, token).ConfigureAwait(false);
                        if (catalog is null || !EpicApiClient.IsPlayableCatalogItem(catalog)) return;
                        var (coverUrl, backgroundUrl) = SelectEpicArtworkUrls(catalog.Images);
                        if (coverUrl is not null || backgroundUrl is not null)
                            mediaUpdates.Add(new EpicMediaUpdate(item, coverUrl, backgroundUrl, null, null));
                    }
                    catch (EpicApiException) { }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (EpicApiException) { }

        if (playtimes is null && mediaUpdates.IsEmpty)
            return baseReport;

        try
        {
            var enrichment = await _store.ApplyEpicEnrichmentAsync(
                session.AccountId, playtimes, mediaUpdates.ToArray(), ct).ConfigureAwait(false);
            return baseReport with
            {
                PlaytimeUpdated = enrichment.PlaytimeUpdated,
                MediaUpdated = enrichment.MediaUpdated,
                EnrichmentPending = enrichment.Pending,
                PlaytimeUnavailable = enrichment.PlaytimeUnavailable
            };
        }
        catch (EpicApiException)
        {
            return baseReport;
        }
    }

    private static (string? CoverUrl, string? BackgroundUrl) SelectEpicArtworkUrls(IReadOnlyList<EpicImage> images)
    {
        if (images.Count == 0) return (null, null);
        string? FindPreferred(params string[] types)
        {
            foreach (var type in types)
            {
                var match = images.FirstOrDefault(i => i.Type.Equals(type, StringComparison.OrdinalIgnoreCase) && IsSafeHttpsUrl(i.Url));
                if (match is not null) return match.Url;
            }
            return null;
        }
        var cover = FindPreferred("DieselGameBoxTall", "OfferImageTall", "Thumbnail", "DieselGameBox");
        var background = FindPreferred("DieselGameBox", "OfferImageWide", "DieselStoreFrontWide", "FeaturedMedia");
        return (cover, background);
    }

    public Task<AccountLibraryReport> ConnectGogAsync(Uri callback, CancellationToken ct = default)
    {
        if (!GogAuthorization.TryGetCode(callback, out var code))
            throw new ArgumentException("Paste the full sign-in address returned by GOG.", nameof(callback));
        return _profiles.SyncAsync("Gogdl", null, async directory =>
        {
            var account = await GogAuthorization.SaveCodeAsync(code, Path.Combine(directory, "auth.json"), ct).ConfigureAwait(false);
            return await ReadGogLibraryAsync(directory, account, ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<AccountLibraryReport> ConnectAmazonAsync(NileAuthenticationAttempt attempt, Uri callback, CancellationToken ct = default)
    {
        if (!NileAuthentication.TryReadAuthorizationCode(callback, out var code))
            throw new ArgumentException("Paste the full sign-in address returned by Amazon.", nameof(callback));
        var registration = await new NileAuthentication(_storeHttp).RegisterAsync(attempt, code, ct).ConfigureAwait(false);
        var existing = await _store.GetDownloadEngineProfileAccountIdAsync("Nile", ct).ConfigureAwait(false);
        return await _profiles.SyncAsync("Nile", existing == registration.AccountId ? existing : null, async directory =>
        {
            var candidate = NileProfilePayload.CreateCandidate(registration);
            try { await LinuxEngineProfiles.ExtractAsync(candidate, directory, ct, overwrite: true).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(candidate); }
            return await NileLibraryVerifier.ReadAsync(_runner, directory, registration.AccountId, registration.DisplayName, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public Task<AccountLibraryReport> SyncGogAsync(CancellationToken ct = default) =>
        SyncStoreAsync("GOG", ct);

    public async Task<(string AccountId, string AccessToken, DateTimeOffset ExpiresAtUtc)?> TryGetGogAccessTokenAsync(CancellationToken ct = default)
    {
        if (await _store.GetStorefrontAccountAsync("GOG", ct).ConfigureAwait(false) is not { } account
            || string.IsNullOrWhiteSpace(account.AccountId)) return null;
        try
        {
            return await _profiles.UseAsync("Gogdl", account.AccountId, directory =>
                GogAuthorization.ReadOrRefreshAccessTokenAsync(Path.Combine(directory, "auth.json"), _storeHttp, ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
    }

    public async Task<AccountLibraryReport> SyncStoreAsync(string store, CancellationToken ct = default)
    {
        var engine = StoreEngine(store);
        var account = await _store.GetStorefrontAccountAsync(store, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Connect this account before syncing its library.");
        return await _profiles.SyncAsync(engine, account.AccountId, directory => store == "GOG"
            ? ReadGogLibraryAsync(directory, account.AccountId, ct)
            : NileLibraryVerifier.ReadAsync(_runner, directory, account.AccountId, account.Name, ct), ct).ConfigureAwait(false);
    }

    public Task DisconnectStoreAsync(string store, CancellationToken ct = default)
        => _profiles.DisconnectAsync(StoreEngine(store), async () =>
        {
            if (store == "Amazon") await _store.DisconnectAmazonAccountAsync(ct).ConfigureAwait(false);
            else
            {
                await _store.DisconnectGogAccountAsync(ct).ConfigureAwait(false);
                await _store.RemoveDownloadEngineProfileAsync("Gogdl", ct).ConfigureAwait(false);
            }
        }, ct);

    private static string StoreEngine(string store) => store switch
    {
        "GOG" => "Gogdl",
        "Amazon" => "Nile",
        _ => throw new ArgumentException("This store does not use this connection.", nameof(store))
    };

    private async Task<AccountLibrarySnapshot> ReadGogLibraryAsync(string directory, string account, CancellationToken ct)
    {
        var output = new StringBuilder();
        if (await _runner.RunAsync("Gogdl", ["auth"], directory, ct: ct, standardOutput: output).ConfigureAwait(false) != 0)
            throw new InvalidOperationException("GOG authorization expired. Connect the account again.");
        using var token = JsonDocument.Parse(output.ToString());
        var authFile = Path.Combine(directory, "auth.json");
        if (GogAuthorization.ReadAccountId(authFile) != account || ReadString(token.RootElement, "access_token") is not { Length: > 0 } access)
            throw new InvalidOperationException("GOG authorization expired. Connect the account again.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        string? page = null;
        do
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://galaxy-library.gog.com/users/{account}/releases"
                + (page is null ? "" : "?page_token=" + Uri.EscapeDataString(page)));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var response = await _storeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = await ReadGogResponseAsync(response.Content, ct).ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("GOG returned an incomplete library page.");
            foreach (var item in items.EnumerateArray())
            {
                if (ReadString(item, "platform_id") != "gog") continue;
                if (!item.TryGetProperty("owned", out var owned) || owned.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("GOG returned a game without ownership information.");
                if (owned.ValueKind == JsonValueKind.False) continue;
                var id = ReadString(item, "external_id");
                if (!IsGogProductId(id)) throw new InvalidDataException("GOG returned an invalid product identifier.");
                ids.Add(id!);
            }
            page = ReadString(document.RootElement, "next_page_token");
            if (string.IsNullOrEmpty(page)) break;
            if (page.Length > 4096 || seenPages.Count >= 1000 || !seenPages.Add(page))
                throw new InvalidDataException("GOG returned an invalid library page token.");
        } while (true);

        var existing = await _store.GetStorefrontAccountAsync("GOG", ct).ConfigureAwait(false);
        var username = await TryReadGogUsernameAsync(account, access, ct).ConfigureAwait(false);
        var displayName = !string.IsNullOrWhiteSpace(username)
            ? username
            : existing is { } saved && saved.AccountId == account ? saved.Name : "GOG account";

        var games = new AccountLibraryGame[ids.Count];
        await Parallel.ForEachAsync(ids.Select((id, index) => (id, index)),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, async (product, token) =>
        {
            using var response = await _storeHttp.GetAsync("https://api.gog.com/products/" + product.id,
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            // Delisted products can still be owned and downloadable.
            string? title = null;
            string? coverUrl = null;
            string? backgroundUrl = null;
            if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            {
                response.EnsureSuccessStatusCode();
                using var details = await ReadGogResponseAsync(response.Content, token).ConfigureAwait(false);
                title = ReadString(details.RootElement, "title");
                (coverUrl, backgroundUrl) = ReadGogProductImages(details.RootElement);
            }
            games[product.index] = new(
                product.id,
                string.IsNullOrWhiteSpace(title) ? "GOG " + product.id : title,
                "goggalaxy://openGameView/" + product.id,
                CoverUrl: coverUrl,
                BackgroundUrl: backgroundUrl);
        }).ConfigureAwait(false);

        // Optional remote playtime/last-played enrichment; degrades gracefully if profile stats are private or unavailable.
        var statsUsername = !string.IsNullOrWhiteSpace(username)
            ? username
            : !string.Equals(displayName, "GOG account", StringComparison.OrdinalIgnoreCase)
                ? displayName
                : null;
        if (!string.IsNullOrWhiteSpace(statsUsername) && games.Length > 0)
        {
            var stats = await TryReadGogPlaytimeStatsAsync(statsUsername, account, access, ct).ConfigureAwait(false);
            if (stats.Count > 0)
            {
                for (var i = 0; i < games.Length; i++)
                {
                    if (stats.TryGetValue(games[i].Id, out var entry))
                    {
                        games[i] = games[i] with
                        {
                            PlaytimeSeconds = entry.PlaytimeSeconds ?? games[i].PlaytimeSeconds,
                            LastPlayedAtUtc = entry.LastPlayedAtUtc ?? games[i].LastPlayedAtUtc
                        };
                    }
                }
            }
        }

        return new("GOG", account, displayName, games);
    }

    private async Task<string?> TryReadGogUsernameAsync(string account, string accessToken, CancellationToken ct)
    {
        foreach (var endpoint in new[]
                 {
                     "https://embed.gog.com/userData.json",
                     $"https://users.gog.com/users/{Uri.EscapeDataString(account)}"
                 })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var resp = await _storeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                using var doc = await ReadGogResponseAsync(resp.Content, ct).ConfigureAwait(false);
                var candidate = ReadString(doc.RootElement, "username")?.Trim();
                if (!string.IsNullOrWhiteSpace(candidate))
                    return candidate;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidDataException) { }
        }
        return null;
    }

    private async Task<Dictionary<string, (long? PlaytimeSeconds, DateTimeOffset? LastPlayedAtUtc)>> TryReadGogPlaytimeStatsAsync(
        string username, string accountId, string accessToken, CancellationToken ct)
    {
        var results = new Dictionary<string, (long? PlaytimeSeconds, DateTimeOffset? LastPlayedAtUtc)>(StringComparer.Ordinal);
        try
        {
            var totalPages = 1;
            for (var page = 1; page <= totalPages && page <= 100; page++)
            {
                var url = $"https://www.gog.com/u/{Uri.EscapeDataString(username)}/games/stats?sort=recent_playtime&order=desc&page={page}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var resp = await _storeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) break;
                using var doc = await ReadGogResponseAsync(resp.Content, ct).ConfigureAwait(false);
                var root = doc.RootElement;
                if (!root.TryGetProperty("pages", out var pagesEl) || !pagesEl.TryGetInt32(out totalPages) || totalPages is < 0 or > 1000)
                    break;
                if (!root.TryGetProperty("_embedded", out var embedded) || embedded.ValueKind != JsonValueKind.Object
                    || !embedded.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                    break;
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!item.TryGetProperty("game", out var gameEl) || gameEl.ValueKind != JsonValueKind.Object) continue;
                    var gameId = ReadId(gameEl, "id");
                    if (!IsGogProductId(gameId)) continue;
                    if (!item.TryGetProperty("stats", out var statsEl) || statsEl.ValueKind != JsonValueKind.Object
                        || !statsEl.TryGetProperty(accountId, out var own) || own.ValueKind != JsonValueKind.Object)
                        continue;

                    long? seconds = own.TryGetProperty("playtime", out var minutes) && minutes.ValueKind == JsonValueKind.Number
                        && minutes.TryGetInt64(out var m) && m >= 0 && m <= long.MaxValue / 60
                        ? m * 60L : null;
                    DateTimeOffset? lastPlayed = null;
                    var rawDate = ReadString(own, "lastSession");
                    if (!string.IsNullOrWhiteSpace(rawDate)
                        && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                        && parsed.Year >= 2000)
                    {
                        lastPlayed = parsed;
                    }
                    if (seconds is not null || lastPlayed is not null)
                        results[gameId!] = (seconds, lastPlayed);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidDataException or KeyNotFoundException)
        {
            // Degrade gracefully when GOG stats are private or rate-limited.
        }
        return results;
    }

    private static (string? CoverUrl, string? BackgroundUrl) ReadGogProductImages(JsonElement productRoot)
    {
        if (productRoot.ValueKind != JsonValueKind.Object
            || !productRoot.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Object)
            return (null, null);

        var cover = NormalizeGogAssetUrl(ReadString(images, "logo2x"))
            ?? NormalizeGogAssetUrl(ReadString(images, "logo"))
            ?? NormalizeGogAssetUrl(ReadString(images, "icon"));
        var background = NormalizeGogAssetUrl(ReadString(images, "background"));
        return (cover, background);
    }

    private static string? NormalizeGogAssetUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal)) trimmed = "https:" + trimmed;
        if (!IsSafeHttpsUrl(trimmed)) return null;
        if (GameArtworkResolver.IsExtensionlessGogAssetUrl(trimmed)) return null;
        return trimmed;
    }

    private static bool IsSafeHttpsUrl(string? raw) =>
        !string.IsNullOrWhiteSpace(raw)
        && Uri.TryCreate(raw, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    private static async Task<JsonDocument> ReadGogResponseAsync(HttpContent content, CancellationToken ct)
    {
        const int limit = 8 * 1024 * 1024;
        if (content.Headers.ContentLength > limit) throw new InvalidDataException("The GOG response is too large.");
        await content.LoadIntoBufferAsync(limit, ct).ConfigureAwait(false);
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private static string? ReadString(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadId(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static bool IsGogProductId(string? id) => id is { Length: > 0 and <= 24 } && id.All(char.IsAsciiDigit);
}
