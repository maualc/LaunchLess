using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop.Presentation;

namespace LauncherLess.Desktop.Infrastructure;

/// <summary>Crops static profile images and multi-frame animated GIFs to a square avatar while preserving frame timing.</summary>
internal static class AvatarGifCropper
{
    public const int StillOutputSize = 512;
    public const int AnimatedOutputSize = 256;

    public static BitmapSource CropStill(BitmapSource source, Rect cropRect, double viewportSize, int outputSize = StillOutputSize)
    {
        var scale = outputSize / viewportSize;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var drawing = visual.RenderOpen())
        {
            drawing.PushTransform(new ScaleTransform(scale, scale));
            drawing.PushClip(new EllipseGeometry(new Rect(0, 0, viewportSize, viewportSize)));
            drawing.DrawImage(source, cropRect);
            drawing.Pop();
            drawing.Pop();
        }
        var bitmap = new RenderTargetBitmap(outputSize, outputSize, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    public static string CropGifToTempFile(string sourceGifPath, Rect cropRect, double viewportSize, int outputSize = AnimatedOutputSize)
    {
        var frames = AnimatedGifDecoder.Decode(sourceGifPath, Math.Max(outputSize * 2, 512))
            ?? throw new InvalidDataException("No se pudieron leer los fotogramas del GIF.");
        if (frames.Count < 2)
            throw new InvalidDataException("El archivo GIF no contiene animación.");

        var scale = outputSize / viewportSize;
        var encoder = new GifBitmapEncoder();
        foreach (var frame in frames)
        {
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var drawing = visual.RenderOpen())
            {
                drawing.PushTransform(new ScaleTransform(scale, scale));
                drawing.DrawImage(frame.Image, cropRect);
                drawing.Pop();
            }
            var rendered = new RenderTargetBitmap(outputSize, outputSize, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            rendered.Freeze();

            var delayCs = (ushort)Math.Clamp(Math.Round(frame.Delay.TotalMilliseconds / 10d), 2, ushort.MaxValue);
            var metadata = new BitmapMetadata("gif");
            try
            {
                metadata.SetQuery("/grctlext/Delay", delayCs);
                metadata.SetQuery("/grctlext/Disposal", (byte)2);
                metadata.SetQuery("/grctlext/TransparencyFlag", false);
            }
            catch (Exception error) when (error is InvalidOperationException or NotSupportedException or ArgumentException) { }

            encoder.Frames.Add(BitmapFrame.Create(rendered, null, metadata, null));
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "LauncherLess-avatar-crop");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, $"avatar-{Guid.NewGuid():N}.gif");
        using (var output = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            encoder.Save(output);
        return tempFile;
    }
}
