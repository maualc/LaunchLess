using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

// Notifications inside Console: the cards and notices of InAppNotificationCenter, the closing screen of "Close game", and the
// notification choices of the Settings page (each profile's own, loaded here when the profile changes).
public sealed partial class ControllerWindow
{
    private const string ClosingGameTag = "console-closing-game";
    private InAppNotificationHost? _notifications;
    private bool _notifySessionSummary = true, _notifySound = true, _notifyReconnect = true, _notifyPriceAlerts = true,
        _notifyDownloadsCompleted = true, _notifyDownloadsFailed = true;
    // a choice of this PC, not of a profile: read once when Console starts (Settings > General)
    private bool _launchAudioReadiness = true;

    private void InitializeNotifications()
    {
        _notifications = new InAppNotificationHost(_vm.Notifications, 96, NotificationsCanShow,
            id => _vm.Games.FirstOrDefault(game => game.Id == id), () => !_reducedMotion, () => _vm.NotificationSoundEnabled,
            kind => PlayConsoleSound(kind switch
            {
                InAppNotificationKind.Session => Services.Media.UiSound.Success,
                InAppNotificationKind.Warning => Services.Media.UiSound.Alert,
                _ => Services.Media.UiSound.OpenPanel
            }));
        Panel.SetZIndex(_notifications, 96);
        _root.Children.Add(_notifications);
    }

    // a card waits while Console is not the window in front, or while a menu, a launch screen, the idle screen or the start-up
    // is over the screen
    internal bool NotificationsCanShow() =>
        !_closed && IsVisible && IsActive && WindowState != WindowState.Minimized && _modal is null && _launchOverlay is null
        && _loadingScreen is null && !_consoleProfileEntryRequired && _idleScreen is null;

    // LauncherLess brought back (its shortcut) while a game still runs: a card says so and how to get back to the game
    public void AnnounceRunningGame()
    {
        if (_closed || _vm.GameLauncher.ActiveGameLaunch is not { } launch) return;
        _vm.Notifications.Enqueue(new InAppNotification("running:" + launch.LaunchId, InAppNotificationKind.Notice,
            LocalizationService.TranslateKey("NotificationGameRunning"),
            launch.GameTitle + ". " + LocalizationService.TranslateKey("NotificationGameRunningHint")), DateTimeOffset.UtcNow);
    }

    // a launch that ended without the game starting: the footer line stays, and a card says what happened (the game's own
    // window is never shown, so this is the only feedback Console gives)
    private void AnnounceLaunchNotStarted(GameLaunchSnapshot snapshot)
    {
        if (snapshot.State is not (GameLaunchState.Failed or GameLaunchState.TimedOut)) return;
        var title = LocalizationService.TranslateKey(snapshot.State == GameLaunchState.Failed ? "GameLaunchFailed" : "NotificationStartNotConfirmed");
        _vm.Notifications.Enqueue(new InAppNotification("launch:" + snapshot.LaunchId, InAppNotificationKind.Warning, title,
            snapshot.Detail ?? snapshot.GameTitle), DateTimeOffset.UtcNow);
    }

