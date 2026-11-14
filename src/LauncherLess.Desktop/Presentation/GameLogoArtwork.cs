using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Presentation;

internal static class GameLogoArtwork
{
    public static ImageSource CropTransparency(ImageSource image)
    {
        if (image is not BitmapSource bitmap || (long)bitmap.PixelWidth * bitmap.PixelHeight > 4_000_000) return image;
        try
        {
            var pixels = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            var stride = pixels.PixelWidth * 4;
            var bytes = new byte[stride * pixels.PixelHeight];
            pixels.CopyPixels(bytes, stride, 0);
            var left = pixels.PixelWidth; var top = pixels.PixelHeight; var right = -1; var bottom = -1;
            for (var y = 0; y < pixels.PixelHeight; y++)
                for (var x = 0; x < pixels.PixelWidth; x++)
                    if (bytes[y * stride + x * 4 + 3] > 8)
                    {
                        left = Math.Min(left, x); top = Math.Min(top, y);
                        right = Math.Max(right, x); bottom = Math.Max(bottom, y);
                    }
            if (right < left || bottom < top) return image;
            var cropped = new CroppedBitmap(bitmap, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
            cropped.Freeze();
            return cropped;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException) { return image; }
    }

}
