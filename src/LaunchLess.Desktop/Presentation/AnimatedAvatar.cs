using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

internal sealed record AnimatedFrame(BitmapSource Image, TimeSpan Delay);

/// <summary>
/// Plays GIF pictures using WPF's native frame keyframe animation, matching Selene's AnimatedAvatar approach.
/// WPF only shows the first frame of a GIF by itself, so the frames are composed onto their full union canvas
/// (honouring disposal methods), cached as frozen bitmaps, and played via ObjectAnimationUsingKeyFrames.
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
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count < 2) return null;
        // The canvas is the union of what the frames paint: a logical screen larger than that leaves a flat see-through edge inside a round avatar.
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
        // Very long GIFs are thinned out (combining skipped delays) to bound memory without changing total duration.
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
            var previousCanvas = canvas;
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                if (canvas is not null) context.DrawImage(canvas, new Rect(0, 0, width, height));
                context.DrawImage(frame, new Rect(left, top, frame.PixelWidth, frame.PixelHeight));
            }
            var composedTarget = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            composedTarget.Render(visual);
            var composed = SnapshotBitmap(composedTarget);
            pendingDelay += delay;
            if (index % step == 0 || index == decoder.Frames.Count - 1)
            {
                result.Add(new AnimatedFrame(Reduce(composed, outputWidth, outputHeight), pendingDelay));
                pendingDelay = TimeSpan.Zero;
            }
            // Disposal methods:
            // 0/1 = do not dispose (keep composed canvas)
            // 2   = restore the frame's area to transparent background
            // 3   = restore to the canvas state before this frame
            if (disposal == 2)
            {
                if (left <= 0 && top <= 0 && frame.PixelWidth >= width && frame.PixelHeight >= height)
                    canvas = null;
                else
                    canvas = ClearRect(composed, width, height, new Rect(left, top, frame.PixelWidth, frame.PixelHeight));
            }
            else if (disposal == 3)
            {
                canvas = previousCanvas;
            }
            else
            {
                canvas = composed;
            }
        }
        return result;
    }

    private static BitmapSource ClearRect(BitmapSource source, int width, int height, Rect cleared)
    {
        var clip = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(0, 0, width, height)),
            new RectangleGeometry(cleared));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushClip(clip);
            context.DrawImage(source, new Rect(0, 0, width, height));
            context.Pop();
        }
        var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        return SnapshotBitmap(result);
    }

    private static BitmapSource Reduce(BitmapSource source, int width, int height)
    {
        if (source.PixelWidth == width && source.PixelHeight == height) return source;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var context = visual.RenderOpen()) context.DrawImage(source, new Rect(0, 0, width, height));
        var reduced = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        reduced.Render(visual);
        return SnapshotBitmap(reduced);
    }

    // Copies a RenderTargetBitmap into a pure frozen managed BitmapSource so decoded GIF frames never
    // retain unmanaged MIL/D3D render-target surfaces across dozens of cached frames.
    private static BitmapSource SnapshotBitmap(RenderTargetBitmap source)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        source.CopyPixels(pixels, stride, 0);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static int Query(BitmapMetadata? metadata, string query)
    {
        try { return metadata is not null && metadata.ContainsQuery(query) ? Convert.ToInt32(metadata.GetQuery(query)) : 0; }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or FormatException or OverflowException) { return 0; }
    }
}

internal static class AnimatedAvatar
{
    private sealed class PaletteAnimationState(
        IReadOnlyList<AnimatedFrame> frames,
        Func<bool> animationAllowed,
        ImageBrush? brush)
    {
        public IReadOnlyList<AnimatedFrame> Frames { get; } = frames;
        public Func<bool> AnimationAllowed { get; } = animationAllowed;
        public ImageBrush? Brush { get; } = brush;
        public bool Animating { get; set; }
        public EventHandler? PaletteHandler { get; set; }
        public RoutedEventHandler? UnloadedHandler { get; set; }
        public RoutedEventHandler? LoadedHandler { get; set; }

        public void Apply(DependencyObject target)
        {
            if (Brush is not null)
            {
                if (target is not Shape shape || !ReferenceEquals(shape.Fill, Brush))
                {
                    DetachPaletteWatcher(target);
                    return;
                }
                var shouldAnimate = AnimationAllowed();
                if (shouldAnimate == Animating) return;
                Animating = shouldAnimate;
                Brush.BeginAnimation(ImageBrush.ImageSourceProperty, shouldAnimate ? Animation(Frames) : null);
                return;
            }

            if (target is Image image)
            {
                var shouldAnimate = AnimationAllowed();
                if (shouldAnimate == Animating) return;
                Animating = shouldAnimate;
                image.BeginAnimation(Image.SourceProperty, shouldAnimate ? Animation(Frames) : null);
            }
        }

        public void Pause(DependencyObject target)
        {
            if (!Animating) return;
            Animating = false;
            if (Brush is not null)
                Brush.BeginAnimation(ImageBrush.ImageSourceProperty, null);
            else if (target is Image image)
                image.BeginAnimation(Image.SourceProperty, null);
        }
    }

