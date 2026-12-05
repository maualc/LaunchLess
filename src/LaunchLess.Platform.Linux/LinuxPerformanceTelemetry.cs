using System.Globalization;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxPerformanceData(double? CpuPercent, double? GpuPercent, double? UsedMemoryGiB, double? TotalMemoryGiB);

public sealed class LinuxPerformanceTelemetry
{
    private (ulong Total, ulong Idle)? _previousCpu;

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
        const double kibPerGiB = 1024d * 1024;
        return new(usage, ReadGpuUsage(), total.HasValue && available.HasValue ? Math.Max(0, total.Value - available.Value) / kibPerGiB : null,
            total / kibPerGiB);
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
