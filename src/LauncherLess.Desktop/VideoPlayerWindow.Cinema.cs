using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

// Console's player for a video that was opened from the captures: the video fills the window, and over it go a back arrow, the name of
// the video, a progress bar and a row of icons (previous, back 10 s, play or pause, forward 10 s, next, volume, full screen). The
// controls fade away a few seconds after the last movement while the video plays, and come back with any key, button or mouse movement.
public sealed partial class VideoPlayerWindow
{
    private readonly DispatcherTimer _chromeTimer = new() { Interval = TimeSpan.FromMilliseconds(3200) };
    private readonly TextBlock _captionTitle = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _captionSubtitle = new() { FontSize = 19, Foreground = Brushes.White, Opacity = .92, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _remaining = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(18, 0, 0, 2) };
    private Grid? _chrome;
    private Point _lastMouse;
    private bool _chromeVisible = true;

    private const string IconButtonStyle = """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Setter Property="Foreground" Value="White"/>
          <Setter Property="Cursor" Value="Hand"/>
          <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="Button">
                <Grid Background="Transparent">
                  <Ellipse x:Name="halo" Fill="White" Opacity="0"/>
                  <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                </Grid>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="halo" Property="Opacity" Value="0.16"/></Trigger>
                  <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="halo" Property="Opacity" Value="0.24"/></Trigger>
                  <Trigger Property="IsPressed" Value="True"><Setter TargetName="halo" Property="Opacity" Value="0.32"/></Trigger>
                  <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.35"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """;

    private const string BarSliderStyle = """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Slider">
          <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
          <Setter Property="Cursor" Value="Hand"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="Slider">
                <Grid Background="Transparent" Height="26">
                  <Border Height="4" CornerRadius="2" Background="#59FFFFFF" VerticalAlignment="Center"/>
                  <Track x:Name="PART_Track" VerticalAlignment="Center">
                    <Track.DecreaseRepeatButton>
                      <RepeatButton Command="Slider.DecreaseLarge" Focusable="False" IsTabStop="False">
                        <RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Height="4" CornerRadius="2" Background="White"/></ControlTemplate></RepeatButton.Template>
                      </RepeatButton>
                    </Track.DecreaseRepeatButton>
                    <Track.IncreaseRepeatButton>
                      <RepeatButton Command="Slider.IncreaseLarge" Focusable="False" IsTabStop="False">
                        <RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Height="26" Background="Transparent"/></ControlTemplate></RepeatButton.Template>
                      </RepeatButton>
                    </Track.IncreaseRepeatButton>
                    <Track.Thumb>
                      <Thumb Focusable="False" Width="14" Height="14">
                        <Thumb.Template><ControlTemplate TargetType="Thumb"><Ellipse Fill="White"/></ControlTemplate></Thumb.Template>
                      </Thumb>
                    </Track.Thumb>
                  </Track>
                </Grid>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.5"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """;

    private Border? _cinemaFrame;

    private UIElement BuildCinemaLayout()
    {
        var root = new Grid { Background = Brushes.Black };
        var stage = BuildStage();
        _webView.IsHitTestVisible = false;
        AutomationProperties.SetName(stage, T("Video playback surface"));
        stage.MouseLeftButtonDown += (_, e) =>
        {
            if (_failurePanel.Visibility == Visibility.Visible) return;
            ShowChrome();
            if (e.ClickCount == 2)
            {
                TogglePlayPause();
                ToggleFullscreen();
            }
            else
            {
                TogglePlayPause();
            }
            e.Handled = true;
        };
        PreviewMouseWheel += (_, e) =>
        {
            if (_failurePanel.Visibility == Visibility.Visible) return;
            AdjustVolume(e.Delta > 0 ? 0.05 : -0.05);
            ShowChrome();
            e.Handled = true;
        };
        root.Children.Add(stage);

        var iconStyle = (Style)XamlReader.Parse(IconButtonStyle);
        var barStyle = (Style)XamlReader.Parse(BarSliderStyle);
        _chrome = new Grid();

        // a shade at the top and at the bottom keeps the white controls readable over any picture
        _chrome.Children.Add(new Border
        {
            Height = 130, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(190, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90)
        });
        _chrome.Children.Add(new Border
        {
            Height = 260, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(225, 0, 0, 0), 90)
        });

