using System.Globalization;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxPerformanceData(
    double? CpuPercent,
    double? GpuPercent,
    double? UsedMemoryGiB,
    double? TotalMemoryGiB,
    double? CpuTempC = null,
    double? GpuTempC = null,
    int? BatteryPercent = null,
    bool? IsCharging = null)
{
    public string FormatCompactHudLine(TimeSpan elapsed, int? controllerBattery = null)
    {
        var safeElapsed = elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
        var elapsedText = safeElapsed.TotalHours >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)safeElapsed.TotalHours, safeElapsed.Minutes, safeElapsed.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", safeElapsed.Minutes, safeElapsed.Seconds);

        var parts = new List<string>(6) { elapsedText };
        if (CpuPercent.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "CPU {0:0}%", Math.Clamp(CpuPercent.Value, 0, 100)));
        if (GpuPercent.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "GPU {0:0}%", Math.Clamp(GpuPercent.Value, 0, 100)));
        if (UsedMemoryGiB.HasValue && TotalMemoryGiB.HasValue && TotalMemoryGiB.Value > 0)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "RAM {0:0.0}/{1:0.0} GiB", UsedMemoryGiB.Value, TotalMemoryGiB.Value));
        else if (UsedMemoryGiB.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "RAM {0:0.0} GiB", UsedMemoryGiB.Value));
        if (BatteryPercent.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "BAT {0}%{1}", Math.Clamp(BatteryPercent.Value, 0, 100), IsCharging == true ? "+" : ""));
        if (controllerBattery.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "PAD {0}%", Math.Clamp(controllerBattery.Value, 0, 100)));

        return string.Join(" · ", parts);
    }

    public string FormatFullHudSecondaryLine(int? controllerBattery = null)
    {
        var parts = new List<string>(4);
        if (CpuTempC.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "CPU {0:0}°C", CpuTempC.Value));
        if (GpuTempC.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "GPU {0:0}°C", GpuTempC.Value));
        if (BatteryPercent.HasValue)
        {
            var suffix = IsCharging == true ? " (Charging)" : "";
            parts.Add(string.Format(CultureInfo.InvariantCulture, "BAT {0}%{1}", Math.Clamp(BatteryPercent.Value, 0, 100), suffix));
        }
        if (controllerBattery.HasValue)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "PAD {0}%", Math.Clamp(controllerBattery.Value, 0, 100)));

        return string.Join(" · ", parts);
    }
}

public sealed class LinuxPerformanceTelemetry : IPerformanceTelemetryBackend
{
    private (ulong Total, ulong Idle)? _previousCpu;

    public Task<PerformanceTelemetrySnapshot> ReadSnapshotAsync(CancellationToken ct = default)
    {
        var data = Read();
        return Task.FromResult(new PerformanceTelemetrySnapshot(
            data.CpuPercent ?? 0, data.GpuPercent, data.UsedMemoryGiB ?? 0, data.TotalMemoryGiB ?? 0,
            data.CpuTempC, data.GpuTempC));
    }

    public LinuxPerformanceData Read()
    {
        var cpu = ReadLines("/proc/stat").FirstOrDefault();
        double? usage = null;
        if (cpu is not null && ParseCpu(cpu) is { } current)
        {
            if (_previousCpu is { } previous && current.Total > previous.Total && current.Idle >= previous.Idle)
                usage = Math.Clamp(100d * (1d - (double)(current.Idle - previous.Idle) / (current.Total - previous.Total)), 0, 100);
            _previousCpu = current;
        }

        var memory = ReadLines("/proc/meminfo");
        var total = ReadMemory(memory, "MemTotal:");
        var available = ReadMemory(memory, "MemAvailable:");
        var (cpuTemp, gpuTemp) = ReadHwmonTemperatures();
        var (batteryPercent, isCharging) = ReadSystemBattery();
        const double kibPerGiB = 1024d * 1024;
        return new(
            usage,
            ReadGpuUsage(),
            total.HasValue && available.HasValue ? Math.Max(0, total.Value - available.Value) / kibPerGiB : null,
            total / kibPerGiB,
            cpuTemp,
            gpuTemp,
            batteryPercent,
            isCharging);
    }

