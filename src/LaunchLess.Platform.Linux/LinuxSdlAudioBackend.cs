using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

/// <summary>
/// Low-latency Linux SDL3 Audio backend (libSDL3.so.0) for in-memory PCM16 UI sounds (&lt;15 ms)
/// with polyphonic software mixing (no mid-waveform SDL_ClearAudioStream pops) and safe automatic
/// fallback when libSDL3.so.0 or a real audio driver is unavailable.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxSdlAudioBackend : IAudioPlaybackBackend
{
    private const uint SdlInitAudio = 0x00000010u;
    private const uint SdlAudioDeviceDefaultPlayback = 0xFFFFFFFFu;
    private const int SdlAudioS16 = 0x8010; // Signed 16-bit little-endian PCM
    private const int FrameSamples = 512; // ~11.6 ms at 44.1 kHz
    private const int TargetQueuedBytes = 2048 * 2; // ~46 ms max buffered ahead

    private readonly object _gate = new();
    private readonly PolyphonicPcm16Mixer _mixer = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly CancellationTokenSource _cts = new();
    private Task? _pumpTask;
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
        get { lock (_gate) return _volume; }
        set
        {
            lock (_gate)
            {
                var clamped = Math.Clamp(value, 0, 1);
                if (Math.Abs(_volume - clamped) < 0.0005) return;
                _volume = clamped;
                ApplyGainLocked();
            }
        }
    }

    public bool IsMuted
    {
        get { lock (_gate) return _muted; }
        set
        {
            lock (_gate)
            {
                if (_muted == value) return;
                _muted = value;
                ApplyGainLocked();
            }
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

    public void PlayPcm16(ReadOnlySpan<short> samples, int sampleRate, int channels = 1) =>
        PlayPcm16(samples.ToArray(), sampleRate, channels, gain: 1.0f, cueKey: -1);

    public void PlayPcm16(short[] samples, int sampleRate, int channels = 1, float gain = 1.0f, int cueKey = -1)
    {
        if (samples is null || samples.Length == 0 || sampleRate <= 0 || channels <= 0) return;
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

                _mixer.Enqueue(samples, gain, cueKey);
                IsPlaying = true;
                _pumpTask ??= Task.Factory.StartNew(
                    () => PumpLoop(_cts.Token),
                    _cts.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                _wake.Set();
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                _sdlAvailable = false;
            }
        }
    }

    private void PumpLoop(CancellationToken ct)
    {
        var frameBuffer = new short[FrameSamples];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_mixer.HasActiveVoices)
                {
                    IsPlaying = false;
                    _wake.Reset();
                    if (!_mixer.HasActiveVoices)
                    {
                        try { _wake.Wait(ct); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }
                }

                nint stream;
                int channels;
                lock (_gate)
                {
                    if (_disposed || !_sdlAvailable || _stream == nint.Zero)
                    {
                        _mixer.Clear();
                        IsPlaying = false;
                        return;
                    }
                    stream = _stream;
                    channels = Math.Max(1, _streamChannels);
                }

                if (frameBuffer.Length != FrameSamples * channels)
                    frameBuffer = new short[FrameSamples * channels];

                var targetBytes = TargetQueuedBytes * channels;
                var queued = SafeGetQueuedBytes(stream);
                if (queued >= targetBytes)
                {
                    Thread.Sleep(5);
                    continue;
                }

                var active = _mixer.RenderFrame(frameBuffer, masterGain: 1.0f);
                var bytes = MemoryMarshal.AsBytes(frameBuffer.AsSpan());
                lock (_gate)
                {
                    if (_disposed || _stream != stream || stream == nint.Zero) continue;
                    _ = SdlPutAudioStreamData(stream, ref MemoryMarshal.GetReference(bytes), bytes.Length);
                }
                IsPlaying = active;

                if (!active)
                {
                    // Write one clean silent buffer so SDL finishes ramping to zero without clicks.
                    frameBuffer.AsSpan().Clear();
                    lock (_gate)
                    {
                        if (!_disposed && _stream == stream && stream != nint.Zero)
                            _ = SdlPutAudioStreamData(stream, ref MemoryMarshal.GetReference(bytes), bytes.Length);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            lock (_gate) _sdlAvailable = false;
        }
    }

    private int SafeGetQueuedBytes(nint stream)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || _stream != stream || stream == nint.Zero) return 0;
                return Math.Max(0, SdlGetAudioStreamQueued(stream));
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _mixer.Clear();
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
            _mixer.Clear();
            IsPlaying = false;
            if (_stream != nint.Zero)
            {
                try { SdlDestroyAudioStream(_stream); }
                catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
                _stream = nint.Zero;
            }
        }
        _cts.Cancel();
        _wake.Set();
        _cts.Dispose();
        _wake.Dispose();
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

    [DllImport("libSDL3.so.0", EntryPoint = "SDL_GetAudioStreamQueued")]
    private static extern int SdlGetAudioStreamQueued(nint stream);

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