        StyleIcon(_close, iconStyle, 52, CreateCinemaIcon(30, 2.4, ("M15,5 L8,12 L15,19", false)));
        _close.HorizontalAlignment = HorizontalAlignment.Left;
        _close.VerticalAlignment = VerticalAlignment.Top;
        _close.Margin = new Thickness(18, 14, 0, 0);
        _chrome.Children.Add(_close);

        var bottom = new Grid { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(34, 0, 34, 16) };
        for (var row = 0; row < 4; row++) bottom.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var caption = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        caption.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        caption.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        names.Children.Add(_captionTitle);
        names.Children.Add(_captionSubtitle);
        caption.Children.Add(names);
        Grid.SetColumn(_remaining, 1);
        caption.Children.Add(_remaining);
        bottom.Children.Add(caption);

        _seek.Style = barStyle;
        _seek.Margin = new Thickness(0, 4, 0, 2);
        Grid.SetRow(_seek, 1);
        bottom.Children.Add(_seek);

        var controls = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (_consoleMode)
        {
            var backHint = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Tag = "cinema-hint:back"
            };
            var backBadge = CinemaKeyBadge("B");
            backBadge.Margin = new Thickness(0, 0, 8, 0);
            backHint.Children.Add(backBadge);
            backHint.Children.Add(new TextBlock
            {
                Text = LocalizationService.Translate("Volver"),
                Foreground = Brushes.White,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(backHint, 0);
            controls.Children.Add(backHint);
        }

        var transport = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
        StyleIcon(_previous, iconStyle, 52, CreateCinemaIcon(28, 2, ("M6.5,5.5 V18.5", false), ("M18,5.5 V18.5 L8,12 Z", true)));
        StyleIcon(_seekBack, iconStyle, 56, SkipIcon(forward: false));
        StyleIcon(_playPause, iconStyle, 64, null);
        StyleIcon(_seekForward, iconStyle, 56, SkipIcon(forward: true));
        StyleIcon(_next, iconStyle, 52, CreateCinemaIcon(28, 2, ("M17.5,5.5 V18.5", false), ("M6,5.5 V18.5 L16,12 Z", true)));
        foreach (var (button, hint, pill) in new (Button, string, bool)[]
        {
            (_previous, "LB", true),
            (_seekBack, "◀", false),
            (_playPause, "A", false),
            (_seekForward, "▶", false),
            (_next, "RB", true)
        })
        {
            var slot = new StackPanel { Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            button.HorizontalAlignment = HorizontalAlignment.Center;
            slot.Children.Add(button);
            if (_consoleMode) slot.Children.Add(CinemaKeyBadge(hint, pill));
            transport.Children.Add(slot);
        }
        Grid.SetColumn(transport, 1);
        controls.Children.Add(transport);

        var side = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        side.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        side.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        side.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (_consoleMode) side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        StyleIcon(_mute, iconStyle, 48, null);
        _mute.HorizontalAlignment = HorizontalAlignment.Center;
        _mute.VerticalAlignment = VerticalAlignment.Center;
        _volume.Style = barStyle;
        _volume.Width = 120;
        _volume.VerticalAlignment = VerticalAlignment.Center;
        _volume.Margin = new Thickness(2, 0, 14, 0);
        StyleIcon(_fullscreen, iconStyle, 48, null);
        _fullscreen.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(_mute, 0); Grid.SetColumn(_mute, 0);
        Grid.SetRow(_volume, 0); Grid.SetColumn(_volume, 1);
        Grid.SetRow(_fullscreen, 0); Grid.SetColumn(_fullscreen, 2);
        side.Children.Add(_mute);
        side.Children.Add(_volume);
        side.Children.Add(_fullscreen);
        if (_consoleMode)
        {
            var volumeBadge = CinemaKeyBadge("▲▼", pill: true);
            Grid.SetRow(volumeBadge, 1);
            Grid.SetColumn(volumeBadge, 0);
            side.Children.Add(volumeBadge);
        }
        Grid.SetColumn(side, 2);
        controls.Children.Add(side);
        Grid.SetRow(controls, 2);
        bottom.Children.Add(controls);

        _controllerHint.Text = T("A: play or pause · B: close · Left/Right: seek · LB/RB: change clip");
        _controllerHint.Visibility = Visibility.Collapsed;
        Grid.SetRow(_controllerHint, 3);
        bottom.Children.Add(_controllerHint);
        _chrome.Children.Add(bottom);
        root.Children.Add(_chrome);

        _cinemaFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            IsHitTestVisible = false
        };
        UpdateCinemaFrame();
        root.Children.Add(_cinemaFrame);

        SetMuted(false);
        ApplyCinemaIcons();
        AutomationProperties.SetName(_seek, T("Seek bar"));
        AutomationProperties.SetName(_volume, T("Volume"));
        _chromeTimer.Start();
        return root;
    }

