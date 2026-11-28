using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

internal sealed record AnimatedFrame(BitmapSource Image, TimeSpan Delay);

/// <summary>
/// Plays GIF pictures. WPF only shows the first frame of a GIF by itself, so the frames are composed here (each one painted over the
/// previous canvas, honouring the disposal method), reduced to the size they are shown at and played by animating an image brush.
/// </summary>
internal static class AnimatedGifDecoder
{
    public const int MaximumFrames = 120;
    public const int MaximumCanvas = 4096;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, int Size, long Stamp), IReadOnlyList<AnimatedFrame>?> Cache = new();

    /// <summary>Forgets the decoded frames of every GIF. The next one that is shown decodes again.</summary>
    public static void ClearCache() => Cache.Clear();

    public static bool IsGif(string? path) => path is not null && path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the bytes start like a GIF, whatever the file is called.</summary>
    public static bool HasGifHeader(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8' && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a';

    /// <summary>The GIF delay in centiseconds as a time: browsers play 0 and 1 as 10, and so does this.</summary>
    public static TimeSpan DelayOf(int centiseconds) => TimeSpan.FromMilliseconds(centiseconds <= 1 ? 100 : centiseconds * 10);

    /// <summary>The frames of the GIF composed on its full canvas and scaled to <paramref name="size"/>, or null when it has one frame or cannot be read.</summary>
    public static IReadOnlyList<AnimatedFrame>? Decode(string path, int size)
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path).Ticks ^ new FileInfo(path).Length;
            var key = (System.IO.Path.GetFullPath(path), size, stamp);
            if (Cache.TryGetValue(key, out var cached)) return cached;
            var frames = DecodeCore(path, size);
            if (Cache.Count > 24) Cache.Clear();
            Cache[key] = frames;
            return frames;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException
            or System.IO.FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
    }

    private static IReadOnlyList<AnimatedFrame>? DecodeCore(string path, int size)
    {
        using var stream = File.OpenRead(path);
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count < 2) return null;
        // the canvas is what the frames paint (their union): a logical screen bigger than that left a see-through band
        int width = 0, height = 0;
        foreach (var frame in decoder.Frames)
        {
            var metadata = frame.Metadata as BitmapMetadata;
            width = Math.Max(width, Query(metadata, "/imgdesc/Left") + frame.PixelWidth);
            height = Math.Max(height, Query(metadata, "/imgdesc/Top") + frame.PixelHeight);
        }
        if (width < 1 || height < 1 || width > MaximumCanvas || height > MaximumCanvas) return null;
        var scale = size / (double)Math.Min(width, height);
        var outputWidth = Math.Max(1, (int)Math.Round(width * Math.Min(scale, 1)));
        var outputHeight = Math.Max(1, (int)Math.Round(height * Math.Min(scale, 1)));
        // too many frames are thinned out (their delays added) instead of being kept in memory
        var step = (int)Math.Ceiling(decoder.Frames.Count / (double)MaximumFrames);

        var result = new List<AnimatedFrame>();
        BitmapSource? canvas = null;
        var pendingDelay = TimeSpan.Zero;
        for (var index = 0; index < decoder.Frames.Count; index++)
        {
            var frame = decoder.Frames[index];
            var metadata = frame.Metadata as BitmapMetadata;
            int left = Query(metadata, "/imgdesc/Left"), top = Query(metadata, "/imgdesc/Top");
            var delay = DelayOf(Query(metadata, "/grctlext/Delay"));
            var disposal = Query(metadata, "/grctlext/Disposal");
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                if (canvas is not null) context.DrawImage(canvas, new Rect(0, 0, width, height));
                context.DrawImage(frame, new Rect(left, top, frame.PixelWidth, frame.PixelHeight));
            }
            var composed = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            composed.Render(visual);
            composed.Freeze();
            pendingDelay += delay;
            if (index % step == 0 || index == decoder.Frames.Count - 1)
            {
                result.Add(new AnimatedFrame(Reduce(composed, outputWidth, outputHeight), pendingDelay));
                pendingDelay = TimeSpan.Zero;
            }
            // 2 = restore to the background: the next frame starts from the canvas as it was before this one
            if (disposal != 2) canvas = composed;
        }
        return result;
    }

    private static BitmapSource Reduce(BitmapSource source, int width, int height)
    {
        if (source.PixelWidth == width && source.PixelHeight == height) return source;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var context = visual.RenderOpen()) context.DrawImage(source, new Rect(0, 0, width, height));
        var reduced = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        reduced.Render(visual);
        reduced.Freeze();
        return reduced;
    }

    private static int Query(BitmapMetadata? metadata, string query)
    {
        try { return metadata is not null && metadata.ContainsQuery(query) ? Convert.ToInt32(metadata.GetQuery(query)) : 0; }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or FormatException or OverflowException) { return 0; }
    }
}

