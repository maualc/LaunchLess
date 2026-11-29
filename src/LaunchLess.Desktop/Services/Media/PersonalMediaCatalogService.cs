using LaunchLess.Desktop.Infrastructure;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Services.Media;

public sealed class PersonalMediaCatalogService : IAsyncDisposable
{
    private const int MaximumDepth = 14;
    private const int MaximumEntriesPerScan = 50_000;
    private const int BatchSize = 128;
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".webm", ".mkv", ".mov", ".avi" };
    private readonly LibraryStore _store;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private readonly object _watchLock = new();
    private readonly Dictionary<long, FileSystemWatcher> _watchers = [];
    private readonly Dictionary<long, CancellationTokenSource> _pendingScans = [];
    private readonly Dictionary<long, int> _partialScanRetries = [];
    private readonly CancellationTokenSource _lifetime = new();
    private bool _initialized;
    private bool _disposed;

    public PersonalMediaCatalogService(LibraryStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    public event Action? CatalogChanged;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await _initializeGate.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            var configured = await _store.GetPreferenceAsync("media.personal.defaultsInitialized", ct);
            if (configured != "true")
            {
                foreach (var path in DiscoverDefaultFolders().Distinct(StringComparer.OrdinalIgnoreCase))
                    if (Directory.Exists(path)) await _store.AddMediaWatchedFolderAsync(path, ct);
                await _store.SetPreferenceAsync("media.personal.defaultsInitialized", "true", ct);
            }
            _initialized = true;
            await RefreshWatchersAsync(ct);
        }
        finally { _initializeGate.Release(); }
    }

    public async Task<IReadOnlyList<MediaWatchedFolder>> GetFoldersAsync(CancellationToken ct = default) =>
        await _store.GetMediaWatchedFoldersAsync(ct);

    public async Task AddFolderAsync(string path, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var normalized = NormalizePath(path);
        if (!Directory.Exists(normalized)) throw new DirectoryNotFoundException("La carpeta seleccionada no está disponible.");
        if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("No se puede vigilar una carpeta que sea un enlace o punto de montaje.");
        await _store.AddMediaWatchedFolderAsync(normalized, ct);
        await RefreshWatchersAsync(ct);
        await ScanAllAsync(ct);
    }

    public async Task RemoveFolderAsync(long id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await _store.RemoveMediaWatchedFolderAsync(id, ct);
        RemoveWatcher(id);
    }

    public async Task SetExclusionAsync(string path, bool directory, bool excluded, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await _store.SetMediaCatalogExclusionAsync(path, directory, excluded, ct);
        await ScanAllAsync(ct);
    }

    public async Task<PersonalMediaPage> GetPageAsync(PersonalMediaQuery query, int offset, int limit, CancellationToken ct = default) =>
        await _store.GetPersonalMediaPageAsync(query, offset, limit, ct);

    public async Task<IReadOnlyList<PersonalMediaGameOption>> GetGamesAsync(CancellationToken ct = default) =>
        await _store.GetPersonalMediaGameOptionsAsync(ct);

    public async Task<IReadOnlyList<PersonalMediaGameOption>> GetCaptureGamesAsync(CancellationToken ct = default)
    {
        var withCaptures = (await _store.GetPersonalMediaCaptureGameIdsAsync(ct)).ToHashSet();
        return (await _store.GetPersonalMediaGameOptionsAsync(ct)).Where(game => withCaptures.Contains(game.Id)).ToArray();
    }

    public async Task AssociateAsync(string assetId, long? gameId, CancellationToken ct = default)
    {
        var games = await _store.GetPersonalMediaGameOptionsAsync(ct);
        var copyId = gameId.HasValue ? games.FirstOrDefault(game => game.Id == gameId.Value)?.SteamCopyId : null;
        await _store.AssociatePersonalMediaAsync(assetId, gameId, copyId, ct);
        CatalogChanged?.Invoke();
    }

    public async Task RemoveFromCatalogAsync(string assetId, CancellationToken ct = default)
    {
        await _store.RemovePersonalMediaFromCatalogAsync(assetId, ct);
        CatalogChanged?.Invoke();
    }

    public async Task ScanAllAsync(CancellationToken ct = default, bool removeDeletedClips = false)
    {
        ThrowIfDisposed();
        await InitializeAsync(ct);
        await RefreshWatchersAsync(ct);
        var folders = await _store.GetMediaWatchedFoldersAsync(ct);
        foreach (var folder in folders.Where(folder => folder.IsEnabled))
        {
            ct.ThrowIfCancellationRequested();
            await ScanFolderAsync(folder, ct, removeDeletedClips);
        }
    }

    private async Task RefreshWatchersAsync(CancellationToken ct)
    {
        var folders = await _store.GetMediaWatchedFoldersAsync(ct);
        var active = folders.Where(folder => folder.IsEnabled).ToDictionary(folder => folder.Id);
        lock (_watchLock)
            foreach (var id in _watchers.Keys.Where(id => !active.TryGetValue(id, out var folder) || !Directory.Exists(folder.Path)).ToArray())
                RemoveWatcherUnderLock(id);

        foreach (var folder in active.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder.Path)) continue;
            lock (_watchLock)
            {
                if (_watchers.ContainsKey(folder.Id)) continue;
                try
                {
                    var watcher = new FileSystemWatcher(folder.Path)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        InternalBufferSize = 32 * 1024,
                        EnableRaisingEvents = false
                    };
                    watcher.Created += (_, _) => NotifyWatcherChanged(folder.Id);
                    watcher.Changed += (_, _) => NotifyWatcherChanged(folder.Id);
                    watcher.Deleted += (_, _) => NotifyWatcherChanged(folder.Id);
                    watcher.Renamed += (_, _) => NotifyWatcherChanged(folder.Id);
                    watcher.Error += (_, _) => NotifyWatcherOverflowed(folder.Id);
                    _watchers.Add(folder.Id, watcher);
                    watcher.EnableRaisingEvents = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
                {
                    // A root can become unavailable between checking it and attaching the watcher.
                }
            }
        }
    }

    internal void NotifyWatcherChanged(long folderId)
    {
        lock (_watchLock) _partialScanRetries.Remove(folderId);
        QueueScan(folderId, TimeSpan.FromMilliseconds(700));
    }

    internal void NotifyWatcherOverflowed(long folderId)
    {
        lock (_watchLock) _partialScanRetries.Remove(folderId);
        QueueScan(folderId, TimeSpan.Zero);
    }

    private void QueueScan(long folderId, TimeSpan delay)
    {
        CancellationTokenSource tokenSource;
        lock (_watchLock)
        {
            if (_disposed) return;
            if (_pendingScans.Remove(folderId, out var previous)) { previous.Cancel(); previous.Dispose(); }
            tokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _pendingScans[folderId] = tokenSource;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, tokenSource.Token);
                var folder = (await _store.GetMediaWatchedFoldersAsync(tokenSource.Token)).FirstOrDefault(item => item.Id == folderId && item.IsEnabled);
                if (folder is not null) await ScanFolderAsync(folder, tokenSource.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("PersonalMediaCatalogService", "PersonalMediaCatalogService suppressed exception", diagnosticError); }
            finally
            {
                lock (_watchLock)
                {
                    if (_pendingScans.TryGetValue(folderId, out var active) && ReferenceEquals(active, tokenSource)) _pendingScans.Remove(folderId);
                }
                tokenSource.Dispose();
            }
        });
    }

    private async Task ScanFolderAsync(MediaWatchedFolder folder, CancellationToken ct, bool removeDeletedClips = false)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            var started = DateTimeOffset.UtcNow;
            if (!Directory.Exists(folder.Path))
            {
                await _store.CompletePersonalMediaScanAsync(folder.Id, folder.Path, started, complete: false, rootMissing: true, ct);
                CatalogChanged?.Invoke();
                return;
            }

            var exclusions = await _store.GetMediaCatalogExclusionsAsync(ct);
            var games = await _store.GetPersonalMediaGameOptionsAsync(ct);
            var optionsByAppId = games.Where(game => !string.IsNullOrWhiteSpace(game.SteamAppId))
                .GroupBy(game => game.SteamAppId!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            var optionsByTitle = games.GroupBy(game => NormalizeTitle(game.Title), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var complete = true;
            await Task.Run(async () =>
            {
                var batch = new List<PersonalMediaObservation>(BatchSize);
                var pendingFolders = new Stack<(string Path, int Depth)>();
                pendingFolders.Push((folder.Path, 0));
                var visited = 0;
                while (pendingFolders.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var (current, depth) = pendingFolders.Pop();
                    try
                    {
                        foreach (var path in Directory.EnumerateFileSystemEntries(current))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (++visited > MaximumEntriesPerScan) { complete = false; pendingFolders.Clear(); break; }
                            if (IsExcluded(path, exclusions)) continue;
                            FileAttributes attributes;
                            try { attributes = File.GetAttributes(path); }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                            { complete = false; continue; }
                            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if ((attributes & FileAttributes.Directory) != 0)
                            {
                                if (IsSteamThumbnailFolder(path)) continue;
                                if (depth < MaximumDepth) pendingFolders.Push((path, depth + 1));
                                else complete = false;
                                continue;
                            }
                            var extension = Path.GetExtension(path);
                            var kind = ImageExtensions.Contains(extension) ? GameMediaKind.PersonalScreenshot
                                : VideoExtensions.Contains(extension) ? GameMediaKind.PersonalClip : (GameMediaKind?)null;
                            if (kind is null) continue;
                            try
                            {
                                var info = new FileInfo(path);
                                var initialLength = info.Length;
                                var initialWrite = info.LastWriteTimeUtc;
                                var nowUtc = DateTime.UtcNow;
                                if (initialWrite > nowUtc.AddSeconds(-2)) { complete = false; continue; }
                                if (initialLength <= 0)
                                {
                                    if (initialWrite > nowUtc.AddMinutes(-1)) complete = false;
                                    continue;
                                }
                                var meta = await InspectFileAsync(path, kind.Value, ct);
                                if (meta is null) continue;
                                info.Refresh();
                                if (!info.Exists || initialLength != info.Length || initialWrite != info.LastWriteTimeUtc) { complete = false; continue; }
                                var created = info.CreationTimeUtc;
                                if (created <= DateTime.UnixEpoch) created = info.LastWriteTimeUtc;
                                var id = GetStableAssetId(path, created);
                                var (suggested, associated, gameCopy) = MatchGame(folder.Path, path, optionsByTitle, optionsByAppId);
                                var asset = new MediaAsset(id, kind.Value, MediaStorageKind.ExternalReference, NormalizePath(path), null,
                                    null, meta.Value.MimeType, info.Length, meta.Value.Width, meta.Value.Height, null, started,
                                    MediaAvailability.LocalReady, new DateTimeOffset(created, TimeSpan.Zero), new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
                                batch.Add(new PersonalMediaObservation(asset, suggested, associated, gameCopy));
                                if (batch.Count >= BatchSize)
                                {
                                    await _store.SavePersonalMediaBatchAsync(batch, started, ct);
                                    batch.Clear();
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or System.IO.FileFormatException)
                            { complete = false; }
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { complete = false; }
                }
                if (batch.Count > 0) await _store.SavePersonalMediaBatchAsync(batch, started, ct);
            }, ct);
            await _store.CompletePersonalMediaScanAsync(folder.Id, folder.Path, started, complete, rootMissing: false, ct, removeDeletedClips);
            if (complete)
            {
                lock (_watchLock) _partialScanRetries.Remove(folder.Id);
            }
            else
            {
                var retry = false;
                lock (_watchLock)
                {
                    var attempts = _partialScanRetries.GetValueOrDefault(folder.Id);
                    _partialScanRetries[folder.Id] = attempts + 1;
                    retry = attempts < 2 && !_disposed;
                }
                if (retry) QueueScan(folder.Id, TimeSpan.FromSeconds(3));
            }
            CatalogChanged?.Invoke();
        }
        finally { _scanGate.Release(); }
    }

    private static async Task<(string MimeType, int? Width, int? Height)?> InspectFileAsync(string path, GameMediaKind kind, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (kind == GameMediaKind.PersonalClip)
        {
            var header = new byte[Math.Min(16, stream.Length)];
            if (await stream.ReadAsync(header, ct) == 0) return null;
            return (MimeTypeFor(Path.GetExtension(path)), null, null);
        }
        try
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame is null || frame.PixelWidth <= 0 || frame.PixelHeight <= 0) return null;
            return (MimeTypeFor(Path.GetExtension(path)), frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception error) when (error is NotSupportedException or System.IO.FileFormatException or ArgumentException)
        { return null; }
    }

    private static (long? Suggested, long? Associated, long? GameCopy) MatchGame(string root, string path,
        IReadOnlyDictionary<string, PersonalMediaGameOption[]> titles, IReadOnlyDictionary<string, PersonalMediaGameOption[]> steamApps)
    {
        var segments = Path.GetRelativePath(root, path).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (Path.GetFileName(Path.TrimEndingDirectorySeparator(root)).Equals("remote", StringComparison.OrdinalIgnoreCase)
            && segments.Length >= 2 && steamApps.TryGetValue(segments[0], out var rootMatches) && rootMatches.Length == 1)
            return (rootMatches[0].Id, rootMatches[0].Id, rootMatches[0].SteamCopyId);
        for (var index = 0; index + 1 < segments.Length; index++)
        {
            if (!segments[index].Equals("remote", StringComparison.OrdinalIgnoreCase) || !steamApps.TryGetValue(segments[index + 1], out var matches)) continue;
            if (matches.Length == 1) return (matches[0].Id, matches[0].Id, matches[0].SteamCopyId);
        }

        for (var index = segments.Length - 1; index >= 0; index--)
        {
            var candidate = Path.GetFileNameWithoutExtension(segments[index]);
            var normalized = NormalizeTitle(candidate);
            if (normalized.Length > 1 && titles.TryGetValue(normalized, out var matches) && matches.Length == 1)
                return (matches[0].Id, null, null);
        }
        return (null, null, null);
    }

    // Steam keeps a small copy of every screenshot in screenshots\thumbnails: those copies are not captures of their own.
    private static bool IsSteamThumbnailFolder(string path) =>
        string.Equals(Path.GetFileName(path), "thumbnails", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "screenshots", StringComparison.OrdinalIgnoreCase);

    private static bool IsExcluded(string path, IReadOnlyList<MediaCatalogExclusion> exclusions)
    {
        var normalized = NormalizePath(path);
        foreach (var exclusion in exclusions)
        {
            if (string.Equals(normalized, exclusion.Path, StringComparison.OrdinalIgnoreCase)) return true;
            if (!exclusion.IsDirectory) continue;
            var prefix = Path.TrimEndingDirectorySeparator(exclusion.Path) + Path.DirectorySeparatorChar;
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string MimeTypeFor(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".bmp" => "image/bmp", ".gif" => "image/gif",
        ".mp4" or ".m4v" => "video/mp4", ".webm" => "video/webm", ".mkv" => "video/x-matroska",
        ".mov" => "video/quicktime", ".avi" => "video/x-msvideo", _ => "application/octet-stream"
    };

    private static string GetStableAssetId(string path, DateTime creationTimeUtc)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (GetFileInformationByHandleEx(handle, 18, out var fileInfo, (uint)Marshal.SizeOf<FileIdInfo>()))
            {
                var identity = $"{fileInfo.VolumeSerialNumber:x16}:{fileInfo.FileId:N}:{creationTimeUtc.Ticks:x16}";
                return "local-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or System.Security.SecurityException) { }
        var fallback = NormalizePath(path).ToUpperInvariant() + ":" + creationTimeUtc.Ticks.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        return "local-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fallback))).ToLowerInvariant();
    }

    private static IEnumerable<string> DiscoverDefaultFolders()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        foreach (var name in new[] { "Captures", "NVIDIA", "NVIDIA Corporation", "NVIDIA Share", "Radeon ReLive", "AMD" })
            if (!string.IsNullOrWhiteSpace(videos)) yield return Path.Combine(videos, name);

        foreach (var steamRoot in DiscoverSteamRoots())
        {
            var userData = Path.Combine(steamRoot, "userdata");
            if (!Directory.Exists(userData)) continue;
            IEnumerable<string> users;
            try { users = Directory.EnumerateDirectories(userData).ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            foreach (var user in users)
            {
                var remote = Path.Combine(user, "760", "remote");
                if (Directory.Exists(remote)) yield return remote;
            }
        }
    }

    private static IEnumerable<string> DiscoverSteamRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddSteamRegistryRoot(RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", roots);
        AddSteamRegistryRoot(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", roots);
        AddSteamRegistryRoot(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Valve\Steam", roots);
        AddSteamRegistryRoot(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", roots);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFiles)) roots.Add(Path.Combine(programFiles, "Steam"));
        return roots;
    }

    private static void AddSteamRegistryRoot(RegistryHive hive, RegistryView view, string key, HashSet<string> roots)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var subKey = baseKey.OpenSubKey(key);
            var path = subKey?.GetValue("SteamPath") as string ?? subKey?.GetValue("InstallPath") as string;
            if (!string.IsNullOrWhiteSpace(path)) roots.Add(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
    }

    private static string NormalizeTitle(string value) => new(value.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private void RemoveWatcher(long id) { lock (_watchLock) RemoveWatcherUnderLock(id); }
    private void RemoveWatcherUnderLock(long id)
    {
        if (_watchers.Remove(id, out var watcher)) { watcher.EnableRaisingEvents = false; watcher.Dispose(); }
        if (_pendingScans.Remove(id, out var pending)) { pending.Cancel(); pending.Dispose(); }
    }
    private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(PersonalMediaCatalogService)); }

    public ValueTask DisposeAsync()
    {
        lock (_watchLock)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            _lifetime.Cancel();
            foreach (var id in _watchers.Keys.ToArray()) RemoveWatcherUnderLock(id);
        }
        return ValueTask.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong VolumeSerialNumber; public Guid FileId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int fileInformationClass,
        out FileIdInfo information, uint bufferSize);
}
