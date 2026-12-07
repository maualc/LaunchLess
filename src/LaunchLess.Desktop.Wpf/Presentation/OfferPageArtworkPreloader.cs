using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Presentation;

public readonly record struct OfferArtworkPreloadTarget(IReadOnlyList<string> Sources, int DecodePixelWidth);

/// <summary>
/// Preloads and pins artwork for the current and adjacent (previous/next) pages of paginated Offers views
/// through the shared <see cref="FileImageConverter"/> so switching pages renders cached bitmaps immediately
/// without saturating WPF's remote image download queue.
/// </summary>
public sealed class OfferPageArtworkPreloader
{
    public const int DefaultMaxConcurrentRemoteDownloads = 8;

    private readonly FileImageConverter _converter;
    private readonly int _maxConcurrentRemoteDownloads;
    private readonly Dictionary<string, PreloadEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<string> _priorityOrder = [];
    private int _inFlightRemoteCount;
    private bool _pumping;

    public OfferPageArtworkPreloader(FileImageConverter converter, int maxConcurrentRemoteDownloads = DefaultMaxConcurrentRemoteDownloads)
    {
        _converter = converter ?? throw new ArgumentNullException(nameof(converter));
        _maxConcurrentRemoteDownloads = Math.Clamp(maxConcurrentRemoteDownloads, 1, 32);
    }

    public int ActiveEntryCount => _entries.Count;
    internal int InFlightRemoteCount => _inFlightRemoteCount;
    internal FileImageConverter Converter => _converter;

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
            var entry = _entries[obsolete];
            _entries.Remove(obsolete);
            entry.Dispose();
        }

        _priorityOrder.Clear();
        foreach (var (key, target) in desired)
        {
            _priorityOrder.Add(key);
            if (_entries.ContainsKey(key)) continue;
            var entry = new PreloadEntry(this, _converter, target.Sources, target.DecodePixelWidth);
            _entries.Add(key, entry);
        }

        PumpQueue();
    }

    public void Clear()
    {
        _priorityOrder.Clear();
        foreach (var entry in _entries.Values.ToArray()) entry.Dispose();
        _entries.Clear();
        _inFlightRemoteCount = 0;
    }

    private bool TryAcquireRemoteSlot()
    {
        if (_inFlightRemoteCount >= _maxConcurrentRemoteDownloads) return false;
        _inFlightRemoteCount++;
        return true;
    }

    private void ReleaseRemoteSlot()
    {
        if (_inFlightRemoteCount > 0) _inFlightRemoteCount--;
        PumpQueue();
    }

    private void PumpQueue()
    {
        if (_pumping) return;
        _pumping = true;
        try
        {
            bool progressed;
            do
            {
                progressed = false;
                for (var index = 0; index < _priorityOrder.Count; index++)
                {
                    if (!_entries.TryGetValue(_priorityOrder[index], out var entry)) continue;
                    if (entry.IsCompleted || entry.IsWaitingRemote) continue;
                    if (entry.Advance()) progressed = true;
                }
            }
            while (progressed);
        }
        finally
        {
            _pumping = false;
        }
    }

    private static string BuildKey(IReadOnlyList<string> sources, int decodePixelWidth) =>
        $"{decodePixelWidth}\0{string.Join('\0', sources)}";

    private sealed class PreloadEntry(
        OfferPageArtworkPreloader owner,
        FileImageConverter converter,
        IReadOnlyList<string> sources,
        int decodePixelWidth) : IDisposable
    {
        private readonly string _decodeWidthParam = decodePixelWidth.ToString(CultureInfo.InvariantCulture);
        private int _nextSource;
        private BitmapImage? _pendingBitmap;
        private EventHandler? _completedHandler;
        private EventHandler<ExceptionEventArgs>? _failedHandler;
        private EventHandler<ExceptionEventArgs>? _decodeFailedHandler;
        private bool _holdsRemoteSlot;
        private bool _disposed;

        public bool IsLoaded { get; private set; }
        public bool IsCompleted => _disposed || IsLoaded || _nextSource >= sources.Count;
        public bool IsWaitingRemote => _pendingBitmap is not null;
        public BitmapImage? LoadedBitmap { get; private set; }

        public bool Advance()
        {
            if (_disposed || IsLoaded || _pendingBitmap is not null) return false;
            var startedSourceIndex = _nextSource;

            while (_nextSource < sources.Count)
            {
                var source = sources[_nextSource];
                if (string.IsNullOrWhiteSpace(source))
                {
                    _nextSource++;
                    continue;
                }

                var needsRemoteSlot = converter.IsRemoteUri(source, out _)
                    && !converter.HasReadyCachedRemote(source, decodePixelWidth);
                if (needsRemoteSlot && !owner.TryAcquireRemoteSlot())
                    return _nextSource != startedSourceIndex;

                _nextSource++;
                if (needsRemoteSlot) _holdsRemoteSlot = true;

                var converted = converter.Convert(source, typeof(ImageSource), _decodeWidthParam, CultureInfo.InvariantCulture);
                if (converted is not ImageSource imageSource)
                {
                    ReleaseHeldSlotWithoutPump();
                    continue;
                }

                if (imageSource is not BitmapImage bitmap)
                {
                    ReleaseHeldSlotWithoutPump();
                    IsLoaded = true;
                    return true;
                }

                if (FileImageConverter.IsRemoteFailed(bitmap))
                {
                    ReleaseHeldSlotWithoutPump();
                    continue;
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

                    if (FileImageConverter.IsRemoteFailed(bitmap))
                    {
                        DetachPendingHandlers();
                        ReleaseHeldSlotWithoutPump();
                        continue;
                    }
                    if (bitmap.IsDownloading) return true;
                    DetachPendingHandlers();
                }

                ReleaseHeldSlotWithoutPump();
                if (!FileImageConverter.IsRemoteFailed(bitmap)
                    && OfferArtworkImage.TryGetPixelSize(bitmap, out _, out _))
                {
                    LoadedBitmap = bitmap;
                    IsLoaded = true;
                    return true;
                }
            }

            return _nextSource != startedSourceIndex;
        }

        private void OnDownloadCompleted(BitmapImage bitmap)
        {
            if (_disposed || !ReferenceEquals(_pendingBitmap, bitmap)) return;
            DetachPendingHandlers();
            var hadSlot = TakeHeldSlot();

            if (!FileImageConverter.IsRemoteFailed(bitmap)
                && OfferArtworkImage.TryGetPixelSize(bitmap, out _, out _))
            {
                LoadedBitmap = bitmap;
                IsLoaded = true;
                if (hadSlot) owner.ReleaseRemoteSlot();
                return;
            }

            if (hadSlot) owner.ReleaseRemoteSlot();
            else owner.PumpQueue();
        }

        private void OnDownloadFailed(BitmapImage bitmap)
        {
            if (_disposed || !ReferenceEquals(_pendingBitmap, bitmap)) return;
            DetachPendingHandlers();
            if (TakeHeldSlot()) owner.ReleaseRemoteSlot();
            else owner.PumpQueue();
        }

        private bool TakeHeldSlot()
        {
            if (!_holdsRemoteSlot) return false;
            _holdsRemoteSlot = false;
            return true;
        }

        private void ReleaseHeldSlotWithoutPump()
        {
            if (!_holdsRemoteSlot) return;
            _holdsRemoteSlot = false;
            if (owner._inFlightRemoteCount > 0) owner._inFlightRemoteCount--;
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
            ReleaseHeldSlotWithoutPump();
        }
    }
}
