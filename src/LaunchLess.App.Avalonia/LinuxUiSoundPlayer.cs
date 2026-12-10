using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed class LinuxUiSoundPlayer : IDisposable
{
    private static readonly TimeSpan SectionConfirmSuppressWindow = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan BackRepeatSuppressWindow = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MpvFallbackMinGap = TimeSpan.FromMilliseconds(90);

    private readonly string _cacheDir;
    private readonly Dictionary<UiSound, short[]> _pcmPool = [];
    private readonly Dictionary<UiSound, string> _waveFiles = [];
    private readonly Dictionary<UiSound, long> _lastPlayedTicks = [];
    private readonly LinuxSdlAudioBackend _sdlAudio = new();
    private readonly LinuxPulseSimpleAudioBackend _pulseSimple = new();
    private LibMpvPlayer? _fallbackPlayer;
    private long _lastSectionTicks;
    private long _lastBackTicks;
    private long _lastMpvTicks;
    private int _activeCliPlayers;
    private bool _mpvFailed;
    private string? _cliPlayerPath;
    private bool _cliProbed;
    private bool _disposed;

    public LinuxUiSoundPlayer(string cacheRoot)
    {
        _cacheDir = Path.Combine(cacheRoot, "ui-sounds");
    }

    public bool Enabled { get; set; } = true;
    public double Volume { get; set; } = 0.45;
    public bool IsUsingSdl3Audio => _sdlAudio.IsNativeSdlActive;
    public bool IsUsingPulseSimple => _pulseSimple.IsAvailable;

    public void Play(UiSound sound)
    {
        if (_disposed || !Enabled || Volume <= 0.01) return;

        var now = Stopwatch.GetTimestamp();
        if (!ShouldPlaySound(sound, now))
            return;

        try
        {
            var volume = Math.Clamp(Volume, 0, 1);
            var perCueGain = UiSoundTiming.Gain(sound);
            var effectiveVolume = Math.Clamp(volume * perCueGain, 0, 1);

            // Tier 1: Polyphonic in-memory PCM16 via libSDL3.so.0 (only when backed by a real audio driver)
            if (_sdlAudio.TryInitialize())
            {
                var pcm = EnsurePcmSamples(sound);
                if (pcm.Length > 0)
                {
                    _sdlAudio.Volume = volume;
                    _sdlAudio.IsMuted = false;
                    _sdlAudio.PlayPcm16(pcm, UiSoundSynth.SampleRate, channels: 1, gain: (float)perCueGain, cueKey: (int)sound);
                    if (_sdlAudio.IsNativeSdlActive) return;
                }
            }

            // Tier 2: Polyphonic low-latency PCM16 via libpulse-simple.so.0 (PipeWire-Pulse / PulseAudio)
            var pulsePcm = EnsurePcmSamples(sound);
            if (pulsePcm.Length > 0 && _pulseSimple.TryEnqueuePcm16(pulsePcm, UiSoundSynth.SampleRate, 1, effectiveVolume, cueKey: (int)sound))
                return;

            // Tier 3: Cached WAV via libmpv (with event-queue drain and stricter rate limiting)
            if (_lastMpvTicks != 0 && Stopwatch.GetElapsedTime(_lastMpvTicks, now) < MpvFallbackMinGap)
                return;

            var wavPath = EnsureWaveFile(sound);
            if (wavPath is null) return;
            if (!_mpvFailed)
            {
                try
                {
                    _lastMpvTicks = now;
                    if (_fallbackPlayer is null)
                    {
                        _fallbackPlayer = new LibMpvPlayer(wavPath, Math.Clamp(effectiveVolume * 100d, 0, 100), paused: false, keepOpen: true);
                        return;
                    }
                    // Drain mpv events so rapid inputs never trigger MPV_EVENT_QUEUE_OVERFLOW.
                    _ = _fallbackPlayer.ReadPlaybackError();
                    _fallbackPlayer.SetVolume(Math.Clamp(effectiveVolume * 100d, 0, 100));
                    _fallbackPlayer.LoadFile(wavPath);
                    _fallbackPlayer.SetPaused(false);
                    return;
                }
                catch (Exception ex)
                {
                    _mpvFailed = true;
                    AppDiagnosticsLog.Warning("LinuxUiSoundPlayer", "libmpv UI sound fallback unavailable.", ex);
                }
            }

            // Tier 4: Bounded non-blocking CLI fallback (pw-play / paplay / aplay)
            TryPlayViaCli(wavPath, effectiveVolume);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("LinuxUiSoundPlayer", $"Failed to play UI sound {sound}.", ex);
        }
    }

    internal bool ShouldPlaySound(UiSound sound, long nowTicks)
    {
        if (sound == UiSound.Confirm)
        {
            if (_lastSectionTicks != 0 && Stopwatch.GetElapsedTime(_lastSectionTicks, nowTicks) < SectionConfirmSuppressWindow)
                return false;
            if (_lastBackTicks != 0 && Stopwatch.GetElapsedTime(_lastBackTicks, nowTicks) < BackRepeatSuppressWindow)
                return false;
        }
        else if (sound == UiSound.Back)
        {
            if (_lastBackTicks != 0 && Stopwatch.GetElapsedTime(_lastBackTicks, nowTicks) < BackRepeatSuppressWindow)
                return false;
        }

        if (_lastPlayedTicks.TryGetValue(sound, out var prev) &&
            Stopwatch.GetElapsedTime(prev, nowTicks) < UiSoundTiming.MinimumGap(sound))
        {
            return false;
        }

        _lastPlayedTicks[sound] = nowTicks;
        if (sound == UiSound.Section) _lastSectionTicks = nowTicks;
        else if (sound == UiSound.Back) _lastBackTicks = nowTicks;
        return true;
    }

    private void TryPlayViaCli(string wavPath, double volume)
    {
        if (!_cliProbed)
        {
            _cliProbed = true;
            _cliPlayerPath = FindCliPlayer();
        }
        if (string.IsNullOrWhiteSpace(_cliPlayerPath)) return;

        // Cap concurrency to 2 processes so rapid navigation never spawns a process storm.
        if (Interlocked.Increment(ref _activeCliPlayers) > 2)
        {
            Interlocked.Decrement(ref _activeCliPlayers);
            return;
        }

        var tool = Path.GetFileName(_cliPlayerPath);
        var psi = new ProcessStartInfo
        {
            FileName = _cliPlayerPath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (string.Equals(tool, "pw-play", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("--volume");
            psi.ArgumentList.Add(volume.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(wavPath);
        }
        else if (string.Equals(tool, "paplay", StringComparison.OrdinalIgnoreCase))
        {
            var paVol = (int)Math.Clamp(Math.Round(volume * 65536), 0, 65536);
            psi.ArgumentList.Add($"--volume={paVol}");
            psi.ArgumentList.Add(wavPath);
        }
        else
        {
            psi.ArgumentList.Add("-q");
            psi.ArgumentList.Add(wavPath);
        }

        _ = Task.Run(() =>
        {
            try
            {
                using var proc = Process.Start(psi);
                proc?.WaitForExit(1500);
            }
            catch { }
            finally
            {
                Interlocked.Decrement(ref _activeCliPlayers);
            }
        });
    }

    private static string? FindCliPlayer()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin:/usr/local/bin";
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var candidate in new[] { "pw-play", "paplay", "aplay" })
        {
            foreach (var dir in dirs)
            {
                var full = Path.Combine(dir, candidate);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    private short[] EnsurePcmSamples(UiSound sound)
    {
        if (_pcmPool.TryGetValue(sound, out var cached)) return cached;
        var floats = UiSoundSynth.Render(sound);
        var pcm = new short[floats.Length];
        for (var i = 0; i < floats.Length; i++)
            pcm[i] = (short)Math.Clamp(floats[i] * 32767f, -32768f, 32767f);
        _pcmPool[sound] = pcm;
        return pcm;
    }

    internal string? EnsureWaveFile(UiSound sound)
    {
        if (_waveFiles.TryGetValue(sound, out var existing) && File.Exists(existing))
            return existing;
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var path = Path.Combine(_cacheDir, $"ui-{sound.ToString().ToLowerInvariant()}.wav");
            if (!File.Exists(path))
            {
                var samples = UiSoundSynth.Render(sound);
                if (samples.Length == 0) return null;
                File.WriteAllBytes(path, UiSoundSynth.ToWave(samples));
            }
            _waveFiles[sound] = path;
            return path;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sdlAudio.Dispose();
        _pulseSimple.Dispose();
        _fallbackPlayer?.Dispose();
        _fallbackPlayer = null;
    }
}
