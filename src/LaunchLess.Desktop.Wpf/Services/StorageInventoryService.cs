using System.Globalization;
using System.Windows;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public sealed record StorageGameEntry(Game Game, GameCopy Copy, string InstallPath, long SizeBytes, bool HasUnreadableFiles)
{
    public string Subtitle => $"{Copy.DisplayLabel} · {Game.LastPlayedLabel}";
    public string SizeLabel => $"≈ {StorageSizeFormatter.Format(SizeBytes)}";
}

public sealed class StorageDriveSummary
{
    public StorageDriveSummary(string root, string volumeLabel, DriveType driveType, long totalBytes, long freeBytes,
        long installedBytes, long otherBytes, bool isDefault, IReadOnlyList<StorageGameEntry> games)
    {
        Root = root;
        VolumeLabel = volumeLabel;
        DriveType = driveType;
        TotalBytes = totalBytes;
        FreeBytes = freeBytes;
        InstalledBytes = installedBytes;
        OtherBytes = otherBytes;
        IsDefault = isDefault;
        Games = games;

        var usedBytes = Math.Max(0, totalBytes - freeBytes);
        BarInstalledBytes = Math.Min(installedBytes, usedBytes);
        BarOtherBytes = Math.Max(0, usedBytes - BarInstalledBytes);
    }

    public string Root { get; }
    public string VolumeLabel { get; }
    public DriveType DriveType { get; }
    public long TotalBytes { get; }
    public long FreeBytes { get; }
    public long InstalledBytes { get; }
    public long OtherBytes { get; }
    public long BarInstalledBytes { get; }
    public long BarOtherBytes { get; }
    public bool IsDefault { get; }
    public IReadOnlyList<StorageGameEntry> Games { get; }
    public string RootLabel => Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    public string DisplayName => string.IsNullOrWhiteSpace(VolumeLabel) ? RootLabel : $"{RootLabel} · {VolumeLabel}";
    public string DriveKindLabel => LocalizationService.Format(DriveType switch
    {
        DriveType.Removable => "Removable drive ({0})",
        DriveType.Network => "Network drive ({0})",
        _ => "Local drive ({0})"
    }, RootLabel);
    public string SpaceLabel => LocalizationService.Format("{0} free of {1}", StorageSizeFormatter.Format(FreeBytes), StorageSizeFormatter.Format(TotalBytes));
    public string InstalledSizeLabel => StorageSizeFormatter.Format(InstalledBytes);
    public string OtherSizeLabel => StorageSizeFormatter.Format(OtherBytes);
    public string FreeSizeLabel => StorageSizeFormatter.Format(FreeBytes);
    public string GamesCountLabel => LocalizationService.Format("{0} items", Games.Count);
    public string DefaultLabel => LocalizationService.Translate("Default installation drive");
    public GridLength InstalledWidth => new(BarInstalledBytes, GridUnitType.Star);
    public GridLength OtherWidth => new(BarOtherBytes, GridUnitType.Star);
    public GridLength FreeWidth => new(Math.Max(0, TotalBytes - BarInstalledBytes - BarOtherBytes), GridUnitType.Star);
}

