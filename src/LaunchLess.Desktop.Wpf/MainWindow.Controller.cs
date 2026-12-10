using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Presentation;

namespace LaunchLess.Desktop;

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
        EndStartupCloak();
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

    // A window opened from the profile picker is cloaked while it loads: Windows keeps it out of sight and out of the taskbar but it
    // still lays out and paints, so it appears complete. (Opacity 0 does not hide this window: without AllowsTransparency its
    // content turns transparent over a black surface, and that black window covered the picker.)
    private bool _startupCloaked;
    private bool _firstPreparedDesktopActivation;
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    private const int DwmCloakAttribute = 13;

    internal void BeginStartupCloak() => SetCloak(_startupCloaked = true);

    private void EndStartupCloak()
    {
        if (!_startupCloaked) return;
        _startupCloaked = false;
        SetCloak(false);
    }

    private void SetCloak(bool cloaked)
    {
        var value = cloaked ? 1 : 0;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).EnsureHandle(), DwmCloakAttribute, ref value, sizeof(int));
    }

    private static readonly TimeSpan DesktopPaintLimit = TimeSpan.FromSeconds(8);

    private IEnumerable<BitmapImage> DownloadingDesktopImages(DependencyObject parent, Rect viewport)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { IsVisible: false }) continue;
            var source = child switch
            {
                System.Windows.Controls.Image image => image.Source,
                CenteredCoverImage cover => cover.Source,
                _ => null
            };
            if (source is BitmapImage { IsDownloading: true } bitmap && child is FrameworkElement element
                && element.TransformToAncestor(this).TransformBounds(new Rect(element.RenderSize)).IntersectsWith(viewport))
                yield return bitmap;
            foreach (var descendant in DownloadingDesktopImages(child, viewport)) yield return descendant;
        }
    }

    private async Task WaitForDesktopArtworkAsync(CancellationToken cancellationToken)
    {
        var pending = DownloadingDesktopImages(this, new Rect(RenderSize)).Distinct().ToArray();
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (pending.Any(image => image.IsDownloading) && started.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(80, cancellationToken);
    }

    // Completes once the window system has presented `frames` frames (or after the limit, so a stuck render never holds the caller).
    private static async Task WaitForRenderedFramesAsync(int frames, TimeSpan limit, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = 0;
        EventHandler? onRendering = null;
        onRendering = (_, _) => { if (++seen >= frames) done.TrySetResult(); };
        System.Windows.Media.CompositionTarget.Rendering += onRendering;
        try { await Task.WhenAny(done.Task, Task.Delay(limit, cancellationToken)); }
        finally { System.Windows.Media.CompositionTarget.Rendering -= onRendering; }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal async Task RevealStartupPresentationAsync(CancellationToken cancellationToken)
    {
        await StartupReady.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (StartInConsole)
        {
            IsEnabled = true;
            OpenControllerMode(playEntryAnimation: false);
            if (_controllerWindow is { } controller)
                await controller.LoadingPresented.WaitAsync(cancellationToken);
        }
        else
        {
            if (DeferStartupPresentation)
                await DesktopLoaded.WaitAsync(cancellationToken);
            IsEnabled = true;
            Opacity = 1; Show();
            // still cloaked: the desktop paints its first frames out of sight and is uncovered complete
            if (_startupCloaked)
            {
                UpdateLayout();
                await WaitForDesktopArtworkAsync(cancellationToken);
                await WaitForRenderedFramesAsync(2, DesktopPaintLimit, cancellationToken);
            }
            _firstPreparedDesktopActivation = DeferStartupPresentation;
            EndStartupCloak();
        }
        // Only the initial cloaked Show must avoid taking focus from the picker.
        ShowActivated = true;
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded, cancellationToken);
        _startupPresentationDelivered.TrySetResult();
    }

    internal void SavedFilters_Click(object sender, RoutedEventArgs e) => new SavedFiltersWindow(_store, _viewModel) { Owner = this }.ShowDialog();
    internal void ControllerMode_Click(object sender, RoutedEventArgs e) => OpenControllerMode();
    private void OpenControllerMode(bool playEntryAnimation = true)
    {
        var entryRequestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_controllerWindow is not null) { _controllerWindow.Activate(); return; }
        CloseGameHoverPreview();
        AudioControlsPopup.IsOpen = false;
        StopDesktopMediaStageTrailer();
        ClearDesktopDescription();
        InitializeGameReturnShortcut();
        CancelDesktopGameLaunchWatch();
        _storefrontView.ReleaseBrowserViews();
        _desktopBrowserView?.ReleaseBrowserViews();
        DesktopStorefrontHost.Children.Remove(_storefrontView);
        _storefrontView.SetControllerMode(true);
        _controllerWindow = new ControllerWindow(_store, _viewModel, page =>
        {
            _controllerWindow?.Close(); _viewModel.NavigateCommand.Execute(page);
        }, OpenTrustedOfferFromController, _storefrontView, playEntryAnimation, _mediaGalleryService, _personalMediaCatalog,
            _videoPlaybackService, _steamTrailerPlaybackService, _youtubeTrailerEmbedService, entryRequestedAt);
        _controllerWindow.SkipProfileSelector = SkipConsoleProfileSelector;
        SkipConsoleProfileSelector = false;
        _controllerWindow.IsInGameOverlayOpen = () => _gameOverlay?.IsOverlayOpen == true;
        _controllerWindow.ConnectionCallbacks = CreateConsoleConnectionCallbacks();
        _controllerWindow.PreferredMonitorDeviceName = _consoleDisplayMonitor;
        _controllerWindow.EnableAutoHdrOnConsole = DisplayProfileService.ShouldEnableForConsole(_autoHdrMode);
        if (_store.Profiles is not null) _controllerWindow.SwitchProfileSessionAsync = SwitchProfileFromConsoleAsync;
        _controllerWindow.IsVisibleChanged += (_, _) => { UpdateFriendsActivity(); RefreshTrayMemory(); };
        _controllerWindow.StateChanged += (_, _) => UpdateFriendsActivity();
        _controllerWindow.Closed += async (_, _) =>
        {
            _controllerWindow = null;
            UpdateFriendsActivity();
            RefreshTrayMemory();
            _storefrontView.SetControllerMode(false);
            DesktopStorefrontHost.Children.Add(_storefrontView);
            if (!StorefrontsTab.IsSelected) _storefrontView.ReleaseBrowserViews();
            if (_allowExit || await LeaveRemovedProfileAsync(console: false) || _allowExit) return;
            EndStartupCloak(); Opacity = 1; Show(); Activate();
            ScheduleSelectedGameTitleLogoLoad();
            if (_viewModel.SelectedPageIndex == 9 && _desktopBrowserView is not null)
                _ = _desktopBrowserView.OnNavigatedToAsync(_exitCancellation.Token);
        };
        // (the desktop that Console covers is hidden first, so uncloaking it then shows nothing)
        _controllerWindow.PresentationRevealed += (_, _) => { Hide(); EndStartupCloak(); _consolePresented.TrySetResult(); };
        _controllerWindow.Show();
    }
}
