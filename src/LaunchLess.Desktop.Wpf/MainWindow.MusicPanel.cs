using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Media;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? _audioArtworkRequest;
    private bool _equalizerMoving;
    private bool _vinylMoving;
    private DispatcherTimer? _audioProgressTimer;
    private bool _updatingAudioProgress;

    private void StartAudioProgress()
    {
        _audioProgressTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _audioProgressTimer.Tick -= AudioProgress_Tick;
        _audioProgressTimer.Tick += AudioProgress_Tick;
        UpdateAudioProgress();
        _audioProgressTimer.Start();
    }

    private void AudioProgress_Tick(object? sender, EventArgs e) => UpdateAudioProgress();

    private void UpdateAudioProgress()
    {
        if (AudioSeekSlider.IsMouseCaptureWithin) return;
        var (position, duration) = _viewModel.Audio.GetPlaybackProgress();
        _updatingAudioProgress = true;
        try
        {
            AudioSeekSlider.IsEnabled = duration > TimeSpan.Zero;
            AudioSeekSlider.Maximum = duration > TimeSpan.Zero ? duration.TotalSeconds : 1;
            AudioSeekSlider.Value = Math.Clamp(position.TotalSeconds, 0, duration.TotalSeconds);
            AudioElapsedText.Text = FormatAudioTime(TimeSpan.FromSeconds(AudioSeekSlider.Value));
            AudioDurationText.Text = duration > TimeSpan.Zero ? FormatAudioTime(duration) : "--:--";
        }
        finally { _updatingAudioProgress = false; }
    }

    private void AudioSeek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_audioIntegrationInitialized || _updatingAudioProgress || !AudioSeekSlider.IsEnabled) return;
        var position = TimeSpan.FromSeconds(e.NewValue);
        _viewModel.Audio.Seek(position);
        AudioElapsedText.Text = FormatAudioTime(position);
    }

    private static string FormatAudioTime(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
        : $"{time.Minutes}:{time.Seconds:00}";

    private void AudioMute_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        _viewModel.Audio.MusicVolume += e.Key == Key.Up ? 2 : -2;
        e.Handled = true;
    }

    private void AudioPresentation_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AudioPlaybackCoordinator.IsPlaying)) UpdateAudioAnimations();
        if (!AudioControlsPopup.IsOpen) return;

        if (e.PropertyName == nameof(AudioPlaybackCoordinator.CurrentTrack))
        {
            ScrollToCurrentAudioTrack();
            RefreshAudioArtwork();
        }
        else if (e.PropertyName == nameof(AudioPlaybackCoordinator.OnlineArtworkEnabled))
            RefreshAudioArtwork();
        else if (e.PropertyName == nameof(AudioPlaybackCoordinator.CurrentTrackLabel))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateAudioTitle));
    }

    private void AudioMotionPreference_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateAudioAnimations();
            UpdateAudioTitle();
        }));
    }

    private void AudioPresentation_VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        UpdateAudioAnimations();

    private void UpdateAudioAnimations()
    {
        var playing = _audioIntegrationInitialized && _viewModel.Audio.IsPlaying;
        var motion = SystemParameters.ClientAreaAnimation && IsVisible && WindowState != WindowState.Minimized;
        AudioEqualizer.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        AudioNoteIcon.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;

        var moveBars = playing && motion;
        if (_equalizerMoving != moveBars)
        {
            _equalizerMoving = moveBars;
            for (var i = 0; i < AudioEqualizer.Children.Count; i++)
            {
                var scale = (ScaleTransform)((FrameworkElement)AudioEqualizer.Children[i]).RenderTransform;
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, moveBars
                    ? new DoubleAnimation(0.35 + i * 0.08, 1, TimeSpan.FromMilliseconds(220 + i * 95))
                    {
                        AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    }
                    : null);
            }
        }

        var moveVinyl = playing && motion && AudioControlsPopup.IsOpen;
        if (_vinylMoving == moveVinyl) return;
        _vinylMoving = moveVinyl;
        var rotation = (RotateTransform)AudioVinyl.RenderTransform;
        var angle = rotation.Angle % 360;
        rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        rotation.Angle = SystemParameters.ClientAreaAnimation ? angle : 0;
        if (moveVinyl)
        {
            rotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(angle, angle + 360, TimeSpan.FromSeconds(6)) { RepeatBehavior = RepeatBehavior.Forever });
        }
    }

    private void AudioTitle_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateAudioTitle();

    private void UpdateAudioTitle()
    {
        var title = AudioCurrentTrackText;
        var transform = (TranslateTransform)title.RenderTransform;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        var width = AudioTitleViewport.ActualWidth;
        var motion = AudioControlsPopup.IsOpen && SystemParameters.ClientAreaAnimation;
        title.Width = width;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        if (!motion || width <= 0 || string.IsNullOrEmpty(title.Text)) return;
        var text = new FormattedText(title.Text, CultureInfo.CurrentUICulture, title.FlowDirection,
            new Typeface(title.FontFamily, title.FontStyle, title.FontWeight, title.FontStretch),
            title.FontSize, Brushes.Transparent, VisualTreeHelper.GetDpi(title).PixelsPerDip);
        var fullWidth = Math.Ceiling(text.Width) + 2;
        var overflow = fullWidth - width;
        if (overflow <= 2) return;

        title.Width = fullWidth;
        title.TextTrimming = TextTrimming.None;
        var start = TimeSpan.FromSeconds(1);
        var end = start + TimeSpan.FromSeconds(overflow / 26);
        var hold = end + TimeSpan.FromSeconds(1);
        var scroll = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, Duration = hold };
        scroll.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(start)));
        scroll.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(end)));
        scroll.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(hold)));
        transform.BeginAnimation(TranslateTransform.XProperty, scroll);
    }

    private void AudioControlsPopup_Closed(object? sender, EventArgs e)
    {
        _audioProgressTimer?.Stop();
        CancelAudioArtwork();
        UpdateAudioAnimations();
        UpdateAudioTitle();
    }

    private void ScrollToCurrentAudioTrack()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!AudioControlsPopup.IsOpen || _viewModel.Audio.CurrentTrack is not { } current) return;
            var item = AudioQueueList.Items.OfType<LocalMusicTrack>()
                .FirstOrDefault(track => string.Equals(track.Path, current.Path, StringComparison.OrdinalIgnoreCase));
            if (item is not null) AudioQueueList.ScrollIntoView(item);
        }));
    }

    private void AudioQueue_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject origin
            && ItemsControl.ContainerFromElement(AudioQueueList, origin) is ListBoxItem { DataContext: LocalMusicTrack track })
            _viewModel.Audio.PlayQueueTrack(track);
    }

    private void AudioQueue_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || AudioQueueList.SelectedItem is not LocalMusicTrack track) return;
        e.Handled = true;
        _viewModel.Audio.PlayQueueTrack(track);
    }

    private void CancelAudioArtwork()
    {
        _audioArtworkRequest?.Cancel();
        _audioArtworkRequest = null;
        AudioCoverBrush.ImageSource = null;
    }

    private async void RefreshAudioArtwork()
    {
        CancelAudioArtwork();
        if (_viewModel.Audio.CurrentTrack is not { IsAmbient: false } track) return;
        var online = _viewModel.Audio.OnlineArtworkEnabled;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _audioArtworkRequest = request;
        try
        {
            var image = await Task.Run(() => MusicArtworkService.LoadAsync(track, online, request.Token), request.Token);
            if (ReferenceEquals(request, _audioArtworkRequest) && AudioControlsPopup.IsOpen)
                AudioCoverBrush.ImageSource = image;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("AudioArtwork", "Failed to load desktop audio panel artwork", error);
        }
        finally
        {
            if (ReferenceEquals(request, _audioArtworkRequest)) _audioArtworkRequest = null;
        }
    }
}
