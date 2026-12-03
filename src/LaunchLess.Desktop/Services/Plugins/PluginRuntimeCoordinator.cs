using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Friends;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Plugins.Adapters;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.PluginSdk;
using System.Diagnostics;

namespace LaunchLess.Desktop.Services.Plugins;

public sealed record CombinedPluginGameAction(
    string PluginId,
    string PluginName,
    string ActionId,
    string Label,
    bool IsDeclarative,
    Uri? DeclarativeUri = null,
    bool ConfirmBeforeRun = false);

public sealed partial class PluginRuntimeCoordinator : IAsyncDisposable
{
    private readonly LibraryStore _store;
    private readonly string _profileDataRoot;
    private readonly PluginManagerService _manager;
    private readonly PluginHostClient _host;
    private readonly GameLaunchService? _launcher;
    private readonly InAppNotificationCenter? _notifications;
    private bool _attachedToLauncher;
    private bool _disposed;

    public PluginRuntimeCoordinator(
        LibraryStore store,
        string pluginsRoot,
        string profileDataRoot,
        string appVersion,
        GameLaunchService? launcher = null,
        InAppNotificationCenter? notifications = null,
        string? hostExecutablePath = null)
    {
        _store = store;
        _profileDataRoot = Path.GetFullPath(profileDataRoot);
        _manager = new PluginManagerService(store, pluginsRoot, profileDataRoot);
        _host = new PluginHostClient(_manager, store, profileDataRoot, appVersion, notifications, hostExecutablePath);
        _launcher = launcher;
        _notifications = notifications;
        _manager.PluginsChanged += OnPluginsChanged;
        _host.HostCrashed += OnHostCrashed;
    }

    public PluginManagerService Manager => _manager;
    internal PluginHostClient Host => _host;
    public bool IsHostRunning => _host.IsRunning;
    public int? HostProcessId => _host.HostProcessId;
    public bool HasCodeActionPlugins => _host.LoadedPlugins.Any(p => p.Interfaces.Contains("actions"));

    public event Action? ProvidersChanged;
    public event Action<PluginHostCrashInfo>? HostCrashed;

    public async Task InitializeAsync(bool forceNoPlugins = false, CancellationToken ct = default)
    {
        await _manager.InitializeAsync(forceNoPlugins, ct).ConfigureAwait(false);
        AttachLauncherEvents();

        if (_manager.IsSafeModeActive)
        {
            _notifications?.Enqueue(new InAppNotification(
                "plugins:safe-mode",
                InAppNotificationKind.Warning,
                "Modo seguro de plugins activo",
                "Se omitieron los plugins de código tras un cierre inesperado o inicio con --no-plugins."), DateTimeOffset.UtcNow);
        }
        else
        {
            await _host.SyncEnabledCodePluginsAsync(ct).ConfigureAwait(false);
        }

        ConnectionProviderRegistry.SetPluginProviders(GetLibraryProviderDefinitions());
        ProvidersChanged?.Invoke();
    }

    public void MarkStartupCompleted() => _manager.MarkStartupCompleted();

    public async Task SyncRuntimeAsync(CancellationToken ct = default)
    {
        await _host.SyncEnabledCodePluginsAsync(ct).ConfigureAwait(false);
        ConnectionProviderRegistry.SetPluginProviders(GetLibraryProviderDefinitions());
        ProvidersChanged?.Invoke();
    }

    public async Task ReloadPluginAsync(string pluginId, CancellationToken ct = default)
    {
        await _host.ReloadPluginAsync(pluginId, ct).ConfigureAwait(false);
        ProvidersChanged?.Invoke();
    }

    public async Task RetryFaultedPluginAsync(string pluginId, CancellationToken ct = default)
    {
        await _manager.RetryFaultedPluginAsync(pluginId, ct).ConfigureAwait(false);
        await SyncRuntimeAsync(ct).ConfigureAwait(false);
    }

    public async Task UninstallPluginAsync(string pluginId, CancellationToken ct = default)
    {
        var wasDotNet = _manager.FindPlugin(pluginId)?.Manifest.Kind == PluginKind.DotNet;
        await _manager.DisableAsync(pluginId, ct).ConfigureAwait(false);
        if (wasDotNet)
            await _host.ForceReleasePluginAssembliesAsync(ct).ConfigureAwait(false);
        else
            await _host.SyncEnabledCodePluginsAsync(ct).ConfigureAwait(false);

        await _manager.CompleteUninstallFilesAndDataAsync(pluginId, ct).ConfigureAwait(false);
        await SyncRuntimeAsync(ct).ConfigureAwait(false);
    }

    public async Task ExitSafeModeAsync(bool disableSuspectsFirst, CancellationToken ct = default)
    {
        _host.ResetCrashCounter();
        await _manager.ExitSafeModeAsync(disableSuspectsFirst, ct).ConfigureAwait(false);
        await SyncRuntimeAsync(ct).ConfigureAwait(false);
    }

