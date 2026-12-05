using System.Diagnostics;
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
/// Safe sandboxed ROM archive extractor for .zip (native managed) and .7z (via system 7z/7za/tar when present).
/// Enforces strict zip-slip path containment, maximum extracted size limits, and LRU cache trimming.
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

    public static bool ShouldExtractBeforeLaunch(string romPath, string? presetKey)
    {
        if (!IsCompressedRomArchive(romPath)) return false;
        var preset = EmulatorPresetCatalog.FindByKey(presetKey);
        return preset is not null && !preset.SupportsCompressedRoms;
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

        // Reuse existing cached extraction when intact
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
            var extracted = await ExtractSevenZipViaSystemToolAsync(archivePath, targetDir, preferredExts, ct).ConfigureAwait(false);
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
        var candidate = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name) && e.Length > 0)
            .Where(e => !IsIgnoredMetadataFile(e.Name))
            .OrderByDescending(e => preferredExts.Contains(Path.GetExtension(e.Name)))
            .ThenByDescending(e => e.Length)
            .FirstOrDefault()
            ?? throw new InvalidDataException("El archivo .zip no contiene ninguna ROM válida.");

        if (candidate.Length > _maxExtractBytes)
            throw new InvalidDataException($"La ROM dentro del .zip supera el límite de extracción ({_maxExtractBytes / (1024 * 1024)} MiB).");

        var safeFileName = Path.GetFileName(candidate.Name);
        if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("El nombre de entrada del archivo .zip no es válido.");

        var destination = Path.GetFullPath(Path.Combine(targetDir, safeFileName));
        if (!destination.StartsWith(fullTargetDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Ruta peligrosa detectada dentro del archivo comprimido (zip-slip bloqueado).");

        long written = 0;
        await using (var src = candidate.Open())
        await using (var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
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

        return new ExtractedRomResult(destination, zipPath, candidate.FullName, WasFromCache: false);
    }

    private async Task<ExtractedRomResult> ExtractSevenZipViaSystemToolAsync(
        string archivePath,
        string targetDir,
        HashSet<string> preferredExts,
        CancellationToken ct)
    {
        var tool = LocateSevenZipTool();
        if (tool is null)
            throw new InvalidOperationException("No se encontró 7-Zip ni tar del sistema para extraer archivos .7z.");

        var psi = new ProcessStartInfo(tool.Value.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (tool.Value.IsTar)
        {
            psi.ArgumentList.Add("-xf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(targetDir);
        }
        else
        {
            psi.ArgumentList.Add("e");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add($"-o{targetDir}");
            psi.ArgumentList.Add(archivePath);
        }

        using var process = Process.Start(psi) ?? throw new IOException("No se pudo iniciar el extractor .7z del sistema.");
        var stdErr = process.StandardError.ReadToEndAsync(ct);
        var stdOut = process.StandardOutput.ReadToEndAsync(ct);
        await Task.WhenAll(stdOut, stdErr, process.WaitForExitAsync(ct)).ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new IOException($"Error al extraer .7z (código {process.ExitCode}): {(await stdErr.ConfigureAwait(false)).Trim()}");

        var fullTargetDir = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var best = FindBestExtractedFile(targetDir, preferredExts);
        if (best is null || !Path.GetFullPath(best).StartsWith(fullTargetDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("No se encontró ninguna ROM válida tras extraer el archivo .7z.");

        var fi = new FileInfo(best);
        if (fi.Length > _maxExtractBytes)
        {
            try { File.Delete(best); } catch (IOException ex) { AppDiagnosticsLog.Warning("RomArchiveExtractor", "Cleanup oversize 7z failed", ex); }
            throw new InvalidDataException("La ROM extraída del .7z supera el límite permitido.");
        }

        return new ExtractedRomResult(best, archivePath, Path.GetFileName(best), WasFromCache: false);
    }

    public static (string Executable, bool IsTar)? LocateSevenZipTool()
    {
        if (OperatingSystem.IsWindows())
        {
            string[] candidates =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe")
            ];
            foreach (var c in candidates)
                if (File.Exists(c)) return (c, false);

            var sysTar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            if (File.Exists(sysTar)) return (sysTar, true);
        }
        else
        {
            foreach (var name in new[] { "7zz", "7z", "7za" })
            {
                var found = FindOnPath(name);
                if (found is not null) return (found, false);
            }
        }
        return null;
    }

    private static string? FindOnPath(string binary)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, binary);
            if (File.Exists(full)) return full;
        }
        return null;
    }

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
