using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

internal sealed record AvatarCropResult(BitmapSource PreviewBitmap, string? CroppedGifPath);

/// <summary>Desktop-integrated circular avatar crop and zoom dialog supporting both static images and live animated GIFs.</summary>
internal sealed class AvatarCropDialog : Window
{
    private const double ViewportSize = 260;

    private readonly BitmapSource _source;
    private readonly string? _sourceGifPath;
    private readonly double _baseScale;
    private double _zoom = 1d;
    private double _imageWidth;
    private double _imageHeight;
    private double _left;
    private double _top;
    private readonly Image _image;
    private readonly Slider _zoomSlider;
    private readonly TextBlock _zoomPercent;

    public AvatarCropResult? Result { get; private set; }

    public static AvatarCropResult? Show(Window? owner, string imagePath)
    {
        var source = ControllerWindow.DecodeProfileImage(imagePath);
        var gifPath = ControllerWindow.AnimatedAvatarSourceFile(imagePath);
        var dialog = new AvatarCropDialog(source, gifPath) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private AvatarCropDialog(BitmapSource source, string? sourceGifPath)
    {
        _source = source;
        _sourceGifPath = sourceGifPath;

        Title = LocalizationService.Translate("Ajustar encuadre");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(this);

        _baseScale = ViewportSize / Math.Min(source.PixelWidth, source.PixelHeight);
        _imageWidth = source.PixelWidth * _baseScale;
        _imageHeight = source.PixelHeight * _baseScale;
        _left = (ViewportSize - _imageWidth) / 2d;
        _top = (ViewportSize - _imageHeight) / 2d;

        _image = new Image
        {
            Source = source,
            Width = _imageWidth,
            Height = _imageHeight,
            Stretch = Stretch.Fill,
            RenderTransform = new TranslateTransform(_left, _top)
        };
        if (sourceGifPath is not null && AnimatedGifDecoder.Decode(sourceGifPath, 512) is { Count: > 1 } frames)
            AnimatedAvatar.AnimateImage(_image, frames, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);

        var crop = new Canvas
        {
            Width = ViewportSize,
            Height = ViewportSize,
            Clip = new EllipseGeometry(new Rect(0, 0, ViewportSize, ViewportSize)),
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll
        };
        crop.Children.Add(_image);

        var ring = new Ellipse
        {
            Width = ViewportSize,
            Height = ViewportSize,
            StrokeThickness = 2,
            IsHitTestVisible = false
        };
        ring.SetResourceReference(Shape.StrokeProperty, "LineBrush");

        var previewHost = new Grid
        {
            Width = ViewportSize,
            Height = ViewportSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 12)
        };
        previewHost.Children.Add(crop);
        previewHost.Children.Add(ring);

        var root = new StackPanel { Margin = new Thickness(24, 18, 24, 20) };
        root.Children.Add(previewHost);

        var instruction = new TextBlock
        {
            Text = LocalizationService.Translate("Pulsa y arrastra para ajustar la imagen."),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 14)
        };
        instruction.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(instruction);

