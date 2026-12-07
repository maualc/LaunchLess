using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LaunchLess.Platform.Linux;

/// <summary>
/// Direct libpulse.so.0 native ABI probe for PipeWire-Pulse / PulseAudio availability.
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
