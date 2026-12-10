using LaunchLess.Desktop.Models.Emulation;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Emulation;

public interface IRomHashCalculator
{
    Task<RomHashResult> ComputeHashAsync(string romPath, int raConsoleId, CancellationToken ct = default);
}

/// <summary>
/// Pure C# implementation of rcheevos (rc_hash)-compatible ROM hashing for cartridge, handheld,
/// and standard ISO-9660/CUE optical formats. Unsupported compressed optical formats (.chd/.rvz/.cso/.pbp)
/// return UnsupportedFormat cleanly so users can still import the ROM and link manually in RA.
/// </summary>
public sealed partial class RomHashCalculator : IRomHashCalculator
{
    private const long MaxCartridgeStreamBytes = 512L * 1024 * 1024;
    private const long MaxOpticalExeBytes = 64L * 1024 * 1024;

    public async Task<RomHashResult> ComputeHashAsync(string romPath, int raConsoleId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(romPath) || !File.Exists(romPath))
            return new RomHashResult(null, "none", RomHashStates.Error, Diagnostic: "No se encontró el archivo ROM.");

        var extension = Path.GetExtension(romPath);
        try
        {
            // Follow first disc if .m3u playlist points to a supported disc image
            if (extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
            {
                var firstDisc = ResolveFirstM3uEntry(romPath);
                if (firstDisc is null || !File.Exists(firstDisc))
                    return new RomHashResult(null, "rcheevos-m3u", RomHashStates.UnsupportedFormat,
                        Diagnostic: "La lista .m3u no apunta a un disco accesible.");
                return await ComputeHashAsync(firstDisc, raConsoleId, ct);
            }

            if (raConsoleId == 27) // Arcade (MAME / FBNeo / Neo Geo): rc_hash_arcade hashes filename without extension
            {
                var romStem = Path.GetFileNameWithoutExtension(romPath) ?? "";
                if (string.IsNullOrWhiteSpace(romStem))
                    return new RomHashResult(null, "rcheevos-arcade", RomHashStates.Error, Diagnostic: "Nombre de ROM arcade vacío.");
                var md5 = ToHexLower(MD5.HashData(Encoding.UTF8.GetBytes(romStem)));
                return new RomHashResult(md5, "rcheevos-arcade", RomHashStates.Hashed);
            }

            if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                return await ComputeZipHashAsync(romPath, raConsoleId, ct);

            if (extension.Equals(".7z", StringComparison.OrdinalIgnoreCase))
                return await ComputeSevenZipHashAsync(romPath, raConsoleId, ct);

            if (raConsoleId == 12) // PlayStation
                return await Task.Run(() => HashPlayStation(romPath, ct), ct);

            if (raConsoleId == 41) // PSP
                return await Task.Run(() => HashPsp(romPath, ct), ct);

            if (raConsoleId == 21) // PlayStation 2
                return await Task.Run(() => HashPlayStation2(romPath, ct), ct);

            if (raConsoleId == 39) // Sega Saturn
                return await Task.Run(() => HashSegaOpticalHeader(romPath, "rcheevos-saturn", "SEGA SEGASATURN", ct), ct);

            if (raConsoleId == 9) // Sega CD
                return await Task.Run(() => HashSegaOpticalHeader(romPath, "rcheevos-segacd", "SEGADISCSYSTEM", ct), ct);

            if (raConsoleId == 16) // GameCube
                return await Task.Run(() => HashGameCube(romPath, ct), ct);

            if (raConsoleId == 40) // Dreamcast
                return await Task.Run(() => HashDreamcast(romPath, ct), ct);

            if (raConsoleId == 19) // Wii
                return await Task.Run(() => HashWii(romPath, ct), ct);

            if (raConsoleId == 62) // Nintendo 3DS
                return await Task.Run(() => HashNintendo3Ds(romPath, ct), ct);

            if (raConsoleId == 76) // PC Engine CD
                return await Task.Run(() => HashPcEngineCd(romPath, ct), ct);

            if (raConsoleId == 43) // 3DO
                return await Task.Run(() => Hash3do(romPath, ct), ct);

            if (IsUnsupportedOpticalConsole(raConsoleId))
                return new RomHashResult(null, $"rcheevos-console-{raConsoleId}", RomHashStates.UnsupportedFormat,
                    Diagnostic: "Formato óptico pendiente de soporte nativo rcheevos; usa la vinculación manual de RetroAchievements.");

            await using var stream = new FileStream(romPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            return await HashCartridgeStreamAsync(stream, stream.Length, extension, raConsoleId, archiveEntryName: null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new RomHashResult(null, $"rcheevos-console-{raConsoleId}", RomHashStates.Error, Diagnostic: error.Message);
        }
    }

    private static bool IsUnsupportedOpticalConsole(int raConsoleId) => false;

    private async Task<RomHashResult> ComputeZipHashAsync(string zipPath, int raConsoleId, CancellationToken ct)
    {
        if (IsUnsupportedOpticalConsole(raConsoleId) || raConsoleId is 12 or 41)
            return new RomHashResult(null, "rcheevos-zip", RomHashStates.UnsupportedFormat,
                Diagnostic: "Los discos comprimidos en .zip no admiten hashing directo; descomprime o vincula manualmente.");

        using var archive = ZipFile.OpenRead(zipPath);
        var system = EmulationSystemCatalog.FindByRaConsoleId(raConsoleId);
        var systemExts = system?.Extensions.Where(e => !e.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var candidate = archive.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name) && entry.Length > 0)
            .Where(entry => !IsIgnoredArchiveFile(entry.Name))
            .OrderByDescending(entry => systemExts.Contains(Path.GetExtension(entry.Name)))
            .ThenByDescending(entry => entry.Length)
            .FirstOrDefault();

        if (candidate is null)
            return new RomHashResult(null, "rcheevos-zip", RomHashStates.UnsupportedFormat,
                Diagnostic: "El archivo .zip no contiene una ROM reconocible.");

        if (candidate.Length > MaxCartridgeStreamBytes)
            return new RomHashResult(null, "rcheevos-zip", RomHashStates.UnsupportedFormat,
                ArchiveEntryName: candidate.FullName, Diagnostic: "La ROM dentro del .zip supera el límite de tamaño soportado.");

        await using var entryStream = candidate.Open();
        return await HashCartridgeStreamAsync(entryStream, candidate.Length, Path.GetExtension(candidate.Name), raConsoleId, candidate.FullName, ct);
    }

    private static bool IsIgnoredArchiveFile(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".diz", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<RomHashResult> HashCartridgeStreamAsync(
        Stream stream,
        long declaredLength,
        string extension,
        int raConsoleId,
        string? archiveEntryName,
        CancellationToken ct)
    {
        if (declaredLength <= 0 || declaredLength > MaxCartridgeStreamBytes)
            return new RomHashResult(null, $"rcheevos-{raConsoleId}", RomHashStates.UnsupportedFormat,
                ArchiveEntryName: archiveEntryName, Diagnostic: "Tamaño de ROM fuera de rango.");

        return raConsoleId switch
        {
            7 => await HashNesAsync(stream, extension, archiveEntryName, ct),
            3 => await HashSkip512CopierHeaderAsync(stream, declaredLength, "rcheevos-snes", archiveEntryName, ct),
            2 => await HashN64Async(stream, archiveEntryName, ct),
            11 => await HashSkip512CopierHeaderAsync(stream, declaredLength, "rcheevos-sms", archiveEntryName, ct),
            8 => await HashSkip512CopierHeaderAsync(stream, declaredLength, "rcheevos-pce", archiveEntryName, ct),
            13 => await HashAtariLynxAsync(stream, archiveEntryName, ct),
            51 => await HashAtari7800Async(stream, archiveEntryName, ct),
            18 => await HashNdsAsync(stream, declaredLength, archiveEntryName, ct),
            1 or 4 or 5 or 6 or 10 or 14 or 15 or 17 or 25 or 28 or 29 or 33 or 37 or 44 or 45 or 46 or 50 or 53 or 59 or 72
                => await HashRawMd5Async(stream, $"rcheevos-raw-{raConsoleId}", archiveEntryName, ct),
            _ => new RomHashResult(null, $"rcheevos-{raConsoleId}", RomHashStates.UnsupportedFormat,
                ArchiveEntryName: archiveEntryName, Diagnostic: "Consola sin algoritmo rcheevos configurado; usa vinculación manual.")
        };
    }

    private static async Task<RomHashResult> HashNesAsync(Stream stream, string extension, string? archiveEntryName, CancellationToken ct)
    {
        var header = new byte[16];
        var read = await ReadAtMostAsync(stream, header, 0, 16, ct);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        var isInes = read >= 4 && header[0] == 0x4E && header[1] == 0x45 && header[2] == 0x53 && header[3] == 0x1A; // NES\x1A
        var isFds = read >= 4 && header[0] == 0x46 && header[1] == 0x44 && header[2] == 0x53 && header[3] == 0x1A; // FDS\x1A
        if (!(isInes || (isFds && extension.Equals(".fds", StringComparison.OrdinalIgnoreCase))))
        {
            if (read > 0) md5.AppendData(header, 0, read);
        }

        await AppendRemainingAsync(stream, md5, ct);
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-nes", RomHashStates.Hashed, archiveEntryName);
    }

    private static async Task<RomHashResult> HashSkip512CopierHeaderAsync(
        Stream stream,
        long declaredLength,
        string algorithm,
        string? archiveEntryName,
        CancellationToken ct)
    {
        if ((declaredLength & 0x3FF) == 0x200)
        {
            var discard = new byte[512];
            var skipped = await ReadAtMostAsync(stream, discard, 0, 512, ct);
            if (skipped < 512)
                return new RomHashResult(null, algorithm, RomHashStates.Error, archiveEntryName, "Archivo truncado al leer cabecera de 512 bytes.");
        }

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await AppendRemainingAsync(stream, md5, ct);
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), algorithm, RomHashStates.Hashed, archiveEntryName);
    }

