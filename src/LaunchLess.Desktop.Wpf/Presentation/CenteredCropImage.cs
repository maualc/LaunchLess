using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Presentation;

/// <summary>An Image that bounds UniformToFill to its arranged slot and center-crops instead of overflowing top-left.</summary>
public sealed class CenteredCropImage : Image
{
    protected override Size MeasureOverride(Size constraint)
    {
        if (Stretch == Stretch.UniformToFill && Source is { Width: > 0, Height: > 0 }
            && !double.IsInfinity(constraint.Width) && !double.IsInfinity(constraint.Height))
            return constraint;
        return base.MeasureOverride(constraint);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Stretch == Stretch.UniformToFill && Source is { Width: > 0, Height: > 0 })
            return arrangeSize;
        return base.ArrangeOverride(arrangeSize);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Stretch == Stretch.UniformToFill && Source is { Width: > 0, Height: > 0 } source
            && RenderSize.Width > 0 && RenderSize.Height > 0)
        {
            var sourceSize = source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } bitmap
                ? new Size(bitmap.PixelWidth, bitmap.PixelHeight)
                : new Size(source.Width, source.Height);
            var rect = OfferArtworkImage.ComputeUniformToFillRect(RenderSize, sourceSize);
            dc.PushClip(new RectangleGeometry(new Rect(RenderSize)));
            dc.DrawImage(source, rect);
            dc.Pop();
            return;
        }
        base.OnRender(dc);
    }
}
