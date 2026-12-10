using SkiaSharp;

namespace LaunchLess.Core.Platform;

public sealed class SkiaImageCodecService : IImageCodecService
{
    public static SkiaImageCodecService Shared { get; } = new();

    public ImageInspectionResult? Inspect(Stream stream, int maxDimension = 16384, long maxPixels = 64_000_000)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var managed = new SKManagedStream(stream, disposeManagedStream: false);
        using var codec = SKCodec.Create(managed);
        if (codec is null) return null;
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || info.Width > maxDimension || info.Height > maxDimension)
            return null;
        if ((long)info.Width * info.Height > maxPixels) return null;
        var format = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => "png",
            SKEncodedImageFormat.Jpeg => "jpeg",
            SKEncodedImageFormat.Bmp => "bmp",
            SKEncodedImageFormat.Gif => "gif",
            SKEncodedImageFormat.Webp => "webp",
            SKEncodedImageFormat.Ico => "ico",
            _ => codec.EncodedFormat.ToString().ToLowerInvariant()
        };
        var frameCount = Math.Max(1, codec.FrameCount);
        return new ImageInspectionResult(format, info.Width, info.Height, frameCount, frameCount > 1);
    }

    public ImageInspectionResult? InspectFile(string path, int maxDimension = 16384, long maxPixels = 64_000_000)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Inspect(stream, maxDimension, maxPixels);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public byte[] ResizeToPng(Stream source, int maxWidth, int maxHeight, int maxInputDimension = 16384, long maxInputPixels = 64_000_000)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maxWidth <= 0 || maxHeight <= 0) throw new ArgumentOutOfRangeException(nameof(maxWidth));
        using var managed = new SKManagedStream(source, disposeManagedStream: false);
        using var codec = SKCodec.Create(managed) ?? throw new InvalidDataException("Unsupported or corrupt image stream.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || info.Width > maxInputDimension || info.Height > maxInputDimension
            || (long)info.Width * info.Height > maxInputPixels)
            throw new InvalidDataException("Image dimensions exceed allowed limits.");

        using var decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Failed to decode image.");
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / decoded.Width, (double)maxHeight / decoded.Height));
        var targetWidth = Math.Max(1, (int)Math.Round(decoded.Width * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(decoded.Height * scale));

        SKBitmap output = decoded;
        SKBitmap? resized = null;
        try
        {
            if (targetWidth != decoded.Width || targetHeight != decoded.Height)
            {
                resized = decoded.Resize(new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized is not null) output = resized;
            }
            using var image = SKImage.FromBitmap(output);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
            return encoded.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
    }

    public bool TryCreateThumbnail(string sourcePath, string destinationPngPath, int maxWidth, int maxHeight)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return false;
        try
        {
            using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var png = ResizeToPng(input, maxWidth, maxHeight, maxInputDimension: 8192, maxInputPixels: 40_000_000);
            var dir = Path.GetDirectoryName(destinationPngPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var temp = destinationPngPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, png);
                File.Move(temp, destinationPngPath, overwrite: true);
                return true;
            }
            finally
            {
                if (File.Exists(temp)) try { File.Delete(temp); } catch { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }
}
