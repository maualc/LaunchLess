using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Presentation;

public enum OfferArtworkOrientation
{
    Any,
    PortraitOrSquare,
    Landscape
}

public sealed class OfferArtworkImage : Image
{
    public static readonly DependencyProperty SourcesProperty = DependencyProperty.Register(
        nameof(Sources), typeof(IReadOnlyList<string>), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(null, OnSourceListChanged));

    public static readonly DependencyProperty SourceConverterProperty = DependencyProperty.Register(
        nameof(SourceConverter), typeof(FileImageConverter), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(null, OnSourcesChanged));

    public static readonly DependencyProperty DecodePixelWidthProperty = DependencyProperty.Register(
        nameof(DecodePixelWidth), typeof(int), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(480, OnSourcesChanged),
        value => value is int width && width is >= 24 and <= 1600);

    public static readonly DependencyProperty ExpectedOrientationProperty = DependencyProperty.Register(
        nameof(ExpectedOrientation), typeof(OfferArtworkOrientation), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(OfferArtworkOrientation.Any, OnSourcesChanged));

    public static readonly DependencyProperty AllowUpscalingProperty = DependencyProperty.Register(
        nameof(AllowUpscaling), typeof(bool), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(false, OnSourcesChanged));

    private static readonly DependencyPropertyKey HasLoadedImagePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasLoadedImage), typeof(bool), typeof(OfferArtworkImage), new FrameworkPropertyMetadata(false));
    public static readonly DependencyProperty HasLoadedImageProperty = HasLoadedImagePropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey AreSourcesExhaustedPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(AreSourcesExhausted), typeof(bool), typeof(OfferArtworkImage), new FrameworkPropertyMetadata(false));
    public static readonly DependencyProperty AreSourcesExhaustedProperty = AreSourcesExhaustedPropertyKey.DependencyProperty;

    private static readonly FileImageConverter DefaultConverter = new();
    private int _generation;
    private int _nextSource;
    private int _sourcesExhaustedGeneration = -1;
    private DateTimeOffset _exhaustedAtUtc;
    private BitmapImage? _activeBitmap;
    private EventHandler? _downloadCompletedHandler;
    private EventHandler<ExceptionEventArgs>? _downloadFailedHandler;
    private EventHandler<ExceptionEventArgs>? _decodeFailedHandler;

    public OfferArtworkImage()
    {
        ImageFailed += OnImageFailed;
        SizeChanged += OnSizeChanged;
        Loaded += (_, _) => EnsureReadyArtworkPresented();
        IsVisibleChanged += (_, _) => EnsureReadyArtworkPresented();
    }

    public IReadOnlyList<string>? Sources
    {
        get => (IReadOnlyList<string>?)GetValue(SourcesProperty);
        set => SetValue(SourcesProperty, value);
    }

    public FileImageConverter? SourceConverter
    {
        get => (FileImageConverter?)GetValue(SourceConverterProperty);
        set => SetValue(SourceConverterProperty, value);
    }

    public int DecodePixelWidth
    {
        get => (int)GetValue(DecodePixelWidthProperty);
        set => SetValue(DecodePixelWidthProperty, value);
    }

    public OfferArtworkOrientation ExpectedOrientation
    {
        get => (OfferArtworkOrientation)GetValue(ExpectedOrientationProperty);
        set => SetValue(ExpectedOrientationProperty, value);
    }

    public bool AllowUpscaling
    {
        get => (bool)GetValue(AllowUpscalingProperty);
        set => SetValue(AllowUpscalingProperty, value);
    }

    public bool HasLoadedImage => (bool)GetValue(HasLoadedImageProperty);
    public bool AreSourcesExhausted => (bool)GetValue(AreSourcesExhaustedProperty);

    // A panoramic background may be cropped or scaled to the viewport, but a store
    // thumbnail must never be promoted to a full-screen background.
    public int MinimumSourcePixelWidth { get; init; }
    public int MinimumSourcePixelHeight { get; init; }

    public event EventHandler? ImageLoaded;
    public event EventHandler? SourcesExhausted;

    internal static BitmapImage? PreloadRemoteImage(string url, int decodePixelWidth)
    {
        var converter = Application.Current?.TryFindResource("FileImage") as FileImageConverter ?? DefaultConverter;
        return converter.IsRemoteUri(url, out _)
            ? converter.Convert(url, typeof(ImageSource), decodePixelWidth, CultureInfo.InvariantCulture) as BitmapImage
            : null;
    }

    private FileImageConverter ResolveConverter() =>
        SourceConverter ?? Application.Current?.TryFindResource("FileImage") as FileImageConverter ?? DefaultConverter;

    private static void OnSourceListChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var image = (OfferArtworkImage)sender;
        // Updating untried fallbacks leaves the current candidate and its download in place.
        var tried = image._nextSource;
        if (tried > 0 && !image.AreSourcesExhausted
            && args.OldValue is IReadOnlyList<string> previous && args.NewValue is IReadOnlyList<string> current
            && current.Count != previous.Count && current.Count >= tried
            && previous.Take(tried).SequenceEqual(current.Take(tried), StringComparer.Ordinal))
            return;

        image.ResetSources();
    }

    private static void OnSourcesChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((OfferArtworkImage)sender).ResetSources();

    private void ResetSources()
    {
        _generation++;
        _nextSource = 0;
        DetachDownloadHandlers();
        _activeBitmap = null;
        Source = null;
        SetValue(HasLoadedImagePropertyKey, false);
        SetValue(AreSourcesExhaustedPropertyKey, false);
        LoadNextSource(_generation);
    }

    private void LoadNextSource(int generation)
    {
        if (generation != _generation) return;
        DetachDownloadHandlers();
        _activeBitmap = null;
        Source = null;

        var sources = Sources;
        var converter = ResolveConverter();
        while (sources is not null && _nextSource < sources.Count)
        {
            var source = sources[_nextSource++];
            // DecodePixelWidth can upscale a thumbnail before we inspect it. Quality
            // thresholds must use the original pixels, not the decoder's enlarged copy.
            var decodeSize = MinimumSourcePixelWidth > 0 || MinimumSourcePixelHeight > 0
                ? "native" : DecodePixelWidth.ToString(CultureInfo.InvariantCulture);
            var converted = converter.Convert(source, typeof(ImageSource), decodeSize, CultureInfo.CurrentCulture);
            if (converted is not ImageSource imageSource) continue;

            if (imageSource is not BitmapImage bitmap)
            {
                if (ExpectedOrientation != OfferArtworkOrientation.Any) continue;
                Source = imageSource;
                SetValue(HasLoadedImagePropertyKey, true);
                ImageLoaded?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (FileImageConverter.IsRemoteFailed(bitmap))
            {
                continue;
            }

            _activeBitmap = bitmap;
            if (!bitmap.IsFrozen && bitmap.IsDownloading)
            {
                _downloadCompletedHandler = (_, _) => CandidateDownloadCompleted(bitmap, generation);
                _downloadFailedHandler = (_, _) => CandidateDownloadFailed(bitmap, generation);
                _decodeFailedHandler = (_, _) => CandidateDownloadFailed(bitmap, generation);
                bitmap.DownloadCompleted += _downloadCompletedHandler;
                bitmap.DownloadFailed += _downloadFailedHandler;
                bitmap.DecodeFailed += _decodeFailedHandler;

                if (FileImageConverter.IsRemoteFailed(bitmap))
                {
                    DetachDownloadHandlers();
                    _activeBitmap = null;
                    continue;
                }
                if (bitmap.IsDownloading) return;
                DetachDownloadHandlers();
            }
            if (!IsSuitableImage(bitmap))
            {
                _activeBitmap = null;
                Source = null;
                continue;
            }

            PresentBitmap(bitmap, generation);
            return;
        }

        if (_sourcesExhaustedGeneration == generation) return;
        _sourcesExhaustedGeneration = generation;
        _exhaustedAtUtc = DateTimeOffset.UtcNow;
        SetValue(AreSourcesExhaustedPropertyKey, true);
        SourcesExhausted?.Invoke(this, EventArgs.Empty);
    }

    private void OnImageFailed(object? sender, ExceptionRoutedEventArgs args)
    {
        args.Handled = true;
        if (_activeBitmap is null || !ReferenceEquals(Source, _activeBitmap)) return;
        MoveToNextSource();
    }

    private void CandidateDownloadCompleted(BitmapImage bitmap, int generation)
    {
        void Apply()
        {
            if (generation != _generation || !ReferenceEquals(_activeBitmap, bitmap)) return;
            DetachDownloadHandlers();
            if (IsSuitableImage(bitmap))
            {
                PresentBitmap(bitmap, generation);
                return;
            }
            MoveToNextSource();
        }

        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(new Action(Apply));
    }

    private void CandidateDownloadFailed(BitmapImage bitmap, int generation)
    {
        void Apply()
        {
            if (generation == _generation && ReferenceEquals(_activeBitmap, bitmap)) MoveToNextSource();
        }

        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(new Action(Apply));
    }

    internal void EnsureReadyArtworkPresented()
    {
        if (!IsLoaded || !IsVisible) return;

        if (HasLoadedImage)
        {
            if (Source is BitmapImage loaded && FileImageConverter.IsRemoteFailed(loaded))
                MoveToNextSource();
            return;
        }

        var sources = Sources;
        if (sources is not { Count: > 0 }) return;

        if (_activeBitmap is { } pending)
        {
            if (FileImageConverter.IsRemoteFailed(pending))
            {
                MoveToNextSource();
                return;
            }
            if (!pending.IsDownloading)
            {
                DetachDownloadHandlers();
                if (IsSuitableImage(pending)) PresentBitmap(pending, _generation);
                else MoveToNextSource();
            }
            return;
        }

        if (AreSourcesExhausted)
        {
            var converter = ResolveConverter();
            if (DateTimeOffset.UtcNow - _exhaustedAtUtc >= converter.TransientFailedRemoteTtl
                && sources.Any(source => !string.IsNullOrWhiteSpace(source) && converter.IsRemoteUri(source, out _)))
            {
                ResetSources();
            }
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (MinimumSourcePixelWidth == 0 && MinimumSourcePixelHeight == 0
            && _activeBitmap is { IsDownloading: false } bitmap
            && ReferenceEquals(Source, bitmap)
            && !IsSuitableImage(bitmap))
        {
            MoveToNextSource();
        }
    }

    private void PresentBitmap(BitmapImage original, int generation)
    {
        if (generation != _generation || !ReferenceEquals(_activeBitmap, original)) return;
        var display = original;
        if ((MinimumSourcePixelWidth > 0 || MinimumSourcePixelHeight > 0)
            && original.PixelWidth > DecodePixelWidth && Sources is { } sources && _nextSource > 0)
        {
            var decoded = ResolveConverter().Convert(sources[_nextSource - 1], typeof(ImageSource),
                DecodePixelWidth.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture);
            if (decoded is BitmapImage { IsDownloading: false, PixelWidth: > 0 } sized
                && !FileImageConverter.IsRemoteFailed(sized))
                display = sized;
        }
        _activeBitmap = display;
        Source = display;
        InvalidateVisual();
        if (generation != _generation || !ReferenceEquals(_activeBitmap, display)) return;
        SetValue(HasLoadedImagePropertyKey, true);
        ImageLoaded?.Invoke(this, EventArgs.Empty);
    }

    private void MoveToNextSource()
    {
        var generation = _generation;
        DetachDownloadHandlers();
        _activeBitmap = null;
        Source = null;
        SetValue(HasLoadedImagePropertyKey, false);
        LoadNextSource(generation);
    }

    internal static bool TryGetPixelSize(BitmapSource bitmap, out int width, out int height)
    {
        try
        {
            width = bitmap.PixelWidth;
            height = bitmap.PixelHeight;
            return width > 0 && height > 0;
        }
        catch
        {
            width = 0;
            height = 0;
            return false;
        }
    }

    private bool IsSuitableImage(BitmapSource bitmap) =>
        (bitmap is not BitmapImage candidate || !FileImageConverter.IsRemoteFailed(candidate))
        && TryGetPixelSize(bitmap, out var width, out var height)
        && width >= MinimumSourcePixelWidth && height >= MinimumSourcePixelHeight
        && MatchesExpectedOrientation(width, height) && (AllowUpscaling || HasEnoughResolution(width, height));

    private bool MatchesExpectedOrientation(int pixelWidth, int pixelHeight)
    {
        if (ExpectedOrientation == OfferArtworkOrientation.Any || pixelWidth <= 0 || pixelHeight <= 0) return true;

        var isLandscape = (double)pixelWidth / pixelHeight >= 1.2;
        return ExpectedOrientation switch
        {
            OfferArtworkOrientation.Landscape => isLandscape,
            OfferArtworkOrientation.PortraitOrSquare => !isLandscape,
            _ => true
        };
    }

    private bool HasEnoughResolution(int pixelWidth, int pixelHeight)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || pixelWidth <= 0 || pixelHeight <= 0) return true;

        var dpi = VisualTreeHelper.GetDpi(this);
        var targetWidth = ActualWidth * dpi.DpiScaleX;
        var targetHeight = ActualHeight * dpi.DpiScaleY;
        var horizontalScale = targetWidth / pixelWidth;
        var verticalScale = targetHeight / pixelHeight;
        var scale = Stretch switch
        {
            Stretch.Uniform => Math.Min(horizontalScale, verticalScale),
            Stretch.UniformToFill => Math.Max(horizontalScale, verticalScale),
            Stretch.None => 1d,
            _ => Math.Max(horizontalScale, verticalScale)
        };

        return scale <= 1d;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Stretch == Stretch.UniformToFill && Source is { Width: > 0, Height: > 0 }
            && !double.IsInfinity(constraint.Width) && !double.IsInfinity(constraint.Height))
            return constraint;
        return base.MeasureOverride(constraint);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Stretch == Stretch.UniformToFill && Source is { Width: > 0, Height: > 0 })
            return arrangeSize;
        return base.ArrangeOverride(arrangeSize);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Stretch == Stretch.UniformToFill && Source is { Width: > 0, Height: > 0 } source
            && RenderSize.Width > 0 && RenderSize.Height > 0)
        {
            var rect = ComputeUniformToFillRect(RenderSize, new Size(source.Width, source.Height));
            dc.PushClip(new RectangleGeometry(new Rect(RenderSize)));
            dc.DrawImage(source, rect);
            dc.Pop();
            return;
        }
        base.OnRender(dc);
    }

    internal static Rect ComputeUniformToFillRect(Size viewport, Size source)
    {
        var scale = Math.Max(viewport.Width / source.Width, viewport.Height / source.Height);
        var width = source.Width * scale;
        var height = source.Height * scale;
        return new Rect((viewport.Width - width) / 2d, (viewport.Height - height) / 2d, width, height);
    }

    private void DetachDownloadHandlers()
    {
        if (_activeBitmap is { IsFrozen: false } bitmap)
        {
            if (_downloadCompletedHandler is not null) bitmap.DownloadCompleted -= _downloadCompletedHandler;
            if (_downloadFailedHandler is not null) bitmap.DownloadFailed -= _downloadFailedHandler;
            if (_decodeFailedHandler is not null) bitmap.DecodeFailed -= _decodeFailedHandler;
        }
        _downloadCompletedHandler = null;
        _downloadFailedHandler = null;
        _decodeFailedHandler = null;
    }
}
