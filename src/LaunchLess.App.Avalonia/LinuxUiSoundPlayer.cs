using System.Runtime.Versioning;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed class LinuxUiSoundPlayer : IDisposable
{
    private readonly string _cacheDir;
    private readonly Dictionary<UiSound, string> _waveFiles = [];
    private LibMpvPlayer? _player;
    private bool _disposed;

    public LinuxUiSoundPlayer(string cacheRoot)
    {
        _cacheDir = Path.Combine(cacheRoot, "ui-sounds");
    }

    public bool Enabled { get; set; } = true;
    public double Volume { get; set; } = 0.45;

    public void Play(UiSound sound)
    {
        if (_disposed || !Enabled || Volume <= 0.01) return;
        try
        {
            var wavPath = EnsureWaveFile(sound);
            if (wavPath is null) return;
            if (_player is null)
            {
                _player = new LibMpvPlayer(wavPath, Math.Clamp(Volume * 100d, 0, 100), paused: false);
                return;
            }
            _player.SetVolume(Math.Clamp(Volume * 100d, 0, 100));
            _player.LoadFile(wavPath);
            _player.SetPaused(false);
        }
        catch { }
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
        _player?.Dispose();
        _player = null;
    }
}
