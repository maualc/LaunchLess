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
/// Enforces frame-count, dimension, and memory bounds, decodes multi-frame animations off the UI thread
/// after an instant first-frame preview, caches recent decoded GIFs, and applies non-destructive
/// <see cref="AvatarCropMetadata"/> via <see cref="ImageBrush.SourceRect"/> without re-encoding.
/// </summary>
internal static class AvaloniaAnimatedGif
{
    public const int MaxFrames = 120;
    public const int DefaultMaxSize = 256;
    private const long MaxFileBytes = 16L * 1024 * 1024;
    private const long MaxDecodedBytes = 24L * 1024 * 1024;
    private const int MaxCachedAnimations = 6;

    private static readonly object CacheGate = new();
    private static readonly LinkedList<(string Key, AvaloniaGifAnimation Animation)> AnimationCache = new();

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

                    var wb = ToWriteableBitmap(raw, outW, outH);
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

    private static WriteableBitmap? TryDecodeFirstFrameOnly(string? path, int maxSize, out string? cacheKey)
    {
        cacheKey = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxFileBytes) return null;
            cacheKey = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{maxSize}";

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
            using var raw = new SKBitmap(decodeInfo);
            var status = codec.GetPixels(decodeInfo, raw.GetPixels(), new SKCodecOptions(0));
            if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                return null;

            return ToWriteableBitmap(raw, outW, outH);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Attaches a multi-frame GIF animation to <paramref name="target"/> when <paramref name="gifPath"/> has multiple frames.
    /// Serves immediately from cache or binds frame 0 synchronously (&lt;1 ms) while decoding remaining frames off the UI thread.
    /// Automatically pauses/stops when detached from the visual tree and respects non-destructive <paramref name="crop"/>.
    /// </summary>
    public static bool Attach(Shape target, string gifPath, int maxSize = DefaultMaxSize, AvatarCropMetadata? crop = null)
    {
        if (string.IsNullOrWhiteSpace(gifPath) || !File.Exists(gifPath)) return false;

        string? cacheKey = null;
        try
        {
            var info = new FileInfo(gifPath);
            if (info.Length is <= 0 or > MaxFileBytes) return false;
            cacheKey = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{maxSize}";
        }
        catch
        {
            return false;
        }

        if (TryGetCachedAnimation(cacheKey, out var cached) && cached is not null)
        {
            BindAnimation(target, cached, crop);
            return true;
        }

        var firstFrame = TryDecodeFirstFrameOnly(gifPath, maxSize, out var verifiedKey);
        if (firstFrame is null) return false;

        var brush = AvaloniaAvatarHelper.CreateCroppedBrush(firstFrame, crop);
        target.Fill = brush;

        if (AvaloniaAppearanceService.HighContrast)
            return true;

        var cts = new CancellationTokenSource();
        var detached = false;
        DispatcherTimer? timer = null;

        target.DetachedFromVisualTree += (_, _) =>
        {
            detached = true;
            try { cts.Cancel(); } catch { }
            timer?.Stop();
        };

        var keyForCache = verifiedKey ?? cacheKey;
        var token = cts.Token;
        _ = Task.Run(() =>
        {
            if (token.IsCancellationRequested) return;
            var full = Decode(gifPath, maxSize);
            if (full is null || token.IsCancellationRequested) return;

            StoreCachedAnimation(keyForCache, full);
            Dispatcher.UIThread.Post(() =>
            {
                if (detached || token.IsCancellationRequested || AvaloniaAppearanceService.HighContrast)
                    return;
                if (!ReferenceEquals(target.Fill, brush))
                    return;

                var frameIndex = 0;
                brush.Source = full.Frames[0].Bitmap;
                timer = new DispatcherTimer { Interval = full.Frames[0].Delay };
                timer.Tick += (_, _) =>
                {
                    if (detached || AvaloniaAppearanceService.HighContrast || !target.IsAttachedToVisualTree())
                    {
                        timer.Stop();
                        return;
                    }
                    frameIndex = (frameIndex + 1) % full.Frames.Count;
                    var next = full.Frames[frameIndex];
                    brush.Source = next.Bitmap;
                    timer.Interval = next.Delay;
                };

                target.AttachedToVisualTree += (_, _) =>
                {
                    detached = false;
                    if (!AvaloniaAppearanceService.HighContrast) timer?.Start();
                };
                if (target.IsAttachedToVisualTree())
                    timer.Start();
            }, DispatcherPriority.Background);
        }, token);

        return true;
    }

    private static void BindAnimation(Shape target, AvaloniaGifAnimation animation, AvatarCropMetadata? crop)
    {
        var brush = AvaloniaAvatarHelper.CreateCroppedBrush(animation.Frames[0].Bitmap, crop);
        target.Fill = brush;

        if (AvaloniaAppearanceService.HighContrast)
            return;

        var frameIndex = 0;
        var timer = new DispatcherTimer { Interval = animation.Frames[0].Delay };
        timer.Tick += (_, _) =>
        {
            if (AvaloniaAppearanceService.HighContrast || !target.IsAttachedToVisualTree())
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
    }

    private static bool TryGetCachedAnimation(string key, out AvaloniaGifAnimation? animation)
    {
        lock (CacheGate)
        {
            for (var node = AnimationCache.First; node is not null; node = node.Next)
            {
                if (string.Equals(node.Value.Key, key, StringComparison.Ordinal))
                {
                    AnimationCache.Remove(node);
                    AnimationCache.AddFirst(node);
                    animation = node.Value.Animation;
                    return true;
                }
            }
        }
        animation = null;
        return false;
    }

    private static void StoreCachedAnimation(string key, AvaloniaGifAnimation animation)
    {
        lock (CacheGate)
        {
            for (var node = AnimationCache.First; node is not null; node = node.Next)
            {
                if (string.Equals(node.Value.Key, key, StringComparison.Ordinal))
                {
                    AnimationCache.Remove(node);
                    break;
                }
            }
            AnimationCache.AddFirst((key, animation));
            while (AnimationCache.Count > MaxCachedAnimations)
                AnimationCache.RemoveLast();
        }
    }

    private static WriteableBitmap ToWriteableBitmap(SKBitmap source, int outW, int outH)
    {
        var wb = new WriteableBitmap(
            new PixelSize(outW, outH),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);
        using var fb = wb.Lock();
        if (outW == source.Width && outH == source.Height)
        {
            var srcStride = source.RowBytes;
            var dstStride = fb.RowBytes;
            var copyWidth = Math.Min(srcStride, dstStride);
            var srcPtr = source.GetPixels();
            unsafe
            {
                var srcBase = (byte*)srcPtr;
                var dstBase = (byte*)fb.Address;
                for (var y = 0; y < outH; y++)
                {
                    Buffer.MemoryCopy(srcBase + y * srcStride, dstBase + y * dstStride, dstStride, copyWidth);
                }
            }
            return wb;
        }

        var dstInfo = new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(dstInfo, fb.Address, fb.RowBytes);
        if (surface is not null)
        {
            surface.Canvas.Clear(SKColors.Transparent);
            using var img = SKImage.FromBitmap(source);
            surface.Canvas.DrawImage(
                img,
                new SKRect(0, 0, source.Width, source.Height),
                new SKRect(0, 0, outW, outH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        return wb;
    }
}
