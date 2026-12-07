using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Presentation;

/// <summary>Native, resolution-independent versions of the approved 48-second backgrounds.</summary>
internal sealed class ConsoleAmbientBackground : FrameworkElement, IDisposable
{
    public const string PreferenceKey = "controller.background";
    public const string DefaultStyle = "black-stars";
    /// <summary>The background the colour theme proposes (<see cref="ThemeStyleResourceKey"/>); it follows the theme when it changes.</summary>
    public const string ThemeDefaultStyle = "theme-default";
    public const string ThemeStyleResourceKey = "ConsoleThemeBackdropStyle";
    private const double Duration = 48;
    private const double Tau = Math.PI * 2;
    private readonly Stopwatch _clock = new();
    private readonly DrawingVisual _frame = new();
    private bool _renderingSubscribed;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private static readonly TimeSpan MinimumFrameInterval = TimeSpan.FromSeconds(1d / 30);
    private const int RibbonSegments = 48;
    private readonly Particle[] _waveParticles = CreateParticles(146, 76139, false);
    private readonly Particle[] _stars = CreateParticles(238, 95231, true);
    private static readonly WavePalette BlackWaves = new(
        Linear("#121315", "#070809", "#020304"), Glow(Color.FromRgb(215, 218, 222)),
        Ribbon(Color.FromArgb(6, 160, 165, 174), Color.FromArgb(19, 175, 181, 190), Color.FromArgb(9, 94, 102, 115), Color.FromArgb(0, 120, 128, 140)),
        Pen(Color.FromArgb(19, 205, 211, 222), 1), Pen(Color.FromArgb(11, 205, 211, 222), .7), Solid(Color.FromRgb(210, 215, 224)),
        Colors.White, .15, 112, 1, false);
    private static readonly WavePalette BlueWaves = new(
        Linear("#125E95", "#092F68", "#020C2C"), Glow(Color.FromRgb(109, 199, 255)),
        Ribbon(Color.FromArgb(18, 80, 183, 255), Color.FromArgb(43, 100, 205, 255), Color.FromArgb(23, 37, 115, 239), Color.FromArgb(0, 44, 95, 219)),
        Pen(Color.FromArgb(69, 117, 218, 255), 1.1), Pen(Color.FromArgb(33, 117, 218, 255), 1.1), Solid(Color.FromRgb(109, 199, 255)),
        Color.FromRgb(148, 222, 255), .24, 117, .35, true);
    private static readonly WavePalette PinkWaves = new(
        Linear("#5B194B", "#33113D", "#0D0716"), Glow(Color.FromRgb(255, 133, 211)),
        Ribbon(Color.FromArgb(20, 255, 93, 184), Color.FromArgb(49, 255, 132, 209), Color.FromArgb(27, 222, 57, 169), Color.FromArgb(0, 152, 31, 112)),
        Pen(Color.FromArgb(73, 255, 174, 226), 1.1), Pen(Color.FromArgb(38, 255, 139, 213), 1.1), Solid(Color.FromRgb(255, 191, 231)),
        Color.FromRgb(255, 205, 239), .24, 117, .35, true);
    private static readonly WavePalette RedWaves = new(
        Linear("#561D26", "#320F18", "#10070D"), Glow(Color.FromRgb(255, 116, 124)),
        Ribbon(Color.FromArgb(21, 255, 73, 83), Color.FromArgb(50, 255, 112, 119), Color.FromArgb(28, 224, 44, 65), Color.FromArgb(0, 156, 18, 37)),
        Pen(Color.FromArgb(76, 255, 161, 163), 1.1), Pen(Color.FromArgb(40, 255, 116, 124), 1.1), Solid(Color.FromRgb(255, 184, 187)),
        Color.FromRgb(255, 202, 203), .24, 117, .35, true);
    private readonly Brush _starBase = Linear("#090909", "#030303", "#000000");
    private readonly Brush _whiteGlow = Glow(Colors.White);
    private readonly Pen _sparklePen = Pen(Colors.White, .65);
    private readonly Brush _whiteDot = Solid(Color.FromRgb(242, 242, 242));
    private readonly Brush _vignette = Vignette();
    private bool _playbackEnabled, _disposed;
    private Window? _hostWindow;
    private string _styleId = DefaultStyle;
    private string _drawStyle = DefaultStyle;
    private double _particleDensity = 1;
    private readonly Point[] _ribbonUpper = new Point[RibbonSegments + 1];
    private readonly Point[] _ribbonLower = new Point[RibbonSegments + 1];
    private BitmapSource? _starBackdrop;
    private static BitmapSource[]? _starDots, _starHalos, _starFlares;
    private readonly Dictionary<string, BitmapSource> _waveBackdrops = new(StringComparer.Ordinal);
    private BitmapSource? _waveVignette;

