using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace LaunchLess.Platform.Linux;

/// <summary>
/// Direct libpulse.so.0 native ABI probe for PipeWire-Pulse / PulseAudio availability,
/// plus a low-latency libpulse-simple.so.0 PCM16 playback backend for UI sound effects.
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
/// Uses a bounded drop-oldest channel on a single background thread so UI clicks never block or pile up.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxPulseSimpleAudioBackend : IDisposable
{
    private const int PaStreamPlayback = 1;
    private const int PaSampleS16Le = 3;

    private readonly object _gate = new();
    private readonly Channel<(short[] Samples, int SampleRate, int Channels, float Gain)> _queue =
        Channel.CreateBounded<(short[], int, int, float)>(new BoundedChannelOptions(2)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly CancellationTokenSource _cts = new();
    private Task? _worker;
    private bool _probed;
    private bool _available;
    private bool _disposed;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return false;
                if (!_probed) ProbeLocked();
                return _available;
            }
        }
    }

    public bool TryEnqueuePcm16(short[] samples, int sampleRate, int channels, double volume)
    {
        if (_disposed || samples.Length == 0 || sampleRate <= 0 || channels <= 0) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!_probed) ProbeLocked();
            if (!_available) return false;
            _worker ??= Task.Run(() => WorkerLoopAsync(_cts.Token));
        }
        var gain = (float)Math.Clamp(volume, 0, 1);
        return _queue.Writer.TryWrite((samples, sampleRate, channels, gain));
    }

    private void ProbeLocked()
    {
        _probed = true;
        try
        {
            var spec = new PaSampleSpec { Format = PaSampleS16Le, Rate = 44100u, Channels = 1 };
            var handle = PaSimpleNew(null, "LaunchLess", PaStreamPlayback, null, "UI Sounds", ref spec, nint.Zero, nint.Zero, out _);
            if (handle != nint.Zero)
            {
                PaSimpleFree(handle);
                _available = true;
            }
            else
            {
                _available = false;
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _available = false;
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        nint handle = nint.Zero;
        int currentRate = 0;
        int currentChannels = 0;
        try
        {
            await foreach (var (samples, rate, channels, gain) in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (handle == nint.Zero || currentRate != rate || currentChannels != channels)
                {
                    if (handle != nint.Zero)
                    {
                        PaSimpleFree(handle);
                        handle = nint.Zero;
                    }
                    var spec = new PaSampleSpec { Format = PaSampleS16Le, Rate = (uint)rate, Channels = (byte)channels };
                    handle = PaSimpleNew(null, "LaunchLess", PaStreamPlayback, null, "UI Sounds", ref spec, nint.Zero, nint.Zero, out _);
                    if (handle == nint.Zero)
                    {
                        lock (_gate) _available = false;
                        return;
                    }
                    currentRate = rate;
                    currentChannels = channels;
                }

                var scaled = new short[samples.Length];
                for (var i = 0; i < samples.Length; i++)
                    scaled[i] = (short)Math.Clamp((int)Math.Round(samples[i] * gain), -32768, 32767);

                var bytes = MemoryMarshal.AsBytes(scaled.AsSpan());
                if (PaSimpleWrite(handle, ref MemoryMarshal.GetReference(bytes), (nuint)bytes.Length, out _) < 0)
                {
                    PaSimpleFree(handle);
                    handle = nint.Zero;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            lock (_gate) _available = false;
        }
        finally
        {
            if (handle != nint.Zero)
            {
                try { PaSimpleFree(handle); } catch { }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _queue.Writer.TryComplete();
        _cts.Cancel();
        _cts.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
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
        nint attr,
        out int error);

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_write")]
    private static extern int PaSimpleWrite(nint s, ref byte data, nuint bytes, out int error);

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_free")]
    private static extern void PaSimpleFree(nint s);
}
