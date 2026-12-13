using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Cross-compositor Linux video surface backed by libmpv's software render API (MPV_RENDER_API_TYPE_SW)
/// into an Avalonia <see cref="WriteableBitmap"/>. Works reliably on Wayland, X11, Gamescope, Vulkan,
/// and software compositors, supports rounded Border clipping inside ScrollViewer, and allows multiple
/// simultaneous inline description videos without OpenGL context conflicts.
/// </summary>
public sealed class VideoSurface : UserControl
{
    private const int MaxRenderDimension = 1280;

    private readonly Image _image;
    private LibMpvPlayer? _player;
    private WriteableBitmap? _bitmap;
    private string? _source;
    private bool _attached;
    private bool? _muted;
    private bool _tryingDashFallback;
    private double _volumePercent = 100;
    private int _frameQueued;
    private bool _rendered;
    private int _renderWidth;
    private int _renderHeight;

    internal bool IsPlaying => _rendered && _player?.HasPlaybackPosition() == true;
    internal bool MuteAndLoop { get; set; }
    internal bool FillViewport { get; set; }
    internal string? CurrentSource => _source;
    internal event Action<string>? PlaybackFailed;
    internal event Action? FirstFrameRendered;
    internal event Action? PlaybackEnded;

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
        _source = source;
        _tryingDashFallback = false;
        ReleasePlayer();
        if (_attached && !string.IsNullOrWhiteSpace(source))
            StartPlayer(source);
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
        var muted = _volumePercent <= 0.1;
        _muted = muted;
        if (_player is { } player)
        {
            RunPlaybackAction(() =>
            {
                player.SetVolume(_volumePercent);
                player.SetMuted(muted);
            });
        }
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        if (!string.IsNullOrWhiteSpace(_source))
            StartPlayer(_source);
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ReleasePlayer();
        _tryingDashFallback = false;
    }

    private void OnSurfaceSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_attached && _player is not null)
            QueueFrame();
    }

    private void StartPlayer(string source)
    {
        _image.Stretch = (MuteAndLoop || FillViewport) ? Stretch.UniformToFill : Stretch.Uniform;
        try
        {
            _player = new LibMpvPlayer(QueueFrame, source, MuteAndLoop, _muted ?? MuteAndLoop, _volumePercent);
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
        Dispatcher.UIThread.Post(RenderPendingFrame, DispatcherPriority.Background);
    }

    private void RenderPendingFrame()
    {
        Volatile.Write(ref _frameQueued, 0);
        if (!_attached || _player is not { } player) return;
        player.PollPlaybackEvents(out var error, out var ended);
        if (error is not null)
        {
            ReleasePlayer();
            if (!_tryingDashFallback && SteamStoreTrailerProvider.GetDashFallbackUri(_source) is { } dash)
            {
                _tryingDashFallback = true;
                StartPlayer(dash.AbsoluteUri);
            }
            else
            {
                PlaybackFailed?.Invoke(error);
            }
            return;
        }
        if (ended && !MuteAndLoop)
        {
            var wasRendered = _rendered;
            _source = null;
            ReleasePlayer();
            if (wasRendered)
                PlaybackEnded?.Invoke();
            return;
        }

        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        if (!IsEffectivelyVisible || (_rendered && Opacity <= 0.001)) return;
        if (!_rendered && !player.HasVideo) return;

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var targetW = (int)Math.Round(Bounds.Width * scale);
        var targetH = (int)Math.Round(Bounds.Height * scale);
        if (targetW > MaxRenderDimension || targetH > MaxRenderDimension)
        {
            var ratio = Math.Min((double)MaxRenderDimension / targetW, (double)MaxRenderDimension / targetH);
            targetW = Math.Max(16, (int)Math.Round(targetW * ratio));
            targetH = Math.Max(16, (int)Math.Round(targetH * ratio));
        }
        // Align width to even pixels for clean YUV->RGB conversion in libswscale.
        targetW = Math.Max(16, targetW & ~1);
        targetH = Math.Max(16, targetH & ~1);

        var resize = _bitmap is null || _renderWidth != targetW || _renderHeight != targetH;
        if (!player.HasPendingFrame() && !(_rendered && resize)) return;

        if (resize)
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
        }

        RunPlaybackAction(() =>
        {
            using (var fb = _bitmap!.Lock())
            {
                if (!player.RenderSoftware(fb.Address, targetW, targetH, fb.RowBytes))
                    return;
            }
            if (!ReferenceEquals(_image.Source, _bitmap))
                _image.Source = _bitmap;
            _image.InvalidateVisual();
            var wasRendered = _rendered;
            _rendered = true;
            if (!wasRendered)
                FirstFrameRendered?.Invoke();
        });
    }

    private void ReleasePlayer()
    {
        _player?.Dispose();
        _player = null;
        _rendered = false;
        _image.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private void RunPlaybackAction(Action action)
    {
        try { action(); }
        catch (InvalidOperationException error) { PlaybackFailed?.Invoke(error.Message); }
    }
}
