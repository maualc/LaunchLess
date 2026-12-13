using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LaunchLess.Desktop.Services;
using SkiaSharp;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Cross-platform Avalonia backdrop renderer supporting theme-reactive generated motifs (6 styles),
/// classic ambient palettes, bundled wallpapers, and personal backgrounds ("Tus fondos") with bounded LRU caching
/// (capped at 1920 px without upscaling), cached procedural surface rasterization, and adaptive contrast scrim.
/// </summary>
internal sealed class AvaloniaConsoleBackdrop : Control
{
    private const int MaxCachedSurfaceWidth = 1920;
    private const int MaxCachedSurfaceHeight = 1080;

    private static readonly object CacheLock = new();
    private static readonly LinkedList<(string Key, Bitmap Image)> FullLru = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Image)>> FullIndex = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, Bitmap Image)> ThumbLru = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Image)>> ThumbIndex = new(StringComparer.OrdinalIgnoreCase);

    private ResolvedAppearancePalette _palette = AvaloniaAppearanceService.Current;
    private string _styleId = ConsoleBackgroundCatalogCore.ThemeDefaultStyle;
    private string? _customImagePath;
    private string _shading = "normal";
    private Bitmap? _loadedBitmap;
    private AdaptiveContrastMeasurement _contrast = AdaptiveContrastCore.DefaultMeasurement(false);
    private int _loadGeneration;

    // Cached resolved palette colors, scrim brush, and rasterized procedural backdrop surface
    // so 60fps animations above the backdrop only blit a single GPU texture instead of re-drawing
    // hundreds of vector primitives and gradients every frame.
    private ResolvedAppearancePalette? _cachedColorPalette;
    private Color _cachedCanvas;
    private Color _cachedSurface;
    private Color _cachedRaised;
    private Color _cachedLine;
    private Color _cachedAccent;
    private IBrush? _cachedScrimBrush;
    private RenderTargetBitmap? _cachedProceduralSurface;
    private string? _cachedProceduralKey;

    public string StyleId => _styleId;
    public string? CustomImagePath => _customImagePath;
    public string Shading => _shading;
    public AdaptiveContrastMeasurement LastContrastMeasurement => _contrast;
    internal bool HasCachedProceduralSurface => _cachedProceduralSurface is not null;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseProceduralSurface();
    }

    private void ReleaseProceduralSurface()
    {
        _cachedProceduralSurface?.Dispose();
        _cachedProceduralSurface = null;
        _cachedProceduralKey = null;
    }

    private void EnsurePaletteColorsCached()
    {
        if (ReferenceEquals(_cachedColorPalette, _palette) && _cachedScrimBrush is not null)
            return;

        _cachedColorPalette = _palette;
        _cachedCanvas = AvaloniaAppearanceService.ParseColor(_palette.Brushes["CanvasBrush"], "#101010");
        _cachedSurface = AvaloniaAppearanceService.ParseColor(_palette.Brushes["SurfaceBrush"], "#1D1D1D");
        _cachedRaised = AvaloniaAppearanceService.ParseColor(_palette.Brushes["RaisedBrush"], "#282828");
        _cachedLine = AvaloniaAppearanceService.ParseColor(_palette.Brushes["LineBrush"], "#454545");
        _cachedAccent = AvaloniaAppearanceService.ParseColor(_palette.Brushes["AccentBrush"], "#78B7FF");
        _cachedScrimBrush = AvaloniaAdaptiveContrast.CreateScrimBrush(_palette.IsLight, _cachedCanvas);
    }

    public static void ClearCaches()
    {
        lock (CacheLock)
        {
            foreach (var entry in FullLru) entry.Image.Dispose();
            foreach (var entry in ThumbLru) entry.Image.Dispose();
            FullLru.Clear();
            FullIndex.Clear();
            ThumbLru.Clear();
            ThumbIndex.Clear();
        }
    }

    public static int FullCacheCount
    {
        get { lock (CacheLock) return FullLru.Count; }
    }

    public async Task ConfigureAsync(
        ResolvedAppearancePalette palette,
        string? style,
        string? customImagePath,
        string? shading,
        CancellationToken ct = default)
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        _palette = palette;
        _styleId = ConsoleBackgroundCatalogCore.NormalizeStyle(style);
        _customImagePath = string.IsNullOrWhiteSpace(customImagePath) ? null : customImagePath;
        _shading = ConsoleBackgroundCatalogCore.NormalizeShading(shading);

        var resolvedStyle = ConsoleBackgroundCatalogCore.ResolveStyle(_styleId, palette.Backdrop);
        Bitmap? nextBitmap = null;
        AdaptiveContrastMeasurement nextContrast = AdaptiveContrastCore.DefaultMeasurement(palette.IsLight);

        if (_customImagePath is { } filePath && File.Exists(filePath))
        {
            nextBitmap = await LoadFullImageAsync(filePath, ct);
            nextContrast = await AvaloniaAdaptiveContrast.MeasureFileAsync(filePath, palette.IsLight, ct);
        }
        else if (ConsoleBackgroundCatalogCore.IsWallpaperStyle(resolvedStyle))
        {
            nextBitmap = await LoadWallpaperAsync(resolvedStyle, 1280, ct);
            nextContrast = await AvaloniaAdaptiveContrast.MeasureWallpaperAsync(resolvedStyle, palette.IsLight, ct);
        }

        if (generation != Volatile.Read(ref _loadGeneration) || ct.IsCancellationRequested) return;
        _loadedBitmap = nextBitmap;
        _contrast = nextContrast;
        if (_loadedBitmap is not null)
            ReleaseProceduralSurface();
        InvalidateVisual();
    }

    public void ConfigureSync(ResolvedAppearancePalette palette, string? style, string? customImagePath, string? shading)
    {
        Interlocked.Increment(ref _loadGeneration);
        _palette = palette;
        _styleId = ConsoleBackgroundCatalogCore.NormalizeStyle(style);
        _customImagePath = string.IsNullOrWhiteSpace(customImagePath) ? null : customImagePath;
        _shading = ConsoleBackgroundCatalogCore.NormalizeShading(shading);
        var resolvedStyle = ConsoleBackgroundCatalogCore.ResolveStyle(_styleId, palette.Backdrop);
        _loadedBitmap = _customImagePath is { } path && File.Exists(path)
            ? DecodeFileCached(path, PersonalBackgroundScannerCore.MaxFullDecodeWidth, FullLru, FullIndex, PersonalBackgroundScannerCore.MaxFullCacheEntries)
            : ConsoleBackgroundCatalogCore.IsWallpaperStyle(resolvedStyle)
                ? LoadWallpaperCached(resolvedStyle, 1280)
                : null;
        _contrast = AdaptiveContrastCore.DefaultMeasurement(palette.IsLight);
        if (_loadedBitmap is not null)
            ReleaseProceduralSurface();
        InvalidateVisual();
    }

    public static Task<Bitmap?> LoadFullImageAsync(string? path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<Bitmap?>(null);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return DecodeFileCached(path, PersonalBackgroundScannerCore.MaxFullDecodeWidth, FullLru, FullIndex, PersonalBackgroundScannerCore.MaxFullCacheEntries);
        }, ct);
    }

    public static Task<Bitmap?> LoadThumbnailAsync(string? path, int maxWidth = 240, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<Bitmap?>(null);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return DecodeFileCached(path, maxWidth, ThumbLru, ThumbIndex, PersonalBackgroundScannerCore.MaxThumbnailCacheEntries);
        }, ct);
    }

    public static Task<Bitmap?> LoadWallpaperAsync(string style, int maxWidth = 1280, CancellationToken ct = default)
    {
        if (!ConsoleBackgroundCatalogCore.IsWallpaperStyle(style)) return Task.FromResult<Bitmap?>(null);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return LoadWallpaperCached(style, maxWidth);
        }, ct);
    }

    private static Bitmap? LoadWallpaperCached(string style, int maxWidth)
    {
        var id = style[ConsoleBackgroundCatalogCore.WallpaperPrefix.Length..];
        var key = $"wallpaper:{id}:{maxWidth}";
        var isThumb = maxWidth <= 360;
        var lru = isThumb ? ThumbLru : FullLru;
        var index = isThumb ? ThumbIndex : FullIndex;
        var limit = isThumb ? PersonalBackgroundScannerCore.MaxThumbnailCacheEntries : PersonalBackgroundScannerCore.MaxFullCacheEntries;

        lock (CacheLock)
        {
            if (index.TryGetValue(key, out var existing))
            {
                lru.Remove(existing);
                lru.AddFirst(existing);
                return existing.Value.Image;
            }
        }

        try
        {
            var uri = new Uri($"avares://LaunchLess.App.Avalonia/Assets/Wallpapers/{id}.jpg");
            using var stream = AssetLoader.Open(uri);
            var decoded = maxWidth > 0 ? Bitmap.DecodeToWidth(stream, maxWidth) : new Bitmap(stream);
            return PutCache(key, decoded, lru, index, limit);
        }
        catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static Bitmap? DecodeFileCached(
        string path,
        int maxWidth,
        LinkedList<(string Key, Bitmap Image)> lru,
        Dictionary<string, LinkedListNode<(string Key, Bitmap Image)>> index,
        int limit)
    {
        string fullPath;
        long stamp;
        try
        {
            fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length is <= 0 or > 64L * 1024 * 1024) return null;
            stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var key = $"{fullPath}|{stamp}|{maxWidth}";
        lock (CacheLock)
        {
            if (index.TryGetValue(key, out var existing))
            {
                lru.Remove(existing);
                lru.AddFirst(existing);
                return existing.Value.Image;
            }
        }

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int sourceWidth = 0;
            using (var managed = new SKManagedStream(stream, disposeManagedStream: false))
            using (var codec = SKCodec.Create(managed))
            {
                if (codec is not null)
                    sourceWidth = codec.Info.Width;
            }
            stream.Position = 0;

            Bitmap decoded;
            if (maxWidth > 0 && sourceWidth > maxWidth)
            {
                decoded = Bitmap.DecodeToWidth(stream, maxWidth);
            }
            else if (sourceWidth > 0)
            {
                decoded = new Bitmap(stream);
            }
            else
            {
                // Fallback if SKCodec could not inspect the header: decode once and downscale only if oversized.
                var full = new Bitmap(stream);
                if (maxWidth > 0 && full.PixelSize.Width > maxWidth)
                {
                    full.Dispose();
                    stream.Position = 0;
                    decoded = Bitmap.DecodeToWidth(stream, maxWidth);
                }
                else
                {
                    decoded = full;
                }
            }
            return PutCache(key, decoded, lru, index, limit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static Bitmap PutCache(
        string key,
        Bitmap decoded,
        LinkedList<(string Key, Bitmap Image)> lru,
        Dictionary<string, LinkedListNode<(string Key, Bitmap Image)>> index,
        int limit)
    {
        lock (CacheLock)
        {
            if (index.TryGetValue(key, out var existing))
            {
                decoded.Dispose();
                lru.Remove(existing);
                lru.AddFirst(existing);
                return existing.Value.Image;
            }
            var node = new LinkedListNode<(string Key, Bitmap Image)>((key, decoded));
            lru.AddFirst(node);
            index[key] = node;
            while (lru.Count > limit)
            {
                var oldest = lru.Last!;
                lru.RemoveLast();
                index.Remove(oldest.Value.Key);
            }
            return decoded;
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        EnsurePaletteColorsCached();
        var resolvedStyle = ConsoleBackgroundCatalogCore.ResolveStyle(_styleId, _palette.Backdrop);
        var isLight = _palette.IsLight;

        if (_loadedBitmap is { } bitmap)
        {
            DrawCover(context, bitmap, bounds);
            var scrimOpacity = AdaptiveContrastCore.ApplyShading(_contrast.RecommendedScrimOpacity, _shading);
            if (scrimOpacity > 0.005 && _cachedScrimBrush is not null)
            {
                using (context.PushOpacity(scrimOpacity))
                    context.FillRectangle(_cachedScrimBrush, bounds);
            }
            return;
        }

        if (TryGetOrBuildProceduralSurface(bounds, resolvedStyle, isLight, out var cachedSurface))
        {
            context.DrawImage(cachedSurface, new Rect(cachedSurface.Size), bounds);
            return;
        }

        RenderProceduralDirect(context, bounds, resolvedStyle, isLight);
    }

    private bool TryGetOrBuildProceduralSurface(Rect bounds, string resolvedStyle, bool isLight, out RenderTargetBitmap surface)
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var pixelW = Math.Clamp((int)Math.Ceiling(bounds.Width * scale), 1, MaxCachedSurfaceWidth);
        var pixelH = Math.Clamp((int)Math.Ceiling(bounds.Height * scale), 1, MaxCachedSurfaceHeight);
        var key = $"{pixelW}x{pixelH}|{resolvedStyle}|{isLight}|{_cachedCanvas.ToUInt32():X8}|{_cachedSurface.ToUInt32():X8}|{_cachedRaised.ToUInt32():X8}|{_cachedLine.ToUInt32():X8}|{_cachedAccent.ToUInt32():X8}";

        if (_cachedProceduralSurface is not null && string.Equals(_cachedProceduralKey, key, StringComparison.Ordinal))
        {
            surface = _cachedProceduralSurface;
            return true;
        }

        try
        {
            var rtb = new RenderTargetBitmap(new PixelSize(pixelW, pixelH), new Vector(96, 96));
            using (var dc = rtb.CreateDrawingContext())
            {
                RenderProceduralDirect(dc, new Rect(0, 0, pixelW, pixelH), resolvedStyle, isLight);
            }
            ReleaseProceduralSurface();
            _cachedProceduralSurface = rtb;
            _cachedProceduralKey = key;
            surface = rtb;
            return true;
        }
        catch
        {
            surface = null!;
            return false;
        }
    }

    private void RenderProceduralDirect(DrawingContext context, Rect bounds, string resolvedStyle, bool isLight)
    {
        if (ConsoleBackgroundCatalogCore.IsGeneratedMotif(resolvedStyle))
        {
            DrawGeneratedMotif(context, bounds, resolvedStyle, _cachedCanvas, _cachedSurface, _cachedRaised, _cachedLine, _cachedAccent, isLight);
            return;
        }

        DrawAmbientFallback(context, bounds, resolvedStyle, _cachedCanvas, _cachedSurface, _cachedAccent);
    }

    private static void DrawCover(DrawingContext context, Bitmap bitmap, Rect target)
    {
        var srcSize = bitmap.Size;
        if (srcSize.Width <= 0 || srcSize.Height <= 0) return;
        var scale = Math.Max(target.Width / srcSize.Width, target.Height / srcSize.Height);
        var drawW = srcSize.Width * scale;
        var drawH = srcSize.Height * scale;
        var dest = new Rect(
            target.X + (target.Width - drawW) / 2.0,
            target.Y + (target.Height - drawH) / 2.0,
            drawW,
            drawH);
        using (context.PushClip(target))
            context.DrawImage(bitmap, new Rect(srcSize), dest);
    }

    private static void DrawGeneratedMotif(
        DrawingContext context,
        Rect bounds,
        string style,
        Color canvas,
        Color surface,
        Color raised,
        Color line,
        Color accent,
        bool isLight)
    {
        var baseBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(canvas, 0),
                new GradientStop(Mix(canvas, surface, 0.72), 0.55),
                new GradientStop(Mix(canvas, accent, isLight ? 0.14 : 0.18), 1)
            ]
        };
        context.FillRectangle(baseBrush, bounds);

        switch (style)
        {
            case ConsoleBackgroundCatalogCore.MotifDots:
            {
                var dotBrush = new SolidColorBrush(WithAlpha(Mix(line, accent, 0.4), (byte)(isLight ? 72 : 58)));
                var step = Math.Max(22, bounds.Width / 28.0);
                for (var y = step * 0.5; y < bounds.Height; y += step)
                {
                    for (var x = step * 0.5; x < bounds.Width; x += step)
                        context.DrawEllipse(dotBrush, null, new Point(x, y), 1.8, 1.8);
                }
                break;
            }
            case ConsoleBackgroundCatalogCore.MotifGrid:
            {
                var pen = new Pen(new SolidColorBrush(WithAlpha(Mix(line, accent, 0.3), (byte)(isLight ? 56 : 42))), 1);
                var step = Math.Max(28, bounds.Width / 20.0);
                for (var x = step; x < bounds.Width; x += step)
                    context.DrawLine(pen, new Point(x, 0), new Point(x, bounds.Height));
                for (var y = step; y < bounds.Height; y += step)
                    context.DrawLine(pen, new Point(0, y), new Point(bounds.Width, y));
                break;
            }
            case ConsoleBackgroundCatalogCore.MotifDiagonals:
            {
                var pen = new Pen(new SolidColorBrush(WithAlpha(Mix(raised, accent, 0.45), (byte)(isLight ? 58 : 48))), 1.5);
                var step = Math.Max(26, bounds.Width / 22.0);
                for (var offset = -bounds.Height; offset < bounds.Width + bounds.Height; offset += step)
                    context.DrawLine(pen, new Point(offset, bounds.Height), new Point(offset + bounds.Height * 0.85, 0));
                break;
            }
            case ConsoleBackgroundCatalogCore.MotifWaves:
            {
                for (var i = 0; i < 4; i++)
                {
                    var yBase = bounds.Height * (0.38 + i * 0.14);
                    var amp = bounds.Height * (0.045 + i * 0.012);
                    var geometry = new StreamGeometry();
                    using (var ctx = geometry.Open())
                    {
                        ctx.BeginFigure(new Point(0, yBase), true);
                        for (var s = 1; s <= 24; s++)
                        {
                            var t = s / 24.0;
                            var x = bounds.Width * t;
                            var y = yBase + Math.Sin(t * Math.PI * 2.2 + i * 1.1) * amp;
                            ctx.LineTo(new Point(x, y));
                        }
                        ctx.LineTo(new Point(bounds.Width, bounds.Height));
                        ctx.LineTo(new Point(0, bounds.Height));
                        ctx.EndFigure(true);
                    }
                    var fill = new SolidColorBrush(WithAlpha(Mix(raised, accent, 0.18 + i * 0.12), (byte)(isLight ? 36 : 30)));
                    context.DrawGeometry(fill, null, geometry);
                }
                break;
            }
            case ConsoleBackgroundCatalogCore.MotifGlow:
            {
                var glowA = new RadialGradientBrush
                {
                    Center = new RelativePoint(0.78, 0.24, RelativeUnit.Relative),
                    GradientOrigin = new RelativePoint(0.78, 0.24, RelativeUnit.Relative),
                    RadiusX = new RelativeScalar(0.55, RelativeUnit.Relative),
                    RadiusY = new RelativeScalar(0.55, RelativeUnit.Relative),
                    GradientStops =
                    [
                        new GradientStop(WithAlpha(accent, (byte)(isLight ? 92 : 108)), 0),
                        new GradientStop(WithAlpha(accent, 0), 1)
                    ]
                };
                context.FillRectangle(glowA, bounds);
                var glowB = new RadialGradientBrush
                {
                    Center = new RelativePoint(0.18, 0.82, RelativeUnit.Relative),
                    GradientOrigin = new RelativePoint(0.18, 0.82, RelativeUnit.Relative),
                    RadiusX = new RelativeScalar(0.45, RelativeUnit.Relative),
                    RadiusY = new RelativeScalar(0.45, RelativeUnit.Relative),
                    GradientStops =
                    [
                        new GradientStop(WithAlpha(Mix(surface, accent, 0.55), (byte)(isLight ? 72 : 84)), 0),
                        new GradientStop(WithAlpha(surface, 0), 1)
                    ]
                };
                context.FillRectangle(glowB, bounds);
                break;
            }
            default: // MotifGradient
            {
                var highlight = new RadialGradientBrush
                {
                    Center = new RelativePoint(0.85, 0.15, RelativeUnit.Relative),
                    GradientOrigin = new RelativePoint(0.85, 0.15, RelativeUnit.Relative),
                    RadiusX = new RelativeScalar(0.65, RelativeUnit.Relative),
                    RadiusY = new RelativeScalar(0.65, RelativeUnit.Relative),
                    GradientStops =
                    [
                        new GradientStop(WithAlpha(accent, (byte)(isLight ? 64 : 76)), 0),
                        new GradientStop(WithAlpha(accent, 0), 1)
                    ]
                };
                context.FillRectangle(highlight, bounds);
                break;
            }
        }
    }

    private static void DrawAmbientFallback(DrawingContext context, Rect bounds, string style, Color canvas, Color surface, Color accent)
    {
        var (top, mid, bot, starTint) = style switch
        {
            "blue-waves" => (Color.Parse("#125E95"), Color.Parse("#092F68"), Color.Parse("#020C2C"), Color.Parse("#6DC7FF")),
            "pink-waves" => (Color.Parse("#5B194B"), Color.Parse("#33113D"), Color.Parse("#0D0716"), Color.Parse("#FF85D3")),
            "red-waves" => (Color.Parse("#561D26"), Color.Parse("#320F18"), Color.Parse("#10070D"), Color.Parse("#FF747C")),
            "black-waves" => (Color.Parse("#121315"), Color.Parse("#070809"), Color.Parse("#020304"), Color.Parse("#D2D7E0")),
            _ => (Color.Parse("#090909"), Color.Parse("#040404"), Color.Parse("#000000"), Color.Parse("#F2F2F2"))
        };
        var grad = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.2, 1, RelativeUnit.Relative),
            GradientStops = [new GradientStop(top, 0), new GradientStop(mid, 0.55), new GradientStop(bot, 1)]
        };
        context.FillRectangle(grad, bounds);
        var rng = new Random(style.GetHashCode(StringComparison.Ordinal));
        var brush = new SolidColorBrush(WithAlpha(starTint, 150));
        for (var i = 0; i < 42; i++)
        {
            var x = rng.NextDouble() * bounds.Width;
            var y = rng.NextDouble() * bounds.Height;
            var r = 0.8 + rng.NextDouble() * 1.4;
            context.DrawEllipse(brush, null, new Point(x, y), r, r);
        }
        _ = (canvas, surface, accent);
    }

    private static Color Mix(Color a, Color b, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
}
