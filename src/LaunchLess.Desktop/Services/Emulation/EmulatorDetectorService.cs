using LaunchLess.Desktop.Models.Emulation;
using Microsoft.Win32;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record EmulatorPresetDefinition(
    string PresetKey,
    string DisplayName,
    string DefaultArgumentsTemplate,
    string DefaultSystemKey,
    IReadOnlyList<string> ExecutableNames,
    IReadOnlyList<string> KnownFolderNames,
    IReadOnlyList<string>? SupportedSystemKeys = null)
{
    public bool SupportsSystem(string systemKey)
    {
        if (string.IsNullOrWhiteSpace(systemKey)) return false;
        if (string.Equals(DefaultSystemKey, systemKey, StringComparison.OrdinalIgnoreCase)) return true;
        return SupportedSystemKeys?.Contains(systemKey, StringComparer.OrdinalIgnoreCase) == true;
    }
}

public sealed class EmulatorDetectorService
{
    public static readonly IReadOnlyList<EmulatorPresetDefinition> Presets =
    [
        new("retroarch", "RetroArch", "-L \"<core>\" \"{rom}\"", "", ["retroarch.exe"], ["RetroArch", "RetroArch-Win64"]),
        new("duckstation", "DuckStation (PS1)", "-fullscreen -- \"{rom}\"", "ps1", ["duckstation-qt-x64-ReleaseLTCG.exe", "duckstation.exe"], ["DuckStation"]),
        new("pcsx2", "PCSX2 (PS2)", "-fullscreen -batch -- \"{rom}\"", "ps2", ["pcsx2-qt.exe", "pcsx2.exe"], ["PCSX2"]),
        new("dolphin", "Dolphin (GameCube / Wii)", "-b -e \"{rom}\"", "gamecube", ["Dolphin.exe"], ["Dolphin", "Dolphin-x64"], ["gamecube", "wii"]),
        new("ppsspp", "PPSSPP (PSP)", "\"{rom}\"", "psp", ["PPSSPPWindows64.exe", "PPSSPPWindows.exe"], ["PPSSPP"]),
        new("mgba", "mGBA (GB / GBC / GBA)", "\"{rom}\"", "gba", ["mGBA.exe"], ["mGBA"], ["gba", "gbc", "gb"]),
        new("sameboy", "SameBoy (GB / GBC)", "\"{rom}\"", "gb", ["sameboy.exe"], ["SameBoy"], ["gb", "gbc"]),
        new("bgb", "BGB (GB / GBC)", "\"{rom}\"", "gb", ["bgb64.exe", "bgb.exe"], ["BGB", "bgb"], ["gb", "gbc"]),
        new("vbam", "VisualBoyAdvance-M (GB / GBC / GBA)", "\"{rom}\"", "gba", ["visualboyadvance-m.exe", "vbam.exe"], ["VisualBoyAdvance-M", "vba-m"], ["gba", "gbc", "gb"]),
        new("melonds", "melonDS (Nintendo DS)", "\"{rom}\"", "nds", ["melonDS.exe"], ["melonDS"], ["nds", "dsi"]),
        new("snes9x", "Snes9x (SNES)", "\"{rom}\"", "snes", ["snes9x-x64.exe", "snes9x.exe"], ["Snes9x", "snes9x"]),
        new("mesen", "Mesen (NES / SNES / GB)", "\"{rom}\"", "nes", ["Mesen.exe"], ["Mesen"], ["nes", "snes", "gb", "gbc", "gba", "mastersystem", "gamegear", "pcengine"]),
        new("rmg", "RMG / Project64 (N64)", "\"{rom}\"", "n64", ["RMG.exe", "Project64.exe"], ["RMG", "Project64"]),
        new("flycast", "Flycast (Dreamcast)", "\"{rom}\"", "dreamcast", ["flycast.exe"], ["Flycast"]),
        new("azahar", "Azahar / Citra (3DS)", "\"{rom}\"", "n3ds", ["azahar.exe", "citra-qt.exe"], ["Azahar", "Citra"]),
        new("ares", "ares (Multi-sistema)", "\"{rom}\"", "", ["ares.exe"], ["ares"],
            ["nes", "snes", "n64", "gb", "gbc", "gba", "megadrive", "mastersystem", "gamegear", "pcengine", "segacd"]),
        new("custom", "Emulador personalizado", "\"{rom}\"", "", [], [])
    ];

