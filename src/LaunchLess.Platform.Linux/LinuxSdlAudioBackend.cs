using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

/// <summary>
/// Low-latency Linux SDL3 Audio backend (libSDL3.so.0) for in-memory PCM16 UI sounds (&lt;15 ms)
/// with safe automatic fallback when libSDL3.so.0 or an audio device is unavailable.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxSdlAudioBackend : IAudioPlaybackBackend
{
    private const uint SdlInitAudio = 0x00000010u;
    private const uint SdlAudioDeviceDefaultPlayback = 0xFFFFFFFFu;
    private const int SdlAudioS16 = 0x8010; // Signed 16-bit little-endian PCM

    private readonly object _gate = new();
    private nint _stream;
    private int _streamRate;
    private int _streamChannels;
    private bool _sdlAvailable;
    private bool _initialized;
    private bool _disposed;
    private double _volume = 1.0;
    private bool _muted;

    public bool IsPlaying { get; private set; }
    public bool IsNativeSdlActive => _sdlAvailable && _stream != nint.Zero;
    public string? ActiveDriverName { get; private set; }

    public static bool IsSilentAudioDriver(string? driverName) =>
        string.IsNullOrWhiteSpace(driverName)
        || string.Equals(driverName, "dummy", StringComparison.OrdinalIgnoreCase)
        || string.Equals(driverName, "disk", StringComparison.OrdinalIgnoreCase);

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            ApplyGainLocked();
        }
    }

    public bool IsMuted
    {
        get => _muted;
        set
        {
            _muted = value;
            ApplyGainLocked();
        }
    }

    public bool TryInitialize()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_initialized) return _sdlAvailable;
            _initialized = true;
            try
            {
                if (SdlInitSubSystem(SdlInitAudio))
                {
                    var driverPtr = SdlGetCurrentAudioDriver();
                    var driver = driverPtr == nint.Zero ? null : Marshal.PtrToStringUTF8(driverPtr);
                    ActiveDriverName = driver;
                    // Reject SDL's silent dummy/disk drivers so callers fall back to PulseAudio/PipeWire/libmpv.
                    _sdlAvailable = !IsSilentAudioDriver(driver);
                }
                else
                {
                    _sdlAvailable = false;
                }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                _sdlAvailable = false;
            }
            return _sdlAvailable;
        }
    }

    public void PlayFile(string filePath, bool loop = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        if (TryReadWavePcm16(filePath, out var samples, out var sampleRate, out var channels))
            PlayPcm16(samples, sampleRate, channels);
    }

    public void PlayPcm16(ReadOnlySpan<short> samples, int sampleRate, int channels = 1)
    {
        if (samples.IsEmpty || sampleRate <= 0 || channels <= 0) return;
        lock (_gate)
        {
            if (_disposed || !TryInitialize()) return;
            try
            {
                if (_stream == nint.Zero || _streamRate != sampleRate || _streamChannels != channels)
                {
                    if (_stream != nint.Zero)
                    {
                        SdlDestroyAudioStream(_stream);
                        _stream = nint.Zero;
                    }

                    var spec = new SdlAudioSpec { Format = SdlAudioS16, Channels = channels, Freq = sampleRate };
                    _stream = SdlOpenAudioDeviceStream(SdlAudioDeviceDefaultPlayback, ref spec, nint.Zero, nint.Zero);
                    if (_stream == nint.Zero) return;
                    _streamRate = sampleRate;
                    _streamChannels = channels;
                    ApplyGainLocked();
                    _ = SdlResumeAudioStreamDevice(_stream);
                }

                // Clear any previous short UI cue so rapid directional inputs never queue up.
                _ = SdlClearAudioStream(_stream);
                var bytes = MemoryMarshal.AsBytes(samples);
                if (SdlPutAudioStreamData(_stream, ref MemoryMarshal.GetReference(bytes), bytes.Length))
                    IsPlaying = true;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                _sdlAvailable = false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            IsPlaying = false;
            if (_stream == nint.Zero) return;
            try { _ = SdlClearAudioStream(_stream); }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            IsPlaying = false;
            if (_stream != nint.Zero)
            {
                try { SdlDestroyAudioStream(_stream); }
                catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
                _stream = nint.Zero;
            }
        }
    }

    private void ApplyGainLocked()
    {
        if (_stream == nint.Zero) return;
        try { _ = SdlSetAudioStreamGain(_stream, _muted ? 0f : (float)_volume); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static bool TryReadWavePcm16(string path, out short[] samples, out int sampleRate, out int channels)
    {
        samples = [];
        sampleRate = 0;
        channels = 0;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 44 || bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F')
                return false;
            var format = BitConverter.ToInt16(bytes, 20);
            channels = BitConverter.ToInt16(bytes, 22);
            sampleRate = BitConverter.ToInt32(bytes, 24);
            var bitsPerSample = BitConverter.ToInt16(bytes, 34);
            if (format != 1 || bitsPerSample != 16 || channels <= 0 || sampleRate <= 0)
                return false;

            var offset = 12;
            while (offset + 8 <= bytes.Length)
            {
                var chunkSize = BitConverter.ToInt32(bytes, offset + 4);
                if (bytes[offset] == 'd' && bytes[offset + 1] == 'a' && bytes[offset + 2] == 't' && bytes[offset + 3] == 'a')
                {
                    var dataStart = offset + 8;
                    var available = Math.Min(chunkSize, bytes.Length - dataStart);
                    if (available <= 0) return false;
                    samples = new short[available / 2];
                    Buffer.BlockCopy(bytes, dataStart, samples, 0, samples.Length * 2);
                    return true;
                }
                offset += 8 + Math.Max(0, chunkSize) + (chunkSize & 1);
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SdlAudioSpec
    {
        public int Format;
        public int Channels;
        public int Freq;
    }

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_InitSubSystem")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SdlInitSubSystem(uint flags);

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_GetCurrentAudioDriver")]
    private static extern nint SdlGetCurrentAudioDriver();

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_OpenAudioDeviceStream")]
    private static extern nint SdlOpenAudioDeviceStream(uint devid, ref SdlAudioSpec spec, nint callback, nint userdata);

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_PutAudioStreamData")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SdlPutAudioStreamData(nint stream, ref byte buf, int len);

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_ResumeAudioStreamDevice")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SdlResumeAudioStreamDevice(nint stream);

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_ClearAudioStream")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SdlClearAudioStream(nint stream);

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_SetAudioStreamGain")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SdlSetAudioStreamGain(nint stream, float gain);

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_DestroyAudioStream")]
    private static extern void SdlDestroyAudioStream(nint stream);
}
