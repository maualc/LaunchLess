using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LaunchLess.Platform.Linux;

/// <summary>
/// Direct libpulse.so.0 native ABI probe for PipeWire-Pulse / PulseAudio availability,
/// plus a low-latency libpulse-simple.so.0 polyphonic PCM16 playback backend for UI sound effects.
/// </summary>
[SupportedOSPlatform("linux")]
public static class LinuxPulseAudioNative
{
    public static string? TryGetLibraryVersion()
    {
        try
        {
            var ptr = PaGetLibraryVersion();
            return ptr == nint.Zero ? null : Marshal.PtrToStringUTF8(ptr);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static bool IsAvailable => TryGetLibraryVersion() is not null;

    [DllImport("libpulse.so.0", EntryPoint = "pa_get_library_version")]
    private static extern nint PaGetLibraryVersion();
}

/// <summary>
/// Low-latency PipeWire-Pulse / PulseAudio playback via libpulse-simple.so.0 for short PCM16 UI sounds.
/// Mixes overlapping cues in software (8 voices with soft limiting and smooth fade-outs) and writes small
/// 512-sample (~11.6 ms) chunks with explicit low-latency pa_buffer_attr so rapid console movements
/// never stall, stutter, or pile up inside PulseAudio's server buffer.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxPulseSimpleAudioBackend : IDisposable
{
    private const int PaStreamPlayback = 1;
    private const int PaSampleS16Le = 3;
    private const int FrameSamples = 512; // ~11.6 ms at 44.1 kHz
    private const int SilenceTailChunks = 4; // ~46 ms tail to clear server buffer cleanly
    private const int IdleCloseTimeoutMs = 2000;

    private readonly object _gate = new();
    private readonly PolyphonicPcm16Mixer _mixer = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly CancellationTokenSource _cts = new();
    private Task? _worker;
    private int _targetRate = 44100;
    private int _targetChannels = 1;
    private volatile bool _available = true;
    private bool _probed;
    private bool _disposed;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return false;
                if (!_probed)
                {
                    // Avoid blocking the UI thread if not probed yet; probe via lightweight library check
                    // and let the background worker verify stream creation lazily.
                    _probed = true;
                    _available = LinuxPulseAudioNative.IsAvailable;
                }
                return _available;
            }
        }
    }

    public bool TryEnqueuePcm16(short[] samples, int sampleRate, int channels, double volume, int cueKey = -1)
    {
        if (_disposed || samples.Length == 0 || sampleRate <= 0 || channels <= 0) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!_probed)
            {
                _probed = true;
                _available = LinuxPulseAudioNative.IsAvailable;
            }
            if (!_available) return false;
            _targetRate = sampleRate;
            _targetChannels = channels;
            _worker ??= Task.Factory.StartNew(
                () => WorkerLoop(_cts.Token),
                _cts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        var gain = (float)Math.Clamp(volume, 0, 1);
        _mixer.Enqueue(samples, gain, cueKey);
        _wake.Set();
        return true;
    }

    public void Stop()
    {
        _mixer.Clear();
    }

    private void WorkerLoop(CancellationToken ct)
    {
        nint handle = nint.Zero;
        int currentRate = 0;
        int currentChannels = 0;
        var frameBuffer = new short[FrameSamples];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_mixer.HasActiveVoices)
                {
                    _wake.Reset();
                    if (!_mixer.HasActiveVoices)
                    {
                        var signaled = WaitHandle(ct, handle != nint.Zero ? IdleCloseTimeoutMs : Timeout.Infinite);
                        if (ct.IsCancellationRequested) break;
                        if (!signaled && handle != nint.Zero && !_mixer.HasActiveVoices)
                        {
                            // Close idle stream so PipeWire/PulseAudio never sits underrunning while silent.
                            TryCloseStream(ref handle);
                        }
                        continue;
                    }
                }

                int rate;
                int channels;
                lock (_gate)
                {
                    rate = _targetRate;
                    channels = _targetChannels;
                }

                if (handle == nint.Zero || currentRate != rate || currentChannels != channels)
                {
                    TryCloseStream(ref handle);
                    handle = OpenLowLatencyStream(rate, channels);
                    if (handle == nint.Zero)
                    {
                        lock (_gate) _available = false;
                        _mixer.Clear();
                        return;
                    }
                    currentRate = rate;
                    currentChannels = channels;
                    if (frameBuffer.Length != FrameSamples * channels)
                        frameBuffer = new short[FrameSamples * channels];
                }

                var silentTailRemaining = SilenceTailChunks;
                while (!ct.IsCancellationRequested)
                {
                    var active = _mixer.RenderFrame(frameBuffer, masterGain: 1.0f);
                    if (active)
                    {
                        silentTailRemaining = SilenceTailChunks;
                    }
                    else if (silentTailRemaining > 0)
                    {
                        silentTailRemaining--;
                    }
                    else
                    {
                        // Drain cleanly after the short silence tail so the final chime never clips off.
                        try { _ = PaSimpleDrain(handle, out _); } catch { }
                        break;
                    }

                    var bytes = MemoryMarshal.AsBytes(frameBuffer.AsSpan());
                    if (PaSimpleWrite(handle, ref MemoryMarshal.GetReference(bytes), (nuint)bytes.Length, out _) < 0)
                    {
                        TryCloseStream(ref handle);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            lock (_gate) _available = false;
        }
        finally
        {
            TryCloseStream(ref handle);
        }
    }

    private bool WaitHandle(CancellationToken ct, int timeoutMs)
    {
        try
        {
            return _wake.Wait(timeoutMs, ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static nint OpenLowLatencyStream(int rate, int channels)
    {
        try
        {
            var spec = new PaSampleSpec
            {
                Format = PaSampleS16Le,
                Rate = (uint)rate,
                Channels = (byte)channels
            };
            // Explicit low-latency buffer attributes (~46 ms target, ~11.6 ms prebuf).
            // Never leave PreBuf = -1 (uint.MaxValue), which stalls short UI sounds until ~2 s accumulate.
            var bytesPerFrame = (uint)(2 * channels);
            var attr = new PaBufferAttr
            {
                MaxLength = uint.MaxValue,
                TLength = 2048u * bytesPerFrame, // ~46 ms at 44.1 kHz
                PreBuf = 512u * bytesPerFrame,   // ~11.6 ms start threshold
                MinReq = 512u * bytesPerFrame,   // ~11.6 ms refill chunk
                FragSize = uint.MaxValue
            };
            return PaSimpleNew(null, "LaunchLess", PaStreamPlayback, null, "UI Sounds", ref spec, nint.Zero, ref attr, out _);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return nint.Zero;
        }
    }

    private static void TryCloseStream(ref nint handle)
    {
        if (handle == nint.Zero) return;
        try { PaSimpleFree(handle); } catch { }
        handle = nint.Zero;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _mixer.Clear();
        _cts.Cancel();
        _wake.Set();
        _cts.Dispose();
        _wake.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PaBufferAttr
    {
        public uint MaxLength;
        public uint TLength;
        public uint PreBuf;
        public uint MinReq;
        public uint FragSize;
    }

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_new", CharSet = CharSet.Ansi)]
    private static extern nint PaSimpleNew(
        string? server,
        string name,
        int dir,
        string? dev,
        string streamName,
        ref PaSampleSpec ss,
        nint map,
        ref PaBufferAttr attr,
        out int error);

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_write")]
    private static extern int PaSimpleWrite(nint s, ref byte data, nuint bytes, out int error);

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_drain")]
    private static extern int PaSimpleDrain(nint s, out int error);

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_free")]
    private static extern void PaSimpleFree(nint s);
}
