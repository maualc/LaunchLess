using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Services;

/// <summary>
/// Measures background images and game artwork in the three text zones of Console (left info area, top navigation bar,
/// and bottom hints bar) off the UI thread, accounting for bright/dark detail percentiles so text stays readable without
/// over-darkening already dark artwork. Adapts direction for light themes (lightening veil instead of darkening).
/// </summary>
internal static class AdaptiveContrastService
{
    public const double MinScrimOpacity = AdaptiveContrastCore.MinScrimOpacity;
    public const double MaxScrimOpacity = AdaptiveContrastCore.MaxScrimOpacity;
    public const double DefaultScrimOpacity = AdaptiveContrastCore.DefaultScrimOpacity;
    private const int AnalysisWidth = AdaptiveContrastCore.AnalysisWidth;
    private const int MaxCacheEntries = 128;

    private static readonly ConcurrentDictionary<(string Path, long Stamp, bool IsLight), AdaptiveContrastMeasurement> FileCache = new();
    private static readonly ConditionalWeakTable<BitmapSource, ConcurrentDictionary<bool, AdaptiveContrastMeasurement>> BitmapCache = new();

    /// <summary>Translates the user's shading preference into a multiplier of the adaptive scrim the image needs.</summary>
    public static double ShadingPercentage(string? shading) => AdaptiveContrastCore.ShadingPercentage(shading);

    /// <summary>Applies the user's shading percentage to the adaptive scrim opacity recommended for an image.</summary>
    public static double ApplyShading(double recommendedOpacity, string? shading, double screenScale = 1.0) =>
        AdaptiveContrastCore.ApplyShading(recommendedOpacity, shading, screenScale);

    public static void ClearCache() => FileCache.Clear();

    /// <summary>Tries to read a cached measurement for <paramref name="bitmap"/> without blocking the UI thread.</summary>
    public static bool TryGetCached(BitmapSource? bitmap, bool isLight, out AdaptiveContrastMeasurement measurement)
    {
        if (bitmap is not null && BitmapCache.TryGetValue(bitmap, out var byMode) && byMode.TryGetValue(isLight, out var found))
        {
            measurement = found;
            return true;
        }
        measurement = default!;
        return false;
    }

    /// <summary>Measures an image file off the UI thread and caches the result by path, stamp, and theme polarity.</summary>
    public static Task<AdaptiveContrastMeasurement> MeasureFileAsync(string? path, bool isLight, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult(DefaultMeasurement(isLight));

        string fullPath;
        long stamp;
        try
        {
            fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length <= 0)
                return Task.FromResult(DefaultMeasurement(isLight));
            stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Task.FromResult(DefaultMeasurement(isLight));
        }

        var key = (fullPath, stamp, isLight);
        if (FileCache.TryGetValue(key, out var cached))
            return Task.FromResult(cached);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = MeasureFileCore(fullPath, isLight);
            if (FileCache.Count >= MaxCacheEntries) FileCache.Clear();
            FileCache[key] = result;
            return result;
        }, cancellationToken);
    }

    /// <summary>Measures a frozen <see cref="BitmapSource"/> off the UI thread and caches it weakly by bitmap instance.</summary>
    public static Task<AdaptiveContrastMeasurement> MeasureBitmapAsync(BitmapSource? bitmap, bool isLight, CancellationToken cancellationToken = default)
    {
        if (bitmap is null)
            return Task.FromResult(DefaultMeasurement(isLight));

        if (TryGetCached(bitmap, isLight, out var cached))
            return Task.FromResult(cached);

        if (!bitmap.IsFrozen)
            return Task.FromResult(MeasureBitmap(bitmap, isLight));

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return MeasureBitmap(bitmap, isLight);
        }, cancellationToken);
    }

    /// <summary>Synchronously analyses a <see cref="BitmapSource"/> (safe off the UI thread when frozen).</summary>
    public static AdaptiveContrastMeasurement MeasureBitmap(BitmapSource bitmap, bool isLight)
    {
        if (TryGetCached(bitmap, isLight, out var cached))
            return cached;

        try
        {
            var source = bitmap;
            if (source.PixelWidth > AnalysisWidth && source.PixelWidth > 0 && source.PixelHeight > 0)
            {
                var scale = AnalysisWidth / (double)source.PixelWidth;
                var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                scaled.Freeze();
                source = scaled;
            }
            var converted = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var width = converted.PixelWidth;
            var height = converted.PixelHeight;
            if (width <= 0 || height <= 0)
                return DefaultMeasurement(isLight);

            var stride = checked(width * 4);
            var pixels = new byte[checked(stride * height)];
            converted.CopyPixels(pixels, stride, 0);
            var measurement = MeasureBgra32(pixels, width, height, stride, isLight);
            var byMode = BitmapCache.GetOrCreateValue(bitmap);
            byMode[isLight] = measurement;
            return measurement;
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or ArgumentException or OutOfMemoryException)
        {
            return DefaultMeasurement(isLight);
        }
    }

    /// <summary>Analyses raw BGRA32 pixels across the three Console text regions.</summary>
    public static AdaptiveContrastMeasurement MeasureBgra32(ReadOnlySpan<byte> pixels, int width, int height, int stride, bool isLight) =>
        AdaptiveContrastCore.MeasureBgra32(pixels, width, height, stride, isLight);

    /// <summary>Creates the directional contrast scrim brush: darkening on dark themes, lightening on light themes.</summary>
    public static Brush CreateScrimBrush(bool isLight, Color? lightSurfaceColor = null)
    {
        var baseColor = isLight
            ? (lightSurfaceColor ?? Color.FromRgb(248, 248, 248))
            : Colors.Black;
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromArgb(228, baseColor.R, baseColor.G, baseColor.B), 0),
                new(Color.FromArgb(148, baseColor.R, baseColor.G, baseColor.B), 0.48),
                new(Color.FromArgb(46, baseColor.R, baseColor.G, baseColor.B), 1)
            },
            new Point(0, 1),
            new Point(1, 0));
        brush.Freeze();
        return brush;
    }

    private static AdaptiveContrastMeasurement MeasureFileCore(string path, bool isLight)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 64L * 1024 * 1024)
                return DefaultMeasurement(isLight);

            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            using var memory = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame is null) return DefaultMeasurement(isLight);
            if (frame.CanFreeze && !frame.IsFrozen) frame.Freeze();
            return MeasureBitmap(frame, isLight);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException)
        {
            return DefaultMeasurement(isLight);
        }
    }

    private static AdaptiveContrastMeasurement DefaultMeasurement(bool isLight) =>
        AdaptiveContrastCore.DefaultMeasurement(isLight);
}
