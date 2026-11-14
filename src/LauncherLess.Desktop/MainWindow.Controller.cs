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
            _controllerWindow.AnnounceRunningGame();
            return;
        }
        Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate();
        if (_viewModel.GameLauncher.ActiveGameLaunch is { } activeLaunch)
            _ = Dispatcher.BeginInvoke(new Action(() => ShowActiveGameStatus(activeLaunch)));
    }
    internal void AbortStartup()
    {
        _allowExit = true; _sessionsStopped = true;
        _exitCancellation.Cancel();
        Close();
    }

    internal async Task RevealStartupPresentationAsync(CancellationToken cancellationToken)
    {
        await StartupReady.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        IsEnabled = true;
        if (StartInConsole)
        {
            OpenControllerMode(playEntryAnimation: false);
            if (_controllerWindow is { } controller)
                await controller.LoadingPresented.WaitAsync(cancellationToken);
        }
        else { Opacity = 1; Show(); }
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded, cancellationToken);
        _startupPresentationDelivered.TrySetResult();
    }

    private void SavedFilters_Click(object sender, RoutedEventArgs e) => new SavedFiltersWindow(_store, _viewModel) { Owner = this }.ShowDialog();
    private void ControllerMode_Click(object sender, RoutedEventArgs e) => OpenControllerMode();
    private void OpenControllerMode(bool playEntryAnimation = true)
    {
        var entryRequestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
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
            _videoPlaybackService, _steamTrailerPlaybackService, _youtubeTrailerEmbedService, entryRequestedAt);
        _controllerWindow.Closed += (_, _) =>
        {
            _controllerWindow = null;
            _storefrontView.SetControllerMode(false);
            DesktopStorefrontHost.Children.Add(_storefrontView);
            if (!StorefrontsTab.IsSelected) _storefrontView.ReleaseBrowserViews();
            if (!_allowExit) { Opacity = 1; Show(); Activate(); }
        };
        _controllerWindow.PresentationRevealed += (_, _) => Hide();
        _controllerWindow.Show();
    }
}
