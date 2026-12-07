using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop.Services;

public enum AutoHdrMode
{
    Off = 0,
    ConsoleOnly = 1,
    GamesOnly = 2,
    Both = 3
}

public sealed record DisplayMonitorInfo(
    string DeviceName,
    string DisplayLabel,
    int Width,
    int Height,
    bool IsPrimary,
    bool HdrSupported,
    bool HdrEnabled);

public readonly record struct DisplayHdrState(bool Supported, bool Enabled);

public static class DisplayProfileService
{
    public const string ConsoleMonitorPreferenceKey = "controller.monitor";
    public const string AutoMonitorValue = "auto";
    public const string AutoHdrPreferenceKey = "launch.autoHdrMode";
    public const string DefaultAutoHdrValue = "off";

    public static AutoHdrMode ParseAutoHdrMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "console" => AutoHdrMode.ConsoleOnly,
        "games" => AutoHdrMode.GamesOnly,
        "both" => AutoHdrMode.Both,
        _ => AutoHdrMode.Off
    };

    public static string ToPreferenceValue(AutoHdrMode mode) => mode switch
    {
        AutoHdrMode.ConsoleOnly => "console",
        AutoHdrMode.GamesOnly => "games",
        AutoHdrMode.Both => "both",
        _ => DefaultAutoHdrValue
    };

    public static bool ShouldEnableForConsole(AutoHdrMode mode) => mode is AutoHdrMode.ConsoleOnly or AutoHdrMode.Both;
    public static bool ShouldEnableForGames(AutoHdrMode mode) => mode is AutoHdrMode.GamesOnly or AutoHdrMode.Both;

    public static IReadOnlyList<DisplayMonitorInfo> GetMonitors()
    {
        var screens = Forms.Screen.AllScreens;
        var list = new List<DisplayMonitorInfo>(screens.Length);
        for (var i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var hdr = TryGetHdrState(s.DeviceName);
            var primarySuffix = s.Primary ? $" ({LocalizationService.TranslateKey("DisplayMonitorPrimary")})" : "";
            var hdrSuffix = hdr.Supported ? " · HDR" : "";
            var label = $"{LocalizationService.FormatKey("DisplayMonitorNumber", i + 1)} · {s.Bounds.Width}×{s.Bounds.Height}{primarySuffix}{hdrSuffix}";
            list.Add(new DisplayMonitorInfo(s.DeviceName, label, s.Bounds.Width, s.Bounds.Height, s.Primary, hdr.Supported, hdr.Enabled));
        }
        return list;
    }

    public static Forms.Screen ResolveTargetScreen(string? preferredDeviceName, Forms.Screen? fallback = null)
    {
        var screens = Forms.Screen.AllScreens;
        if (!string.IsNullOrWhiteSpace(preferredDeviceName)
            && !string.Equals(preferredDeviceName, AutoMonitorValue, StringComparison.OrdinalIgnoreCase))
        {
            var match = screens.FirstOrDefault(s =>
                string.Equals(s.DeviceName, preferredDeviceName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return fallback ?? Forms.Screen.PrimaryScreen ?? screens.First();
    }

    public static DisplayHdrState TryGetHdrState(string? gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return default;
        if (!TryFindTarget(gdiDeviceName, out var adapterId, out var targetId)) return default;
        var getInfo = new DisplayConfigGetAdvancedColorInfo
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigDeviceInfoType.GetAdvancedColorInfo,
                Size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo>(),
                AdapterId = adapterId,
                Id = targetId
            }
        };
        if (DisplayConfigGetDeviceInfo(ref getInfo) != 0) return default;
        var supported = (getInfo.Value & 0x1u) != 0;
        var enabled = (getInfo.Value & 0x2u) != 0;
        return new DisplayHdrState(supported, enabled);
    }

    public static bool TrySetHdrState(string? gdiDeviceName, bool enable)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return false;
        if (!TryFindTarget(gdiDeviceName, out var adapterId, out var targetId)) return false;
        var setInfo = new DisplayConfigSetAdvancedColorState
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigDeviceInfoType.SetAdvancedColorState,
                Size = (uint)Marshal.SizeOf<DisplayConfigSetAdvancedColorState>(),
                AdapterId = adapterId,
                Id = targetId
            },
            Value = enable ? 1u : 0u
        };
        return DisplayConfigSetDeviceInfo(ref setInfo) == 0;
    }

    /// <summary>
    /// Enables Windows HDR on the specified display if supported and currently off.
    /// Disposing the returned scope restores the previous HDR state automatically.
    /// </summary>
    public static IDisposable? TryActivateTemporaryHdr(string? gdiDeviceName)
    {
        try
        {
            var state = TryGetHdrState(gdiDeviceName);
            if (!state.Supported || state.Enabled) return null;
            if (!TrySetHdrState(gdiDeviceName, enable: true)) return null;
            return new HdrRestoreScope(gdiDeviceName!);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("DisplayProfile", "Failed to activate temporary HDR state.", ex);
            return null;
        }
    }

    private sealed class HdrRestoreScope(string deviceName) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { TrySetHdrState(deviceName, enable: false); }
            catch (Exception ex) { AppDiagnosticsLog.Warning("DisplayProfile", "Failed to restore HDR state.", ex); }
        }
    }

    private static bool TryFindTarget(string gdiDeviceName, out Luid adapterId, out uint targetId)
    {
        adapterId = default;
        targetId = 0;
        if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0 || pathCount == 0)
            return false;

        var paths = new DisplayConfigPathInfo[pathCount];
        var modes = new DisplayConfigModeInfo[modeCount];
        if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            return false;

        for (var i = 0; i < pathCount; i++)
        {
            var sourceName = new DisplayConfigSourceDeviceName
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DisplayConfigDeviceInfoType.GetSourceName,
                    Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                    AdapterId = paths[i].SourceInfo.AdapterId,
                    Id = paths[i].SourceInfo.Id
                }
            };
            if (DisplayConfigGetDeviceInfo(ref sourceName) != 0) continue;
            if (string.Equals(sourceName.ViewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                adapterId = paths[i].TargetInfo.AdapterId;
                targetId = paths[i].TargetInfo.Id;
                return true;
            }
        }
        return false;
    }

    private const uint QdcOnlyActivePaths = 0x00000002;

    private enum DisplayConfigDeviceInfoType : uint
    {
        GetSourceName = 1,
        GetAdvancedColorInfo = 9,
        SetAdvancedColorState = 10
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] RawData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public DisplayConfigDeviceInfoType Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigGetAdvancedColorInfo
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigSetAdvancedColorState
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Value;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DisplayConfigPathInfo[] pathInfoArray, ref uint numModeInfoArrayElements, [Out] DisplayConfigModeInfo[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigGetAdvancedColorInfo requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref DisplayConfigSetAdvancedColorState setPacket);
}