    // "Close game" is on until the close is answered: a plain screen with the game's name while LauncherLess asks the game to close.
    // B hides it; the close goes on in the background and its outcome still shows in the footer and as a card.
    private void ShowClosingGame(string title)
    {
        var scrim = new Grid { Tag = ClosingGameTag };
        scrim.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        var content = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Width = Math.Clamp(ActualWidth * .6, 320, 900)
        };
        var heading = new TextBlock
        {
            Text = title, FontSize = 44, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var status = new TextBlock
        {
            Text = LocalizationService.TranslateKey("NotificationClosingGame"), FontSize = 20, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 14, 0, 22), TextWrapping = TextWrapping.Wrap
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        content.Children.Add(heading);
        content.Children.Add(status);
        content.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4 });
        scrim.Children.Add(content);
        Panel.SetZIndex(scrim, 95);
        _modal = scrim;
        _root.Children.Add(scrim);
        _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(scrim, KeyboardNavigationMode.Cycle);
    }

    private void RemoveClosingGame()
    {
        if (_modal?.Tag is string tag && tag == ClosingGameTag) Dismiss();
    }

    // The choices are read for the active profile. Each is kept here for the Settings page, which is built from memory.
    private async Task LoadNotificationPreferencesAsync()
    {
        _notifySessionSummary = NotificationPreferences.IsOn(await _store.GetPreferenceAsync(NotificationPreferences.SessionSummary));
        _notifySound = NotificationPreferences.IsOn(await _store.GetPreferenceAsync(NotificationPreferences.Sound));
        _notifyReconnect = NotificationPreferences.IsOn(await _store.GetPreferenceAsync(NotificationPreferences.Reconnect));
        _notifyPriceAlerts = NotificationPreferences.IsOn(await _store.GetPreferenceAsync(NotificationPreferences.PriceAlerts));
        _notifyDownloadsCompleted = NotificationPreferences.IsOn(await _store.GetPreferenceAsync(NotificationPreferences.DownloadCompleted));
        _notifyDownloadsFailed = NotificationPreferences.IsOn(await _store.GetPreferenceAsync(NotificationPreferences.DownloadFailed));
        await _vm.RefreshNotificationPreferencesAsync();
    }

    private async Task<bool> SaveNotificationPreferenceAsync(string key, bool enabled, Action<bool> remember)
    {
        await _store.SetPreferenceAsync(key, enabled ? "true" : "false");
        remember(enabled);
        if (key == NotificationPreferences.Sound) await _vm.RefreshNotificationPreferencesAsync();
        return true;
    }

    private void BuildNotificationSettings(Panel page)
    {
        const string SharedDescription = "NotificationChoiceDescription";
        AddSettingsToggle(page, "notify-session-summary", "NotificationSessionSummaryTitle", "NotificationSessionSummaryDescription",
            _notifySessionSummary, NotificationPreferences.SessionSummary, settings => settings,
            value => SaveNotificationPreferenceAsync(NotificationPreferences.SessionSummary, value, on => _notifySessionSummary = on), icon: "Ajustes");
        AddSettingsToggle(page, "notify-sound", "NotificationSoundTitle", "NotificationSoundDescription",
            _notifySound, NotificationPreferences.Sound, settings => settings,
            value => SaveNotificationPreferenceAsync(NotificationPreferences.Sound, value, on => _notifySound = on), icon: "Audio");
        AddSettingsToggle(page, "notify-reconnect", "Avisar cuando haya que volver a conectar una cuenta", SharedDescription,
            _notifyReconnect, NotificationPreferences.Reconnect, settings => settings,
            value => SaveNotificationPreferenceAsync(NotificationPreferences.Reconnect, value, on => _notifyReconnect = on), icon: "Conexiones");
        AddSettingsToggle(page, "notify-price-alerts", "Avisar sobre las alertas de precios", SharedDescription,
            _notifyPriceAlerts, NotificationPreferences.PriceAlerts, settings => settings,
            value => SaveNotificationPreferenceAsync(NotificationPreferences.PriceAlerts, value, on => _notifyPriceAlerts = on), icon: "Ofertas");
        AddSettingsToggle(page, "notify-downloads-completed", "Avisar al terminar las descargas", SharedDescription,
            _notifyDownloadsCompleted, NotificationPreferences.DownloadCompleted, settings => settings,
            value => SaveNotificationPreferenceAsync(NotificationPreferences.DownloadCompleted, value, on => _notifyDownloadsCompleted = on), icon: "Descargas");
        AddSettingsToggle(page, "notify-downloads-failed", "Avisar si falla una descarga", SharedDescription,
            _notifyDownloadsFailed, NotificationPreferences.DownloadFailed, settings => settings,
            value => SaveNotificationPreferenceAsync(NotificationPreferences.DownloadFailed, value, on => _notifyDownloadsFailed = on), icon: "Descargas");
    }
}
