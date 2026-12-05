using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public static class LinuxSuspensionGuard
{
    public const string Command = "--launchless-resume-guard";
    private const int SigStop = 19;
    private const int SigCont = 18;
    private const int MaximumProcesses = 256;

    public static int Run(Stream input, Stream output)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            using var request = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
            var session = request.ReadInt32();
            var count = request.ReadInt32();
            if (session < 2 || count is < 1 or > MaximumProcesses) return 2;
            var identities = new (int Id, ulong StartTime)[count];
            for (var index = 0; index < count; index++) identities[index] = (request.ReadInt32(), request.ReadUInt64());
            foreach (var identity in identities)
            {
                if (TryPause(identity.Id, session, identity.StartTime) is { } handle) handles.Add(handle);
            }
            output.WriteByte(handles.Count > 0 ? (byte)1 : (byte)0);
            output.Flush();
            if (handles.Count > 0) input.ReadByte();
            return 0;
        }
        catch (Exception error) when (error is IOException or EntryPointNotFoundException or DllNotFoundException)
        {
            return 1;
        }
        finally
        {
            foreach (var handle in handles)
            {
                using (handle) SendSignal(handle, SigCont, 0, 0);
            }
        }
    }

    internal static async Task<Process> PauseAsync(int session, IReadOnlyList<LinuxProcessIdentity> processes, CancellationToken ct)
    {
        if (processes.Count is < 1 or > MaximumProcesses) throw new InvalidOperationException("The game process group cannot be paused.");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The resume guard executable is unavailable.");
        var command = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        if (Path.GetFileName(executable) == "dotnet")
        {
            var assembly = System.Reflection.Assembly.GetEntryAssembly()?.Location
                ?? throw new InvalidOperationException("The resume guard assembly is unavailable.");
            command.ArgumentList.Add(assembly);
        }
        command.ArgumentList.Add(Command);
        var guard = Process.Start(command) ?? throw new InvalidOperationException("The game resume guard could not be started.");
        try
        {
            using (var request = new BinaryWriter(guard.StandardInput.BaseStream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                request.Write(session);
                request.Write(processes.Count);
                foreach (var process in processes)
                {
                    request.Write(process.Id);
                    request.Write(process.StartTime);
                }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var reply = new byte[1];
            await guard.StandardOutput.BaseStream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
            if (reply[0] != 1) throw new InvalidOperationException("The game process could not be paused.");
            return guard;
        }
        catch
        {
            guard.StandardInput.Close();
            guard.Dispose();
            throw;
        }
    }

    internal static async Task ResumeAsync(Process guard)
    {
        using (guard)
        {
            guard.StandardInput.Close();
            await guard.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    private static SafeFileHandle? TryPause(int id, int session, ulong expectedStart)
    {
        if (id < 2 || id == Environment.ProcessId) return null;
        var fd = OpenPid(id, 0);
        if (fd < 0) return null;
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (LinuxProcfs.ReadProcess(id) is { State: not ('T' or 't') } current && current.Session == session
            && current.StartTime == expectedStart && SendSignal(handle, SigStop, 0, 0) == 0) return handle;
        handle.Dispose();
        return null;
    }

    [DllImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    private static extern int OpenPid(int pid, uint flags);

    [DllImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static extern int SendSignal(SafeFileHandle fd, int signal, nint info, uint flags);
}