    private static async Task<RomHashResult> HashN64Async(Stream stream, string? archiveEntryName, CancellationToken ct)
    {
        var first = new byte[4];
        var read = await ReadAtMostAsync(stream, first, 0, 4, ct);
        if (read < 4)
            return new RomHashResult(null, "rcheevos-n64", RomHashStates.Error, archiveEntryName, "ROM N64 incompleta.");

        var swapMode = 0; // 0 = big-endian (.z64), 1 = 16-bit byte-swapped (.v64), 2 = 32-bit little-endian (.n64)
        if (first[0] == 0x37 && first[1] == 0x80 && first[2] == 0x40 && first[3] == 0x12) swapMode = 1;
        else if (first[0] == 0x40 && first[1] == 0x12 && first[2] == 0x37 && first[3] == 0x80) swapMode = 2;

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        TransformN64Buffer(first, 4, swapMode);
        md5.AppendData(first, 0, 4);

        var buffer = new byte[65536];
        var carry = new byte[4];
        var carryLen = 0;
        while (true)
        {
            var chunkRead = await stream.ReadAsync(buffer, ct);
            if (chunkRead == 0) break;

            if (swapMode == 0)
            {
                md5.AppendData(buffer, 0, chunkRead);
                continue;
            }

            var blockSize = swapMode == 1 ? 2 : 4;
            var total = carryLen + chunkRead;
            var aligned = total - (total % blockSize);
            if (aligned > 0)
            {
                var work = new byte[aligned];
                if (carryLen > 0) Buffer.BlockCopy(carry, 0, work, 0, carryLen);
                Buffer.BlockCopy(buffer, 0, work, carryLen, aligned - carryLen);
                TransformN64Buffer(work, aligned, swapMode);
                md5.AppendData(work, 0, aligned);
            }

            var consumedFromBuffer = Math.Max(0, aligned - carryLen);
            var remaining = chunkRead - consumedFromBuffer;
            if (aligned == 0)
            {
                Buffer.BlockCopy(buffer, 0, carry, carryLen, chunkRead);
                carryLen += chunkRead;
            }
            else
            {
                if (remaining > 0) Buffer.BlockCopy(buffer, consumedFromBuffer, carry, 0, remaining);
                carryLen = remaining;
            }
        }
        if (carryLen > 0) md5.AppendData(carry, 0, carryLen);

        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-n64", RomHashStates.Hashed, archiveEntryName);
    }