    public bool PauseWhenWindowInactive { get; set; } = true;
    internal bool IsAnimatingForTesting => _renderingSubscribed;

    public string StyleId
    {
        get => _styleId;
        set { var style = NormalizeStyle(value); if (_styleId == style) return; _styleId = style; UpdatePlayback(); }
    }

    public double ParticleDensity
    {
        get => _particleDensity;
        set { var normalized = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1; if (Math.Abs(_particleDensity - normalized) < .001) return; _particleDensity = normalized; InvalidateVisual(); }
    }

    public static string NormalizeStyle(string? value) => value is "black-waves" or "blue-waves" or "pink-waves" or "red-waves" or "black-stars" or ThemeDefaultStyle
        || ConsoleThemeBackdrop.IsGeneratedStyle(value)
        || ConsoleWallpapers.IsWallpaperStyle(value) ? value! : DefaultStyle;

    /// <summary>The style actually drawn: the theme's own background for <see cref="ThemeDefaultStyle"/>, else the style itself.</summary>
    public static string ResolveStyle(string? style, string? themeStyle) => NormalizeStyle(style) is var normalized && normalized == ThemeDefaultStyle
        ? NormalizeStyle(themeStyle) is var proposed && proposed != ThemeDefaultStyle ? proposed : DefaultStyle
        : normalized;

    /// <summary>Redraws theme-linked styles and adjusts animation playback after the window palette changes.</summary>
    public void RefreshTheme() => UpdatePlayback();

