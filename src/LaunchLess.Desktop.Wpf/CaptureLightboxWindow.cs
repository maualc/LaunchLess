using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace LaunchLess.Desktop;

/// <summary>
/// Cinema-style screenshot viewer matching <see cref="VideoPlayerWindow"/>'s Cinema layout.
/// Supports keyboard/mouse navigation across screenshots and hands off seamlessly to the video player for clips.
/// </summary>
public sealed class CaptureLightboxWindow : Window
{
    private const string IconButtonStyle = """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Setter Property="Foreground" Value="White"/>
          <Setter Property="Cursor" Value="Hand"/>
          <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="Button">
                <Grid Background="Transparent">
                  <Ellipse x:Name="halo" Fill="#55000000" Stroke="#38FFFFFF" StrokeThickness="1" Opacity="0.72"/>
                  <Ellipse x:Name="hover" Fill="White" Opacity="0"/>
                  <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                </Grid>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsMouseOver" Value="True">
                    <Setter TargetName="halo" Property="Opacity" Value="0.92"/>
                    <Setter TargetName="hover" Property="Opacity" Value="0.16"/>
                  </Trigger>
                  <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="hover" Property="Opacity" Value="0.24"/></Trigger>
                  <Trigger Property="IsPressed" Value="True"><Setter TargetName="hover" Property="Opacity" Value="0.32"/></Trigger>
                  <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.28"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """;

