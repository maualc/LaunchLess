using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;

namespace LaunchLess.App.Avalonia;

public sealed class VideoSurface : OpenGlControlBase
{
    private LibMpvPlayer? _player;
    private string? _source;
    private int _frameQueued;
    private bool _rendered;

    internal bool IsPlayerReady => _player is not null;
    internal bool IsPlaying => _rendered && _player?.HasPlaybackPosition() == true;
    internal bool MuteAndLoop { get; set; }
    internal string? CurrentSource => _source;
    internal event Action<string>? PlaybackFailed;

    internal void SetSource(string? source)
    {
        if (string.Equals(_source, source, StringComparison.Ordinal)) return;
        _source = source;
        if (_player is not { } player) return;
        if (string.IsNullOrWhiteSpace(source))
            RunPlaybackAction(() => player.SetPaused(true));
        else
            RunPlaybackAction(() => { player.LoadFile(source); player.SetPaused(false); });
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

    internal void SetVolume(double volumePercent)
    {
        if (_player is { } player) RunPlaybackAction(() => player.SetVolume(Math.Clamp(volumePercent, 0, 100)));
    }

    internal void CheckPlaybackError()
    {
        if (_player?.ReadPlaybackError() is { } error) PlaybackFailed?.Invoke(error);
    }

    protected override void OnOpenGlInit(GlInterface gl)
    {
        try
        {
            if (_source is { } source) _player = new LibMpvPlayer(gl.GetProcAddress, QueueFrame, source, MuteAndLoop);
        }
        catch (DllNotFoundException) { PlaybackFailed?.Invoke("Install libmpv to play videos inside LaunchLess."); }
        catch (Exception error) when (error is InvalidOperationException or EntryPointNotFoundException or BadImageFormatException)
        {
            PlaybackFailed?.Invoke(error.Message);
        }
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_player is not { } player) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        RunPlaybackAction(() =>
        {
            player.Render(fb, Math.Max(1, (int)(Bounds.Width * scale)), Math.Max(1, (int)(Bounds.Height * scale)));
            _rendered = true;
        });
    }

    protected override void OnOpenGlDeinit(GlInterface gl) => ReleasePlayer();
    protected override void OnOpenGlLost() => ReleasePlayer();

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
