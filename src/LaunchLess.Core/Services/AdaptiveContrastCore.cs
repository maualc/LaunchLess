namespace LaunchLess.Desktop.Services;

/// <summary>Result of analysing a background image's luminance in the zones where Console renders text.</summary>
public sealed record AdaptiveContrastMeasurement(
    double RecommendedScrimOpacity,
    double LeftExposure,
    double TopExposure,
    double BottomExposure,
    bool IsLightTheme);

/// <summary>
/// Cross-platform luminance and scrim opacity analysis shared by Windows (WPF) and Linux (Avalonia).
/// Analyses downscaled BGRA32 pixel buffers across left, top, and bottom text zones using BT.709 luminance
/// and 85th/15th percentiles with polarity inversion for light themes.
/// </summary>
public static class AdaptiveContrastCore
{
    public const double MinScrimOpacity = 0.42;
    public const double MaxScrimOpacity = 0.88;
    public const double DefaultScrimOpacity = 0.68;
    public const int AnalysisWidth = 160;

    /// <summary>Translates the user's shading preference into a multiplier of the adaptive scrim the image needs.</summary>
    public static double ShadingPercentage(string? shading) => shading switch
    {
        "none" => 0.0,
        "soft" => 0.65,
        "strong" => 1.25,
        _ => 1.0
    };

    /// <summary>Applies the user's shading percentage to the adaptive scrim opacity recommended for an image.</summary>
    public static double ApplyShading(double recommendedOpacity, string? shading, double screenScale = 1.0)
    {
        var multiplier = ShadingPercentage(shading);
        if (multiplier <= 0) return 0;
        return Math.Clamp(recommendedOpacity * multiplier * screenScale, 0, 0.96);
    }

    public static AdaptiveContrastMeasurement DefaultMeasurement(bool isLight) =>
        new(DefaultScrimOpacity, 0.5, 0.5, 0.5, isLight);

    /// <summary>Analyses raw BGRA32 pixels across the three Console text regions.</summary>
    public static AdaptiveContrastMeasurement MeasureBgra32(ReadOnlySpan<byte> pixels, int width, int height, int stride, bool isLight)
    {
        if (width <= 0 || height <= 0 || stride < width * 4 || pixels.Length < stride * height)
            return DefaultMeasurement(isLight);

        var left = MeasureRegion(pixels, width, height, stride, 0.0, 0.52, 0.18, 0.86, isLight);
        var top = MeasureRegion(pixels, width, height, stride, 0.0, 1.0, 0.0, 0.18, isLight);
        var bottom = MeasureRegion(pixels, width, height, stride, 0.0, 1.0, 0.82, 1.0, isLight);

        var weighted = left * 0.50 + top * 0.25 + bottom * 0.25;
        var opacity = MinScrimOpacity + (MaxScrimOpacity - MinScrimOpacity) * Math.Clamp(weighted, 0.0, 1.0);
        return new AdaptiveContrastMeasurement(opacity, left, top, bottom, isLight);
    }

    private static double MeasureRegion(ReadOnlySpan<byte> pixels, int width, int height, int stride,
        double xStartFrac, double xEndFrac, double yStartFrac, double yEndFrac, bool isLight)
    {
        var x0 = Math.Clamp((int)Math.Floor(width * xStartFrac), 0, width - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(width * xEndFrac), x0 + 1, width);
        var y0 = Math.Clamp((int)Math.Floor(height * yStartFrac), 0, height - 1);
        var y1 = Math.Clamp((int)Math.Ceiling(height * yEndFrac), y0 + 1, height);

        Span<int> histogram = stackalloc int[256];
        double sum = 0;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * stride;
            for (var x = x0; x < x1; x++)
            {
                var offset = row + x * 4;
                var b = pixels[offset];
                var g = pixels[offset + 1];
                var r = pixels[offset + 2];
                var luma = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
                var bin = Math.Clamp((int)Math.Round(luma * 255.0), 0, 255);
                histogram[bin]++;
                sum += luma;
                count++;
            }
        }
        if (count == 0) return 0.5;

        var mean = sum / count;
        if (!isLight)
        {
            var p85 = Percentile(histogram, count, 0.85);
            return Math.Clamp(mean * 0.55 + p85 * 0.45, 0.0, 1.0);
        }
        else
        {
            var p15 = Percentile(histogram, count, 0.15);
            return Math.Clamp((1.0 - mean) * 0.55 + (1.0 - p15) * 0.45, 0.0, 1.0);
        }
    }

    private static double Percentile(ReadOnlySpan<int> histogram, int total, double fraction)
    {
        var target = (int)Math.Ceiling(total * fraction);
        var cumulative = 0;
        for (var i = 0; i < histogram.Length; i++)
        {
            cumulative += histogram[i];
            if (cumulative >= target)
                return i / 255.0;
        }
        return 1.0;
    }
}
