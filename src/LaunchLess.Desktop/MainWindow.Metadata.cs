using LaunchLess.Desktop.Services.Metadata;
using System.Net.Http;
using System.Windows;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private MetadataManagerWindow? _metadataWindow;

    internal async void OpenMetadata_Click(object sender, RoutedEventArgs e) => await OpenMetadataManagerAsync();

    private async Task OpenMetadataManagerAsync(long? gameId = null, string? initialSource = null)
    {
        if (_metadataWindow is { IsVisible: true } existing)
        {
            existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var credentials = new IgdbCredentialStore(_store);
        using var retroHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        using var provider = new IgdbMetadataProvider(credentials);
        using var images = new MetadataImageStore(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        var metadata = new GameMetadataService(_store, provider, images, _libraryOperationGate, credentials, _exitCancellation.Token);
        ConfigureMetadataSources(metadata, retroHttp);
        using var enrichment = new IgdbEnrichmentService(_store, provider, images, credentials, _libraryOperationGate, _viewModel.MediaPolicy);
        var window = new MetadataManagerWindow(_store, metadata, initialGameId: gameId, singleGame: gameId is not null,
            igdbEnrichment: enrichment) { Owner = this };
        if (initialSource is not null) window.SelectedMetadataProvider = initialSource;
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

    private void ConfigureMetadataSources(GameMetadataService metadata, HttpClient http)
    {
        var credentials = new RetroScraperCredentialStore(_store, new Services.Plugins.DpapiPluginSecretProtector());
        metadata.SetExtraBuiltInProviders([new ScreenScraperMetadataProvider(http, credentials), new TheGamesDbMetadataProvider(http, credentials)]);
        if (_plugins is not null) metadata.SetPluginProviders(_plugins.GetMetadataProviders());
    }
}
