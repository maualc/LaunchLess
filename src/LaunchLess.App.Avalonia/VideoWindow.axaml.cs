using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace LaunchLess.App.Avalonia;

internal sealed partial class VideoWindow : Window
{
    private readonly VideoSurface _surface;
    private readonly TextBlock _status;
    private readonly TextBlock _timeLabel;
    private readonly Slider _seekSlider;
    private readonly Slider _volumeSlider;
    private readonly Button _pause;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _syncingSeek;

    public VideoWindow(string title, string source)
    {
        AvaloniaXamlLoader.Load(this);
        Title = title;
        _surface = this.FindControl<VideoSurface>("Surface")!;
        _status = this.FindControl<TextBlock>("VideoStatus")!;
        _timeLabel = this.FindControl<TextBlock>("TimeLabel")!;
        _seekSlider = this.FindControl<Slider>("SeekSlider")!;
        _volumeSlider = this.FindControl<Slider>("VolumeSlider")!;
        _pause = this.FindControl<Button>("PauseButton")!;

        _seekSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty && !_syncingSeek && _surface.Duration is > 0)
                _surface.Seek(_seekSlider.Value);
        };
        _volumeSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty)
                _surface.SetVolume(_volumeSlider.Value);
        };

        _surface.PlaybackFailed += ShowFailure;
        _surface.SetSource(source);
        var started = Stopwatch.StartNew();
        _timer.Tick += (_, _) =>
        {
            _surface.CheckPlaybackError();
            if (!_surface.IsPlayerReady && started.Elapsed > TimeSpan.FromSeconds(5) && string.IsNullOrEmpty(_status.Text))
                ShowFailure("The OpenGL video surface is unavailable.");
            if (_surface.Duration is { } dur and > 0 && _surface.Position is { } pos and >= 0)
            {
                _syncingSeek = true;
                try
                {
                    _seekSlider.Maximum = dur;
                    _seekSlider.Value = Math.Clamp(pos, 0, dur);
                    _timeLabel.Text = $"{FormatSeconds(pos)} / {FormatSeconds(dur)}";
                }
                finally { _syncingSeek = false; }
            }
        };
        Opened += (_, _) => { _timer.Start(); _pause.Focus(); };
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _surface.PlaybackFailed -= ShowFailure;
        base.OnClosed(e);
    }

    private void ShowFailure(string message)
    {
        _status.Text = message;
        _pause.IsEnabled = false;
    }

    internal void TogglePause() => _surface.TogglePause();
    private void PauseClicked(object? sender, RoutedEventArgs e) => TogglePause();
    private void FullscreenClicked(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();

    private static string FormatSeconds(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }
}