    public static EmulatorPresetDefinition? MatchPresetByExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        var fileName = Path.GetFileName(executablePath.Trim());
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        return Presets.FirstOrDefault(p =>
            p.ExecutableNames.Any(exe => string.Equals(exe, fileName, StringComparison.OrdinalIgnoreCase)));
    }

    public static EmulatorProfile? FindBestEmulatorForSystem(
        IReadOnlyList<EmulatorProfile> profiles,
        string? systemKey,
        long? explicitProfileId = null)
    {
        if (explicitProfileId is { } id)
        {
            var exact = profiles.FirstOrDefault(e => e.Id == id);
            if (exact is not null) return exact;
        }

        var enabled = profiles.Where(e => e.IsEnabled).ToArray();
        if (enabled.Length == 0) return null;

        if (!string.IsNullOrWhiteSpace(systemKey))
        {
            var direct = enabled.FirstOrDefault(e => string.Equals(e.SystemKey, systemKey, StringComparison.OrdinalIgnoreCase));
            if (direct is not null) return direct;

            var byPreset = enabled.FirstOrDefault(e =>
            {
                var preset = Presets.FirstOrDefault(p => string.Equals(p.PresetKey, e.PresetKey, StringComparison.OrdinalIgnoreCase))
                    ?? MatchPresetByExecutable(e.ExecutablePath);
                return preset?.SupportsSystem(systemKey) == true;
            });
            if (byPreset is not null) return byPreset;
        }

        return enabled.FirstOrDefault(e => string.IsNullOrWhiteSpace(e.SystemKey))
            ?? enabled.FirstOrDefault();
    }

    public IReadOnlyList<EmulatorProfile> DetectInstalledEmulators(IEnumerable<string>? extraSearchRoots = null)
    {
        var roots = (extraSearchRoots ?? []).Concat(GetDefaultSearchRoots())
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var detected = new List<EmulatorProfile>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var preset in Presets)
        {
            if (preset.ExecutableNames.Count == 0) continue;
            var executable = FindExecutable(roots, preset);
            if (executable is null) continue;

            if (preset.PresetKey == "retroarch")
            {
                AddRetroArchProfiles(executable, detected, seenKeys);
            }
            else
            {
                var key = $"{preset.PresetKey}|{executable}";
                if (!seenKeys.Add(key)) continue;
                detected.Add(new EmulatorProfile(
                    0,
                    preset.DisplayName,
                    preset.PresetKey,
                    executable,
                    preset.DefaultArgumentsTemplate,
                    Path.GetDirectoryName(executable) ?? "",
                    "",
                    preset.DefaultSystemKey,
                    IsAutoDetected: true,
                    IsEnabled: true,
                    DateTimeOffset.UtcNow));
            }
        }

        return detected;
    }

    public static IReadOnlyList<EmulatorProfile> DetectRetroArchCoreProfiles(string retroArchExePath)
    {
        var list = new List<EmulatorProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddRetroArchProfiles(retroArchExePath, list, seen);
        return list;
    }

    private static void AddRetroArchProfiles(string retroArchExe, List<EmulatorProfile> output, HashSet<string> seen)
    {
        var dir = Path.GetDirectoryName(retroArchExe) ?? "";
        var coreDirs = ResolveRetroArchCoreDirectories(dir);
        var coreFiles = new List<string>();
        foreach (var coreDir in coreDirs)
        {
            if (!Directory.Exists(coreDir)) continue;
            try
            {
                foreach (var dll in Directory.EnumerateFiles(coreDir, "*_libretro.dll", SearchOption.TopDirectoryOnly))
                    coreFiles.Add(dll);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }

        var matchedAnyCore = false;
        foreach (var system in EmulationSystemCatalog.All)
        {
            string? bestCore = null;
            foreach (var prefix in system.RetroArchCorePrefixes)
            {
                bestCore = coreFiles.FirstOrDefault(path =>
                    Path.GetFileName(path).StartsWith(prefix + "_libretro", StringComparison.OrdinalIgnoreCase));
                if (bestCore is not null) break;
            }
            if (bestCore is null) continue;

            var key = $"retroarch|{system.Key}|{bestCore}";
            if (!seen.Add(key)) continue;
            matchedAnyCore = true;
            var coreName = Path.GetFileNameWithoutExtension(bestCore).Replace("_libretro", "", StringComparison.OrdinalIgnoreCase);
            output.Add(new EmulatorProfile(
                0,
                $"RetroArch · {system.ShortName} ({coreName})",
                "retroarch",
                retroArchExe,
                $"-L \"{bestCore}\" \"{{rom}}\"",
                dir,
                bestCore,
                system.Key,
                IsAutoDetected: true,
                IsEnabled: true,
                DateTimeOffset.UtcNow));
        }

        if (!matchedAnyCore && seen.Add($"retroarch|{retroArchExe}"))
        {
            output.Add(new EmulatorProfile(
                0,
                "RetroArch",
                "retroarch",
                retroArchExe,
                "\"{rom}\"",
                dir,
                "",
                "",
                IsAutoDetected: true,
                IsEnabled: true,
                DateTimeOffset.UtcNow));
        }
    }

    private static List<string> ResolveRetroArchCoreDirectories(string retroArchDir)
    {
        var dirs = new List<string>();
        var cfgPath = Path.Combine(retroArchDir, "retroarch.cfg");
        if (File.Exists(cfgPath))
        {
            try
            {
                foreach (var line in File.ReadLines(cfgPath))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith("libretro_directory", StringComparison.OrdinalIgnoreCase)) continue;
                    var eq = trimmed.IndexOf('=');
                    if (eq < 0) continue;
                    var raw = trimmed[(eq + 1)..].Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(raw) || raw.Equals("default", StringComparison.OrdinalIgnoreCase)) continue;
                    var resolved = raw.StartsWith(":\\", StringComparison.Ordinal) || raw.StartsWith(":/", StringComparison.Ordinal)
                        ? Path.Combine(retroArchDir, raw[2..].Replace('/', '\\'))
                        : raw;
                    if (Directory.Exists(resolved)) dirs.Add(resolved);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        var defaultCores = Path.Combine(retroArchDir, "cores");
        if (Directory.Exists(defaultCores) && !dirs.Contains(defaultCores, StringComparer.OrdinalIgnoreCase))
            dirs.Add(defaultCores);
        return dirs;
    }

    private static string? FindExecutable(IReadOnlyList<string> roots, EmulatorPresetDefinition preset)
    {
        foreach (var root in roots)
        {
            foreach (var exe in preset.ExecutableNames)
            {
                var direct = Path.Combine(root, exe);
                if (File.Exists(direct)) return direct;
            }
            foreach (var folder in preset.KnownFolderNames)
            {
                var sub = Path.Combine(root, folder);
                if (!Directory.Exists(sub)) continue;
                foreach (var exe in preset.ExecutableNames)
                {
                    var nested = Path.Combine(sub, exe);
                    if (File.Exists(nested)) return nested;
                }
            }
        }
        return FindFromUninstallRegistry(preset);
    }

    private static string? FindFromUninstallRegistry(EmulatorPresetDefinition preset)
    {
        var hives = new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine };
        var subKeys = new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };
        foreach (var hive in hives)
        {
            foreach (var subKeyPath in subKeys)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using var uninstall = baseKey.OpenSubKey(subKeyPath);
                    if (uninstall is null) continue;
                    foreach (var name in uninstall.GetSubKeyNames())
                    {
                        using var appKey = uninstall.OpenSubKey(name);
                        var displayName = appKey?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName)) continue;
                        if (!preset.KnownFolderNames.Any(k => displayName.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;

                        var installLocation = appKey?.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
                        {
                            foreach (var exe in preset.ExecutableNames)
                            {
                                var candidate = Path.Combine(installLocation, exe);
                                if (File.Exists(candidate)) return candidate;
                            }
                        }

                        var displayIcon = appKey?.GetValue("DisplayIcon") as string;
                        if (!string.IsNullOrWhiteSpace(displayIcon))
                        {
                            var iconPath = displayIcon.Split(',')[0].Trim().Trim('"');
                            if (File.Exists(iconPath) && preset.ExecutableNames.Any(exe =>
                                    Path.GetFileName(iconPath).Equals(exe, StringComparison.OrdinalIgnoreCase)))
                                return iconPath;
                        }
                    }
                }
                catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
            }
        }
        return null;
    }

    internal static IReadOnlyList<string> GetDefaultSearchRoots()
    {
        var roots = new List<string>();
        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && !roots.Contains(path, StringComparer.OrdinalIgnoreCase))
                roots.Add(path);
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Add(Path.Combine(userProfile, "Emulators"));
            Add(Path.Combine(userProfile, "Games", "Emulators"));
        }
        Add(@"C:\");
        Add(@"C:\Emulators");
        Add(@"C:\Program Files (x86)\Steam\steamapps\common");
        return roots;
    }
}
