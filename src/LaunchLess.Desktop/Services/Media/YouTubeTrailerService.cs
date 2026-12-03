using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;

namespace LaunchLess.Desktop.Services.Media;

public sealed class YouTubeTrailerService : INotifyPropertyChanged, IDisposable
{
    private const string PreferencePrefix = "gameMedia.youtubeTrailer.";
    private static readonly Regex VideoIdPattern = new(@"\A[A-Za-z0-9_-]{11}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly LibraryStore _store;
    private readonly AudioPlaybackCoordinator _audio;
    private readonly MediaPolicyService _policy;
    private readonly Dispatcher _dispatcher;
    private IDisposable? _externalVideoSuspension;
    private string? _videoId;
    private string _statusKey = "YouTubeTrailerNoLink";
    private long? _selectedGameId;
    private int _selectionGeneration;
    private bool _isExternalPlaybackActive;
    private bool _disposed;

    public YouTubeTrailerService(LibraryStore store, AudioPlaybackCoordinator audio, Dispatcher? dispatcher = null)
    {
        _store = store;
        _audio = audio;
        _policy = new MediaPolicyService(store);
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public int SelectionVersion => Volatile.Read(ref _selectionGeneration);
    public bool IsCurrentSelection(long gameId, int version) => !_disposed && _selectedGameId == gameId && SelectionVersion == version;
    public bool HasSelectedTrailer => _videoId is not null;
    public string SelectedTrailerLabel => HasSelectedTrailer
        ? LocalizationService.Format("YouTubeTrailerAssigned", _videoId!)
        : LocalizationService.TranslateKey("YouTubeTrailerNoLink");
    public string Status => LocalizationService.TranslateKey(_statusKey);
    public bool IsExternalPlaybackActive
    {
        get => _isExternalPlaybackActive;
        private set
        {
            if (_isExternalPlaybackActive == value) return;
            _isExternalPlaybackActive = value;
            OnPropertyChanged();
        }
    }

    public void SelectGame(long? gameId)
    {
        if (_selectedGameId == gameId) return;
        _selectedGameId = gameId;
        var generation = Interlocked.Increment(ref _selectionGeneration);
        _videoId = null;
        OnPropertyChanged(nameof(HasSelectedTrailer));
        OnPropertyChanged(nameof(SelectedTrailerLabel));
        SetStatus(IsExternalPlaybackActive ? "YouTubeTrailerExternalActive" : "YouTubeTrailerNoLink");
        if (gameId is { } id) _ = LoadSelectedGameAsync(id, generation);
    }

    public async Task<string?> GetVideoIdAsync(long gameId, CancellationToken cancellationToken = default)
    {
        var value = await _store.GetPreferenceAsync(PreferenceKey(gameId), cancellationToken);
        return value is not null && VideoIdPattern.IsMatch(value) ? value : null;
    }

    public async Task<bool> SaveForGameAsync(long gameId, string url, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) throw new ArgumentOutOfRangeException(nameof(gameId));
        if (!TryNormalizeVideoId(url, out var videoId))
        {
            SetStatus("YouTubeTrailerInvalidUrl");
            return false;
        }

        var generation = _selectedGameId == gameId ? Interlocked.Increment(ref _selectionGeneration) : -1;
        await _store.SetPreferenceAsync(PreferenceKey(gameId), videoId, cancellationToken);
        if (!_disposed && _selectedGameId == gameId && generation == Volatile.Read(ref _selectionGeneration))
        {
            _videoId = videoId;
            OnPropertyChanged(nameof(HasSelectedTrailer));
            OnPropertyChanged(nameof(SelectedTrailerLabel));
            SetStatus("YouTubeTrailerSaved");
        }
        return true;
    }

    public async Task ClearForGameAsync(long gameId, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) return;
        var generation = _selectedGameId == gameId ? Interlocked.Increment(ref _selectionGeneration) : -1;
        await _store.DeletePreferencesAsync([PreferenceKey(gameId)], cancellationToken);
        if (!_disposed && _selectedGameId == gameId && generation == Volatile.Read(ref _selectionGeneration))
        {
            _videoId = null;
            OnPropertyChanged(nameof(HasSelectedTrailer));
            OnPropertyChanged(nameof(SelectedTrailerLabel));
            SetStatus("YouTubeTrailerNoLink");
        }
    }

