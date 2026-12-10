using System.Windows;

namespace LaunchLess.Desktop.Presentation;

/// <summary>WPF geometry helpers for the shared <see cref="AvatarCropMetadata"/> record.</summary>
internal static class AvatarCropMetadataWpf
{
    public static Rect ToViewbox(this AvatarCropMetadata crop)
    {
        var (x, y, w, h) = crop.ToClampedBounds();
        return new Rect(x, y, w, h);
    }

    public static AvatarCropMetadata FromCropRect(Rect cropRect, double viewportSize) =>
        AvatarCropMetadata.FromCropBounds(cropRect.X, cropRect.Y, cropRect.Width, cropRect.Height, viewportSize);
}
