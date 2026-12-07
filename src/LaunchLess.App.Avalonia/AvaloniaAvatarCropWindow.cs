using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Integrated circular avatar crop dialog for Avalonia supporting mouse drag/wheel, keyboard, and gamepad pan/zoom.
/// Produces a normalized <see cref="AvatarCropMetadata"/> so GIFs stay non-destructively intact and still images frame cleanly.
/// </summary>
internal sealed class AvaloniaAvatarCropWindow : Window
{
    private const double ViewportSize = 260;
    private readonly Bitmap _bitmap;
    private readonly Ellipse _circle;
    private readonly Slider _zoomSlider;
    private double _zoom = 1.0;
    private double _panX = 0.5;
    private double _panY = 0.5;
    private Point? _dragStart;
    private (double X, double Y) _dragOrigin;

    public AvatarCropMetadata CurrentCrop => BuildMetadata();

    public AvaloniaAvatarCropWindow(string sourceImagePath, AvatarCropMetadata? initialCrop = null, ResolvedAppearancePalette? palette = null)
    {
        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = LocalizationService.TranslateKey("ProfileEditorChoosePicture");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        _bitmap = AvaloniaAvatarHelper.LoadFileBitmap(sourceImagePath, 768)
            ?? throw new InvalidDataException("Could not decode the selected image.");

        if (initialCrop is not null && !initialCrop.IsIdentity)
        {
            var (x, y, w, h) = initialCrop.ToClampedBounds();
            var span = Math.Clamp(Math.Min(w, h), 0.2, 1.0);
            _zoom = Math.Clamp(1.0 / span, 1.0, 3.5);
            _panX = Math.Clamp(x + w / 2.0, 0, 1);
            _panY = Math.Clamp(y + h / 2.0, 0, 1);
        }

        var stack = new StackPanel { Margin = new Thickness(22), Spacing = 14 };
        stack.Children.Add(new TextBlock
        {
            Text = Title,
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(active, "TextBrush")
        });

        _circle = new Ellipse
        {
            Width = ViewportSize,
            Height = ViewportSize,
            Stroke = AvaloniaAppearanceService.Brush(active, "AccentBrush"),
            StrokeThickness = 2.5
        };

        var frameHost = new Border
        {
            Width = ViewportSize + 12,
            Height = ViewportSize + 12,
            CornerRadius = new CornerRadius((ViewportSize + 12) / 2.0),
            Background = AvaloniaAppearanceService.Brush(active, "SurfaceBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _circle
        };
        frameHost.PointerPressed += (_, e) =>
        {
            _dragStart = e.GetPosition(frameHost);
            _dragOrigin = (_panX, _panY);
        };
        frameHost.PointerReleased += (_, _) => _dragStart = null;
        frameHost.PointerMoved += (_, e) =>
        {
            if (_dragStart is not { } start) return;
            var pos = e.GetPosition(frameHost);
            var dx = (pos.X - start.X) / (ViewportSize * _zoom);
            var dy = (pos.Y - start.Y) / (ViewportSize * _zoom);
            SetPan(_dragOrigin.X - dx, _dragOrigin.Y - dy);
        };
        frameHost.PointerWheelChanged += (_, e) =>
        {
            SetZoom(_zoom + (e.Delta.Y > 0 ? 0.15 : -0.15));
            e.Handled = true;
        };
        stack.Children.Add(frameHost);

        _zoomSlider = new Slider
        {
            Minimum = 1.0,
            Maximum = 3.5,
            Value = _zoom,
            TickFrequency = 0.1
        };
        _zoomSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty && Math.Abs(_zoomSlider.Value - _zoom) > 0.001)
                SetZoom(_zoomSlider.Value);
        };

        var zoomRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        var zoomOut = new Button { Content = "−" };
        zoomOut.Click += (_, _) => SetZoom(_zoom - 0.2);
        var zoomIn = new Button { Content = "+" };
        zoomIn.Click += (_, _) => SetZoom(_zoom + 0.2);
        zoomRow.Children.Add(zoomOut);
        Grid.SetColumn(_zoomSlider, 1);
        zoomRow.Children.Add(_zoomSlider);
        Grid.SetColumn(zoomIn, 2);
        zoomRow.Children.Add(zoomIn);
        stack.Children.Add(zoomRow);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        var reset = new Button { Content = LocalizationService.TranslateKey("ConsoleAvatarCropReset") };
        reset.Click += (_, _) => { _panX = 0.5; _panY = 0.5; SetZoom(1.0); };
        var cancel = new Button { Content = LocalizationService.TranslateKey("ProfileEditorCancel"), IsCancel = true };
        cancel.Click += (_, _) => Close(null);
        var apply = new Button { Content = LocalizationService.TranslateKey("ProfileEditorSave"), Classes = { "accent" } };
        apply.Click += (_, _) => Close(BuildMetadata());
        buttons.Children.Add(reset);
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        stack.Children.Add(buttons);

        Content = stack;
        RefreshCropBrush();
    }

    protected override void OnClosed(EventArgs e)
    {
        _bitmap.Dispose();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left: SetPan(_panX - 0.04, _panY); e.Handled = true; return;
            case Key.Right: SetPan(_panX + 0.04, _panY); e.Handled = true; return;
            case Key.Up: SetPan(_panX, _panY - 0.04); e.Handled = true; return;
            case Key.Down: SetPan(_panX, _panY + 0.04); e.Handled = true; return;
            case Key.OemPlus or Key.Add: SetZoom(_zoom + 0.15); e.Handled = true; return;
            case Key.OemMinus or Key.Subtract: SetZoom(_zoom - 0.15); e.Handled = true; return;
            case Key.Enter: Close(BuildMetadata()); e.Handled = true; return;
            case Key.Escape: Close(null); e.Handled = true; return;
        }
        base.OnKeyDown(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Left: SetPan(_panX - 0.05, _panY); break;
            case GamepadNavigationAction.Right: SetPan(_panX + 0.05, _panY); break;
            case GamepadNavigationAction.Up: SetPan(_panX, _panY - 0.05); break;
            case GamepadNavigationAction.Down: SetPan(_panX, _panY + 0.05); break;
            case GamepadNavigationAction.Search: SetZoom(_zoom >= 2.8 ? 1.0 : _zoom + 0.4); break;
            case GamepadNavigationAction.Play: Close(BuildMetadata()); break;
            case GamepadNavigationAction.Back: Close(null); break;
        }
    }

    internal void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 1.0, 3.5);
        if (Math.Abs(_zoomSlider.Value - _zoom) > 0.001) _zoomSlider.Value = _zoom;
        SetPan(_panX, _panY);
    }

    internal void SetPan(double x, double y)
    {
        var half = 0.5 / _zoom;
        _panX = Math.Clamp(x, half, 1.0 - half);
        _panY = Math.Clamp(y, half, 1.0 - half);
        RefreshCropBrush();
    }

    private AvatarCropMetadata BuildMetadata()
    {
        var size = Math.Clamp(1.0 / _zoom, 0.05, 1.0);
        var x = Math.Clamp(_panX - size / 2.0, 0.0, 1.0 - size);
        var y = Math.Clamp(_panY - size / 2.0, 0.0, 1.0 - size);
        return new AvatarCropMetadata(x, y, size, size);
    }

    private void RefreshCropBrush()
    {
        _circle.Fill = AvaloniaAvatarHelper.CreateCroppedBrush(_bitmap, BuildMetadata());
    }
}
