using System.Reflection;
using Avalonia.Interactivity;
using LaunchLess.Core.Services.Plugins;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.PluginSdk;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private readonly bool _skipCodePlugins;
    private CrossPlatformPluginRuntimeCoordinator? _pluginRuntime;
    private PluginManagerService? _pluginManager;
    private PluginHostClient? _pluginHost;
    private PluginsWindow? _pluginsDialog;

    internal CrossPlatformPluginRuntimeCoordinator? PluginRuntime => _pluginRuntime;

    private async Task OpenPluginsAsync()
    {
        if (_session is not { } session || _secrets is not { } secrets) return;
        var ct = _closing.Token;
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        var coordinator = new CrossPlatformPluginRuntimeCoordinator(
            session.Store,
            session.PluginsRoot,
            session.ProfileDataRoot,
            version,
            secrets,
            shell: _platform,
            onSafeModeNotification: (title, body) =>
            {
                if (!_closed)
                    ShowToast($"{title}: {body}");
            });

        try
        {
            await coordinator.InitializeAsync(_skipCodePlugins, ct);
            coordinator.MarkStartupCompleted();
            if (_closed || _finishingBeforeClose)
            {
                await coordinator.DisposeAsync();
                return;
            }

            _pluginRuntime = coordinator;
            _pluginManager = coordinator.Manager;
            _pluginHost = coordinator.Host;

            if (TryResolveCoreServices() is { } coreServices)
                AttachPluginsToCoreServices(coreServices);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await coordinator.DisposeAsync();
            throw;
        }
        catch (Exception error)
        {
            await coordinator.DisposeAsync();
            AppDiagnosticsLog.Warning("Plugins", "Could not initialize the Linux plugin runtime coordinator.", error);
        }
    }

    internal void AttachPluginsToCoreServices(AvaloniaCoreServices coreServices)
    {
        ArgumentNullException.ThrowIfNull(coreServices);
        if (_pluginRuntime is { } runtime)
            coreServices.AttachPluginCoordinator(runtime);
        else if (_pluginManager is { } manager && _pluginHost is { } host)
            coreServices.AttachPlugins(manager, host);
    }

    private async Task ClosePluginsAsync()
    {
        _pluginManager = null;
        _pluginHost = null;
        var runtime = _pluginRuntime;
        _pluginRuntime = null;
        if (runtime is null) return;
        try { await runtime.DisposeAsync(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Could not close the Linux plugin runtime coordinator.", error); }
    }

    internal async Task<IReadOnlyList<CoreCombinedPluginGameAction>> GetPluginGameActionsAsync(Game game, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var runtime = _pluginRuntime ?? TryResolveCoreServices()?.PluginRuntime;
        if (runtime is null) return [];
        try
        {
            return await runtime.GetGameActionsAsync(game, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Plugins", $"Could not read plugin actions for '{game.Title}'.", error);
            return [];
        }
    }

    internal async Task<PluginActionResult> ExecutePluginGameActionAsync(
        CoreCombinedPluginGameAction action,
        Game game,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(game);
        var runtime = _pluginRuntime ?? TryResolveCoreServices()?.PluginRuntime;
        if (runtime is null)
            return new PluginActionResult(false, "Plugin runtime is not active.");
        try
        {
            return await runtime.ExecuteGameActionAsync(action, game, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Plugins", $"Plugin action '{action.Label}' failed for '{game.Title}'.", error);
            return new PluginActionResult(false, error.Message);
        }
    }

    private async void PluginsClicked(object? sender, RoutedEventArgs e)
    {
        if (_pluginManager is not { } manager || _pluginHost is not { } host) return;
        await RunLibraryOperationAsync(async () =>
        {
            var dialog = new PluginsWindow(manager, host);
            _pluginsDialog = dialog;
            _gamepadBaseline = true;
            try { await dialog.ShowDialog(this); }
            finally
            {
                _pluginsDialog = null;
                await dialog.FinishPendingWorkAsync();
                if (_pluginRuntime is { } runtime)
                {
                    try { await runtime.SyncRuntimeAsync(_closing.Token); }
                    catch (Exception syncErr) { AppDiagnosticsLog.Warning("Plugins", "Failed syncing plugin runtime after Plugins dialog.", syncErr); }
                }
                if (TryResolveCoreServices() is { } coreServices)
                    AttachPluginsToCoreServices(coreServices);
                if (!_closed) _gamesView.Focus();
            }
        });
    }

    private AvaloniaCoreServices? TryResolveCoreServices()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var field = typeof(LibraryWindow).GetField("_coreServices", flags)
            ?? typeof(LibraryWindow).GetField("_services", flags);
        return field?.GetValue(this) as AvaloniaCoreServices;
    }
}
