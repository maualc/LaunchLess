using SharpCompress.Archives;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record ExtractedRomResult(
    string ExtractedFilePath,
    string SourceArchivePath,
    string EntryName,
    bool WasFromCache);

/// <summary>
/// Safe sandboxed ROM archive extractor for .zip and .7z powered 100% by managed .NET + SharpCompress (MIT).
/// Enforces pre-extraction zip-slip path containment, maximum extracted size limits, and LRU cache trimming.
/// </summary>
public sealed class RomArchiveExtractorService
{
    public const long DefaultMaxExtractBytes = 2L * 1024 * 1024 * 1024;
    public const long DefaultCacheQuotaBytes = 4L * 1024 * 1024 * 1024;

    private readonly string _cacheRoot;
    private readonly long _maxExtractBytes;
    private readonly long _cacheQuotaBytes;

    public RomArchiveExtractorService(
        string? cacheRoot = null,
        long maxExtractBytes = DefaultMaxExtractBytes,
        long cacheQuotaBytes = DefaultCacheQuotaBytes)
    {
        _cacheRoot = string.IsNullOrWhiteSpace(cacheRoot)
            ? Path.Combine(Path.GetTempPath(), "LaunchLess", "RomCache")
            : Path.GetFullPath(cacheRoot);
        _maxExtractBytes = maxExtractBytes;
        _cacheQuotaBytes = cacheQuotaBytes;
    }

    public string CacheRoot => _cacheRoot;

    public static bool IsCompressedRomArchive(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".7z", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldExtractBeforeLaunch(string romPath, string? presetKey, bool? profileExtractOverride = null)
    {
        if (!IsCompressedRomArchive(romPath)) return false;
        if (profileExtractOverride is { } explicitSetting) return explicitSetting;
        var preset = EmulatorPresetCatalog.FindByKey(presetKey);
        return preset is not null && !preset.SupportsCompressedRoms;
    }

    public static bool IsUnsafeArchiveEntryPath(string? entryKey)
    {
        if (string.IsNullOrWhiteSpace(entryKey)) return true;
        if (entryKey.IndexOf('\0') >= 0) return true;
        var normalized = entryKey.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || normalized.StartsWith("~/", StringComparison.Ordinal)) return true;
        if (normalized.Length >= 2 && char.IsLetter(normalized[0]) && normalized[1] == ':') return true;
        foreach (var segment in normalized.Split('/'))
        {
            if (segment == "..") return true;
        }
        return false;
    }

