using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LaunchLess.Desktop.Services;

// Observes descendants by PID plus process creation time so PID reuse cannot extend a session.
internal sealed class LocalProcessTree
{
    private readonly Process _root;
    private readonly string _directory;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<uint, long> _known = [];
    private readonly uint _rootId;
    private readonly long _rootCreationTicks;
    private readonly string _rootPath;
    private long _observationStartedTicks;
    private long _observedTicks;
    private DateTimeOffset _lastEvidenceScanUtc;
    private GameProcessEvidence? _cachedEvidence;

    public LocalProcessTree(Process root, string directory)
    {
        _root = root;
        _directory = Path.GetFullPath(directory);
        _rootId = checked((uint)root.Id);
        _rootCreationTicks = root.StartTime.ToUniversalTime().Ticks;
        string? rootPath;
        try { rootPath = root.MainModule?.FileName; }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        { rootPath = null; }
        _rootPath = Path.GetFullPath(rootPath ?? root.StartInfo.FileName);
        _known[_rootId] = _rootCreationTicks;
        try { CaptureDescendants(Snapshot()); }
        catch (Win32Exception) { }
    }

    public long ElapsedSeconds => Math.Max(0, Interlocked.Read(ref _observedTicks) - Interlocked.Read(ref _observationStartedTicks))
        / TimeSpan.TicksPerSecond;

    public GameProcessEvidence? FindGameProcessEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        if (_cachedEvidence is not null && now - _lastEvidenceScanUtc < TimeSpan.FromSeconds(1))
            return _cachedEvidence;
        _lastEvidenceScanUtc = now;
        var candidates = new List<GameProcessEvidence>();
        foreach (var (id, creationTicks) in _known)
        {
            if (!IsGameProcess(id, creationTicks)) continue;
            try
            {
                using var process = Process.GetProcessById(checked((int)id));
                var path = GetExecutablePath(id);
                if (string.IsNullOrWhiteSpace(path)) continue;
                var window = FindVisibleWindow(id);
                if (window != 0)
                {
                    _ = GetWindowThreadProcessId(window, out var ownerId);
                    if (ownerId != id || !IsWindow(window) || !IsWindowVisible(window)) window = 0;
                }
                candidates.Add(new((int)id, creationTicks, path, window, IsElevated(id)));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Process enumeration is inherently racy; the next observation will retry.
            }
        }

        _cachedEvidence = candidates.OrderByDescending(candidate => candidate.WindowHandle != 0)
            .ThenByDescending(candidate => candidate.ProcessId == _rootId)
            .FirstOrDefault();
        return _cachedEvidence;
    }

    private string? GetExecutablePath(uint processId)
    {
        if (processId == _rootId) return _rootPath;
        return ReadExecutablePath(processId);
    }

    internal static string? ReadExecutablePath(uint processId)
    {
        using var process = OpenProcess(0x1000, false, processId);
        if (process.IsInvalid) return null;
        var buffer = new StringBuilder(32768);
        var length = buffer.Capacity;
        return QueryFullProcessImageName(process, 0, buffer, ref length) && length > 0
            ? buffer.ToString(0, length) : null;
    }

    internal static bool IsElevated(uint processId)
    {
        using var process = OpenProcess(0x1000, false, processId);
        if (process.IsInvalid || !OpenProcessToken(process.DangerousGetHandle(), 0x0008, out var token)) return false;
        try
        {
            var elevation = new TokenElevation();
            return GetTokenInformation(token, 20, ref elevation, (uint)Marshal.SizeOf<TokenElevation>(), out _)
                && elevation.TokenIsElevated != 0;
        }
        finally { CloseHandle(token); }
    }

    private static IntPtr FindVisibleWindow(uint processId)
    {
        var main = GameWindowReadiness.FindWindow(processId, mainOnly: true);
        if (main != 0) return main;
        var result = IntPtr.Zero;
        EnumWindows((window, parameter) =>
        {
            _ = GetWindowThreadProcessId(window, out var ownerId);
            if (ownerId != processId || !IsWindowVisible(window) || GetWindow(window, 4) != 0) return true;
            result = window;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    public async Task ObserveAsync(Func<long, Task> checkpoint, CancellationToken ct,
        Func<Task>? observed = null, bool waitForGameDescendant = false, TimeSpan? startupTimeout = null,
        Action<GameProcessEvidence>? processObserved = null)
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

                if (isObserved && processObserved is not null && FindGameProcessEvidence() is { } evidence)
                    processObserved(evidence);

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
            var file = GetExecutablePath(id);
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

    internal static bool HasQuickResumeBlockingProcess(int processId) =>
        Snapshot().Any(entry => entry.ParentProcessId == (uint)processId || IsAntiCheat(entry.ExeFile));

    private static bool IsAntiCheat(string name) =>
        name.Contains("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)
        || name.Contains("BattlEye", StringComparison.OrdinalIgnoreCase)
        || name.Equals("BEService.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("vgc.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("vgtray.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("EAAntiCheat.GameService.exe", StringComparison.OrdinalIgnoreCase);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation { public uint TokenIsElevated; }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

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
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeFileHandle process, uint flags, StringBuilder imageName, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref TokenElevation tokenInformation, uint tokenInformationLength, out uint returnLength);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindow(IntPtr window, uint command);
}