public sealed class StorageInventoryService
{
    public Task<IReadOnlyList<StorageDriveSummary>> ScanAsync(
        LibraryStore store,
        string defaultInstallPath,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var games = await store.GetGamesAsync(string.Empty, "includingHidden", LibraryStore.AllCollectionsId, cancellationToken);
            return Scan(games, defaultInstallPath, cancellationToken);
        }, cancellationToken);

    private static IReadOnlyList<StorageDriveSummary> Scan(IReadOnlyList<Game> games, string defaultInstallPath, CancellationToken cancellationToken)
    {
        var installations = new Dictionary<string, (Game Game, GameCopy Copy)>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var copy in game.Copies)
            {
                if (!copy.IsInstalled || string.IsNullOrWhiteSpace(copy.WorkingDirectory)) continue;
                try
                {
                    var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(copy.WorkingDirectory));
                    if (Directory.Exists(path)) installations.TryAdd(path, (game, copy));
                }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("StorageInventoryService", "StorageInventoryService suppressed exception", diagnosticError); }
            }
        }

        var installedRoots = installations.Keys
            .Select(path => Path.GetPathRoot(path))
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var defaultRoot = TryGetRoot(defaultInstallPath);
        if (defaultRoot is not null) installedRoots.Add(defaultRoot);

        var driveSnapshots = new Dictionary<string, DriveSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var drive in DriveInfo.GetDrives())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!drive.IsReady) continue;
                var root = Path.GetPathRoot(drive.Name);
                if (string.IsNullOrWhiteSpace(root)) continue;
                if (drive.DriveType != DriveType.Fixed && !installedRoots.Contains(root)) continue;
                if (drive.TotalSize <= 0) continue;
                driveSnapshots[root] = new DriveSnapshot(root, drive.VolumeLabel, drive.DriveType, drive.TotalSize,
                    Math.Clamp(drive.AvailableFreeSpace, 0, drive.TotalSize));
            }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("StorageInventoryService", "StorageInventoryService suppressed exception", diagnosticError); }
        }

        foreach (var root in installedRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (driveSnapshots.ContainsKey(root)) continue;
            try
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.TotalSize > 0)
                    driveSnapshots[root] = new DriveSnapshot(root, drive.VolumeLabel, drive.DriveType, drive.TotalSize,
                        Math.Clamp(drive.AvailableFreeSpace, 0, drive.TotalSize));
            }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("StorageInventoryService", "StorageInventoryService suppressed exception", diagnosticError); }
        }

        var groups = installations
            .Select(pair => (pair.Value.Game, pair.Value.Copy, Path: pair.Key, Root: Path.GetPathRoot(pair.Key)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Root))
            .GroupBy(item => item.Root!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        var summaries = new List<StorageDriveSummary>();
        foreach (var drive in driveSnapshots.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            groups.TryGetValue(drive.Root, out var driveGames);
            driveGames ??= [];
            var paths = driveGames.Select(item => item.Path).ToArray();
            var entries = new List<StorageGameEntry>(driveGames.Length);
            long installedBytes = 0;
            foreach (var item in driveGames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nestedInstallRoots = paths.Where(path => IsDescendant(path, item.Path)).ToArray();
                var size = MeasureDirectory(item.Path, nestedInstallRoots, cancellationToken);
                installedBytes = SaturatingAdd(installedBytes, size.Bytes);
                entries.Add(new StorageGameEntry(item.Game, item.Copy, item.Path, size.Bytes, size.HasUnreadableFiles));
            }

            entries.Sort((left, right) => right.SizeBytes.CompareTo(left.SizeBytes));
            var usedBytes = Math.Max(0, drive.TotalBytes - drive.FreeBytes);
            var measuredInstalledBytes = Math.Min(installedBytes, usedBytes);
            summaries.Add(new StorageDriveSummary(drive.Root, drive.VolumeLabel, drive.Type, drive.TotalBytes, drive.FreeBytes,
                installedBytes, Math.Max(0, usedBytes - measuredInstalledBytes),
                defaultRoot is not null && string.Equals(defaultRoot, drive.Root, StringComparison.OrdinalIgnoreCase), entries));
        }

        return summaries
            .OrderByDescending(drive => drive.IsDefault)
            .ThenByDescending(drive => drive.Games.Count)
            .ThenBy(drive => drive.Root, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static (long Bytes, bool HasUnreadableFiles) MeasureDirectory(string root, IReadOnlyCollection<string> nestedRoots, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        long bytes = 0;
        var hasUnreadableFiles = false;
        var visited = 0;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if ((++visited & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            hasUnreadableFiles = true;
                            continue;
                        }

                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (!nestedRoots.Any(path => string.Equals(path, entry, StringComparison.OrdinalIgnoreCase)))
                                pending.Push(entry);
                            continue;
                        }

                        bytes = SaturatingAdd(bytes, new FileInfo(entry).Length);
                    }
                    catch (Exception) { hasUnreadableFiles = true; }
                }
            }
            catch (Exception) { hasUnreadableFiles = true; }
        }

        return (bytes, hasUnreadableFiles);
    }

    private static bool IsDescendant(string candidate, string parent)
    {
        var prefix = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetRoot(string path)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(path)); }
        catch (Exception) { return null; }
    }

    private static long SaturatingAdd(long left, long right) => left > long.MaxValue - right ? long.MaxValue : left + right;

    private sealed record DriveSnapshot(string Root, string VolumeLabel, DriveType Type, long TotalBytes, long FreeBytes);
}

public static class StorageSizeFormatter
{
    public static string Format(long byteCount)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var value = Math.Max(0, byteCount);
        var unitIndex = 0;
        double size = value;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{size.ToString(unitIndex == 0 ? "0" : "0.##", CultureInfo.CurrentCulture)} {units[unitIndex]}";
    }
}
