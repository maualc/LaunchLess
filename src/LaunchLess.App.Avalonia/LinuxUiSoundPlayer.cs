using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed class LinuxUiSoundPlayer : IDisposable
{
    private readonly string _cacheDir;
    private readonly Dictionary<UiSound, short[]> _pcmPool = [];
    private readonly Dictionary<UiSound, string> _waveFiles = [];
    private readonly LinuxSdlAudioBackend _sdlAudio = new();
    private readonly LinuxPulseSimpleAudioBackend _pulseSimple = new();
    private LibMpvPlayer? _fallbackPlayer;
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
        try
        {
            var volume = Math.Clamp(Volume, 0, 1);

            // Tier 1: In-memory PCM16 via libSDL3.so.0 (only when backed by a real audio driver, not dummy/disk)
            if (_sdlAudio.TryInitialize())
            {
                var pcm = EnsurePcmSamples(sound);
                if (pcm.Length > 0)
                {
                    _sdlAudio.Volume = volume;
                    _sdlAudio.IsMuted = false;
                    _sdlAudio.PlayPcm16(pcm, UiSoundSynth.SampleRate, channels: 1);
                    if (_sdlAudio.IsNativeSdlActive) return;
                }
            }

            // Tier 2: In-memory PCM16 via libpulse-simple.so.0 (PipeWire-Pulse / PulseAudio — standard on Linux desktops)
            var pulsePcm = EnsurePcmSamples(sound);
            if (pulsePcm.Length > 0 && _pulseSimple.TryEnqueuePcm16(pulsePcm, UiSoundSynth.SampleRate, 1, volume))
                return;

            // Tier 3: Cached WAV via libmpv (keep-open=no so short sounds don't stall at EOF)
            var wavPath = EnsureWaveFile(sound);
            if (wavPath is null) return;
            if (!_mpvFailed)
            {
                try
                {
                    if (_fallbackPlayer is null)
                    {
                        _fallbackPlayer = new LibMpvPlayer(wavPath, Math.Clamp(volume * 100d, 0, 100), paused: false, keepOpen: false);
                        return;
                    }
                    _fallbackPlayer.SetVolume(Math.Clamp(volume * 100d, 0, 100));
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

            // Tier 4: Non-blocking CLI fallback (pw-play / paplay / aplay)
            TryPlayViaCli(wavPath, volume);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("LinuxUiSoundPlayer", $"Failed to play UI sound {sound}.", ex);
        }
    }

    private void TryPlayViaCli(string wavPath, double volume)
    {
        if (!_cliProbed)
        {
            _cliProbed = true;
            _cliPlayerPath = FindCliPlayer();
        }
        if (string.IsNullOrWhiteSpace(_cliPlayerPath)) return;

        var tool = Path.GetFileName(_cliPlayerPath);
        var psi = new ProcessStartInfo
        {
            FileName = _cliPlayerPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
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
