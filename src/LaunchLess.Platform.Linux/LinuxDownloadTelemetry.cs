using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.SaveGames;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxDownloadTelemetry
{
    private const double MiB = 1024 * 1024;
    private static readonly char[] Separators = [' ', '\t'];
    private string? _job;
    private string? _device;
    private long _previousTime;
    private (ulong Read, ulong Write)? _previousDisk;

    public string? Volume { get; private set; }

    public DownloadTelemetrySample Sample(DownloadJob? job)
    {
        var timestamp = DateTimeOffset.UtcNow;
        if (job?.Id != _job)
        {
            _job = job?.Id;
            _device = null;
            _previousDisk = null;
            Volume = null;
            if (job is not null) FindMount(job.InstallPath);
        }
        if (job is null) return new(timestamp, null, null, null);
        var rate = job.ProgressPhase == "Downloading" ? Math.Max(0, job.SpeedBytesPerSecond) / MiB : (double?)null;
        var previous = _previousDisk;
        var previousTime = _previousTime;
        _previousDisk = ReadDisk();
        _previousTime = Stopwatch.GetTimestamp();
        if (previous is not { } old || _previousDisk is not { } current || current.Read < old.Read || current.Write < old.Write)
            return new(timestamp, rate, null, null);
        var seconds = Stopwatch.GetElapsedTime(previousTime, _previousTime).TotalSeconds;
        if (seconds <= 0) return new(timestamp, rate, null, null);
        // The kernel reports both counters in 512-byte sectors.
        return new(timestamp, rate, (current.Read - old.Read) * 512d / MiB / seconds,
            (current.Write - old.Write) * 512d / MiB / seconds);
    }

    private void FindMount(string path)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/mountinfo"))
            {
                var fields = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 6) continue;
                var mount = fields[4].Replace(@"\040", " ", StringComparison.Ordinal)
                    .Replace(@"\011", "\t", StringComparison.Ordinal).Replace(@"\012", "\n", StringComparison.Ordinal)
                    .Replace(@"\134", "\\", StringComparison.Ordinal);
                if (mount.Length <= (Volume?.Length ?? 0) || !SavePathSafety.IsWithin(path, mount)) continue;
                _device = fields[2];
                Volume = mount;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private (ulong Read, ulong Write)? ReadDisk()
    {
        if (_device is null) return null;
        try
        {
            foreach (var line in File.ReadLines("/proc/diskstats"))
            {
                var fields = line.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 10 || fields[0] + ":" + fields[1] != _device) continue;
                if (ulong.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var read)
                    && ulong.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out var write))
                    return (read, write);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
