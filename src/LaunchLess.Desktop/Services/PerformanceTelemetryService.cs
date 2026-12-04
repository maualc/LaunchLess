using System.Globalization;
using System.Runtime.InteropServices;

namespace LaunchLess.Desktop.Services;

public enum PerformanceHudPosition
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3
}

public enum PerformanceHudDetail
{
    Compact = 0,
    Full = 1
}

public sealed record PerformanceHudSettings(
    bool Enabled = false,
    PerformanceHudPosition Position = PerformanceHudPosition.TopRight,
    PerformanceHudDetail Detail = PerformanceHudDetail.Compact)
{
    public const string EnabledPreferenceKey = "overlay.hud.enabled";
    public const string PositionPreferenceKey = "overlay.hud.position";
    public const string DetailPreferenceKey = "overlay.hud.detail";

    public static PerformanceHudSettings Default { get; } = new();

    public static PerformanceHudPosition ParsePosition(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "topleft" => PerformanceHudPosition.TopLeft,
        "bottomleft" => PerformanceHudPosition.BottomLeft,
        "bottomright" => PerformanceHudPosition.BottomRight,
        _ => PerformanceHudPosition.TopRight
    };

    public static string ToPreferenceValue(PerformanceHudPosition pos) => pos switch
    {
        PerformanceHudPosition.TopLeft => "topLeft",
        PerformanceHudPosition.BottomLeft => "bottomLeft",
        PerformanceHudPosition.BottomRight => "bottomRight",
        _ => "topRight"
    };

    public static PerformanceHudDetail ParseDetail(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "full" => PerformanceHudDetail.Full,
        _ => PerformanceHudDetail.Compact
    };

    public static string ToPreferenceValue(PerformanceHudDetail detail) => detail switch
    {
        PerformanceHudDetail.Full => "full",
        _ => "compact"
    };

    public static PerformanceHudSettings FromPreferences(IReadOnlyDictionary<string, string>? prefs)
    {
        if (prefs is null) return Default;
        var enabled = string.Equals(prefs.GetValueOrDefault(EnabledPreferenceKey), "true", StringComparison.OrdinalIgnoreCase);
        var pos = ParsePosition(prefs.GetValueOrDefault(PositionPreferenceKey));
        var detail = ParseDetail(prefs.GetValueOrDefault(DetailPreferenceKey));
        return new PerformanceHudSettings(enabled, pos, detail);
    }
}

public sealed record PerformanceTelemetrySnapshot(
    int CompositionFps,
    double FrameTimeMs,
    int CpuUsagePercent,
    double MemoryUsedGb,
    double MemoryTotalGb,
    int MemoryLoadPercent,
    SystemBatteryInfo SystemBattery,
    GamepadPowerInfo GamepadBattery,
    TimeSpan SessionElapsed,
    DateTime LocalTime)
{
    public string FormatCompactLine()
    {
        var parts = new List<string>(5);
        if (CompositionFps > 0) parts.Add($"{CompositionFps} FPS");
        parts.Add($"CPU {CpuUsagePercent}%");
        parts.Add($"RAM {MemoryUsedGb.ToString("0.0", CultureInfo.InvariantCulture)} GB");
        if (SystemBattery.HasBattery) parts.Add($"PC {SystemBattery.ShortLabel}");
        else if (GamepadBattery.HasBattery) parts.Add($"Pad {GamepadBattery.ShortLabel}");
        parts.Add(LocalTime.ToString("HH:mm", CultureInfo.CurrentCulture));
        return string.Join("  ·  ", parts);
    }

    public string FormatFullSecondaryLine()
    {
        var parts = new List<string>(4);
        if (FrameTimeMs > 0) parts.Add($"{FrameTimeMs.ToString("0.0", CultureInfo.InvariantCulture)} ms");
        parts.Add($"RAM {MemoryLoadPercent}% ({MemoryUsedGb.ToString("0.0", CultureInfo.InvariantCulture)}/{MemoryTotalGb.ToString("0.0", CultureInfo.InvariantCulture)} GB)");
        if (GamepadBattery.HasBattery) parts.Add($"Pad {GamepadBattery.ShortLabel}");
        if (SessionElapsed > TimeSpan.Zero)
        {
            var elapsed = SessionElapsed.TotalHours >= 1
                ? $"{(int)SessionElapsed.TotalHours}h {SessionElapsed.Minutes:D2}m"
                : $"{SessionElapsed.Minutes:D2}:{SessionElapsed.Seconds:D2}";
            parts.Add(elapsed);
        }
        return string.Join("  ·  ", parts);
    }
}

