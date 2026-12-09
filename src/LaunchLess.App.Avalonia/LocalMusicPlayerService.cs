using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Local music and per-game soundtrack player for Avalonia Desktop &amp; Console Mode.
/// Uses <see cref="LibMpvPlayer"/> as primary backend and automatically falls back to
/// system CLI audio players on Linux (<c>mpv</c>, <c>ffplay</c>, <c>gst-play-1.0</c>, <c>mpg123</c>, <c>cvlc</c>)
/// when <c>libmpv</c> is not installed.
/// </summary>
public sealed class LocalMusicPlayerService : IDisposable
{
    private readonly CoreLocalMusicLibraryService _library;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private LibMpvPlayer? _player;
    private LinuxProcessAudioPlayer? _fallbackPlayer;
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
            && (_player is not null || _fallbackPlayer is not null)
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
        if (_disposed || (_player is null && _fallbackPlayer is null) || !_isPlaying) return;
        if (_fallbackPlayer is not null)
        {
            _fallbackPlayer.SetPaused(true);
            _isPlaying = false;
            _isPaused = true;
            _pollTimer.Stop();
            StateChanged?.Invoke();
            return;
        }
        RunMpv(() =>
        {
            _player!.SetPaused(true);
            _isPlaying = false;
            _isPaused = true;
            _pollTimer.Stop();
        });
        StateChanged?.Invoke();
    }

    public void Resume()
    {
        if (_disposed) return;
        if (_player is null && _fallbackPlayer is null)
        {
            if (_currentTrack is not null || _library.CurrentTrack is not null)
                Play(_currentTrack ?? _library.CurrentTrack);
            return;
        }

        if (_fallbackPlayer is not null)
        {
            _fallbackPlayer.SetPaused(false);
            _isPlaying = true;
            _isPaused = false;
            _pollTimer.Start();
            StateChanged?.Invoke();
            return;
        }

        RunMpv(() =>
        {
            _player!.SetPaused(false);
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
        var currentPos = _player?.Position ?? _fallbackPlayer?.Position;
        if (currentPos is > 4.0 && _currentTrack is not null)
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
        if (_disposed) return;
        if (_fallbackPlayer is not null && _currentTrack is not null)
        {
            _fallbackPlayer.SeekAbsolute(Math.Max(0, position.TotalSeconds), _isMuted ? 0 : _volume);
            return;
        }
        if (_player is null) return;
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
        if (_disposed) return (TimeSpan.Zero, TimeSpan.Zero);
        if (_fallbackPlayer is not null)
        {
            var pos = TimeSpan.FromSeconds(Math.Max(0, _fallbackPlayer.Position));
            return (pos, TimeSpan.Zero);
        }
        if (_player is null) return (TimeSpan.Zero, TimeSpan.Zero);
        try
        {
            var duration = _player.Duration is > 0 and < 86400
                ? TimeSpan.FromSeconds(_player.Duration.Value)
                : TimeSpan.Zero;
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

        var effectiveVol = _isMuted ? 0 : _volume;
        try
        {
            _player = new LibMpvPlayer(track.Path, effectiveVol, paused: false);
            if (_isMuted) _player.SetMuted(true);
            _isPlaying = true;
            _isPaused = false;
            _pollTimer.Start();
        }
        catch (Exception mpvError) when (mpvError is InvalidOperationException or FileNotFoundException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            DisposePlayer();
            string? fallbackErr = null;
            if (OperatingSystem.IsLinux() && LinuxProcessAudioPlayer.TryStart(track.Path, effectiveVol, 0, out var fallback, out fallbackErr))
            {
                _fallbackPlayer = fallback;
                _isPlaying = true;
                _isPaused = false;
                _pollTimer.Start();
                AppDiagnosticsLog.Warning("Local music", $"libmpv unavailable ({mpvError.Message}); using fallback audio backend {fallback!.BackendName}.");
            }
            else
            {
                _lastError = OperatingSystem.IsLinux()
                    ? (fallbackErr ?? "Audio playback requires libmpv2 (or mpv / ffmpeg / gstreamer1.0-plugins-base) installed on Linux.")
                    : mpvError.Message;
                _isPlaying = false;
                _isPaused = false;
                AppDiagnosticsLog.Warning("Local music", "Local music playback failed.", mpvError);
            }
        }

        TrackChanged?.Invoke(_currentTrack);
        StateChanged?.Invoke();
    }

    private void PollPlayback()
    {
        if (_disposed || !_isPlaying) return;
        if (_fallbackPlayer is not null)
        {
            if (_fallbackPlayer.HasExited)
            {
                if (_library.RepeatMode == MusicRepeatMode.One && _currentTrack is not null)
                    StartTrack(_currentTrack);
                else
                    Next(userInitiated: false);
            }
            return;
        }
        if (_player is null) return;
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
        if (_disposed) return;
        if (_fallbackPlayer is not null)
        {
            _fallbackPlayer.SetVolume(_isMuted ? 0 : _volume);
            return;
        }
        if (_player is null) return;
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
        try { _fallbackPlayer?.Dispose(); } catch { }
        _fallbackPlayer = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        DisposePlayer();
    }

    /// <summary>
    /// Fallback CLI audio player for Linux systems without <c>libmpv</c> installed.
    /// Probes <c>mpv</c>, <c>ffplay</c>, <c>gst-play-1.0</c>, <c>mpg123</c>, and <c>cvlc</c>.
    /// </summary>
    private sealed class LinuxProcessAudioPlayer : IDisposable
    {
        private readonly string _backend;
        private readonly string _executable;
        private readonly string _filePath;
        private Process? _process;
        private readonly Stopwatch _elapsed = new();
        private double _startOffsetSeconds;
        private double _volume;
        private bool _paused;
        private bool _disposed;

        public string BackendName => _backend;
        public double Position => _startOffsetSeconds + _elapsed.Elapsed.TotalSeconds;
        public bool HasExited => _process is null || _process.HasExited;

        private LinuxProcessAudioPlayer(string backend, string executable, string filePath, double volume, double startSeconds, Process process)
        {
            _backend = backend;
            _executable = executable;
            _filePath = filePath;
            _volume = Math.Clamp(volume, 0, 100);
            _startOffsetSeconds = Math.Max(0, startSeconds);
            _process = process;
            _elapsed.Start();
        }

        public static bool TryStart(string filePath, double volume, double startSeconds, out LinuxProcessAudioPlayer? player, out string? error)
        {
            player = null;
            error = null;
            var ext = Path.GetExtension(filePath);
            var isMp3 = string.Equals(ext, ".mp3", StringComparison.OrdinalIgnoreCase);

            var candidates = new List<(string Name, string Bin)>
            {
                ("mpv", "mpv"),
                ("ffplay", "ffplay"),
                ("gst-play-1.0", "gst-play-1.0")
            };
            if (isMp3) candidates.Add(("mpg123", "mpg123"));
            candidates.Add(("cvlc", "cvlc"));

            foreach (var (name, bin) in candidates)
            {
                var resolved = FindExecutable(bin);
                if (resolved is null) continue;
                var proc = Spawn(name, resolved, filePath, volume, startSeconds);
                if (proc is not null)
                {
                    player = new LinuxProcessAudioPlayer(name, resolved, filePath, volume, startSeconds, proc);
                    return true;
                }
            }

            error = "No Linux audio backend found. Install libmpv2, mpv, ffmpeg, or gstreamer1.0-plugins-base.";
            return false;
        }

        public void SetPaused(bool paused)
        {
            if (_disposed || _paused == paused || _process is null || _process.HasExited) return;
            _paused = paused;
            if (paused) _elapsed.Stop();
            else _elapsed.Start();
            try
            {
                using var sig = Process.Start(new ProcessStartInfo("kill", $"-{(paused ? "STOP" : "CONT")} {_process.Id}")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                });
                sig?.WaitForExit(250);
            }
            catch { }
        }

        public void SetVolume(double volume)
        {
            var clamped = Math.Clamp(volume, 0, 100);
            if (Math.Abs(_volume - clamped) < 1.0) return;
            _volume = clamped;
            if (_backend is "mpv" or "ffplay" && !_paused)
                SeekAbsolute(Position, clamped);
        }

        public void SeekAbsolute(double seconds, double volume)
        {
            if (_disposed) return;
            _volume = Math.Clamp(volume, 0, 100);
            _startOffsetSeconds = Math.Max(0, seconds);
            KillProcess();
            _process = Spawn(_backend, _executable, _filePath, _volume, _startOffsetSeconds);
            _elapsed.Restart();
            if (_paused)
            {
                _paused = false;
                SetPaused(true);
            }
        }

        private static Process? Spawn(string backend, string executable, string filePath, double volume, double startSeconds)
        {
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            var volInt = (int)Math.Round(Math.Clamp(volume, 0, 100));
            switch (backend)
            {
                case "mpv":
                    psi.ArgumentList.Add("--no-video");
                    psi.ArgumentList.Add("--really-quiet");
                    psi.ArgumentList.Add("--no-config");
                    psi.ArgumentList.Add($"--volume={volInt}");
                    if (startSeconds > 0.5)
                        psi.ArgumentList.Add($"--start={startSeconds.ToString("0.###", CultureInfo.InvariantCulture)}");
                    psi.ArgumentList.Add("--");
                    psi.ArgumentList.Add(filePath);
                    break;
                case "ffplay":
                    psi.ArgumentList.Add("-nodisp");
                    psi.ArgumentList.Add("-autoexit");
                    psi.ArgumentList.Add("-loglevel");
                    psi.ArgumentList.Add("error");
                    psi.ArgumentList.Add("-volume");
                    psi.ArgumentList.Add(volInt.ToString(CultureInfo.InvariantCulture));
                    if (startSeconds > 0.5)
                    {
                        psi.ArgumentList.Add("-ss");
                        psi.ArgumentList.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
                    }
                    psi.ArgumentList.Add(filePath);
                    break;
                case "gst-play-1.0":
                    psi.ArgumentList.Add("--quiet");
                    psi.ArgumentList.Add($"--volume={(volInt / 100.0).ToString("0.##", CultureInfo.InvariantCulture)}");
                    psi.ArgumentList.Add(filePath);
                    break;
                case "mpg123":
                    psi.ArgumentList.Add("-q");
                    psi.ArgumentList.Add(filePath);
                    break;
                case "cvlc":
                    psi.ArgumentList.Add("--intf");
                    psi.ArgumentList.Add("dummy");
                    psi.ArgumentList.Add("--play-and-exit");
                    psi.ArgumentList.Add("--no-video");
                    psi.ArgumentList.Add(filePath);
                    break;
            }
            try { return Process.Start(psi); }
            catch { return null; }
        }

        private static string? FindExecutable(string name)
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathEnv)) return null;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir, name);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return null;
        }

        private void KillProcess()
        {
            var proc = _process;
            _process = null;
            if (proc is null) return;
            try
            {
                if (!proc.HasExited)
                {
                    if (_paused)
                    {
                        try
                        {
                            using var cont = Process.Start(new ProcessStartInfo("kill", $"-CONT {proc.Id}") { UseShellExecute = false, CreateNoWindow = true });
                            cont?.WaitForExit(150);
                        }
                        catch { }
                    }
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _elapsed.Stop();
            KillProcess();
        }
    }
}
