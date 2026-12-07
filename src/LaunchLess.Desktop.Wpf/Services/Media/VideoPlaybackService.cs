using System.Windows;
using System.Windows.Threading;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Services.Media;

public sealed class VideoPlaybackService : IDisposable
{
    private VideoPlayerWindow? _window;
    private VideoPlayerWindow? _trailerWindow;
    private bool _trailerPreview;
    private bool _trailerPreviewVisible;
    private bool _embeddedPreview;
    private IDisposable? _trailerAudioSuspension;
    private bool _disposed;
    private readonly AudioPlaybackCoordinator? _audio;

    public VideoPlaybackService(AudioPlaybackCoordinator? audio = null) => _audio = audio;

    public VideoPlayerWindow? ActiveWindow => _window;
    public bool IsWindowActive => _window is { IsVisible: true, IsActive: true };
    internal bool IsTrailerPreviewActive => _trailerWindow is not null && _trailerPreview;
    internal bool IsTrailerPreviewVisible => _trailerWindow is not null && _trailerPreview && _trailerPreviewVisible;
    public event Action<bool>? TrailerPreviewVisibilityChanged;

    // configure: lets the owner set up the window (where it goes, what it says) before it is shown.
    public async Task PlayAsync(MediaAsset selected, IReadOnlyList<MediaAsset> collection, Window owner, Action<VideoPlayerWindow>? configure = null, bool? cinemaMode = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(owner);

        var playlist = VideoPlaybackMediaResolver.CreatePlaylist(selected, collection, out var selectedIndex, out var error);
        if (playlist.Count == 0)
            throw new InvalidOperationException(LocalizationService.Translate(string.IsNullOrWhiteSpace(error)
                ? "No playable video clips are available." : error));

        var audioSuspension = _audio?.SuspendForVideo();
        CloseCurrentWindow();
        _window?.Close();
        var window = new VideoPlayerWindow(owner is ControllerWindow, previewMode: false, cinemaMode: cinemaMode);
        if (owner is ControllerWindow consoleOwner) consoleOwner.ApplyPopupAppearance(window);
        _window = window;
        window.Owner = owner;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window)) _window = null;
            audioSuspension?.Dispose();
        };
        try
        {
            configure?.Invoke(window);
            window.Show();
            await window.OpenAsync(playlist, selectedIndex);
        }
        catch
        {
            audioSuspension?.Dispose();
            if (window.IsVisible) window.Close();
            throw;
        }
    }

    public bool HandleControllerAction(ControllerAction action)
    {
        var window = _window;
        if (window is null || !window.IsVisible) return false;
        if (!window.IsActive && !(ReferenceEquals(window, _trailerWindow) && _trailerPreview)) return false;
        return window.HandleControllerAction(action);
    }

    public void SetTrailerPreviewAudioEnabled(bool enabled)
    {
        var window = _trailerWindow;
        if (window is null || !_trailerPreview) return;
        void Apply()
        {
            if (ReferenceEquals(_trailerWindow, window) && _trailerPreview)
            {
                if (enabled) _trailerAudioSuspension ??= _audio?.SuspendForVideo();
                window.SetTrailerPreviewAudioEnabled(enabled);
                if (!enabled)
                {
                    _trailerAudioSuspension?.Dispose();
                    _trailerAudioSuspension = null;
                }
            }
        }
        if (window.Dispatcher.CheckAccess()) Apply();
        else window.Dispatcher.BeginInvoke(new Action(Apply));
    }

    public async Task<bool> PlayTrailerStreamAsync(IReadOnlyList<VideoPlaybackItem> playlist, Window owner,
        bool preview, bool muted, CancellationToken cancellationToken, Task? startPlayback = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();
        if (playlist.Count == 0) return false;
        using var audioSuspension = muted ? null : _audio?.SuspendForVideo();

        var dispatcher = owner.Dispatcher;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        VideoPlayerWindow? window = null;
        UIElement? surface = null;
        var firstFrameDisplayed = false;
        await dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            CloseCurrentWindow();
            window = new VideoPlayerWindow(owner is ControllerWindow, preview);
            if (owner is ControllerWindow consoleOwner) consoleOwner.ApplyPopupAppearance(window);
            window.Owner = owner;
            _window = _trailerWindow = window;
            _trailerPreview = preview;
            SetTrailerPreviewVisible(false);
            _embeddedPreview = preview && owner is ITrailerPreviewHost;
            var embedded = _embeddedPreview;
            if (embedded) TrailerPreviewLog.Write($"play: {playlist.Count} item(s), muted={muted}");
            window.FirstFrameDisplayed += (_, _) =>
            {
                firstFrameDisplayed = true;
                if (preview && ReferenceEquals(_trailerWindow, window)) SetTrailerPreviewVisible(true);
            };
            // the trailer is over: its sound button goes away and the music it paused comes back while the picture fades out
            window.PreviewEnded += (_, _) =>
            {
                if (!ReferenceEquals(_trailerWindow, window)) return;
                SetTrailerPreviewVisible(false);
                if (owner is MainWindow && embedded)
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (ReferenceEquals(_trailerWindow, window)) window.Close();
                    }));
            };
            if (_embeddedPreview)
            {
                surface = window.DetachBackgroundSurface();
                ((ITrailerPreviewHost)owner).AttachTrailerBackground(surface);
            }
            window.Closed += (_, _) =>
            {
                if (surface is not null && owner is ITrailerPreviewHost host) host.DetachTrailerBackground(surface);
                if (embedded) TrailerPreviewLog.Write($"closed, surface still in Console: {surface is FrameworkElement { Parent: not null }}");
                if (ReferenceEquals(_window, window)) _window = null;
                if (ReferenceEquals(_trailerWindow, window))
                {
                    _trailerWindow = null;
                    _trailerPreview = false;
                    _embeddedPreview = false;
                    SetTrailerPreviewVisible(false);
                }
                closed.TrySetResult(true);
            };
            if (!_embeddedPreview) window.Show();
            _ = window.OpenAsync(playlist, 0, muted, preview ? .35 : 1,
                autoplay: startPlayback is null || startPlayback.IsCompletedSuccessfully);
        }, DispatcherPriority.Normal, cancellationToken);

        using var registration = cancellationToken.Register(() =>
        {
            if (window is null) return;
            if (dispatcher.CheckAccess())
            {
                if (ReferenceEquals(_trailerWindow, window)) window.Close();
            }
            else dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(_trailerWindow, window)) window.Close();
            }));
        });
        try
        {
            if (startPlayback is not null && await Task.WhenAny(startPlayback, closed.Task).WaitAsync(cancellationToken) == startPlayback)
            {
                await startPlayback;
                await dispatcher.InvokeAsync(() =>
                {
                    if (window is not null && ReferenceEquals(_trailerWindow, window)) window.StartPreparedPlayback();
                }, DispatcherPriority.Normal, cancellationToken);
            }
            await closed.Task.WaitAsync(cancellationToken);
            return firstFrameDisplayed;
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested && window is not null && ReferenceEquals(_trailerWindow, window))
                await dispatcher.InvokeAsync(window.Close, DispatcherPriority.Normal);
        }
    }

    public void StopTrailerStream(bool previewOnly = false)
    {
        var window = _trailerWindow;
        if (window is null || previewOnly && !_trailerPreview) return;
        void CloseWindow()
        {
            window.Close();
            if (ReferenceEquals(_trailerWindow, window)) _trailerWindow = null;
            if (ReferenceEquals(_window, window)) _window = null;
            _trailerPreview = false;
            _embeddedPreview = false;
            SetTrailerPreviewVisible(false);
        }
        if (window.Dispatcher.CheckAccess()) CloseWindow();
        else window.Dispatcher.BeginInvoke(new Action(CloseWindow));
    }

    public void Close()
    {
        var window = _window;
        _window = null;
        _trailerWindow = null;
        _trailerPreview = false;
        SetTrailerPreviewVisible(false);
        _embeddedPreview = false;
        if (window is not null) window.Close();
    }

    private void CloseCurrentWindow()
    {
        var window = _window;
        _window = null;
        if (ReferenceEquals(_trailerWindow, window))
        {
            _trailerWindow = null;
            _trailerPreview = false;
            SetTrailerPreviewVisible(false);
            _embeddedPreview = false;
        }
        if (window is not null) window.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }

    private void SetTrailerPreviewVisible(bool visible)
    {
        if (!visible)
        {
            _trailerAudioSuspension?.Dispose();
            _trailerAudioSuspension = null;
        }
        if (_trailerPreviewVisible == visible) return;
        _trailerPreviewVisible = visible;
        TrailerPreviewVisibilityChanged?.Invoke(visible);
    }
}
