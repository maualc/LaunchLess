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
        new("ps1", "PlayStation", "scph5501.bin", "490f666e1afb15b7362b406ed1cea246", "Firmware PS1 NTSC-U (requerido por SwanStation / Beetle PSX / DuckStation)", false, ["bios", "system"], "0555c6fae8906f3f09baf5988f00e55f88e9f30b", 524288),
        new("ps1", "PlayStation", "scph5500.bin", "8dd7d5296a650fac7319bce665a6a53c", "Firmware PS1 NTSC-J", true, ["bios", "system"], "b05def971d8ec59f346f2d9ac21fb742e3eb6917", 524288),
        new("ps1", "PlayStation", "scph5502.bin", "32736f17079d0b2b7024407c39bd3050", "Firmware PS1 PAL", true, ["bios", "system"], "f6bc2d1f5eb6593de7d089c425ac681d6ffdfd3f", 524288),
        new("ps2", "PlayStation 2", "scph39001.bin", "d5ce2c7d119f563ce04bc04dbc3a323e", "Firmware PS2 NTSC-U (requerido por PCSX2 / LRPS2)", false, ["bios", "system", "pcsx2/bios"], "f9a5d629a036b99128f7cb530c6e3ca016e9c8b7", 4194304),
        new("ps2", "PlayStation 2", "scph70012.bin", "9a9e8ed7668e6adfc8f7766c08ab9cd0", "Firmware PS2 Slim NTSC-U (alternativa PCSX2)", true, ["bios", "system", "pcsx2/bios"], "21038400dc633070a78ad53090c530172b535867", 4194304),
        new("ps2", "PlayStation 2", "scph10000.bin", "28922c703cc7d2cf856f177f2985b3a9", "Firmware PS2 NTSC-J (alternativa PCSX2)", true, ["bios", "system", "pcsx2/bios"], "a39a8066a9a6e86153087a3d29300f2e1714f235", 4194304),
        new("saturn", "Sega Saturn", "sega_101.bin", "85ec9ca47d8f6807718151cbcca8b964", "Firmware Sega Saturn (Japón)", true, ["bios", "system"], null, 524288),
        new("saturn", "Sega Saturn", "mpr-17933.bin", "3240872c70984b6cbfda1586cab68dbe", "Firmware Sega Saturn (América / Europa)", false, ["bios", "system"], null, 524288),
        new("segacd", "Sega CD", "bios_CD_U.bin", "2efd74e3232ff260e371b99f84024f7f", "Firmware Sega CD (NTSC-U)", false, ["bios", "system"], null, 131072),
        new("segacd", "Sega CD", "bios_CD_E.bin", "e66fa1dc5820d254611fdcdba0662372", "Firmware Mega CD (PAL)", true, ["bios", "system"], null, 131072),
        new("segacd", "Sega CD", "bios_CD_J.bin", "278a9397d192149e84e820ac621a8edd", "Firmware Mega CD (NTSC-J)", true, ["bios", "system"], null, 131072),
        new("dreamcast", "Dreamcast", "dc_boot.bin", "e10c53c2f8b90bab96ead2d368858623", "Firmware Dreamcast (Flycast)", false, ["dc", "data", "bios", "system"], null, 2097152),
        new("gba", "Game Boy Advance", "gba_bios.bin", "a860e8c0b6d573d191e4ec7db1b1e4f6", "Firmware GBA opcional (mejora compatibilidad de arranque)", true, ["bios", "system"], "300c20df6731a33952ded8c436f7f186d25d3492", 16384),
        new("nds", "Nintendo DS", "bios7.bin", "df692a80a5b1bc90728bc3dfc76cd948", "Firmware ARM7 de Nintendo DS (melonDS)", false, ["bios", "system"], null, 16384),
        new("nds", "Nintendo DS", "bios9.bin", "a392174eb3e572fed6447e956bde4b25", "Firmware ARM9 de Nintendo DS (melonDS)", false, ["bios", "system"], null, 4096),
        new("nds", "Nintendo DS", "firmware.bin", "145eaef5bd3037cbc247c213bb3da1b3", "Firmware principal Nintendo DS (melonDS)", true, ["bios", "system"], null, 262144),
        new("pcenginecd", "PC Engine CD", "syscard3.pce", "38179df8f4ac870017db21ebcbf53114", "Super CD-ROM² System Card v3.0", false, ["bios", "system"], null, 262144),
        new("3do", "3DO", "panafz10.bin", "51f2f43ae2f3508a14d9f56597e2d3ce", "Firmware 3DO FZ-10 (Opera)", false, ["bios", "system"], null, 1048576),
        new("atarilynx", "Atari Lynx", "lynxboot.img", "fcd403db69f54290b51035d82f835e7b", "Boot ROM Atari Lynx (Handy / Mednafen)", false, ["bios", "system"], null, 512),
        new("neogeo", "Neo Geo", "neogeo.zip", "d41d8cd98f00b204e9800998ecf8427e", "Archivo de sistema Neo Geo (verificación de presencia local)", true, ["bios", "system", "roms"]),
        new("msx", "MSX / MSX2", "MSX.ROM", "aa95aea2563cd5ec0a0919b44cc17d47", "ROM básica MSX (fMSX / blueMSX)", true, ["bios", "system"], null, 32768)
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

        if (OperatingSystem.IsLinux())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(Path.Combine(home, ".config", "retroarch", "system"));
                AddIfExists(Path.Combine(home, ".local", "share", "duckstation", "bios"));
                AddIfExists(Path.Combine(home, ".config", "duckstation", "bios"));
                AddIfExists(Path.Combine(home, ".config", "PCSX2", "bios"));
                AddIfExists(Path.Combine(home, ".local", "share", "melonDS"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "system"));
                AddIfExists(Path.Combine(home, ".var", "app", "org.duckstation.DuckStation", "config", "duckstation", "bios"));
                AddIfExists(Path.Combine(home, ".var", "app", "net.pcsx2.PCSX2", "config", "PCSX2", "bios"));
                AddIfExists(Path.Combine(home, "Emulation", "bios"));
            }
        }

        return dirs;
    }

    public static string? ResolvePrimaryLocalBiosDirectory(IReadOnlyList<EmulatorProfile> profiles)
    {
        var discovered = DiscoverBiosSearchDirectories(profiles);
        if (discovered.Count > 0) return discovered[0];
        var first = profiles.FirstOrDefault(p => p.IsEnabled && !string.IsNullOrWhiteSpace(p.ExecutablePath));
        var exeDir = first is not null ? Path.GetDirectoryName(first.ExecutablePath) : null;
        if (!string.IsNullOrWhiteSpace(exeDir) && Directory.Exists(exeDir))
        {
            var sub = first!.PresetKey.Equals("retroarch", StringComparison.OrdinalIgnoreCase) ? "system" : "bios";
            var path = Path.Combine(exeDir, sub);
            Directory.CreateDirectory(path);
            return path;
        }
        return null;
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

            var (actualMd5, actualSha1, actualSize) = await ComputeFileHashesAsync(foundPath, ct).ConfigureAwait(false);
            var isPresenceOnly = req.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            var md5Match = string.Equals(actualMd5, req.ExpectedMd5, StringComparison.OrdinalIgnoreCase);
            var sha1Match = string.IsNullOrWhiteSpace(req.ExpectedSha1) || string.Equals(actualSha1, req.ExpectedSha1, StringComparison.OrdinalIgnoreCase);
            var status = isPresenceOnly || (md5Match && sha1Match)
                ? BiosVerificationStatus.Verified
                : BiosVerificationStatus.HashMismatch;

            results.Add(new BiosVerificationResult(req, status, foundPath, actualMd5, now, actualSha1, actualSize));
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

    private static async Task<(string Md5, string Sha1, long Size)> ComputeFileHashesAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            md5.AppendData(buffer, 0, read);
            sha1.AppendData(buffer, 0, read);
        }
        return (Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant(),
            stream.Length);
    }
}
