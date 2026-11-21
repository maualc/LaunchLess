using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LauncherLess.Desktop.Services.Media;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private bool _audioIntegrationInitialized;

    private void InitializeAudioIntegration()
    {
        if (_audioIntegrationInitialized) return;
        _audioIntegrationInitialized = true;
        Activated += AudioWindow_Activated;
        Deactivated += AudioWindow_Deactivated;
        PreviewKeyDown += AudioWindow_PreviewKeyDown;
        ScheduleAudioFocusRefresh();
    }

    private void DisposeAudioIntegration()
    {
        if (!_audioIntegrationInitialized) return;
        _audioIntegrationInitialized = false;
        Activated -= AudioWindow_Activated;
        Deactivated -= AudioWindow_Deactivated;
        PreviewKeyDown -= AudioWindow_PreviewKeyDown;
        _viewModel.Audio.SetApplicationFocused(false);
    }

    private void AudioWindow_Activated(object? sender, EventArgs e) => ScheduleAudioFocusRefresh();
    private void AudioWindow_Deactivated(object? sender, EventArgs e) => ScheduleAudioFocusRefresh();

    private void ScheduleAudioFocusRefresh()
    {
        if (!_audioIntegrationInitialized || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!_audioIntegrationInitialized) return;
            var focused = Application.Current?.Windows.OfType<Window>().Any(window => window.IsVisible && window.IsActive) == true;
            _viewModel.Audio.SetApplicationFocused(focused);
        }));
    }

    private void AudioWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.MediaPlayPause: _viewModel.Audio.PlayPause(); e.Handled = true; return;
            case Key.MediaStop: _viewModel.Audio.StopByUser(); e.Handled = true; return;
            case Key.MediaNextTrack: _viewModel.Audio.Next(); e.Handled = true; return;
            case Key.MediaPreviousTrack: _viewModel.Audio.Previous(); e.Handled = true; return;
        }
    }

    private async void AudioAddMusicFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = LocalizationService.TranslateKey("AudioAddMusicFiles"),
            Filter = LocalizationService.TranslateKey("AudioMusicFileFilter"),
            Multiselect = true,
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        try { await _viewModel.Audio.AddMusicFilesAsync(picker.FileNames, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("AudioSettingsSaveFailed")); }
    }

    private async void AudioRemoveMusicTrack_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.Audio.RemoveMusicTrackAsync(_viewModel.Audio.SelectedTrack, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("AudioSettingsSaveFailed")); }
    }

    private void AudioToggleControls_Click(object sender, RoutedEventArgs e) => AudioControlsPopup.IsOpen = !AudioControlsPopup.IsOpen;

    private void AudioControlsPopup_Opened(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (AudioControlsPopup.IsOpen) AudioPlayPauseButton.Focus();
        }));
    }

    private void AudioControlsPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        AudioControlsPopup.IsOpen = false;
        AudioControlsButton.Focus();
    }

    private void AudioPlayPause_Click(object sender, RoutedEventArgs e) => _viewModel.Audio.PlayPause();
    private void AudioStop_Click(object sender, RoutedEventArgs e) => _viewModel.Audio.StopByUser();
    private void AudioNext_Click(object sender, RoutedEventArgs e) => _viewModel.Audio.Next();
    private void AudioPrevious_Click(object sender, RoutedEventArgs e) => _viewModel.Audio.Previous();
    private void YouTubeTrailerFinish_Click(object sender, RoutedEventArgs e) => _viewModel.YouTubeTrailers.FinishExternalPlayback();

    private async void YouTubeTrailerSet_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        try
        {
            var current = await _viewModel.YouTubeTrailers.GetVideoIdAsync(game.Id, _exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested || _viewModel.SelectedGame?.Id != game.Id) return;
            var dialog = new YouTubeTrailerUrlWindow(this, current);
            if (dialog.ShowDialog() != true || dialog.VideoId is null) return;
            await _viewModel.YouTubeTrailers.SaveForGameAsync(game.Id,
                YouTubeTrailerService.CreateWatchUri(dialog.VideoId).AbsoluteUri, _exitCancellation.Token);
            _viewModel.SetStatusMessage(LocalizationService.TranslateKey("YouTubeTrailerSaved"));
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message),
                LocalizationService.TranslateKey("YouTubeTrailerDialogTitle"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async void YouTubeTrailerOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        try
        {
            await _viewModel.YouTubeTrailers.OpenForGameAsync(game.Id, _exitCancellation.Token);
            _viewModel.SetStatusMessage(_viewModel.YouTubeTrailers.Status);
        }
        catch (MediaPolicyDeniedException)
        {
            if (DialogService.Show(this, LocalizationService.TranslateKey("MediaTrailerPolicyPrompt"),
                    LocalizationService.TranslateKey("YouTubeTrailerTitle"), AppDialogButtons.YesNo, AppDialogKind.Question) == AppDialogResult.Yes)
                OpenMediaSettings();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message),
                LocalizationService.TranslateKey("YouTubeTrailerDialogTitle"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async void YouTubeTrailerClear_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        try { await _viewModel.YouTubeTrailers.ClearForGameAsync(game.Id, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message),
                LocalizationService.TranslateKey("YouTubeTrailerDialogTitle"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async void AudioAssignGameTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        try { await _viewModel.Audio.AssignCurrentTrackToGameAsync(game.Id, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("AudioSettingsSaveFailed")); }
    }

    private async void AudioClearGameTrack_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.Audio.ClearGameTrackForSelectedGameAsync(_exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("AudioSettingsSaveFailed")); }
    }
}
