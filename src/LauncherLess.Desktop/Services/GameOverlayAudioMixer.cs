using System.Runtime.InteropServices;

namespace LauncherLess.Desktop.Services;

internal readonly record struct OverlayAudioChannelState(bool Available, float Volume, bool IsMuted);

internal readonly record struct OverlayAudioMixerSnapshot(
    OverlayAudioChannelState Game,
    OverlayAudioChannelState System,
    string? OutputDeviceName);

internal interface IGameOverlayAudioMixer
{
    OverlayAudioMixerSnapshot Read(int gameProcessId);
    bool SetGameVolume(int gameProcessId, float volume);
    bool SetGameMute(int gameProcessId, bool muted);
    bool SetSystemVolume(float volume);
    bool SetSystemMute(bool muted);
}

internal sealed class WindowsGameOverlayAudioMixer : IGameOverlayAudioMixer
{
    private static readonly Guid DeviceEnumeratorClassId = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid AudioEndpointVolumeId = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid SessionManagerId = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly PropertyKey FriendlyNameKey = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    public OverlayAudioMixerSnapshot Read(int gameProcessId)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioEndpointVolume? endpoint = null;
        IAudioSessionManager2? manager = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null)
                return new(new(false, 1f, false), new(false, 1f, false), null);

            var outputName = ReadFriendlyName(device);
            var systemState = new OverlayAudioChannelState(false, 1f, false);
            var endpointId = AudioEndpointVolumeId;
            if (device.Activate(ref endpointId, 23, IntPtr.Zero, out var activatedEndpoint) == 0
                && activatedEndpoint is IAudioEndpointVolume endpointVolume)
            {
                endpoint = endpointVolume;
                if (endpoint.GetMasterVolumeLevelScalar(out var sysVol) == 0
                    && endpoint.GetMute(out var sysMuted) == 0)
                {
                    systemState = new(true, Math.Clamp(sysVol, 0f, 1f), sysMuted);
                }
            }

            var gameState = new OverlayAudioChannelState(false, 1f, false);
            if (gameProcessId > 0)
            {
                var targetPids = CollectProcessFamily(gameProcessId);
                var sessionId = SessionManagerId;
                if (device.Activate(ref sessionId, 23, IntPtr.Zero, out var activatedManager) == 0
                    && activatedManager is IAudioSessionManager2 sessionManager)
                {
                    manager = sessionManager;
                    if (manager.GetSessionEnumerator(out sessions) == 0 && sessions is not null
                        && sessions.GetCount(out var count) == 0)
                    {
                        float sumVolume = 0;
                        int matched = 0;
                        bool allMuted = true;
                        for (var i = 0; i < count; i++)
                        {
                            IAudioSessionControl? session = null;
                            try
                            {
                                if (sessions.GetSession(i, out session) != 0 || session is null) continue;
                                if (session is not IAudioSessionControl2 control || control.GetProcessId(out var owner) != 0) continue;
                                if (!targetPids.Contains(owner)) continue;
                                if (session is ISimpleAudioVolume simple
                                    && simple.GetMasterVolume(out var vol) == 0
                                    && simple.GetMute(out var muted) == 0)
                                {
                                    sumVolume += Math.Clamp(vol, 0f, 1f);
                                    allMuted &= muted;
                                    matched++;
                                }
                            }
                            finally { Release(session); }
                        }
                        if (matched > 0)
                            gameState = new(true, Math.Clamp(sumVolume / matched, 0f, 1f), allMuted);
                    }
                }
            }

            return new(gameState, systemState, outputName);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException or TypeLoadException)
        {
            return new(new(false, 1f, false), new(false, 1f, false), null);
        }
        finally
        {
            Release(sessions);
            Release(manager);
            Release(endpoint);
            Release(device);
            Release(enumerator);
        }
    }

    public bool SetGameVolume(int gameProcessId, float volume) =>
        UpdateGameSessions(gameProcessId, (simple, ref context) => simple.SetMasterVolume(Math.Clamp(volume, 0f, 1f), ref context) == 0);

    public bool SetGameMute(int gameProcessId, bool muted) =>
        UpdateGameSessions(gameProcessId, (simple, ref context) => simple.SetMute(muted, ref context) == 0);

    public bool SetSystemVolume(float volume) =>
        UpdateEndpoint((endpoint, ref context) => endpoint.SetMasterVolumeLevelScalar(Math.Clamp(volume, 0f, 1f), ref context) == 0);

    public bool SetSystemMute(bool muted) =>
        UpdateEndpoint((endpoint, ref context) => endpoint.SetMute(muted, ref context) == 0);

    private delegate bool EndpointAction(IAudioEndpointVolume endpoint, ref Guid eventContext);
    private delegate bool SessionAction(ISimpleAudioVolume session, ref Guid eventContext);

    private static bool UpdateEndpoint(EndpointAction action)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioEndpointVolume? endpoint = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null) return false;
            var endpointId = AudioEndpointVolumeId;
            if (device.Activate(ref endpointId, 23, IntPtr.Zero, out var activated) != 0 || activated is not IAudioEndpointVolume volume)
                return false;
            endpoint = volume;
            var context = Guid.Empty;
            return action(endpoint, ref context);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException or TypeLoadException)
        {
            return false;
        }
        finally
        {
            Release(endpoint);
            Release(device);
            Release(enumerator);
        }
    }

    private static bool UpdateGameSessions(int gameProcessId, SessionAction action)
    {
        if (gameProcessId <= 0) return false;
        var targetPids = CollectProcessFamily(gameProcessId);
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioSessionManager2? manager = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null) return false;
            var sessionId = SessionManagerId;
            if (device.Activate(ref sessionId, 23, IntPtr.Zero, out var activated) != 0 || activated is not IAudioSessionManager2 sessionManager)
                return false;
            manager = sessionManager;
            if (manager.GetSessionEnumerator(out sessions) != 0 || sessions is null || sessions.GetCount(out var count) != 0)
                return false;
            var updated = false;
            for (var i = 0; i < count; i++)
            {
                IAudioSessionControl? session = null;
                try
                {
                    if (sessions.GetSession(i, out session) != 0 || session is null) continue;
                    if (session is not IAudioSessionControl2 control || control.GetProcessId(out var owner) != 0) continue;
                    if (!targetPids.Contains(owner)) continue;
                    if (session is ISimpleAudioVolume simple)
                    {
                        var context = Guid.Empty;
                        if (action(simple, ref context)) updated = true;
                    }
                }
                finally { Release(session); }
            }
            return updated;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException or TypeLoadException)
        {
            return false;
        }
        finally
        {
            Release(sessions);
            Release(manager);
            Release(device);
            Release(enumerator);
        }
    }

    private static string? ReadFriendlyName(IMMDevice device)
    {
        IPropertyStore? properties = null;
        try
        {
            if (device.OpenPropertyStore(0, out properties) != 0 || properties is null) return null;
            var key = FriendlyNameKey;
            if (properties.GetValue(ref key, out var value) != 0) return null;
            try
            {
                var name = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null;
                return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            }
            finally { _ = PropVariantClear(ref value); }
        }
        finally { Release(properties); }
    }

    private static HashSet<uint> CollectProcessFamily(int rootProcessId)
    {
        var pids = new HashSet<uint> { checked((uint)rootProcessId) };
        var snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return pids;
        try
        {
            var relations = new List<(uint Pid, uint ParentPid)>();
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (Process32First(snapshot, ref entry))
            {
                do { relations.Add((entry.ProcessId, entry.ParentProcessId)); }
                while (Process32Next(snapshot, ref entry));
            }
            var added = true;
            while (added)
            {
                added = false;
                foreach (var (pid, parentPid) in relations)
                {
                    if (pids.Contains(parentPid) && pids.Add(pid))
                        added = true;
                }
            }
        }
        finally { _ = CloseHandle(snapshot); }
        return pids;
    }

    private static IMMDeviceEnumerator CreateEnumerator() =>
        (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(DeviceEnumeratorClassId, throwOnError: true)!)!;

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) _ = Marshal.ReleaseComObject(value);
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExecutableFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid formatId, uint propertyId)
    {
        public readonly Guid FormatId = formatId;
        public readonly uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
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
        [PreserveSig] int OpenPropertyStore(int accessMode, out IPropertyStore properties);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notification);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notification);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channelNumber, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channelNumber, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channelNumber, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channelNumber, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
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
    private interface IAudioSessionControl { }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingId);
        [PreserveSig] int SetGroupingParam(IntPtr groupingId, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int GetSessionIdentifier(out IntPtr identifier);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr identifier);
        [PreserveSig] int GetProcessId(out uint processId);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }
}
