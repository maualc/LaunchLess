using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Presentation;

public sealed class OfferArtworkImage : Image
{
    public static readonly DependencyProperty SourcesProperty = DependencyProperty.Register(
        nameof(Sources), typeof(IReadOnlyList<string>), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(null, OnSourcesChanged));

    public static readonly DependencyProperty SourceConverterProperty = DependencyProperty.Register(
        nameof(SourceConverter), typeof(FileImageConverter), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(null, OnSourcesChanged));

    public static readonly DependencyProperty DecodePixelWidthProperty = DependencyProperty.Register(
        nameof(DecodePixelWidth), typeof(int), typeof(OfferArtworkImage),
        new FrameworkPropertyMetadata(480, OnSourcesChanged),
        value => value is int width && width is >= 24 and <= 1600);

    private static readonly DependencyPropertyKey HasLoadedImagePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasLoadedImage), typeof(bool), typeof(OfferArtworkImage), new FrameworkPropertyMetadata(false));
    public static readonly DependencyProperty HasLoadedImageProperty = HasLoadedImagePropertyKey.DependencyProperty;

    private static readonly FileImageConverter DefaultConverter = new();
    private int _generation;
    private int _nextSource;
    private BitmapImage? _activeBitmap;
    private bool _downloadHandlersAttached;

    public OfferArtworkImage()
    {
        ImageFailed += OnImageFailed;
        SizeChanged += OnSizeChanged;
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

    public bool HasLoadedImage => (bool)GetValue(HasLoadedImageProperty);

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
        LoadNextSource(_generation);
    }

    private void LoadNextSource(int generation)
    {
        if (generation != _generation) return;
        DetachDownloadHandlers();
        _activeBitmap = null;
        Source = null;

        var sources = Sources;
        var converter = SourceConverter ?? DefaultConverter;
        while (sources is not null && _nextSource < sources.Count)
        {
            var source = sources[_nextSource++];
            var converted = converter.Convert(source, typeof(ImageSource), DecodePixelWidth.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture);
            if (converted is not ImageSource imageSource) continue;

            if (imageSource is not BitmapImage bitmap)
            {
                Source = imageSource;
                SetValue(HasLoadedImagePropertyKey, true);
                return;
            }

            _activeBitmap = bitmap;
            bitmap.DownloadCompleted += CandidateDownloadCompleted;
            bitmap.DownloadFailed += CandidateDownloadFailed;
            _downloadHandlersAttached = true;
            Source = bitmap;
            if (bitmap.IsDownloading || bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) return;
            DetachDownloadHandlers();
            if (!HasEnoughResolution(bitmap))
            {
                _activeBitmap = null;
                Source = null;
                continue;
            }

            SetValue(HasLoadedImagePropertyKey, true);
            return;
        }
    }

    private void OnImageFailed(object? sender, ExceptionRoutedEventArgs args)
    {
        if (_activeBitmap is null || !ReferenceEquals(Source, _activeBitmap)) return;
        MoveToNextSource();
    }

    private void CandidateDownloadCompleted(object? sender, EventArgs args)
    {
        if (sender is not BitmapImage bitmap) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!ReferenceEquals(_activeBitmap, bitmap)) return;
            DetachDownloadHandlers();
            if (HasEnoughResolution(bitmap))
            {
                SetValue(HasLoadedImagePropertyKey, true);
                return;
            }
            MoveToNextSource();
        }));
    }

    private void CandidateDownloadFailed(object? sender, ExceptionEventArgs args)
    {
        if (sender is not BitmapImage bitmap) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(_activeBitmap, bitmap)) MoveToNextSource();
        }));
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_activeBitmap is { IsDownloading: false } bitmap
            && ReferenceEquals(Source, bitmap)
            && !HasEnoughResolution(bitmap))
        {
            MoveToNextSource();
        }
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

    private bool HasEnoughResolution(BitmapSource bitmap)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return true;

        var dpi = VisualTreeHelper.GetDpi(this);
        var targetWidth = ActualWidth * dpi.DpiScaleX;
        var targetHeight = ActualHeight * dpi.DpiScaleY;
        var horizontalScale = targetWidth / bitmap.PixelWidth;
        var verticalScale = targetHeight / bitmap.PixelHeight;
        var scale = Stretch switch
        {
            Stretch.Uniform => Math.Min(horizontalScale, verticalScale),
            Stretch.UniformToFill => Math.Max(horizontalScale, verticalScale),
            Stretch.None => 1d,
            _ => Math.Max(horizontalScale, verticalScale)
        };

        return scale <= 1d;
    }

    private void DetachDownloadHandlers()
    {
        if (!_downloadHandlersAttached || _activeBitmap is null) return;
        _activeBitmap.DownloadCompleted -= CandidateDownloadCompleted;
        _activeBitmap.DownloadFailed -= CandidateDownloadFailed;
        _downloadHandlersAttached = false;
    }
}
