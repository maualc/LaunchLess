using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

/// <summary>
/// Legal and anti-takedown compliance policy for LaunchLess's built-in emulation catalog.
/// Enforces: zero ROM/BIOS hosting or links, zero cryptographic key extraction/circumvention references,
/// zero active-litigation commercial console presets, and HTTPS-only official project websites.
/// </summary>
public static class EmulationCompliancePolicy
{
    private static readonly string[] ProhibitedKeyFragments =
    [
        "prod.keys", "title.keys", "aes_keys", "keyset", "sigpatches",
        "romdownload", "freeroms", "vimm", "myrient", "emuparadise", "coolrom", "romsgames", "cdromance",
        "biospack", "bios-download", "firmware-download"
    ];

    private static readonly HashSet<string> DisallowedBuiltInSystemKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "switch", "nintendoswitch", "ns", "nx", "switch2", "ps5", "xboxseries"
    };

    private static readonly HashSet<string> DisallowedBuiltInPresetKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "yuzu", "ryujinx", "suyu", "sudachi", "citron", "eden", "torzu"
    };

    public static IReadOnlyList<string> AuditBuiltInCatalogs()
    {
        var violations = new List<string>();

        foreach (var system in EmulationSystemCatalog.All)
        {
            if (DisallowedBuiltInSystemKeys.Contains(system.Key))
                violations.Add($"Built-in system '{system.Key}' is excluded by compliance policy.");
            CheckText(system.DisplayName, $"system:{system.Key}:DisplayName", violations);
            CheckText(system.HashNotes, $"system:{system.Key}:HashNotes", violations);
        }

        foreach (var preset in EmulatorPresetCatalog.Presets)
        {
            if (DisallowedBuiltInPresetKeys.Contains(preset.PresetKey))
                violations.Add($"Built-in preset '{preset.PresetKey}' is excluded by compliance policy.");
            CheckText(preset.DisplayName, $"preset:{preset.PresetKey}:DisplayName", violations);
            if (!string.IsNullOrWhiteSpace(preset.OfficialWebsiteUrl))
            {
                if (!Uri.TryCreate(preset.OfficialWebsiteUrl, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps)
                {
                    violations.Add($"Preset '{preset.PresetKey}' official URL must be absolute HTTPS.");
                }
                else
                {
                    CheckText(uri.AbsoluteUri, $"preset:{preset.PresetKey}:OfficialWebsiteUrl", violations);
                }
            }
        }

        foreach (var bios in BiosVerificationService.KnownRequirements)
        {
            CheckText(bios.FileName, $"bios:{bios.SystemKey}:{bios.FileName}", violations);
            CheckText(bios.Description, $"bios:{bios.SystemKey}:{bios.FileName}:Description", violations);
            if (bios.Description.Contains("http://", StringComparison.OrdinalIgnoreCase)
                || bios.Description.Contains("https://", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"BIOS requirement '{bios.FileName}' must not contain any URL.");
            }
            if (bios.ExpectedMd5.Length != 32 || !bios.ExpectedMd5.All(Uri.IsHexDigit))
            {
                violations.Add($"BIOS requirement '{bios.FileName}' has invalid MD5 reference.");
            }
        }

        return violations;
    }

    public static IReadOnlyList<string> AuditExternalPresets(IEnumerable<(string PresetKey, string DisplayName, string? WebsiteUrl)> presets)
    {
        var violations = new List<string>();
        foreach (var (key, name, url) in presets)
        {
            if (DisallowedBuiltInPresetKeys.Contains(key))
                violations.Add($"External/Linux preset '{key}' is excluded by compliance policy.");
            CheckText(name, $"external-preset:{key}:DisplayName", violations);
            if (!string.IsNullOrWhiteSpace(url))
            {
                if (!IsSafeExternalUrl(url))
                    violations.Add($"External/Linux preset '{key}' URL '{url}' rejected by compliance policy.");
            }
        }
        return violations;
    }

    public static IReadOnlyList<string> AuditAssetPaths(IEnumerable<string> assetRelativePaths)
    {
        var prohibitedAssetTerms = new[]
        {
            "nintendo", "sony", "sega", "atari", "playstat", "gameboy", "supernintendo",
            "switch", "prod.keys", "bios", "rompack"
        };
        var violations = new List<string>();
        foreach (var rel in assetRelativePaths)
        {
            var normalized = rel.Replace('\\', '/');
            if (normalized.StartsWith("Connections/", StringComparison.OrdinalIgnoreCase)) continue;
            var fileName = Path.GetFileName(normalized);
            foreach (var term in prohibitedAssetTerms)
            {
                if (fileName.Contains(term, StringComparison.OrdinalIgnoreCase))
                    violations.Add($"Emulation asset '{normalized}' contains prohibited trademark/material term '{term}'.");
            }
        }
        return violations;
    }

    public static bool IsSafeExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return false;
        return !ProhibitedKeyFragments.Any(f => uri.AbsoluteUri.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    private static void CheckText(string? text, string context, List<string> violations)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var fragment in ProhibitedKeyFragments)
        {
            if (text.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                violations.Add($"Prohibited fragment '{fragment}' found in {context}.");
        }
    }
}