    private static Border CinemaKeyBadge(string glyph, bool pill = false) => new()
    {
        Background = Brushes.White,
        CornerRadius = new CornerRadius(11),
        MinWidth = pill ? 30 : 22,
        Height = 22,
        Padding = pill ? new Thickness(7, 0, 7, 0) : new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 4, 0, 0),
        IsHitTestVisible = false,
        Tag = "cinema-hint:" + glyph,
        Child = new TextBlock
        {
            Text = glyph,
            Foreground = new SolidColorBrush(Color.FromRgb(20, 20, 24)),
            FontSize = pill ? 11 : 12,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    private void UpdateCinemaFrame()
    {
        if (_cinemaFrame is null) return;
        _cinemaFrame.BorderThickness = !_consoleMode && !_isFullscreen ? new Thickness(1) : new Thickness(0);
    }

    private static void StyleIcon(Button button, Style style, double size, FrameworkElement? icon)
    {
        button.Style = style;
        button.Width = button.Height = size;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = new Thickness(0);
        if (icon is not null) button.Content = icon;
    }

    // Icons are drawn on a 24 x 24 grid: strokes for lines and arrows, fills for solid shapes.
    private static Viewbox CreateCinemaIcon(double size, double thickness, params (string Data, bool Fill)[] parts)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        foreach (var (data, fill) in parts)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(data), StrokeThickness = thickness, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            if (fill) path.Fill = Brushes.White; else path.Stroke = Brushes.White;
            canvas.Children.Add(path);
        }
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false };
    }

    // An arrow that goes round, with "10" inside: it skips ten seconds back or forward.
    private static Viewbox SkipIcon(bool forward)
    {
        var icon = CreateCinemaIcon(34, 1.9, forward
            ? [("M12,5.5 A7.5,7.5 0 1 0 18.8,9.5", false), ("M9,2.6 L12,5.5 L9,8.4", false)]
            : [("M12,5.5 A7.5,7.5 0 1 1 5.2,9.5", false), ("M15,2.6 L12,5.5 L15,8.4", false)]);
        var canvas = (Canvas)icon.Child;
        var label = new TextBlock { Text = "10", FontSize = 8.2, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Width = 24, TextAlignment = TextAlignment.Center };
        Canvas.SetTop(label, 8.6);
        canvas.Children.Add(label);
        return icon;
    }

    // The icons that depend on the state: play or pause, the speaker, the corners of the full screen.
    private void ApplyCinemaIcons()
    {
        if (!_cinema) return;
        var playing = _states.State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering;
        _playPause.Content = playing
            ? CreateCinemaIcon(40, 1, ("M7,5 H10.5 V19 H7 Z M13.5,5 H17 V19 H13.5 Z", true))
            : CreateCinemaIcon(40, 1, ("M8,5 L19,12 L8,19 Z", true));
        var silent = _muted || _volumeValue <= .001;
        _mute.Content = silent
            ? CreateCinemaIcon(28, 2, ("M4,9.5 H8 L13,5.5 V18.5 L8,14.5 H4 Z", true), ("M16.5,9.5 L21.5,14.5 M21.5,9.5 L16.5,14.5", false))
            : CreateCinemaIcon(28, 2, ("M4,9.5 H8 L13,5.5 V18.5 L8,14.5 H4 Z", true), ("M16,9 A4,4 0 0 1 16,15", false), ("M18.6,6.4 A8,8 0 0 1 18.6,17.6", false));
        _fullscreen.Content = _isFullscreen
            ? CreateCinemaIcon(28, 2, ("M9,4 V9 H4 M15,4 V9 H20 M20,15 H15 V20 M4,15 H9 V20", false))
            : CreateCinemaIcon(28, 2, ("M4,9 V4 H9 M15,4 H20 V9 M20,15 V20 H15 M9,20 H4 V15", false));
    }

    // The text under the video: what Console says about it, or the name of the file.
    private void UpdateCaption()
    {
        if (!_cinema || _current is null) return;
        var (title, subtitle) = CaptionProvider?.Invoke(_current.Asset) ?? (_current.DisplayName, null);
        _captionTitle.Text = title;
        _captionSubtitle.Text = subtitle ?? "";
        _captionSubtitle.Visibility = string.IsNullOrWhiteSpace(subtitle) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateCinemaTime()
    {
        if (!_cinema) return;
        _remaining.Text = _durationSeconds > 0 ? "-" + FormatTime(Math.Max(0, _durationSeconds - _positionSeconds)) : "";
    }

    // ---- the controls come and go ----

    private void ShowChrome()
    {
        if (!_cinema || _chrome is null) return;
        _chromeTimer.Stop();
        if (!_chromeVisible)
        {
            _chromeVisible = true;
            _chrome.IsHitTestVisible = true;
            Cursor = null;
            _chrome.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
        }
        _chromeTimer.Start();
    }

    private void ChromeTimer_Tick(object? sender, EventArgs e)
    {
        _chromeTimer.Stop();
        if (_disposed || _chrome is null || !_chromeVisible) return;
        // they stay while the video is stopped, while a slider is being dragged and while the pointer is over them
        var busy = _states.State is not VideoPlaybackState.Playing || _seek.IsMouseCaptureWithin || _volume.IsMouseCaptureWithin
            || _chrome.Children.OfType<Panel>().Any(panel => panel.IsMouseOver && panel.IsHitTestVisible) || _close.IsMouseOver;
        if (busy) { _chromeTimer.Start(); return; }
        _chromeVisible = false;
        _chrome.IsHitTestVisible = false;
        Cursor = Cursors.None;
        _chrome.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(320)));
    }

    private void AdjustVolume(double delta)
    {
        if (_current is null) return;
        _volumeValue = Math.Clamp(_volumeValue + delta, 0, 1);
        PostCommand(new VideoPlaybackHostCommand("volume", _current.PlaybackId, Volume: _volumeValue));
        if (_muted && delta > 0) SetMuted(false);
        UpdateControls();
    }

    // Previous and next: Console decides when the video belongs to its captures (the neighbour may be a screenshot).
    private async Task StepAsync(int direction)
    {
        if (_current is null) return;
        ShowChrome();
        if (NavigateNeighbour is { } navigate) { await navigate(_current.Asset, direction); return; }
        await MoveAsync(direction);
    }

    internal Task MoveToIndexAsync(int index) => MoveToAsync(index);
}
