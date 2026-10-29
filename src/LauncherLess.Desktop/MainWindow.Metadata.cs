using LauncherLess.Desktop.Services.Metadata;
using System.Windows;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private MetadataManagerWindow? _metadataWindow;

    private async void OpenMetadata_Click(object sender, RoutedEventArgs e)
    {
        if (_metadataWindow is { IsVisible: true } existing)
        {
            existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var credentials = new IgdbCredentialStore(_store);
        using var provider = new IgdbMetadataProvider(credentials);
        using var images = new MetadataImageStore(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        var metadata = new GameMetadataService(_store, provider, images, _libraryOperationGate, credentials, _exitCancellation.Token);
        var window = new MetadataManagerWindow(_store, metadata, _viewModel.SelectedGame?.Id) { Owner = this };
        _metadataWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_metadataWindow, window)) _metadataWindow = null;
        };
        window.ShowDialog();
        if (!_exitCancellation.IsCancellationRequested)
            await _viewModel.RefreshAsync(preserveGallery: true);
    }
}
