using LaunchLess.Desktop.Models.Emulation;
using System.Security.Cryptography;

namespace LaunchLess.Desktop.Services.Emulation;

/// <summary>
/// 100% offline local BIOS/firmware integrity checker using public mathematical MD5 references
/// (similar to Libretro .info files). Contains zero files and zero download links.
/// </summary>
public sealed class BiosVerificationService
{
    public static readonly IReadOnlyList<BiosFileRequirement> KnownRequirements =
    [
        new("ps1", "PlayStation", "scph5501.bin", "490f666e1afb15b7362b406ed1cea246", "Firmware PS1 NTSC-U (requerido por SwanStation / Beetle PSX / DuckStation)", false, ["bios", "system"]),
        new("ps1", "PlayStation", "scph5500.bin", "8dd7d5296a650fac7319bce665a6a53c", "Firmware PS1 NTSC-J", true, ["bios", "system"]),
        new("ps1", "PlayStation", "scph5502.bin", "32736f17079d0b2b7024407c39bd3050", "Firmware PS1 PAL", true, ["bios", "system"]),
        new("saturn", "Sega Saturn", "sega_101.bin", "85ec9ca47d8f6807718151cbcca8b964", "Firmware Sega Saturn (Japón)", true, ["bios", "system"]),
        new("saturn", "Sega Saturn", "mpr-17933.bin", "3240872c70984b6cbfda1586cab68dbe", "Firmware Sega Saturn (América / Europa)", false, ["bios", "system"]),
        new("segacd", "Sega CD", "bios_CD_U.bin", "2efd74e3232ff260e371b99f84024f7f", "Firmware Sega CD (NTSC-U)", false, ["bios", "system"]),
        new("segacd", "Sega CD", "bios_CD_E.bin", "e66fa1dc5820d254611fdcdba0662372", "Firmware Mega CD (PAL)", true, ["bios", "system"]),
        new("segacd", "Sega CD", "bios_CD_J.bin", "278a9397d192149e84e820ac621a8edd", "Firmware Mega CD (NTSC-J)", true, ["bios", "system"]),
        new("dreamcast", "Dreamcast", "dc_boot.bin", "e10c53c2f8b90bab96ead2d368858623", "Firmware Dreamcast (Flycast)", false, ["dc", "data", "bios", "system"]),
        new("gba", "Game Boy Advance", "gba_bios.bin", "a860e8c0b6d573d191e4ec7db1b1e4f6", "Firmware GBA opcional (mejora compatibilidad de arranque)", true, ["bios", "system"]),
        new("nds", "Nintendo DS", "bios7.bin", "df692a80a5b1bc90728bc3dfc76cd948", "Firmware ARM7 de Nintendo DS (melonDS)", false, ["bios", "system"]),
        new("nds", "Nintendo DS", "bios9.bin", "a392174eb3e572fed6447e956bde4b25", "Firmware ARM9 de Nintendo DS (melonDS)", false, ["bios", "system"]),
        new("nds", "Nintendo DS", "firmware.bin", "145eaef5bd3037cbc247c213bb3da1b3", "Firmware principal Nintendo DS (melonDS)", true, ["bios", "system"]),
        new("pcenginecd", "PC Engine CD", "syscard3.pce", "38179df8f4ac870017db21ebcbf53114", "Super CD-ROM² System Card v3.0", false, ["bios", "system"]),
        new("3do", "3DO", "panafz10.bin", "51f2f43ae2f3508a14d9f56597e2d3ce", "Firmware 3DO FZ-10 (Opera)", false, ["bios", "system"]),
        new("atarilynx", "Atari Lynx", "lynxboot.img", "fcd403db69f54290b51035d82f835e7b", "Boot ROM Atari Lynx (Handy / Mednafen)", false, ["bios", "system"]),
        new("neogeo", "Neo Geo", "neogeo.zip", "d41d8cd98f00b204e9800998ecf8427e", "Archivo de sistema Neo Geo (verificación de presencia local)", true, ["bios", "system", "roms"]),
        new("msx", "MSX / MSX2", "MSX.ROM", "aa95aea2563cd5ec0a0919b44cc17d47", "ROM básica MSX (fMSX / blueMSX)", true, ["bios", "system"])
    ];