    public ConsoleAmbientBackground()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        AddVisualChild(_frame);
        IsVisibleChanged += (_, _) => UpdatePlayback();
        Loaded += (_, _) => { AttachHostWindow(); UpdatePlayback(); };
        Unloaded += (_, _) => { DetachHostWindow(); StopPlayback(); };
    }

    public void SetPlaybackEnabled(bool enabled)
    {
        if (_playbackEnabled == enabled) return;
        _playbackEnabled = enabled;
        UpdatePlayback();
    }

    private void AttachHostWindow()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(_hostWindow, window)) return;
        DetachHostWindow();
        if (window is null) return;
        _hostWindow = window;
        window.Activated += HostWindow_ActivityChanged;
        window.Deactivated += HostWindow_ActivityChanged;
        window.StateChanged += HostWindow_ActivityChanged;
        window.IsVisibleChanged += HostWindow_VisibilityChanged;
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is not { } window) return;
        window.Activated -= HostWindow_ActivityChanged;
        window.Deactivated -= HostWindow_ActivityChanged;
        window.StateChanged -= HostWindow_ActivityChanged;
        window.IsVisibleChanged -= HostWindow_VisibilityChanged;
        _hostWindow = null;
    }

    private void HostWindow_ActivityChanged(object? sender, EventArgs e) => UpdatePlayback();
    private void HostWindow_VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdatePlayback();

    private bool IsHostWindowDrawable()
    {
        var window = _hostWindow ?? Window.GetWindow(this);
        if (window is null) return true;
        if (!window.IsVisible || window.WindowState == WindowState.Minimized) return false;
        return !PauseWhenWindowInactive || window.IsActive;
    }

    private void UpdatePlayback()
    {
        if (_disposed) return;
        // a picture or generated theme backdrop does not move, so it is drawn once
        var resolved = ResolveStyle(_styleId, TryFindResource(ThemeStyleResourceKey) as string);
        var isStatic = ConsoleWallpapers.IsWallpaperStyle(resolved) || ConsoleThemeBackdrop.IsGeneratedStyle(resolved);
        if (_playbackEnabled && IsVisible && IsLoaded && IsHostWindowDrawable() && !isStatic)
        {
            _clock.Start();
            if (!_renderingSubscribed)
            {
                _lastRenderingTime = TimeSpan.MinValue;
                CompositionTarget.Rendering += RenderAnimationFrame;
                _renderingSubscribed = true;
            }
        }
        else StopPlayback();
        InvalidateVisual();
    }

    private void StopPlayback()
    {
        if (_renderingSubscribed) CompositionTarget.Rendering -= RenderAnimationFrame;
        _renderingSubscribed = false;
        _clock.Stop();
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _frame : throw new ArgumentOutOfRangeException(nameof(index));

    private void RenderAnimationFrame(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs rendering || rendering.RenderingTime == _lastRenderingTime) return;
        // Cap ambient redraws at 30 fps to reduce GPU work while keeping the motion smooth.
        if (_lastRenderingTime != TimeSpan.MinValue && rendering.RenderingTime - _lastRenderingTime < MinimumFrameInterval) return;
        _lastRenderingTime = rendering.RenderingTime;
        RenderFrame();
    }

    private void RenderFrame()
    {
        using var dc = _frame.RenderOpen();
        DrawFrame(dc, _clock.Elapsed.TotalSeconds);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        RenderFrame();
    }

    // A periodic phase, rather than replaying a video, avoids decoder gaps at every loop boundary.
    internal void DrawFrame(DrawingContext dc, double seconds)
    {
        if (RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
        seconds = ((seconds % Duration) + Duration) % Duration;
        var t = seconds / Duration * Tau;
        _drawStyle = ResolveStyle(_styleId, TryFindResource(ThemeStyleResourceKey) as string);
        if (ConsoleWallpapers.IsWallpaperStyle(_drawStyle))
        {
            DrawWallpaper(dc);
            return;
        }
        if (ConsoleThemeBackdrop.IsGeneratedStyle(_drawStyle))
        {
            ConsoleThemeBackdrop.Draw(dc, RenderSize, _drawStyle, this);
            return;
        }
        var stars = _drawStyle == "black-stars";
        if (stars)
        {
            DrawStarFrame(dc, seconds, t);
            return;
        }
        var palette = _drawStyle switch
        {
            "blue-waves" => BlueWaves,
            "pink-waves" => PinkWaves,
            "red-waves" => RedWaves,
            _ => BlackWaves
        };
        dc.PushTransform(new ScaleTransform(RenderSize.Width / 1280, RenderSize.Height / 720));
        dc.DrawImage(GetWaveBackdrop(palette), new Rect(0, 0, 1280, 720));
        if (!stars)
        {
            DrawGlow(dc, palette.Glow, new Point(1280 * (.17 + .025 * Math.Cos(t)), 47), 794, 572, palette.AtmosphereOpacity);
            DrawRibbons(dc, t, palette);
        }
        else DrawGlow(dc, BlackWaves.Glow, new Point(1280 * (.35 + .03 * Math.Cos(t)), 198), 640, 352, .012);
        var particles = stars ? _stars : _waveParticles;
        for (var i = 0; i < particles.Length; i++)
        {
            if (ParticleDensity <= 0 || ParticleDensity < .75 && i % 2 != 0 || ParticleDensity < .25 && i % 4 != 0) continue;
            var p = particles[i];
            var x = (p.X + (stars ? .009 : .025) * Math.Sin((palette.FluidMotion || stars ? 1 : p.Frequency) * t + p.Phase)) * 1280;
            var baseline = !palette.FluidMotion && !stars && i >= 112 ? .52 + .13 * Math.Sin(p.X * 5.2 + p.Phase * .15) + (p.Y - .5) * .32 : p.Y;
            var y = (baseline + (stars ? .012 : .027) * Math.Cos(t + p.Phase)) * 720;
            var pulse = (1 + Math.Sin(t * p.Frequency + p.Phase)) / 2;
            var opacity = stars || palette.FluidMotion ? p.Alpha * (.52 + .48 * Math.Pow(pulse, stars ? 4 : 2)) : p.Alpha * (.68 + .32 * Math.Sin(t * p.Frequency + p.Phase));
            var center = new Point(x, y);
            if (!stars && i >= palette.RibbonParticleThreshold)
            {
                DrawGlow(dc, palette.Glow, center, p.Radius * 3, p.Radius * 3, opacity * palette.RibbonParticleOpacity);
                continue;
            }
            if (p.Bright)
            {
                DrawGlow(dc, _whiteGlow, center, p.Radius * 6, p.Radius * 6, opacity * .42);
                var flare = Math.Pow(pulse, 12);
                var length = 2.2 + flare * 6.5;
                dc.PushOpacity(opacity * (.25 + flare * .52));
                dc.DrawLine(_sparklePen, new Point(x - length, y), new Point(x + length, y));
                dc.DrawLine(_sparklePen, new Point(x, y - length * .85), new Point(x, y + length * .85));
                dc.Pop();
            }
            dc.PushOpacity(p.Bright ? Math.Min(.95, opacity * 1.7) : opacity);
            dc.DrawEllipse(stars ? _whiteDot : palette.Dot, null, center, p.Radius, p.Radius);
            dc.Pop();
        }
        if (ParticleDensity > 0)
        {
            DrawMeteor(dc, seconds, 10.5, .82, .14, stars ? Colors.White : palette.MeteorColor, stars);
            if (ParticleDensity >= .75) DrawMeteor(dc, seconds, 34.2, .60, .22, stars ? Colors.White : palette.MeteorColor, stars);
        }
        dc.DrawImage(GetWaveVignette(), new Rect(0, 0, 1280, 720));
        dc.Pop();
    }

    // the picture covers the whole area; a screen of another shape crops it evenly
    private void DrawWallpaper(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (ConsoleWallpapers.Image(_drawStyle, RenderSize.Width * dpi) is not { } image) return;
        var sourceWidth = image.PixelWidth > 0 ? image.PixelWidth : image.Width;
        var sourceHeight = image.PixelHeight > 0 ? image.PixelHeight : image.Height;
        if (sourceWidth <= 0 || sourceHeight <= 0) return;
        var scale = Math.Max(RenderSize.Width / sourceWidth, RenderSize.Height / sourceHeight);
        var size = new Size(sourceWidth * scale, sourceHeight * scale);
        dc.DrawImage(image, new Rect(new Point((RenderSize.Width - size.Width) / 2, (RenderSize.Height - size.Height) / 2), size));
    }

    private BitmapSource GetWaveBackdrop(WavePalette palette)
    {
        if (_waveBackdrops.TryGetValue(_drawStyle, out var backdrop)) return backdrop;
        backdrop = Rasterize(1280, 720, context => context.DrawRectangle(palette.Base, null, new Rect(0, 0, 1280, 720)));
        _waveBackdrops[_drawStyle] = backdrop;
        return backdrop;
    }

    private BitmapSource GetWaveVignette() => _waveVignette ??=
        Rasterize(1280, 720, context => context.DrawRectangle(_vignette, null, new Rect(0, 0, 1280, 720)));

    private void DrawStarFrame(DrawingContext dc, double seconds, double t)
    {
        // Rasterize only once, at the design resolution. All subsequent frames use
        // shared textures: no radial shaders, opacity groups or ellipse tessellation.
        if (_starBackdrop is null)
        {
            _starBackdrop = Rasterize(1280, 720, backdrop =>
            {
                backdrop.DrawRectangle(_starBase, null, new Rect(0, 0, 1280, 720));
                DrawGlow(backdrop, BlackWaves.Glow, new Point(1280 * .35, 198), 640, 352, .012);
                backdrop.DrawRectangle(_vignette, null, new Rect(0, 0, 1280, 720));
            });
        }
        _starDots ??= AlphaTextures(Rasterize(16, 16, sprite => sprite.DrawEllipse(_whiteDot, null, new Point(8, 8), 6, 6)));
        _starHalos ??= AlphaTextures(Rasterize(32, 32, sprite => sprite.DrawEllipse(_whiteGlow, null, new Point(16, 16), 16, 16)));
        _starFlares ??= AlphaTextures(Rasterize(32, 32, sprite =>
        {
            sprite.DrawLine(_sparklePen, new Point(1, 16), new Point(31, 16));
            sprite.DrawLine(_sparklePen, new Point(16, 3.25), new Point(16, 28.75));
        }));

        dc.PushTransform(new ScaleTransform(RenderSize.Width / 1280, RenderSize.Height / 720));
        dc.DrawImage(_starBackdrop, new Rect(0, 0, 1280, 720));
        for (var i = 0; i < _stars.Length; i++)
        {
            if (ParticleDensity <= 0 || ParticleDensity < .75 && i % 2 != 0 || ParticleDensity < .25 && i % 4 != 0) continue;
            var p = _stars[i];
            var x = (p.X + .009 * Math.Sin(t + p.Phase)) * 1280;
            var y = (p.Y + .012 * Math.Cos(t + p.Phase)) * 720;
            var pulse = (1 + Math.Sin(t * p.Frequency + p.Phase)) / 2;
            var opacity = p.Alpha * (.52 + .48 * Math.Pow(pulse, 4));
            // The vignette is baked into the backdrop; attenuate sprites locally
            // instead of blending another full-screen translucent gradient.
            var attenuation = StarVignette(x, y);
            if (p.Bright)
            {
                DrawTexture(dc, _starHalos, x, y, p.Radius * 6, opacity * .42 * attenuation);
                var flare = Math.Pow(pulse, 12);
                DrawTexture(dc, _starFlares, x, y, (2.2 + flare * 6.5) * 16 / 15,
                    opacity * (.25 + flare * .52) * attenuation);
            }
            DrawTexture(dc, _starDots, x, y, p.Radius * 8 / 6,
                (p.Bright ? Math.Min(.95, opacity * 1.7) : opacity) * attenuation);
        }
        if (ParticleDensity > 0)
        {
            DrawMeteor(dc, seconds, 10.5, .82, .14, Colors.White, true);
            if (ParticleDensity >= .75) DrawMeteor(dc, seconds, 34.2, .60, .22, Colors.White, true);
        }
        dc.Pop();
    }

    private static double StarVignette(double x, double y)
    {
        var dx = (x / 1280 - .5) / .7;
        var dy = (y / 720 - .48) / 1.24;
        return 1 - Math.Clamp((Math.Sqrt(dx * dx + dy * dy) - .16) / .84, 0, 1) * (140d / 255);
    }

    private static void DrawTexture(DrawingContext dc, BitmapSource[] textures, double x, double y, double radius, double opacity)
    {
        var alpha = Math.Clamp((int)Math.Round(opacity * 255), 0, 255);
        if (alpha != 0) dc.DrawImage(textures[alpha], new Rect(x - radius, y - radius, radius * 2, radius * 2));
    }

    private static BitmapSource Rasterize(int width, int height, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) draw(dc);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource[] AlphaTextures(BitmapSource source)
    {
        // Bake alpha into premultiplied pixels, avoiding a separate WPF opacity
        // surface for every star. The complete shared cache is under 3 MB.
        var stride = source.PixelWidth * 4;
        var original = new byte[stride * source.PixelHeight];
        source.CopyPixels(original, stride, 0);
        var pixels = new byte[original.Length];
        var textures = new BitmapSource[256];
        for (var alpha = 0; alpha < textures.Length; alpha++)
        {
            for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)((original[i] * alpha + 127) / 255);
            var texture = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
            texture.Freeze();
            textures[alpha] = texture;
        }
        return textures;
    }

    private void DrawRibbons(DrawingContext dc, double t, WavePalette palette)
    {
        for (var band = 0; band < 5; band++)
        {
            var upper = _ribbonUpper; var lower = _ribbonLower;
            for (var n = 0; n <= RibbonSegments; n++)
            {
                var u = n / (double)RibbonSegments; var phase = band * .62;
                var y = (.29 + .34 * Math.Sin(Math.PI * u) + .047 * Math.Sin(u * Tau + t + phase) + .023 * Math.Cos(u * Math.PI * 3 - t * 2 + phase) + band * .028) * 720;
                var thickness = (.035 + .055 * Math.Sin(Math.PI * u) + .018 * Math.Sin(t + phase + u * 3)) * 720;
                upper[n] = new Point(u * 1280, y); lower[n] = new Point(u * 1280, y + thickness);
            }
            var fill = new StreamGeometry();
            using (var context = fill.Open())
            {
                context.BeginFigure(upper[0], true, true);
                context.PolyLineTo(upper, true, false);
                context.LineTo(lower[^1], true, false);
                for (var n = RibbonSegments - 1; n >= 0; n--) context.LineTo(lower[n], true, false);
            }
            fill.Freeze();
            dc.DrawGeometry(palette.Ribbon, null, fill);
            DrawEdge(dc, upper, palette.UpperEdge);
            DrawEdge(dc, lower, palette.LowerEdge);
        }
    }

    private static void DrawEdge(DrawingContext dc, Point[] points, Pen pen)
    {
        var line = new StreamGeometry();
        using (var context = line.Open()) { context.BeginFigure(points[0], false, false); context.PolyLineTo(points, true, false); }
        line.Freeze(); dc.DrawGeometry(null, pen, line);
    }

    private void DrawMeteor(DrawingContext dc, double seconds, double start, double x0, double y0, Color meteorColor, bool stars)
    {
        var q = (seconds - start) / 1.7;
        if (q < 0 || q > 1) return;
        var head = new Point((x0 - q * .27) * 1280, (y0 + q * .16) * 720);
        var tail = new Point(head.X + 115, head.Y - 38);
        var color = meteorColor;
        var brush = new LinearGradientBrush(color, Color.FromArgb(0, color.R, color.G, color.B), head, tail) { MappingMode = BrushMappingMode.Absolute };
        dc.PushOpacity(Math.Sin(q * Math.PI) * (stars ? .52 * StarVignette(head.X, head.Y) : .30));
        dc.DrawLine(new Pen(brush, 1.15), head, tail);
        dc.Pop();
    }

    private static void DrawGlow(DrawingContext dc, Brush brush, Point center, double rx, double ry, double alpha)
    { dc.PushOpacity(alpha); dc.DrawEllipse(brush, null, center, rx, ry); dc.Pop(); }

    private static Brush Solid(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
    private static Pen Pen(Color color, double thickness) { var pen = new Pen(Solid(color), thickness); pen.Freeze(); return pen; }
    private static Brush Linear(string first, string middle, string last)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(first), 0));
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(middle), .48));
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(last), 1));
        brush.Freeze(); return brush;
    }
    private static Brush Glow(Color color)
    {
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(97, color.R, color.G, color.B), .25));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze(); return brush;
    }
    private static Brush Ribbon(Color first, Color middle, Color deep, Color end)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 180), EndPoint = new Point(0, 648), MappingMode = BrushMappingMode.Absolute };
        brush.GradientStops.Add(new GradientStop(first, 0));
        brush.GradientStops.Add(new GradientStop(middle, .43));
        brush.GradientStops.Add(new GradientStop(deep, .78));
        brush.GradientStops.Add(new GradientStop(end, 1));
        brush.Freeze(); return brush;
    }
    private static Brush Vignette()
    {
        var brush = new RadialGradientBrush { Center = new Point(.5, .48), GradientOrigin = new Point(.5, .48), RadiusX = .7, RadiusY = 1.24 };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), .16));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(140, 0, 0, 0), 1));
        brush.Freeze(); return brush;
    }

    private static Particle[] CreateParticles(int count, uint seed, bool stars)
    {
        double Next() { seed = unchecked(seed * 1664525 + 1013904223); return seed / 4294967296d; }
        var result = new Particle[count];
        for (var i = 0; i < count; i++)
        {
            var x = Next(); var y = Next(); var phase = Next() * Tau;
            var radius = stars ? .25 + Next() + (i < 24 ? .45 : 0) : i < 112 ? .3 + Next() * .65 : 1.2 + Next() * 4.2;
            var alpha = stars ? .14 + Next() * .46 : i < 112 ? .10 + Next() * .30 : .035 + Next() * .12;
            result[i] = new(x, y, phase, radius, alpha, 1 + (int)(Next() * (stars ? 3 : 2)), stars && i < 24);
        }
        return result;
    }
    private readonly record struct WavePalette(Brush Base, Brush Glow, Brush Ribbon, Pen UpperEdge, Pen LowerEdge,
        Brush Dot, Color MeteorColor, double AtmosphereOpacity, int RibbonParticleThreshold, double RibbonParticleOpacity, bool FluidMotion);
    private readonly record struct Particle(double X, double Y, double Phase, double Radius, double Alpha, int Frequency, bool Bright);

    public void Dispose() { if (_disposed) return; _disposed = true; DetachHostWindow(); StopPlayback(); }
}
