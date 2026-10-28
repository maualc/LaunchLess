using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LauncherLess.Desktop.Services;

// Tool Help snapshots observe descendants without changing the game's job or privileges.
internal sealed class LocalProcessTree(Process root, string directory)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HashSet<uint> _known = [(uint)root.Id];
    private long _rootExitTicks;
    private long _observedTicks;
    public long ElapsedSeconds => Math.Max(_observedTicks, Interlocked.Read(ref _rootExitTicks)) / TimeSpan.TicksPerSecond;

    public async Task ObserveAsync(Func<long, Task> checkpoint, CancellationToken ct)
    {
        using var observerCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var rootExit = ObserveRootExitAsync(observerCancellation.Token);
        var lastCheckpoint = TimeSpan.Zero;
        TimeSpan? emptySince = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var entries = Snapshot();
                var added = true;
                while (added)
                {
                    added = false;
                    foreach (var entry in entries)
                        if (_known.Contains(entry.ParentProcessId) && _known.Add(entry.ProcessId)) added = true;
                }
                var alive = !root.HasExited || entries.Any(entry => entry.ProcessId != (uint)root.Id && _known.Contains(entry.ProcessId) && IsGameDescendant(entry.ProcessId));
                if (alive)
                {
                    _observedTicks = _clock.Elapsed.Ticks;
                    emptySince = null;
                }
                else
                {
                    emptySince ??= _clock.Elapsed;
                    if (_clock.Elapsed - emptySince >= TimeSpan.FromSeconds(1)) return;
                }
                if (_clock.Elapsed - lastCheckpoint >= TimeSpan.FromSeconds(5))
                {
                    await checkpoint(ElapsedSeconds);
                    lastCheckpoint = _clock.Elapsed;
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

    private bool IsGameDescendant(uint id)
    {
        try
        {
            using var process = Process.GetProcessById((int)id);
            var file = process.MainModule?.FileName;
            if (file is null || process.HasExited) return false;
            var relative = Path.GetRelativePath(directory, file);
            return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    private async Task ObserveRootExitAsync(CancellationToken ct)
    {
        await root.WaitForExitAsync(ct);
        Interlocked.Exchange(ref _rootExitTicks, _clock.Elapsed.Ticks);
    }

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
