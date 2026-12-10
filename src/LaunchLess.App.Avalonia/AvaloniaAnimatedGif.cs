using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using SkiaSharp;

namespace LaunchLess.App.Avalonia;

internal sealed record AvaloniaGifFrame(WriteableBitmap Bitmap, TimeSpan Delay);

internal sealed class AvaloniaGifAnimation : IDisposable
{
    public IReadOnlyList<AvaloniaGifFrame> Frames { get; }
    public AvaloniaGifAnimation(IReadOnlyList<AvaloniaGifFrame> frames) => Frames = frames;
    public void Dispose()
    {
        foreach (var frame in Frames) frame.Bitmap.Dispose();
    }
}

/// <summary>
/// Cross-platform Skia-backed multi-frame GIF decoder and animation controller for Avalonia avatars.
/// Enforces frame-count, dimension, and memory bounds and applies non-destructive <see cref="AvatarCropMetadata"/>
/// via <see cref="ImageBrush.SourceRect"/> without re-encoding the source GIF.
/// </summary>
internal static class AvaloniaAnimatedGif
{
    public const int MaxFrames = 120;
    public const int DefaultMaxSize = 256;
    private const long MaxFileBytes = 16L * 1024 * 1024;
    private const long MaxDecodedBytes = 24L * 1024 * 1024;

    public static AvaloniaGifAnimation? Decode(string? path, int maxSize = DefaultMaxSize)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxFileBytes) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var data = SKData.Create(stream);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.FrameCount <= 1) return null;

            var srcWidth = codec.Info.Width;
            var srcHeight = codec.Info.Height;
            if (srcWidth <= 0 || srcHeight <= 0) return null;

            var scale = maxSize > 0 && Math.Max(srcWidth, srcHeight) > maxSize
                ? maxSize / (double)Math.Max(srcWidth, srcHeight)
                : 1.0;
            var outW = Math.Max(1, (int)Math.Round(srcWidth * scale));
            var outH = Math.Max(1, (int)Math.Round(srcHeight * scale));

            var decodeInfo = new SKImageInfo(srcWidth, srcHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            var frameCount = Math.Min(codec.FrameCount, MaxFrames);
            var frames = new List<AvaloniaGifFrame>(frameCount);
            var rawCache = new List<SKBitmap>(frameCount);
            long totalBytes = 0;

            try
            {
                for (var i = 0; i < frameCount; i++)
                {
                    var frameInfo = codec.FrameInfo[i];
                    var raw = new SKBitmap(decodeInfo);
                    var prior = frameInfo.RequiredFrame;
                    if (prior >= 0 && prior < rawCache.Count)
                    {
                        using var canvas = new SKCanvas(raw);
                        canvas.DrawBitmap(rawCache[prior], 0, 0);
                    }

                    var options = new SKCodecOptions(i, prior >= 0 && prior < rawCache.Count ? prior : -1);
                    var status = codec.GetPixels(decodeInfo, raw.GetPixels(), options);
                    if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    {
                        raw.Dispose();
                        break;
                    }
                    rawCache.Add(raw);

                    var frameBytes = (long)outW * outH * 4;
                    if (totalBytes + frameBytes > MaxDecodedBytes && frames.Count >= 2)
                        break;
                    totalBytes += frameBytes;

                    SKBitmap? resized = null;
                    var source = raw;
                    if (outW != srcWidth || outH != srcHeight)
                    {
                        resized = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
                        using var canvas = new SKCanvas(resized);
                        canvas.DrawBitmap(raw, new SKRect(0, 0, outW, outH));
                        source = resized;
                    }

                    var wb = ToWriteableBitmap(source);
                    resized?.Dispose();

                    var ms = frameInfo.Duration <= 0 ? 100 : Math.Clamp(frameInfo.Duration, 20, 10_000);
                    frames.Add(new AvaloniaGifFrame(wb, TimeSpan.FromMilliseconds(ms)));
                }
            }
            finally
            {
                foreach (var bmp in rawCache) bmp.Dispose();
            }

            if (frames.Count <= 1)
            {
                foreach (var f in frames) f.Bitmap.Dispose();
                return null;
            }
            return new AvaloniaGifAnimation(frames);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Attaches a multi-frame GIF animation to <paramref name="target"/> when <paramref name="gifPath"/> has multiple frames.
    /// Automatically pauses/stops when detached from the visual tree and respects non-destructive <paramref name="crop"/>.
    /// </summary>
    public static bool Attach(Shape target, string gifPath, int maxSize = DefaultMaxSize, AvatarCropMetadata? crop = null)
    {
        var animation = Decode(gifPath, maxSize);
        if (animation is null) return false;

        var brush = AvaloniaAvatarHelper.CreateCroppedBrush(animation.Frames[0].Bitmap, crop);
        target.Fill = brush;

        if (AvaloniaAppearanceService.HighContrast)
            return true;

        var frameIndex = 0;
        var timer = new DispatcherTimer { Interval = animation.Frames[0].Delay };
        timer.Tick += (_, _) =>
        {
            if (AvaloniaAppearanceService.HighContrast)
            {
                timer.Stop();
                return;
            }
            frameIndex = (frameIndex + 1) % animation.Frames.Count;
            var next = animation.Frames[frameIndex];
            brush.Source = next.Bitmap;
            timer.Interval = next.Delay;
        };

        target.AttachedToVisualTree += (_, _) =>
        {
            if (!AvaloniaAppearanceService.HighContrast) timer.Start();
        };
        target.DetachedFromVisualTree += (_, _) => timer.Stop();
        if (target.IsAttachedToVisualTree())
            timer.Start();

        return true;
    }

    private static WriteableBitmap ToWriteableBitmap(SKBitmap source)
    {
        var wb = new WriteableBitmap(
            new PixelSize(source.Width, source.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);
        using var fb = wb.Lock();
        var srcStride = source.RowBytes;
        var dstStride = fb.RowBytes;
        var copyWidth = Math.Min(srcStride, dstStride);
        var row = new byte[copyWidth];
        var srcPtr = source.GetPixels();
        for (var y = 0; y < source.Height; y++)
        {
            Marshal.Copy(srcPtr + y * srcStride, row, 0, copyWidth);
            Marshal.Copy(row, 0, fb.Address + y * dstStride, copyWidth);
        }
        return wb;
    }
}