internal static class AnimatedAvatar
{
    /// <summary>A brush for a round avatar: the picture, or the GIF playing when <paramref name="animate"/> is true.</summary>
    public static ImageBrush? CreateBrush(string path, int size, bool animate)
    {
        if (animate && AnimatedGifDecoder.IsGif(path) && AnimatedGifDecoder.Decode(path, size) is { Count: > 1 } frames)
        {
            var brush = new ImageBrush(frames[0].Image) { Stretch = Stretch.UniformToFill };
            brush.BeginAnimation(ImageBrush.ImageSourceProperty, Animation(frames));
            return brush;
        }
        if (AnimatedGifDecoder.IsGif(path) && AnimatedGifDecoder.Decode(path, size) is { Count: > 0 } still)
            return new ImageBrush(still[0].Image) { Stretch = Stretch.UniformToFill };
        try
        {
            using var input = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = size;
            bitmap.StreamSource = input;
            bitmap.EndInit();
            bitmap.Freeze();
            return new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }

    public static ObjectAnimationUsingKeyFrames Animation(IReadOnlyList<AnimatedFrame> frames)
    {
        var play = new ObjectAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        var at = TimeSpan.Zero;
        foreach (var frame in frames)
        {
            play.KeyFrames.Add(new DiscreteObjectKeyFrame(frame.Image, KeyTime.FromTimeSpan(at)));
            at += frame.Delay;
        }
        play.Duration = at;
        return play;
    }

    /// <summary>
    /// Fills a shape with the avatar. A GIF plays only while the shape is on screen and motion is allowed, and stops when it leaves,
    /// so a screen full of avatars never keeps animating behind it.
    /// </summary>
    public static void Fill(Shape shape, string path, int size, Func<bool> animationAllowed)
    {
        var brush = CreateBrush(path, size, animate: false);
        if (brush is null) return;
        shape.Fill = brush;
        if (!AnimatedGifDecoder.IsGif(path) || AnimatedGifDecoder.Decode(path, size) is not { Count: > 1 } frames) return;
        var frameIndex = 0;
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render, shape.Dispatcher)
        {
            Interval = frames[0].Delay
        };
        Window? hostWindow = null;

        bool IsDrawable()
        {
            var window = hostWindow ?? Window.GetWindow(shape);
            return shape.IsLoaded && shape.IsVisible && animationAllowed()
                && (window is null || window.IsVisible && window.WindowState != WindowState.Minimized);
        }

        void Update()
        {
            if (!ReferenceEquals(shape.Fill, brush))
            {
                timer.Stop();
                return;
            }
            if (IsDrawable())
            {
                if (!timer.IsEnabled)
                {
                    timer.Interval = frames[frameIndex].Delay;
                    timer.Start();
                }
            }
            else if (timer.IsEnabled)
            {
                timer.Stop();
            }
        }

        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(shape.Fill, brush) || !IsDrawable())
            {
                timer.Stop();
                return;
            }
            frameIndex = (frameIndex + 1) % frames.Count;
            brush.ImageSource = frames[frameIndex].Image;
            var nextDelay = frames[frameIndex].Delay;
            if (timer.Interval != nextDelay) timer.Interval = nextDelay;
        };

        void HostStateChanged(object? sender, EventArgs args) => Update();
        void HostVisibleChanged(object sender, DependencyPropertyChangedEventArgs args) => Update();
        void AppearanceChanged(object? sender, EventArgs args) => Update();

        var paletteAttached = false;

        void Attach()
        {
            if (!paletteAttached)
            {
                AppearancePaletteService.Changed += AppearanceChanged;
                paletteAttached = true;
            }
            var window = Window.GetWindow(shape);
            if (ReferenceEquals(hostWindow, window)) return;
            if (hostWindow is not null)
            {
                hostWindow.StateChanged -= HostStateChanged;
                hostWindow.IsVisibleChanged -= HostVisibleChanged;
            }
            hostWindow = window;
            if (hostWindow is not null)
            {
                hostWindow.StateChanged += HostStateChanged;
                hostWindow.IsVisibleChanged += HostVisibleChanged;
            }
        }

        void Detach()
        {
            timer.Stop();
            if (paletteAttached)
            {
                AppearancePaletteService.Changed -= AppearanceChanged;
                paletteAttached = false;
            }
            if (hostWindow is not null)
            {
                hostWindow.StateChanged -= HostStateChanged;
                hostWindow.IsVisibleChanged -= HostVisibleChanged;
            }
            hostWindow = null;
        }

        void RefreshLifecycle()
        {
            if (shape.IsLoaded) Attach();
            Update();
        }

        shape.Loaded += (_, _) =>
        {
            RefreshLifecycle();
            _ = shape.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(RefreshLifecycle));
        };
        shape.Unloaded += (_, _) => Detach();
        shape.IsVisibleChanged += (_, _) => RefreshLifecycle();
        if (shape.IsLoaded) RefreshLifecycle();
    }
}
