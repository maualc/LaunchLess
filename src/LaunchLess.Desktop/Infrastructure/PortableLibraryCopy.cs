using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Infrastructure;

internal static class PortableLibraryCopy
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico", ".svg", ".avif",
        ".mp4", ".webm", ".mkv", ".mov", ".mp3", ".wav", ".ogg", ".flac", ".m4a", ".opus"
    };

    private static readonly string[] RequiredProgramFiles =
    [
        "LaunchLess.exe", "SDL3.dll",
        "engines/legendary.exe", "engines/gogdl.exe", "engines/nile.exe"
    ];

    private static readonly string[] ShippedProgramFiles =
    [
        "launchless.ico", "AVATARS-THIRD-PARTY.md", "THEMES-THIRD-PARTY.md", "AUDIO-THIRD-PARTY.md",
        "SDL3-LICENSE.txt", "HtmlAgilityPack-LICENSE.txt",
        "engines/THIRD_PARTY.md", "engines/LEGENDARY-GPL-3.0.txt", "engines/GOGDL-GPL-3.0.txt", "engines/NILE-GPL-3.0.txt",
        "Assets/VideoPlayer/index.html", "Assets/VideoPlayer/player.css", "Assets/VideoPlayer/player.js",
        "Assets/VideoPlayer/dash.all.min.js", "Assets/VideoPlayer/dash.all.min.js.LICENSE.txt",
        "Assets/VideoPlayer/DASHJS-LICENSE.md", "Assets/VideoPlayer/DASHJS-VERSION.txt",
        "LaunchLess.deps.json", "LaunchLess.runtimeconfig.json", "LaunchLess.PluginSdk.dll", "es-ES/LaunchLess.resources.dll"
    ];

    internal static async Task<string> CreateAsync(
        string programRoot, string destinationParent, ProfileDirectory? library, bool archive, CancellationToken ct,
        IProgress<int>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var program = Path.GetFullPath(programRoot);
        var parent = Path.GetFullPath(destinationParent);
        if (!Directory.Exists(parent) || IsLink(parent) || ContainsPath(program, parent)
            || library is not null && ContainsPath(library.Root, parent))
            throw new InvalidOperationException(Services.LocalizationService.TranslateKey("PortableDestinationInvalid"));

        var package = AvailablePackagePath(parent);
        var workspace = Path.Combine(parent, ".launchless-portable-" + Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(workspace, "package");
        try
        {
            progress?.Report(0);
            Directory.CreateDirectory(payload);
            var programFiles = await GetProgramFilesAsync(program, payload, ct);
            var profiles = library is null ? [] : await PrepareProfileCopiesAsync(library, payload, package, ct);
            var pluginFiles = library is null ? [] : CollectPluginFiles(library.Root, payload, ct);
            var copyLimit = archive ? 50 : 99;
            var copying = new CopyProgress(progress, 0, copyLimit,
                programFiles.Sum(file => file.Source.Length)
                + pluginFiles.Sum(file => file.Source.Length)
                + profiles.Sum(profile =>
                    profile.Database.Source.Length + profile.Media.Sum(file => file.Source.Length)));
            foreach (var file in programFiles) await CopyFileAsync(file, copying, ct);
            foreach (var file in pluginFiles) await CopyFileAsync(file, copying, ct);
            if (library is not null) await CopyProfilesAsync(library.Root, payload, package, profiles, copying, ct);
            await File.WriteAllTextAsync(Path.Combine(payload, AppDataPaths.PortableMarker), "LaunchLess Portable", ct);

            string result;
            if (archive)
            {
                var pendingZip = Path.Combine(workspace, "package.zip");
                await WriteArchiveAsync(payload, pendingZip, progress, copyLimit, ct);
                ct.ThrowIfCancellationRequested();
                result = package + ".zip";
                File.Move(pendingZip, result);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                result = package;
                Directory.Move(payload, result);
            }
            progress?.Report(100);
            return result;
        }
        finally
        {
            if (Directory.Exists(workspace) && ContainsPath(parent, workspace) && !IsLink(workspace))
            {
                try { Directory.Delete(workspace, recursive: true); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static string AvailablePackagePath(string parent)
    {
        var path = Path.Combine(parent, "LaunchLess-Portable");
        for (var copy = 2; Path.Exists(path) || Path.Exists(path + ".zip"); copy++)
            path = Path.Combine(parent, FormattableString.Invariant($"LaunchLess-Portable ({copy})"));
        return path;
    }

    private static async Task<CopyFile[]> GetProgramFilesAsync(string program, string payload, CancellationToken ct)
    {
        var files = new Dictionary<string, CopyFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in RequiredProgramFiles)
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(Path.Combine(program, name));
            if (!file.Exists || IsLink(file.FullName) || file.Length == 0)
                throw new IOException(Services.LocalizationService.FormatKey("PortableProgramMissing", name));
            var target = Path.GetFullPath(Path.Combine(payload, name));
            files.Add(target, new(file, target));
        }

        foreach (var name in ShippedProgramFiles)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(program, name);
            var target = Path.GetFullPath(Path.Combine(payload, name));
            if (File.Exists(path) && !IsLink(path)) files.TryAdd(target, new(new FileInfo(path), target));
        }

        AddProgramFiles(program, payload, "Assets/Audio/Ambient", "*.mp3", files, ct);
        AddProgramFiles(program, payload, "engines/sources", "*-source.zip", files, ct);
        // The development build lays out dependencies separately. The published executable contains them.
        if (File.Exists(Path.Combine(program, "LaunchLess.runtimeconfig.json")))
            await AddRuntimeFilesAsync(program, payload, files, ct);
        return files.Values.ToArray();
    }

    private static async Task AddRuntimeFilesAsync(string program, string payload, Dictionary<string, CopyFile> programFiles, CancellationToken ct)
    {
        await using var input = File.OpenRead(Path.Combine(program, "LaunchLess.deps.json"));
        using var deps = await JsonDocument.ParseAsync(input, cancellationToken: ct);
        var target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in deps.RootElement.GetProperty("targets").GetProperty(target).EnumerateObject())
        {
            foreach (var group in new[] { "runtime", "native", "resources", "runtimeTargets" })
            {
                if (!library.Value.TryGetProperty(group, out var assets)) continue;
                foreach (var asset in assets.EnumerateObject())
                {
                    if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                    files.Add(asset.Name);
                    if (group != "resources") files.Add(Path.GetFileName(asset.Name));
                }
            }
        }
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var source = Path.GetFullPath(Path.Combine(program, file));
            var destination = Path.GetFullPath(Path.Combine(payload, file));
            if (ContainsPath(program, source) && ContainsPath(payload, destination)
                && File.Exists(source) && !IsLink(source))
                programFiles.TryAdd(destination, new(new FileInfo(source), destination));
        }
    }

    private static void AddProgramFiles(string program, string payload, string folder, string filter,
        Dictionary<string, CopyFile> files, CancellationToken ct)
    {
        var source = Path.Combine(program, folder);
        if (!Directory.Exists(source) || IsLink(source)) return;
        foreach (var file in Directory.EnumerateFiles(source, filter))
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.GetFullPath(Path.Combine(payload, folder, Path.GetFileName(file)));
            if (!IsLink(file)) files.TryAdd(target, new(new FileInfo(file), target));
        }
    }

    private static async Task WriteArchiveAsync(string payload, string archivePath, IProgress<int>? progress, int start, CancellationToken ct)
    {
        var files = new DirectoryInfo(payload).EnumerateFiles("*", SearchOption.AllDirectories).ToArray();
        var compressing = new CopyProgress(progress, start, 99, files.Sum(file => file.Length));
        await using var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var entry = archive.CreateEntry(Path.GetRelativePath(payload, file.FullName).Replace('\\', '/'), CompressionLevel.Fastest);
            await using var input = file.OpenRead();
            await using var contents = entry.Open();
            await compressing.CopyAsync(input, contents, ct);
        }
    }

    private static async Task<List<ProfileCopy>> PrepareProfileCopiesAsync(ProfileDirectory source, string payload, string package, CancellationToken ct)
    {
        var data = Path.Combine(payload, "Data");
        var destination = Path.Combine(package, "Data");
        Directory.CreateDirectory(data);
        var registry = Path.Combine(data, ProfileDirectory.RegistryFileName);
        await CopyDatabaseAsync(source.RegistryPath, registry, registryOnly: true, ct);
        await ProfileDirectory.RebasePortableCopyAsync(registry, source.Root, destination, package, ct);
        var profiles = await new ProfileDirectory(data, pooling: false).GetProfilesAsync(ct);
        var copies = new List<ProfileCopy>();
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            var sourceFolder = source.DataRootFor(profile.Id);
            var sourceDatabase = new FileInfo(source.DatabasePathFor(profile.Id));
            var profileFolder = Path.Combine(data, "profiles", profile.Id);
            var database = Path.Combine(profileFolder, ProfileDirectory.DatabaseFileName);
            if (!Directory.Exists(sourceFolder) || IsLink(sourceFolder) || !sourceDatabase.Exists || IsLink(sourceDatabase.FullName))
                throw new IOException(Services.LocalizationService.TranslateKey("PortableProfileMissing"));

            var files = new List<CopyFile>();
            AddMediaFiles(sourceFolder, profileFolder, files, ct);
            foreach (var name in new[] { "Media", "profile" })
            {
                var media = Path.Combine(sourceFolder, name);
                if (Directory.Exists(media) && !IsLink(media))
                    AddMediaTree(media, Path.Combine(profileFolder, name), files, ct);
            }
            copies.Add(new(new(sourceDatabase, database), files));
        }
        return copies;
    }

    private static List<CopyFile> CollectPluginFiles(string sourceRoot, string payload, CancellationToken ct)
    {
        var files = new List<CopyFile>();
        var pluginsSource = Path.Combine(sourceRoot, "Plugins");
        if (!Directory.Exists(pluginsSource) || IsLink(pluginsSource)) return files;
        var pluginsTarget = Path.Combine(payload, "Data", "Plugins");
        foreach (var pluginDir in Directory.EnumerateDirectories(pluginsSource))
        {
            ct.ThrowIfCancellationRequested();
            var dirName = Path.GetFileName(pluginDir);
            if (dirName.StartsWith('.') || IsLink(pluginDir)) continue;
            AddPluginTree(pluginDir, Path.Combine(pluginsTarget, dirName), files, ct);
        }
        return files;
    }

    private static void AddPluginTree(string sourceDir, string targetDir, List<CopyFile> files, CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            if (IsLink(file)) continue;
            files.Add(new(new FileInfo(file), Path.Combine(targetDir, Path.GetFileName(file))));
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(sub);
            if (name.StartsWith('.') || IsLink(sub)) continue;
            AddPluginTree(sub, Path.Combine(targetDir, name), files, ct);
        }
    }

    private static async Task CopyProfilesAsync(string sourceRoot, string payload, string package, IReadOnlyList<ProfileCopy> profiles,
        CopyProgress progress, CancellationToken ct)
    {
        var destination = Path.Combine(package, "Data");
        foreach (var profile in profiles)
        {
            var database = profile.Database;
            Directory.CreateDirectory(Path.GetDirectoryName(database.Target)!);
            await CopyDatabaseAsync(database.Source.FullName, database.Target, registryOnly: false, ct);
            await ProfileDirectory.RebasePortableCopyAsync(database.Target, sourceRoot, destination, package, ct);
            progress.Advance(database.Source.Length);
            foreach (var file in profile.Media) await CopyFileAsync(file, progress, ct);
        }
        ct.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(Path.Combine(payload, "Data", ".portable-id"), Guid.NewGuid().ToString("N"), ct);
    }

    private static async Task CopyDatabaseAsync(string original, string target, bool registryOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Sanitize on the current machine. The removable drive only receives the cleaned SQLite snapshot.
        var workingCopy = Path.Combine(Path.GetTempPath(), "LaunchLessPortable-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await CopyAndSanitizeAsync(original, workingCopy, target, registryOnly, ct);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            {
                try { File.Delete(workingCopy + suffix); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task CopyAndSanitizeAsync(string original, string workingCopy, string target, bool registryOnly, CancellationToken ct)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = original, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = workingCopy, Pooling = false
        }.ToString());
        await source.OpenAsync(ct);
        await copy.OpenAsync(ct);
        source.BackupDatabase(copy);
        await using var command = copy.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE; PRAGMA secure_delete=ON; DELETE FROM Preferences WHERE lower(Key) IN ('startup.enabled','startup.tray');";
        await command.ExecuteNonQueryAsync(ct);
        if (!registryOnly)
        {
            await using var transaction = (SqliteTransaction)await copy.BeginTransactionAsync(ct);
            command.Transaction = transaction;
            foreach (var table in new[] { "Preferences", "ProfilePreferences" })
            {
                command.CommandText = $"""
                    DELETE FROM {table} WHERE lower(Key) GLOB '*protected*' OR lower(Key) GLOB '*apikey*'
                       OR lower(Key) GLOB '*token*' OR lower(Key) GLOB '*credential*' OR lower(Key) GLOB '*clientsecret*'
                       OR lower(Key) GLOB '*websession*' OR lower(Key) GLOB '*cookie*'
                       OR lower(Key) IN ('steam.id','steam.libraryauth.method','metadata.igdb.clientid','overlay.quickresume.enabled');
                    """;
                await command.ExecuteNonQueryAsync(ct);
            }
            command.CommandText = """
                DELETE FROM ProviderSessions;
                DELETE FROM DownloadEngineProfiles;
                UPDATE ProviderAccounts SET IsActive=0;
                DELETE FROM DownloadJobs WHERE State IN ('Queued','Downloading','Paused','SetupPending','NeedsAccount','NeedsReview');
                UPDATE SyncJobs SET State='Deferred' WHERE State='Running';
                DELETE FROM PluginSettings WHERE lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE '%password%';
                """;
            await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            command.Transaction = null;
        }
        command.CommandText = "PRAGMA quick_check;";
        if (!string.Equals(await command.ExecuteScalarAsync(ct) as string, "ok", StringComparison.OrdinalIgnoreCase))
            throw new IOException(Services.LocalizationService.TranslateKey("PortableCopyCorrupt"));
        ct.ThrowIfCancellationRequested();
        command.CommandText = "VACUUM INTO $target;";
        command.Parameters.AddWithValue("$target", target);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void AddMediaTree(string from, string to, List<CopyFile> files, CancellationToken ct)
    {
        AddMediaFiles(from, to, files, ct);
        foreach (var child in Directory.EnumerateDirectories(from))
        {
            ct.ThrowIfCancellationRequested();
            if (IsLink(child) || Path.GetFileName(child) is "Staging" or "Browser" or "Credentials") continue;
            AddMediaTree(child, Path.Combine(to, Path.GetFileName(child)), files, ct);
        }
    }

    private static void AddMediaFiles(string from, string to, List<CopyFile> files, CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFiles(from))
        {
            ct.ThrowIfCancellationRequested();
            if (!MediaExtensions.Contains(Path.GetExtension(path)) || IsLink(path)) continue;
            files.Add(new(new FileInfo(path), Path.Combine(to, Path.GetFileName(path))));
        }
    }

    private static async Task CopyFileAsync(CopyFile file, CopyProgress progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsLink(file.Source.FullName)) throw new IOException(Services.LocalizationService.TranslateKey("PortableSourceChanged"));
        Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
        await using var input = new FileStream(file.Source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        await using var output = new FileStream(file.Target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        await progress.CopyAsync(input, output, ct);
    }

    private sealed record CopyFile(FileInfo Source, string Target);
    private sealed record ProfileCopy(CopyFile Database, List<CopyFile> Media);

    private sealed class CopyProgress(IProgress<int>? progress, int start, int end, long total)
    {
        private readonly byte[] _buffer = new byte[128 * 1024];
        private long _copied;
        private int _reported;

        internal async Task CopyAsync(Stream input, Stream output, CancellationToken ct)
        {
            int size;
            while ((size = await input.ReadAsync(_buffer.AsMemory(), ct)) > 0)
            {
                await output.WriteAsync(_buffer.AsMemory(0, size), ct);
                Advance(size);
            }
        }

        internal void Advance(long size)
        {
            _copied += size;
            var percent = (int)((end - start) * ((double)Math.Min(_copied, total) / total));
            if (percent <= _reported) return;
            _reported = percent;
            progress?.Report(start + percent);
        }
    }

    private static bool ContainsPath(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
