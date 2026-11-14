using System.Diagnostics;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static Task RunLaunchReadinessPolicyChecksAsync()
    {
        static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
        var policy = new GameLaunchReadinessPolicy();
        Check(!policy.Observe(1, 1, true, true, At(0)), "A window appearing is not sufficient");
        Check(!policy.Observe(1, 1, true, true, At(2)), "A matching game title does not skip startup");
        Check(!policy.Observe(1, 1, true, true, At(7.9)), "Transient fullscreen retains coverage");
        Check(policy.Observe(1, 1, true, true, At(8)), "Stable main window completes startup without audio");
        policy = new();
        policy.Observe(2, 1, true, false, At(0));
        Check(!policy.Observe(2, 1, true, false, At(11.9)), "Windowed startup has its own settling period");
        Check(policy.Observe(2, 1, true, false, At(12)), "Windowed games work without sound");
        Check(!policy.Observe(2, 1, true, true, At(13)), "Changing presentation resets the wait even with the same HWND");
        Check(!policy.Observe(3, 2, true, true, At(20)), "Successor cannot inherit bootstrap age");
        Check(!policy.Observe(0, 2, false, false, At(50)), "Windowless intervals cannot complete startup");
        Check(!policy.Observe(3, 2, true, true, At(51)), "Reappearing windows settle again");
        using var process = Process.GetCurrentProcess();
        Check(string.Equals(LocalProcessTree.ReadExecutablePath((uint)process.Id), process.MainModule!.FileName,
            StringComparison.OrdinalIgnoreCase), "Limited process access resolves the executable without module enumeration");
        return Task.CompletedTask;
    }
}
