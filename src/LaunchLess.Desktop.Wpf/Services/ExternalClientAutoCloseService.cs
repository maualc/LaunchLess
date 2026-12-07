using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace LaunchLess.Desktop.Services;

public sealed record ExternalClientAutoCloseSettings(
    bool Enabled,
    int DelaySeconds,
    bool OnlyIfStartedByLaunchLess,
    IReadOnlySet<string> EnabledStores)
{
    public const string EnabledPreference = "launch.autoCloseClients.enabled";
    public const string DelaySecondsPreference = "launch.autoCloseClients.delaySeconds";
    public const string OnlyIfStartedPreference = "launch.autoCloseClients.onlyIfStarted";
    public const string StoresPreference = "launch.autoCloseClients.stores";
    public const int DefaultDelaySeconds = 15;
    public const string DefaultStoresCsv = "Epic,EA,Ubisoft,BattleNet,Rockstar";

    public static IReadOnlyList<string> SupportedStores { get; } =
        ["Steam", "Epic", "GOG", "EA", "Ubisoft", "BattleNet", "Rockstar", "Xbox", "Itch"];

    public static ExternalClientAutoCloseSettings Default { get; } = new(
        Enabled: false,
        DelaySeconds: DefaultDelaySeconds,
        OnlyIfStartedByLaunchLess: true,
        EnabledStores: ParseStores(DefaultStoresCsv));

    public static HashSet<string> ParseStores(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return set;
        foreach (var raw in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var matched = SupportedStores.FirstOrDefault(store => store.Equals(raw, StringComparison.OrdinalIgnoreCase));
            if (matched is not null) set.Add(matched);
        }
        return set;
    }

    public static string SerializeStores(IEnumerable<string> stores) =>
        string.Join(",", SupportedStores.Where(store => stores.Contains(store, StringComparer.OrdinalIgnoreCase)));
}

/// <summary>
/// Automatically closes auxiliary third-party storefront clients after a game session finishes,
/// waiting a configurable grace delay so store cloud saves can finish uploading.
/// </summary>
public sealed class ExternalClientAutoCloseService : IDisposable
{
    internal sealed record ProcessMatchRule(
        string ProcessName,
        string[]? RequiredPathFragments = null,
        bool KillTree = false);

    internal sealed record StoreClientShutdownPlan(
        string Store,
        ProcessMatchRule[] DetectionProcesses,
        ProcessMatchRule[] TerminationProcesses,
        string? GracefulShutdownArguments = null,
        int GracefulWaitMs = 0,
        string? ProtocolScheme = null);

