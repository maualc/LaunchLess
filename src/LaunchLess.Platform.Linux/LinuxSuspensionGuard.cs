using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Services;
using Microsoft.Win32.SafeHandles;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxPausedStateEntry(int Pid, ulong StartTime, string? CgroupDirectory);

[SupportedOSPlatform("linux")]
public static class LinuxSuspensionGuard
{
    public const string Command = "--launchless-resume-guard";
    private const int SigStop = 19;
    private const int SigCont = 18;
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private const int MaximumProcesses = 256;

    private static readonly HashSet<string> DefaultExcludedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "pipewire", "pipewire-pulse", "wireplumber", "pulseaudio", "dbus-daemon", "systemd"
    };

    private static readonly string[] QuickResumeBlockedSubstrings =
    [
        "EasyAntiCheat", "start_protected_game", "BEService", "BEDaisy", "BattlEye",
        "EAAntiCheat", "JavelinAntiCheat", "GameGuard", "XignCode", "PnkBstr", "nProtect"
    ];

    private static readonly HashSet<string> QuickResumeBlockedExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "vgk", "vgk.sys", "vgc", "vgc.exe", "eac", "eac_launcher", "eac_launcher.exe",
        "beservice", "beservice.exe", "bedaisy", "bedaisy.sys", "eaanticheat.gameservice.exe"
    };

    public static bool IsQuickResumeBlockedCommand(string? commandOrPath)
    {
        if (string.IsNullOrWhiteSpace(commandOrPath)) return false;
        var trimmed = commandOrPath.Trim();
        var fileName = Path.GetFileName(trimmed.Replace('\\', '/'));
        if (QuickResumeBlockedExactNames.Contains(fileName)
            || QuickResumeBlockedExactNames.Contains(Path.GetFileNameWithoutExtension(fileName)))
            return true;
        foreach (var token in QuickResumeBlockedSubstrings)
        {
            if (trimmed.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool HasQuickResumeBlockingProcess(IReadOnlyList<LinuxProcessInfo> tree) =>
        HasQuickResumeBlockingProcess(tree, out _);

    public static bool HasQuickResumeBlockingProcess(IReadOnlyList<LinuxProcessInfo> tree, out string? detectedProcessName)
    {
        detectedProcessName = null;
        if (tree is null || tree.Count == 0) return false;
        foreach (var proc in tree)
        {
            if (IsQuickResumeBlockedCommand(proc.CommandName)
                || IsQuickResumeBlockedCommand(proc.ExecutablePath)
                || IsQuickResumeBlockedCommand(proc.CommandLine))
            {
                detectedProcessName = !string.IsNullOrWhiteSpace(proc.CommandName)
                    ? proc.CommandName
                    : Path.GetFileName(proc.ExecutablePath ?? "anti-cheat");
                return true;
            }
        }
        return false;
    }

    public static bool IsExcludedFromPause(string commandName, bool excludeWineserver = false) =>
        !string.IsNullOrEmpty(commandName)
        && (DefaultExcludedCommands.Contains(commandName)
            || (excludeWineserver && commandName.Equals("wineserver", StringComparison.OrdinalIgnoreCase)));

    public static bool TrySetCgroupFrozen(string? cgroupDirectory, bool frozen)
    {
        if (string.IsNullOrWhiteSpace(cgroupDirectory)) return false;
        var freezeFile = Path.Combine(cgroupDirectory, "cgroup.freeze");
        if (!File.Exists(freezeFile)) return false;
        try
        {
            File.WriteAllText(freezeFile, frozen ? "1" : "0");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool TrySignalProcess(int pid, ulong expectedStartTime, int signal)
    {
        if (pid < 2 || pid == Environment.ProcessId) return false;
        var fd = OpenPid(pid, 0);
        if (fd < 0) return false;
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (LinuxProcfs.ReadProcess(pid) is { } current && current.StartTime == expectedStartTime)
            return SendSignal(handle, signal, 0, 0) == 0;
        return false;
    }

    internal static void SendTerminateOrKill(IReadOnlyList<LinuxProcessIdentity> processes, bool forceKill)
    {
        var sig = forceKill ? SigKill : SigTerm;
        foreach (var proc in processes)
            _ = TrySignalProcess(proc.Id, proc.StartTime, sig);
    }

    public static string GetPausedStateFilePath(string runtimeDirectory) =>
        Path.Combine(runtimeDirectory, "paused.json");

    public static void SavePausedState(string runtimeDirectory, IReadOnlyList<LinuxPausedStateEntry> entries)
    {
        try
        {
            FileSystemPaths.EnsurePrivateDirectory(runtimeDirectory);
            var file = GetPausedStateFilePath(runtimeDirectory);
            if (entries.Count == 0)
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries));
            FileSystemPaths.EnsurePrivateFile(temp);
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static int RecoverOrphanedPausedProcesses(string runtimeDirectory)
    {
        var file = GetPausedStateFilePath(runtimeDirectory);
        if (!File.Exists(file)) return 0;
        var recovered = 0;
        try
        {
            var entries = JsonSerializer.Deserialize<LinuxPausedStateEntry[]>(File.ReadAllText(file)) ?? [];
            var thawedCgroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.CgroupDirectory) && thawedCgroups.Add(entry.CgroupDirectory))
                {
                    if (TrySetCgroupFrozen(entry.CgroupDirectory, frozen: false))
                        recovered++;
                }
                if (entry.Pid > 1 && TrySignalProcess(entry.Pid, entry.StartTime, SigCont))
                    recovered++;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppDiagnosticsLog.Warning("LinuxSuspensionGuard", "Failed to read paused.json recovery file.", error);
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
        return recovered;
    }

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
        var filtered = processes.Where(p => !IsExcludedFromPause(p.CommandName)).ToArray();
        if (filtered.Length == 0) filtered = processes.ToArray();
        if (filtered.Length is < 1 or > MaximumProcesses) throw new InvalidOperationException("The game process group cannot be paused.");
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
                request.Write(filtered.Length);
                foreach (var process in filtered)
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
            && current.StartTime == expectedStart && !IsExcludedFromPause(current.CommandName)
            && SendSignal(handle, SigStop, 0, 0) == 0) return handle;
        handle.Dispose();
        return null;
    }

    [DllImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    private static extern int OpenPid(int pid, uint flags);

    [DllImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static extern int SendSignal(SafeFileHandle fd, int signal, nint info, uint flags);
}
