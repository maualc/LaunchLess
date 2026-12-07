using SkiaSharp;

namespace LaunchLess.Desktop.Services.Media;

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
        using var managed = new SKManagedStream(stream, disposeManagedStream: false);
        using var codec = SKCodec.Create(managed, out var createResult);
        if (codec is null || createResult != SKCodecResult.Success)
            throw new InvalidDataException("El archivo no contiene una imagen válida.");

        var (extension, mime) = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => (".png", "image/png"),
            SKEncodedImageFormat.Jpeg => (".jpg", "image/jpeg"),
            SKEncodedImageFormat.Bmp => (".bmp", "image/bmp"),
            SKEncodedImageFormat.Gif => (".gif", "image/gif"),
            _ => throw new InvalidDataException("Usa una imagen PNG, JPEG, BMP o GIF.")
        };

        var info = codec.Info;
        if (info.Width < 32 || info.Height < 32 || info.Width > 16384 || info.Height > 16384
            || (long)info.Width * info.Height > 80_000_000)
            throw new InvalidDataException("Las dimensiones de la imagen no están permitidas.");

        ct.ThrowIfCancellationRequested();
        var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(decodeInfo);
        var decodeResult = codec.GetPixels(decodeInfo, bitmap.GetPixels());
        if (decodeResult != SKCodecResult.Success)
            throw new InvalidDataException("La imagen está dañada o incompleta.");

        stream.Position = 0;
        return (extension, mime, info.Width, info.Height);
    }
}
