using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Core.Platform;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record RaIndexSyncResult(bool Available, bool UsedCache, int HashCount, string? Notice = null);

public interface IRetroAchievementsHashIndex
{
    Task<RaIndexSyncResult> EnsureConsoleIndexAsync(int consoleId, bool forceRefresh = false, CancellationToken ct = default);
}

public sealed partial class RomScannerService(
    LibraryStore store,
    IRomHashCalculator hashCalculator,
    IRetroAchievementsHashIndex? raIndexService = null)
{
    public async Task<RomScanPreview> ScanFolderAsync(
        RomScanFolder folder,
        EmulatorProfile? emulator,
        bool refreshRaIndex = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!Directory.Exists(folder.FolderPath))
            throw new DirectoryNotFoundException($"No existe la carpeta de ROMs: {folder.FolderPath}");

        var system = EmulationSystemCatalog.FindByKey(folder.SystemKey)
            ?? EmulationSystemCatalog.FindByRaConsoleId(folder.RaConsoleId);
        var consoleId = folder.RaConsoleId > 0 ? folder.RaConsoleId : (system?.RaConsoleId ?? 0);
        var platformName = system?.DisplayName ?? folder.SystemKey;
        var allowedExtensions = EmulationSystemCatalog.ResolveExtensions(folder);

        RaIndexSyncResult raSync = new(false, false, 0);
        if (raIndexService is not null && consoleId > 0)
        {
            progress?.Report($"Comprobando índice de RetroAchievements para {platformName}…");
            raSync = await raIndexService.EnsureConsoleIndexAsync(consoleId, forceRefresh: refreshRaIndex, ct);
        }

        progress?.Report($"Buscando ROMs en {folder.FolderPath}…");
        var allFiles = EnumerateFilesSafely(folder.FolderPath, folder.IncludeSubfolders, ct);

        // 1. Collect files referenced by .m3u playlists and .cue/.gdi/.ccd descriptors so we never import loose tracks or duplicate discs
        var suppressedPaths = new HashSet<string>(FileSystemPaths.Comparer);
        foreach (var file in allFiles)
        {
            var ext = Path.GetExtension(file);
            if (ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
            {
                CollectM3uReferencedFiles(file, suppressedPaths);
            }
            else if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase)
                     || ext.Equals(".gdi", StringComparison.OrdinalIgnoreCase)
                     || ext.Equals(".ccd", StringComparison.OrdinalIgnoreCase))
            {
                CollectDescriptorReferencedFiles(file, suppressedPaths);
            }
        }

        var allExistingMeta = await store.GetAllRomCopyMetadataAsync(ct);
        var existingMeta = new Dictionary<string, RomCopyMetadata>(FileSystemPaths.Comparer);
        foreach (var item in allExistingMeta)
        {
            if (!string.IsNullOrWhiteSpace(item.RomPathNormalized))
                existingMeta[item.RomPathNormalized] = item;
        }
        var existingByHash = allExistingMeta
            .Where(item => item.RaConsoleId == consoleId && !string.IsNullOrWhiteSpace(item.RomHash))
            .GroupBy(item => item.RomHash!.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var retiredPaths = await store.GetRetiredEmulatorRomPathsAsync(ct);
        var exclusions = folder.Id > 0
            ? await store.GetRomFolderExclusionsAsync(folder.Id, ct)
            : [];
        var hasDatForSystem = await store.HasUserDatSourcesForSystemAsync(folder.SystemKey, ct);

        var romFiles = new List<string>();
        var skippedFiles = new List<RomSkippedFile>();
        var skippedTrackFiles = 0;
        foreach (var file in allFiles)
        {
            var ext = Path.GetExtension(file);
            if (!allowedExtensions.Contains(ext))
            {
                skippedFiles.Add(new RomSkippedFile(file, "UnsupportedExtension",
                    LocalizationService.FormatKey("EmulationSkippedUnsupportedExt", string.IsNullOrEmpty(ext) ? "(none)" : ext, platformName)));
                continue;
            }
            if (RomDatCatalogService.MatchesAnyExclusion(file, exclusions))
            {
                skippedFiles.Add(new RomSkippedFile(file, "ExcludedByRule",
                    LocalizationService.Translate("Excluido por regla de carpeta")));
                continue;
            }
            var normalized = LibraryStore.NormalizeRomPath(file);
            if (suppressedPaths.Contains(normalized))
            {
                skippedTrackFiles++;
                skippedFiles.Add(new RomSkippedFile(file, "SuppressedByDescriptor",
                    LocalizationService.TranslateKey("EmulationSkippedSuppressedTrack")));
                continue;
            }
            var info = new FileInfo(file);
            if (info.Exists && info.Length == 0)
            {
                skippedFiles.Add(new RomSkippedFile(file, "EmptyFile",
                    LocalizationService.TranslateKey("EmulationSkippedEmptyFile")));
                continue;
            }
            romFiles.Add(file);
        }

        var candidates = new List<RomScanCandidate>(romFiles.Count);
        var seenInFolder = new HashSet<string>(FileSystemPaths.Comparer);
        var seenHashesInScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < romFiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var romPath = romFiles[i];
            var normalized = LibraryStore.NormalizeRomPath(romPath);
            seenInFolder.Add(normalized);

            var fileInfo = new FileInfo(romPath);
            var fileSize = fileInfo.Exists ? fileInfo.Length : 0;
            var fileModified = fileInfo.Exists ? new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero) : (DateTimeOffset?)null;
            var (cleanTitle, discGroup, discNumber) = RomTitleCleaner.ParseFileName(romPath);
            var isRetired = retiredPaths.Contains(normalized);
            var hasExisting = existingMeta.TryGetValue(normalized, out var cachedMeta);

            progress?.Report($"Analizando {i + 1}/{romFiles.Count}: {cleanTitle}");

            var isUnchangedMeta = hasExisting
                && cachedMeta is not null
                && cachedMeta.ScanFolderId == folder.Id
                && string.Equals(cachedMeta.SystemKey, folder.SystemKey, StringComparison.OrdinalIgnoreCase)
                && cachedMeta.RaConsoleId == consoleId
                && cachedMeta.FileSizeBytes == fileSize
                && cachedMeta.FileModifiedUtc == fileModified
                && (emulator is null || cachedMeta.EmulatorProfileId == emulator.Id || emulator.Id <= 0);

            RomHashResult hashResult;
            if (isUnchangedMeta
                && cachedMeta is not null
                && cachedMeta.RomHashState == RomHashStates.Hashed
                && !string.IsNullOrWhiteSpace(cachedMeta.RomHash))
            {
                hashResult = new RomHashResult(cachedMeta.RomHash, cachedMeta.RomHashAlgorithm ?? "cached", RomHashStates.Hashed,
                    string.IsNullOrWhiteSpace(cachedMeta.ArchiveEntryName) ? null : cachedMeta.ArchiveEntryName);
            }
            else
            {
                hashResult = await hashCalculator.ComputeHashAsync(romPath, consoleId, ct);
            }

            // Offline DAT / MAME -listxml title enrichment when user imported a local DAT (CRC32 + MD5 + SHA-1 + filename)
            UserDatEntry? datMatch = null;
            if (hasDatForSystem)
            {
                string? datCrc = null;
                string? datMd5 = hashResult.Algorithm.StartsWith("rcheevos-raw-", StringComparison.Ordinal)
                    && string.IsNullOrEmpty(hashResult.ArchiveEntryName) ? hashResult.Hash : null;
                string? datSha1 = null;
                var checksums = await RomHashCalculator.ComputeFileChecksumsAsync(romPath, ct: ct);
                if (checksums is not null)
                {
                    datCrc = checksums.Crc32;
                    datMd5 ??= checksums.Md5;
                    datSha1 = checksums.Sha1;
                }
                datMatch = await store.FindUserDatMatchAsync(folder.SystemKey, Path.GetFileName(romPath), crc32: datCrc, md5: datMd5, sha1: datSha1, ct: ct);
            }
            if (datMatch is not null)
            {
                if (datMatch.IsBios)
                {
                    skippedFiles.Add(new RomSkippedFile(romPath, "DatBiosEntry",
                        LocalizationService.Translate("Omitido: archivo de BIOS/sistema según DAT local")));
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(datMatch.Title))
                    cleanTitle = datMatch.Title;
            }

            var raMatchState = RomRaMatchStates.Unmatched;
            string? raGameId = null;
            string? raTitle = null;
            string? raCoverUrl = null;
            var raAchievements = 0;

            if (hashResult.State == RomHashStates.Hashed && !string.IsNullOrWhiteSpace(hashResult.Hash) && consoleId > 0)
            {
                var matches = await store.LookupRetroAchievementsByHashAsync(consoleId, hashResult.Hash, ct);
                var distinctGames = matches.GroupBy(item => item.RaGameId, StringComparer.Ordinal).Select(g => g.First()).ToArray();
                if (distinctGames.Length == 1)
                {
                    var match = distinctGames[0];
                    raGameId = match.RaGameId;
                    raTitle = match.Title;
                    raCoverUrl = match.BoxArtUrl ?? match.ImageIconUrl;
                    raAchievements = match.NumAchievements;
                    raMatchState = match.NumAchievements > 0 ? RomRaMatchStates.AutoMatched : RomRaMatchStates.NoSet;
                }
                else if (distinctGames.Length > 1)
                {
                    raMatchState = RomRaMatchStates.Ambiguous;
                }
            }

            RomScanChangeKind changeKind;
            if (isRetired)
            {
                changeKind = RomScanChangeKind.Retired;
            }
            else if (hasExisting)
            {
                var raUnchanged = cachedMeta?.RaMatchState == RomRaMatchStates.UserConfirmed
                    || (string.Equals(cachedMeta?.RaGameId, raGameId, StringComparison.Ordinal)
                        && string.Equals(cachedMeta?.RaMatchState, raMatchState, StringComparison.Ordinal));
                changeKind = isUnchangedMeta && raUnchanged
                    ? RomScanChangeKind.Unchanged
                    : RomScanChangeKind.Updated;
            }
            else if (!string.IsNullOrWhiteSpace(hashResult.Hash))
            {
                var normalizedHash = hashResult.Hash.ToLowerInvariant();
                if (!seenHashesInScan.Add(normalizedHash))
                {
                    changeKind = RomScanChangeKind.Duplicate;
                }
                else if (existingByHash.TryGetValue(normalizedHash, out var matchedExisting))
                {
                    changeKind = matchedExisting.Any(m => Path.IsPathFullyQualified(m.RomPathNormalized) && !File.Exists(m.RomPathNormalized))
                        ? RomScanChangeKind.Moved
                        : RomScanChangeKind.Duplicate;
                }
                else
                {
                    changeKind = RomScanChangeKind.New;
                }
            }
            else
            {
                changeKind = RomScanChangeKind.New;
            }

            candidates.Add(new RomScanCandidate(
                romPath,
                normalized,
                cleanTitle,
                Path.GetFileName(romPath),
                folder.SystemKey,
                consoleId,
                platformName,
                fileSize,
                fileModified,
                discGroup,
                discNumber,
                hashResult.ArchiveEntryName,
                hashResult.Hash,
                hashResult.Algorithm,
                hashResult.State,
                raMatchState,
                raGameId,
                raTitle,
                raCoverUrl,
                raAchievements,
                IsAlreadyInLibrary: hasExisting,
                IsRetired: isRetired,
                Diagnostic: hashResult.Diagnostic,
                ChangeKind: changeKind));
        }

        var missingExisting = folder.Id > 0
            ? existingMeta.Values.Count(meta => meta.ScanFolderId == folder.Id && !seenInFolder.Contains(meta.RomPathNormalized))
            : 0;

        return new RomScanPreview(folder, emulator, candidates, skippedTrackFiles, missingExisting, raSync.UsedCache, raSync.Notice, skippedFiles);
    }

    public async Task<RomImportReport> ScanAndImportFolderAsync(
        RomScanFolder folder,
        EmulatorProfile? emulator = null,
        bool refreshRaIndex = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!Directory.Exists(folder.FolderPath))
            throw new DirectoryNotFoundException($"No existe la carpeta de ROMs: {folder.FolderPath}");
        if (emulator is null)
        {
            var emulators = await store.GetEmulatorProfilesAsync(ct);
            emulator = EmulatorPresetCatalog.FindBestEmulatorForSystem(emulators, folder.SystemKey, folder.EmulatorProfileId)
                ?? throw new InvalidOperationException("No hay un emulador configurado para este sistema.");
        }
        var preview = await ScanFolderAsync(folder, emulator, refreshRaIndex, progress, ct);
        return await store.ImportScannedRomsAsync(folder, emulator, preview.Candidates, markMissingInFolder: true, ct);
    }

    public async Task<RomImportReport> ScanAndImportAllEnabledFoldersAsync(
        bool refreshRaIndex = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var folders = (await store.GetRomScanFoldersAsync(ct)).Where(item => item.IsEnabled).ToArray();
        var emulators = await store.GetEmulatorProfilesAsync(ct);
        var added = 0; var updated = 0; var relocated = 0; var missing = 0; var retired = 0; var raLinked = 0; var total = 0; var unchanged = 0;

        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder.FolderPath)) continue;
            var emulator = EmulatorPresetCatalog.FindBestEmulatorForSystem(emulators, folder.SystemKey, folder.EmulatorProfileId);
            if (emulator is null) continue;

            var preview = await ScanFolderAsync(folder, emulator, refreshRaIndex, progress, ct);
            var report = await store.ImportScannedRomsAsync(folder, emulator, preview.Candidates, markMissingInFolder: true, ct);
            added += report.Added;
            updated += report.Updated;
            relocated += report.Relocated;
            missing += report.MarkedMissing;
            retired += report.SkippedRetired;
            raLinked += report.RaLinked;
            total += report.TotalProcessed;
            unchanged += report.Unchanged;
        }

        return new RomImportReport(added, updated, relocated, missing, retired, raLinked, total, unchanged);
    }

    private static List<string> EnumerateFilesSafely(string rootFolder, bool includeSubfolders, CancellationToken ct)
    {
        var files = new List<string>();
        var visitedDirs = new HashSet<string>(FileSystemPaths.Comparer);
        var pending = new Stack<string>();
        pending.Push(rootFolder);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();
            string fullCurrent;
            try { fullCurrent = Path.GetFullPath(current); }
            catch (Exception) { continue; }
            if (!visitedDirs.Add(fullCurrent)) continue;

            try
            {
                var attrs = File.GetAttributes(fullCurrent);
                if (attrs.HasFlag(FileAttributes.ReparsePoint) && !string.Equals(fullCurrent, Path.GetFullPath(rootFolder), FileSystemPaths.Comparison))
                    continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }

            try
            {
                foreach (var file in Directory.EnumerateFiles(fullCurrent, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var fAttrs = File.GetAttributes(file);
                        if (fAttrs.HasFlag(FileAttributes.Hidden) || fAttrs.HasFlag(FileAttributes.System) || fAttrs.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        files.Add(file);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }

            if (!includeSubfolders) continue;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(fullCurrent, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var dAttrs = File.GetAttributes(sub);
                        if (dAttrs.HasFlag(FileAttributes.Hidden) || dAttrs.HasFlag(FileAttributes.System) || dAttrs.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        pending.Push(sub);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }

        files.Sort(FileSystemPaths.Comparer);
        return files;
    }

    private static void CollectM3uReferencedFiles(string m3uPath, HashSet<string> suppressed)
    {
        var dir = Path.GetDirectoryName(m3uPath) ?? "";
        try
        {
            foreach (var line in File.ReadLines(m3uPath))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var resolved = Path.IsPathRooted(trimmed) ? trimmed : Path.GetFullPath(Path.Combine(dir, trimmed));
                suppressed.Add(LibraryStore.NormalizeRomPath(resolved));
                if (Path.GetExtension(resolved).Equals(".cue", StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
                    CollectDescriptorReferencedFiles(resolved, suppressed);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void CollectDescriptorReferencedFiles(string descriptorPath, HashSet<string> suppressed)
    {
        var dir = Path.GetDirectoryName(descriptorPath) ?? "";
        var ext = Path.GetExtension(descriptorPath);
        try
        {
            if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in File.ReadLines(descriptorPath))
                {
                    var match = CueFileLineRegex().Match(line.Trim());
                    if (!match.Success) continue;
                    var rel = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    var resolved = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(dir, rel));
                    suppressed.Add(LibraryStore.NormalizeRomPath(resolved));
                }
            }
            else if (ext.Equals(".gdi", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in File.ReadLines(descriptorPath).Skip(1))
                {
                    var match = GdiFileLineRegex().Match(line.Trim());
                    if (!match.Success) continue;
                    var rel = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    var resolved = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(dir, rel));
                    suppressed.Add(LibraryStore.NormalizeRomPath(resolved));
                }
            }
            else if (ext.Equals(".ccd", StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.ChangeExtension(descriptorPath, null);
                foreach (var companion in new[] { ".img", ".sub", ".bin" })
                    suppressed.Add(LibraryStore.NormalizeRomPath(stem + companion));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"^FILE\s+(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex CueFileLineRegex();

    [GeneratedRegex(@"^\d+\s+\d+\s+\d+\s+\d+\s+(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex GdiFileLineRegex();
}
