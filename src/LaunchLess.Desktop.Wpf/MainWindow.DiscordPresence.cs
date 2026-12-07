using System.Windows;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private DiscordPresenceService? _discordPresence;
    private bool _loadingDiscordPresence;

    private void LoadDiscordPresence(IReadOnlyDictionary<string, string> settings)
    {
        if (_discordPresence is null)
        {
            _discordPresence = new DiscordPresenceService(_viewModel.GameLauncher);
            _discordPresence.StatusChanged += UpdateDiscordPresenceStatus;
            Closed += async (_, _) =>
            {
                _discordPresence.StatusChanged -= UpdateDiscordPresenceStatus;
                await _discordPresence.DisposeAsync();
            };
        }
        _loadingDiscordPresence = true;
        try
        {
            DesktopSettingsViewHost.DiscordPresenceToggle.IsEnabled = true;
            var enabled = settings.GetValueOrDefault(DiscordPresenceService.EnabledPreference, "true") == "true";
            DesktopSettingsViewHost.DiscordPresenceToggle.IsChecked = enabled;
            _discordPresence.Configure(enabled);
            UpdateDiscordPresenceStatus(_discordPresence.Status);
        }
        finally { _loadingDiscordPresence = false; }
    }

    private void UpdateDiscordPresenceStatus(string key) => Dispatcher.BeginInvoke(new Action(() =>
        DesktopSettingsViewHost.DiscordPresenceStatus.Text = LocalizationService.TranslateKey(key)));

    internal async void DiscordPresenceToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingDiscordPresence || _discordPresence is null) return;
        var enabled = DesktopSettingsViewHost.DiscordPresenceToggle.IsChecked == true;
        _discordPresence.Configure(enabled);
        await AppDiagnosticsLog.RunSafelyAsync(() => _store.SetPreferenceAsync(DiscordPresenceService.EnabledPreference,
            enabled ? "true" : "false"), "DiscordPresence");
    }
}
