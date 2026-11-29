using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Presentation;

namespace LaunchLess.Desktop.Infrastructure;

/// <summary>Crops static profile images and multi-frame animated GIFs to a square avatar while preserving frame timing and infinite looping.</summary>
internal static class AvatarGifCropper
{
    public const int StillOutputSize = 512;
    public const int AnimatedOutputSize = 256;
    private const long MaximumOriginalPassthroughBytes = 8L * 1024 * 1024;
    internal static string TempDirectory => Path.Combine(Path.GetTempPath(), "LaunchLess-avatar-crop");

    public static void TryDeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(TempDirectory)) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(full)) File.Delete(full);
        }
        catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("AvatarGifCropper", "AvatarGifCropper suppressed exception", diagnosticError); }
    }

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
        var tempDir = TempDirectory;
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, $"avatar-{Guid.NewGuid():N}.gif");

        // Preserve the original GIF untouched when the source is already square, uncropped, and within the size limit.
        if (IsFullSquarePassthrough(sourceGifPath, cropRect, viewportSize))
        {
            File.Copy(sourceGifPath, tempFile, overwrite: true);
            return tempFile;
        }

        var frames = AnimatedGifDecoder.Decode(sourceGifPath, Math.Max(outputSize * 2, 512))
            ?? throw new InvalidDataException("No se pudieron leer los fotogramas del GIF.");
        if (frames.Count < 2)
            throw new InvalidDataException("El archivo GIF no contiene animación.");

        var scale = outputSize / viewportSize;
        var encoder = new GifBitmapEncoder();
        var delays = new List<ushort>(frames.Count);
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
            delays.Add(delayCs);
            encoder.Frames.Add(BitmapFrame.Create(rendered));
        }

        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        var patched = PatchGifMetadata(encoded.ToArray(), delays);
        File.WriteAllBytes(tempFile, patched);
        return tempFile;
    }

    private static bool IsFullSquarePassthrough(string sourceGifPath, Rect cropRect, double viewportSize)
    {
        try
        {
            var info = new FileInfo(sourceGifPath);
            if (!info.Exists || info.Length is <= 0 or > MaximumOriginalPassthroughBytes) return false;
            return Math.Abs(cropRect.X) < 0.75
                && Math.Abs(cropRect.Y) < 0.75
                && Math.Abs(cropRect.Width - viewportSize) < 0.75
                && Math.Abs(cropRect.Height - viewportSize) < 0.75;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Ensures a WPF-encoded GIF stream is GIF89a with a NETSCAPE2.0 infinite loop block and explicit Graphic Control
    /// Extension frame delays and disposal methods (WPF's GifBitmapEncoder omits loop metadata and ignores per-frame delays).
    /// </summary>
    internal static byte[] PatchGifMetadata(byte[] gifBytes, IReadOnlyList<ushort> delaysCentiseconds)
    {
        if (gifBytes.Length < 14 || !AnimatedGifDecoder.HasGifHeader(gifBytes))
            return gifBytes;

        using var output = new MemoryStream(gifBytes.Length + 64 + delaysCentiseconds.Count * 8);
        // Header (always GIF89a so GCE and NETSCAPE2.0 blocks are valid).
        output.Write("GIF89a"u8);
        // Logical Screen Descriptor (bytes 6..12).
        output.Write(gifBytes, 6, 7);
        var pos = 13;
        var lsdPacked = gifBytes[10];
        if ((lsdPacked & 0x80) != 0)
        {
            var gctSize = 3 * (1 << ((lsdPacked & 0x07) + 1));
            if (pos + gctSize > gifBytes.Length) return gifBytes;
            output.Write(gifBytes, pos, gctSize);
            pos += gctSize;
        }

        // Emit NETSCAPE2.0 infinite loop extension right after header/GCT.
        output.Write([0x21, 0xFF, 0x0B]);
        output.Write("NETSCAPE2.0"u8);
        output.Write([0x03, 0x01, 0x00, 0x00, 0x00]);

        var frameIndex = 0;
        var hasPendingGce = false;
        byte pendingPacked = 0;
        byte pendingTransparentIndex = 0;

        while (pos < gifBytes.Length)
        {
            var introducer = gifBytes[pos++];
            if (introducer == 0x3B)
            {
                output.WriteByte(0x3B);
                break;
            }

            if (introducer == 0x21)
            {
                if (pos >= gifBytes.Length) break;
                var label = gifBytes[pos++];
                if (label == 0xF9 && pos + 5 < gifBytes.Length && gifBytes[pos] == 4)
                {
                    // Capture transparency flag/index from any existing GCE; we emit a normalized GCE before 0x2C.
                    pendingPacked = gifBytes[pos + 1];
                    pendingTransparentIndex = gifBytes[pos + 4];
                    hasPendingGce = true;
                    pos += 1 + 4;
                    if (pos < gifBytes.Length && gifBytes[pos] == 0) pos++;
                    continue;
                }

                var start = pos - 2;
                var isNetscape = label == 0xFF && pos + 12 <= gifBytes.Length && gifBytes[pos] == 0x0B
                    && gifBytes.AsSpan(pos + 1, 11).SequenceEqual("NETSCAPE2.0"u8);
                // Skip sub-blocks (first block + following sub-blocks until 0x00).
                while (pos < gifBytes.Length)
                {
                    var blockLen = gifBytes[pos++];
                    if (blockLen == 0) break;
                    pos = Math.Min(gifBytes.Length, pos + blockLen);
                }
                if (!isNetscape)
                    output.Write(gifBytes, start, pos - start);
                continue;
            }

            if (introducer == 0x2C)
            {
                if (pos + 9 > gifBytes.Length) break;
                var delayCs = frameIndex < delaysCentiseconds.Count
                    ? delaysCentiseconds[frameIndex]
                    : (ushort)10;
                var transparentBit = hasPendingGce ? (byte)(pendingPacked & 0x01) : (byte)0;
                var gcePacked = (byte)((2 << 2) | transparentBit); // disposal = 2 (restore to background)
                output.Write([
                    0x21, 0xF9, 0x04,
                    gcePacked,
                    (byte)(delayCs & 0xFF),
                    (byte)((delayCs >> 8) & 0xFF),
                    hasPendingGce ? pendingTransparentIndex : (byte)0,
                    0x00
                ]);
                hasPendingGce = false;
                pendingPacked = 0;
                pendingTransparentIndex = 0;
                frameIndex++;

                var imgPacked = gifBytes[pos + 8];
                output.WriteByte(0x2C);
                output.Write(gifBytes, pos, 9);
                pos += 9;

                if ((imgPacked & 0x80) != 0)
                {
                    var lctSize = 3 * (1 << ((imgPacked & 0x07) + 1));
                    if (pos + lctSize > gifBytes.Length) break;
                    output.Write(gifBytes, pos, lctSize);
                    pos += lctSize;
                }

                if (pos >= gifBytes.Length) break;
                // LZW minimum code size byte
                output.WriteByte(gifBytes[pos++]);
                // Image data sub-blocks
                while (pos < gifBytes.Length)
                {
                    var blockLen = gifBytes[pos++];
                    output.WriteByte(blockLen);
                    if (blockLen == 0) break;
                    var toCopy = Math.Min(blockLen, gifBytes.Length - pos);
                    output.Write(gifBytes, pos, toCopy);
                    pos += toCopy;
                }
                continue;
            }

            // Unknown trailing byte; stop cleanly.
            break;
        }

        if (output.Length == 0 || output.GetBuffer()[output.Length - 1] != 0x3B)
            output.WriteByte(0x3B);
        return output.ToArray();
    }
}
