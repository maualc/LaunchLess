using System.ComponentModel;
using System.Windows;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private bool _loadingQuickResume;

    private void LoadQuickResume(IReadOnlyDictionary<string, string> settings)
    {
        _loadingQuickResume = true;
        try
        {
            var supported = WindowsGameSuspension.IsSupported;
            var enabled = supported && settings.GetValueOrDefault(GameLaunchService.QuickResumePreference) == "true";
            DesktopSettingsViewHost.QuickResumeToggle.IsChecked = enabled;
            DesktopSettingsViewHost.QuickResumeToggle.IsEnabled = supported;
            RefreshQuickResumeSettingsDescription();
            _viewModel.GameLauncher.ConfigureQuickResume(enabled);
        }
        finally { _loadingQuickResume = false; }
    }

    private void RefreshQuickResumeSettingsDescription() =>
        DesktopSettingsViewHost.QuickResumeSettingsHelp.Text = LocalizationService.TranslateKey(
            WindowsGameSuspension.IsSupported ? "QuickResumeSettingsHelp" : "QuickResumeWindowsRequired");

    private void InitializeQuickResumePresentation()
    {
        _viewModel.GameLauncher.QuickResumeChanged += RefreshQuickResumePresentation;
        _viewModel.PropertyChanged += QuickResumeSelectionChanged;
        Closed += (_, _) =>
        {
            _viewModel.GameLauncher.QuickResumeChanged -= RefreshQuickResumePresentation;
            _viewModel.PropertyChanged -= QuickResumeSelectionChanged;
        };
    }

    private void QuickResumeSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedGame)) RefreshQuickResumeDetail();
    }

    private void RefreshQuickResumePresentation()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefreshQuickResumePresentation));
            return;
        }
        if (_exitCancellation.IsCancellationRequested) return;
        RefreshQuickResumeDetail();
        RefreshTrayContextMenu();
    }

    private void RefreshQuickResumeDetail()
    {
        _viewModel.RefreshQuickResumeAvailability();
    }

    internal async void QuickResumeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingQuickResume || !IsLoaded) return;
        var enabled = DesktopSettingsViewHost.QuickResumeToggle.IsChecked == true && WindowsGameSuspension.IsSupported;
        _viewModel.GameLauncher.ConfigureQuickResume(enabled);
        await AppDiagnosticsLog.RunSafelyAsync(() => _store.SetPreferenceAsync(GameLaunchService.QuickResumePreference,
            enabled ? "true" : "false"), "QuickResume");
    }

    private void QuickResumeDetail_Click(object sender, RoutedEventArgs e)
    {
        var launch = _viewModel.GameLauncher.GetPausedLaunches().FirstOrDefault(item => item.GameId == _viewModel.SelectedGame?.Id);
        if (launch is not null) ResumeQuickGameFromDesktop(launch.LaunchId);
    }

    private void ResumeQuickGameFromDesktop(string launchId)
    {
        if (_viewModel.GameLauncher.TryFocusGame(launchId, out var error)) return;
        _viewModel.GameLauncher.ResumePausedGame(launchId);
        _viewModel.SetStatusMessage(error);
    }

    internal void ReturnFromQuickPause(GameLaunchSnapshot launch)
    {
        ActivatePresentation();
        if (_controllerWindow is { IsVisible: true }) return;
        if (_viewModel.FindLibraryGame(launch.GameId) is { } current) _viewModel.SelectLibraryGameCommand.Execute(current);
        _viewModel.SetStatusMessage(LocalizationService.FormatKey("QuickResumePausedNamed", launch.GameTitle));
    }
}
