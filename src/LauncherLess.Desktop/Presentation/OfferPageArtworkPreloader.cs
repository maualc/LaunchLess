using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Presentation;

public readonly record struct OfferArtworkPreloadTarget(IReadOnlyList<string> Sources, int DecodePixelWidth);

/// <summary>
/// Preloads and pins artwork for the current and adjacent (previous/next) pages of paginated Offers views
/// through the shared <see cref="FileImageConverter"/> so switching pages renders cached bitmaps immediately.
/// </summary>
public sealed class OfferPageArtworkPreloader
{
    private readonly FileImageConverter _converter;
    private readonly Dictionary<string, PreloadEntry> _entries = new(StringComparer.Ordinal);

    public OfferPageArtworkPreloader(FileImageConverter converter) =>
        _converter = converter ?? throw new ArgumentNullException(nameof(converter));

    public int ActiveEntryCount => _entries.Count;

    public bool HasLoadedTarget(IReadOnlyList<string> sources, int decodePixelWidth) =>
        sources is { Count: > 0 } && decodePixelWidth > 0
        && _entries.TryGetValue(BuildKey(sources, decodePixelWidth), out var entry)
        && entry.IsLoaded;

    internal BitmapImage? GetPinnedBitmap(IReadOnlyList<string> sources, int decodePixelWidth) =>
        sources is { Count: > 0 } && decodePixelWidth > 0
        && _entries.TryGetValue(BuildKey(sources, decodePixelWidth), out var entry)
            ? entry.LoadedBitmap
            : null;

    public void UpdateTargets(IEnumerable<OfferArtworkPreloadTarget> targets)
    {
        var desired = new List<(string Key, OfferArtworkPreloadTarget Target)>();
        var desiredKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var target in targets)
        {
            if (target.Sources is not { Count: > 0 } || target.DecodePixelWidth <= 0) continue;
            var key = BuildKey(target.Sources, target.DecodePixelWidth);
            if (desiredKeys.Add(key))
                desired.Add((key, target));
        }

        foreach (var obsolete in _entries.Keys.Where(key => !desiredKeys.Contains(key)).ToArray())
        {
            _entries[obsolete].Dispose();
            _entries.Remove(obsolete);
        }

        foreach (var (key, target) in desired)
        {
            if (_entries.ContainsKey(key)) continue;
            var entry = new PreloadEntry(_converter, target.Sources, target.DecodePixelWidth);
            _entries.Add(key, entry);
            entry.Start();
        }
    }

    public void Clear()
    {
        foreach (var entry in _entries.Values) entry.Dispose();
        _entries.Clear();
    }

    private static string BuildKey(IReadOnlyList<string> sources, int decodePixelWidth) =>
        $"{decodePixelWidth}\0{string.Join('\0', sources)}";

    private sealed class PreloadEntry(FileImageConverter converter, IReadOnlyList<string> sources, int decodePixelWidth) : IDisposable
    {
        private readonly string _decodeWidthParam = decodePixelWidth.ToString(CultureInfo.InvariantCulture);
        private int _nextSource;
        private BitmapImage? _pendingBitmap;
        private EventHandler? _completedHandler;
        private EventHandler<ExceptionEventArgs>? _failedHandler;
        private EventHandler<ExceptionEventArgs>? _decodeFailedHandler;
        private bool _disposed;

        public bool IsLoaded { get; private set; }
        public BitmapImage? LoadedBitmap { get; private set; }

        public void Start() => LoadNext();

        private void LoadNext()
        {
            if (_disposed) return;
            DetachPendingHandlers();

            while (_nextSource < sources.Count)
            {
                var source = sources[_nextSource++];
                if (string.IsNullOrWhiteSpace(source)) continue;

                var converted = converter.Convert(source, typeof(ImageSource), _decodeWidthParam, CultureInfo.InvariantCulture);
                if (converted is not ImageSource imageSource) continue;

                if (imageSource is not BitmapImage bitmap)
                {
                    IsLoaded = true;
                    return;
                }

                if (!bitmap.IsFrozen && bitmap.IsDownloading)
                {
                    _pendingBitmap = bitmap;
                    _completedHandler = (_, _) => OnDownloadCompleted(bitmap);
                    _failedHandler = (_, _) => OnDownloadFailed(bitmap);
                    _decodeFailedHandler = (_, _) => OnDownloadFailed(bitmap);
                    bitmap.DownloadCompleted += _completedHandler;
                    bitmap.DownloadFailed += _failedHandler;
                    bitmap.DecodeFailed += _decodeFailedHandler;
                    return;
                }

                if (OfferArtworkImage.TryGetPixelSize(bitmap, out _, out _))
                {
                    LoadedBitmap = bitmap;
                    IsLoaded = true;
                    return;
                }
            }
        }

        private void OnDownloadCompleted(BitmapImage bitmap)
        {
            if (_disposed || !ReferenceEquals(_pendingBitmap, bitmap)) return;
            DetachPendingHandlers();
            if (OfferArtworkImage.TryGetPixelSize(bitmap, out _, out _))
            {
                LoadedBitmap = bitmap;
                IsLoaded = true;
                return;
            }
            LoadNext();
        }

        private void OnDownloadFailed(BitmapImage bitmap)
        {
            if (_disposed || !ReferenceEquals(_pendingBitmap, bitmap)) return;
            DetachPendingHandlers();
            LoadNext();
        }

        private void DetachPendingHandlers()
        {
            if (_pendingBitmap is { IsFrozen: false } bitmap)
            {
                if (_completedHandler is not null) bitmap.DownloadCompleted -= _completedHandler;
                if (_failedHandler is not null) bitmap.DownloadFailed -= _failedHandler;
                if (_decodeFailedHandler is not null) bitmap.DecodeFailed -= _decodeFailedHandler;
            }
            _pendingBitmap = null;
            _completedHandler = null;
            _failedHandler = null;
            _decodeFailedHandler = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DetachPendingHandlers();
            LoadedBitmap = null;
        }
    }
}
