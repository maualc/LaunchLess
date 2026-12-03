using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LaunchLess.Desktop.Presentation;

// Only frozen local bitmaps cross threads. Remote BitmapImages remain owned by their dispatcher.
internal static class PreparedImageCache
{
    internal const long Budget = 64L * 1024 * 1024;
    private sealed record Entry(BitmapImage Image, long Bytes, LinkedListNode<string> Node);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> Recency = new();
    private static readonly SemaphoreSlim Decoders = new(2);
    internal static long RetainedBytes { get; private set; }

    /// <summary>Drops every retained bitmap. Views that still show one keep it until they release it.</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear(); Recency.Clear(); RetainedBytes = 0;
        }
    }

    private static string Key(string path, int width)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        return $"{width}:{file.FullName}:{file.Length}:{file.LastWriteTimeUtc.Ticks}";
    }

    internal static BitmapImage? Get(string path, int width)
    {
        try
        {
            var key = Key(path, width);
            lock (Gate)
            {
                if (!Entries.TryGetValue(key, out var entry)) return null;
                Recency.Remove(entry.Node); Recency.AddLast(entry.Node);
                return entry.Image;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static void Remember(string path, int width, BitmapImage image)
    {
        if (!image.IsFrozen) return;
        var bytes = (long)image.PixelWidth * image.PixelHeight * Math.Max(4, (image.Format.BitsPerPixel + 7) / 8);
        if (bytes > Budget) return;
        try
        {
            var key = Key(path, width);
            lock (Gate)
            {
                if (Entries.ContainsKey(key)) return;
                while (RetainedBytes + bytes > Budget && Recency.First is { } first)
                {
                    RetainedBytes -= Entries[first.Value].Bytes;
                    Entries.Remove(first.Value); Recency.RemoveFirst();
                }
                Entries.Add(key, new(image, bytes, Recency.AddLast(key)));
                RetainedBytes += bytes;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    internal static async Task PreloadAsync(string? path, int width, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile) return;
        await Decoders.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Get(path, width) is not null || !File.Exists(path)) return;
                try
                {
                    using var stream = File.OpenRead(path);
                    var image = new BitmapImage(); image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = width;
                    image.StreamSource = stream; image.EndInit(); image.Freeze();
                    cancellationToken.ThrowIfCancellationRequested();
                    Remember(path, width, image);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException or ArgumentException) { }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Decoders.Release(); }
    }

    internal static async Task PreloadBatchAsync(IEnumerable<(string? Path, int Width)> items, CancellationToken cancellationToken)
    {
        foreach (var (path, width) in items)
        {
            if (cancellationToken.IsCancellationRequested) return;
            await PreloadAsync(path, width, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task RequestAsync(
        FrameworkElement container,
        string? path,
        int width,
        Action<BitmapImage?> deliver,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile)
        {
            deliver(null);
            return;
        }
        var expectedContext = container.DataContext;
        if (Get(path, width) is { } hit)
        {
            deliver(hit);
            return;
        }
        await PreloadAsync(path, width, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested) return;
        var decoded = Get(path, width);
        if (decoded is null) return;
        await container.Dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested || !ReferenceEquals(container.DataContext, expectedContext)) return;
            deliver(decoded);
        }, DispatcherPriority.Background, cancellationToken);
    }
}