    private static void TransformN64Buffer(byte[] data, int length, int swapMode)
    {
        if (swapMode == 1)
        {
            for (var i = 0; i + 1 < length; i += 2)
                (data[i], data[i + 1]) = (data[i + 1], data[i]);
        }
        else if (swapMode == 2)
        {
            for (var i = 0; i + 3 < length; i += 4)
            {
                (data[i], data[i + 3]) = (data[i + 3], data[i]);
                (data[i + 1], data[i + 2]) = (data[i + 2], data[i + 1]);
            }
        }
    }

    private static async Task<RomHashResult> HashNdsAsync(Stream stream, long declaredLength, string? archiveEntryName, CancellationToken ct)
    {
        Stream seekable = stream;
        MemoryStream? buffered = null;
        try
        {
            if (!stream.CanSeek)
            {
                buffered = new MemoryStream((int)Math.Min(declaredLength, int.MaxValue));
                await stream.CopyToAsync(buffered, ct);
                buffered.Position = 0;
                seekable = buffered;
            }

            if (seekable.Length < 0x160)
                return new RomHashResult(null, "rcheevos-nds", RomHashStates.Error, archiveEntryName, "Cabecera NDS incompleta.");

            var header = new byte[0x160];
            seekable.Position = 0;
            if (await ReadAtMostAsync(seekable, header, 0, 0x160, ct) < 0x160)
                return new RomHashResult(null, "rcheevos-nds", RomHashStates.Error, archiveEntryName, "No se pudo leer la cabecera NDS.");

            var arm9Offset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x20, 4));
            var arm9Size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x2C, 4));
            var arm7Offset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x30, 4));
            var arm7Size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x3C, 4));
            var iconOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x68, 4));

            if ((long)arm9Size + arm7Size > 16 * 1024 * 1024
                || (long)arm9Offset + arm9Size > seekable.Length
                || (long)arm7Offset + arm7Size > seekable.Length)
                return new RomHashResult(null, "rcheevos-nds", RomHashStates.Error, archiveEntryName, "Desplazamientos ARM9/ARM7 no válidos en ROM NDS.");

            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            md5.AppendData(header, 0, 0x160);
            await AppendSliceAsync(seekable, arm9Offset, arm9Size, md5, ct);
            await AppendSliceAsync(seekable, arm7Offset, arm7Size, md5, ct);

            var iconBlock = new byte[0xA00];
            if (iconOffset > 0 && iconOffset < seekable.Length)
            {
                seekable.Position = iconOffset;
                var toRead = (int)Math.Min(0xA00, seekable.Length - iconOffset);
                await ReadAtMostAsync(seekable, iconBlock, 0, toRead, ct);
            }
            md5.AppendData(iconBlock, 0, 0xA00);

            return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-nds", RomHashStates.Hashed, archiveEntryName);
        }
        finally
        {
            buffered?.Dispose();
        }
    }

    private static async Task<RomHashResult> HashRawMd5Async(Stream stream, string algorithm, string? archiveEntryName, CancellationToken ct)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await AppendRemainingAsync(stream, md5, ct);
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), algorithm, RomHashStates.Hashed, archiveEntryName);
    }

    private static RomHashResult HashPlayStation(string romPath, CancellationToken ct)
    {
        var ext = Path.GetExtension(romPath);
        if (ext.Equals(".chd", StringComparison.OrdinalIgnoreCase))
            return HashPlayStationChd(romPath, ct);
        if (ext.Equals(".pbp", StringComparison.OrdinalIgnoreCase))
            return HashPlayStationPbp(romPath, ct);
        if (!ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
            return new RomHashResult(null, "rcheevos-ps1", RomHashStates.UnsupportedFormat,
                Diagnostic: $"El formato {ext} de PlayStation requiere vinculación manual en RetroAchievements.");

        string trackFile;
        int sectorSize;
        int dataOffset;

        if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = ParseCueTrack1(romPath);
            if (parsed is null || !File.Exists(parsed.Value.TrackPath))
                return new RomHashResult(null, "rcheevos-ps1", RomHashStates.Error,
                    Diagnostic: "No se pudo resolver la pista principal desde el archivo .cue.");
            (trackFile, sectorSize, dataOffset) = parsed.Value;
        }
        else
        {
            trackFile = romPath;
            (sectorSize, dataOffset) = DetectIsoSectorGeometry(trackFile);
        }

        using var reader = new Iso9660SectorReader(trackFile, sectorSize, dataOffset);
        if (!reader.IsValidIso9660)
            return new RomHashResult(null, "rcheevos-ps1", RomHashStates.UnsupportedFormat,
                Diagnostic: "No se detectó un sistema de archivos ISO-9660 estándar.");

        var bootPath = "PSX.EXE";
        var sysCnf = reader.FindFile("SYSTEM.CNF");
        if (sysCnf is not null)
        {
            var cnfBytes = reader.ReadFile(sysCnf.Value, maxBytes: 16384, ct);
            var text = Encoding.ASCII.GetString(cnfBytes);
            var match = PsxBootRegex().Match(text);
            if (match.Success)
            {
                var rawBoot = match.Groups[1].Value.Trim();
                var semicolon = rawBoot.IndexOf(';');
                if (semicolon >= 0) rawBoot = rawBoot[..semicolon];
                rawBoot = rawBoot.TrimStart('\\', '/');
                if (!string.IsNullOrWhiteSpace(rawBoot)) bootPath = rawBoot;
            }
        }

        var exeEntry = reader.FindFile(bootPath);
        if (exeEntry is null)
            return new RomHashResult(null, "rcheevos-ps1", RomHashStates.Error,
                Diagnostic: $"No se encontró el ejecutable '{bootPath}' dentro del disco PS1.");

        var headerBytes = reader.ReadFile(exeEntry.Value, maxBytes: 0x800, ct);
        if (headerBytes.Length < 0x800)
            return new RomHashResult(null, "rcheevos-ps1", RomHashStates.Error, Diagnostic: "Cabecera del ejecutable PS-X truncada.");

        long hashLength = exeEntry.Value.Size;
        if (Encoding.ASCII.GetString(headerBytes, 0, 8) == "PS-X EXE")
        {
            var declared = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(0x1C, 4)) + 0x800L;
            if (declared > 0 && declared <= MaxOpticalExeBytes)
                hashLength = Math.Min(declared, exeEntry.Value.Size);
        }
        hashLength = Math.Min(hashLength, MaxOpticalExeBytes);

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        // rcheevos hashes the relative executable path (with backslash separator) followed by the EXE contents
        var normalizedBoot = bootPath.Replace('/', '\\');
        md5.AppendData(Encoding.ASCII.GetBytes(normalizedBoot));
        var exeData = reader.ReadFile(exeEntry.Value, maxBytes: (int)hashLength, ct);
        md5.AppendData(exeData);

        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-ps1", RomHashStates.Hashed);
    }

    private static RomHashResult HashPsp(string romPath, CancellationToken ct)
    {
        var ext = Path.GetExtension(romPath);
        if (ext.Equals(".cso", StringComparison.OrdinalIgnoreCase))
            return HashPspCso(romPath, ct);
        if (ext.Equals(".chd", StringComparison.OrdinalIgnoreCase))
            return HashPspChd(romPath, ct);
        if (ext.Equals(".pbp", StringComparison.OrdinalIgnoreCase))
            return HashPspPbp(romPath, ct);
        if (!ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
            return new RomHashResult(null, "rcheevos-psp", RomHashStates.UnsupportedFormat,
                Diagnostic: $"El formato {ext} de PSP requiere vinculación manual en RetroAchievements.");

        var (sectorSize, dataOffset) = DetectIsoSectorGeometry(romPath);
        using var reader = new Iso9660SectorReader(romPath, sectorSize, dataOffset);
        if (!reader.IsValidIso9660)
            return new RomHashResult(null, "rcheevos-psp", RomHashStates.UnsupportedFormat,
                Diagnostic: "No se detectó un sistema de archivos ISO-9660 estándar en la imagen PSP.");

        var paramSfo = reader.FindFile(@"PSP_GAME\PARAM.SFO");
        var eboot = reader.FindFile(@"PSP_GAME\SYSDIR\EBOOT.BIN");
        if (paramSfo is null || eboot is null)
            return new RomHashResult(null, "rcheevos-psp", RomHashStates.Error,
                Diagnostic: "Faltan PSP_GAME/PARAM.SFO o EBOOT.BIN en la imagen ISO de PSP.");

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(reader.ReadFile(paramSfo.Value, maxBytes: 4 * 1024 * 1024, ct));
        md5.AppendData(reader.ReadFile(eboot.Value, maxBytes: (int)MaxOpticalExeBytes, ct));
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-psp", RomHashStates.Hashed);
    }

    internal static string? ResolveFirstM3uEntry(string m3uPath)
    {
        var dir = Path.GetDirectoryName(m3uPath) ?? "";
        foreach (var line in File.ReadLines(m3uPath))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            return Path.IsPathRooted(trimmed) ? trimmed : Path.GetFullPath(Path.Combine(dir, trimmed));
        }
        return null;
    }

    internal static (string TrackPath, int SectorSize, int DataOffset)? ParseCueTrack1(string cuePath)
    {
        var dir = Path.GetDirectoryName(cuePath) ?? "";
        string? currentFile = null;
        foreach (var line in File.ReadLines(cuePath))
        {
            var trimmed = line.Trim();
            var fileMatch = CueFileRegex().Match(trimmed);
            if (fileMatch.Success)
            {
                var rel = fileMatch.Groups[1].Success ? fileMatch.Groups[1].Value : fileMatch.Groups[2].Value;
                currentFile = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(dir, rel));
                continue;
            }
            var trackMatch = CueTrackRegex().Match(trimmed);
            if (trackMatch.Success && currentFile is not null)
            {
                var mode = trackMatch.Groups[2].Value.ToUpperInvariant();
                return mode switch
                {
                    "MODE2/2352" => (currentFile, 2352, 24),
                    "MODE1/2352" => (currentFile, 2352, 16),
                    "MODE2/2336" => (currentFile, 2336, 8),
                    "MODE1/2048" or "MODE2/2048" => (currentFile, 2048, 0),
                    _ => (currentFile, 2352, 24)
                };
            }
        }
        return null;
    }

    private static (int SectorSize, int DataOffset) DetectIsoSectorGeometry(string isoPath)
    {
        using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var probe = new byte[6];
        foreach (var (size, offset) in new[] { (2048, 0), (2352, 24), (2352, 16) })
        {
            var pos = 16L * size + offset + 1;
            if (pos + 5 > fs.Length) continue;
            fs.Position = pos;
            if (fs.Read(probe, 0, 5) == 5 && Encoding.ASCII.GetString(probe, 0, 5) == "CD001")
                return (size, offset);
        }
        return (2048, 0);
    }

    private sealed class Iso9660SectorReader : IDisposable
    {
        private readonly FileStream _stream;
        private readonly int _sectorSize;
        private readonly int _dataOffset;
        private readonly uint _rootExtent;
        private readonly uint _rootSize;
        public bool IsValidIso9660 { get; }

        public Iso9660SectorReader(string path, int sectorSize, int dataOffset)
        {
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _sectorSize = sectorSize;
            _dataOffset = dataOffset;

            var pvd = ReadSector(16);
            if (pvd is not null && pvd[0] == 1 && Encoding.ASCII.GetString(pvd, 1, 5) == "CD001")
            {
                _rootExtent = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 2, 4));
                _rootSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 10, 4));
                IsValidIso9660 = _rootExtent > 0 && _rootSize > 0;
            }
        }

        public readonly record struct IsoFileEntry(uint Extent, uint Size, bool IsDirectory);

        public IsoFileEntry? FindFile(string relativePath)
        {
            if (!IsValidIso9660) return null;
            var segments = relativePath.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return null;

            var currentExtent = _rootExtent;
            var currentSize = _rootSize;
            for (var s = 0; s < segments.Length; s++)
            {
                var target = segments[s];
                var found = FindInDirectory(currentExtent, currentSize, target);
                if (found is null) return null;
                if (s == segments.Length - 1) return found.Value.IsDirectory ? null : found;
                if (!found.Value.IsDirectory) return null;
                currentExtent = found.Value.Extent;
                currentSize = found.Value.Size;
            }
            return null;
        }

        private IsoFileEntry? FindInDirectory(uint extent, uint size, string targetName)
        {
            var sectors = (int)((size + 2047) / 2048);
            for (var s = 0; s < sectors; s++)
            {
                var block = ReadSector(extent + (uint)s);
                if (block is null) break;
                var pos = 0;
                while (pos < 2048)
                {
                    var len = block[pos];
                    if (len == 0) break;
                    if (pos + len > 2048 || len < 34) break;
                    var nameLen = block[pos + 32];
                    if (pos + 33 + nameLen <= 2048)
                    {
                        var rawName = Encoding.ASCII.GetString(block, pos + 33, nameLen);
                        var semi = rawName.IndexOf(';');
                        if (semi >= 0) rawName = rawName[..semi];
                        if (rawName.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            var fileExtent = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(pos + 2, 4));
                            var fileSize = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(pos + 10, 4));
                            var flags = block[pos + 25];
                            return new IsoFileEntry(fileExtent, fileSize, (flags & 0x02) != 0);
                        }
                    }
                    pos += len;
                }
            }
            return null;
        }

        public byte[] ReadFile(IsoFileEntry entry, int maxBytes, CancellationToken ct)
        {
            var toRead = (int)Math.Min(entry.Size, maxBytes);
            var output = new byte[toRead];
            var written = 0;
            var sector = entry.Extent;
            while (written < toRead)
            {
                ct.ThrowIfCancellationRequested();
                var block = ReadSector(sector++);
                if (block is null) break;
                var copy = Math.Min(2048, toRead - written);
                Buffer.BlockCopy(block, 0, output, written, copy);
                written += copy;
            }
            return written == toRead ? output : output[..written];
        }

        private byte[]? ReadSector(uint sectorIndex)
        {
            var position = (long)sectorIndex * _sectorSize + _dataOffset;
            if (position + 2048 > _stream.Length) return null;
            _stream.Position = position;
            var buffer = new byte[2048];
            var total = 0;
            while (total < 2048)
            {
                var read = _stream.Read(buffer, total, 2048 - total);
                if (read == 0) return null;
                total += read;
            }
            return buffer;
        }

        public void Dispose() => _stream.Dispose();
    }

    private static async Task AppendRemainingAsync(Stream stream, IncrementalHash hash, CancellationToken ct)
    {
        var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            hash.AppendData(buffer, 0, read);
    }

    private static async Task AppendSliceAsync(Stream stream, long offset, long length, IncrementalHash hash, CancellationToken ct)
    {
        if (length <= 0) return;
        stream.Position = offset;
        var buffer = new byte[65536];
        var remaining = length;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, chunk), ct);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
    }

    private static async Task<int> ReadAtMostAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), ct);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static string ToHexLower(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    [GeneratedRegex(@"^FILE\s+(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex CueFileRegex();

    [GeneratedRegex(@"^TRACK\s+(\d+)\s+(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex CueTrackRegex();

    [GeneratedRegex(@"BOOT\s*=\s*cdrom[0-9]*\s*:\s*([^\r\n\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex PsxBootRegex();
}