public sealed class PerformanceTelemetryService
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;
    private int _lastCpuPercent;

    private ulong _prevDwmFrames;
    private long _prevDwmTick;
    private bool _hasDwmBaseline;
    private int _lastFps;
    private double _lastFrameTimeMs;

    public void Reset()
    {
        _hasCpuBaseline = false;
        _hasDwmBaseline = false;
        _lastCpuPercent = 0;
        _lastFps = 0;
        _lastFrameTimeMs = 0;
    }

    public PerformanceTelemetrySnapshot Sample(TimeSpan sessionElapsed, GamepadPowerInfo gamepadBattery)
    {
        var cpu = SampleCpuPercent();
        var (usedGb, totalGb, memLoad) = SampleMemory();
        var (fps, frameMs) = SampleCompositionFps();
        var battery = WindowsDeviceQuickControls.ReadBattery();
        return new PerformanceTelemetrySnapshot(
            fps, frameMs, cpu, usedGb, totalGb, memLoad, battery, gamepadBattery, sessionElapsed, DateTime.Now);
    }

    private int SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        var idleVal = ToUInt64(idle);
        var kernelVal = ToUInt64(kernel);
        var userVal = ToUInt64(user);

        if (!_hasCpuBaseline)
        {
            _prevIdle = idleVal;
            _prevKernel = kernelVal;
            _prevUser = userVal;
            _hasCpuBaseline = true;
            return 0;
        }

        var dIdle = idleVal >= _prevIdle ? idleVal - _prevIdle : 0UL;
        var dKernel = kernelVal >= _prevKernel ? kernelVal - _prevKernel : 0UL;
        var dUser = userVal >= _prevUser ? userVal - _prevUser : 0UL;
        var total = dKernel + dUser;
        if (total < 500_000UL) return _lastCpuPercent;

        _prevIdle = idleVal;
        _prevKernel = kernelVal;
        _prevUser = userVal;

        var busy = total > dIdle ? total - dIdle : 0UL;
        _lastCpuPercent = Math.Clamp((int)Math.Round(busy * 100.0 / total), 0, 100);
        return _lastCpuPercent;
    }

    private static (double UsedGb, double TotalGb, int LoadPercent) SampleMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
            return (0, 0, 0);
        const double bytesPerGb = 1024d * 1024d * 1024d;
        var total = status.ullTotalPhys / bytesPerGb;
        var used = (status.ullTotalPhys - status.ullAvailPhys) / bytesPerGb;
        return (Math.Max(0, used), total, Math.Clamp((int)status.dwMemoryLoad, 0, 100));
    }

    private (int Fps, double FrameTimeMs) SampleCompositionFps()
    {
        try
        {
            var timing = new DwmTimingInfo { cbSize = (uint)Marshal.SizeOf<DwmTimingInfo>() };
            if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref timing) != 0)
                return (0, 0);

            var nowTick = Environment.TickCount64;
            var currentFrames = timing.cFramesDisplayed;
            var refreshFps = timing.rateCompose.uiDenominator > 0
                ? (double)timing.rateCompose.uiNumerator / timing.rateCompose.uiDenominator
                : 0d;

            if (!_hasDwmBaseline)
            {
                _prevDwmFrames = currentFrames;
                _prevDwmTick = nowTick;
                _hasDwmBaseline = true;
                var initFps = refreshFps > 0 ? (int)Math.Round(refreshFps) : 0;
                _lastFps = initFps;
                _lastFrameTimeMs = initFps > 0 ? 1000.0 / initFps : 0;
                return (_lastFps, _lastFrameTimeMs);
            }

            var elapsedMs = nowTick - _prevDwmTick;
            if (elapsedMs < 250)
                return (_lastFps, _lastFrameTimeMs);

            var deltaFrames = currentFrames >= _prevDwmFrames ? currentFrames - _prevDwmFrames : 0UL;
            _prevDwmFrames = currentFrames;
            _prevDwmTick = nowTick;

            if (deltaFrames > 0)
            {
                var fps = deltaFrames * 1000.0 / elapsedMs;
                if (refreshFps > 0 && fps > refreshFps * 1.25) fps = refreshFps;
                _lastFps = Math.Clamp((int)Math.Round(fps), 1, 999);
                _lastFrameTimeMs = 1000.0 / fps;
                return (_lastFps, _lastFrameTimeMs);
            }

            var fallback = refreshFps > 0 ? (int)Math.Round(refreshFps) : _lastFps;
            _lastFps = fallback;
            _lastFrameTimeMs = fallback > 0 ? 1000.0 / fallback : 0;
            return (_lastFps, _lastFrameTimeMs);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static ulong ToUInt64(FileTime ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint dwLowDateTime; public uint dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct UnsignedRatio { public uint uiNumerator; public uint uiDenominator; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct DwmTimingInfo
    {
        public uint cbSize;
        public UnsignedRatio rateRefresh;
        public ulong qpcRefreshPeriod;
        public UnsignedRatio rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime lpIdleTime, out FileTime lpKernelTime, out FileTime lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DwmTimingInfo pTimingInfo);
}
