using System.Windows;
using System.Windows.Input;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private ControllerWindow? _controllerWindow;
    public void ActivatePresentation()
    {
        if (_controllerWindow is not null)
        {
            if (!_controllerWindow.IsVisible) _controllerWindow.Show();
            if (_controllerWindow.WindowState == WindowState.Minimized) _controllerWindow.WindowState = WindowState.Normal;
            _controllerWindow.Activate();
            return;
        }
        Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate();
        if (_viewModel.GameLauncher.ActiveGameLaunch is { } activeLaunch)
            _ = Dispatcher.BeginInvoke(new Action(() => ShowActiveGameStatus(activeLaunch)));
    }
    private void SavedFilters_Click(object sender, RoutedEventArgs e) => new SavedFiltersWindow(_store, _viewModel) { Owner = this }.ShowDialog();
    private void ControllerMode_Click(object sender, RoutedEventArgs e) => OpenControllerMode();
    private void OpenControllerMode(bool playEntryAnimation = true)
    {
        if (_controllerWindow is not null) { _controllerWindow.Activate(); return; }
        InitializeGameReturnShortcut();
        CloseGameLaunchStatusWindow();
        _storefrontView.ReleaseBrowserViews();
        DesktopStorefrontHost.Children.Remove(_storefrontView);
        _storefrontView.SetControllerMode(true);
        _controllerWindow = new ControllerWindow(_store, _viewModel, page =>
        {
            _controllerWindow?.Close(); _viewModel.NavigateCommand.Execute(page);
        }, OpenTrustedOfferFromController, _storefrontView, playEntryAnimation, _mediaGalleryService, _personalMediaCatalog,
            _videoPlaybackService, _steamTrailerPlaybackService, _youtubeTrailerEmbedService);
        _controllerWindow.Closed += (_, _) =>
        {
            _controllerWindow = null;
            _storefrontView.SetControllerMode(false);
            DesktopStorefrontHost.Children.Add(_storefrontView);
            if (!StorefrontsTab.IsSelected) _storefrontView.ReleaseBrowserViews();
            if (!_allowExit) { Show(); Activate(); }
        };
        _controllerWindow.Show(); Hide();
    }
}
