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
        ["Steam", "Epic", "GOG", "EA", "Ubisoft", "BattleNet", "Rockstar"];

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
    private static readonly IReadOnlyDictionary<string, string[]> StoreProcessNames =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Steam"] = ["steam"],
            ["Epic"] = ["EpicGamesLauncher"],
            ["GOG"] = ["GalaxyClient"],
            ["EA"] = ["EADesktop", "EABackgroundService"],
            ["Ubisoft"] = ["upc", "UbisoftConnect"],
            ["BattleNet"] = ["Battle.net"],
            ["Rockstar"] = ["Launcher", "LauncherPatcher"]
        };

    private sealed record TrackedLaunch(string Store, bool WasClientRunningBeforeLaunch);

    private readonly LibraryStore _store;
    private readonly GameLaunchService _launcher;
    private readonly ConcurrentDictionary<string, TrackedLaunch> _launches = new(StringComparer.Ordinal);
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
        if (!StoreProcessNames.ContainsKey(copy.Store)) return;
        CancelPendingClosure(copy.Store);
        var wasRunning = SafeIsClientRunning(copy.Store);
        _launches[launchId] = new TrackedLaunch(copy.Store, wasRunning);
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
                        _launches.TryAdd(snapshot.LaunchId, new TrackedLaunch(store, SafeIsClientRunning(store)));
                    }
                }
                return;
            }

            if (!snapshot.IsTerminal) return;
            if (!_launches.TryRemove(snapshot.LaunchId, out var tracked)) return;
            if (snapshot.State != GameLaunchState.Ended) return;

            var settings = await LoadSettingsAsync(_shutdown.Token);
            if (!settings.Enabled || !settings.EnabledStores.Contains(tracked.Store)) return;
            if (settings.OnlyIfStartedByLaunchLess && tracked.WasClientRunningBeforeLaunch) return;

            await ScheduleStoreCloseAsync(tracked.Store, settings.DelaySeconds);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<string?> ResolveCopyStoreAsync(long gameId, long copyId, CancellationToken ct)
    {
        try
        {
            var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, ct);
            var copy = games.FirstOrDefault(g => g.Id == gameId)?.SourceCopies.FirstOrDefault(c => c.Id == copyId);
            if (copy is null || copy.IsManagedInstallation || !StoreProcessNames.ContainsKey(copy.Store)) return null;
            return copy.Store;
        }
        catch { return null; }
    }

    private async Task ScheduleStoreCloseAsync(string store, int delaySeconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var previous = _pendingClosures.AddOrUpdate(store, cts, (_, existing) =>
        {
            try { existing.Cancel(); existing.Dispose(); } catch { }
            return cts;
        });
        if (!ReferenceEquals(previous, cts)) return;

        try
        {
            if (delaySeconds > 0)
                await DelayAsync(TimeSpan.FromSeconds(delaySeconds), cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            // Do not close the client if another active LaunchLess game is still using this store.
            if (_launches.Values.Any(active => active.Store.Equals(store, StringComparison.OrdinalIgnoreCase)))
                return;

            if (!SafeIsClientRunning(store)) return;
            if (await CloseStoreClientAsync(store, cts.Token))
                ClientClosed?.Invoke(store);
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
            try { existing.Cancel(); existing.Dispose(); } catch { }
        }
    }

    private bool SafeIsClientRunning(string store)
    {
        try { return IsStoreClientRunning(store); }
        catch { return false; }
    }

    private static bool DefaultIsStoreClientRunning(string store)
    {
        if (!StoreProcessNames.TryGetValue(store, out var names)) return false;
        foreach (var name in names)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length > 0) return true;
            }
            finally
            {
                foreach (var proc in processes) proc.Dispose();
            }
        }
        return false;
    }

    private static async Task<bool> DefaultCloseStoreClientAsync(string store, CancellationToken ct)
    {
        if (!StoreProcessNames.TryGetValue(store, out var names)) return false;

        // Steam supports an official graceful shutdown flag.
        if (store.Equals("Steam", StringComparison.OrdinalIgnoreCase))
        {
            var steam = SteamClientProbe.Read();
            if (!string.IsNullOrWhiteSpace(steam.ExecutablePath) && File.Exists(steam.ExecutablePath))
            {
                try
                {
                    using var shutdown = Process.Start(new ProcessStartInfo(steam.ExecutablePath, "-shutdown")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (shutdown is not null)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), ct);
                        return true;
                    }
                }
                catch { }
            }
        }

        var closedAny = false;
        foreach (var name in names)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var proc in processes)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (proc.HasExited) continue;
                        if (proc.CloseMainWindow())
                        {
                            closedAny = true;
                            continue;
                        }
                        proc.Kill(entireProcessTree: false);
                        closedAny = true;
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var proc in processes) proc.Dispose();
            }
        }
        return closedAny;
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
            try { pair.Value.Cancel(); pair.Value.Dispose(); } catch { }
        }
        _pendingClosures.Clear();
        _shutdown.Dispose();
    }
}
