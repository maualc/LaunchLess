using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services.Media;

internal static class MediaImageValidator
{
    internal static (string Extension, string Mime, int Width, int Height) Validate(string path, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        return Validate(stream, ct);
    }

    internal static (string Extension, string Mime, int Width, int Height) Validate(Stream stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!stream.CanSeek) throw new InvalidDataException("La imagen no permite comprobar su contenido.");
        stream.Position = 0;
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        var frame = decoder.Frames.FirstOrDefault() ?? throw new InvalidDataException("El archivo no contiene una imagen válida.");
        if (frame.PixelWidth < 32 || frame.PixelHeight < 32 || frame.PixelWidth > 16384 || frame.PixelHeight > 16384
            || (long)frame.PixelWidth * frame.PixelHeight > 80000000)
            throw new InvalidDataException("Las dimensiones de la imagen no están permitidas.");
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var stride = checked(frame.PixelWidth * 4);
        var rowsPerChunk = Math.Max(1, Math.Min(128, 4 * 1024 * 1024 / stride));
        var pixels = new byte[checked(stride * rowsPerChunk)];
        for (var row = 0; row < frame.PixelHeight; row += rowsPerChunk)
        {
            ct.ThrowIfCancellationRequested();
            var rows = Math.Min(rowsPerChunk, frame.PixelHeight - row);
            converted.CopyPixels(new Int32Rect(0, row, frame.PixelWidth, rows), pixels, stride, 0);
        }
        var format = decoder.CodecInfo.FriendlyName.ToLowerInvariant();
        var (extension, mime) = format.Contains("png", StringComparison.Ordinal) ? (".png", "image/png")
            : format.Contains("jpeg", StringComparison.Ordinal) || format.Contains("jpg", StringComparison.Ordinal) ? (".jpg", "image/jpeg")
            : format.Contains("bmp", StringComparison.Ordinal) || format.Contains("bitmap", StringComparison.Ordinal) ? (".bmp", "image/bmp")
            : format.Contains("gif", StringComparison.Ordinal) ? (".gif", "image/gif")
            : throw new InvalidDataException("Usa una imagen PNG, JPEG, BMP o GIF.");
        stream.Position = 0;
        return (extension, mime, frame.PixelWidth, frame.PixelHeight);
    }
}
