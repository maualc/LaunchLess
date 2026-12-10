using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Avalonia/Skia adapter for <see cref="AdaptiveContrastCore"/>: decodes images off the UI thread at 160 px width,
/// measures BT.709 luminance across left/top/bottom Console text zones, caches results, and builds polarity-aware scrims.
/// </summary>
internal static class AvaloniaAdaptiveContrast
{
    private const int MaxCacheEntries = 128;
    private static readonly ConcurrentDictionary<(string Key, long Stamp, bool IsLight), AdaptiveContrastMeasurement> FileCache = new();

    public static void ClearCache() => FileCache.Clear();

    public static Task<AdaptiveContrastMeasurement> MeasureFileAsync(string? path, bool isLight, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult(AdaptiveContrastCore.DefaultMeasurement(isLight));

        string fullPath;
        long stamp;
        try
        {
            fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length is <= 0 or > 64L * 1024 * 1024)
                return Task.FromResult(AdaptiveContrastCore.DefaultMeasurement(isLight));
            stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Task.FromResult(AdaptiveContrastCore.DefaultMeasurement(isLight));
        }

        var key = (fullPath, stamp, isLight);
        if (FileCache.TryGetValue(key, out var cached))
            return Task.FromResult(cached);

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var result = MeasureStream(stream, isLight);
                if (FileCache.Count >= MaxCacheEntries) FileCache.Clear();
                FileCache[key] = result;
                return result;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return AdaptiveContrastCore.DefaultMeasurement(isLight);
            }
        }, ct);
    }

    public static Task<AdaptiveContrastMeasurement> MeasureWallpaperAsync(string wallpaperStyle, bool isLight, CancellationToken ct = default)
    {
        if (!ConsoleBackgroundCatalogCore.IsWallpaperStyle(wallpaperStyle))
            return Task.FromResult(AdaptiveContrastCore.DefaultMeasurement(isLight));

        var key = ("asset:" + wallpaperStyle, 1L, isLight);
        if (FileCache.TryGetValue(key, out var cached))
            return Task.FromResult(cached);

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var id = wallpaperStyle[ConsoleBackgroundCatalogCore.WallpaperPrefix.Length..];
                var uri = new Uri($"avares://LaunchLess.App.Avalonia/Assets/Wallpapers/{id}.jpg");
                using var stream = AssetLoader.Open(uri);
                var result = MeasureStream(stream, isLight);
                if (FileCache.Count >= MaxCacheEntries) FileCache.Clear();
                FileCache[key] = result;
                return result;
            }
            catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return AdaptiveContrastCore.DefaultMeasurement(isLight);
            }
        }, ct);
    }

    public static AdaptiveContrastMeasurement MeasureStream(Stream stream, bool isLight)
    {
        try
        {
            using var bitmap = WriteableBitmap.DecodeToWidth(stream, AdaptiveContrastCore.AnalysisWidth);
            return MeasureWriteableBitmap(bitmap, isLight);
        }
        catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return AdaptiveContrastCore.DefaultMeasurement(isLight);
        }
    }

    public static AdaptiveContrastMeasurement MeasureWriteableBitmap(WriteableBitmap bitmap, bool isLight)
    {
        using var frame = bitmap.Lock();
        var width = frame.Size.Width;
        var height = frame.Size.Height;
        var stride = frame.RowBytes;
        if (width <= 0 || height <= 0 || stride < width * 4)
            return AdaptiveContrastCore.DefaultMeasurement(isLight);

        var totalBytes = checked(stride * height);
        var buffer = new byte[totalBytes];
        Marshal.Copy(frame.Address, buffer, 0, totalBytes);

        if (frame.Format == PixelFormat.Rgba8888)
        {
            for (var y = 0; y < height; y++)
            {
                var row = y * stride;
                for (var x = 0; x < width; x++)
                {
                    var idx = row + x * 4;
                    (buffer[idx], buffer[idx + 2]) = (buffer[idx + 2], buffer[idx]);
                }
            }
        }
        else if (frame.Format != PixelFormat.Bgra8888)
        {
            return AdaptiveContrastCore.DefaultMeasurement(isLight);
        }

        return AdaptiveContrastCore.MeasureBgra32(buffer, width, height, stride, isLight);
    }

    public static IBrush CreateScrimBrush(bool isLight, Color? lightSurfaceColor = null)
    {
        var baseColor = isLight
            ? (lightSurfaceColor ?? Color.FromRgb(248, 248, 248))
            : Colors.Black;
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(228, baseColor.R, baseColor.G, baseColor.B), 0),
                new GradientStop(Color.FromArgb(148, baseColor.R, baseColor.G, baseColor.B), 0.48),
                new GradientStop(Color.FromArgb(46, baseColor.R, baseColor.G, baseColor.B), 1)
            ]
        };
    }
}
