using LaunchLess.Desktop.Models.Plugins;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed record PluginInstallOutcome(
    PluginManifest Manifest,
    string InstallDirectory,
    string PackageHashSha256,
    bool WasUpgrade);

public sealed class PluginPackageInstaller(string pluginsRoot)
{
    public const long MaxArchiveBytes = 50L * 1024 * 1024;
    public const long MaxExpandedBytes = 100L * 1024 * 1024;
    public const int MaxEntries = 500;

    private readonly string _pluginsRoot = Path.GetFullPath(pluginsRoot);

    public string PluginsRoot => _pluginsRoot;

    public async Task<PluginInstallOutcome> InstallFromPackageAsync(string packagePath, CancellationToken ct = default)
    {
        var fullSource = Path.GetFullPath(packagePath);
        if (!File.Exists(fullSource))
            throw new FileNotFoundException("No se encontró el paquete de plugin seleccionado.", fullSource);
        if (IsReparsePoint(fullSource))
            throw new InvalidDataException("No se permiten enlaces simbólicos como paquetes de plugin.");
        var fileInfo = new FileInfo(fullSource);
        if (fileInfo.Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("El paquete supera el límite de 50 MB o está vacío.");

        Directory.CreateDirectory(_pluginsRoot);
        if (IsReparsePoint(_pluginsRoot))
            throw new InvalidDataException("La carpeta de plugins no puede ser un enlace simbólico.");

        var stagingDir = Path.Combine(_pluginsRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        try
        {
            await ExtractZipSafelyAsync(fullSource, stagingDir, ct);
            var contentRoot = ResolveExtractedRoot(stagingDir);
            return await FinalizeInstallFromDirectoryAsync(contentRoot, ct);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    public async Task<PluginInstallOutcome> InstallFromFolderAsync(string sourceFolder, CancellationToken ct = default)
    {
        var fullSource = Path.GetFullPath(sourceFolder);
        if (!Directory.Exists(fullSource) || IsReparsePoint(fullSource))
            throw new InvalidDataException("La carpeta de plugin seleccionada no es válida.");

        Directory.CreateDirectory(_pluginsRoot);
        var stagingDir = Path.Combine(_pluginsRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        try
        {
            CopyDirectorySafely(fullSource, stagingDir, ct);
            return await FinalizeInstallFromDirectoryAsync(stagingDir, ct);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    public void Uninstall(string pluginId)
    {
        if (!PluginManifestValidator.IsSafeRelativePath(pluginId))
            throw new InvalidDataException("Identificador de plugin no válido.");
        var target = PluginManifestValidator.ResolveContainedPath(_pluginsRoot, pluginId);
        if (target is null || !Directory.Exists(target) || IsReparsePoint(target)) return;
        Directory.Delete(target, recursive: true);
    }

    public static string ComputeDirectoryManifestHash(string pluginDirectory)
    {
        var manifestPath = Path.Combine(pluginDirectory, PluginManifestValidator.ManifestFileName);
        if (!File.Exists(manifestPath)) return string.Empty;
        var bytes = File.ReadAllBytes(manifestPath);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private async Task<PluginInstallOutcome> FinalizeInstallFromDirectoryAsync(string stagedContentRoot, CancellationToken ct)
    {
        var manifestPath = Path.Combine(stagedContentRoot, PluginManifestValidator.ManifestFileName);
        if (!File.Exists(manifestPath) || IsReparsePoint(manifestPath))
            throw new InvalidDataException("El paquete no contiene un archivo plugin.json en su raíz.");

        var json = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct);
        var validation = PluginManifestValidator.ParseAndValidate(json, stagedContentRoot);
        if (!validation.IsValid || validation.Manifest is null)
            throw new InvalidDataException(validation.ErrorMessage ?? "El manifiesto del plugin no es válido.");

        var manifest = validation.Manifest;
        var destination = PluginManifestValidator.ResolveContainedPath(_pluginsRoot, manifest.Id)
            ?? throw new InvalidDataException("Identificador de plugin fuera de la carpeta autorizada.");

        var wasUpgrade = Directory.Exists(destination);
        var backupDir = Path.Combine(_pluginsRoot, ".backup-" + manifest.Id + "-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (wasUpgrade)
            {
                if (IsReparsePoint(destination))
                    throw new InvalidDataException("La carpeta destino del plugin es un enlace simbólico.");
                Directory.Move(destination, backupDir);
            }

            Directory.Move(stagedContentRoot, destination);
            TryDeleteDirectory(backupDir);
            var hash = ComputeDirectoryManifestHash(destination);
            return new PluginInstallOutcome(manifest, destination, hash, wasUpgrade);
        }
        catch
        {
            TryDeleteDirectory(destination);
            if (Directory.Exists(backupDir))
            {
                try { Directory.Move(backupDir, destination); }
                catch (Exception rollbackError) { AppDiagnosticsLog.Warning("Plugins", "Plugin install rollback failed", rollbackError); }
            }
            throw;
        }
    }

    private static async Task ExtractZipSafelyAsync(string zipPath, string destinationRoot, CancellationToken ct)
    {
        await using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxEntries)
            throw new InvalidDataException($"El paquete contiene demasiados archivos (máximo {MaxEntries}).");

        long totalExpanded = 0;
        var rootFull = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var buffer = new byte[64 * 1024];

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var normalized = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(normalized)) continue;
            if (Path.IsPathRooted(normalized) || normalized.Contains(':'))
                throw new InvalidDataException($"Ruta no permitida dentro del paquete: '{entry.FullName}'.");

            // Reject Unix symlinks encoded in external attributes (0xA000).
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("El paquete contiene enlaces simbólicos no permitidos.");

            var targetPath = Path.GetFullPath(Path.Combine(rootFull, normalized));
            if (!targetPath.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Ruta fuera del destino permitido (zip-slip): '{entry.FullName}'.");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await using var input = entry.Open();
            await using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                totalExpanded += read;
                if (totalExpanded > MaxExpandedBytes)
                    throw new InvalidDataException("El contenido descomprimido del plugin supera el límite de 100 MB.");
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
    }

    private static string ResolveExtractedRoot(string stagingDir)
    {
        if (File.Exists(Path.Combine(stagingDir, PluginManifestValidator.ManifestFileName)))
            return stagingDir;

        var topDirs = Directory.GetDirectories(stagingDir);
        var topFiles = Directory.GetFiles(stagingDir);
        if (topDirs.Length == 1 && topFiles.Length == 0
            && File.Exists(Path.Combine(topDirs[0], PluginManifestValidator.ManifestFileName)))
            return topDirs[0];

        return stagingDir;
    }

    private static void CopyDirectorySafely(string sourceDir, string destDir, CancellationToken ct)
    {
        var count = 0;
        long totalBytes = 0;
        var rootSource = Path.GetFullPath(sourceDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(rootSource, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparsePoint(entry))
                throw new InvalidDataException("La carpeta del plugin contiene enlaces simbólicos no permitidos.");

            var relative = Path.GetRelativePath(rootSource, entry);
            var target = Path.Combine(destDir, relative);
            if (Directory.Exists(entry))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            count++;
            if (count > MaxEntries)
                throw new InvalidDataException($"La carpeta del plugin supera el máximo de {MaxEntries} archivos.");

            var info = new FileInfo(entry);
            totalBytes += info.Length;
            if (totalBytes > MaxExpandedBytes)
                throw new InvalidDataException("La carpeta del plugin supera el límite de 100 MB.");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(entry, target, overwrite: false);
        }
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLog.Warning("Plugins", "Failed to clean temporary plugin directory", error);
        }
    }
}
