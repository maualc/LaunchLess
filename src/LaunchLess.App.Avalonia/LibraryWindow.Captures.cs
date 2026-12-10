using Avalonia.Interactivity;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private PersonalCapturesWindow? _capturesDialog;

    private async void CapturesClicked(object? sender, RoutedEventArgs e) => await OpenCapturesAsync(null, null);

    private async void GameCapturesClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is LibraryEntry { GameId: { } id } entry)
            await OpenCapturesAsync(id, entry.Title);
    }

    private async Task OpenCapturesAsync(long? gameId, string? title)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            var gameOptions = _entries
                .Where(e => e.GameId is > 0)
                .DistinctBy(e => e.GameId!.Value)
                .Select(e => new PersonalMediaGameOption(e.GameId!.Value, e.Title, e.SteamAppId))
                .ToArray();
            if (UseEmbeddedDesktopSections && gameId is null)
            {
                var catalog = new PersonalMediaCatalogService(session.Store,
                    () => LinuxCaptureFolders.Discover(session.Steam), PersonalCapturesWindow.ReadImageSize);
                var dialog = new PersonalCapturesWindow(catalog, gameId, title, gameOptions) { EmbeddedHostWindow = this };
                EmbedSectionWindow("more", dialog,
                    onActivate: () => dialog.ActivateEmbedded(),
                    onCleanup: () =>
                    {
                        dialog.DeactivateEmbedded();
                        _ = catalog.DisposeAsync();
                    });
                return;
            }
            await using var modalCatalog = new PersonalMediaCatalogService(session.Store,
                () => LinuxCaptureFolders.Discover(session.Steam), PersonalCapturesWindow.ReadImageSize);
            var modalDialog = new PersonalCapturesWindow(modalCatalog, gameId, title, gameOptions);
            _capturesDialog = modalDialog;
            UpdateConsoleMusic();
            _gamepadBaseline = true;
            try { await ShowOwnedDialogAsync(modalDialog); }
            finally
            {
                _capturesDialog = null;
                UpdateConsoleMusic();
                if (!_closed) _gamesView.Focus();
            }
        });
    }
}
