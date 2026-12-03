using LaunchLess.Desktop.Models.Emulation;
using System.Collections.Concurrent;
using System.IO;

namespace LaunchLess.Desktop.Services.Emulation;

/// <summary>
/// Passive, debounced FileSystemWatcher for configured ROM folders.
/// Never writes to SQLite automatically; only sets a per-folder dirty badge so the user can rescan on demand.
/// </summary>
public sealed class RomFolderWatchService : IDisposable
{
    private readonly Func<bool> _isPaused;
    private readonly TimeSpan _debounceDelay;
    private readonly object _gate = new();
    private readonly Dictionary<long, FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<long, byte> _dirtyFolders = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _debounceTokens = new();
    private volatile bool _disposed;

    public event Action? DirtyFoldersChanged;

    public RomFolderWatchService(Func<bool>? isPaused = null, TimeSpan? debounceDelay = null)
    {
        _isPaused = isPaused ?? (() => false);
        _debounceDelay = debounceDelay ?? TimeSpan.FromSeconds(2);
    }

    public IReadOnlyCollection<long> DirtyFolderIds => _dirtyFolders.Keys.ToArray();
    public bool HasDirtyFolders => !_dirtyFolders.IsEmpty;
    public bool IsFolderDirty(long folderId) => _dirtyFolders.ContainsKey(folderId);

    public void UpdateWatchedFolders(IEnumerable<RomScanFolder> folders)
    {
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
            }

            foreach (var folder in enabled)
            {
                if (_watchers.TryGetValue(folder.Id, out var existing))
                {
                    if (string.Equals(existing.Path, folder.FolderPath, StringComparison.OrdinalIgnoreCase)
                        && existing.IncludeSubdirectories == folder.IncludeSubfolders)
                        continue;
                    DisposeWatcher(folder.Id);
                }

                FileSystemWatcher? watcher = null;
                try
                {
                    watcher = new FileSystemWatcher(folder.FolderPath)
                    {
                        IncludeSubdirectories = folder.IncludeSubfolders,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                    };
                    var folderId = folder.Id;
                    watcher.Created += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Deleted += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Renamed += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Changed += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.Error += (_, _) => ScheduleMarkDirty(folderId);
                    watcher.EnableRaisingEvents = true;
                    _watchers[folderId] = watcher;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    try { watcher?.Dispose(); } catch { }
                    AppDiagnosticsLog.Warning("RomFolderWatchService", $"Could not watch folder {folder.FolderPath}", ex);
                }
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
                await Task.Delay(_debounceDelay, token);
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
        catch (Exception ex) { AppDiagnosticsLog.Warning("RomFolderWatchService", "DirtyFoldersChanged handler failed", ex); }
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