    // DetectionProcesses tracks foreground/active client processes (excluding persistent Windows services like
    // EABackgroundService so "only close clients opened by LaunchLess" is accurate).
    // TerminationProcesses closes the full client + helper tree cleanly after the cloud-save grace delay,
    // matching how Playnite handles clients that intercept WM_CLOSE and hide to the system tray.
    private static readonly IReadOnlyDictionary<string, StoreClientShutdownPlan> ShutdownPlans =
        new Dictionary<string, StoreClientShutdownPlan>(StringComparer.OrdinalIgnoreCase)
        {
            ["Steam"] = new(
                "Steam",
                DetectionProcesses: [new("steam")],
                TerminationProcesses: [new("steam", KillTree: true), new("steamwebhelper"), new("GameOverlayUI")],
                GracefulShutdownArguments: "-shutdown",
                GracefulWaitMs: 10_000,
                ProtocolScheme: "steam"),
            ["Epic"] = new(
                "Epic",
                DetectionProcesses: [new("EpicGamesLauncher")],
                TerminationProcesses:
                [
                    new("EpicGamesLauncher", KillTree: true),
                    new("EpicWebHelper"),
                    new("UnrealCEFSubProcess", RequiredPathFragments: ["Epic Games"])
                ],
                ProtocolScheme: "com.epicgames.launcher"),
            ["GOG"] = new(
                "GOG",
                DetectionProcesses: [new("GalaxyClient")],
                TerminationProcesses: [new("GalaxyClient", KillTree: true), new("GalaxyClient Helper")],
                GracefulShutdownArguments: "/command=shutdown",
                GracefulWaitMs: 8_000,
                ProtocolScheme: "goggalaxy"),
            ["EA"] = new(
                "EA",
                DetectionProcesses: [new("EADesktop"), new("EALauncher")],
                TerminationProcesses:
                [
                    new("EADesktop", KillTree: true),
                    new("EALauncher", KillTree: true),
                    new("Link2EA"),
                    new("EACefSubProcess"),
                    new("EABackgroundService")
                ],
                ProtocolScheme: "origin2"),
            ["Ubisoft"] = new(
                "Ubisoft",
                DetectionProcesses: [new("upc"), new("UbisoftConnect")],
                TerminationProcesses:
                [
                    new("upc", KillTree: true),
                    new("UbisoftConnect", KillTree: true),
                    new("UplayWebCore"),
                    new("UbisoftGameLauncher"),
                    new("UbisoftGameLauncher64")
                ],
                ProtocolScheme: "uplay"),
            ["BattleNet"] = new(
                "BattleNet",
                DetectionProcesses: [new("Battle.net")],
                TerminationProcesses:
                [
                    new("Battle.net", KillTree: true),
                    new("Agent", RequiredPathFragments: ["Battle.net", "Blizzard"])
                ],
                ProtocolScheme: "battlenet"),
            ["Rockstar"] = new(
                "Rockstar",
                DetectionProcesses:
                [
                    new("Launcher", RequiredPathFragments: ["Rockstar Games"]),
                    new("LauncherPatcher", RequiredPathFragments: ["Rockstar Games"])
                ],
                TerminationProcesses:
                [
                    new("Launcher", RequiredPathFragments: ["Rockstar Games"], KillTree: true),
                    new("LauncherPatcher", RequiredPathFragments: ["Rockstar Games"], KillTree: true),
                    new("SocialClubHelper", RequiredPathFragments: ["Rockstar Games"])
                ]),
            ["Xbox"] = new(
                "Xbox",
                DetectionProcesses: [new("XboxPcApp"), new("XboxPcAppFT")],
                TerminationProcesses: [new("XboxPcApp", KillTree: true), new("XboxPcAppFT", KillTree: true)],
                ProtocolScheme: "xbox"),
            ["Itch"] = new(
                "Itch",
                DetectionProcesses: [new("itch", RequiredPathFragments: ["itch"])],
                TerminationProcesses: [new("itch", RequiredPathFragments: ["itch"], KillTree: true)],
                ProtocolScheme: "itch")
        };

    internal static bool TryGetShutdownPlan(string store, out StoreClientShutdownPlan plan) =>
        ShutdownPlans.TryGetValue(store, out plan!);

    internal static bool MatchesRequiredPath(string? executablePath, string[]? requiredFragments)
    {
        if (requiredFragments is null || requiredFragments.Length == 0) return true;
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        foreach (var fragment in requiredFragments)
        {
            if (executablePath.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private sealed record TrackedLaunch(string Store, bool WasClientRunningBeforeLaunch);

    private readonly LibraryStore _store;
    private readonly GameLaunchService _launcher;
    private readonly ConcurrentDictionary<string, TrackedLaunch> _launches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _startedByLaunchLessStores = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingClosures = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _attached;
    private bool _disposed;

    public ExternalClientAutoCloseService(LibraryStore store, GameLaunchService launcher)
    {
        _store = store;
        _launcher = launcher;
    }

    public event Action<string>? ClientClosed;

    internal Func<string, bool> IsStoreClientRunning { get; set; } = DefaultIsStoreClientRunning;
    internal Func<string, CancellationToken, Task<bool>> CloseStoreClientAsync { get; set; } = DefaultCloseStoreClientAsync;
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = static (delay, ct) => Task.Delay(delay, ct);

    public void Attach()
    {
        if (_attached || _disposed) return;
        _attached = true;
        _launcher.LaunchRequested += NoteLaunchStarting;
        _launcher.LaunchChanged += HandleLaunchChanged;
    }

    public async Task<ExternalClientAutoCloseSettings> LoadSettingsAsync(CancellationToken ct = default)
    {
        try
        {
            var enabledRaw = await _store.GetPreferenceAsync(ExternalClientAutoCloseSettings.EnabledPreference, ct);
            var delayRaw = await _store.GetPreferenceAsync(ExternalClientAutoCloseSettings.DelaySecondsPreference, ct);
            var onlyIfStartedRaw = await _store.GetPreferenceAsync(ExternalClientAutoCloseSettings.OnlyIfStartedPreference, ct);
            var storesRaw = await _store.GetPreferenceAsync(ExternalClientAutoCloseSettings.StoresPreference, ct);

            var enabled = string.Equals(enabledRaw, "true", StringComparison.OrdinalIgnoreCase);
            var delay = int.TryParse(delayRaw, out var parsedDelay)
                ? Math.Clamp(parsedDelay, 0, 120)
                : ExternalClientAutoCloseSettings.DefaultDelaySeconds;
            var onlyIfStarted = !string.Equals(onlyIfStartedRaw, "false", StringComparison.OrdinalIgnoreCase);
            var stores = storesRaw is null
                ? ExternalClientAutoCloseSettings.ParseStores(ExternalClientAutoCloseSettings.DefaultStoresCsv)
                : ExternalClientAutoCloseSettings.ParseStores(storesRaw);
            return new ExternalClientAutoCloseSettings(enabled, delay, onlyIfStarted, stores);
        }
        catch (Exception error) when (error is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return ExternalClientAutoCloseSettings.Default;
        }
    }

    public Task SaveSettingsAsync(ExternalClientAutoCloseSettings settings, CancellationToken ct = default) =>
        _store.SetPreferencesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExternalClientAutoCloseSettings.EnabledPreference] = settings.Enabled ? "true" : "false",
            [ExternalClientAutoCloseSettings.DelaySecondsPreference] = Math.Clamp(settings.DelaySeconds, 0, 120).ToString(System.Globalization.CultureInfo.InvariantCulture),
            [ExternalClientAutoCloseSettings.OnlyIfStartedPreference] = settings.OnlyIfStartedByLaunchLess ? "true" : "false",
            [ExternalClientAutoCloseSettings.StoresPreference] = ExternalClientAutoCloseSettings.SerializeStores(settings.EnabledStores)
        }, ct);

