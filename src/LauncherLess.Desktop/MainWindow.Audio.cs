using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LauncherLess.Desktop.Services.Media;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private bool _audioIntegrationInitialized;
    private HwndSource? _audioHwndSource;

    private void InitializeAudioIntegration()
    {
        if (_audioIntegrationInitialized) return;
        _audioIntegrationInitialized = true;
        _viewModel.Audio.SetApplicationFocusProbe(ApplicationAudioFocus.IsApplicationFocused);
        AudioControlsPopup.CustomPopupPlacementCallback = PlaceAudioControlsPopup;
        _viewModel.Audio.PropertyChanged += AudioPresentation_PropertyChanged;
        SystemParameters.StaticPropertyChanged += AudioMotionPreference_Changed;
        IsVisibleChanged += AudioPresentation_VisibilityChanged;
        UpdateAudioAnimations();
        Activated += AudioWindow_Activated;
        Deactivated += AudioWindow_Deactivated;
        StateChanged += AudioWindow_StateChanged;
        IsVisibleChanged += AudioWindow_IsVisibleChanged;
        SourceInitialized += AudioWindow_SourceInitialized;
        AttachAudioHwndHook();
        PreviewKeyDown += AudioWindow_PreviewKeyDown;
        ScheduleAudioFocusRefresh();
    }

    private void DisposeAudioIntegration()
    {
        if (!_audioIntegrationInitialized) return;
        _audioIntegrationInitialized = false;
        _viewModel.Audio.PropertyChanged -= AudioPresentation_PropertyChanged;
        SystemParameters.StaticPropertyChanged -= AudioMotionPreference_Changed;
        IsVisibleChanged -= AudioPresentation_VisibilityChanged;
        _audioProgressTimer?.Stop();
        CancelAudioArtwork();
        UpdateAudioAnimations();
        Activated -= AudioWindow_Activated;
        Deactivated -= AudioWindow_Deactivated;
        StateChanged -= AudioWindow_StateChanged;
        IsVisibleChanged -= AudioWindow_IsVisibleChanged;
        SourceInitialized -= AudioWindow_SourceInitialized;
        if (_audioHwndSource is not null)
        {
            _audioHwndSource.RemoveHook(AudioWindow_WndProc);
            _audioHwndSource = null;
        }
        PreviewKeyDown -= AudioWindow_PreviewKeyDown;
        _viewModel.Audio.SetApplicationFocusProbe(null);
        _viewModel.Audio.SetApplicationFocused(false);
    }

    private void AttachAudioHwndHook()
    {
        if (_audioHwndSource is not null) return;
        if (PresentationSource.FromVisual(this) is not HwndSource source) return;
        _audioHwndSource = source;
        source.AddHook(AudioWindow_WndProc);
    }

    private void AudioWindow_SourceInitialized(object? sender, EventArgs e) => AttachAudioHwndHook();

    private IntPtr AudioWindow_WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == ApplicationAudioFocus.WmActivateApp && _audioIntegrationInitialized)
        {
            if (wParam == IntPtr.Zero) _viewModel.Audio.SetApplicationFocused(false);
            ScheduleAudioFocusRefresh();
        }
        return IntPtr.Zero;
    }

    private void AudioWindow_Activated(object? sender, EventArgs e) => ScheduleAudioFocusRefresh();

    private void AudioWindow_Deactivated(object? sender, EventArgs e)
    {
        if (!ApplicationAudioFocus.IsProcessForeground()) _viewModel.Audio.SetApplicationFocused(false);
        ScheduleAudioFocusRefresh();
    }

    private void AudioWindow_StateChanged(object? sender, EventArgs e)
    {
        UpdateAudioAnimations();
        if (WindowState == WindowState.Minimized && !ApplicationAudioFocus.IsApplicationFocused())
            _viewModel.Audio.SetApplicationFocused(false);
        ScheduleAudioFocusRefresh();
    }

    private void AudioWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible && !ApplicationAudioFocus.IsApplicationFocused())
            _viewModel.Audio.SetApplicationFocused(false);
        ScheduleAudioFocusRefresh();
    }

    private void ScheduleAudioFocusRefresh()
    {
        if (!_audioIntegrationInitialized || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!_audioIntegrationInitialized) return;
            _viewModel.Audio.SetApplicationFocused(ApplicationAudioFocus.IsApplicationFocused());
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

    private async void AudioEditMusicTrackName_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Audio.SelectedTrack is not { IsAmbient: false } track) return;
        var dialog = new MusicTrackNameWindow(this, track);
        if (dialog.ShowDialog() != true) return;
        try
        {
            await _viewModel.Audio.UpdateTrackDisplayNameAsync(track, dialog.SelectedMode, dialog.CustomTitle, _exitCancellation.Token);
        }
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

    private static CustomPopupPlacement[] PlaceAudioControlsPopup(Size popupSize, Size targetSize, Point offset)
    {
        const double gap = 4;
        var left = targetSize.Width - popupSize.Width;
        return
        [
            new CustomPopupPlacement(new Point(left, targetSize.Height + gap), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(left, -popupSize.Height - gap), PopupPrimaryAxis.Horizontal)
        ];
    }

    private void AudioControlsPopup_Opened(object? sender, EventArgs e)
    {
        var workArea = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
        AudioPopupSurface.Width = Math.Clamp(workArea.Width / VisualTreeHelper.GetDpi(this).DpiScaleX - 16, 260, 425);
        UpdateAudioAnimations();
        UpdateAudioTitle();
        StartAudioProgress();
        ScrollToCurrentAudioTrack();
        RefreshAudioArtwork();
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