    public static (int? BatteryPercent, bool? IsCharging) ReadSystemBattery(string powerSupplyRoot = "/sys/class/power_supply")
    {
        if (!Directory.Exists(powerSupplyRoot))
            return (null, null);
        try
        {
            var candidates = Directory.EnumerateDirectories(powerSupplyRoot)
                .Select(dir => (Dir: dir, Name: Path.GetFileName(dir)))
                .Where(item => item.Name.StartsWith("BAT", StringComparison.OrdinalIgnoreCase)
                    || item.Name.StartsWith("battery", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var (dir, _) in candidates)
            {
                var rawCapacity = ReadLines(Path.Combine(dir, "capacity")).FirstOrDefault()?.Trim();
                if (!int.TryParse(rawCapacity, NumberStyles.Integer, CultureInfo.InvariantCulture, out var capacity))
                    continue;

                var rawStatus = ReadLines(Path.Combine(dir, "status")).FirstOrDefault()?.Trim();
                bool? isCharging = rawStatus?.ToLowerInvariant() switch
                {
                    "charging" => true,
                    "discharging" or "not charging" or "full" => false,
                    _ => null
                };
                return (Math.Clamp(capacity, 0, 100), isCharging);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return (null, null);
    }

    internal static (double? CpuTempC, double? GpuTempC) ReadHwmonTemperatures(string hwmonRoot = "/sys/class/hwmon")
    {
        if (!Directory.Exists(hwmonRoot)) return (null, null);
        double? cpuTemp = null;
        double? gpuTemp = null;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(hwmonRoot, "hwmon*"))
            {
                var name = ReadLines(Path.Combine(dir, "name")).FirstOrDefault()?.Trim() ?? "";
                var raw = ReadLines(Path.Combine(dir, "temp1_input")).FirstOrDefault()?.Trim();
                if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliC) || milliC <= 0 || milliC > 150_000)
                    continue;
                var tempC = milliC / 1000d;
                if (name is "coretemp" or "k10temp" or "zenpower" or "cpu_thermal")
                    cpuTemp ??= tempC;
                else if (name is "amdgpu" or "nouveau" or "nvidia" or "xe" or "i915")
                    gpuTemp ??= tempC;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return (cpuTemp, gpuTemp);
    }

    internal static string MangoHudConfiguration(PerformanceHudSettings settings)
    {
        var position = settings.Position switch
        {
            PerformanceHudPosition.TopLeft => "top-left",
            PerformanceHudPosition.BottomLeft => "bottom-left",
            PerformanceHudPosition.BottomRight => "bottom-right",
            _ => "top-right"
        };
        var full = settings.Detail == PerformanceHudDetail.Full;
        return $"read_cfg,position={position},hud_compact={(full ? 0 : 1)},fps=1,frametime=1,frame_timing={(full ? 1 : 0)},cpu_stats=1,gpu_stats=1,ram=1,battery=1,time=1";
    }

    private static (ulong Total, ulong Idle)? ParseCpu(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 9 || parts[0] != "cpu") return null;
        Span<ulong> times = stackalloc ulong[8];
        ulong total = 0;
        for (var index = 0; index < times.Length; index++)
        {
            if (!ulong.TryParse(parts[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out times[index])) return null;
            total += times[index];
        }
        return (total, times[3] + times[4]);
    }

    private static double? ReadMemory(IReadOnlyList<string> lines, string key)
    {
        var line = lines.FirstOrDefault(value => value.StartsWith(key, StringComparison.Ordinal));
        if (line is null) return null;
        var size = line[key.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return ulong.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static double? ReadGpuUsage()
    {
        const string drm = "/sys/class/drm";
        if (!Directory.Exists(drm)) return null;
        try
        {
            double? usage = null;
            foreach (var card in Directory.EnumerateDirectories(drm, "card*"))
            {
                var name = Path.GetFileName(card);
                if (!name.AsSpan(4).ContainsAnyExceptInRange('0', '9') && int.TryParse(
                    ReadLines(Path.Combine(card, "device", "gpu_busy_percent")).FirstOrDefault()?.Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var load)) usage = Math.Max(usage ?? 0, Math.Clamp(load, 0, 100));
            }
            return usage;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string[] ReadLines(string path)
    {
        try { return File.ReadAllLines(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
}
