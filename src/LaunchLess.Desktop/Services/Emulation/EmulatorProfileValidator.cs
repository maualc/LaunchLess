using LaunchLess.Desktop.Models.Emulation;
using System.IO;

namespace LaunchLess.Desktop.Services.Emulation;

public enum EmulatorValidationSeverity
{
    Ok = 0,
    Warning = 1,
    Error = 2
}

public sealed record EmulatorValidationIssue(EmulatorValidationSeverity Severity, string Code, string Message);

public sealed record EmulatorValidationReport(
    EmulatorProfile Profile,
    bool IsReady,
    IReadOnlyList<EmulatorValidationIssue> Issues,
    string DryRunCommandPreview);

/// <summary>Validates local emulator executables, RetroArch cores, and argument templates without launching anything.</summary>
public static class EmulatorProfileValidator
{
    public static EmulatorValidationReport Validate(EmulatorProfile profile, string? sampleRomPath = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var issues = new List<EmulatorValidationIssue>();

        var exe = profile.ExecutablePath?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(exe) || !Path.IsPathFullyQualified(exe) || !File.Exists(exe))
        {
            issues.Add(new EmulatorValidationIssue(
                EmulatorValidationSeverity.Error,
                "MissingExecutable",
                LocalizationService.FormatKey("EmulationValidationMissingExe", exe)));
        }

        var isRetroArch = string.Equals(profile.PresetKey, "retroarch", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileNameWithoutExtension(exe).Equals("retroarch", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(profile.RetroArchCorePath))
        {
            if (!File.Exists(profile.RetroArchCorePath.Trim()))
            {
                issues.Add(new EmulatorValidationIssue(
                    EmulatorValidationSeverity.Error,
                    "MissingCore",
                    LocalizationService.FormatKey("EmulationValidationMissingCore", profile.RetroArchCorePath)));
            }
        }
        else if (isRetroArch && (profile.ArgumentsTemplate?.Contains("-L", StringComparison.OrdinalIgnoreCase) != true
            || profile.ArgumentsTemplate.Contains("<core>", StringComparison.OrdinalIgnoreCase)
            || profile.ArgumentsTemplate.Contains("{core}", StringComparison.OrdinalIgnoreCase)))
        {
            issues.Add(new EmulatorValidationIssue(
                EmulatorValidationSeverity.Warning,
                "NoRetroArchCore",
                LocalizationService.TranslateKey("EmulationValidationNoCore")));
        }

        var template = string.IsNullOrWhiteSpace(profile.ArgumentsTemplate) ? "\"{rom}\"" : profile.ArgumentsTemplate.Trim();
        if (!template.Contains("{rom}", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new EmulatorValidationIssue(
                EmulatorValidationSeverity.Warning,
                "MissingRomPlaceholder",
                LocalizationService.TranslateKey("EmulationValidationMissingRomPlaceholder")));
        }

        var sampleRom = string.IsNullOrWhiteSpace(sampleRomPath) ? @"C:\ROMs\SampleGame.rom" : sampleRomPath;
        var expandedArgs = BuildDryRunArguments(template, profile.RetroArchCorePath, sampleRom);
        var preview = $"\"{exe}\" {expandedArgs}".Trim();

        var isReady = issues.All(i => i.Severity != EmulatorValidationSeverity.Error);
        return new EmulatorValidationReport(profile, isReady, issues, preview);
    }

    public static string BuildDryRunArguments(string? template, string? retroArchCorePath, string sampleRomPath)
    {
        var args = string.IsNullOrWhiteSpace(template) ? "\"{rom}\"" : template.Trim();
        if (!string.IsNullOrWhiteSpace(retroArchCorePath) && args.Contains("{core}", StringComparison.OrdinalIgnoreCase))
            args = args.Replace("{core}", retroArchCorePath.Trim(), StringComparison.OrdinalIgnoreCase);
        if (args.Contains("{rom}", StringComparison.OrdinalIgnoreCase))
            return args.Replace("{rom}", sampleRomPath, StringComparison.OrdinalIgnoreCase);
        return $"{args} \"{sampleRomPath}\"".Trim();
    }
}