        var zoomCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 16)
        };
        zoomCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        zoomCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var zoomRow = new DockPanel();
        var zoomLabel = new TextBlock
        {
            Text = LocalizationService.Translate("Acercar imagen"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        DockPanel.SetDock(zoomLabel, Dock.Left);
        zoomRow.Children.Add(zoomLabel);

        _zoomPercent = new TextBlock
        {
            Text = "100%",
            FontSize = 12,
            Width = 40,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        _zoomPercent.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        DockPanel.SetDock(_zoomPercent, Dock.Right);
        zoomRow.Children.Add(_zoomPercent);

        _zoomSlider = new Slider
        {
            Minimum = 1,
            Maximum = 3,
            Value = 1,
            SmallChange = .05,
            LargeChange = .25,
            Height = 28,
            IsMoveToPointEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        _zoomSlider.SetResourceReference(StyleProperty, "AudioVolumeSlider");
        AutomationProperties.SetName(_zoomSlider, LocalizationService.Translate("Acercar imagen"));
        zoomRow.Children.Add(_zoomSlider);
        zoomCard.Child = zoomRow;
        root.Children.Add(zoomCard);

        var actions = new DockPanel { LastChildFill = false };
        var reset = new Button
        {
            Content = LocalizationService.TranslateKey("AvatarCropReset"),
            Padding = new Thickness(12, 7, 12, 7)
        };
        reset.SetResourceReference(StyleProperty, "SecondaryButton");
        reset.Click += (_, _) => ResetCrop();
        DockPanel.SetDock(reset, Dock.Left);
        actions.Children.Add(reset);

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = new Button
        {
            Content = LocalizationService.Translate("Cancelar"),
            IsCancel = true,
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0)
        };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        var save = new Button
        {
            Content = LocalizationService.Translate("Guardar imagen"),
            IsDefault = true,
            Padding = new Thickness(16, 7, 16, 7)
        };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += (_, _) => SaveAndClose();
        rightButtons.Children.Add(cancel);
        rightButtons.Children.Add(save);
        DockPanel.SetDock(rightButtons, Dock.Right);
        actions.Children.Add(rightButtons);
        root.Children.Add(actions);

        var frame = new Border { BorderThickness = new Thickness(1, 0, 1, 1), Child = root };
        frame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        Content = frame;
        Closed += (_, _) => AnimatedAvatar.StopImageAnimation(_image);

        var dragging = false;
        var previous = new Point();
        crop.MouseLeftButtonDown += (_, e) =>
        {
            dragging = true;
            previous = e.GetPosition(crop);
            crop.CaptureMouse();
            e.Handled = true;
        };
        crop.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var current = e.GetPosition(crop);
            _left += current.X - previous.X;
            _top += current.Y - previous.Y;
            previous = current;
            ClampCrop();
        };
        crop.MouseLeftButtonUp += (_, _) =>
        {
            dragging = false;
            crop.ReleaseMouseCapture();
        };
        previewHost.PreviewMouseWheel += (_, e) =>
        {
            _zoomSlider.Value = Math.Clamp(_zoomSlider.Value + (e.Delta > 0 ? .12 : -.12), _zoomSlider.Minimum, _zoomSlider.Maximum);
            e.Handled = true;
        };
        _zoomSlider.ValueChanged += (_, _) => ApplyZoom(_zoomSlider.Value);
    }

    private void ApplyZoom(double newZoom)
    {
        var centerX = _left + _imageWidth / 2d;
        var centerY = _top + _imageHeight / 2d;
        _zoom = newZoom;
        _zoomPercent.Text = $"{Math.Round(_zoom * 100d)}%";
        _imageWidth = _source.PixelWidth * _baseScale * _zoom;
        _imageHeight = _source.PixelHeight * _baseScale * _zoom;
        _image.Width = _imageWidth;
        _image.Height = _imageHeight;
        _left = centerX - _imageWidth / 2d;
        _top = centerY - _imageHeight / 2d;
        ClampCrop();
    }

    private void ResetCrop()
    {
        _zoomSlider.Value = 1d;
        _zoom = 1d;
        _zoomPercent.Text = "100%";
        _imageWidth = _source.PixelWidth * _baseScale;
        _imageHeight = _source.PixelHeight * _baseScale;
        _image.Width = _imageWidth;
        _image.Height = _imageHeight;
        _left = (ViewportSize - _imageWidth) / 2d;
        _top = (ViewportSize - _imageHeight) / 2d;
        ClampCrop();
    }

    private void ClampCrop()
    {
        _left = Math.Clamp(_left, ViewportSize - _imageWidth, 0);
        _top = Math.Clamp(_top, ViewportSize - _imageHeight, 0);
        if (_image.RenderTransform is TranslateTransform transform)
        {
            transform.X = _left;
            transform.Y = _top;
        }
    }

    private void SaveAndClose()
    {
        var cropRect = new Rect(_left, _top, _imageWidth, _imageHeight);
        var preview = AvatarGifCropper.CropStill(_source, cropRect, ViewportSize);
        string? croppedGif = null;
        if (_sourceGifPath is not null)
            croppedGif = AvatarGifCropper.CropGifToTempFile(_sourceGifPath, cropRect, ViewportSize);
        Result = new AvatarCropResult(preview, croppedGif);
        DialogResult = true;
    }
}
