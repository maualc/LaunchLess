using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public enum LinuxExternalClientKind
{
    Steam,
    Heroic,
    Lutris
}

/// <summary>
/// Tracks external launchers started by LaunchLess on Linux (Steam, Heroic, Lutris) and optionally closes them
/// gracefully (e.g. <c>steam -shutdown</c>) after a configurable delay once the game exits, without ever touching
/// clients that were already running before LaunchLess launched the game.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxExternalClientAutoClose : IDisposable
{
    public const string EnabledPreferenceKey = "launch.autoCloseExternalClient";
    public const string DelaySecondsPreferenceKey = "launch.autoCloseExternalClientDelaySeconds";
    private const int SigTerm = 15;

    private readonly LinuxGameLauncher _launcher;
    private readonly ConcurrentDictionary<LinuxExternalClientKind, bool> _startedByLaunchLess = new();
    private readonly ConcurrentDictionary<LinuxExternalClientKind, int> _activeGameCounts = new();
    private readonly ConcurrentDictionary<LinuxExternalClientKind, CancellationTokenSource> _pendingClosures = new();
    private volatile bool _disposed;

    public LinuxExternalClientAutoClose(LinuxGameLauncher launcher)
    {
        _launcher = launcher;
    }

    public static async Task<(bool Enabled, TimeSpan Delay)> ReadPreferencesAsync(LibraryStore store, CancellationToken ct = default)
    {
        var enabledRaw = await store.GetPreferenceAsync(EnabledPreferenceKey, ct).ConfigureAwait(false);
        var delayRaw = await store.GetPreferenceAsync(DelaySecondsPreferenceKey, ct).ConfigureAwait(false);
        var enabled = string.Equals(enabledRaw, "true", StringComparison.OrdinalIgnoreCase);
        var delaySeconds = int.TryParse(delayRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 0, 300)
            : 15;
        return (enabled, TimeSpan.FromSeconds(delaySeconds));
    }

    public static async Task SavePreferencesAsync(LibraryStore store, bool enabled, int delaySeconds, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(delaySeconds, 0, 300);
        await store.SetPreferenceAsync(EnabledPreferenceKey, enabled ? "true" : "false", ct).ConfigureAwait(false);
        await store.SetPreferenceAsync(DelaySecondsPreferenceKey, clamped.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Call right before launching a game via <paramref name="client"/>. Checks whether the client is already running;
    /// if not, marks it as LaunchLess-initiated so it becomes eligible for graceful auto-close after the game exits.
    /// </summary>
    public void NotifyBeforeGameLaunch(LinuxExternalClientKind client)
    {
        if (_disposed) return;
        CancelPendingClose(client);
        var active = _activeGameCounts.AddOrUpdate(client, 1, (_, prev) => prev + 1);
        if (active == 1)
        {
            var alreadyRunning = FindClientProcesses(client).Count > 0;
            _startedByLaunchLess[client] = !alreadyRunning;
        }
    }

    /// <summary>
    /// Call when a game launched via <paramref name="client"/> exits. If no other games for that client are active,
    /// <paramref name="autoCloseEnabled"/> is true, and LaunchLess started the client, schedules a graceful shutdown
    /// after <paramref name="delay"/>.
    /// </summary>
    public void NotifyGameExited(LinuxExternalClientKind client, bool autoCloseEnabled, TimeSpan? delay = null)
    {
        if (_disposed) return;
        var remaining = _activeGameCounts.AddOrUpdate(client, 0, (_, prev) => Math.Max(0, prev - 1));
        if (remaining > 0 || !autoCloseEnabled) return;
        if (!_startedByLaunchLess.TryGetValue(client, out var ownsClient) || !ownsClient) return;

        var wait = delay ?? TimeSpan.FromSeconds(15);
        var cts = new CancellationTokenSource();
        _pendingClosures.AddOrUpdate(client, cts, (_, previous) =>
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            return cts;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cts.Token).ConfigureAwait(false);
                if (_disposed || cts.IsCancellationRequested) return;
                if (_activeGameCounts.TryGetValue(client, out var nowActive) && nowActive > 0) return;
                await CloseClientGracefullyAsync(client, cts.Token).ConfigureAwait(false);
                _startedByLaunchLess[client] = false;
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("LinuxExternalClientAutoClose", $"Failed to auto-close {client}.", error);
            }
            finally
            {
                _pendingClosures.TryRemove(new KeyValuePair<LinuxExternalClientKind, CancellationTokenSource>(client, cts));
                cts.Dispose();
            }
        });
    }

    public void CancelPendingClose(LinuxExternalClientKind client)
    {
        if (_pendingClosures.TryRemove(client, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task<bool> CloseClientGracefullyAsync(LinuxExternalClientKind client, CancellationToken ct = default)
    {
        if (client == LinuxExternalClientKind.Steam)
        {
            if (await TryRunShutdownCommandAsync("steam", ["-shutdown"], ct).ConfigureAwait(false))
                return true;
            if (await TryRunShutdownCommandAsync("flatpak", ["run", LinuxSteamInstallation.FlatpakAppId, "-shutdown"], ct).ConfigureAwait(false))
                return true;
        }

        var targets = FindClientProcesses(client);
        if (targets.Count == 0) return false;
        var signaled = false;
        foreach (var proc in targets)
        {
            if (LinuxSuspensionGuard.TrySignalProcess(proc.Id, proc.StartTime, SigTerm))
                signaled = true;
        }
        return signaled;
    }

    internal static IReadOnlyList<LinuxProcessIdentity> FindClientProcesses(LinuxExternalClientKind client, string procRoot = "/proc")
    {
        if (!Directory.Exists(procRoot)) return [];
        var matches = new List<LinuxProcessIdentity>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var directory in Directory.EnumerateDirectories(procRoot, "*", options))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || pid <= 1 || pid == Environment.ProcessId)
                continue;
            var identity = LinuxProcfs.ReadProcess(pid, procRoot);
            if (identity is not { State: not ('Z' or 'X') } proc) continue;
            if (MatchesClientCommand(client, proc.CommandName))
                matches.Add(proc);
        }
        return matches;
    }

    internal static bool MatchesClientCommand(LinuxExternalClientKind client, string commandName)
    {
        if (string.IsNullOrWhiteSpace(commandName)) return false;
        return client switch
        {
            LinuxExternalClientKind.Steam => commandName.Equals("steam", StringComparison.OrdinalIgnoreCase),
            LinuxExternalClientKind.Heroic => commandName.Equals("heroic", StringComparison.OrdinalIgnoreCase)
                || commandName.Equals("heroic-bin", StringComparison.OrdinalIgnoreCase),
            LinuxExternalClientKind.Lutris => commandName.Equals("lutris", StringComparison.OrdinalIgnoreCase)
                || commandName.Equals("lutris-wrapper", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private async Task<bool> TryRunShutdownCommandAsync(string tool, string[] args, CancellationToken ct)
    {
        var executable = _launcher.LocateExecutable(tool);
        if (executable is null) return false;
        try
        {
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var kv in _pendingClosures.ToArray())
        {
            if (_pendingClosures.TryRemove(kv.Key, out var cts))
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }
}
