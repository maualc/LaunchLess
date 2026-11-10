using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LauncherLess.Desktop.Services;

// Observes descendants by PID plus process creation time so PID reuse cannot extend a session.
internal sealed class LocalProcessTree
{
    private readonly Process _root;
    private readonly string _directory;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<uint, long> _known = [];
    private readonly uint _rootId;
    private readonly long _rootCreationTicks;
    private long _observationStartedTicks;
    private long _observedTicks;

    public LocalProcessTree(Process root, string directory)
    {
        _root = root;
        _directory = Path.GetFullPath(directory);
        _rootId = checked((uint)root.Id);
        _rootCreationTicks = root.StartTime.ToUniversalTime().Ticks;
        _known[_rootId] = _rootCreationTicks;
        try { CaptureDescendants(Snapshot()); }
        catch (Win32Exception) { }
    }

    public long ElapsedSeconds => Math.Max(0, Interlocked.Read(ref _observedTicks) - Interlocked.Read(ref _observationStartedTicks))
        / TimeSpan.TicksPerSecond;

    public async Task ObserveAsync(Func<long, Task> checkpoint, CancellationToken ct,
        Func<Task>? observed = null, bool waitForGameDescendant = false, TimeSpan? startupTimeout = null)
    {
        using var observerCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var rootExit = ObserveRootExitAsync(observerCancellation.Token);
        var startedAt = _clock.Elapsed;
        var lastCheckpointTicks = 0L;
        TimeSpan? emptySince = null;
        var hasObservedGame = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                CaptureDescendants(Snapshot());
                var rootAlive = IsSameProcess(_rootId, _rootCreationTicks);
                var descendantAlive = _known.Any(pair => pair.Key != _rootId && IsGameProcess(pair.Key, pair.Value));
                var isObserved = waitForGameDescendant ? descendantAlive : rootAlive || descendantAlive;
                if (isObserved)
                {
                    if (!hasObservedGame)
                    {
                        hasObservedGame = true;
                        Interlocked.Exchange(ref _observationStartedTicks, _clock.Elapsed.Ticks);
                        if (observed is not null) await observed();
                    }
                    Interlocked.Exchange(ref _observedTicks, _clock.Elapsed.Ticks);
                    emptySince = null;
                }
                else if (hasObservedGame)
                {
                    emptySince ??= _clock.Elapsed;
                    if (_clock.Elapsed - emptySince >= TimeSpan.FromSeconds(1)) return;
                }
                else if (waitForGameDescendant)
                {
                    if (startupTimeout is { } limit && _clock.Elapsed - startedAt >= limit) return;
                }
                else if (!rootAlive)
                {
                    emptySince ??= _clock.Elapsed;
                    if (_clock.Elapsed - emptySince >= TimeSpan.FromSeconds(1)) return;
                }

                var observedTicks = Math.Max(0, _clock.Elapsed.Ticks - Interlocked.Read(ref _observationStartedTicks));
                if (hasObservedGame && observedTicks - lastCheckpointTicks >= TimeSpan.FromSeconds(5).Ticks)
                {
                    await checkpoint(ElapsedSeconds);
                    lastCheckpointTicks = observedTicks;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }
        finally
        {
            observerCancellation.Cancel();
            try { await rootExit; } catch (OperationCanceledException) { }
        }
    }

    private void CaptureDescendants(IReadOnlyList<ProcessEntry> entries)
    {
        var added = true;
        while (added)
        {
            added = false;
            foreach (var entry in entries)
            {
                if (!_known.TryGetValue(entry.ParentProcessId, out var parentCreationTicks)) continue;
                var creationTicks = GetCreationTicks(entry.ProcessId);
                if (creationTicks is null) continue;
                if (!IsSameProcess(entry.ParentProcessId, parentCreationTicks)
                    && !IsOrphanedRootChild(entry.ParentProcessId, creationTicks.Value)) continue;
                if (_known.TryGetValue(entry.ProcessId, out var existing) && existing == creationTicks.Value) continue;
                _known[entry.ProcessId] = creationTicks.Value;
                added = true;
            }
        }
    }

    // Toolhelp retains the parent PID after exit. Accept an orphan only when the root PID has
    // not been reused and the child was created during the lifetime of our original root.
    private bool IsOrphanedRootChild(uint parentId, long childCreationTicks)
    {
        if (parentId != _rootId || GetCreationTicks(parentId) is not null) return false;
        try
        {
            return _root.HasExited && childCreationTicks >= _rootCreationTicks
                && childCreationTicks <= _root.ExitTime.ToUniversalTime().Ticks;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private bool IsGameProcess(uint id, long creationTicks)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)id));
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != creationTicks) return false;
            var file = process.MainModule?.FileName;
            if (file is null) return false;
            var relative = Path.GetRelativePath(_directory, file);
            return !Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsSameProcess(uint id, long creationTicks) => GetCreationTicks(id) is { } actual && actual == creationTicks;

    private static long? GetCreationTicks(uint id)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)id));
            return process.HasExited ? null : process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private async Task ObserveRootExitAsync(CancellationToken ct) => await _root.WaitForExitAsync(ct);

    private static IReadOnlyList<ProcessEntry> Snapshot()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), ExeFile = "" };
        var entries = new List<ProcessEntry>();
        if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
        do { entries.Add(entry); } while (Process32NextW(snapshot, ref entry));
        if (Marshal.GetLastWin32Error() != 18) throw new Win32Exception(Marshal.GetLastWin32Error());
        return entries;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
}
