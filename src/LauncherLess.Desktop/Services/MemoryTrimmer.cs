using System.Runtime;
using System.Runtime.InteropServices;

namespace LauncherLess.Desktop.Services;

/// <summary>
/// Gives memory back to Windows while the app only lives in the notification area. A normal garbage collection keeps the large object
/// heap and the pages it already touched, so a hidden window would otherwise keep showing the memory it needed while it was open.
/// </summary>
internal static class MemoryTrimmer
{
    /// <summary>
    /// Collects every generation compacting the large object heap, lets the finalizers release their native handles (decoded bitmaps
    /// among them), collects again and trims the working set. Blocks, so it belongs on a background thread.
    /// </summary>
    internal static void Trim()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        TrimWorkingSet();
    }

    /// <summary>Moves the pages of the process that are not in use to the standby list. They come back on demand when touched.</summary>
    internal static void TrimWorkingSet()
    {
        // Passing (SIZE_T)-1 for both limits trims the working set of the process instead of changing its quota.
        try { _ = SetProcessWorkingSetSize(GetCurrentProcess(), unchecked((nuint)(-1)), unchecked((nuint)(-1))); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(nint process, nuint minimum, nuint maximum);
}
