using LaunchLess.Desktop.Services.Metadata;
using System.Windows;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private MetadataManagerWindow? _metadataWindow;

    internal async void OpenMetadata_Click(object sender, RoutedEventArgs e)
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
        if (_plugins is not null) metadata.SetPluginProviders(_plugins.GetMetadataProviders());
        using var enrichment = new IgdbEnrichmentService(_store, provider, images, credentials, _libraryOperationGate, _viewModel.MediaPolicy);
        var window = new MetadataManagerWindow(_store, metadata, igdbEnrichment: enrichment) { Owner = this };
        _metadataWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_metadataWindow, window)) _metadataWindow = null;
        };
        window.ShowDialog();
        _viewModel.ResetIgdbCredentialsCache();
        if (!_exitCancellation.IsCancellationRequested)
            await AppDiagnosticsLog.RunSafelyAsync(() => _viewModel.RefreshAsync(preserveGallery: true), "Metadata", _viewModel.SetStatusMessage, _exitCancellation.Token);
    }
}
