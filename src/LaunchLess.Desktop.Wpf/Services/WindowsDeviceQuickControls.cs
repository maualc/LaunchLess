using System.Runtime.InteropServices;

namespace LaunchLess.Desktop.Services;

public enum WindowsPowerPlanKind
{
    Unknown = 0,
    PowerSaver = 1,
    Balanced = 2,
    HighPerformance = 3
}

public readonly record struct SystemBatteryInfo(
    bool HasBattery,
    int Percent,
    bool IsCharging,
    bool IsAcOnline,
    int RemainingSeconds)
{
    public static SystemBatteryInfo None => new(false, -1, false, true, -1);

    public bool IsLow => HasBattery && !IsCharging && !IsAcOnline && Percent is >= 0 and <= 20;

    public string ShortLabel => !HasBattery
        ? ""
        : IsCharging
            ? $"⚡ {Math.Clamp(Percent, 0, 100)}%"
            : $"{Math.Clamp(Percent, 0, 100)}%";
}

public readonly record struct ScreenBrightnessInfo(bool IsSupported, int Percent);

public static class WindowsDeviceQuickControls
{
    private static readonly Guid PowerSaverGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly Guid BalancedGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformanceGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    public static SystemBatteryInfo ReadBattery()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status)) return SystemBatteryInfo.None;
            // BatteryFlag 128 = No system battery; 255 = Unknown
            var noBattery = (status.BatteryFlag & 128) != 0 || status.BatteryFlag == 255 || status.BatteryLifePercent > 100;
            if (noBattery) return SystemBatteryInfo.None;
            var charging = (status.BatteryFlag & 8) != 0;
            var acOnline = status.ACLineStatus == 1;
            var remaining = status.BatteryLifeTime == uint.MaxValue ? -1 : (int)Math.Min(int.MaxValue, status.BatteryLifeTime);
            return new SystemBatteryInfo(true, status.BatteryLifePercent, charging, acOnline, remaining);
        }
        catch
        {
            return SystemBatteryInfo.None;
        }
    }

    public static WindowsPowerPlanKind GetActivePowerPlan()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out var ptr) != 0 || ptr == IntPtr.Zero)
                return WindowsPowerPlanKind.Unknown;
            try
            {
                var guid = Marshal.PtrToStructure<Guid>(ptr);
                if (guid == PowerSaverGuid) return WindowsPowerPlanKind.PowerSaver;
                if (guid == BalancedGuid) return WindowsPowerPlanKind.Balanced;
                if (guid == HighPerformanceGuid) return WindowsPowerPlanKind.HighPerformance;
                return WindowsPowerPlanKind.Unknown;
            }
            finally
            {
                LocalFree(ptr);
            }
        }
        catch
        {
            return WindowsPowerPlanKind.Unknown;
        }
    }

    public static bool TrySetPowerPlan(WindowsPowerPlanKind plan)
    {
        var guid = plan switch
        {
            WindowsPowerPlanKind.PowerSaver => PowerSaverGuid,
            WindowsPowerPlanKind.Balanced => BalancedGuid,
            WindowsPowerPlanKind.HighPerformance => HighPerformanceGuid,
            _ => Guid.Empty
        };
        if (guid == Guid.Empty) return false;
        try
        {
            return PowerSetActiveScheme(IntPtr.Zero, ref guid) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static ScreenBrightnessInfo ReadBrightness()
    {
        try
        {
            using var handle = CreateFile(@"\\.\LCD", GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) return new ScreenBrightnessInfo(false, -1);
            var brightness = new DisplayBrightness();
            var size = Marshal.SizeOf<DisplayBrightness>();
            if (!DeviceIoControl(handle, IoctlVideoQueryDisplayBrightness, IntPtr.Zero, 0, ref brightness, size, out _, IntPtr.Zero))
                return new ScreenBrightnessInfo(false, -1);
            var battery = ReadBattery();
            var value = battery.IsAcOnline ? brightness.AcBrightness : brightness.DcBrightness;
            return new ScreenBrightnessInfo(true, Math.Clamp((int)value, 0, 100));
        }
        catch
        {
            return new ScreenBrightnessInfo(false, -1);
        }
    }

    public static bool TrySetBrightness(int percent)
    {
        var clamped = (byte)Math.Clamp(percent, 0, 100);
        try
        {
            using var handle = CreateFile(@"\\.\LCD", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) return false;
            var brightness = new DisplayBrightness
            {
                DisplayPolicy = 3, // AC + DC
                AcBrightness = clamped,
                DcBrightness = clamped
            };
            var size = Marshal.SizeOf<DisplayBrightness>();
            return DeviceIoControl(handle, IoctlVideoSetDisplayBrightness, ref brightness, size, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }

    public static string PowerPlanLabel(WindowsPowerPlanKind plan) => plan switch
    {
        WindowsPowerPlanKind.PowerSaver => LocalizationService.TranslateKey("PowerPlanSaver"),
        WindowsPowerPlanKind.Balanced => LocalizationService.TranslateKey("PowerPlanBalanced"),
        WindowsPowerPlanKind.HighPerformance => LocalizationService.TranslateKey("PowerPlanHighPerformance"),
        _ => LocalizationService.TranslateKey("PowerPlanCustom")
    };

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlVideoQueryDisplayBrightness = 0x00230498;
    private const uint IoctlVideoSetDisplayBrightness = 0x0023049C;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayBrightness
    {
        public byte DisplayPolicy;
        public byte AcBrightness;
        public byte DcBrightness;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        Microsoft.Win32.SafeHandles.SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, int nInBufferSize,
        ref DisplayBrightness lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        Microsoft.Win32.SafeHandles.SafeFileHandle hDevice, uint dwIoControlCode,
        ref DisplayBrightness lpInBuffer, int nInBufferSize,
        IntPtr lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);
}
