using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

// Notifications on the desktop window: the cards of InAppNotificationCenter while a LaunchLess window is in front, the tray
// balloon when none is visible, and the notification choices of the Settings page (each profile's own).
public partial class MainWindow
{
    private InAppNotificationHost? _notifications;
    private DispatcherTimer? _notificationTimer;
    private string? _notificationProfileId;

    private void InitializeNotifications()
    {
        _notifications = new InAppNotificationHost(_viewModel.Notifications, 110, DesktopCanShowNotifications,
            id => _viewModel.Games.FirstOrDefault(game => game.Id == id), () => SystemParameters.ClientAreaAnimation,
            () => _viewModel.NotificationSoundEnabled, _ => { });
        Panel.SetZIndex(_notifications, 50);
        Grid.SetRowSpan(_notifications, 2);
        if (Content is Grid root) root.Children.Add(_notifications);
        Action notificationsChanged = () => Dispatcher.BeginInvoke(new Action(DrainSessionCardsWhenHidden));
        _viewModel.Notifications.Changed += notificationsChanged;
        // the only place the queue moves on; a session card that no window can show becomes a tray balloon
        _notificationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _notificationTimer.Tick += (_, _) => { PumpNotifications(); DrainSessionCardsWhenHidden(); };
        _notificationTimer.Start();
        Closed += (_, _) =>
        {
            _notificationTimer.Stop();
            _viewModel.Notifications.Changed -= notificationsChanged;
        };
    }

    // the window in front is the one that shows the current card; with none in front the card waits at the front of the queue
    private void PumpNotifications()
    {
        var consoleCanShow = _controllerWindow is { } console && console.NotificationsCanShow();
        _viewModel.Notifications.Pump(DateTimeOffset.UtcNow, DesktopCanShowNotifications() || consoleCanShow);
    }

    // the desktop window shows cards while Console isn't open in front of it
    private bool DesktopCanShowNotifications() =>
        IsVisible && IsActive && WindowState != WindowState.Minimized && _gameLaunchStatusWindow is null && !_profilePickerOpen
        && (_controllerWindow is null || !_controllerWindow.IsVisible);

    private bool AnyNotificationHostActive() =>
        DesktopCanShowNotifications() || (_controllerWindow is { } console && console.NotificationsCanShow());

    // a window in the tray or minimized can't show a card: its notice becomes a balloon instead
    private bool AnyWindowVisible() =>
        (IsVisible && WindowState != WindowState.Minimized)
        || _controllerWindow is { IsVisible: true, WindowState: not WindowState.Minimized };

    // a notice inside LaunchLess when one of its windows is actively in front; the tray balloon when unfocused or hidden
    private void ShowAppNotice(string title, string message, Forms.ToolTipIcon icon, int balloonMilliseconds)
    {
        if (AnyNotificationHostActive())
        {
            var kind = icon == Forms.ToolTipIcon.Error ? InAppNotificationKind.Warning : InAppNotificationKind.Notice;
            _viewModel.Notifications.Enqueue(new InAppNotification("notice:" + Guid.NewGuid().ToString("N"), kind, title, message),
                DateTimeOffset.UtcNow);
            return;
        }
        _trayIcon.ShowBalloonTip(balloonMilliseconds, title, message, icon);
    }

    private void DrainSessionCardsWhenHidden()
    {
        if (AnyWindowVisible()) return;
        foreach (var card in _viewModel.Notifications.TakeQueued(item => item.Kind == InAppNotificationKind.Session, DateTimeOffset.UtcNow))
            _trayIcon.ShowBalloonTip(6000, LocalizationService.TranslateKey("NotificationSessionEnded"),
                card.Title + ": " + Game.FormatDuration(card.DurationSeconds ?? 0), Forms.ToolTipIcon.Info);
    }

    // The toggles show the active profile's choices. Their own change events are ignored while they're set from here.
    private async Task LoadNotificationSettingsControlsAsync()
    {
        var wasLoading = _loadingSettings;
        _loadingSettings = true;
        try
        {
            NotifySessionSummaryToggle.IsChecked = await ReadBooleanPreferenceAsync(NotificationPreferences.SessionSummary, true);
            NotifySoundToggle.IsChecked = await ReadBooleanPreferenceAsync(NotificationPreferences.Sound, true);
            NotifyReconnectToggle.IsChecked = await ReadBooleanPreferenceAsync(NotificationPreferences.Reconnect, true);
            NotifyPriceAlertsToggle.IsChecked = await ReadBooleanPreferenceAsync(NotificationPreferences.PriceAlerts, true);
            NotifyDownloadsCompletedToggle.IsChecked = await ReadBooleanPreferenceAsync(NotificationPreferences.DownloadCompleted, true);
            NotifyDownloadsFailedToggle.IsChecked = await ReadBooleanPreferenceAsync(NotificationPreferences.DownloadFailed, true);
            _notificationProfileId = await _store.GetActiveLocalProfileIdAsync();
            await _viewModel.RefreshNotificationPreferencesAsync(_exitCancellation.Token);
        }
        finally { _loadingSettings = wasLoading; }
    }

    // launch screen: release it sooner when the game's own window is already playing sound (Settings > General)
    internal async void LaunchAudioReadinessToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        await AppDiagnosticsLog.RunSafelyAsync(
            () => SaveSettingPreferenceAsync(GameLaunchService.AudioReadinessPreference, LaunchAudioReadinessToggle.IsChecked == true ? "true" : "false"),
            "Settings");
    }

    // Console can switch profiles while this window is hidden: when it comes back on a different profile, its toggles follow
    private async Task RefreshNotificationSettingsIfProfileChangedAsync()
    {
        if (_exitCancellation.IsCancellationRequested || _notificationProfileId is null) return;
        var active = await _store.GetActiveLocalProfileIdAsync();
        if (string.Equals(active, _notificationProfileId, StringComparison.Ordinal)) return;
        await LoadNotificationSettingsControlsAsync();
    }
}
