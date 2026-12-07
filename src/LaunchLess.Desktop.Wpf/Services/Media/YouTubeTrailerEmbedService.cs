using LaunchLess.Desktop.Infrastructure;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LaunchLess.Desktop.Services.Media;

public sealed class YouTubeApiKeyRequiredException() : InvalidOperationException("A YouTube Data API key is required to verify embedded trailers.");

public sealed class YouTubeTrailerEmbedService : IDisposable
{
    private const string ConsentPreference = YouTubeTrailerSearch.ConsentPreference;
    private const string ClientReferer = "https://github.com/maualc/LaunchLess/";
    private const int MaximumResponseBytes = 512 * 1024;
    private readonly LibraryStore _store;
    private readonly MediaPolicyService _policy;
    private readonly YouTubeApiKeyStore _apiKeys;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _webViewDataFolder;
    private Task<CoreWebView2Environment>? _environment;
    private WebView2CompositionControl? _view;
    private Border? _host;
    private CancellationTokenSource? _startup;
    private bool _disposed;
    private IDisposable? _previewAudioSuspension;

    public YouTubeTrailerEmbedService(LibraryStore store, MediaPolicyService policy, string dataDirectory,
        HttpClient? httpClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _apiKeys = new YouTubeApiKeyStore(Infrastructure.AppDataPaths.MachineRuntimeFor(dataDirectory));
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = Timeout.InfiniteTimeSpan;
        _webViewDataFolder = Path.Combine(Path.GetFullPath(dataDirectory), "WebView2", "YouTubeTrailer");
        _policy.Changed += Policy_Changed;
    }

    public bool HasApiKey => _apiKeys.IsConfigured;

    public Task<bool> HasConsentAsync(CancellationToken cancellationToken = default) =>
        IsConsentEnabledAsync(cancellationToken);

