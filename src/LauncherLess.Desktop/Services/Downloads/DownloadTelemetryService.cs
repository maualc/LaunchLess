using LauncherLess.Desktop.Models;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LauncherLess.Desktop.Services.Downloads;

public sealed record DownloadTelemetrySample(DateTimeOffset TimestampUtc, double? DownloadMiBPerSecond,
    double? ReadMiBPerSecond, double? WriteMiBPerSecond);

/// <summary>Samples the active engine and whole-volume counters. Samples are deliberately memory-only.</summary>
public sealed class DownloadTelemetryService : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private IntPtr _query;
    private IntPtr _readCounter;
    private IntPtr _writeCounter;
    private string? _volumeInstance;
    private string? _jobId;
    private DateTimeOffset _lastCounterAttemptUtc;
    private int _invalidCounterSamples;
    private bool _disposed;

    public string VolumeLabel { get; private set; } = "";

    public DownloadTelemetrySample Sample(DownloadJob? activeJob)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var now = DateTimeOffset.UtcNow;
        if (activeJob is null)
        {
            ResetFor(null, null);
            return new(now, null, null, null);
        }

        if (!string.Equals(_jobId, activeJob.Id, StringComparison.Ordinal))
            ResetFor(activeJob.Id, ResolveVolumeInstance(activeJob.InstallPath));

        var download = activeJob.ProgressPhase == "Downloading" && activeJob.State == "Downloading"
            ? Math.Max(0, activeJob.SpeedBytesPerSecond) / 1048576d : (double?)null;
        if (_query == IntPtr.Zero && _volumeInstance is not null && now - _lastCounterAttemptUtc >= TimeSpan.FromSeconds(5))
            OpenCounters(_volumeInstance);
        if (_query == IntPtr.Zero || _readCounter == IntPtr.Zero || _writeCounter == IntPtr.Zero)
            return new(now, download, null, null);
        if (PdhCollectQueryData(_query) != 0) return MissingCounterSample(now, download);
        var read = ReadMiB(_readCounter);
        var write = ReadMiB(_writeCounter);
        if (read is null && write is null) return MissingCounterSample(now, download);
        _invalidCounterSamples = 0;
        return new(now, download, read, write);
    }

    private void ResetFor(string? jobId, string? volumeInstance)
    {
        CloseQuery();
        _jobId = jobId;
        _volumeInstance = volumeInstance;
        VolumeLabel = "";
        _invalidCounterSamples = 0;
        if (!string.IsNullOrWhiteSpace(volumeInstance)) OpenCounters(volumeInstance);
    }

    private void OpenCounters(string volumeInstance)
    {
        _lastCounterAttemptUtc = DateTimeOffset.UtcNow;
        VolumeLabel = "";
        if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _query) != 0) { CloseQuery(); return; }
        var readPath = $"\\LogicalDisk({volumeInstance})\\Disk Read Bytes/sec";
        var writePath = $"\\LogicalDisk({volumeInstance})\\Disk Write Bytes/sec";
        if (PdhAddEnglishCounterW(_query, readPath, IntPtr.Zero, out _readCounter) != 0
            || PdhAddEnglishCounterW(_query, writePath, IntPtr.Zero, out _writeCounter) != 0)
        {
            CloseQuery();
            return;
        }
        VolumeLabel = volumeInstance;
        _invalidCounterSamples = 0;
    }

    private DownloadTelemetrySample MissingCounterSample(DateTimeOffset now, double? download)
    {
        _invalidCounterSamples++;
        if (_invalidCounterSamples >= 3)
        {
            VolumeLabel = "";
            CloseQuery();
        }
        return new(now, download, null, null);
    }

    private static string? ResolveVolumeInstance(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith("\\\\", StringComparison.Ordinal)) return null;
        string probe;
        try { probe = Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
        while (!Directory.Exists(probe) && !File.Exists(probe))
        {
            var parent = Path.GetDirectoryName(probe.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase)) break;
            probe = parent;
        }
        var buffer = new StringBuilder(1024);
        if (!GetVolumePathNameW(probe, buffer, (uint)buffer.Capacity)) return null;
        var mountPath = buffer.ToString().TrimEnd('\\');
        if (mountPath.Length == 2 && mountPath[1] == ':') return mountPath;
        // LogicalDisk counters expose mounted volumes using the mount point's full path.
        return mountPath.Length > 0 ? mountPath : null;
    }

    private static double? ReadMiB(IntPtr counter)
    {
        if (counter == IntPtr.Zero || PdhGetFormattedCounterValue(counter, PdhFmtDouble, out _, out var value) != 0
            || value.CStatus is not (0 or 1) || !double.IsFinite(value.DoubleValue) || value.DoubleValue < 0)
            return null;
        return value.DoubleValue / 1048576d;
    }

    private void CloseQuery()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
        _readCounter = IntPtr.Zero;
        _writeCounter = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseQuery();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFormattedValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(IntPtr dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint counterType, out PdhFormattedValue value);

    [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string fileName, StringBuilder volumePathName, uint bufferLength);
}
