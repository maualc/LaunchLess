using System.Windows;
using System.Windows.Threading;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

/// <summary>
/// While the app only lives in the notification area nothing is shown, so what the window kept to draw itself is given back:
/// the storefront browsers, the decoded images that only serve a screen nobody sees, the garbage the background work left behind
/// and the pages the process touched while the window was open.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan TrayReleaseDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TrayTrimInterval = TimeSpan.FromMinutes(5);
    // Background work (synchronization, offers) grows the process again; it is only trimmed again once it is clearly above this.
    private const long TrayWorkingSetCeiling = 96L * 1024 * 1024;
    private DispatcherTimer? _trayMemoryTimer;
    private bool _trayMemoryReleased;
    private int _trayTrimRunning;

    // The Console window hides this one while it is in use, which is not being in the tray.
    private bool LivesOnlyInTray => !IsVisible && !_profilePickerOpen && !_allowExit && !_closingSessions && _controllerWindow is not { IsVisible: true };

    private void InitializeTrayMemory()
    {
        _trayMemoryTimer = new DispatcherTimer { Interval = TrayReleaseDelay };
        _trayMemoryTimer.Tick += TrayMemoryTimer_Tick;
        IsVisibleChanged += (_, _) => RefreshTrayMemory();
    }

    /// <summary>Releases again soon after startup finished, when the app was started straight into the tray and the load left garbage behind.</summary>
    private void RequestTrayMemoryTrim()
    {
        if (_trayMemoryTimer is not { } timer || !LivesOnlyInTray) return;
        _trayMemoryReleased = false;
        timer.Stop();
        RefreshTrayMemory();
    }

    private void DisposeTrayMemory()
    {
        if (_trayMemoryTimer is null) return;
        _trayMemoryTimer.Stop();
        _trayMemoryTimer.Tick -= TrayMemoryTimer_Tick;
        _trayMemoryTimer = null;
    }

    /// <summary>Starts or cancels the release depending on whether the window is out of sight right now.</summary>
    private void RefreshTrayMemory()
    {
        if (_trayMemoryTimer is not { } timer) return;
        if (_exitCancellation.IsCancellationRequested || !LivesOnlyInTray)
        {
            timer.Stop();
            _trayMemoryReleased = false;
            return;
        }
        if (timer.IsEnabled) return;
        timer.Interval = _trayMemoryReleased ? TrayTrimInterval : TrayReleaseDelay;
        timer.Start();
    }

    private void TrayMemoryTimer_Tick(object? sender, EventArgs e)
    {
        _trayMemoryTimer?.Stop();
        if (!LivesOnlyInTray)
        {
            _trayMemoryReleased = false;
            return;
        }
        var firstTime = !_trayMemoryReleased;
        if (firstTime)
        {
            _trayMemoryReleased = true;
            ReleaseDisplayMemoryForTray();
        }
        if (firstTime || Environment.WorkingSet > TrayWorkingSetCeiling) _ = TrimProcessMemoryAsync();
        RefreshTrayMemory();
    }

    private void ReleaseDisplayMemoryForTray()
    {
        // Suspending a hidden browser keeps its processes; release every browser/media surface while living only in the tray.
        ClearDesktopDescription();
        _desktopDescriptions.Clear();
        StopDesktopMediaStageTrailer();
        CloseGameHoverPreview();
        _desktopMediaShots.Clear();
        if (_desktopMediaBackdrop is not null) _desktopMediaBackdrop.Source = null;
        if (_desktopMediaPicture is not null) _desktopMediaPicture.Source = null;
        _steamTrailerPlaybackService?.StopTrailerStream();
        _youtubeTrailerEmbedService?.Stop();
        _videoPlaybackService?.Close();
        _storefrontView.ReleaseBrowserViews();
        _desktopBrowserView?.ReleaseBrowserViews();
        PreparedImageCache.Clear();
        AnimatedGifDecoder.ClearCache();
    }

    private async Task TrimProcessMemoryAsync()
    {
        if (Interlocked.Exchange(ref _trayTrimRunning, 1) == 1) return;
        try { await Task.Run(MemoryTrimmer.Trim); }
        finally { Volatile.Write(ref _trayTrimRunning, 0); }
    }
}
