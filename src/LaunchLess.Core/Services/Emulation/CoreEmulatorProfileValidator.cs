using System.Text.RegularExpressions;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;

namespace LaunchLess.Core.Services.Emulation;

public enum EmulatorValidationSeverity
{
    Pass = 0,
    Warning = 1,
    Error = 2
}

public sealed record EmulatorValidationCheck(
    EmulatorValidationSeverity Severity,
    string Code,
    string Title,
    string Message);

public sealed record EmulatorValidationReport(
    EmulatorProfile Profile,
    string? RomFolderPath,
    bool IsReady,
    IReadOnlyList<EmulatorValidationCheck> Checks,
    string DryRunCommandPreview,
    string BiosSummary)
{
    public int PassCount => Checks.Count(c => c.Severity == EmulatorValidationSeverity.Pass);
    public int WarningCount => Checks.Count(c => c.Severity == EmulatorValidationSeverity.Warning);
    public int ErrorCount => Checks.Count(c => c.Severity == EmulatorValidationSeverity.Error);
    public bool HasWarnings => WarningCount > 0;

    public string StatusBadge => ErrorCount > 0
        ? $"Error ({ErrorCount} error{(ErrorCount == 1 ? "" : "s")}, {WarningCount} warning{(WarningCount == 1 ? "" : "s")})"
        : WarningCount > 0
            ? $"Warning ({PassCount} pass, {WarningCount} warning{(WarningCount == 1 ? "" : "s")})"
            : $"Pass ({PassCount} check{(PassCount == 1 ? "" : "s")} passed)";

    public string FormatMultilineSummary()
    {
        var lines = new List<string>
        {
            $"Profile: {Profile.Name} · {StatusBadge}",
            $"Dry-run: {DryRunCommandPreview}"
        };
        foreach (var check in Checks)
        {
            var tag = check.Severity switch
            {
                EmulatorValidationSeverity.Pass => "[PASS]",
                EmulatorValidationSeverity.Warning => "[WARN]",
                _ => "[ERROR]"
            };
            lines.Add($"  {tag} {check.Title}: {check.Message}");
        }
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>
/// Cross-platform dry-run emulator profile validator supporting Linux native binaries,
/// Flatpak (<c>flatpak run ...</c>), AppImages, RetroArch cores (<c>-L &lt;core&gt;.so</c>),
/// BIOS readiness, and ROM folder readability without launching any process.
/// </summary>
public static partial class CoreEmulatorProfileValidator
{
    private static readonly string[] FlatpakAppDirs =
    [
        "/var/lib/flatpak/app"
    ];

    public static EmulatorValidationReport Validate(
        EmulatorProfile profile,
        RomScanFolder? romFolder = null,
        string? sampleRomPath = null,
        bool checkBios = true)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var checks = new List<EmulatorValidationCheck>();
        var exe = profile.ExecutablePath?.Trim() ?? "";
        var template = string.IsNullOrWhiteSpace(profile.ArgumentsTemplate) ? "\"{rom}\"" : profile.ArgumentsTemplate.Trim();
        var effectiveSystemKey = !string.IsNullOrWhiteSpace(romFolder?.SystemKey)
            ? romFolder.SystemKey
            : profile.SystemKey;
        var sysDef = EmulationSystemCatalog.FindByKey(effectiveSystemKey);

        // 1. Executable / Flatpak / AppImage presence
        var flatpakAppId = ExtractFlatpakAppId(exe, template);
        var isFlatpak = flatpakAppId is not null || IsFlatpakExecutable(exe);
        ValidateExecutable(exe, isFlatpak, flatpakAppId, checks);

        // 2. Argument template ({rom} / {core}) validation
        ValidateArgumentsTemplate(template, profile.RetroArchCorePath, checks);

        // 3. RetroArch core (.so / .dll) existence
        var isRetroArch = IsRetroArchProfile(profile, exe, flatpakAppId, template);
        ValidateRetroArchCore(profile, isRetroArch, template, checks);

        // 4. BIOS readiness summary
        var biosSummary = checkBios
            ? ValidateBiosReadiness(profile, effectiveSystemKey, checks)
            : "BIOS check skipped.";

        // 5. ROM folder readability (if provided)
        var romFolderPath = romFolder?.FolderPath;
        if (romFolder is not null)
        {
            ValidateRomFolder(romFolder, checks);
        }

        // 6. Dry-run preview command line
        var sampleExt = sysDef?.Extensions.FirstOrDefault() ?? ".rom";
        var effectiveSampleRom = !string.IsNullOrWhiteSpace(sampleRomPath)
            ? sampleRomPath.Trim()
            : !string.IsNullOrWhiteSpace(romFolderPath)
                ? Path.Combine(romFolderPath, $"SampleGame{sampleExt}")
                : OperatingSystem.IsWindows()
                    ? $@"C:\ROMs\SampleGame{sampleExt}"
                    : $"/home/user/ROMs/{(string.IsNullOrWhiteSpace(effectiveSystemKey) ? "game" : effectiveSystemKey)}/SampleGame{sampleExt}";

        var expandedArgs = BuildDryRunArguments(template, profile.RetroArchCorePath, effectiveSampleRom);
        var renderedExe = string.IsNullOrWhiteSpace(exe)
            ? "<missing-executable>"
            : exe.Contains(' ') ? $"\"{exe}\"" : exe;
        var preview = $"{renderedExe} {expandedArgs}".Trim();

        var isReady = checks.All(c => c.Severity != EmulatorValidationSeverity.Error);
        return new EmulatorValidationReport(profile, romFolderPath, isReady, checks, preview, biosSummary);
    }

    public static string BuildDryRunArguments(string? template, string? retroArchCorePath, string sampleRomPath)
    {
        var args = string.IsNullOrWhiteSpace(template) ? "\"{rom}\"" : template.Trim();
        var core = string.IsNullOrWhiteSpace(retroArchCorePath)
            ? (OperatingSystem.IsWindows() ? @"C:\RetroArch\cores\core_libretro.dll" : "/usr/lib/libretro/core_libretro.so")
            : retroArchCorePath.Trim();

        if (args.Contains("{core}", StringComparison.OrdinalIgnoreCase))
            args = args.Replace("{core}", core, StringComparison.OrdinalIgnoreCase);
        if (args.Contains("<core>", StringComparison.OrdinalIgnoreCase))
            args = args.Replace("<core>", core, StringComparison.OrdinalIgnoreCase);

        var romName = Path.GetFileNameWithoutExtension(sampleRomPath) ?? "SampleGame";
        var romDir = Path.GetDirectoryName(sampleRomPath) ?? "";
        if (args.Contains("{romName}", StringComparison.OrdinalIgnoreCase))
            args = args.Replace("{romName}", romName, StringComparison.OrdinalIgnoreCase);
        if (args.Contains("{romDir}", StringComparison.OrdinalIgnoreCase))
            args = args.Replace("{romDir}", romDir, StringComparison.OrdinalIgnoreCase);

        if (args.Contains("{rom}", StringComparison.OrdinalIgnoreCase))
            return args.Replace("{rom}", sampleRomPath, StringComparison.OrdinalIgnoreCase);

        return $"{args} \"{sampleRomPath}\"".Trim();
    }

    private static void ValidateExecutable(
        string exe,
        bool isFlatpak,
        string? flatpakAppId,
        List<EmulatorValidationCheck> checks)
    {
        if (string.IsNullOrWhiteSpace(exe))
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Error,
                "MissingExecutable",
                "Executable",
                "Executable path is empty."));
            return;
        }

        var resolvedExe = ResolveExecutablePath(exe);
        if (resolvedExe is null)
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Error,
                "MissingExecutable",
                isFlatpak ? "Flatpak runtime" : "Executable",
                $"Executable not found: '{exe}'."));
            return;
        }

        if (isFlatpak)
        {
            if (string.IsNullOrWhiteSpace(flatpakAppId))
            {
                checks.Add(new EmulatorValidationCheck(
                    EmulatorValidationSeverity.Warning,
                    "MissingFlatpakAppId",
                    "Flatpak app",
                    $"Flatpak binary found at '{resolvedExe}', but no Flatpak application ID was detected in arguments."));
                return;
            }

            if (OperatingSystem.IsLinux())
            {
                var appInstalled = IsFlatpakAppInstalledOnLinux(flatpakAppId);
                if (appInstalled)
                {
                    checks.Add(new EmulatorValidationCheck(
                        EmulatorValidationSeverity.Pass,
                        "FlatpakAppReady",
                        "Flatpak app",
                        $"Flatpak '{flatpakAppId}' is installed ({resolvedExe})."));
                }
                else
                {
                    checks.Add(new EmulatorValidationCheck(
                        EmulatorValidationSeverity.Warning,
                        "FlatpakAppNotVerified",
                        "Flatpak app",
                        $"Flatpak runtime found ({resolvedExe}), but '{flatpakAppId}' was not found in standard Flatpak app directories."));
                }
            }
            else
            {
                checks.Add(new EmulatorValidationCheck(
                    EmulatorValidationSeverity.Pass,
                    "FlatpakRuntimeFound",
                    "Flatpak app",
                    $"Flatpak invocation configured for '{flatpakAppId}' ({resolvedExe})."));
            }
            return;
        }

        var isAppImage = resolvedExe.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase);
        if (OperatingSystem.IsLinux() && !FileSystemPaths.HasExecuteBits(resolvedExe))
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Warning,
                "ExecutableNotChmodX",
                isAppImage ? "AppImage permissions" : "Executable permissions",
                $"File exists at '{resolvedExe}', but does not have execute (+x) permission. Run: chmod +x \"{resolvedExe}\""));
            return;
        }

        checks.Add(new EmulatorValidationCheck(
            EmulatorValidationSeverity.Pass,
            isAppImage ? "AppImageReady" : "ExecutableReady",
            isAppImage ? "AppImage" : "Executable",
            $"Found {(isAppImage ? "AppImage" : "executable")}: {resolvedExe}"));
    }

    private static void ValidateArgumentsTemplate(
        string template,
        string? corePath,
        List<EmulatorValidationCheck> checks)
    {
        var hasRom = template.Contains("{rom}", StringComparison.OrdinalIgnoreCase);
        if (!hasRom)
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Warning,
                "MissingRomPlaceholder",
                "Arguments template",
                "Arguments do not include {rom}; LaunchLess will append the ROM path at the end."));
        }
        else
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Pass,
                "RomPlaceholderPresent",
                "Arguments template",
                "Arguments template includes the {rom} placeholder."));
        }

        var hasCorePlaceholder = template.Contains("{core}", StringComparison.OrdinalIgnoreCase)
            || template.Contains("<core>", StringComparison.OrdinalIgnoreCase);
        if (hasCorePlaceholder && string.IsNullOrWhiteSpace(corePath))
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Error,
                "UnresolvedCorePlaceholder",
                "Core placeholder",
                "Arguments reference {core}/<core>, but no RetroArch core path is configured."));
        }
    }

    private static void ValidateRetroArchCore(
        EmulatorProfile profile,
        bool isRetroArch,
        string template,
        List<EmulatorValidationCheck> checks)
    {
        var explicitCore = profile.RetroArchCorePath?.Trim() ?? "";
        var embeddedCore = ExtractEmbeddedCorePath(template);
        var coreToCheck = !string.IsNullOrWhiteSpace(explicitCore) ? explicitCore : embeddedCore;

        if (!string.IsNullOrWhiteSpace(coreToCheck))
        {
            if (File.Exists(coreToCheck))
            {
                var ext = Path.GetExtension(coreToCheck);
                var validLib = ext.Equals(".so", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase);
                checks.Add(new EmulatorValidationCheck(
                    validLib ? EmulatorValidationSeverity.Pass : EmulatorValidationSeverity.Warning,
                    validLib ? "RetroArchCoreReady" : "RetroArchCoreUnusualExt",
                    "RetroArch core",
                    validLib
                        ? $"Core library exists: {Path.GetFileName(coreToCheck)}"
                        : $"Core file exists ({coreToCheck}), but has an unexpected extension '{ext}'."));
            }
            else
            {
                checks.Add(new EmulatorValidationCheck(
                    EmulatorValidationSeverity.Error,
                    "MissingCore",
                    "RetroArch core",
                    $"RetroArch core file not found: '{coreToCheck}'."));
            }
        }
        else if (isRetroArch)
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Warning,
                "NoRetroArchCore",
                "RetroArch core",
                "No RetroArch core (.so) is assigned. Configure a core path or -L argument before launching."));
        }
    }

    private static string ValidateBiosReadiness(
        EmulatorProfile profile,
        string? systemKey,
        List<EmulatorValidationCheck> checks)
    {
        if (string.IsNullOrWhiteSpace(systemKey))
        {
            const string msg = "Multi-system profile: BIOS checked per system.";
            checks.Add(new EmulatorValidationCheck(EmulatorValidationSeverity.Pass, "BiosMultiSystem", "BIOS readiness", msg));
            return msg;
        }

        var requirements = BiosVerificationService.KnownRequirements
            .Where(r => r.SystemKey.Equals(systemKey, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (requirements.Length == 0)
        {
            var msg = $"No BIOS required for {systemKey.ToUpperInvariant()}.";
            checks.Add(new EmulatorValidationCheck(EmulatorValidationSeverity.Pass, "BiosNotRequired", "BIOS readiness", msg));
            return msg;
        }

        try
        {
            var verifier = new BiosVerificationService();
            var results = verifier.VerifySystem(systemKey, [profile]);
            var requiredResults = results.Where(r => !r.Requirement.IsOptional).ToArray();
            var verifiedRequired = requiredResults.Count(r => r.Status == BiosVerificationStatus.Verified);
            var mismatched = requiredResults.Where(r => r.Status == BiosVerificationStatus.HashMismatch).ToArray();
            var missing = requiredResults.Where(r => r.Status == BiosVerificationStatus.Missing).ToArray();

            if (requiredResults.Length == 0)
            {
                var verifiedAny = results.Count(r => r.Status == BiosVerificationStatus.Verified);
                var msg = verifiedAny > 0
                    ? $"Optional BIOS verified ({verifiedAny}/{results.Count})."
                    : "Only optional BIOS files apply to this system.";
                checks.Add(new EmulatorValidationCheck(EmulatorValidationSeverity.Pass, "BiosOptionalOnly", "BIOS readiness", msg));
                return msg;
            }

            if (missing.Length == 0 && mismatched.Length == 0)
            {
                var msg = $"All {verifiedRequired} required BIOS file(s) verified.";
                checks.Add(new EmulatorValidationCheck(EmulatorValidationSeverity.Pass, "BiosVerified", "BIOS readiness", msg));
                return msg;
            }

            var detailParts = new List<string>();
            if (missing.Length > 0)
                detailParts.Add($"missing: {string.Join(", ", missing.Select(m => m.Requirement.FileName))}");
            if (mismatched.Length > 0)
                detailParts.Add($"hash mismatch: {string.Join(", ", mismatched.Select(m => m.Requirement.FileName))}");

            var warnMsg = $"BIOS incomplete for {systemKey.ToUpperInvariant()} ({verifiedRequired}/{requiredResults.Length} verified; {string.Join("; ", detailParts)}).";
            checks.Add(new EmulatorValidationCheck(EmulatorValidationSeverity.Warning, "BiosIncomplete", "BIOS readiness", warnMsg));
            return warnMsg;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var errMsg = $"Could not inspect BIOS directories: {ex.Message}";
            checks.Add(new EmulatorValidationCheck(EmulatorValidationSeverity.Warning, "BiosCheckError", "BIOS readiness", errMsg));
            return errMsg;
        }
    }

    private static void ValidateRomFolder(RomScanFolder folder, List<EmulatorValidationCheck> checks)
    {
        if (string.IsNullOrWhiteSpace(folder.FolderPath) || !Directory.Exists(folder.FolderPath))
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Error,
                "RomFolderMissing",
                "ROM folder",
                $"ROM folder does not exist: '{folder.FolderPath}'."));
            return;
        }

        try
        {
            var allowed = EmulationSystemCatalog.ResolveExtensions(folder);
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = folder.IncludeSubfolders,
                IgnoreInaccessible = true
            };
            var matchingCount = 0;
            var totalCount = 0;
            foreach (var file in Directory.EnumerateFiles(folder.FolderPath, "*", options))
            {
                totalCount++;
                if (allowed.Contains(Path.GetExtension(file)))
                {
                    matchingCount++;
                    if (matchingCount >= 500) break;
                }
                if (totalCount >= 5000) break;
            }

            if (matchingCount > 0)
            {
                var suffix = matchingCount >= 500 ? "500+" : matchingCount.ToString();
                checks.Add(new EmulatorValidationCheck(
                    EmulatorValidationSeverity.Pass,
                    "RomFolderReady",
                    "ROM folder",
                    $"Readable ({suffix} matching ROM file(s) in '{folder.FolderPath}')."));
            }
            else
            {
                checks.Add(new EmulatorValidationCheck(
                    EmulatorValidationSeverity.Warning,
                    "RomFolderEmpty",
                    "ROM folder",
                    $"Folder is readable, but no matching ROM files were found in '{folder.FolderPath}'."));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            checks.Add(new EmulatorValidationCheck(
                EmulatorValidationSeverity.Error,
                "RomFolderUnreadable",
                "ROM folder",
                $"Cannot read ROM folder '{folder.FolderPath}': {ex.Message}"));
        }
    }

    private static bool IsFlatpakExecutable(string exe)
    {
        var name = Path.GetFileName(exe);
        return name.Equals("flatpak", StringComparison.OrdinalIgnoreCase)
            || name.Equals("flatpak-spawn", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractFlatpakAppId(string exe, string template)
    {
        if (!IsFlatpakExecutable(exe) && !template.Contains("flatpak", StringComparison.OrdinalIgnoreCase))
            return null;

        var match = FlatpakAppIdRegex().Match(template);
        return match.Success ? match.Groups["appId"].Value : null;
    }

    private static bool IsFlatpakAppInstalledOnLinux(string appId)
    {
        foreach (var root in FlatpakAppDirs)
        {
            if (Directory.Exists(Path.Combine(root, appId))) return true;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var userDir = Path.Combine(home, ".local", "share", "flatpak", "app", appId);
            if (Directory.Exists(userDir)) return true;
        }
        return false;
    }

    private static bool IsRetroArchProfile(EmulatorProfile profile, string exe, string? flatpakAppId, string template) =>
        string.Equals(profile.PresetKey, "retroarch", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileNameWithoutExtension(exe).Contains("retroarch", StringComparison.OrdinalIgnoreCase)
        || string.Equals(flatpakAppId, "org.libretro.RetroArch", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(profile.RetroArchCorePath)
        || template.Contains("-L ", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractEmbeddedCorePath(string template)
    {
        var match = CoreFlagRegex().Match(template);
        if (!match.Success) return null;
        var candidate = match.Groups["path"].Value.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(candidate)
            || candidate.Contains("{core}", StringComparison.OrdinalIgnoreCase)
            || candidate.Contains("<core>", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return candidate;
    }

    private static string? ResolveExecutablePath(string exe)
    {
        if (Path.IsPathFullyQualified(exe))
            return File.Exists(exe) ? exe : null;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in pathEnv.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(dir, exe);
            if (File.Exists(candidate)) return candidate;
            if (OperatingSystem.IsWindows() && !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var exeCandidate = candidate + ".exe";
                if (File.Exists(exeCandidate)) return exeCandidate;
            }
        }
        return null;
    }

    [GeneratedRegex(@"\brun\b(?:[ \t]+--[^\s]+)*[ \t]+(?<appId>[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+){2,})", RegexOptions.IgnoreCase)]
    private static partial Regex FlatpakAppIdRegex();

    [GeneratedRegex(@"(?:^|\s)-L\s+(?<path>""[^""]+""|[^\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CoreFlagRegex();
}
