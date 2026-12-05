using System.Reflection;
using Avalonia.Interactivity;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private ExternalImportWindow? _externalImportDialog;

    private async void ExternalImportClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _paths is not { } paths) return;
        await RunLibraryOperationAsync(async () =>
        {
            var discovered = await Task.Run(() => LinuxExternalLauncherDiscovery.Discover(), _closing.Token);
            if (_closed) return;
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
            var dialog = new ExternalImportWindow(session.Store, discovered,
                () => LinuxDiagnosticsExporter.BuildReport(version, paths, session.Steam, _compatibility, _entries.Length));
            _externalImportDialog = dialog;
            _gamepadBaseline = true;
            bool imported;
            try { imported = await dialog.ShowDialog<bool>(this); }
            finally
            {
                _externalImportDialog = null;
                if (!_closed) _gamesView.Focus();
            }
            if (imported && !_closed) await RefreshLibraryAsync();
        });
    }
}
