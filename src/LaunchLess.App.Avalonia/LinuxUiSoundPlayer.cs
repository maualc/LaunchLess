using System.Runtime.Versioning;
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
    private LibMpvPlayer? _fallbackPlayer;
    private bool _disposed;

    public LinuxUiSoundPlayer(string cacheRoot)
    {
        _cacheDir = Path.Combine(cacheRoot, "ui-sounds");
    }

    public bool Enabled { get; set; } = true;
    public double Volume { get; set; } = 0.45;
    public bool IsUsingSdl3Audio => _sdlAudio.IsNativeSdlActive;

    public void Play(UiSound sound)
    {
        if (_disposed || !Enabled || Volume <= 0.01) return;
        try
        {
            // Fast path: in-memory PCM16 via libSDL3.so.0 (<15 ms latency, no disk I/O)
            if (_sdlAudio.TryInitialize())
            {
                var pcm = EnsurePcmSamples(sound);
                if (pcm.Length > 0)
                {
                    _sdlAudio.Volume = Math.Clamp(Volume, 0, 1);
                    _sdlAudio.IsMuted = false;
                    _sdlAudio.PlayPcm16(pcm, UiSoundSynth.SampleRate, channels: 1);
                    if (_sdlAudio.IsNativeSdlActive) return;
                }
            }

            // Fallback: cached WAV via libmpv
            var wavPath = EnsureWaveFile(sound);
            if (wavPath is null) return;
            if (_fallbackPlayer is null)
            {
                _fallbackPlayer = new LibMpvPlayer(wavPath, Math.Clamp(Volume * 100d, 0, 100), paused: false);
                return;
            }
            _fallbackPlayer.SetVolume(Math.Clamp(Volume * 100d, 0, 100));
            _fallbackPlayer.LoadFile(wavPath);
            _fallbackPlayer.SetPaused(false);
        }
        catch { }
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
        _fallbackPlayer?.Dispose();
        _fallbackPlayer = null;
    }
}
