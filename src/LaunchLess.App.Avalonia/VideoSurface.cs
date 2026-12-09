using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;

namespace LaunchLess.App.Avalonia;

public sealed class VideoSurface : OpenGlControlBase
{
    private LibMpvPlayer? _player;
    private string? _source;
    private bool _sourceRequiresReinit;
    private bool _glInitialized;
    private bool _muted;
    private double _volumePercent = 100;
    private int _frameQueued;
    private bool _rendered;

    internal bool IsPlayerReady => _player is not null;
    internal bool IsPlaying => _rendered && _player?.HasPlaybackPosition() == true;
    internal bool MuteAndLoop { get; set; }
    internal string? CurrentSource => _source;
    internal event Action<string>? PlaybackFailed;
    internal event Action? FirstFrameRendered;

    internal void SetSource(string? source)
    {
        if (string.Equals(_source, source, StringComparison.Ordinal)) return;
        var previousIsRemote = IsRemoteUrl(_source);
        var nextIsRemote = IsRemoteUrl(source);
        _source = source;
        _rendered = false;

        if (_player is not { } player)
        {
            if (_glInitialized && !string.IsNullOrWhiteSpace(source))
                RequestNextFrameRendering();
            return;
        }
        if (string.IsNullOrWhiteSpace(source))
        {
            RunPlaybackAction(() => player.SetPaused(true));
            return;
        }
        // Switching between local file and remote stream requires recreating libmpv with the matching protocol whitelist.
        if (previousIsRemote != nextIsRemote)
        {
            _sourceRequiresReinit = true;
            RequestNextFrameRendering();
            return;
        }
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

    protected override void OnOpenGlInit(GlInterface gl)
    {
        _glInitialized = true;
        TryEnsurePlayer(gl);
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_sourceRequiresReinit)
        {
            _sourceRequiresReinit = false;
            ReleasePlayer();
        }
        if (_player is null && !string.IsNullOrWhiteSpace(_source))
            TryEnsurePlayer(gl);
        if (_player is not { } player) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        RunPlaybackAction(() =>
        {
            var wasRendered = _rendered;
            player.Render(fb, Math.Max(1, (int)(Bounds.Width * scale)), Math.Max(1, (int)(Bounds.Height * scale)));
            _rendered = true;
            if (!wasRendered)
                Dispatcher.UIThread.Post(() => FirstFrameRendered?.Invoke(), DispatcherPriority.Normal);
        });
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        _glInitialized = false;
        ReleasePlayer();
    }

    protected override void OnOpenGlLost()
    {
        _glInitialized = false;
        ReleasePlayer();
    }

    private void TryEnsurePlayer(GlInterface gl)
    {
        if (_player is not null || string.IsNullOrWhiteSpace(_source)) return;
        try
        {
            _player = new LibMpvPlayer(gl.GetProcAddress, QueueFrame, _source, MuteAndLoop);
            if (!MuteAndLoop)
            {
                _player.SetVolume(_volumePercent);
                _player.SetMuted(_muted);
            }
        }
        catch (DllNotFoundException) { PlaybackFailed?.Invoke("Install libmpv to play videos inside LaunchLess."); }
        catch (Exception error) when (error is InvalidOperationException or EntryPointNotFoundException or BadImageFormatException)
        {
            PlaybackFailed?.Invoke(error.Message);
        }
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

    private void QueueFrame()
    {
        if (Interlocked.Exchange(ref _frameQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _frameQueued, 0);
            if (_player is not null) RequestNextFrameRendering();
        }, DispatcherPriority.Render);
    }

    private void RunPlaybackAction(Action action)
    {
        try { action(); }
        catch (InvalidOperationException error) { PlaybackFailed?.Invoke(error.Message); }
    }
}