    private readonly Image _image = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _unavailable = new() { Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly TextBlock _title = new() { FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _subtitle = new() { FontSize = 14, Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) };
    private readonly Button _close = new();
    private readonly Button _openFile = new();
    private readonly Button _openFolder = new();
    private readonly Button _fullscreen = new();
    private readonly Button _previous = new();
    private readonly Button _next = new();
    private readonly Border _frame = new() { BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)), BorderThickness = new Thickness(1), IsHitTestVisible = false };

    private MediaAsset _current;
    private bool _isFullscreen;
    private Rect _savedBounds;
    private WindowState _savedWindowState = WindowState.Normal;

    public MediaAsset CurrentAsset => _current;
    internal Func<MediaAsset, (string Title, string? Subtitle)>? CaptionProvider { get; set; }
    internal Func<MediaAsset, int, MediaAsset?>? NeighbourProvider { get; set; }
    internal Func<MediaAsset, Task>? NavigateToClip { get; set; }

    public CaptureLightboxWindow(MediaAsset initial)
    {
        _current = initial ?? throw new ArgumentNullException(nameof(initial));
        Title = LocalizationService.TranslateKey("MediaSectionTitle");
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(8, 9, 12));
        Width = 1120;
        Height = 680;

        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        Content = BuildLayout();

        _close.Click += (_, _) => Close();
        _openFile.Click += (_, _) => OpenCurrentFile();
        _openFolder.Click += (_, _) => OpenCurrentFolder();
        _fullscreen.Click += (_, _) => ToggleFullscreen();
        _previous.Click += (_, _) => _ = StepAsync(-1);
        _next.Click += (_, _) => _ = StepAsync(1);
        PreviewKeyDown += Window_PreviewKeyDown;
        Loaded += (_, _) => LoadCurrent();
        Closed += (_, _) => _image.Source = null;
    }

    internal void UseBounds(Rect bounds)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowState = WindowState.Normal;
        MinWidth = MinHeight = 0;
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
    }

    private UIElement BuildLayout()
    {
        var root = new Grid { Background = new SolidColorBrush(Color.FromRgb(8, 9, 12)) };

        var stage = new Grid { Background = Brushes.Transparent, ClipToBounds = true };
        stage.Children.Add(_image);
        stage.Children.Add(_unavailable);
        stage.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
        };
        root.Children.Add(stage);

        var iconStyle = (Style)XamlReader.Parse(IconButtonStyle);

        // Top and bottom gradient scrims matching VideoPlayerWindow.Cinema
        root.Children.Add(new Border
        {
            Height = 110, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(185, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90)
        });
        root.Children.Add(new Border
        {
            Height = 148, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(220, 0, 0, 0), 90)
        });

        StyleIcon(_close, iconStyle, 46, CreateIcon(24, 2.2, ("M15,5 L8,12 L15,19", false)));
        _close.HorizontalAlignment = HorizontalAlignment.Left;
        _close.VerticalAlignment = VerticalAlignment.Top;
        _close.Margin = new Thickness(18, 16, 0, 0);
        root.Children.Add(_close);

        var topRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 16, 18, 0)
        };
        StyleIcon(_openFile, iconStyle, 42, CreateIcon(20, 1.9, ("M14,4 H20 V10 M10,14 L20,4 M18,14 V19 H5 V6 H10", false)));
        StyleIcon(_openFolder, iconStyle, 42, CreateIcon(20, 1.9, ("M3,6 H9 L11,8 H21 V18 H3 Z", false)));
        StyleIcon(_fullscreen, iconStyle, 42, null);
        _openFile.Margin = new Thickness(0, 0, 8, 0);
        _openFolder.Margin = new Thickness(0, 0, 8, 0);
        topRight.Children.Add(_openFile);
        topRight.Children.Add(_openFolder);
        topRight.Children.Add(_fullscreen);
        root.Children.Add(topRight);

        StyleIcon(_previous, iconStyle, 48, CreateIcon(26, 2.2, ("M15,5 L8,12 L15,19", false)));
        _previous.HorizontalAlignment = HorizontalAlignment.Left;
        _previous.VerticalAlignment = VerticalAlignment.Center;
        _previous.Margin = new Thickness(18, 0, 0, 0);
        root.Children.Add(_previous);

        StyleIcon(_next, iconStyle, 48, CreateIcon(26, 2.2, ("M9,5 L16,12 L9,19", false)));
        _next.HorizontalAlignment = HorizontalAlignment.Right;
        _next.VerticalAlignment = VerticalAlignment.Center;
        _next.Margin = new Thickness(0, 0, 18, 0);
        root.Children.Add(_next);

        var caption = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(28, 0, 28, 22),
            IsHitTestVisible = false
        };
        caption.Children.Add(_title);
        caption.Children.Add(_subtitle);
        root.Children.Add(caption);

        root.Children.Add(_frame);
        UpdateIconsAndLabels();
        return root;
    }

    private void LoadCurrent()
    {
        _image.Source = null;
        _unavailable.Visibility = Visibility.Collapsed;
        var (title, subtitle) = CaptionProvider?.Invoke(_current)
            ?? (System.IO.Path.GetFileNameWithoutExtension(_current.LocalPath) ?? "", null);
        _title.Text = title;
        _subtitle.Text = subtitle ?? "";
        _subtitle.Visibility = string.IsNullOrWhiteSpace(subtitle) ? Visibility.Collapsed : Visibility.Visible;

        var path = _current.LocalPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
                bitmap.DecodePixelWidth = 2400;
                bitmap.UriSource = new Uri(path, UriKind.Absolute);
                bitmap.EndInit();
                bitmap.Freeze();
                _image.Source = bitmap;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or FileFormatException)
            {
                _unavailable.Text = LocalizationService.TranslateKey("CapturesImageUnavailable");
                _unavailable.Visibility = Visibility.Visible;
            }
        }
        else
        {
            _unavailable.Text = LocalizationService.TranslateKey("CapturesImageUnavailable");
            _unavailable.Visibility = Visibility.Visible;
        }

        UpdateIconsAndLabels();
    }

    private async Task StepAsync(int direction)
    {
        var neighbour = NeighbourProvider?.Invoke(_current, direction);
        if (neighbour is null) return;
        if (neighbour.Kind == GameMediaKind.PersonalClip)
        {
            var handoff = NavigateToClip;
            Close();
            if (handoff is not null) await handoff(neighbour);
            return;
        }
        _current = neighbour;
        LoadCurrent();
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height)
                : RestoreBounds;
            _savedWindowState = WindowState;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            WindowState = WindowState.Normal;
            if (_savedWindowState == WindowState.Normal && !_savedBounds.IsEmpty)
            {
                Left = _savedBounds.Left;
                Top = _savedBounds.Top;
                Width = _savedBounds.Width;
                Height = _savedBounds.Height;
            }
            _isFullscreen = false;
        }
        _frame.BorderThickness = _isFullscreen ? new Thickness(0) : new Thickness(1);
        UpdateIconsAndLabels();
    }

    private void UpdateIconsAndLabels()
    {
        var hasPrev = NeighbourProvider?.Invoke(_current, -1) is not null;
        var hasNext = NeighbourProvider?.Invoke(_current, 1) is not null;
        _previous.IsEnabled = hasPrev;
        _previous.Visibility = hasPrev || hasNext ? Visibility.Visible : Visibility.Collapsed;
        _next.IsEnabled = hasNext;
        _next.Visibility = hasPrev || hasNext ? Visibility.Visible : Visibility.Collapsed;

        var closeLabel = LocalizationService.TranslateKey("CapturesCloseViewer");
        var prevLabel = LocalizationService.TranslateKey("CapturesPreviousItem");
        var nextLabel = LocalizationService.TranslateKey("CapturesNextItem");
        var openFileLabel = LocalizationService.Translate("Open file");
        var openFolderLabel = LocalizationService.Translate("Open folder");
        var fullLabel = LocalizationService.Translate(_isFullscreen ? "Exit full screen" : "Full screen");

        _close.ToolTip = closeLabel;
        AutomationProperties.SetName(_close, closeLabel);
        _previous.ToolTip = prevLabel;
        AutomationProperties.SetName(_previous, prevLabel);
        _next.ToolTip = nextLabel;
        AutomationProperties.SetName(_next, nextLabel);
        _openFile.ToolTip = openFileLabel;
        AutomationProperties.SetName(_openFile, openFileLabel);
        _openFolder.ToolTip = openFolderLabel;
        AutomationProperties.SetName(_openFolder, openFolderLabel);
        _fullscreen.ToolTip = fullLabel;
        AutomationProperties.SetName(_fullscreen, fullLabel);
        _fullscreen.Content = _isFullscreen
            ? CreateIcon(20, 1.9, ("M9,4 V9 H4 M15,4 V9 H20 M20,15 H15 V20 M4,15 H9 V20", false))
            : CreateIcon(20, 1.9, ("M4,9 V4 H9 M15,4 H20 V9 M20,15 V20 H15 M9,20 H4 V15", false));
    }

    private void OpenCurrentFile()
    {
        if (string.IsNullOrWhiteSpace(_current.LocalPath)) return;
        try { Process.Start(new ProcessStartInfo(_current.LocalPath) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private void OpenCurrentFolder()
    {
        if (string.IsNullOrWhiteSpace(_current.LocalPath)) return;
        try
        {
            var explorer = new ProcessStartInfo("explorer.exe");
            explorer.ArgumentList.Add("/select," + _current.LocalPath);
            Process.Start(explorer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Back) { Close(); e.Handled = true; return; }
        if (e.Key is Key.Left or Key.PageUp) { _ = StepAsync(-1); e.Handled = true; return; }
        if (e.Key is Key.Right or Key.PageDown) { _ = StepAsync(1); e.Handled = true; return; }
        if (e.Key == Key.F) { ToggleFullscreen(); e.Handled = true; }
    }

    private static void StyleIcon(Button button, Style style, double size, FrameworkElement? icon)
    {
        button.Style = style;
        button.Width = button.Height = size;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = new Thickness(0);
        if (icon is not null) button.Content = icon;
    }

    private static Viewbox CreateIcon(double size, double thickness, params (string Data, bool Fill)[] parts)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        foreach (var (data, fill) in parts)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(data),
                StrokeThickness = thickness,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            if (fill) path.Fill = Brushes.White;
            else path.Stroke = Brushes.White;
            canvas.Children.Add(path);
        }
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false };
    }
}