    private void OnHostCrashed(PluginHostCrashInfo info)
    {
        if (_notifications is not null)
        {
            var title = LocalizationService.TranslateKey(info.CircuitBreakerTripped
                ? "PluginsHostSafeModeNotifTitle"
                : "PluginsHostRecoveredNotifTitle");
            var body = info.CircuitBreakerTripped
                ? LocalizationService.TranslateKey("PluginsHostSafeModeNotifBody")
                : !string.IsNullOrWhiteSpace(info.InFlightPluginId)
                    ? LocalizationService.FormatKey("PluginsHostRecoveredInFlightBody", info.InFlightPluginId)
                    : LocalizationService.TranslateKey("PluginsHostRecoveredGenericBody");
            _notifications.Enqueue(new InAppNotification(
                $"plugins:host-crash:{DateTimeOffset.UtcNow.Ticks}",
                InAppNotificationKind.Warning,
                title,
                body), DateTimeOffset.UtcNow);
        }

        HostCrashed?.Invoke(info);
        ConnectionProviderRegistry.SetPluginProviders(GetLibraryProviderDefinitions());
        ProvidersChanged?.Invoke();
    }

    public IReadOnlyList<IGameMetadataProvider> GetMetadataProviders() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("metadata"))
            .Select(p => (IGameMetadataProvider)new PluginMetadataProviderAdapter(p.PluginId, p.MetadataProviderName ?? p.PluginName, _host))
            .ToArray();

    public IReadOnlyList<IGameOffersProvider> GetOffersProviders() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("offers"))
            .Select(p => (IGameOffersProvider)new PluginOffersProviderAdapter(p.PluginId, p.OffersProviderName ?? p.PluginName, _host))
            .ToArray();

    public IReadOnlyList<IAchievementTargetProvider> GetAchievementProviders() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("achievements"))
            .Select(p => (IAchievementTargetProvider)new PluginAchievementProviderAdapter(p.PluginId, p.AchievementProviderName ?? p.PluginName, _host))
            .ToArray();

    public IReadOnlyList<IFriendSource> GetFriendSources() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("friends"))
            .Select(p => (IFriendSource)new PluginFriendSourceAdapter(p.PluginId, p.FriendProviderName ?? p.PluginName, _host))
            .ToArray();

    public IReadOnlyList<ConnectionProviderDefinition> GetLibraryProviderDefinitions() =>
        _host.LoadedPlugins
            .Where(p => p.Interfaces.Contains("library"))
            .Where(p => _manager.FindPlugin(p.PluginId)?.Manifest.EffectivePermissions.AllowsCopyWrite == true)
            .Select(p => new ConnectionProviderDefinition(
                $"plugin:{p.PluginId}",
                p.LibraryProviderName ?? p.PluginName,
                "plugin",
                StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalLaunch | StorefrontCapability.LocalPlaytime))
            .ToArray();

    public bool HasLibraryProvider(string pluginId) =>
        _host.LoadedPlugins.Any(p => string.Equals(p.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) && p.Interfaces.Contains("library"))
        && _manager.FindPlugin(pluginId)?.Manifest.EffectivePermissions.AllowsCopyWrite == true;

    public async Task<PluginLibraryImportReport> SyncLibraryProviderAsync(string pluginId, CancellationToken ct = default)
    {
        var record = _manager.FindPlugin(pluginId)
            ?? throw new InvalidOperationException("El plugin no está instalado.");
        if (!record.IsEnabled)
            throw new InvalidOperationException("Activa el plugin antes de sincronizar su biblioteca.");
        if (!record.Manifest.EffectivePermissions.AllowsCopyWrite)
            throw new UnauthorizedAccessException("El plugin no tiene permiso de escritura de copias (writeCopies).");

        var snapshot = await _host.InvokePluginAsync<PluginLibrarySnapshot>(
            pluginId, "library.read", null, isProviderCall: true, ct).ConfigureAwait(false);
        if (snapshot is null)
            throw new InvalidOperationException("El plugin no devolvió datos de biblioteca.");

        return await _store.ImportPluginLibraryAsync(pluginId, snapshot, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CombinedPluginGameAction>> GetGameActionsAsync(Game game, CancellationToken ct = default)
    {
        var results = new List<CombinedPluginGameAction>();
        foreach (var decl in _manager.GetDeclarativeGameActions(game))
        {
            results.Add(new CombinedPluginGameAction(
                decl.PluginId, decl.PluginName, decl.ActionId, decl.Label,
                IsDeclarative: true, DeclarativeUri: decl.TargetUri));
        }

        var gameDto = ToPluginGameInfo(game);
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("actions")))
        {
            var actions = await _host.InvokePluginAsync<PluginGameAction[]>(
                loaded.PluginId, "actions.list", gameDto, isProviderCall: false, ct).ConfigureAwait(false);
            if (actions is null) continue;
            foreach (var act in actions)
            {
                if (string.IsNullOrWhiteSpace(act.ActionId) || string.IsNullOrWhiteSpace(act.Label)) continue;
                results.Add(new CombinedPluginGameAction(
                    loaded.PluginId, loaded.PluginName, act.ActionId, act.Label,
                    IsDeclarative: false, ConfirmBeforeRun: act.ConfirmBeforeRun));
            }
        }

        return results;
    }

    public async Task<PluginActionResult> ExecuteGameActionAsync(CombinedPluginGameAction action, Game game, CancellationToken ct = default)
    {
        if (action.IsDeclarative)
        {
            if (action.DeclarativeUri is null || action.DeclarativeUri.Scheme != Uri.UriSchemeHttps)
                return new PluginActionResult(false, "La acción declarativa no tiene una URL HTTPS válida.");
            Process.Start(new ProcessStartInfo(action.DeclarativeUri.AbsoluteUri) { UseShellExecute = true });
            return new PluginActionResult(true, null, action.DeclarativeUri.AbsoluteUri);
        }

        var result = await _host.InvokePluginAsync<PluginActionResult>(
            action.PluginId,
            "actions.execute",
            new { actionId = action.ActionId, game = ToPluginGameInfo(game) },
            isProviderCall: false,
            ct).ConfigureAwait(false);

        if (result is { Succeeded: true, OpenUrl: { Length: > 0 } url }
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps)
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }

        return result ?? new PluginActionResult(false, "El plugin no devolvió respuesta.");
    }

    internal static PluginGameInfo ToPluginGameInfo(Game game) => new(
        game.Id,
        game.Title,
        game.Platform,
        game.ExecutablePath,
        game.WorkingDirectory,
        game.Tags,
        game.IsFavorite,
        game.IsInstalled,
        game.PlaytimeSeconds,
        game.LastPlayedAtUtc,
        game.SourceCopies.Select(c => new PluginGameCopyInfo(
            c.Id, c.Store, c.ExternalId, c.LaunchTarget, c.WorkingDirectory, c.IsInstalled, c.PlaytimeSeconds)).ToArray());

    private void AttachLauncherEvents()
    {
        if (_launcher is null || _attachedToLauncher) return;
        _attachedToLauncher = true;
        _launcher.LaunchChanged += OnLaunchChanged;
        _launcher.SessionCompleted += OnSessionCompleted;
    }

    private void OnLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (_disposed || !_host.IsRunning) return;
        string? method = snapshot.State switch
        {
            GameLaunchState.Requested => "lifecycle.launching",
            GameLaunchState.GameObserved => "lifecycle.observed",
            _ => null
        };
        if (method is null) return;

        var requiredHook = snapshot.State == GameLaunchState.Requested ? "preLaunch" : "observe";
        var evt = new PluginGameEvent(
            snapshot.LaunchId,
            snapshot.GameId,
            snapshot.GameCopyId,
            snapshot.GameTitle,
            snapshot.Store,
            snapshot.Process?.ExecutablePath,
            snapshot.Process?.ProcessId,
            snapshot.UpdatedAtUtc);

        _ = DispatchLifecycleAsync(method, requiredHook, evt);
    }

    private void OnSessionCompleted(GameSessionSummary summary)
    {
        if (_disposed || !_host.IsRunning) return;
        var evt = new PluginSessionCompletedEvent(
            summary.LaunchId,
            summary.GameId,
            summary.GameTitle,
            summary.DurationSeconds,
            summary.TotalPlaytimeSeconds,
            summary.Persisted,
            DateTimeOffset.UtcNow);
        _ = DispatchLifecycleAsync("lifecycle.sessionCompleted", "postSession", evt);
    }

    private async Task DispatchLifecycleAsync(string method, string requiredHook, object payload)
    {
        foreach (var loaded in _host.LoadedPlugins.Where(p => p.Interfaces.Contains("lifecycle")))
        {
            var record = _manager.FindPlugin(loaded.PluginId);
            if (record is null || !record.Manifest.EffectivePermissions.LaunchHooks.Contains(requiredHook, StringComparer.Ordinal))
                continue;
            await _host.InvokeVoidPluginAsync(loaded.PluginId, method, payload, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void OnPluginsChanged()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try { await SyncRuntimeAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Failed syncing plugin host after catalog change", error); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _manager.PluginsChanged -= OnPluginsChanged;
        _host.HostCrashed -= OnHostCrashed;
        if (_launcher is not null && _attachedToLauncher)
        {
            _launcher.LaunchChanged -= OnLaunchChanged;
            _launcher.SessionCompleted -= OnSessionCompleted;
        }
        await _host.DisposeAsync().ConfigureAwait(false);
    }
}
