using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Presentation;

// The Home row's tiles are squares, so a tall or wide cover is cut to fit and a title near an edge is lost. This picks the square
// window with the most detail (lettering, faces, art) instead of always the middle. It leans slightly to the middle when nothing
// stands out, so a cover that already looks right keeps showing the same part.
internal static class CoverSquareCrop
{
    private const double NearlySquare = 0.08;
    private const int SampleSide = 64;
    private const double MiddleBias = 0.12;

    // The square window to show, or null when the cover is (nearly) square or too small to judge.
    internal static Int32Rect? Choose(BitmapSource source)
    {
        int width = source.PixelWidth, height = source.PixelHeight;
        if (width < 8 || height < 8) return null;
        var ratio = (double)height / width;
        if (Math.Abs(ratio - 1) < NearlySquare) return null;
        var tall = ratio > 1;

        // a small grey copy: its short side is the window, its long side is scanned
        var scale = (double)SampleSide / Math.Min(width, height);
        var grey = new FormatConvertedBitmap(new TransformedBitmap(source, new ScaleTransform(scale, scale)), PixelFormats.Gray8, null, 0);
        int sampleWidth = grey.PixelWidth, sampleHeight = grey.PixelHeight;
        var pixels = new byte[sampleWidth * sampleHeight];
        grey.CopyPixels(pixels, sampleWidth, 0);
        var length = tall ? sampleHeight : sampleWidth;
        var window = tall ? sampleWidth : sampleHeight;
        if (length <= window) return null;

        // how much changes along each line of the long side: the detail a window would show
        var energy = new double[length];
        for (var y = 0; y < sampleHeight; y++)
            for (var x = 0; x < sampleWidth; x++)
            {
                var at = y * sampleWidth + x;
                var change = (x + 1 < sampleWidth ? Math.Abs(pixels[at] - pixels[at + 1]) : 0)
                    + (y + 1 < sampleHeight ? Math.Abs(pixels[at] - pixels[at + sampleWidth]) : 0);
                energy[tall ? y : x] += change;   // (the last line counts too: a title at the very edge must not lose to the window beside it)
            }

        var starts = length - window;
        var sum = 0.0;
        for (var i = 0; i < window; i++) sum += energy[i];
        var best = 0;
        var bestScore = double.MinValue;
        for (var start = 0; start <= starts; start++)
        {
            if (start > 0) sum += energy[start + window - 1] - energy[start - 1];
            var middleDistance = Math.Abs((double)start / starts - .5) * 2;
            var score = (sum + 1) * (1 - MiddleBias * middleDistance);
            if (score > bestScore) { bestScore = score; best = start; }
        }

        var side = Math.Min(width, height);
        var offset = (int)Math.Round((double)best / length * (tall ? height : width));
        offset = Math.Clamp(offset, 0, Math.Max(width, height) - side);
        return tall ? new Int32Rect(0, offset, side, side) : new Int32Rect(offset, 0, side, side);
    }

    // Shows the cover in the tile: at once as it is, and as its chosen square window once it is loaded.
    internal static void Show(Image image, ImageSource cover)
    {
        image.Source = cover;
        if (cover is not BitmapSource bitmap) return;
        if (bitmap is BitmapImage { IsDownloading: true } downloading)
        {
            downloading.DownloadCompleted += (_, _) => Crop(image, bitmap);
            return;
        }
        Crop(image, bitmap);
    }

    private static void Crop(Image image, BitmapSource bitmap)
    {
        if (!ReferenceEquals(image.Source, bitmap)) return;
        try
        {
            if (Choose(bitmap) is not { } window) return;
            var cropped = new CroppedBitmap(bitmap, window);
            if (cropped.CanFreeze) cropped.Freeze();
            image.Source = cropped;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or IOException) { }
    }
}
