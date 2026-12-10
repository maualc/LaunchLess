using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Cross-platform itch.io API v2 client and encrypted credential manager (Secret Service on Linux,
/// DPAPI on Windows via <see cref="ISecretProtector"/>). Reads owned keys/purchases, excludes non-game
/// items (tools, assets, soundtracks, comics, books), and persists the snapshot into <see cref="LibraryStore"/>.
/// </summary>
public sealed class CrossPlatformItchClient(HttpClient http, LibraryStore store, ISecretProtector protector)
{
    public static readonly Uri ApiKeysUri = new("https://itch.io/user/settings/api-keys");
    private const string ProfileUrl = "https://api.itch.io/profile";
    private const string OwnedKeysUrlTemplate = "https://api.itch.io/profile/owned-keys?page={0}";
    private const string SecretPurpose = "ItchApiKey/v1";
    private const string KeyPref = "account.itch.apiKey.protected";
    private const int MaximumPages = 100;

    private static readonly HashSet<string> NonGameClassifications = new(StringComparer.OrdinalIgnoreCase)
    {
        "tool", "assets", "game_mod", "physical_game", "soundtrack", "other", "comic", "book"
    };

    public async Task<bool> HasSavedKeyAsync(CancellationToken ct = default)
        => !string.IsNullOrWhiteSpace(await store.GetPreferenceAsync(KeyPref, ct).ConfigureAwait(false));

    public async Task<AccountLibraryReport> ConnectAndSyncAsync(string apiKey, CancellationToken ct = default)
    {
        var clean = apiKey?.Trim() ?? "";
        if (clean.Length < 10 || clean.Length > 512 || clean.Any(char.IsWhiteSpace))
            throw new ArgumentException("Enter a valid itch.io API key.");

        var snapshot = await ReadSnapshotAsync(clean, ct).ConfigureAwait(false);
        var protectedKey = await ProtectAsync(clean, ct).ConfigureAwait(false);
        await store.SetPreferenceAsync(KeyPref, protectedKey, ct).ConfigureAwait(false);
        return await store.ApplyAccountLibraryAsync(snapshot, ct).ConfigureAwait(false);
    }

    public async Task<AccountLibraryReport> SyncSavedAsync(CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync(KeyPref, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("Connect an itch.io API key before syncing.");
        var apiKey = await UnprotectAsync(raw, ct).ConfigureAwait(false);
        var snapshot = await ReadSnapshotAsync(apiKey, ct).ConfigureAwait(false);
        return await store.ApplyAccountLibraryAsync(snapshot, ct).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await store.DisconnectAccountLibraryAsync("Itch", ct).ConfigureAwait(false);
        await store.DeletePreferencesAsync([KeyPref], ct).ConfigureAwait(false);
    }

    public async Task<AccountLibrarySnapshot> ReadSnapshotAsync(string apiKey, CancellationToken ct = default)
    {
        string accountId, displayName;
        using (var profileDoc = await GetJsonAsync(ProfileUrl, apiKey, ct).ConfigureAwait(false))
            (accountId, displayName) = ParseProfile(profileDoc.RootElement);

        var games = new Dictionary<string, AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; page <= MaximumPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var url = string.Format(CultureInfo.InvariantCulture, OwnedKeysUrlTemplate, page);
            using var pageDoc = await GetJsonAsync(url, apiKey, ct).ConfigureAwait(false);
            var (pageGames, rawCount, perPage, totalCount) = ParseOwnedKeysPage(pageDoc.RootElement);
            foreach (var g in pageGames) games.TryAdd(g.Id, g);

            if (totalCount is > 0 && perPage is > 0)
            {
                var totalPages = Math.Min(MaximumPages, (int)Math.Ceiling((double)totalCount.Value / perPage.Value));
                if (page >= totalPages) break;
            }
            if (rawCount == 0 || (perPage is > 0 && rawCount < perPage.Value)) break;
        }

        return new AccountLibrarySnapshot("Itch", accountId, displayName, games.Values.ToArray());
    }

    internal static (string AccountId, string DisplayName) ParseProfile(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || HasErrors(root))
            throw new InvalidOperationException("itch.io rejected the API key or returned an invalid profile.");
        if (!root.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("itch.io did not return a user profile.");

        var id = ReadId(user, "id");
        var displayName = ReadText(user, "display_name");
        if (string.IsNullOrWhiteSpace(displayName)) displayName = ReadText(user, "username");
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("itch.io did not return an account identifier.");
        return (id, string.IsNullOrWhiteSpace(displayName) ? "itch.io" : displayName);
    }

    internal static (IReadOnlyList<AccountLibraryGame> Games, int RawKeyCount, int? PerPage, int? TotalCount)
        ParseOwnedKeysPage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || HasErrors(root))
            throw new InvalidOperationException("itch.io returned an incomplete library page; saved data was preserved.");
        if (!root.TryGetProperty("owned_keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
            return ([], 0, ReadInt(root, "per_page"), ReadInt(root, "total_items"));

        var list = new List<AccountLibraryGame>();
        var raw = 0;
        foreach (var entry in keys.EnumerateArray())
        {
            raw++;
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty("game", out var game) || game.ValueKind != JsonValueKind.Object) continue;

            var classification = ReadText(game, "classification");
            if (!string.IsNullOrWhiteSpace(classification) && NonGameClassifications.Contains(classification))
                continue;

            var id = ReadId(game, "id");
            var title = ReadText(game, "title");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;

            var cover = ReadHttpsUrl(game, "still_cover_url") ?? ReadHttpsUrl(game, "cover_url");
            list.Add(new AccountLibraryGame(
                id,
                title,
                $"itch://games/{Uri.EscapeDataString(id)}",
                CoverUrl: cover,
                EvidenceKind: CopyEvidenceKind.OwnedInAccount));
        }

        return (list, raw, ReadInt(root, "per_page"), ReadInt(root, "total_items"));
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.UserAgent.ParseAdd("LaunchLess/itch-connection");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("itch.io API key was rejected. Generate a new key and reconnect.");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"itch.io returned HTTP {(int)resp.StatusCode}.");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<string> ProtectAsync(string plainText, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            var cipher = await protector.ProtectAsync(bytes, SecretPurpose, ct).ConfigureAwait(false);
            try { return Convert.ToBase64String(cipher); }
            finally { CryptographicOperations.ZeroMemory(cipher); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<string> UnprotectAsync(string base64, CancellationToken ct)
    {
        var cipher = Convert.FromBase64String(base64);
        try
        {
            var plain = await protector.UnprotectAsync(cipher, SecretPurpose, ct).ConfigureAwait(false);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(cipher); }
    }

    private static bool HasErrors(JsonElement root)
        => root.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0;

    private static string ReadText(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "").Trim() : "";

    private static string ReadId(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var p)) return "";
        return p.ValueKind switch
        {
            JsonValueKind.String => (p.GetString() ?? "").Trim(),
            JsonValueKind.Number => p.GetRawText().Trim(),
            _ => ""
        };
    }

    private static int? ReadInt(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;

    private static string? ReadHttpsUrl(JsonElement obj, string name)
    {
        var raw = ReadText(obj, name);
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }
}
