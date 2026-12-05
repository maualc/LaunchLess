using LaunchLess.Desktop.Models.Emulation;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed partial class RomHashCalculator
{
    private async Task<RomHashResult> ComputeSevenZipHashAsync(string archivePath, int raConsoleId, CancellationToken ct)
    {
        if (IsUnsupportedOpticalConsole(raConsoleId) || raConsoleId is 9 or 12 or 16 or 21 or 39 or 40 or 41)
            return new RomHashResult(null, "rcheevos-7z", RomHashStates.UnsupportedFormat,
                Diagnostic: "Los discos comprimidos en .7z no admiten hashing directo; descomprime o vincula manualmente.");

        if (RomArchiveExtractorService.LocateSevenZipTool() is null)
            return new RomHashResult(null, "rcheevos-7z", RomHashStates.UnsupportedFormat,
                Diagnostic: "No se encontró 7-Zip ni tar del sistema para calcular el hash de archivos .7z.");

        try
        {
            var extractor = new RomArchiveExtractorService();
            var system = EmulationSystemCatalog.FindByRaConsoleId(raConsoleId);
            var extracted = await extractor.ExtractPrimaryRomAsync(archivePath, system?.Key, ct).ConfigureAwait(false);
            await using var stream = new FileStream(extracted.ExtractedFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            return await HashCartridgeStreamAsync(stream, stream.Length, Path.GetExtension(extracted.ExtractedFilePath), raConsoleId, extracted.EntryName, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new RomHashResult(null, "rcheevos-7z", RomHashStates.UnsupportedFormat, Diagnostic: error.Message);
        }
    }

    private static async Task<RomHashResult> HashAtari7800Async(Stream stream, string? archiveEntryName, CancellationToken ct)
    {
        var header = new byte[128];
        var read = await ReadAtMostAsync(stream, header, 0, 128, ct);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var hasA78Header = read == 128 && Encoding.ASCII.GetString(header, 1, 9) == "ATARI7800";
        if (!hasA78Header && read > 0)
            md5.AppendData(header, 0, read);
        await AppendRemainingAsync(stream, md5, ct);
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-a7800", RomHashStates.Hashed, archiveEntryName);
    }

    private static async Task<RomHashResult> HashAtariLynxAsync(Stream stream, string? archiveEntryName, CancellationToken ct)
    {
        var header = new byte[64];
        var read = await ReadAtMostAsync(stream, header, 0, 64, ct);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var hasLynxHeader = read == 64 && Encoding.ASCII.GetString(header, 0, 4) == "LYNX";
        if (!hasLynxHeader && read > 0)
            md5.AppendData(header, 0, read);
        await AppendRemainingAsync(stream, md5, ct);
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-lynx", RomHashStates.Hashed, archiveEntryName);
    }

    private static RomHashResult HashPlayStation2(string romPath, CancellationToken ct)
    {
        var ext = Path.GetExtension(romPath);
        if (!ext.Equals(".iso", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".cue", StringComparison.OrdinalIgnoreCase))
            return new RomHashResult(null, "rcheevos-ps2", RomHashStates.UnsupportedFormat,
                Diagnostic: $"El formato {ext} de PS2 requiere vinculación manual en RetroAchievements.");

        string trackFile;
        int sectorSize;
        int dataOffset;
        if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = ParseCueTrack1(romPath);
            if (parsed is null || !File.Exists(parsed.Value.TrackPath))
                return new RomHashResult(null, "rcheevos-ps2", RomHashStates.Error, Diagnostic: "No se pudo resolver la pista principal desde .cue.");
            (trackFile, sectorSize, dataOffset) = parsed.Value;
        }
        else
        {
            trackFile = romPath;
            (sectorSize, dataOffset) = DetectIsoSectorGeometry(trackFile);
        }

        using var reader = new Iso9660SectorReader(trackFile, sectorSize, dataOffset);
        if (!reader.IsValidIso9660)
            return new RomHashResult(null, "rcheevos-ps2", RomHashStates.UnsupportedFormat,
                Diagnostic: "No se detectó un sistema de archivos ISO-9660 estándar en la imagen PS2.");

        var sysCnf = reader.FindFile("SYSTEM.CNF");
        if (sysCnf is null)
            return new RomHashResult(null, "rcheevos-ps2", RomHashStates.Error, Diagnostic: "Falta SYSTEM.CNF en el disco PS2.");

        var cnfText = Encoding.ASCII.GetString(reader.ReadFile(sysCnf.Value, 16384, ct));
        var match = Ps2BootRegex().Match(cnfText);
        if (!match.Success)
            return new RomHashResult(null, "rcheevos-ps2", RomHashStates.Error, Diagnostic: "No se encontró BOOT2 en SYSTEM.CNF de PS2.");

        var bootPath = match.Groups[1].Value.Trim();
        var semi = bootPath.IndexOf(';');
        if (semi >= 0) bootPath = bootPath[..semi];
        bootPath = bootPath.TrimStart('\\', '/');

        var elfEntry = reader.FindFile(bootPath);
        if (elfEntry is null)
            return new RomHashResult(null, "rcheevos-ps2", RomHashStates.Error, Diagnostic: $"No se encontró el ejecutable '{bootPath}' en el disco PS2.");

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(Encoding.ASCII.GetBytes(bootPath.Replace('/', '\\')));
        md5.AppendData(reader.ReadFile(elfEntry.Value, (int)Math.Min(elfEntry.Value.Size, MaxOpticalExeBytes), ct));
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-ps2", RomHashStates.Hashed);
    }

    private static RomHashResult HashSegaOpticalHeader(string romPath, string algorithm, string expectedSignature, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ext = Path.GetExtension(romPath);
        if (!ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
            return new RomHashResult(null, algorithm, RomHashStates.UnsupportedFormat,
                Diagnostic: $"El formato {ext} requiere vinculación manual en RetroAchievements.");

        string trackFile;
        int sectorSize;
        int dataOffset;
        if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = ParseCueTrack1(romPath);
            if (parsed is null || !File.Exists(parsed.Value.TrackPath))
                return new RomHashResult(null, algorithm, RomHashStates.Error, Diagnostic: "No se pudo resolver la pista principal desde .cue.");
            (trackFile, sectorSize, dataOffset) = parsed.Value;
        }
        else
        {
            trackFile = romPath;
            (sectorSize, dataOffset) = DetectIsoSectorGeometry(trackFile);
        }

        using var fs = new FileStream(trackFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < dataOffset + 512)
            return new RomHashResult(null, algorithm, RomHashStates.Error, Diagnostic: "Imagen demasiado pequeña para leer la cabecera Sega.");

        var header = new byte[512];
        fs.Position = dataOffset;
        var total = 0;
        while (total < 512)
        {
            var r = fs.Read(header, total, 512 - total);
            if (r == 0) break;
            total += r;
        }
        if (total < 512 || !Encoding.ASCII.GetString(header, 0, Math.Min(32, expectedSignature.Length)).StartsWith(expectedSignature, StringComparison.Ordinal))
            return new RomHashResult(null, algorithm, RomHashStates.UnsupportedFormat,
                Diagnostic: $"No se encontró la firma '{expectedSignature}' en el sector 0.");

        return new RomHashResult(ToHexLower(MD5.HashData(header)), algorithm, RomHashStates.Hashed);
    }

    private static RomHashResult HashGameCube(string romPath, CancellationToken ct)
    {
        var ext = Path.GetExtension(romPath);
        if (!ext.Equals(".iso", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".gcm", StringComparison.OrdinalIgnoreCase))
            return new RomHashResult(null, "rcheevos-gc", RomHashStates.UnsupportedFormat,
                Diagnostic: $"El formato {ext} de GameCube requiere vinculación manual en RetroAchievements.");

        using var fs = new FileStream(romPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 0x2460)
            return new RomHashResult(null, "rcheevos-gc", RomHashStates.Error, Diagnostic: "Imagen GameCube incompleta.");

        var bootHeader = new byte[0x440];
        if (ReadExact(fs, 0, bootHeader) < 0x440)
            return new RomHashResult(null, "rcheevos-gc", RomHashStates.Error, Diagnostic: "No se pudo leer boot.bin de GameCube.");

        // GameCube magic word at 0x1C == 0xC2339F3D
        if (BinaryPrimitives.ReadUInt32BigEndian(bootHeader.AsSpan(0x1C, 4)) != 0xC2339F3Du)
            return new RomHashResult(null, "rcheevos-gc", RomHashStates.UnsupportedFormat, Diagnostic: "Firma mágica GameCube no encontrada.");

        var dolOffset = BinaryPrimitives.ReadUInt32BigEndian(bootHeader.AsSpan(0x420, 4));
        var appHeader = new byte[0x20];
        if (ReadExact(fs, 0x2440, appHeader) < 0x20)
            return new RomHashResult(null, "rcheevos-gc", RomHashStates.Error, Diagnostic: "No se pudo leer apploader de GameCube.");

        var apploaderSize = (long)BinaryPrimitives.ReadUInt32BigEndian(appHeader.AsSpan(0x14, 4))
            + BinaryPrimitives.ReadUInt32BigEndian(appHeader.AsSpan(0x18, 4)) + 0x20;
        if (apploaderSize <= 0 || 0x2440 + apploaderSize > fs.Length || apploaderSize > 16 * 1024 * 1024)
            return new RomHashResult(null, "rcheevos-gc", RomHashStates.Error, Diagnostic: "Tamaño de apploader GameCube fuera de rango.");

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(bootHeader);
        AppendStreamSliceSync(fs, 0x2440, apploaderSize, md5, ct);

        if (dolOffset > 0 && dolOffset + 0x100 <= fs.Length)
        {
            var dolHeader = new byte[0x100];
            ReadExact(fs, dolOffset, dolHeader);
            md5.AppendData(dolHeader);

            long maxEnd = 0x100;
            for (var i = 0; i < 18; i++)
            {
                var secOffset = BinaryPrimitives.ReadUInt32BigEndian(dolHeader.AsSpan(i * 4, 4));
                var secSize = BinaryPrimitives.ReadUInt32BigEndian(dolHeader.AsSpan(0x90 + i * 4, 4));
                if (secSize > 0 && (long)secOffset + secSize > maxEnd)
                    maxEnd = (long)secOffset + secSize;
            }
            var dolBodyLen = Math.Min(maxEnd - 0x100, MaxOpticalExeBytes);
            if (dolBodyLen > 0 && dolOffset + 0x100 + dolBodyLen <= fs.Length)
                AppendStreamSliceSync(fs, dolOffset + 0x100, dolBodyLen, md5, ct);
        }

        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-gc", RomHashStates.Hashed);
    }

    private static RomHashResult HashDreamcast(string romPath, CancellationToken ct)
    {
        var ext = Path.GetExtension(romPath);
        if (!ext.Equals(".gdi", StringComparison.OrdinalIgnoreCase))
            return new RomHashResult(null, "rcheevos-dc", RomHashStates.UnsupportedFormat,
                Diagnostic: $"El formato {ext} de Dreamcast requiere vinculación manual en RetroAchievements.");

        var dir = Path.GetDirectoryName(romPath) ?? "";
        var lines = File.ReadLines(romPath).Skip(1).ToArray();
        string? track3Path = null;
        int sectorSize = 2352;
        foreach (var raw in lines)
        {
            var m = GdiTrackLineRegex().Match(raw.Trim());
            if (!m.Success) continue;
            var trackNum = int.Parse(m.Groups[1].Value);
            var rawSec = int.Parse(m.Groups[4].Value);
            var rel = m.Groups[5].Success ? m.Groups[5].Value : m.Groups[6].Value;
            if (trackNum == 3)
            {
                track3Path = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(dir, rel));
                sectorSize = rawSec is 2048 or 2352 ? rawSec : 2352;
                break;
            }
        }

        if (track3Path is null || !File.Exists(track3Path))
            return new RomHashResult(null, "rcheevos-dc", RomHashStates.Error, Diagnostic: "No se encontró la pista 3 del archivo .gdi de Dreamcast.");

        var dataOffset = sectorSize == 2352 ? 16 : 0;
        using var fs = new FileStream(track3Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < dataOffset + 256)
            return new RomHashResult(null, "rcheevos-dc", RomHashStates.Error, Diagnostic: "Pista Dreamcast demasiado corta.");

        var ipHeader = new byte[256];
        ReadExact(fs, dataOffset, ipHeader);
        if (!Encoding.ASCII.GetString(ipHeader, 0, 15).StartsWith("SEGA SEGAKATANA", StringComparison.Ordinal))
            return new RomHashResult(null, "rcheevos-dc", RomHashStates.UnsupportedFormat, Diagnostic: "Cabecera SEGA SEGAKATANA no encontrada en pista 3.");

        ct.ThrowIfCancellationRequested();
        return new RomHashResult(ToHexLower(MD5.HashData(ipHeader)), "rcheevos-dc", RomHashStates.Hashed);
    }

    private static RomHashResult HashPspCso(string csoPath, CancellationToken ct)
    {
        using var cso = new CsoBlockReader(csoPath);
        if (!cso.IsValid)
            return new RomHashResult(null, "rcheevos-psp-cso", RomHashStates.UnsupportedFormat,
                Diagnostic: "Archivo .cso no válido o versión no soportada.");

        var pvd = cso.ReadSector(16);
        if (pvd is null || pvd[0] != 1 || Encoding.ASCII.GetString(pvd, 1, 5) != "CD001")
            return new RomHashResult(null, "rcheevos-psp-cso", RomHashStates.UnsupportedFormat,
                Diagnostic: "No se encontró sistema de archivos ISO-9660 dentro del archivo .cso.");

        var rootExtent = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 2, 4));
        var rootSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 10, 4));

        var paramSfo = FindInIso(cso.ReadSector, rootExtent, rootSize, @"PSP_GAME\PARAM.SFO");
        var eboot = FindInIso(cso.ReadSector, rootExtent, rootSize, @"PSP_GAME\SYSDIR\EBOOT.BIN");
        if (paramSfo is null || eboot is null)
            return new RomHashResult(null, "rcheevos-psp-cso", RomHashStates.Error,
                Diagnostic: "Faltan PARAM.SFO o EBOOT.BIN en el archivo .cso de PSP.");

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(ReadIsoFile(cso.ReadSector, paramSfo.Value, 4 * 1024 * 1024, ct));
        md5.AppendData(ReadIsoFile(cso.ReadSector, eboot.Value, (int)MaxOpticalExeBytes, ct));
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-psp-cso", RomHashStates.Hashed);
    }

    private static RomHashResult HashPlayStationChd(string chdPath, CancellationToken ct)
    {
        // Validate real CHD v5 header (>= 124 bytes, magic "MComprHD", version == 5)
        using var fs = new FileStream(chdPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 124)
            return new RomHashResult(null, "rcheevos-ps1-chd", RomHashStates.UnsupportedFormat,
                Diagnostic: "Archivo .chd demasiado corto o no válido; usa vinculación manual en RetroAchievements.");

        var hdr = new byte[124];
        if (ReadExact(fs, 0, hdr) < 124 || Encoding.ASCII.GetString(hdr, 0, 8) != "MComprHD")
            return new RomHashResult(null, "rcheevos-ps1-chd", RomHashStates.UnsupportedFormat,
                Diagnostic: "Cabecera CHD no reconocida; usa vinculación manual en RetroAchievements.");

        var version = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(12, 4));
        if (version != 5)
            return new RomHashResult(null, "rcheevos-ps1-chd", RomHashStates.UnsupportedFormat,
                Diagnostic: $"CHD v{version} requiere vinculación manual en RetroAchievements.");

        // Verify uncompressed CHD v5 (compressors == 0) which allows direct sector reading
        var comp0 = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(16, 4));
        var hunkBytes = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(56, 4));
        var unitBytes = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(60, 4));
        var mapOffset = BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(40, 8));
        if (comp0 != 0 || hunkBytes == 0 || unitBytes < 2048 || mapOffset < 124 || mapOffset >= (ulong)fs.Length)
            return new RomHashResult(null, "rcheevos-ps1-chd", RomHashStates.UnsupportedFormat,
                Diagnostic: "CHD comprimido pendiente de códec nativo; usa vinculación manual en RetroAchievements.");

        ct.ThrowIfCancellationRequested();
        var dataOffset = unitBytes >= 2352 ? 24 : 0;
        byte[]? ReadChdSector(uint sectorIndex)
        {
            var byteOffset = (long)sectorIndex * unitBytes;
            var hunkIndex = (uint)(byteOffset / hunkBytes);
            var inHunkOffset = (long)(byteOffset % hunkBytes);
            var mapPos = (long)mapOffset + hunkIndex * 4L;
            if (mapPos + 4 > fs.Length) return null;
            var blockIdxBuf = new byte[4];
            if (ReadExact(fs, mapPos, blockIdxBuf) < 4) return null;
            var blockIdx = BinaryPrimitives.ReadUInt32BigEndian(blockIdxBuf);
            var diskPos = (long)blockIdx * hunkBytes + inHunkOffset + dataOffset;
            if (diskPos + 2048 > fs.Length) return null;
            var buf = new byte[2048];
            return ReadExact(fs, diskPos, buf) == 2048 ? buf : null;
        }

        var pvd = ReadChdSector(16);
        if (pvd is null || pvd[0] != 1 || Encoding.ASCII.GetString(pvd, 1, 5) != "CD001")
            return new RomHashResult(null, "rcheevos-ps1-chd", RomHashStates.UnsupportedFormat,
                Diagnostic: "No se detectó ISO-9660 dentro del CHD.");

        var rootExtent = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 2, 4));
        var rootSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 10, 4));
        var bootPath = "PSX.EXE";
        var sysCnf = FindInIso(ReadChdSector, rootExtent, rootSize, "SYSTEM.CNF");
        if (sysCnf is not null)
        {
            var text = Encoding.ASCII.GetString(ReadIsoFile(ReadChdSector, sysCnf.Value, 16384, ct));
            var match = PsxBootRegex().Match(text);
            if (match.Success)
            {
                var rawBoot = match.Groups[1].Value.Trim();
                var semi = rawBoot.IndexOf(';');
                if (semi >= 0) rawBoot = rawBoot[..semi];
                rawBoot = rawBoot.TrimStart('\\', '/');
                if (!string.IsNullOrWhiteSpace(rawBoot)) bootPath = rawBoot;
            }
        }

        var exe = FindInIso(ReadChdSector, rootExtent, rootSize, bootPath);
        if (exe is null)
            return new RomHashResult(null, "rcheevos-ps1-chd", RomHashStates.Error, Diagnostic: $"No se encontró '{bootPath}' en el CHD.");

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(Encoding.ASCII.GetBytes(bootPath.Replace('/', '\\')));
        md5.AppendData(ReadIsoFile(ReadChdSector, exe.Value, (int)Math.Min(exe.Value.Size, MaxOpticalExeBytes), ct));
        return new RomHashResult(ToHexLower(md5.GetHashAndReset()), "rcheevos-ps1-chd", RomHashStates.Hashed);
    }

    private static Iso9660SectorReader.IsoFileEntry? FindInIso(
        Func<uint, byte[]?> readSector, uint rootExtent, uint rootSize, string relativePath)
    {
        var segments = relativePath.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var currentExtent = rootExtent;
        var currentSize = rootSize;
        for (var s = 0; s < segments.Length; s++)
        {
            Iso9660SectorReader.IsoFileEntry? found = null;
            var sectors = (int)((currentSize + 2047) / 2048);
            for (var sec = 0; sec < sectors && found is null; sec++)
            {
                var block = readSector(currentExtent + (uint)sec);
                if (block is null) break;
                var pos = 0;
                while (pos < 2048)
                {
                    var len = block[pos];
                    if (len == 0 || pos + len > 2048 || len < 34) break;
                    var nameLen = block[pos + 32];
                    if (pos + 33 + nameLen <= 2048)
                    {
                        var rawName = Encoding.ASCII.GetString(block, pos + 33, nameLen);
                        var semi = rawName.IndexOf(';');
                        if (semi >= 0) rawName = rawName[..semi];
                        if (rawName.Equals(segments[s], StringComparison.OrdinalIgnoreCase))
                        {
                            found = new Iso9660SectorReader.IsoFileEntry(
                                BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(pos + 2, 4)),
                                BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(pos + 10, 4)),
                                (block[pos + 25] & 0x02) != 0);
                            break;
                        }
                    }
                    pos += len;
                }
            }
            if (found is null) return null;
            if (s == segments.Length - 1) return found.Value.IsDirectory ? null : found;
            if (!found.Value.IsDirectory) return null;
            currentExtent = found.Value.Extent;
            currentSize = found.Value.Size;
        }
        return null;
    }

    private static byte[] ReadIsoFile(
        Func<uint, byte[]?> readSector, Iso9660SectorReader.IsoFileEntry entry, int maxBytes, CancellationToken ct)
    {
        var toRead = (int)Math.Min(entry.Size, maxBytes);
        var output = new byte[toRead];
        var written = 0;
        var sector = entry.Extent;
        while (written < toRead)
        {
            ct.ThrowIfCancellationRequested();
            var block = readSector(sector++);
            if (block is null) break;
            var copy = Math.Min(2048, toRead - written);
            Buffer.BlockCopy(block, 0, output, written, copy);
            written += copy;
        }
        return written == toRead ? output : output[..written];
    }

    private sealed class CsoBlockReader : IDisposable
    {
        private readonly FileStream _fs;
        private readonly uint _blockSize;
        private readonly byte _align;
        private readonly uint[] _index = [];
        public bool IsValid { get; }

        public CsoBlockReader(string path)
        {
            _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (_fs.Length < 24) return;
            var hdr = new byte[24];
            if (ReadExact(_fs, 0, hdr) < 24 || Encoding.ASCII.GetString(hdr, 0, 4) != "CISO") return;
            var totalBytes = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(8, 8));
            _blockSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(16, 4));
            var version = hdr[20];
            _align = hdr[21];
            if (version != 1 || _blockSize != 2048 || totalBytes == 0) return;

            var totalBlocks = (int)(totalBytes / _blockSize);
            if (totalBlocks <= 0 || totalBlocks > 2_000_000 || 24L + (totalBlocks + 1) * 4L > _fs.Length) return;

            var idxBytes = new byte[(totalBlocks + 1) * 4];
            if (ReadExact(_fs, 24, idxBytes) < idxBytes.Length) return;
            _index = new uint[totalBlocks + 1];
            for (var i = 0; i < _index.Length; i++)
                _index[i] = BinaryPrimitives.ReadUInt32LittleEndian(idxBytes.AsSpan(i * 4, 4));
            IsValid = true;
        }

        public byte[]? ReadSector(uint sectorIndex)
        {
            if (!IsValid || sectorIndex + 1 >= _index.Length) return null;
            var rawStart = _index[sectorIndex];
            var uncompressed = (rawStart & 0x80000000u) != 0;
            var startOffset = (long)(rawStart & 0x7FFFFFFFu) << _align;
            var endOffset = (long)(_index[sectorIndex + 1] & 0x7FFFFFFFu) << _align;
            var rawLen = (int)(endOffset - startOffset);
            if (rawLen <= 0 || startOffset + rawLen > _fs.Length) return null;

            var rawBuf = new byte[rawLen];
            if (ReadExact(_fs, startOffset, rawBuf) < rawLen) return null;
            if (uncompressed)
                return rawBuf.Length >= 2048 ? rawBuf[..2048] : rawBuf;

            using var ms = new MemoryStream(rawBuf);
            using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
            var outBuf = new byte[2048];
            var total = 0;
            while (total < 2048)
            {
                var r = deflate.Read(outBuf, total, 2048 - total);
                if (r == 0) break;
                total += r;
            }
            return total == 2048 ? outBuf : null;
        }

        public void Dispose() => _fs.Dispose();
    }

    private static int ReadExact(FileStream fs, long offset, byte[] buffer)
    {
        fs.Position = offset;
        var total = 0;
        while (total < buffer.Length)
        {
            var r = fs.Read(buffer, total, buffer.Length - total);
            if (r == 0) break;
            total += r;
        }
        return total;
    }

    private static void AppendStreamSliceSync(FileStream fs, long offset, long length, IncrementalHash md5, CancellationToken ct)
    {
        fs.Position = offset;
        var buffer = new byte[65536];
        var remaining = length;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = fs.Read(buffer, 0, toRead);
            if (read == 0) break;
            md5.AppendData(buffer, 0, read);
            remaining -= read;
        }
    }

    [GeneratedRegex(@"BOOT2\s*=\s*cdrom[0-9]*\s*:\s*([^\r\n\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Ps2BootRegex();

    [GeneratedRegex(@"^(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s+(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex GdiTrackLineRegex();
}