    public static IReadOnlyList<string> DiscoverBiosSearchDirectories(IReadOnlyList<EmulatorProfile> profiles, IEnumerable<string>? extraDirectories = null)
    {
        var dirs = new List<string>();
        void AddIfExists(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                var full = Path.GetFullPath(candidate.Trim());
                if (Directory.Exists(full) && !dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                AppDiagnosticsLog.Warning("BiosVerification", $"Invalid BIOS search path '{candidate}'", ex);
            }
        }

        if (extraDirectories is not null)
        {
            foreach (var dir in extraDirectories) AddIfExists(dir);
        }

        foreach (var profile in profiles.Where(p => p.IsEnabled))
        {
            var baseDir = Path.GetDirectoryName(profile.ExecutablePath);
            if (string.IsNullOrWhiteSpace(baseDir)) continue;
            AddIfExists(Path.Combine(baseDir, "system"));
            AddIfExists(Path.Combine(baseDir, "system", "dc"));
            AddIfExists(Path.Combine(baseDir, "bios"));
            AddIfExists(Path.Combine(baseDir, "data"));
        }

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(docs))
        {
            AddIfExists(Path.Combine(docs, "DuckStation", "bios"));
            AddIfExists(Path.Combine(docs, "PCSX2", "bios"));
        }
        if (!string.IsNullOrWhiteSpace(appData))
        {
            AddIfExists(Path.Combine(appData, "RetroArch", "system"));
            AddIfExists(Path.Combine(appData, "melonDS"));
        }

        return dirs;
    }

    public async Task<IReadOnlyList<BiosVerificationResult>> VerifyLocalBiosAsync(
        IReadOnlyList<string> searchDirectories,
        IEnumerable<string>? systemKeysFilter = null,
        CancellationToken ct = default)
    {
        var filterSet = systemKeysFilter?
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var targets = filterSet is { Count: > 0 }
            ? KnownRequirements.Where(r => filterSet.Contains(r.SystemKey)).ToArray()
            : KnownRequirements;

        var now = DateTimeOffset.UtcNow;
        var results = new List<BiosVerificationResult>(targets.Count);

        foreach (var req in targets)
        {
            ct.ThrowIfCancellationRequested();
            string? foundPath = LocateBiosFile(searchDirectories, req);
            if (foundPath is null)
            {
                results.Add(new BiosVerificationResult(req, BiosVerificationStatus.Missing, null, null, now));
                continue;
            }

            var actualMd5 = await ComputeFileMd5Async(foundPath, ct).ConfigureAwait(false);
            var isPresenceOnly = req.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            var status = isPresenceOnly || string.Equals(actualMd5, req.ExpectedMd5, StringComparison.OrdinalIgnoreCase)
                ? BiosVerificationStatus.Verified
                : BiosVerificationStatus.HashMismatch;

            results.Add(new BiosVerificationResult(req, status, foundPath, actualMd5, now));
        }

        return results;
    }

    public IReadOnlyList<BiosVerificationResult> VerifySystem(string systemKey, IReadOnlyList<EmulatorProfile> profiles)
    {
        var dirs = DiscoverBiosSearchDirectories(profiles);
        return VerifyLocalBiosAsync(dirs, [systemKey]).GetAwaiter().GetResult();
    }

    private static string? LocateBiosFile(IReadOnlyList<string> searchDirectories, BiosFileRequirement req)
    {
        foreach (var root in searchDirectories)
        {
            if (!Directory.Exists(root)) continue;
            var direct = Path.Combine(root, req.FileName);
            if (File.Exists(direct)) return direct;

            if (req.RelativeSubfolders is { Count: > 0 })
            {
                foreach (var sub in req.RelativeSubfolders)
                {
                    var nested = Path.Combine(root, sub, req.FileName);
                    if (File.Exists(nested)) return nested;
                }
            }
        }
        return null;
    }

    private static async Task<string> ComputeFileMd5Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await MD5.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
