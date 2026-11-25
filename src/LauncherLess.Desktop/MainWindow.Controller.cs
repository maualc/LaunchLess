using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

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

    private static readonly TimeSpan DesktopLoadLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DesktopPaintLimit = TimeSpan.FromSeconds(8);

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
        IsEnabled = true;
        if (StartInConsole)
        {
            OpenControllerMode(playEntryAnimation: false);
            if (_controllerWindow is { } controller)
                await controller.LoadingPresented.WaitAsync(cancellationToken);
        }
        else
        {
            // From the profile picker: the desktop is shown once its services, lists and settings have loaded (the picker keeps
            // saying it is preparing until then), with a limit so a slow service never leaves the picker waiting.
            if (DeferStartupPresentation)
            {
                await Task.WhenAny(DesktopLoaded, Task.Delay(DesktopLoadLimit, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded, cancellationToken);
            }
            Opacity = 1; Show();
            // still cloaked: the desktop paints its first frames out of sight and is uncovered complete
            if (_startupCloaked)
            {
                UpdateLayout();
                await WaitForRenderedFramesAsync(2, DesktopPaintLimit, cancellationToken);
            }
            EndStartupCloak();
        }
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded, cancellationToken);
        _startupPresentationDelivered.TrySetResult();
    }

    private void SavedFilters_Click(object sender, RoutedEventArgs e) => new SavedFiltersWindow(_store, _viewModel) { Owner = this }.ShowDialog();
    private void ControllerMode_Click(object sender, RoutedEventArgs e) => OpenControllerMode();
    private void OpenControllerMode(bool playEntryAnimation = true)
    {
        var entryRequestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_controllerWindow is not null) { _controllerWindow.Activate(); return; }
        CloseGameHoverPreview();
        StopDesktopMediaStageTrailer();
        InitializeGameReturnShortcut();
        CloseGameLaunchStatusWindow();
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
        if (_store.Profiles is not null) _controllerWindow.SwitchProfileSessionAsync = SwitchProfileFromConsoleAsync;
        _controllerWindow.IsVisibleChanged += (_, _) => UpdateFriendsActivity();
        _controllerWindow.StateChanged += (_, _) => UpdateFriendsActivity();
        _controllerWindow.Closed += async (_, _) =>
        {
            _controllerWindow = null;
            UpdateFriendsActivity();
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
