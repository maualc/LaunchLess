using Avalonia.Threading;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// LibMpvPlayer-backed local music and per-game soundtrack player for Avalonia Desktop & Console Mode.
/// Supports Play/Pause/Resume/Stop, Next/Previous, Seek, Shuffle, Repeat (Off/All/One), Volume, Mute,
/// and queue management with clean TrackChanged / StateChanged / QueueChanged events.
/// </summary>
public sealed class LocalMusicPlayerService : IDisposable
{
    private readonly CoreLocalMusicLibraryService _library;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private LibMpvPlayer? _player;
    private CoreMusicTrack? _currentTrack;
    private bool _isPlaying;
    private bool _isPaused;
    private bool _isMuted;
    private double _volume = 60;
    private string? _lastError;
    private bool _disposed;

    public event Action<CoreMusicTrack?>? TrackChanged;
    public event Action? StateChanged;
    public event Action? QueueChanged;

    public CoreLocalMusicLibraryService Library => _library;
    public CoreMusicTrack? CurrentTrack => _currentTrack;
    public IReadOnlyList<CoreMusicTrack> Queue => _library.Queue;
    public bool IsPlaying => _isPlaying;
    public bool IsPaused => _isPaused;
    public bool ShuffleEnabled => _library.ShuffleEnabled;
    public MusicRepeatMode RepeatMode => _library.RepeatMode;
    public string? LastError => _lastError;

    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 60;
            if (Math.Abs(_volume - clamped) < 0.05) return;
            _volume = clamped;
            ApplyVolumeToPlayer();
            StateChanged?.Invoke();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted == value) return;
            _isMuted = value;
            ApplyVolumeToPlayer();
            StateChanged?.Invoke();
        }
    }

    public LocalMusicPlayerService(CoreLocalMusicLibraryService library)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _pollTimer.Tick += (_, _) => PollPlayback();
    }

    public async Task LoadLibraryAndQueueAsync(CancellationToken cancellationToken = default)
    {
        await _library.LoadAsync(cancellationToken);
        var tracks = await _library.ScanLibraryAsync(cancellationToken);
        SetQueue(tracks, autoPlay: false);
    }

    public async Task<bool> SwitchToGameSoundtrackAsync(long gameId, bool autoPlay = true, CancellationToken cancellationToken = default)
    {
        var tracks = await _library.GetGameSoundtrackTracksAsync(gameId, cancellationToken);
        if (tracks.Count == 0) return false;
        SetQueue(tracks, autoPlay);
        return true;
    }

    public void SetQueue(IEnumerable<CoreMusicTrack> tracks, bool autoPlay = false, string? startAtPath = null)
    {
        _library.SetQueue(tracks, startAtPath ?? _currentTrack?.Path);
        QueueChanged?.Invoke();
        if (autoPlay && _library.CurrentTrack is { } first)
            Play(first);
        else
            StateChanged?.Invoke();
    }

    public void Play(CoreMusicTrack? track = null)
    {
        if (_disposed) return;

        var target = track is not null
            ? (_library.SelectTrack(track.Path) ?? track)
            : (_currentTrack ?? _library.CurrentTrack ?? _library.SelectIndex(0));

        if (target is null)
        {
            Stop();
            return;
        }

        if (_currentTrack is not null
            && string.Equals(_currentTrack.Path, target.Path, StringComparison.OrdinalIgnoreCase)
            && _player is not null
            && _isPaused)
        {
            Resume();
            return;
        }

        StartTrack(target);
    }

    public void PlayPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var track = _library.SelectTrack(path) ?? _library.BuildTrack(path);
        Play(track);
    }

    public void Pause()
    {
        if (_disposed || _player is null || !_isPlaying) return;
        RunMpv(() =>
        {
            _player.SetPaused(true);
            _isPlaying = false;
            _isPaused = true;
            _pollTimer.Stop();
        });
        StateChanged?.Invoke();
    }

    public void Resume()
    {
        if (_disposed) return;
        if (_player is null)
        {
            if (_currentTrack is not null || _library.CurrentTrack is not null)
                Play(_currentTrack ?? _library.CurrentTrack);
            return;
        }

        RunMpv(() =>
        {
            _player.SetPaused(false);
            _isPlaying = true;
            _isPaused = false;
            _pollTimer.Start();
        });
        StateChanged?.Invoke();
    }

    public void TogglePlayPause()
    {
        if (_isPlaying) Pause();
        else Resume();
    }

    public void Stop()
    {
        _pollTimer.Stop();
        DisposePlayer();
        var hadState = _isPlaying || _isPaused;
        _isPlaying = false;
        _isPaused = false;
        if (hadState) StateChanged?.Invoke();
    }

    public void Next(bool userInitiated = true)
    {
        if (_disposed) return;
        var next = _library.Next(userInitiated);
        if (next is null)
        {
            Stop();
            return;
        }
        StartTrack(next);
    }

    public void Previous()
    {
        if (_disposed) return;
        // If more than 4 seconds into current track, restart it instead of jumping back
        if (_player is { Position: > 4.0 } && _currentTrack is not null)
        {
            Seek(TimeSpan.Zero);
            return;
        }

        var prev = _library.Previous();
        if (prev is null)
        {
            Stop();
            return;
        }
        StartTrack(prev);
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed || _player is null) return;
        RunMpv(() => _player.SeekAbsolute(Math.Max(0, position.TotalSeconds)));
    }

    public void SetShuffle(bool enabled)
    {
        _library.SetShuffleEnabled(enabled);
        _ = _library.SetShuffleEnabledAsync(enabled);
        StateChanged?.Invoke();
    }

    public MusicRepeatMode CycleRepeatMode()
    {
        var next = _library.CycleRepeatMode();
        _ = _library.SetRepeatModeAsync(next);
        StateChanged?.Invoke();
        return next;
    }

    public void SetRepeatMode(MusicRepeatMode mode)
    {
        _library.SetRepeatMode(mode);
        _ = _library.SetRepeatModeAsync(mode);
        StateChanged?.Invoke();
    }

    public void NotifyTrackMetadataUpdated(CoreMusicTrack? updated)
    {
        if (updated is not null && _currentTrack is not null
            && string.Equals(_currentTrack.Path, updated.Path, StringComparison.OrdinalIgnoreCase))
        {
            _currentTrack = updated;
            TrackChanged?.Invoke(_currentTrack);
        }
        QueueChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public (TimeSpan Position, TimeSpan Duration) GetPlaybackProgress()
    {
        if (_disposed || _player is null) return (TimeSpan.Zero, TimeSpan.Zero);
        try
        {
            var duration = _player.Duration is > 0 and < 86400 ? TimeSpan.FromSeconds(_player.Duration.Value) : TimeSpan.Zero;
            var position = _player.Position is >= 0 and < 86400 ? TimeSpan.FromSeconds(_player.Position.Value) : TimeSpan.Zero;
            if (duration > TimeSpan.Zero && position > duration) position = duration;
            return (position, duration);
        }
        catch
        {
            return (TimeSpan.Zero, TimeSpan.Zero);
        }
    }

    private void StartTrack(CoreMusicTrack track)
    {
        _pollTimer.Stop();
        DisposePlayer();
        _lastError = null;
        _currentTrack = track;

        if (!File.Exists(track.Path))
        {
            _lastError = $"Audio file not found: {track.Title}";
            _isPlaying = false;
            _isPaused = false;
            TrackChanged?.Invoke(_currentTrack);
            StateChanged?.Invoke();
            return;
        }

        RunMpv(() =>
        {
            var effectiveVol = _isMuted ? 0 : _volume;
            _player = new LibMpvPlayer(track.Path, effectiveVol, paused: false);
            if (_isMuted) _player.SetMuted(true);
            _isPlaying = true;
            _isPaused = false;
            _pollTimer.Start();
        });

        TrackChanged?.Invoke(_currentTrack);
        StateChanged?.Invoke();
    }

    private void PollPlayback()
    {
        if (_disposed || _player is null || !_isPlaying) return;
        try
        {
            var err = _player.ReadPlaybackError();
            if (err is not null)
            {
                _lastError = err;
                AppDiagnosticsLog.Warning("Local music", $"Playback error on {_currentTrack?.Title}: {err}");
                Next(userInitiated: false);
                return;
            }

            if (_player.EndReached)
            {
                if (_library.RepeatMode == MusicRepeatMode.One && _currentTrack is not null)
                {
                    StartTrack(_currentTrack);
                }
                else
                {
                    Next(userInitiated: false);
                }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _lastError = error.Message;
            Stop();
        }
    }

    private void ApplyVolumeToPlayer()
    {
        if (_disposed || _player is null) return;
        RunMpv(() =>
        {
            _player.SetMuted(_isMuted);
            _player.SetVolume(_isMuted ? 0 : _volume);
        });
    }

    private void RunMpv(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error is InvalidOperationException or FileNotFoundException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _lastError = error.Message;
            _isPlaying = false;
            _isPaused = false;
            DisposePlayer();
            AppDiagnosticsLog.Warning("Local music", "Local music playback failed.", error);
        }
    }

    private void DisposePlayer()
    {
        try { _player?.Dispose(); } catch { }
        _player = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        DisposePlayer();
    }
}
