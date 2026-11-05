using System.Windows;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

public sealed class CenteredCoverImage : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(ImageSource), typeof(CenteredCoverImage),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        var source = Source;
        if (source is null || ActualWidth <= 0 || ActualHeight <= 0 || source.Width <= 0 || source.Height <= 0) return;

        var scale = Math.Max(ActualWidth / source.Width, ActualHeight / source.Height);
        var width = source.Width * scale;
        var height = source.Height * scale;
        var imageRect = new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);

        drawingContext.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
        drawingContext.DrawImage(source, imageRect);
        drawingContext.Pop();
    }
}
