using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Cross-compositor Linux video surface backed by libmpv's software render API (MPV_RENDER_API_TYPE_SW)
/// into an Avalonia <see cref="WriteableBitmap"/>. Works reliably on Wayland, X11, Gamescope, Vulkan,
/// and software compositors, supports rounded Border clipping inside ScrollViewer, and allows multiple
/// simultaneous inline description videos without OpenGL context conflicts.
/// </summary>
public sealed class VideoSurface : UserControl
{
    private const int DefaultRenderWidth = 640;
    private const int DefaultRenderHeight = 360;
    private const int MaxRenderDimension = 1280;

    private readonly Image _image;
    private LibMpvPlayer? _player;
    private WriteableBitmap? _bitmap;
    private string? _source;
    private bool _attached;
    private bool _muted;
    private double _volumePercent = 100;
    private int _frameQueued;
    private bool _rendered;
    private int _renderWidth;
    private int _renderHeight;

    internal bool IsPlayerReady => _player is not null;
    internal bool IsPlaying => _rendered && _player?.HasPlaybackPosition() == true;
    internal bool MuteAndLoop { get; set; }
    internal string? CurrentSource => _source;
    internal event Action<string>? PlaybackFailed;
    internal event Action? FirstFrameRendered;

    public VideoSurface()
    {
        _image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Content = _image;
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        SizeChanged += OnSurfaceSizeChanged;
    }

    internal void SetSource(string? source)
    {
        if (string.Equals(_source, source, StringComparison.Ordinal)) return;
        var previousIsRemote = IsRemoteUrl(_source);
        var nextIsRemote = IsRemoteUrl(source);
        _source = source;
        _rendered = false;

        if (!_attached) return;

        if (string.IsNullOrWhiteSpace(source))
        {
            if (_player is { } existing)
                RunPlaybackAction(() => existing.SetPaused(true));
            return;
        }

        if (_player is null || previousIsRemote != nextIsRemote)
        {
            ReleasePlayer();
            TryEnsurePlayer();
            return;
        }

        var player = _player;
        RunPlaybackAction(() =>
        {
            player.LoadFile(source);
            player.SetMuted(MuteAndLoop || _muted);
            player.SetPaused(false);
        });
    }

    internal void TogglePause()
    {
        if (_player is { } player) RunPlaybackAction(player.TogglePause);
    }

    internal double? Position => _player?.Position;
    internal double? Duration => _player?.Duration;

    internal void Seek(double seconds)
    {
        if (_player is { } player) RunPlaybackAction(() => player.SeekAbsolute(seconds));
    }

    internal void SetMuted(bool muted)
    {
        _muted = muted;
        if (_player is { } player) RunPlaybackAction(() => player.SetMuted(muted));
    }

    internal void SetVolume(double volumePercent)
    {
        _volumePercent = Math.Clamp(volumePercent, 0, 100);
        if (_player is { } player)
        {
            RunPlaybackAction(() =>
            {
                player.SetVolume(_volumePercent);
                player.SetMuted(_volumePercent <= 0.1);
            });
        }
    }

    internal void CheckPlaybackError()
    {
        if (_player?.ReadPlaybackError() is { } error) PlaybackFailed?.Invoke(error);
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        _image.Stretch = MuteAndLoop ? Stretch.UniformToFill : Stretch.Uniform;
        if (!string.IsNullOrWhiteSpace(_source))
            TryEnsurePlayer();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ReleasePlayer();
        _image.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _renderWidth = 0;
        _renderHeight = 0;
    }

    private void OnSurfaceSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_attached && _player is not null)
            QueueFrame();
    }

    private void TryEnsurePlayer()
    {
        if (!_attached || _player is not null || string.IsNullOrWhiteSpace(_source)) return;
        try
        {
            _player = new LibMpvPlayer(QueueFrame, _source, MuteAndLoop);
            if (!MuteAndLoop)
            {
                _player.SetVolume(_volumePercent);
                _player.SetMuted(_muted);
            }
            QueueFrame();
        }
        catch (DllNotFoundException) { PlaybackFailed?.Invoke("Install libmpv to play videos inside LaunchLess."); }
        catch (Exception error) when (error is InvalidOperationException or EntryPointNotFoundException or BadImageFormatException)
        {
            PlaybackFailed?.Invoke(error.Message);
        }
    }

    private void QueueFrame()
    {
        if (Interlocked.Exchange(ref _frameQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(RenderPendingFrame, DispatcherPriority.Render);
    }

    private void RenderPendingFrame()
    {
        Volatile.Write(ref _frameQueued, 0);
        if (!_attached || _player is not { } player) return;

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var targetW = Bounds.Width > 8 ? (int)Math.Round(Bounds.Width * scale) : DefaultRenderWidth;
        var targetH = Bounds.Height > 8 ? (int)Math.Round(Bounds.Height * scale) : DefaultRenderHeight;
        if (targetW > MaxRenderDimension || targetH > MaxRenderDimension)
        {
            var ratio = Math.Min((double)MaxRenderDimension / targetW, (double)MaxRenderDimension / targetH);
            targetW = Math.Max(16, (int)Math.Round(targetW * ratio));
            targetH = Math.Max(16, (int)Math.Round(targetH * ratio));
        }
        // Align width to even pixels for clean YUV->RGB conversion in libswscale.
        targetW = Math.Max(16, targetW & ~1);
        targetH = Math.Max(16, targetH & ~1);

        if (_bitmap is null || _renderWidth != targetW || _renderHeight != targetH)
        {
            _image.Source = null;
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(
                new PixelSize(targetW, targetH),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
            _renderWidth = targetW;
            _renderHeight = targetH;
            _image.Source = _bitmap;
        }

        RunPlaybackAction(() =>
        {
            if (!player.HasPendingFrame() && _rendered) return;
            using (var fb = _bitmap.Lock())
            {
                if (!player.RenderSoftware(fb.Address, targetW, targetH, fb.RowBytes))
                    return;
            }
            _image.InvalidateVisual();
            var wasRendered = _rendered;
            _rendered = true;
            if (!wasRendered)
                FirstFrameRendered?.Invoke();
        });
    }

    private static bool IsRemoteUrl(string? source) =>
        !string.IsNullOrWhiteSpace(source)
        && Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private void ReleasePlayer()
    {
        _player?.Dispose();
        _player = null;
        _rendered = false;
    }

    private void RunPlaybackAction(Action action)
    {
        try { action(); }
        catch (InvalidOperationException error) { PlaybackFailed?.Invoke(error.Message); }
    }
}
