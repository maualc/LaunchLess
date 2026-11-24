using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services.Media;

// The title logo of a game (its name drawn as a transparent picture, the way stores show it) for the screens that want one where
// the game's own art has none. The only source is Steam, which keeps a logo for most PC games: for a game with a Steam copy or a
// stored Steam association, that app's; for any other game, the app of the Steam game that has exactly the same name. What is
// found is kept on disk, and so is "there is none", for a month. The network is only asked as far as the images policy of Media
// settings allows, and what a failed request leaves undecided is not remembered, so it is tried again later.
internal sealed class GameTitleLogos : IDisposable
{
    private const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan NoneLifetime = TimeSpan.FromDays(30);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly LibraryStore _store;
    private readonly MediaPolicyService _policy;
    private readonly string _root;
    private readonly Func<string, CancellationToken, Task<uint?>> _findSteamApp;
    private readonly HttpClient _http;

    public GameTitleLogos(LibraryStore store, MediaPolicyService policy, string root,
        Func<string, CancellationToken, Task<uint?>> findSteamApp, HttpMessageHandler? handler = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _root = Path.GetFullPath(root);
        _findSteamApp = findSteamApp ?? throw new ArgumentNullException(nameof(findSteamApp));
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherLess/1.0 (+https://github.com/maualc/LauncherLess)");
    }

    public string? TryGetCached(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        var logo = Path.Combine(_root, KeyOf(game) + ".png");
        return File.Exists(logo) && new FileInfo(logo).Length > 0 ? logo : null;
    }

    public bool IsKnownAbsent(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        var none = Path.Combine(_root, KeyOf(game) + ".none");
        return File.Exists(none) && DateTime.UtcNow - File.GetLastWriteTimeUtc(none) < NoneLifetime;
    }

    // The path of the game's logo on disk, or null when it has none (or none yet).
    public async Task<string?> FindAsync(Game game, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var key = KeyOf(game);
        var logo = Path.Combine(_root, key + ".png");
        if (File.Exists(logo) && new FileInfo(logo).Length > 0) return logo;
        var none = Path.Combine(_root, key + ".none");
        if (File.Exists(none) && DateTime.UtcNow - File.GetLastWriteTimeUtc(none) < NoneLifetime) return null;
        try
        {
            // a "no" of the user costs nothing and is not remembered: the choice may change
            await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.CatalogQuery,
                MediaRequestTrigger.Selection, cancellationToken);
            await _policy.EnsureAllowedAsync(GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.PersistentDownload,
                MediaRequestTrigger.Selection, cancellationToken);
        }
        catch (MediaPolicyDeniedException) { return null; }
        try
        {
            if (await SteamAppOfAsync(game, cancellationToken) is not { } app)
            {
                Remember(none);
                return null;
            }
            return await DownloadAsync(app, logo, none, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested
            && error is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<uint?> SteamAppOfAsync(Game game, CancellationToken cancellationToken)
    {
        foreach (var copy in game.SourceCopies)
            if (copy is { Store: "Steam", IsRetired: false } && IsApp(copy.ExternalId, out var own)) return own;
        foreach (var binding in await _store.GetMediaSourcesAsync(game.Id, cancellationToken))
            if (binding.Provider == "Steam" && IsApp(binding.ExternalProductId, out var bound)) return bound;
        return string.IsNullOrWhiteSpace(game.Title) ? null : await _findSteamApp(game.Title, cancellationToken);
    }

    private static bool IsApp(string? value, out uint app) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out app) && app > 0;

    private async Task<string?> DownloadAsync(uint app, string logo, string none, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://cdn.akamai.steamstatic.com/steam/apps/{app}/logo.png");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        // Steam keeps no logo for it
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            Remember(none);
            return null;
        }
        response.EnsureSuccessStatusCode();
        var bytes = response.Content.Headers.ContentLength is > MaximumBytes ? null : await ReadBoundedAsync(response, cancellationToken);
        if (bytes is null || !bytes.AsSpan().StartsWith(PngSignature))
        {
            Remember(none);
            return null;
        }
        Directory.CreateDirectory(_root);
        var temporary = logo + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, logo, overwrite: true);
        }
        finally { try { File.Delete(temporary); } catch (IOException) { } }
        return logo;
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) return output.ToArray();
            if (output.Length + read > MaximumBytes) return null;
            output.Write(buffer, 0, read);
        }
    }

    // "there is none" is kept as an empty file whose date says when it was found out
    private void Remember(string none)
    {
        try
        {
            Directory.CreateDirectory(_root);
            File.WriteAllBytes(none, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string KeyOf(Game game)
    {
        var identity = (game.StableId ?? game.Id.ToString(CultureInfo.InvariantCulture)) + "|" + game.Title.Trim().ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()[..32];
    }

    public void Dispose() => _http.Dispose();
}
