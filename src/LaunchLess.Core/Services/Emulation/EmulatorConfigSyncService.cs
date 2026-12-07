using LaunchLess.Desktop.Models.Emulation;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record EmulatorConfigSyncOptions(
    string? RetroAchievementsUsername = null,
    string? RetroAchievementsToken = null,
    bool? RetroAchievementsHardcore = null,
    bool? EnableFullscreen = null,
    string? AspectRatioMode = null, // "4:3", "16:9", "core"
    string? UnifiedSavesDirectory = null,
    bool? EnableRetroArchLocalhostUdp = null,
    int RetroArchUdpPort = 55355,
    bool? EnableCleanExitHotkey = null);

/// <summary>
/// Non-destructive, opt-in configuration synchronizer for RetroArch, DuckStation, PCSX2, Dolphin, and PPSSPP.
/// Always produces a diff preview before writing and creates an atomic .bak backup that can be restored in one click.
/// </summary>
public sealed class EmulatorConfigSyncService
{
    public static string? ResolveConfigFilePath(EmulatorProfile profile)
    {
        var exeDir = Path.GetDirectoryName(profile.ExecutablePath) ?? "";
        var key = (profile.PresetKey ?? "").ToLowerInvariant();
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string? FirstExisting(params string[] candidates) => candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));

        if (key == "retroarch" || Path.GetFileNameWithoutExtension(profile.ExecutablePath).Equals("retroarch", StringComparison.OrdinalIgnoreCase))
        {
            var portable = Path.Combine(exeDir, "retroarch.cfg");
            if (File.Exists(portable)) return portable;
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                var found = FirstExisting(
                    Path.Combine(home, ".config", "retroarch", "retroarch.cfg"),
                    Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "retroarch.cfg"));
                return found ?? Path.Combine(home, ".config", "retroarch", "retroarch.cfg");
            }
            if (!string.IsNullOrWhiteSpace(appData))
            {
                var roaming = Path.Combine(appData, "RetroArch", "retroarch.cfg");
                if (File.Exists(roaming)) return roaming;
            }
            return string.IsNullOrWhiteSpace(exeDir) ? null : portable;
        }

        if (key == "duckstation")
        {
            var portable = Path.Combine(exeDir, "settings.ini");
            if (File.Exists(portable)) return portable;
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                var found = FirstExisting(
                    Path.Combine(home, ".local", "share", "duckstation", "settings.ini"),
                    Path.Combine(home, ".config", "duckstation", "settings.ini"),
                    Path.Combine(home, ".var", "app", "org.duckstation.DuckStation", "config", "duckstation", "settings.ini"));
                return found ?? Path.Combine(home, ".local", "share", "duckstation", "settings.ini");
            }
            return string.IsNullOrWhiteSpace(docs) ? portable : Path.Combine(docs, "DuckStation", "settings.ini");
        }

        if (key == "pcsx2")
        {
            var portable = Path.Combine(exeDir, "inis", "PCSX2.ini");
            if (File.Exists(portable)) return portable;
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                var found = FirstExisting(
                    Path.Combine(home, ".config", "PCSX2", "inis", "PCSX2.ini"),
                    Path.Combine(home, ".var", "app", "net.pcsx2.PCSX2", "config", "PCSX2", "inis", "PCSX2.ini"));
                return found ?? Path.Combine(home, ".config", "PCSX2", "inis", "PCSX2.ini");
            }
            return string.IsNullOrWhiteSpace(docs) ? portable : Path.Combine(docs, "PCSX2", "inis", "PCSX2.ini");
        }

        if (key == "dolphin")
        {
            var portable = Path.Combine(exeDir, "User", "Config", "RetroAchievements.ini");
            if (File.Exists(portable)) return portable;
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                var found = FirstExisting(
                    Path.Combine(home, ".config", "dolphin-emu", "RetroAchievements.ini"),
                    Path.Combine(home, ".var", "app", "org.DolphinEmu.dolphin-emu", "config", "dolphin-emu", "RetroAchievements.ini"));
                return found ?? Path.Combine(home, ".config", "dolphin-emu", "RetroAchievements.ini");
            }
            return string.IsNullOrWhiteSpace(docs) ? portable : Path.Combine(docs, "Dolphin Emulator", "Config", "RetroAchievements.ini");
        }

        if (key == "ppsspp")
        {
            var portable = Path.Combine(exeDir, "memstick", "PSP", "SYSTEM", "ppsspp.ini");
            if (File.Exists(portable)) return portable;
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(home))
            {
                var found = FirstExisting(
                    Path.Combine(home, ".config", "ppsspp", "PSP", "SYSTEM", "ppsspp.ini"),
                    Path.Combine(home, ".var", "app", "org.ppsspp.PPSSPP", "config", "ppsspp", "PSP", "SYSTEM", "ppsspp.ini"));
                return found ?? Path.Combine(home, ".config", "ppsspp", "PSP", "SYSTEM", "ppsspp.ini");
            }
            return string.IsNullOrWhiteSpace(docs) ? portable : Path.Combine(docs, "PPSSPP", "PSP", "SYSTEM", "ppsspp.ini");
        }

        return null;
    }

    public static EmulatorConfigDiffPreview? BuildPreview(EmulatorProfile profile, EmulatorConfigSyncOptions options)
    {
        var configPath = ResolveConfigFilePath(profile);
        if (string.IsNullOrWhiteSpace(configPath)) return null;

        var key = (profile.PresetKey ?? "").ToLowerInvariant();
        var isRetroArch = key == "retroarch"
            || Path.GetFileNameWithoutExtension(profile.ExecutablePath).Equals("retroarch", StringComparison.OrdinalIgnoreCase);

        var desired = isRetroArch
            ? BuildRetroArchDesiredSettings(options)
            : BuildIniDesiredSettings(key, options);

        if (desired.Count == 0) return null;

        var exists = File.Exists(configPath);
        var existing = exists ? File.ReadAllBytes(configPath) : null;
        var existingLines = ReadConfigLines(existing);
        var changes = new List<EmulatorConfigDiffItem>();

        foreach (var (section, k, v, isSecret) in desired)
        {
            var current = isRetroArch
                ? ReadRetroArchCfgValue(existingLines, k)
                : ReadIniValue(existingLines, section, k);
            if (string.Equals(current, v, StringComparison.Ordinal)) continue;
            changes.Add(new EmulatorConfigDiffItem(configPath, section, k, current, v, isSecret));
        }

        return new EmulatorConfigDiffPreview(
            profile.Name,
            configPath,
            configPath + ".launchless.bak",
            changes,
            exists) { FileFingerprint = existing is null ? null : Convert.ToHexString(SHA256.HashData(existing)) };
    }

    public static async Task<bool> ApplyPreviewAsync(EmulatorConfigDiffPreview preview, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Changes.Count == 0) return false;

        var dir = Path.GetDirectoryName(preview.TargetFilePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var isRetroArch = preview.TargetFilePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase);
        var original = File.Exists(preview.TargetFilePath)
            ? await File.ReadAllBytesAsync(preview.TargetFilePath, ct).ConfigureAwait(false) : null;
        var originalHash = original is null ? null : Convert.ToHexString(SHA256.HashData(original));
        if (preview.FileExists != (original is not null) || preview.FileFingerprint != originalHash)
            throw new InvalidOperationException("La configuración cambió desde la vista previa. Vuelve a revisar los ajustes.");
        var lines = ReadConfigLines(original).ToList();

        if (isRetroArch)
        {
            foreach (var change in preview.Changes)
                UpsertRetroArchCfgLine(lines, change.Key, change.NewValue);
        }
        else
        {
            foreach (var change in preview.Changes)
                UpsertIniLine(lines, change.Section, change.Key, change.NewValue);
        }

        var tempFile = preview.TargetFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(tempFile, lines, new UTF8Encoding(false), ct).ConfigureAwait(false);
            if (original is not null)
            {
                var latest = await File.ReadAllBytesAsync(preview.TargetFilePath, ct).ConfigureAwait(false);
                if (!latest.AsSpan().SequenceEqual(original))
                    throw new InvalidOperationException("La configuración cambió desde la vista previa. Vuelve a revisar los ajustes.");
                File.Replace(tempFile, preview.TargetFilePath, preview.BackupFilePath);
            }
            else
                File.Move(tempFile, preview.TargetFilePath);
        }
        finally { File.Delete(tempFile); }
        return true;
    }

    private static string[] ReadConfigLines(byte[]? bytes)
    {
        if (bytes is null) return [];
        using var reader = new StreamReader(new MemoryStream(bytes));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines.ToArray();
    }

    public static bool RestoreBackup(string targetFilePath)
    {
        var backup = targetFilePath + ".launchless.bak";
        if (!File.Exists(backup)) return false;
        File.Copy(backup, targetFilePath, overwrite: true);
        return true;
    }

    private static List<(string Section, string Key, string Value, bool IsSecret)> BuildRetroArchDesiredSettings(EmulatorConfigSyncOptions opt)
    {
        var list = new List<(string, string, string, bool)>();
        if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsUsername))
        {
            list.Add(("", "cheevos_enable", "true", false));
            list.Add(("", "cheevos_username", opt.RetroAchievementsUsername.Trim(), false));
        }
        if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsToken))
        {
            list.Add(("", "cheevos_token", opt.RetroAchievementsToken.Trim(), true));
        }
        if (opt.RetroAchievementsHardcore is { } hc)
        {
            list.Add(("", "cheevos_hardcore_mode_enable", hc ? "true" : "false", false));
        }
        if (opt.EnableFullscreen is { } fs)
        {
            list.Add(("", "video_fullscreen", fs ? "true" : "false", false));
            list.Add(("", "video_windowed_fullscreen", "true", false));
        }
        if (!string.IsNullOrWhiteSpace(opt.AspectRatioMode))
        {
            var index = opt.AspectRatioMode switch
            {
                "4:3" => "0",
                "16:9" => "1",
                _ => "22" // Core provided
            };
            list.Add(("", "aspect_ratio_index", index, false));
        }
        if (!string.IsNullOrWhiteSpace(opt.UnifiedSavesDirectory))
        {
            list.Add(("", "savefile_directory", opt.UnifiedSavesDirectory.Trim(), false));
        }
        if (opt.EnableRetroArchLocalhostUdp is { } udp)
        {
            list.Add(("", "network_cmd_enable", udp ? "true" : "false", false));
            list.Add(("", "network_cmd_port", Math.Clamp(opt.RetroArchUdpPort, 1024, 65535).ToString(), false));
        }
        if (opt.EnableCleanExitHotkey == true)
        {
            list.Add(("", "input_exit_emulator", "escape", false));
            list.Add(("", "input_quit_gamepad_combo", "4", false)); // Start + Select
            list.Add(("", "quit_press_twice", "false", false));
        }
        return list;
    }

    private static List<(string Section, string Key, string Value, bool IsSecret)> BuildIniDesiredSettings(string presetKey, EmulatorConfigSyncOptions opt)
    {
        var list = new List<(string, string, string, bool)>();
        if (presetKey is "duckstation" or "pcsx2")
        {
            if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsUsername))
            {
                list.Add(("Cheevos", "Enabled", "true", false));
                list.Add(("Cheevos", "Username", opt.RetroAchievementsUsername.Trim(), false));
            }
            if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsToken))
                list.Add(("Cheevos", "Token", opt.RetroAchievementsToken.Trim(), true));
            if (opt.RetroAchievementsHardcore is { } hc)
                list.Add(("Cheevos", "ChallengeMode", hc ? "true" : "false", false));
            if (opt.EnableFullscreen is { } fs)
                list.Add(("Main", "StartFullscreen", fs ? "true" : "false", false));
            if (!string.IsNullOrWhiteSpace(opt.AspectRatioMode) && opt.AspectRatioMode is "4:3" or "16:9")
                list.Add((presetKey == "duckstation" ? "Display" : "EmuCore/GS", "AspectRatio", opt.AspectRatioMode, false));
            if (!string.IsNullOrWhiteSpace(opt.UnifiedSavesDirectory))
                list.Add((presetKey == "duckstation" ? "MemoryCards" : "Folders", presetKey == "duckstation" ? "Directory" : "MemoryCards", opt.UnifiedSavesDirectory.Trim(), false));
            if (opt.EnableCleanExitHotkey == true)
                list.Add(("Main", presetKey == "duckstation" ? "ConfirmPowerOff" : "ConfirmShutdown", "false", false));
        }
        else if (presetKey == "dolphin")
        {
            if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsUsername))
            {
                list.Add(("Achievements", "Enabled", "True", false));
                list.Add(("Achievements", "Username", opt.RetroAchievementsUsername.Trim(), false));
            }
            if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsToken))
                list.Add(("Achievements", "ApiToken", opt.RetroAchievementsToken.Trim(), true));
            if (opt.RetroAchievementsHardcore is { } hc)
                list.Add(("Achievements", "HardcoreEnabled", hc ? "True" : "False", false));
            if (!string.IsNullOrWhiteSpace(opt.UnifiedSavesDirectory))
                list.Add(("General", "GCPath", opt.UnifiedSavesDirectory.Trim(), false));
            if (opt.EnableCleanExitHotkey == true)
                list.Add(("Interface", "ConfirmStop", "False", false));
        }
        else if (presetKey == "ppsspp")
        {
            if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsUsername))
            {
                list.Add(("Achievements", "AchievementsEnable", "True", false));
                list.Add(("Achievements", "AchievementsUserName", opt.RetroAchievementsUsername.Trim(), false));
            }
            if (!string.IsNullOrWhiteSpace(opt.RetroAchievementsToken))
                list.Add(("Achievements", "AchievementsToken", opt.RetroAchievementsToken.Trim(), true));
            if (opt.RetroAchievementsHardcore is { } hc)
                list.Add(("Achievements", "AchievementsChallengeMode", hc ? "True" : "False", false));
            if (opt.EnableFullscreen is { } fs)
                list.Add(("Graphics", "FullScreen", fs ? "True" : "False", false));
            if (!string.IsNullOrWhiteSpace(opt.UnifiedSavesDirectory))
                list.Add(("General", "CurrentDirectory", opt.UnifiedSavesDirectory.Trim(), false));
            if (opt.EnableCleanExitHotkey == true)
                list.Add(("General", "PauseOnLostFocus", "False", false));
        }
        return list;
    }

    public static string? ReadRetroArchCfgValue(string[] lines, string key)
    {
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#') || !trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase)) continue;
            var eq = trimmed.IndexOf('=');
            if (eq < 0) continue;
            var k = trimmed[..eq].Trim();
            if (!k.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            return trimmed[(eq + 1)..].Trim().Trim('"');
        }
        return null;
    }

    private static void UpsertRetroArchCfgLine(List<string> lines, string key, string value)
    {
        var formatted = $"{key} = \"{value}\"";
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('#')) continue;
            var eq = trimmed.IndexOf('=');
            if (eq < 0) continue;
            if (trimmed[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = formatted;
                return;
            }
        }
        lines.Add(formatted);
    }

    private static string? ReadIniValue(string[] lines, string section, string key)
    {
        string currentSection = "";
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';')) continue;
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                currentSection = trimmed[1..^1].Trim();
                continue;
            }
            if (!currentSection.Equals(section, StringComparison.OrdinalIgnoreCase)) continue;
            var eq = trimmed.IndexOf('=');
            if (eq < 0) continue;
            if (trimmed[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return trimmed[(eq + 1)..].Trim();
        }
        return null;
    }

    private static void UpsertIniLine(List<string> lines, string section, string key, string value)
    {
        var formatted = $"{key} = {value}";
        int sectionStart = -1;
        int sectionEnd = lines.Count;
        string currentSection = "";

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (sectionStart >= 0 && sectionEnd == lines.Count) sectionEnd = i;
                currentSection = trimmed[1..^1].Trim();
                if (currentSection.Equals(section, StringComparison.OrdinalIgnoreCase))
                    sectionStart = i;
                continue;
            }
            if (sectionStart >= 0 && sectionEnd == lines.Count && !trimmed.StartsWith('#') && !trimmed.StartsWith(';'))
            {
                var eq = trimmed.IndexOf('=');
                if (eq > 0 && trimmed[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = formatted;
                    return;
                }
            }
        }

        if (sectionStart >= 0)
        {
            lines.Insert(sectionEnd, formatted);
        }
        else
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1])) lines.Add("");
            lines.Add($"[{section}]");
            lines.Add(formatted);
        }
    }
}
