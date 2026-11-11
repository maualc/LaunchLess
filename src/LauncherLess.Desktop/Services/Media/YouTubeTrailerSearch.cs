using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Media;

public sealed record YouTubeTrailerCandidate(string VideoId, string Title, string Channel);
public sealed class YouTubeConsentRequiredException() : InvalidOperationException("YouTube feature consent is required.");

// Results are suggestions only: the user reviews and selects a video before opening it.
public sealed class YouTubeTrailerSearch(LibraryStore store, MediaPolicyService policy, HttpClient? client = null)
{
    public const string ConsentPreference = "media.youtube.apiConsent.v2";
    private const int MaximumResponseBytes = 512 * 1024;
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client = client ?? DefaultClient;

    public async Task<IReadOnlyList<YouTubeTrailerCandidate>> SearchAsync(string title, string apiKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (title.Length > 128 || apiKey.Length > 256 || apiKey.Any(char.IsControl))
            throw new ArgumentException("Invalid search input.");
        if (!string.Equals(await store.GetPreferenceAsync(ConsentPreference, cancellationToken), "true", StringComparison.Ordinal))
            throw new YouTubeConsentRequiredException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var policyRevoked = 0;
        void OnPolicyChanged(MediaSettingsSnapshot settings)
        {
            if (MediaPolicyService.Evaluate(settings, GameMediaKind.Trailer, MediaNetworkOperation.CatalogQuery,
                    MediaRequestTrigger.Manual).Allowed) return;
            Interlocked.Exchange(ref policyRevoked, 1);
            try { timeout.Cancel(); } catch (ObjectDisposedException) { }
        }
        policy.Changed += OnPolicyChanged;
        try
        {
            var decision = await policy.AdmitAsync(GameMediaKind.Trailer, MediaNetworkOperation.CatalogQuery,
                MediaRequestTrigger.Manual, static () => { }, timeout.Token);
            if (!decision.Allowed) throw new MediaPolicyDeniedException(decision.Reason);
            var query = Uri.EscapeDataString(title.Trim() + " trailer");
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://www.googleapis.com/youtube/v3/search?part=snippet&type=video&maxResults=6&q=" + query);
            request.Headers.Add("X-Goog-Api-Key", apiKey);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("YouTube search is unavailable.");
            if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
                throw new InvalidDataException("YouTube search response is too large.");
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int count;
            while ((count = await source.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + count > MaximumResponseBytes) throw new InvalidDataException("YouTube search response is too large.");
                buffer.Write(chunk, 0, count);
            }
            buffer.Position = 0;
            using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: timeout.Token);
            if (!string.Equals(await store.GetPreferenceAsync(ConsentPreference, timeout.Token), "true", StringComparison.Ordinal))
                throw new YouTubeConsentRequiredException();
            await policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.CatalogQuery,
                MediaRequestTrigger.Manual, timeout.Token);
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
            var candidates = new List<YouTubeTrailerCandidate>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray())
            {
                if (candidates.Count == 6) break;
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Object
                    || !id.TryGetProperty("videoId", out var idValue) || idValue.ValueKind != JsonValueKind.String
                    || idValue.GetString() is not { } videoId || !seen.Add(videoId)
                    || !YouTubeTrailerService.TryNormalizeVideoId("https://youtu.be/" + videoId, out _)
                    || !item.TryGetProperty("snippet", out var snippet) || snippet.ValueKind != JsonValueKind.Object) continue;
                static string ReadText(JsonElement element, string key)
                {
                    if (!element.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return string.Empty;
                    var text = WebUtility.HtmlDecode(value.GetString() ?? string.Empty).Trim();
                    return text.Length <= 200 ? text : text[..200];
                }
                var candidateTitle = ReadText(snippet, "title");
                if (candidateTitle.Length == 0) continue;
                candidates.Add(new YouTubeTrailerCandidate(videoId, candidateTitle, ReadText(snippet, "channelTitle")));
            }
            return candidates;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref policyRevoked) != 0 && !cancellationToken.IsCancellationRequested)
        {
            throw new MediaPolicyDeniedException("Trailer network access was disabled.");
        }
        finally { policy.Changed -= OnPolicyChanged; }
    }
}