    public async Task<bool> OpenForGameAsync(long gameId, CancellationToken cancellationToken = default)
    {
        var selectedAtStart = _selectedGameId == gameId;
        var generation = Volatile.Read(ref _selectionGeneration);
        var videoId = await GetVideoIdAsync(gameId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || (selectedAtStart && generation != Volatile.Read(ref _selectionGeneration))) return false;
        if (videoId is null)
        {
            SetStatus("YouTubeTrailerNoLink");
            return false;
        }

        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.Streaming,
            MediaRequestTrigger.Manual, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || (selectedAtStart && generation != Volatile.Read(ref _selectionGeneration))) return false;
        return OpenVideo(videoId);
    }

    public async Task<bool> OpenSearchCandidateAsync(long gameId, int selectionVersion, string videoId,
        CancellationToken cancellationToken = default)
    {
        _ = CreateWatchUri(videoId);
        if (!IsCurrentSelection(gameId, selectionVersion)) return false;
        if (!string.Equals(await _store.GetPreferenceAsync(YouTubeTrailerSearch.ConsentPreference, cancellationToken), "true", StringComparison.Ordinal))
            throw new YouTubeConsentRequiredException();
        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.Streaming,
            MediaRequestTrigger.Manual, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return IsCurrentSelection(gameId, selectionVersion) && OpenVideo(videoId);
    }

    public async Task SearchInBrowserAsync(Game game, int selectionVersion, CancellationToken cancellationToken = default)
    {
        await _policy.EnsureAllowedAsync(GameMediaKind.Trailer, MediaNetworkOperation.CatalogQuery,
            MediaRequestTrigger.Manual, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentSelection(game.Id, selectionVersion)) return;
        var query = Uri.EscapeDataString(game.Title + " official trailer");
        using var browser = Process.Start(new ProcessStartInfo("https://www.youtube.com/results?search_query=" + query)
            { UseShellExecute = true });
    }

    public void FinishExternalPlayback()
    {
        if (_externalVideoSuspension is null) return;
        _externalVideoSuspension.Dispose();
        _externalVideoSuspension = null;
        IsExternalPlaybackActive = false;
        SetStatus("YouTubeTrailerPlaybackFinished");
    }

    public static bool TryNormalizeVideoId(string? value, out string videoId)
    {
        videoId = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var input = value.Trim();
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

        var host = uri.IdnHost.ToLowerInvariant();
        string? candidate = host switch
        {
            "youtu.be" or "www.youtu.be" => uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var id] ? id : null,
            "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" =>
                GetYouTubeVideoId(uri),
            _ => null
        };
        if (candidate is null || !VideoIdPattern.IsMatch(candidate)) return false;
        videoId = candidate;
        return true;
    }

    public static Uri CreateWatchUri(string videoId)
    {
        ArgumentNullException.ThrowIfNull(videoId);
        if (!VideoIdPattern.IsMatch(videoId)) throw new ArgumentException("Invalid YouTube video ID.", nameof(videoId));
        return new Uri("https://www.youtube.com/watch?v=" + Uri.EscapeDataString(videoId), UriKind.Absolute);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _selectionGeneration);
        _audio.StopByUser();
        FinishExternalPlayback();
    }

    private async Task LoadSelectedGameAsync(long gameId, int generation)
    {
        string? value;
        try { value = await _store.GetPreferenceAsync(PreferenceKey(gameId)); }
        catch { value = null; }
        var videoId = value is not null && VideoIdPattern.IsMatch(value) ? value : null;
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || generation != Volatile.Read(ref _selectionGeneration) || _selectedGameId != gameId) return;
                _videoId = videoId;
                OnPropertyChanged(nameof(HasSelectedTrailer));
                OnPropertyChanged(nameof(SelectedTrailerLabel));
                SetStatus(IsExternalPlaybackActive ? "YouTubeTrailerExternalActive" :
                    videoId is null ? "YouTubeTrailerNoLink" : "YouTubeTrailerReady");
            }, DispatcherPriority.DataBind);
        }
        catch (TaskCanceledException) when (_dispatcher.HasShutdownStarted) { }
    }

    private bool OpenVideo(string videoId)
    {
        IDisposable? newSuspension = null;
        try
        {
            if (_externalVideoSuspension is null) newSuspension = _audio.SuspendForVideo();
            using var process = Process.Start(new ProcessStartInfo(CreateWatchUri(videoId).AbsoluteUri) { UseShellExecute = true });
            // Shell execution can reuse an existing browser and return no process handle.
            _externalVideoSuspension ??= newSuspension;
            IsExternalPlaybackActive = true;
            SetStatus("YouTubeTrailerExternalActive");
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            newSuspension?.Dispose();
            SetStatus("YouTubeTrailerOpenFailed");
            return false;
        }
    }

    private static string? GetYouTubeVideoId(Uri uri)
    {
        if (string.Equals(uri.AbsolutePath.Trim('/'), "watch", StringComparison.OrdinalIgnoreCase))
        {
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            return query["v"];
        }
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2 && segments[0] is "embed" or "shorts" or "live") return segments[1];
        return null;
    }

    private static string PreferenceKey(long gameId) => PreferencePrefix + gameId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void SetStatus(string key)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(() => SetStatus(key)));
            return;
        }
        _statusKey = key;
        OnPropertyChanged(nameof(Status));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
