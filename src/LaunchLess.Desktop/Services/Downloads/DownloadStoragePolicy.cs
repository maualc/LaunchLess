using LaunchLess.Desktop.Models;
using System.Runtime.InteropServices;

namespace LaunchLess.Desktop.Services.Downloads;

public enum DownloadStorageState { Ready, Insufficient, Unknown, Unavailable }

public sealed record DownloadStorageAssessment(
    DownloadStorageState State,
    long? AvailableBytes,
    long? RequiredBytes,
    long? MissingBytes,
    string? VolumeLabel,
    bool IsLowerBound,
    string? Message = null,
    long ReservedByQueueBytes = 0)
{
    public long? EffectiveAvailableBytes => AvailableBytes is long available
        ? Math.Max(0, available - Math.Max(0, ReservedByQueueBytes))
        : null;
}

/// <summary>Single source of truth for install-space estimates and checks.</summary>
public static class DownloadStoragePolicy
{
    public static DownloadStorageAssessment Evaluate(string operation, DownloadSizeEstimate? estimate,
        long? availableBytes, string? volumeLabel) =>
        EvaluateWithQueueReserve(operation, estimate, availableBytes, 0, volumeLabel);

    public static DownloadStorageAssessment EvaluateWithQueueReserve(string operation, DownloadSizeEstimate? estimate,
        long? availableBytes, long reservedByQueueBytes, string? volumeLabel)
    {
        var reserved = Math.Max(0, reservedByQueueBytes);
        if (availableBytes is < 0) return new(DownloadStorageState.Unavailable, null, null, null, volumeLabel, false, ReservedByQueueBytes: reserved);
        if (availableBytes is null) return new(DownloadStorageState.Unavailable, null, null, null, volumeLabel, false, ReservedByQueueBytes: reserved);

        var required = estimate?.RequiredFreeBytes;
        var lowerBound = false;
        if (required is null && string.Equals(operation, "Install", StringComparison.Ordinal)
            && estimate?.InstalledBytes is >= 0)
        {
            // The final footprint is a conservative minimum for a fresh, empty install.
            required = estimate.InstalledBytes;
            lowerBound = true;
        }
        if (required is null)
            return new(DownloadStorageState.Unknown, availableBytes, null, null, volumeLabel, false, ReservedByQueueBytes: reserved);

        var effectiveAvailable = Math.Max(0, availableBytes.Value - reserved);
        var missing = Math.Max(0, required.Value - effectiveAvailable);
        return missing > 0
            ? new(DownloadStorageState.Insufficient, availableBytes, required, missing, volumeLabel, lowerBound, ReservedByQueueBytes: reserved)
            : new(DownloadStorageState.Ready, availableBytes, required, 0, volumeLabel, lowerBound, ReservedByQueueBytes: reserved);
    }
}

/// <summary>Resolves the actual mounted volume for paths beneath a mount point.</summary>
public static partial class DestinationVolumeService
{
    public static bool TryGetVolumeLabel(string path, out string volumeLabel)
    {
        volumeLabel = "";
        if (TryGetAvailableBytes(path, out _, out var resolved) && !string.IsNullOrWhiteSpace(resolved))
        {
            volumeLabel = resolved;
            return true;
        }
        try
        {
            if (Path.IsPathFullyQualified(path) && Path.GetPathRoot(path) is { Length: > 0 } root)
            {
                volumeLabel = root.TrimEnd('\\', '/');
                return volumeLabel.Length > 0;
            }
        }
        catch (ArgumentException) { }
        return false;
    }

    public static bool TryGetAvailableBytes(string path, out long availableBytes, out string? volumeLabel)
    {
        availableBytes = 0;
        volumeLabel = null;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var candidate = Path.GetFullPath(path);
            while (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                var parent = Path.GetDirectoryName(candidate);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, candidate, StringComparison.OrdinalIgnoreCase)) return false;
                candidate = parent;
            }

            var volumeRoot = new StringBuilderPath(512);
            if (GetVolumePathName(candidate, volumeRoot.Buffer, (uint)volumeRoot.Buffer.Capacity))
                volumeLabel = volumeRoot.Buffer.ToString().TrimEnd('\\');
            if (!GetDiskFreeSpaceEx(candidate, out var available, out _, out _) || available > long.MaxValue) return false;
            availableBytes = (long)available;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                      or System.Security.SecurityException or NotSupportedException) { return false; }
    }

    public static bool TryValidateWritableDirectory(string path, out string? message)
    {
        message = null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(fullPath);
            var probe = Path.Combine(fullPath, ".launchless-write-check-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (UnauthorizedAccessException) { message = DownloadFailureClassifier.UserMessage("AccessDenied"); return false; }
        catch (IOException) { message = DownloadFailureClassifier.UserMessage("DestinationUnavailable"); return false; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or System.Security.SecurityException)
        { message = "The selected folder is not valid."; return false; }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable,
        out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string fileName, System.Text.StringBuilder volumePathName, uint bufferLength);

    private sealed class StringBuilderPath(int capacity)
    {
        public System.Text.StringBuilder Buffer { get; } = new(capacity);
    }
}
