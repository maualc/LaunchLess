using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LaunchLess.Desktop.Services;

internal static class WindowsGameSuspension
{
    internal static bool IsSupported { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && HasStateChangeApi();

    internal static SafeFileHandle? TrySuspend(GameProcessEvidence evidence, Func<GameProcessEvidence, bool> verify)
    {
        if (!IsSupported) return null;
        const uint setInformation = 0x0200;
        const uint suspendResume = 0x0800;
        using var process = OpenProcess(setInformation | suspendResume, false, evidence.ProcessId);
        if (process.IsInvalid || !verify(evidence)) return null;
        const uint stateChangeAccess = 0x0001;
        var created = NtCreateProcessStateChange(out var stateHandle, stateChangeAccess, 0, process, 0);
        if (created < 0 || stateHandle == 0) return null;
        var state = new SafeFileHandle(stateHandle, ownsHandle: true);
        try
        {
            if (NtChangeProcessState(state, process, 0, 0, 0, 0) >= 0) return state;
        }
        catch
        {
            state.Dispose();
            throw;
        }
        state.Dispose();
        return null;
    }

    private static bool HasStateChangeApi()
    {
        if (!NativeLibrary.TryLoad("ntdll.dll", out var module)) return false;
        try
        {
            return NativeLibrary.TryGetExport(module, "NtCreateProcessStateChange", out _)
                && NativeLibrary.TryGetExport(module, "NtChangeProcessState", out _);
        }
        finally { NativeLibrary.Free(module); }
    }

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    // The last release of the state-change object reverses its suspension in the kernel, including when this process exits.
    [DllImport("ntdll.dll")]
    private static extern int NtCreateProcessStateChange(out nint state, uint access, nint attributes, SafeFileHandle process, uint reserved);

    [DllImport("ntdll.dll")]
    private static extern int NtChangeProcessState(SafeFileHandle state, SafeFileHandle process, int operation, nint info, nuint length, uint reserved);
}
