using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Downloads;

namespace LaunchLess.Platform.Linux;

public sealed partial class LinuxDownloadQueue
{
    private readonly HttpClient _storeHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30) };

    public static Uri GogLoginUri => GogAuthorization.LoginUri;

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

        var games = new AccountLibraryGame[ids.Count];
        var existing = await _store.GetStorefrontAccountAsync("GOG", ct).ConfigureAwait(false);
        await Parallel.ForEachAsync(ids.Select((id, index) => (id, index)),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, async (product, token) =>
        {
            using var response = await _storeHttp.GetAsync("https://api.gog.com/products/" + product.id,
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            // Delisted products can still be owned and downloadable.
            string? title = null;
            if (response.StatusCode is not (System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone))
            {
                response.EnsureSuccessStatusCode();
                using var details = await ReadGogResponseAsync(response.Content, token).ConfigureAwait(false);
                title = ReadString(details.RootElement, "title");
            }
            games[product.index] = new(product.id, string.IsNullOrWhiteSpace(title) ? "GOG " + product.id : title,
                "goggalaxy://openGameView/" + product.id);
        }).ConfigureAwait(false);
        return new("GOG", account, existing is { } saved && saved.AccountId == account ? saved.Name : "GOG account", games);
    }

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

    private static bool IsGogProductId(string? id) => id is { Length: > 0 and <= 24 } && id.All(char.IsAsciiDigit);
}