    /// <summary>
    /// Records the client state right before a game launches via a third-party client.
    /// Managed LaunchLess installs (Legendary/gogdl/Nile) do not open official clients and are ignored.
    /// </summary>
    public void NoteLaunchStarting(string launchId, GameCopy copy)
    {
        if (string.IsNullOrWhiteSpace(launchId) || copy.IsManagedInstallation) return;
        if (!ShutdownPlans.ContainsKey(copy.Store)) return;
        CancelPendingClosure(copy.Store);
        var wasRunning = RecordLaunchStoreOwnership(copy.Store);
        _launches[launchId] = new TrackedLaunch(copy.Store, wasRunning);
    }

    private bool RecordLaunchStoreOwnership(string store)
    {
        var isRunning = SafeIsClientRunning(store);
        if (!isRunning)
        {
            _startedByLaunchLessStores[store] = 0;
            return false;
        }
        // If LaunchLess already started this client for an overlapping or just-ended game, keep ownership.
        return !_startedByLaunchLessStores.ContainsKey(store);
    }

    internal Task HandleLaunchChangedAsync(GameLaunchSnapshot snapshot) => ProcessLaunchChangedAsync(snapshot);

    private void HandleLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (_disposed) return;
        _ = ProcessLaunchChangedAsync(snapshot);
    }

    private async Task ProcessLaunchChangedAsync(GameLaunchSnapshot snapshot)
    {
        try
        {
            if (snapshot.State == GameLaunchState.Requested)
            {
                if (!_launches.ContainsKey(snapshot.LaunchId) && snapshot.GameCopyId > 0)
                {
                    var store = await ResolveCopyStoreAsync(snapshot.GameId, snapshot.GameCopyId, _shutdown.Token);
                    if (store is not null)
                    {
                        CancelPendingClosure(store);
                        _launches.TryAdd(snapshot.LaunchId, new TrackedLaunch(store, RecordLaunchStoreOwnership(store)));
                    }
                }
                return;
            }

            if (!snapshot.IsTerminal) return;
            if (!_launches.TryRemove(snapshot.LaunchId, out var tracked)) return;
            if (snapshot.State != GameLaunchState.Ended)
            {
                if (!_launches.Values.Any(active => active.Store.Equals(tracked.Store, StringComparison.OrdinalIgnoreCase))
                    && !SafeIsClientRunning(tracked.Store))
                    _startedByLaunchLessStores.TryRemove(tracked.Store, out _);
                return;
            }

            var settings = await LoadSettingsAsync(_shutdown.Token);
            if (!settings.Enabled || !settings.EnabledStores.Contains(tracked.Store)) return;
            if (settings.OnlyIfStartedByLaunchLess && tracked.WasClientRunningBeforeLaunch) return;

            await ScheduleStoreCloseAsync(tracked.Store, settings.DelaySeconds);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { AppDiagnosticsLog.Warning("AutoClose", $"Launch state transition failed for {snapshot.LaunchId}", error); }
    }

    private async Task<string?> ResolveCopyStoreAsync(long gameId, long copyId, CancellationToken ct)
    {
        try
        {
            var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, ct);
            var copy = games.FirstOrDefault(g => g.Id == gameId)?.SourceCopies.FirstOrDefault(c => c.Id == copyId);
            if (copy is null || copy.IsManagedInstallation || !ShutdownPlans.ContainsKey(copy.Store)) return null;
            return copy.Store;
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("AutoClose", $"Failed to resolve store copy {copyId} for game {gameId}", error);
            return null;
        }
    }

    private async Task ScheduleStoreCloseAsync(string store, int delaySeconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var token = cts.Token;
        var previous = _pendingClosures.AddOrUpdate(store, cts, (_, existing) =>
        {
            try { existing.Cancel(); } catch (ObjectDisposedException) { }
            return cts;
        });
        if (!ReferenceEquals(previous, cts))
        {
            cts.Dispose();
            return;
        }

        try
        {
            if (delaySeconds > 0)
                await DelayAsync(TimeSpan.FromSeconds(delaySeconds), token);
            token.ThrowIfCancellationRequested();

            // Do not close the client if another active LaunchLess game is still using this store.
            if (_launches.Values.Any(active => active.Store.Equals(store, StringComparison.OrdinalIgnoreCase)))
                return;

            if (!SafeIsClientRunning(store))
            {
                _startedByLaunchLessStores.TryRemove(store, out _);
                return;
            }
            if (await CloseStoreClientAsync(store, token))
            {
                _startedByLaunchLessStores.TryRemove(store, out _);
                AppDiagnosticsLog.Info("AutoClose", $"Closed store client {store}");
                ClientClosed?.Invoke(store);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_pendingClosures).Remove(new(store, cts));
            cts.Dispose();
        }
    }

    private void CancelPendingClosure(string store)
    {
        if (_pendingClosures.TryRemove(store, out var existing))
        {
            try { existing.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private bool SafeIsClientRunning(string store)
    {
        try { return IsStoreClientRunning(store); }
        catch { return false; }
    }

    private static bool DefaultIsStoreClientRunning(string store)
    {
        if (!ShutdownPlans.TryGetValue(store, out var plan)) return false;
        return AnyMatchingProcessRunning(plan.DetectionProcesses);
    }

    private static bool AnyMatchingProcessRunning(ProcessMatchRule[] rules)
    {
        foreach (var rule in rules)
        {
            var processes = Process.GetProcessesByName(rule.ProcessName);
            try
            {
                foreach (var proc in processes)
                {
                    try
                    {
                        if (proc.HasExited) continue;
                        if (rule.RequiredPathFragments is null || rule.RequiredPathFragments.Length == 0)
                            return true;
                        var exePath = ReadProcessExecutablePath(proc);
                        if (MatchesRequiredPath(exePath, rule.RequiredPathFragments))
                            return true;
                    }
                    catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ExternalClientAutoCloseService", "ExternalClientAutoCloseService suppressed exception", diagnosticError); }
                }
            }
            finally
            {
                foreach (var proc in processes) proc.Dispose();
            }
        }
        return false;
    }

    private static string? ReadProcessExecutablePath(Process proc)
    {
        try
        {
            var fromKernel = LocalProcessTree.ReadExecutablePath(checked((uint)proc.Id));
            if (!string.IsNullOrWhiteSpace(fromKernel)) return fromKernel;
        }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ExternalClientAutoCloseService", "ExternalClientAutoCloseService suppressed exception", diagnosticError); }
        try { return proc.MainModule?.FileName; }
        catch { return null; }
    }

    private static string? ResolveGracefulExecutablePath(StoreClientShutdownPlan plan)
    {
        // Prefer the executable of the actually running client process first.
        foreach (var rule in plan.DetectionProcesses)
        {
            var processes = Process.GetProcessesByName(rule.ProcessName);
            try
            {
                foreach (var proc in processes)
                {
                    try
                    {
                        if (proc.HasExited) continue;
                        var exePath = ReadProcessExecutablePath(proc);
                        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath)
                            && MatchesRequiredPath(exePath, rule.RequiredPathFragments))
                            return exePath;
                    }
                    catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ExternalClientAutoCloseService", "ExternalClientAutoCloseService suppressed exception", diagnosticError); }
                }
            }
            finally
            {
                foreach (var proc in processes) proc.Dispose();
            }
        }

        if (plan.Store.Equals("Steam", StringComparison.OrdinalIgnoreCase))
        {
            var steam = SteamClientProbe.Read();
            if (!string.IsNullOrWhiteSpace(steam.ExecutablePath) && File.Exists(steam.ExecutablePath))
                return steam.ExecutablePath;
        }

        if (!string.IsNullOrWhiteSpace(plan.ProtocolScheme))
        {
            var fromProtocol = ExternalClientAvailability.FindProtocolExecutable(plan.ProtocolScheme);
            if (!string.IsNullOrWhiteSpace(fromProtocol) && File.Exists(fromProtocol))
                return fromProtocol;
        }

        return null;
    }

    private static async Task<bool> WaitForProcessesToExitAsync(ProcessMatchRule[] rules, int timeoutMs, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (!AnyMatchingProcessRunning(rules)) return true;
            await Task.Delay(250, ct);
        }
        return !AnyMatchingProcessRunning(rules);
    }

    private static bool TerminateMatchingProcesses(ProcessMatchRule[] rules, CancellationToken ct)
    {
        var terminatedAny = false;
        foreach (var rule in rules)
        {
            var processes = Process.GetProcessesByName(rule.ProcessName);
            try
            {
                foreach (var proc in processes)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (proc.HasExited) continue;
                        if (rule.RequiredPathFragments is { Length: > 0 })
                        {
                            var exePath = ReadProcessExecutablePath(proc);
                            if (!MatchesRequiredPath(exePath, rule.RequiredPathFragments)) continue;
                        }
                        proc.Kill(entireProcessTree: rule.KillTree);
                        terminatedAny = true;
                    }
                    catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ExternalClientAutoCloseService", "ExternalClientAutoCloseService suppressed exception", diagnosticError); }
                }
            }
            finally
            {
                foreach (var proc in processes) proc.Dispose();
            }
        }
        return terminatedAny;
    }

    private static async Task<bool> DefaultCloseStoreClientAsync(string store, CancellationToken ct)
    {
        if (!ShutdownPlans.TryGetValue(store, out var plan)) return false;
        if (!AnyMatchingProcessRunning(plan.DetectionProcesses)) return false;

        // Clients with an official graceful shutdown CLI (Steam -shutdown, GOG Galaxy /command=shutdown)
        // are asked to exit cleanly first and polled until they actually exit.
        if (!string.IsNullOrWhiteSpace(plan.GracefulShutdownArguments) && plan.GracefulWaitMs > 0)
        {
            var executablePath = ResolveGracefulExecutablePath(plan);
            if (!string.IsNullOrWhiteSpace(executablePath))
            {
                try
                {
                    using var shutdown = Process.Start(new ProcessStartInfo(executablePath, plan.GracefulShutdownArguments)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory
                    });
                    if (shutdown is not null)
                    {
                        var exitedCleanly = await WaitForProcessesToExitAsync(plan.DetectionProcesses, plan.GracefulWaitMs, ct);
                        if (exitedCleanly)
                        {
                            // Brief settle window so graceful shutdown finishes tearing down web helpers cleanly.
                            await Task.Delay(500, ct);
                            return true;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ExternalClientAutoCloseService", "ExternalClientAutoCloseService suppressed exception", diagnosticError); }
            }
        }

        // Clients without a graceful CLI (Epic, EA, Ubisoft, Battle.net, Rockstar) intercept WM_CLOSE and
        // minimize to the system tray instead of exiting. After the configured cloud-save grace delay (or if a
        // graceful CLI shutdown timed out), terminate the client process tree and lingering helpers completely.
        var closedAny = TerminateMatchingProcesses(plan.TerminationProcesses, ct);
        var exited = await WaitForProcessesToExitAsync(plan.DetectionProcesses, timeoutMs: 2500, ct);
        if (!exited)
        {
            // One final sweep in case a watchdog/helper respawned a child process right as the main client exited.
            closedAny |= TerminateMatchingProcesses(plan.TerminationProcesses, ct);
            exited = await WaitForProcessesToExitAsync(plan.DetectionProcesses, timeoutMs: 1500, ct);
        }
        return closedAny || exited;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_attached)
        {
            _launcher.LaunchRequested -= NoteLaunchStarting;
            _launcher.LaunchChanged -= HandleLaunchChanged;
        }
        _shutdown.Cancel();
        foreach (var pair in _pendingClosures)
        {
            try { pair.Value.Cancel(); } catch (ObjectDisposedException) { }
        }
        _pendingClosures.Clear();
        _startedByLaunchLessStores.Clear();
        _shutdown.Dispose();
    }
}
