using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Emulation;

/// <summary>
/// Discovers emulator save and save-state directories, indexes local save states with thumbnails,
/// registers emulator save folders for LaunchLess transactional snapshots and BYO folder/cloud sync,
/// and provides portable relative path conversion for external SSD/USB libraries.
/// </summary>
public sealed partial class EmulatorSaveManagerService
{
    public static IReadOnlyList<string> DiscoverEmulatorSaveDirectories(EmulatorProfile profile)
    {
        var dirs = new List<string>();
        void AddIfExists(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (Directory.Exists(full) && !dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                AppDiagnosticsLog.Warning("EmulatorSaveManager", $"Invalid save dir '{path}'", ex);
            }
        }

        var exeDir = Path.GetDirectoryName(profile.ExecutablePath) ?? "";
        var key = (profile.PresetKey ?? "").ToLowerInvariant();
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (key == "retroarch")
        {
            AddIfExists(Path.Combine(exeDir, "saves"));
            if (!string.IsNullOrWhiteSpace(appData)) AddIfExists(Path.Combine(appData, "RetroArch", "saves"));
        }
        else if (key == "duckstation")
        {
            AddIfExists(Path.Combine(exeDir, "memcards"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "DuckStation", "memcards"));
        }
        else if (key == "pcsx2")
        {
            AddIfExists(Path.Combine(exeDir, "memcards"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PCSX2", "memcards"));
        }
        else if (key == "dolphin")
        {
            AddIfExists(Path.Combine(exeDir, "User", "GC"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "Dolphin Emulator", "GC"));
        }
        else if (key == "ppsspp")
        {
            AddIfExists(Path.Combine(exeDir, "memstick", "PSP", "SAVEDATA"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PPSSPP", "PSP", "SAVEDATA"));
        }
        else
        {
            AddIfExists(Path.Combine(exeDir, "saves"));
            AddIfExists(Path.Combine(exeDir, "memcards"));
        }

        return dirs;
    }

    public static IReadOnlyList<string> DiscoverEmulatorSaveStateDirectories(EmulatorProfile profile)
    {
        var dirs = new List<string>();
        void AddIfExists(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (Directory.Exists(full) && !dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                AppDiagnosticsLog.Warning("EmulatorSaveManager", $"Invalid state dir '{path}'", ex);
            }
        }

        var exeDir = Path.GetDirectoryName(profile.ExecutablePath) ?? "";
        var key = (profile.PresetKey ?? "").ToLowerInvariant();
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (key == "retroarch")
        {
            AddIfExists(Path.Combine(exeDir, "states"));
            if (!string.IsNullOrWhiteSpace(appData)) AddIfExists(Path.Combine(appData, "RetroArch", "states"));
        }
        else if (key == "duckstation")
        {
            AddIfExists(Path.Combine(exeDir, "savestates"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "DuckStation", "savestates"));
        }
        else if (key == "pcsx2")
        {
            AddIfExists(Path.Combine(exeDir, "sstates"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PCSX2", "sstates"));
        }
        else if (key == "dolphin")
        {
            AddIfExists(Path.Combine(exeDir, "User", "StateSaves"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "Dolphin Emulator", "StateSaves"));
        }
        else if (key == "ppsspp")
        {
            AddIfExists(Path.Combine(exeDir, "memstick", "PSP", "PPSSPP_STATE"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PPSSPP", "PSP", "PPSSPP_STATE"));
        }
        else
        {
            AddIfExists(Path.Combine(exeDir, "states"));
            AddIfExists(Path.Combine(exeDir, "savestates"));
        }

        return dirs;
    }

    public static IReadOnlyList<EmulatorSaveStateEntry> ScanSaveStates(
        IReadOnlyList<EmulatorProfile> profiles,
        string? romFileNameFilter = null,
        IEnumerable<string>? extraStateDirectories = null)
    {
        var results = new List<EmulatorSaveStateEntry>();
        var stemFilter = string.IsNullOrWhiteSpace(romFileNameFilter)
            ? null
            : Path.GetFileNameWithoutExtension(romFileNameFilter.Trim());

        var searchTargets = new List<(string EmulatorKey, string Directory)>();
        foreach (var profile in profiles.Where(p => p.IsEnabled))
        {
            foreach (var dir in DiscoverEmulatorSaveStateDirectories(profile))
                searchTargets.Add((profile.PresetKey, dir));
        }
        if (extraStateDirectories is not null)
        {
            foreach (var extra in extraStateDirectories.Where(Directory.Exists))
                searchTargets.Add(("custom", Path.GetFullPath(extra)));
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (emuKey, dir) in searchTargets)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    if (!IsSaveStateFile(file, emuKey)) continue;
                    var full = Path.GetFullPath(file);
                    if (!seenPaths.Add(full)) continue;

                    var fileName = Path.GetFileName(full);
                    var stateStem = Path.GetFileNameWithoutExtension(fileName);
                    if (fileName.EndsWith(".state.auto", StringComparison.OrdinalIgnoreCase))
                        stateStem = Path.GetFileNameWithoutExtension(stateStem);
                    if (stemFilter is not null && !string.Equals(stateStem, stemFilter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var fi = new FileInfo(full);
                    if (!fi.Exists || fi.Length == 0) continue;

                    var thumb = FindAssociatedThumbnail(full);
                    var slot = ParseSlotNumber(fileName);
                    results.Add(new EmulatorSaveStateEntry(
                        emuKey,
                        full,
                        fileName,
                        slot,
                        thumb,
                        fi.Length,
                        new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLog.Warning("EmulatorSaveManager", $"Could not scan save states in '{dir}'", ex);
            }
        }

        return results.OrderByDescending(s => s.ModifiedAtUtc).ToArray();
    }

    public static async Task<int> RegisterEmulatorSaveTargetsForGameAsync(
        LibraryStore store,
        long gameId,
        EmulatorProfile profile,
        CancellationToken ct = default)
    {
        var saveDirs = DiscoverEmulatorSaveDirectories(profile);
        if (saveDirs.Count == 0) return 0;

        var existing = await store.GetGameSaveTargetsAsync(gameId, ct).ConfigureAwait(false);
        var existingPaths = existing.Select(t => Path.GetFullPath(t.RootPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;

        foreach (var dir in saveDirs)
        {
            if (existingPaths.Contains(dir)) continue;
            try
            {
                await store.AddGameSaveTargetAsync(gameId, dir, ct).ConfigureAwait(false);
                added++;
            }
            catch (ArgumentException ex)
            {
                AppDiagnosticsLog.Warning("EmulatorSaveManager", $"Skipped unsafe or overlapping emulator save folder '{dir}'", ex);
            }
        }

        return added;
    }

    public static string ToPortablePath(string absolutePath, string portableRoot)
    {
        if (string.IsNullOrWhiteSpace(absolutePath) || string.IsNullOrWhiteSpace(portableRoot))
            return absolutePath;
        var fullTarget = Path.GetFullPath(absolutePath);
        var fullRoot = Path.GetFullPath(portableRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            return fullTarget;
        return "{portable}/" + Path.GetRelativePath(fullRoot, fullTarget).Replace('\\', '/');
    }

    public static string ResolvePortablePath(string storedPath, string portableRoot)
    {
        if (string.IsNullOrWhiteSpace(storedPath)) return "";
        const string prefix = "{portable}/";
        if (storedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(portableRoot))
        {
            var rel = storedPath[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            return Path.GetFullPath(Path.Combine(portableRoot, rel));
        }
        return storedPath;
    }

    private static bool IsSaveStateFile(string filePath, string emulatorKey)
    {
        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bak", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".txt", StringComparison.OrdinalIgnoreCase))
            return false;

        if (ext.Equals(".sav", StringComparison.OrdinalIgnoreCase) && emulatorKey.Equals("duckstation", StringComparison.OrdinalIgnoreCase))
        {
            using var state = File.OpenRead(filePath);
            Span<byte> magic = stackalloc byte[4];
            return state.ReadAtLeast(magic, magic.Length, false) == magic.Length
                && magic.SequenceEqual("DUCC"u8);
        }
        return ext.Equals(".state", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(ext, @"^\.state\d+$", RegexOptions.IgnoreCase)
            || filePath.EndsWith(".state.auto", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ppst", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".p2s", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(ext, @"^\.s\d{2}$", RegexOptions.IgnoreCase)
            || Regex.IsMatch(ext, @"^\.ss\d+$", RegexOptions.IgnoreCase);
    }

    private static string? FindAssociatedThumbnail(string statePath)
    {
        string[] candidates =
        [
            statePath + ".png",
            Path.ChangeExtension(statePath, ".png"),
            statePath + ".jpg",
            Path.ChangeExtension(statePath, ".jpg")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static int? ParseSlotNumber(string fileName)
    {
        if (fileName.EndsWith(".state", StringComparison.OrdinalIgnoreCase)) return 0;
        var match = StateSlotRegex().Match(fileName);
        return match.Success && int.TryParse(match.Groups[1].Value, out var num) ? num : null;
    }

    [GeneratedRegex(@"(?:\.state|\.ss|\.s|_slot)(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex StateSlotRegex();
}
