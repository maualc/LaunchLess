using System.Windows;
using System.Windows.Threading;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Services.Media;

public sealed class VideoPlaybackService : IDisposable
{
    private VideoPlayerWindow? _window;
    private VideoPlayerWindow? _trailerWindow;
    private bool _trailerPreview;
    private bool _embeddedPreview;
    private bool _disposed;
    private readonly AudioPlaybackCoordinator? _audio;

    public VideoPlaybackService(AudioPlaybackCoordinator? audio = null) => _audio = audio;

    public VideoPlayerWindow? ActiveWindow => _window;
    public bool IsWindowActive => _window is { IsVisible: true, IsActive: true };
    internal bool IsTrailerPreviewActive => _trailerWindow is not null && _trailerPreview;

    public async Task PlayAsync(MediaAsset selected, IReadOnlyList<MediaAsset> collection, Window owner)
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
        var window = new VideoPlayerWindow(owner is ControllerWindow);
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

    public async Task PlayTrailerStreamAsync(IReadOnlyList<VideoPlaybackItem> playlist, Window owner,
        bool preview, bool muted, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();
        if (playlist.Count == 0) return;
        using var audioSuspension = muted ? null : _audio?.SuspendForVideo();

        var dispatcher = owner.Dispatcher;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        VideoPlayerWindow? window = null;
        UIElement? surface = null;
        await dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            CloseCurrentWindow();
            window = new VideoPlayerWindow(owner is ControllerWindow, preview);
            if (owner is ControllerWindow consoleOwner) consoleOwner.ApplyPopupAppearance(window);
            window.Owner = owner;
            _window = _trailerWindow = window;
            _trailerPreview = preview;
            _embeddedPreview = preview && owner is ControllerWindow;
            if (_embeddedPreview)
            {
                surface = window.DetachBackgroundSurface();
                ((ControllerWindow)owner).AttachTrailerBackground(surface);
            }
            window.Closed += (_, _) =>
            {
                if (surface is not null && owner is ControllerWindow console) console.DetachTrailerBackground(surface);
                if (ReferenceEquals(_window, window)) _window = null;
                if (ReferenceEquals(_trailerWindow, window))
                {
                    _trailerWindow = null;
                    _trailerPreview = false;
                    _embeddedPreview = false;
                }
                closed.TrySetResult(true);
            };
            if (!_embeddedPreview) window.Show();
            _ = window.OpenAsync(playlist, 0, muted);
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
        try { await closed.Task.WaitAsync(cancellationToken); }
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
}
