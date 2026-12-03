using System.Runtime.InteropServices;

namespace LaunchLess.Desktop.Services;

// Whether a process is playing sound right now: the peak of its audio sessions on the default output, read from Windows' session
// meters (the same level the volume mixer shows). Only the given process counts, so LaunchLess's own music, the store client or
// another program never make a game look started. Any failure reads as silence: the launch then keeps its usual wait.
internal static class GameAudioActivity
{
    public const float AudiblePeak = 0.005f;
    private static readonly Guid DeviceEnumeratorClassId = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid SessionManagerId = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public static bool IsAudible(int processId) => PeakOf(processId) > AudiblePeak;

    public static float PeakOf(int processId)
    {
        if (processId <= 0) return 0;
        using var meter = new SessionMeter();
        return meter.PeakOf(processId);
    }

    internal sealed class SessionMeter : IDisposable
    {
        private IMMDeviceEnumerator? _enumerator;
        private bool _disposed;

        public bool IsAudible(int processId) => PeakOf(processId) > AudiblePeak;

        public float PeakOf(int processId)
        {
            if (_disposed || processId <= 0) return 0;
            IMMDevice? device = null;
            IAudioSessionManager2? manager = null;
            IAudioSessionEnumerator? sessions = null;
            try
            {
                _enumerator ??= (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(DeviceEnumeratorClassId, throwOnError: true)!)!;
                if (_enumerator.GetDefaultAudioEndpoint(0 /* render */, 1 /* multimedia */, out device) != 0 || device is null) return 0;
                var interfaceId = SessionManagerId;
                if (device.Activate(ref interfaceId, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var activated) != 0) return 0;
                manager = (IAudioSessionManager2)activated;
                if (manager.GetSessionEnumerator(out sessions) != 0 || sessions is null) return 0;
                if (sessions.GetCount(out var count) != 0) return 0;
                float peak = 0;
                for (var index = 0; index < count; index++)
                {
                    IAudioSessionControl? session = null;
                    try
                    {
                        if (sessions.GetSession(index, out session) != 0 || session is null) continue;
                        if (session is not IAudioSessionControl2 control || control.GetProcessId(out var owner) != 0 || owner != processId) continue;
                        if (session is IAudioMeterInformation meter && meter.GetPeakValue(out var value) == 0) peak = Math.Max(peak, value);
                    }
                    finally { Release(session); }
                }
                return peak;
            }
            catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException or TypeLoadException)
            {
                Release(_enumerator);
                _enumerator = null;
                return 0;
            }
            finally
            {
                Release(sessions);
                Release(manager);
                Release(device);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Release(_enumerator);
            _enumerator = null;
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) _ = Marshal.ReleaseComObject(value);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid interfaceId, int classContext, IntPtr activationParameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnumerator);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingId);
        [PreserveSig] int SetGroupingParam(IntPtr groupingId, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr identifier);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr identifier);
        [PreserveSig] int GetProcessId(out uint processId);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
