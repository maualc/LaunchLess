using System.Reflection;
using Avalonia.Interactivity;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private readonly bool _skipCodePlugins;
    private PluginManagerService? _pluginManager;
    private PluginHostClient? _pluginHost;
    private PluginsWindow? _pluginsDialog;

    private async Task OpenPluginsAsync()
    {
        if (_session is not { } session || _secrets is not { } secrets) return;
        var ct = _closing.Token;
        var manager = new PluginManagerService(session.Store, session.PluginsRoot, session.ProfileDataRoot, secrets);
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        var host = new PluginHostClient(manager, session.Store, session.ProfileDataRoot, version);
        try
        {
            await manager.InitializeAsync(_skipCodePlugins, ct);
            await host.SyncEnabledCodePluginsAsync(ct);
            manager.MarkStartupCompleted();
            if (_closed || _finishingBeforeClose)
            {
                await host.DisposeAsync();
                return;
            }
            _pluginManager = manager;
            _pluginHost = host;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await host.DisposeAsync();
            throw;
        }
        catch (Exception error)
        {
            await host.DisposeAsync();
            AppDiagnosticsLog.Warning("Plugins", "Could not initialize the Linux plugin manager.", error);
        }
    }

    private async Task ClosePluginsAsync()
    {
        _pluginManager = null;
        var host = _pluginHost;
        _pluginHost = null;
        if (host is null) return;
        try { await host.DisposeAsync(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("Plugins", "Could not close the Linux plugin worker.", error); }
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
                if (!_closed) _gamesView.Focus();
            }
        });
    }
}