    private static readonly ConditionalWeakTable<DependencyObject, PaletteAnimationState> ActiveStates = new();

    public static bool IsManaged(DependencyObject target) => ActiveStates.TryGetValue(target, out _);

    /// <summary>A brush for a round avatar: the still picture, or the GIF playing via WPF keyframe animation (Selene pattern).</summary>
    public static ImageBrush? CreateBrush(string path, int size, bool animate, AvatarCropMetadata? crop = null)
    {
        crop ??= AvatarCropMetadata.LoadSidecar(path);
        if (AnimatedGifDecoder.IsGif(path) && AnimatedGifDecoder.Decode(path, size) is { Count: > 0 } frames)
        {
            var brush = new ImageBrush(frames[0].Image) { Stretch = Stretch.UniformToFill };
            ApplyCrop(brush, crop);
            if (animate && frames.Count > 1)
                brush.BeginAnimation(ImageBrush.ImageSourceProperty, Animation(frames));
            return brush;
        }
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = size;
            bitmap.StreamSource = input;
            bitmap.EndInit();
            bitmap.Freeze();
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            ApplyCrop(brush, crop);
            return brush;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }

    internal static void ApplyCrop(ImageBrush brush, AvatarCropMetadata? crop)
    {
        if (crop is null || crop.IsIdentity) return;
        brush.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
        brush.Viewbox = crop.ToViewbox();
        brush.Stretch = Stretch.UniformToFill;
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

    /// <summary>Stops any active GIF keyframe animation bound to <paramref name="image"/>.</summary>
    public static void StopImageAnimation(Image image)
    {
        DetachPaletteWatcher(image);
        image.BeginAnimation(Image.SourceProperty, null);
    }

    /// <summary>Plays a decoded GIF on an <see cref="Image"/> control via WPF keyframe animation.</summary>
    public static void AnimateImage(Image image, IReadOnlyList<AnimatedFrame> frames, Func<bool> animationAllowed, AvatarCropMetadata? crop = null)
    {
        StopImageAnimation(image);
        if (frames.Count == 0) return;
        image.CacheMode = null;
        image.SnapsToDevicePixels = false;
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var displayFrames = crop is not null && !crop.IsIdentity ? CropFrames(frames, crop) : frames;
        image.Source = displayFrames[0].Image;
        if (displayFrames.Count < 2) return;

        var state = new PaletteAnimationState(displayFrames, animationAllowed, brush: null);
        AttachPaletteWatcher(image, state);
        state.Apply(image);
    }

    private static IReadOnlyList<AnimatedFrame> CropFrames(IReadOnlyList<AnimatedFrame> frames, AvatarCropMetadata crop)
    {
        var box = crop.ToViewbox();
        var cropped = new List<AnimatedFrame>(frames.Count);
        foreach (var frame in frames)
        {
            var img = frame.Image;
            var x = Math.Clamp((int)Math.Round(box.X * img.PixelWidth), 0, Math.Max(0, img.PixelWidth - 1));
            var y = Math.Clamp((int)Math.Round(box.Y * img.PixelHeight), 0, Math.Max(0, img.PixelHeight - 1));
            var w = Math.Clamp((int)Math.Round(box.Width * img.PixelWidth), 1, Math.Max(1, img.PixelWidth - x));
            var h = Math.Clamp((int)Math.Round(box.Height * img.PixelHeight), 1, Math.Max(1, img.PixelHeight - y));
            var slice = new CroppedBitmap(img, new Int32Rect(x, y, w, h));
            slice.Freeze();
            cropped.Add(new AnimatedFrame(slice, frame.Delay));
        }
        return cropped;
    }

    /// <summary>
    /// Fills a shape with the avatar using Selene's native WPF keyframe animation on <see cref="ImageBrush.ImageSourceProperty"/>.
    /// Starts immediately when motion is allowed so it plays reliably inside buttons, borders, tab pages, viewboxes, and modal dialogs.
    /// </summary>
    public static void Fill(Shape shape, string path, int size, Func<bool> animationAllowed, AvatarCropMetadata? crop = null)
    {
        DetachPaletteWatcher(shape);
        crop ??= AvatarCropMetadata.LoadSidecar(path);
        var isGif = AnimatedGifDecoder.IsGif(path);
        var frames = isGif ? AnimatedGifDecoder.Decode(path, size) : null;
        if (frames is { Count: > 1 })
        {
            shape.CacheMode = null;
            shape.SnapsToDevicePixels = false;
            RenderOptions.SetBitmapScalingMode(shape, BitmapScalingMode.HighQuality);
            var brush = new ImageBrush(frames[0].Image) { Stretch = Stretch.UniformToFill };
            ApplyCrop(brush, crop);
            shape.Fill = brush;

            var state = new PaletteAnimationState(frames, animationAllowed, brush);
            AttachPaletteWatcher(shape, state);
            state.Apply(shape);
            return;
        }

        var stillBrush = CreateBrush(path, size, animate: false, crop);
        if (stillBrush is not null) shape.Fill = stillBrush;
    }

    private static void AttachPaletteWatcher(DependencyObject target, PaletteAnimationState state)
    {
        DetachPaletteWatcher(target);
        ActiveStates.AddOrUpdate(target, state);

        // Hold only a WeakReference<DependencyObject> in the static event handler so closed windows and replaced controls are never rooted.
        var weakTarget = new WeakReference<DependencyObject>(target);
        EventHandler? paletteHandler = null;
        paletteHandler = (_, _) =>
        {
            if (!weakTarget.TryGetTarget(out var liveTarget) || !ActiveStates.TryGetValue(liveTarget, out var liveState) || !ReferenceEquals(liveState, state))
            {
                AppearancePaletteService.Changed -= paletteHandler;
                return;
            }
            if (liveTarget.Dispatcher.CheckAccess()) liveState.Apply(liveTarget);
            else _ = liveTarget.Dispatcher.BeginInvoke(new Action(() => liveState.Apply(liveTarget)));
        };
        state.PaletteHandler = paletteHandler;
        AppearancePaletteService.Changed += paletteHandler;

        if (target is FrameworkElement element)
        {
            RoutedEventHandler unloaded = (_, _) =>
            {
                if (!weakTarget.TryGetTarget(out var liveTarget) || !ActiveStates.TryGetValue(liveTarget, out var liveState) || !ReferenceEquals(liveState, state))
                    return;
                liveState.Pause(liveTarget);
                if (liveState.PaletteHandler is { } activeHandler)
                {
                    AppearancePaletteService.Changed -= activeHandler;
                    liveState.PaletteHandler = null;
                }
            };
            RoutedEventHandler loaded = (_, _) =>
            {
                if (!weakTarget.TryGetTarget(out var liveTarget) || !ActiveStates.TryGetValue(liveTarget, out var liveState) || !ReferenceEquals(liveState, state))
                    return;
                if (liveState.PaletteHandler is null)
                {
                    liveState.PaletteHandler = paletteHandler;
                    AppearancePaletteService.Changed += paletteHandler;
                }
                liveState.Apply(liveTarget);
            };
            state.UnloadedHandler = unloaded;
            state.LoadedHandler = loaded;
            element.Unloaded += unloaded;
            element.Loaded += loaded;
        }
    }

    private static void DetachPaletteWatcher(DependencyObject target)
    {
        if (ActiveStates.TryGetValue(target, out var existing))
        {
            ActiveStates.Remove(target);
            existing.Pause(target);
            if (existing.PaletteHandler is { } handler)
            {
                AppearancePaletteService.Changed -= handler;
                existing.PaletteHandler = null;
            }
            if (target is FrameworkElement element)
            {
                if (existing.UnloadedHandler is { } unloaded) element.Unloaded -= unloaded;
                if (existing.LoadedHandler is { } loaded) element.Loaded -= loaded;
            }
        }
    }
}
