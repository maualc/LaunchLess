using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using System.Text;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Emulation;

public enum SaveStateCompatibilityStatus
{
    Compatible,
    BlockedByHardcore,
    Incompatible,
    Unverified
}

public sealed record SaveStateCompatibilityReport(
    SaveStateCompatibilityStatus Status,
    string Reason,
    bool CanDirectResume);

public sealed record SharedSaveTargetNotice(
    string FilePath,
    string Kind,
    string Description);

public sealed record DetailedSaveStateScanResult(
    IReadOnlyList<EmulatorSaveStateEntry> Assigned,
    IReadOnlyList<EmulatorSaveStateEntry> UnassignedOrAmbiguous,
    IReadOnlyList<SharedSaveTargetNotice> SharedTargets);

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
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (key == "retroarch")
        {
            AddIfExists(Path.Combine(exeDir, "saves"));
            if (!string.IsNullOrWhiteSpace(appData)) AddIfExists(Path.Combine(appData, "RetroArch", "saves"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".config", "retroarch", "saves"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "saves"));
            }
        }
        else if (key == "duckstation")
        {
            AddIfExists(Path.Combine(exeDir, "memcards"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "DuckStation", "memcards"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".local", "share", "duckstation", "memcards"));
                AddIfExists(Path.Combine(home, ".config", "duckstation", "memcards"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.duckstation.DuckStation", "config", "duckstation", "memcards"));
            }
        }
        else if (key == "pcsx2")
        {
            AddIfExists(Path.Combine(exeDir, "memcards"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PCSX2", "memcards"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".config", "PCSX2", "memcards"));
                AddIfExists(Path.Combine(home, ".var", "app", "net.pcsx2.PCSX2", "config", "PCSX2", "memcards"));
            }
        }
        else if (key == "dolphin")
        {
            AddIfExists(Path.Combine(exeDir, "User", "GC"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "Dolphin Emulator", "GC"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".local", "share", "dolphin-emu", "GC"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.DolphinEmu.dolphin-emu", "data", "dolphin-emu", "GC"));
            }
        }
        else if (key == "ppsspp")
        {
            AddIfExists(Path.Combine(exeDir, "memstick", "PSP", "SAVEDATA"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PPSSPP", "PSP", "SAVEDATA"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".config", "ppsspp", "PSP", "SAVEDATA"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.ppsspp.PPSSPP", "config", "ppsspp", "PSP", "SAVEDATA"));
            }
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
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (key == "retroarch")
        {
            AddIfExists(Path.Combine(exeDir, "states"));
            if (!string.IsNullOrWhiteSpace(appData)) AddIfExists(Path.Combine(appData, "RetroArch", "states"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".config", "retroarch", "states"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "states"));
            }
        }
        else if (key == "duckstation")
        {
            AddIfExists(Path.Combine(exeDir, "savestates"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "DuckStation", "savestates"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".local", "share", "duckstation", "savestates"));
                AddIfExists(Path.Combine(home, ".config", "duckstation", "savestates"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.duckstation.DuckStation", "config", "duckstation", "savestates"));
            }
        }
        else if (key == "pcsx2")
        {
            AddIfExists(Path.Combine(exeDir, "sstates"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PCSX2", "sstates"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".config", "PCSX2", "sstates"));
                AddIfExists(Path.Combine(home, ".var", "app", "net.pcsx2.PCSX2", "config", "PCSX2", "sstates"));
            }
        }
        else if (key == "dolphin")
        {
            AddIfExists(Path.Combine(exeDir, "User", "StateSaves"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "Dolphin Emulator", "StateSaves"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".local", "share", "dolphin-emu", "StateSaves"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.DolphinEmu.dolphin-emu", "data", "dolphin-emu", "StateSaves"));
            }
        }
        else if (key == "ppsspp")
        {
            AddIfExists(Path.Combine(exeDir, "memstick", "PSP", "PPSSPP_STATE"));
            if (!string.IsNullOrWhiteSpace(docs)) AddIfExists(Path.Combine(docs, "PPSSPP", "PSP", "PPSSPP_STATE"));
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".config", "ppsspp", "PSP", "PPSSPP_STATE"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.ppsspp.PPSSPP", "config", "ppsspp", "PSP", "PPSSPP_STATE"));
            }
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

    /// <summary>
    /// Scans a profile's save states and save folders for a specific ROM, separating exact-match states
    /// from ambiguous/unassigned states and flagging shared files (such as PS1/PS2/GC memory cards).
    /// </summary>
    public static DetailedSaveStateScanResult ScanSaveStatesDetailed(
        EmulatorProfile profile,
        string romPath,
        IEnumerable<string>? extraStateDirectories = null)
    {
        var all = ScanSaveStates([profile], romFileNameFilter: null, extraStateDirectories);
        var romStem = Path.GetFileNameWithoutExtension(romPath.Trim());
        var normalizedRom = NormalizeTitleTokens(romStem);

        var assigned = new List<EmulatorSaveStateEntry>();
        var unassigned = new List<EmulatorSaveStateEntry>();
        foreach (var entry in all)
        {
            var stateStem = Path.GetFileNameWithoutExtension(entry.FileName);
            if (entry.FileName.EndsWith(".state.auto", StringComparison.OrdinalIgnoreCase))
                stateStem = Path.GetFileNameWithoutExtension(stateStem);

            if (string.Equals(stateStem, romStem, StringComparison.OrdinalIgnoreCase))
            {
                assigned.Add(entry);
            }
            else if (!string.IsNullOrEmpty(normalizedRom)
                && NormalizeTitleTokens(stateStem).Contains(normalizedRom, StringComparison.OrdinalIgnoreCase))
            {
                unassigned.Add(entry);
            }
        }

        var shared = DiscoverSharedMemoryCards(profile);
        return new DetailedSaveStateScanResult(assigned, unassigned, shared);
    }

    public static IReadOnlyList<SharedSaveTargetNotice> DiscoverSharedMemoryCards(EmulatorProfile profile)
    {
        var notices = new List<SharedSaveTargetNotice>();
        foreach (var dir in DiscoverEmulatorSaveDirectories(profile))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    var name = Path.GetFileName(file);
                    if (ext is ".mcd" or ".mcr" or ".srm")
                    {
                        if (ext == ".srm" && !name.Contains("shared", StringComparison.OrdinalIgnoreCase)) continue;
                        notices.Add(new SharedSaveTargetNotice(
                            file,
                            "Tarjeta de memoria PS1",
                            $"{name} se comparte entre varios juegos de PlayStation. Restaurarla puede afectar a otras partidas."));
                    }
                    else if (ext == ".ps2")
                    {
                        notices.Add(new SharedSaveTargetNotice(
                            file,
                            "Tarjeta de memoria PS2",
                            $"{name} se comparte entre varios juegos de PS2. Revisa la copia antes de restaurar."));
                    }
                    else if (ext == ".raw" && name.StartsWith("MemoryCard", StringComparison.OrdinalIgnoreCase))
                    {
                        notices.Add(new SharedSaveTargetNotice(
                            file,
                            "Tarjeta de memoria GameCube",
                            $"{name} almacena múltiples partidas de GameCube."));
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return notices;
    }

    /// <summary>Evaluates whether a save state can be safely resumed directly for the given ROM, profile, and Hardcore state.</summary>
    public static SaveStateCompatibilityReport EvaluateCompatibility(
        EmulatorSaveStateEntry entry,
        EmulatorProfile profile,
        string romPath,
        RetroArchHardcoreMode hardcoreMode = RetroArchHardcoreMode.Disabled)
    {
        if (string.IsNullOrWhiteSpace(entry.FilePath) || !File.Exists(entry.FilePath))
            return new(SaveStateCompatibilityStatus.Incompatible, "El archivo de estado ya no existe en disco (¿unidad desconectada?).", false);
        if (string.IsNullOrWhiteSpace(romPath) || !File.Exists(romPath))
            return new(SaveStateCompatibilityStatus.Incompatible, "La ROM asociada no está accesible en disco.", false);
        if (string.IsNullOrWhiteSpace(profile.ExecutablePath) || !File.Exists(profile.ExecutablePath))
            return new(SaveStateCompatibilityStatus.Incompatible, "El ejecutable del emulador no está disponible.", false);

        var emuKey = (profile.PresetKey ?? "").ToLowerInvariant();
        if (!string.Equals(entry.EmulatorKey, emuKey, StringComparison.OrdinalIgnoreCase) && entry.EmulatorKey != "custom")
            return new(SaveStateCompatibilityStatus.Incompatible, $"El estado pertenece a {entry.EmulatorKey}, distinto del perfil {profile.Name}.", false);

        if (hardcoreMode == RetroArchHardcoreMode.Enabled)
            return new(SaveStateCompatibilityStatus.BlockedByHardcore,
                "RetroAchievements Hardcore está activo: no se permite reanudar desde un estado rápido. Usa el guardado normal del juego.", false);

        var romStem = Path.GetFileNameWithoutExtension(romPath);
        var stateStem = Path.GetFileNameWithoutExtension(entry.FileName);
        if (entry.FileName.EndsWith(".state.auto", StringComparison.OrdinalIgnoreCase))
            stateStem = Path.GetFileNameWithoutExtension(stateStem);

        if (emuKey == "retroarch")
        {
            if (!string.IsNullOrWhiteSpace(profile.RetroArchCorePath) && !File.Exists(profile.RetroArchCorePath))
                return new(SaveStateCompatibilityStatus.Incompatible, "El core de RetroArch configurado no existe en disco.", false);
            if (!string.Equals(stateStem, romStem, StringComparison.OrdinalIgnoreCase))
                return new(SaveStateCompatibilityStatus.Unverified, "El nombre del estado no coincide exactamente con esta ROM. Revísalo manualmente.", false);
            var isAutoOrSlotted = entry.FileName.EndsWith(".state.auto", StringComparison.OrdinalIgnoreCase) || entry.SlotNumber is >= 0;
            return isAutoOrSlotted
                ? new(SaveStateCompatibilityStatus.Compatible, "Compatible con RetroArch (mismo juego, core presente y modo permitido).", true)
                : new(SaveStateCompatibilityStatus.Unverified, "Formato de estado sin slot reconocido; cárgalo desde el Menú rápido de RetroArch.", false);
        }

        if (emuKey == "duckstation")
        {
            if (!IsSaveStateFile(entry.FilePath, "duckstation"))
                return new(SaveStateCompatibilityStatus.Incompatible, "El archivo no tiene cabecera válida de estado de DuckStation (DUCC).", false);
            return new(SaveStateCompatibilityStatus.Compatible, "Compatible con DuckStation (cabecera DUCC verificada; arranque con -resume-state).", true);
        }

        return new(SaveStateCompatibilityStatus.Unverified,
            $"El motor {profile.Name} no ofrece reanudación directa verificada por línea de comandos. Puedes copiarlo y cargarlo dentro del emulador.", false);
    }

    /// <summary>Builds safe CLI arguments to resume a verified compatible save state without modifying user config files.</summary>
    public static IReadOnlyList<string>? BuildResumeLaunchArguments(
        EmulatorProfile profile,
        string romPath,
        EmulatorSaveStateEntry entry,
        string tempConfigDirectory,
        RetroArchHardcoreMode hardcoreMode = RetroArchHardcoreMode.Disabled)
    {
        var report = EvaluateCompatibility(entry, profile, romPath, hardcoreMode);
        if (!report.CanDirectResume) return null;

        var baseArgs = LaunchArguments.ForRom(profile.ArgumentsTemplate, romPath).ToList();
        var emuKey = (profile.PresetKey ?? "").ToLowerInvariant();
        if (emuKey == "duckstation")
        {
            // DuckStation supports loading a specific save state file directly via -resume-state
            var insertAt = Math.Max(0, baseArgs.Count - 1);
            baseArgs.Insert(insertAt, "-resume-state");
            baseArgs.Insert(insertAt + 1, entry.FilePath);
            return baseArgs;
        }

        if (emuKey == "retroarch")
        {
            Directory.CreateDirectory(tempConfigDirectory);
            var appendPath = Path.Combine(tempConfigDirectory, $"resume-state-{Guid.NewGuid():N}.cfg");
            var lines = new List<string>
            {
                "savestate_auto_load = \"true\""
            };
            if (entry.SlotNumber is { } slot)
                lines.Add($"state_slot = \"{slot}\"");
            File.WriteAllLines(appendPath, lines, new UTF8Encoding(false));
            var insertAt = Math.Max(0, baseArgs.Count - 1);
            baseArgs.Insert(insertAt, "--appendconfig");
            baseArgs.Insert(insertAt + 1, appendPath);
            return baseArgs;
        }

        return null;
    }

    private static string NormalizeTitleTokens(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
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