    public async Task<ExtractedRomResult> ExtractPrimaryRomAsync(
        string archivePath,
        string? systemKey = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new FileNotFoundException("No se encontró el archivo comprimido de la ROM.", archivePath);

        var ext = Path.GetExtension(archivePath);
        var info = new FileInfo(archivePath);
        var cacheKey = ComputeCacheKey(archivePath, info.Length, info.LastWriteTimeUtc);
        var targetDir = Path.Combine(_cacheRoot, cacheKey);
        Directory.CreateDirectory(targetDir);

        var preferredExts = EmulationSystemCatalog.FindByKey(systemKey)?.Extensions
            .Where(e => !e.Equals(".zip", StringComparison.OrdinalIgnoreCase) && !e.Equals(".7z", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var existing = FindBestExtractedFile(targetDir, preferredExts);
        if (existing is not null)
        {
            try { File.SetLastAccessTimeUtc(existing, DateTime.UtcNow); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppDiagnosticsLog.Warning("RomArchiveExtractor", "Could not update cache touch time", ex); }
            return new ExtractedRomResult(existing, archivePath, Path.GetFileName(existing), WasFromCache: true);
        }

        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var extracted = await ExtractZipSafelyAsync(archivePath, targetDir, preferredExts, ct).ConfigureAwait(false);
            TrimCacheLru(cacheKey);
            return extracted;
        }

        if (ext.Equals(".7z", StringComparison.OrdinalIgnoreCase))
        {
            var extracted = await ExtractSevenZipManagedAsync(archivePath, targetDir, preferredExts, ct).ConfigureAwait(false);
            TrimCacheLru(cacheKey);
            return extracted;
        }

        throw new NotSupportedException($"Formato de archivo comprimido no soportado: {ext}");
    }

    private async Task<ExtractedRomResult> ExtractZipSafelyAsync(
        string zipPath,
        string targetDir,
        HashSet<string> preferredExts,
        CancellationToken ct)
    {
        var fullTargetDir = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (IsUnsafeArchiveEntryPath(entry.FullName))
                throw new InvalidDataException("Ruta peligrosa detectada dentro del archivo comprimido (zip-slip bloqueado).");
        }

        var candidate = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name) && e.Length > 0)
            .Where(e => !IsIgnoredMetadataFile(e.Name))
            .OrderByDescending(e => preferredExts.Contains(Path.GetExtension(e.Name)))
            .ThenByDescending(e => e.Length)
            .FirstOrDefault()
            ?? throw new InvalidDataException("El archivo .zip no contiene ninguna ROM válida.");

        if (candidate.Length > _maxExtractBytes)
            throw new InvalidDataException($"La ROM dentro del .zip supera el límite de extracción ({_maxExtractBytes / (1024 * 1024)} MiB).");

        var safeFileName = ValidateSafeDestinationFileName(candidate.Name, targetDir, fullTargetDir, out var destination);
        await CopyBoundedStreamAsync(() => candidate.Open(), destination, ct).ConfigureAwait(false);
        return new ExtractedRomResult(destination, zipPath, candidate.FullName, WasFromCache: false);
    }

    private async Task<ExtractedRomResult> ExtractSevenZipManagedAsync(
        string archivePath,
        string targetDir,
        HashSet<string> preferredExts,
        CancellationToken ct)
    {
        var fullTargetDir = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        using var archive = ArchiveFactory.OpenArchive(archivePath);
        var fileEntries = new List<IArchiveEntry>();
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory) continue;
            if (IsUnsafeArchiveEntryPath(entry.Key))
                throw new InvalidDataException("Ruta peligrosa detectada dentro del archivo .7z (zip-slip bloqueado).");
            fileEntries.Add(entry);
        }

        var candidate = fileEntries
            .Where(e => !string.IsNullOrEmpty(e.Key) && e.Size > 0)
            .Where(e => !IsIgnoredMetadataFile(Path.GetFileName(e.Key!.Replace('\\', '/'))))
            .OrderByDescending(e => preferredExts.Contains(Path.GetExtension(e.Key!)))
            .ThenByDescending(e => e.Size)
            .FirstOrDefault()
            ?? throw new InvalidDataException("El archivo .7z no contiene ninguna ROM válida.");

        if (candidate.Size > _maxExtractBytes)
            throw new InvalidDataException($"La ROM dentro del .7z supera el límite de extracción ({_maxExtractBytes / (1024 * 1024)} MiB).");

        var entryKey = candidate.Key!.Replace('\\', '/');
        _ = ValidateSafeDestinationFileName(Path.GetFileName(entryKey), targetDir, fullTargetDir, out var destination);
        await CopyBoundedStreamAsync(() => candidate.OpenEntryStream(), destination, ct).ConfigureAwait(false);
        return new ExtractedRomResult(destination, archivePath, candidate.Key!, WasFromCache: false);
    }

    private string ValidateSafeDestinationFileName(string rawName, string targetDir, string fullTargetDir, out string destination)
    {
        var safeFileName = Path.GetFileName(rawName);
        if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName is "." or ".." || safeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("El nombre de entrada del archivo comprimido no es válido.");

        destination = Path.GetFullPath(Path.Combine(targetDir, safeFileName));
        if (!destination.StartsWith(fullTargetDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Ruta peligrosa detectada dentro del archivo comprimido (zip-slip bloqueado).");
        return safeFileName;
    }

    private async Task CopyBoundedStreamAsync(Func<Stream> openSource, string destination, CancellationToken ct)
    {
        long written = 0;
        var tempFile = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var src = openSource())
            await using (var dst = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > _maxExtractBytes)
                        throw new InvalidDataException("La descompresión superó el tamaño máximo permitido.");
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            File.Move(tempFile, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch (IOException) { }
            }
        }
    }

    /// <summary>Managed SharpCompress is always available; kept for diagnostics compatibility.</summary>
    public static bool HasManagedSevenZipSupport => true;

    private static string? FindBestExtractedFile(string targetDir, HashSet<string> preferredExts)
    {
        if (!Directory.Exists(targetDir)) return null;
        return Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories)
            .Where(f => !IsIgnoredMetadataFile(Path.GetFileName(f)))
            .Select(f => new FileInfo(f))
            .Where(fi => fi.Exists && fi.Length > 0)
            .OrderByDescending(fi => preferredExts.Contains(fi.Extension))
            .ThenByDescending(fi => fi.Length)
            .Select(fi => fi.FullName)
            .FirstOrDefault();
    }

    public void TrimCacheLru(string? protectedFolderName = null)
    {
        if (!Directory.Exists(_cacheRoot)) return;
        try
        {
            var dirs = Directory.EnumerateDirectories(_cacheRoot)
                .Select(d =>
                {
                    var files = Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)
                        .Select(f => new FileInfo(f))
                        .Where(fi => fi.Exists)
                        .ToArray();
                    var total = files.Sum(fi => fi.Length);
                    var lastAccess = files.Length > 0 ? files.Max(fi => fi.LastAccessTimeUtc) : Directory.GetLastWriteTimeUtc(d);
                    return (Path: d, Name: Path.GetFileName(d), Size: total, LastAccess: lastAccess);
                })
                .OrderByDescending(x => x.LastAccess)
                .ToList();

            long running = dirs.Sum(d => d.Size);
            for (var i = dirs.Count - 1; i >= 0 && running > _cacheQuotaBytes; i--)
            {
                if (!string.IsNullOrEmpty(protectedFolderName)
                    && dirs[i].Name.Equals(protectedFolderName, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    Directory.Delete(dirs[i].Path, recursive: true);
                    running -= dirs[i].Size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppDiagnosticsLog.Warning("RomArchiveExtractor", $"Could not trim cache dir '{dirs[i].Path}'", ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLog.Warning("RomArchiveExtractor", "Could not enumerate ROM cache for LRU trim", ex);
        }
    }

    private static bool IsIgnoredMetadataFile(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".diz", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeCacheKey(string path, long size, DateTime lastWriteUtc)
    {
        var input = $"{Path.GetFullPath(path).ToLowerInvariant()}|{size}|{lastWriteUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16].ToLowerInvariant();
    }
}