    public async Task<MediaCandidate?> FindEmbeddableCandidateAsync(IReadOnlyList<MediaCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(candidates);
        if (!await IsConsentEnabledAsync(cancellationToken)) throw new YouTubeConsentRequiredException();
        var apiKey = await _apiKeys.GetAsync(cancellationToken);
        if (apiKey is null) throw new YouTubeApiKeyRequiredException();

        var validCandidates = candidates
            .Where(candidate => candidate.Kind == GameMediaKind.Trailer
                && string.Equals(candidate.Provider, "IGDB", StringComparison.Ordinal)
                && YouTubeTrailerService.TryNormalizeVideoId("https://youtu.be/" + candidate.ProviderMediaId, out _))
            .GroupBy(candidate => candidate.ProviderMediaId!, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderByDescending(candidate => TrailerNameScore(candidate.DisplayName))
            .ThenBy(candidate => candidate.SortOrder)
            .Take(12)
            .ToArray();
        if (validCandidates.Length == 0) return null;

        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.CatalogQuery,
            MediaRequestTrigger.Selection, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ids = string.Join(',', validCandidates.Select(candidate => Uri.EscapeDataString(candidate.ProviderMediaId!)));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://www.googleapis.com/youtube/v3/videos?part=id%2Cstatus&id=" + ids);
        request.Headers.Add("X-Goog-Api-Key", apiKey);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("YouTube video status could not be verified.");
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("The YouTube response is too large.");
        var payload = await ReadBoundedAsync(response, timeout.Token);
        using var document = JsonDocument.Parse(payload);
        if (!await IsConsentEnabledAsync(timeout.Token)) throw new YouTubeConsentRequiredException();
        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.CatalogQuery,
            MediaRequestTrigger.Selection, timeout.Token);
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        var approvedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object
                || !status.TryGetProperty("embeddable", out var embeddable) || embeddable.ValueKind != JsonValueKind.True
                || !status.TryGetProperty("madeForKids", out var madeForKids) || madeForKids.ValueKind != JsonValueKind.False)
                continue;
            approvedIds.Add(idValue.GetString() ?? string.Empty);
        }

        return validCandidates.FirstOrDefault(candidate => approvedIds.Contains(candidate.ProviderMediaId!));
    }

    public async Task<bool> PlayAsync(MediaCandidate candidate, Border host, bool autoplay,
        CancellationToken cancellationToken = default, bool muted = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(host);
        if (candidate.Kind != GameMediaKind.Trailer || candidate.Provider != "IGDB"
            || !YouTubeTrailerService.TryNormalizeVideoId("https://youtu.be/" + candidate.ProviderMediaId, out var videoId))
            throw new InvalidDataException("The IGDB video association is invalid.");
        host.Dispatcher.VerifyAccess();
        if (host.ActualWidth < 200 || host.ActualHeight < 200) return false;
        if (!await IsConsentEnabledAsync(cancellationToken)) throw new YouTubeConsentRequiredException();
        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.Streaming,
            MediaRequestTrigger.Selection, cancellationToken);

        Stop();
        var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _startup = startup;
        var view = new WebView2CompositionControl { Focusable = true, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch };
        view.SetValue(FrameworkElement.FocusVisualStyleProperty, null);
        _view = view;
        _host = host;
        host.Child = view;
        try
        {
            var environment = await (_environment ??= CreateEnvironmentAsync());
            startup.Token.ThrowIfCancellationRequested();
            await view.EnsureCoreWebView2Async(environment).WaitAsync(TimeSpan.FromSeconds(20), startup.Token);
            startup.Token.ThrowIfCancellationRequested();
            var core = view.CoreWebView2 ?? throw new InvalidOperationException("WebView2 did not initialize the YouTube player.");
            core.IsMuted = muted;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            core.NavigationStarting += Core_NavigationStarting;
            core.NewWindowRequested += Core_NewWindowRequested;

            var embedUri = new Uri($"https://www.youtube-nocookie.com/embed/{videoId}?autoplay={(autoplay ? 1 : 0)}&mute={(muted ? 1 : 0)}&controls=1&playsinline=1&rel=0");
            var request = environment.CreateWebResourceRequest(embedUri.AbsoluteUri, "GET", null,
                "Referer: " + ClientReferer + "\r\n");
            core.NavigateWithWebResourceRequest(request);
            return true;
        }
        catch
        {
            RemoveView(view, host);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_startup, startup)) _startup = null;
            startup.Dispose();
        }
    }

    internal async Task<bool> EnablePreviewAudioAsync(Border host, AudioPlaybackCoordinator audio)
    {
        if (!ReferenceEquals(_host, host) || _view?.CoreWebView2 is not { } core) return false;
        var view = _view;
        try
        {
            // The embed starts muted for autoplay. Unmute its player before opening the WebView's audio.
            var result = await core.ExecuteScriptAsync("""
                (() => {
                    const player = document.getElementById('movie_player');
                    if (typeof player?.unMute !== 'function') return false;
                    player.unMute();
                    return !player.isMuted();
                })()
                """);
            if (result != "true" || !ReferenceEquals(_view, view) || !host.IsVisible) return false;
            core.IsMuted = false;
            _previewAudioSuspension ??= audio.SuspendForVideo();
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    internal void MutePreviewAudio(Border host)
    {
        if (!ReferenceEquals(_host, host)) return;
        if (_view?.CoreWebView2 is { } core) core.IsMuted = true;
        _previewAudioSuspension?.Dispose();
        _previewAudioSuspension = null;
    }

    public void Stop()
    {
        var startup = _startup;
        _startup = null;
        try { startup?.Cancel(); } catch (ObjectDisposedException) { }
        var view = _view;
        var host = _host;
        _view = null;
        _host = null;
        var audioSuspension = _previewAudioSuspension;
        _previewAudioSuspension = null;
        if (view is null) { audioSuspension?.Dispose(); return; }
        void Remove()
        {
            RemoveView(view, host);
            audioSuspension?.Dispose();
        }
        if (view.Dispatcher.CheckAccess()) Remove();
        else view.Dispatcher.BeginInvoke(new Action(Remove));
    }

    private Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        Directory.CreateDirectory(_webViewDataFolder);
        return CoreWebView2Environment.CreateAsync(userDataFolder: _webViewDataFolder);
    }

    private async Task<bool> IsConsentEnabledAsync(CancellationToken cancellationToken) =>
        string.Equals(await _store.GetPreferenceAsync(ConsentPreference, cancellationToken), "true", StringComparison.Ordinal);

    private static void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !(uri.IdnHost.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)))
            args.Cancel = true;
    }

    private static void Core_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (!args.IsUserInitiated || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !(uri.IdnHost.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private void Policy_Changed(MediaSettingsSnapshot settings)
    {
        if (!MediaPolicyService.Evaluate(settings, GameMediaKind.Trailer, MediaNetworkOperation.Streaming,
                MediaRequestTrigger.Selection).Allowed)
            Stop();
    }

    private static int TrailerNameScore(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        if (name.Contains("trailer", StringComparison.OrdinalIgnoreCase))
            return name.Contains("official", StringComparison.OrdinalIgnoreCase) ? 3 : 2;
        return name.Contains("gameplay", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + count > MaximumResponseBytes) throw new InvalidDataException("The YouTube response is too large.");
            await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
        }
        return buffer.ToArray();
    }

    private static void RemoveView(WebView2CompositionControl view, Border? host)
    {
        if (host is not null && ReferenceEquals(host.Child, view)) host.Child = null;
        try { view.Dispose(); }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _policy.Changed -= Policy_Changed;
        Stop();
        if (_ownsHttp) _http.Dispose();
    }
}
