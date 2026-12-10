using System.Collections.Concurrent;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

/// <summary>
/// Passive, debounced <see cref="FileSystemWatcher"/> for configured Linux ROM scan folders with graceful
/// <c>inotify</c> limit (<c>ENOSPC</c>) degradation fallback. Never writes to SQLite automatically; marks
/// dirty folder IDs and raises <see cref="DirtyFoldersChanged"/> so the UI can rescan on demand.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxRomFolderWatchService : IDisposable
{
    private const int DefaultLinuxWatchLimit = 32;
    private readonly Func<bool> _isPaused;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _pollingFallbackInterval;
    private readonly int _watchLimit;
    private readonly object _gate = new();
    private readonly Dictionary<long, FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<long, byte> _dirtyFolders = new();
    private readonly ConcurrentDictionary<long, byte> _pollingFallbackFolders = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _debounceTokens = new();
    private Timer? _degradedPollingTimer;
    private volatile bool _isWatcherDegraded;
    private volatile bool _disposed;

    public event Action? DirtyFoldersChanged;

    public LinuxRomFolderWatchService(
        Func<bool>? isPaused = null,
        TimeSpan? debounceDelay = null,
        TimeSpan? pollingFallbackInterval = null,
        int watchLimit = DefaultLinuxWatchLimit)
    {
        _isPaused = isPaused ?? (() => false);
        _debounceDelay = debounceDelay ?? TimeSpan.FromSeconds(2);
        _pollingFallbackInterval = pollingFallbackInterval ?? TimeSpan.FromMinutes(3);
        _watchLimit = Math.Max(1, watchLimit);
    }

    public IReadOnlyCollection<long> DirtyFolderIds => _dirtyFolders.Keys.ToArray();
    public IReadOnlyCollection<long> PollingFallbackFolderIds => _pollingFallbackFolders.Keys.ToArray();
    public bool HasDirtyFolders => !_dirtyFolders.IsEmpty;
    public bool IsWatcherDegraded => _isWatcherDegraded;
    public bool IsFolderDirty(long folderId) => _dirtyFolders.ContainsKey(folderId);
    public bool IsFolderPollingFallback(long folderId) => _pollingFallbackFolders.ContainsKey(folderId);

    public void UpdateWatchedFolders(IEnumerable<RomScanFolder> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        if (_disposed) return;
        var enabled = folders.Where(f => f.IsEnabled && f.Id > 0 && Directory.Exists(f.FolderPath)).ToArray();
        var enabledIds = enabled.Select(f => f.Id).ToHashSet();

        lock (_gate)
        {
            if (_disposed) return;

            foreach (var staleId in _watchers.Keys.Where(id => !enabledIds.Contains(id)).ToArray())
            {
                DisposeWatcher(staleId);
                _dirtyFolders.TryRemove(staleId, out _);
                _pollingFallbackFolders.TryRemove(staleId, out _);
            }
            foreach (var staleFallback in _pollingFallbackFolders.Keys.Where(id => !enabledIds.Contains(id)).ToArray())
                _pollingFallbackFolders.TryRemove(staleFallback, out _);

            var degraded = false;
            foreach (var folder in enabled)
            {
                if (_watchers.Count >= _watchLimit && !_watchers.ContainsKey(folder.Id))
                {
                    degraded = true;
                    _pollingFallbackFolders[folder.Id] = 1;
                    continue;
                }

                // On Linux, recursive inotify watches consume one watch descriptor per subdirectory and can
                // quickly exhaust fs.inotify.max_user_watches (ENOSPC). Keep top-level watches bounded and
                // degrade cleanly to polling if ENOSPC occurs.
                var includeSubdirectories = false;
                if (_watchers.TryGetValue(folder.Id, out var existing))
                {
                    if (string.Equals(existing.Path, folder.FolderPath, FileSystemPaths.Comparison)
                        && existing.IncludeSubdirectories == includeSubdirectories)
                    {
                        _pollingFallbackFolders.TryRemove(folder.Id, out _);
                        continue;
                    }
                    DisposeWatcher(folder.Id);
                }

                FileSystemWatcher? watcher = null;
                try
                {
                    watcher = new FileSystemWatcher(folder.FolderPath)
                    {
                        IncludeSubdirectories = includeSubdirectories,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                    };
                    var folderId = folder.Id;
                    watcher.Created += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Deleted += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Renamed += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Changed += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Error += (_, _) =>
                    {
                        _pollingFallbackFolders[folderId] = 1;
                        _isWatcherDegraded = true;
                        ScheduleMarkDirty(folderId);
                    };
                    watcher.EnableRaisingEvents = true;
                    _watchers[folderId] = watcher;
                    _pollingFallbackFolders.TryRemove(folderId, out _);
                    // When subfolders are configured, also mark folder for periodic polling since Linux top-level
                    // inotify avoids recursive descriptor exhaustion.
                    if (folder.IncludeSubfolders)
                    {
                        degraded = true;
                        _pollingFallbackFolders[folderId] = 1;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    try { watcher?.Dispose(); } catch { }
                    degraded = true;
                    _pollingFallbackFolders[folder.Id] = 1;
                    AppDiagnosticsLog.Warning("LinuxRomFolderWatchService",
                        $"inotify unavailable for '{folder.FolderPath}'; falling back to polling.", ex);
                }
            }

            _isWatcherDegraded = degraded || !_pollingFallbackFolders.IsEmpty;
            if (_isWatcherDegraded && !_pollingFallbackFolders.IsEmpty)
            {
                _degradedPollingTimer ??= new Timer(_ =>
                {
                    if (_disposed || _isPaused()) return;
                    var anyMarked = false;
                    foreach (var id in _pollingFallbackFolders.Keys)
                    {
                        if (_dirtyFolders.TryAdd(id, 1))
                            anyMarked = true;
                    }
                    if (anyMarked) RaiseChanged();
                }, null, _pollingFallbackInterval, _pollingFallbackInterval);
            }
            else
            {
                _degradedPollingTimer?.Dispose();
                _degradedPollingTimer = null;
            }
        }
    }

    public void ClearDirty(long folderId)
    {
        if (_dirtyFolders.TryRemove(folderId, out _))
            RaiseChanged();
    }

    public void ClearAllDirty()
    {
        if (_dirtyFolders.IsEmpty) return;
        _dirtyFolders.Clear();
        RaiseChanged();
    }

    private void ScheduleMarkDirty(long folderId)
    {
        if (_disposed || _isPaused()) return;
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _debounceTokens.AddOrUpdate(folderId, cts, (_, old) =>
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { }
            return cts;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_debounceDelay, token).ConfigureAwait(false);
                if (_disposed || _isPaused()) return;
                if (_dirtyFolders.TryAdd(folderId, 1))
                    RaiseChanged();
            }
            catch (OperationCanceledException) { }
            finally
            {
                _debounceTokens.TryRemove(new KeyValuePair<long, CancellationTokenSource>(folderId, cts));
                cts.Dispose();
            }
        });
    }

    private void RaiseChanged()
    {
        try { DirtyFoldersChanged?.Invoke(); }
        catch (Exception ex) { AppDiagnosticsLog.Warning("LinuxRomFolderWatchService", "DirtyFoldersChanged handler failed.", ex); }
    }

    private void DisposeWatcher(long folderId)
    {
        if (_watchers.Remove(folderId, out var watcher))
        {
            try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { }
        }
        if (_debounceTokens.TryRemove(folderId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _degradedPollingTimer?.Dispose();
            _degradedPollingTimer = null;
            foreach (var id in _watchers.Keys.ToArray()) DisposeWatcher(id);
            foreach (var kv in _debounceTokens.ToArray())
            {
                if (_debounceTokens.TryRemove(kv.Key, out var cts))
                {
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }
    }
}
