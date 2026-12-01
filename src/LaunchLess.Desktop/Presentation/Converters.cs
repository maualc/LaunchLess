using System.Globalization;
using System.Collections;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;

namespace LaunchLess.Desktop.Presentation;

public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isEmpty = value switch
        {
            bool boolean => !boolean,
            int count => count == 0,
            long count => count == 0,
            _ => value is null
        };
        // "invert" shows what is not empty: a count above zero, a true value
        if (parameter is "invert") isEmpty = !isEmpty;
        return isEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NotNullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EmptyCollectionToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            int count => count > 0 ? Visibility.Collapsed : Visibility.Visible,
            ICollection collection => collection.Count > 0 ? Visibility.Collapsed : Visibility.Visible,
            _ => Visibility.Visible
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class CollectionLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        LaunchLess.Desktop.ViewModels.MainViewModel.SteamSourceFilter => "Steam",
        LaunchLess.Desktop.ViewModels.MainViewModel.EpicSourceFilter => "Epic Games",
        LaunchLess.Desktop.ViewModels.MainViewModel.GogSourceFilter => "GOG",
        LaunchLess.Desktop.ViewModels.MainViewModel.EaSourceFilter => "EA",
        LaunchLess.Desktop.ViewModels.MainViewModel.UbisoftSourceFilter => "Ubisoft Connect",
        LaunchLess.Desktop.ViewModels.MainViewModel.RockstarSourceFilter => "Rockstar Games",
        LaunchLess.Desktop.ViewModels.MainViewModel.AmazonSourceFilter => "Amazon Games",
        LaunchLess.Desktop.ViewModels.MainViewModel.BattleNetSourceFilter => "Battle.net",
        LaunchLess.Desktop.ViewModels.MainViewModel.XboxSourceFilter => "Xbox",
        LaunchLess.Desktop.ViewModels.MainViewModel.ItchSourceFilter => "itch.io",
        _ => value
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class ConnectionLogoGeometryConverter : IValueConverter
{
    private readonly Dictionary<string, Geometry?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string name || string.IsNullOrWhiteSpace(name)) return Binding.DoNothing;
        if (_cache.TryGetValue(name, out var cached)) return cached ?? Binding.DoNothing;
        try
        {
            var uri = new Uri($"/LaunchLess;component/Assets/Connections/{name}.svg", UriKind.Relative);
            using var stream = System.Windows.Application.GetResourceStream(uri)?.Stream;
            if (stream is null) return Binding.DoNothing;
            var document = XDocument.Load(stream);
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var path in document.Descendants().Where(element => element.Name.LocalName == "path"))
                if (path.Attribute("d")?.Value is { Length: > 0 } data) group.Children.Add(Geometry.Parse(data));
            group.Freeze();
            _cache[name] = group;
            return group;
        }
        catch (Exception error) when (error is IOException or XmlException or FormatException or InvalidOperationException)
        {
            _cache[name] = null;
            return Binding.DoNothing;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>The mark of a platform or store as a geometry.</summary>
public sealed class FriendProviderLogoConverter : IValueConverter
{
    private static readonly ConnectionLogoGeometryConverter Geometries = new();

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string provider && StoreLogos.AssetFor(provider) is { } asset
            ? Geometries.Convert(asset, typeof(Geometry), parameter, culture) as Geometry
            : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>The colour of a friend's state: green playing, blue online, amber away, red busy; nothing otherwise.</summary>
public sealed class FriendAvailabilityBrushConverter : IValueConverter
{
    public static readonly SolidColorBrush Playing = Frozen(0x5C, 0xC2, 0x5F), Online = Frozen(0x4F, 0xA3, 0xF7),
        Away = Frozen(0xE0, 0xA4, 0x3A), Busy = Frozen(0xE2, 0x5C, 0x5C);

    public static Brush For(Models.Friends.FriendAvailability availability) => availability switch
    {
        Models.Friends.FriendAvailability.Playing => Playing,
        Models.Friends.FriendAvailability.Online => Online,
        Models.Friends.FriendAvailability.Away => Away,
        Models.Friends.FriendAvailability.Busy => Busy,
        _ => Brushes.Transparent
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Models.Friends.FriendAvailability availability ? For(availability) : Brushes.Transparent;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// Which connection button a platform of the friends settings shows, from its name and state: "connect" and "disconnect" for
/// the platforms whose sign-in lives in the friends settings (Xbox, PlayStation), "library" for those connected in Connections.
/// </summary>
public sealed class FriendsConnectionActionConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not string provider || values[1] is not Models.Friends.FriendListState state) return Visibility.Collapsed;
        var own = provider is "Xbox" or "PlayStation";
        var disconnected = state is Models.Friends.FriendListState.NotConnected or Models.Friends.FriendListState.NeedsReconnect;
        var visible = (parameter as string) switch
        {
            "connect" => own && disconnected,
            "disconnect" => own && state != Models.Friends.FriendListState.NotConnected,
            "library" => !own && disconnected,
            _ => false
        };
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class FileImageConverter : IValueConverter
{
    internal bool LocalOnly { get; set; }
    private readonly Dictionary<string, WeakReference<BitmapImage>> _images = new();
    private readonly Dictionary<string, DateTimeOffset> _failedRemoteKeys = new(StringComparer.Ordinal);

    private const int CacheCapacity = 512;
    private static readonly TimeSpan FailedRemoteTtl = TimeSpan.FromMinutes(5);

    private void Remember(string key, BitmapImage image)
    {
        // Weak references release pixels, but their path strings also need a bound.
        if (_images.Count >= CacheCapacity)
        {
            foreach (var expired in _images.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToArray())
                _images.Remove(expired);
            if (_images.Count >= CacheCapacity) _images.Remove(_images.Keys.First());
        }
        _images[key] = new WeakReference<BitmapImage>(image);
    }

    private bool IsRecentlyFailedRemote(string key)
    {
        if (!_failedRemoteKeys.TryGetValue(key, out var failedAt)) return false;
        if (DateTimeOffset.UtcNow - failedAt < FailedRemoteTtl) return true;
        _failedRemoteKeys.Remove(key);
        return false;
    }

    private void RememberFailedRemote(string key)
    {
        var now = DateTimeOffset.UtcNow;
        if (_failedRemoteKeys.Count >= CacheCapacity)
        {
            foreach (var expired in _failedRemoteKeys.Where(pair => now - pair.Value >= FailedRemoteTtl).Select(pair => pair.Key).ToArray())
                _failedRemoteKeys.Remove(expired);
            if (_failedRemoteKeys.Count >= CacheCapacity) _failedRemoteKeys.Remove(_failedRemoteKeys.Keys.First());
        }
        _failedRemoteKeys[key] = now;
    }

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path)
        {
            return null;
        }

        try
        {
            var decodeWidth = parameter?.ToString() == "native" ? 0
                : int.TryParse(parameter?.ToString(), out var width) ? Math.Clamp(width, 24, 1600) : 480;
            var isRemote = Uri.TryCreate(path, UriKind.Absolute, out var sourceUri) && sourceUri.Scheme == Uri.UriSchemeHttps;
            if (isRemote && LocalOnly) return null;
            if (!isRemote && PreparedImageCache.Get(path, decodeWidth) is { } prepared) return prepared;
            if (LocalOnly) return null;
            var cacheKey = $"{decodeWidth}:{path}";
            if (isRemote)
            {
                if (IsRecentlyFailedRemote(cacheKey)) return null;
                if (_images.TryGetValue(cacheKey, out var cached) && cached.TryGetTarget(out var existing))
                    return existing;
            }

            if (Uri.TryCreate(path, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps)
            {
                var remoteImage = new BitmapImage();
                remoteImage.BeginInit();
                remoteImage.UriSource = uri;
                remoteImage.CacheOption = BitmapCacheOption.OnDemand;
                // WPF's LateBoundBitmapDecoder inserts remote decoders into ImagingCache keyed
                // only by URI. Reusing a cached WIC JPEG decoder across different DecodePixelWidth
                // values (such as 312 px featured thumbnails and 1600 px previews) corrupts its
                // DCT LOD state and crops high-resolution JPEGs to the top-left quarter.
                // FileImageConverter already caches bitmaps per (decodeWidth, url), and WinINet
                // still serves repeated requests from the HTTP disk cache.
                remoteImage.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                remoteImage.DecodePixelWidth = decodeWidth;
                remoteImage.EndInit();
                Remember(cacheKey, remoteImage);
                if (!remoteImage.IsFrozen && remoteImage.IsDownloading)
                {
                    EventHandler? completed = null;
                    EventHandler<ExceptionEventArgs>? failed = null;
                    void Detach()
                    {
                        if (completed is not null) remoteImage.DownloadCompleted -= completed;
                        if (failed is not null)
                        {
                            remoteImage.DownloadFailed -= failed;
                            remoteImage.DecodeFailed -= failed;
                        }
                    }
                    completed = (_, _) => Detach();
                    failed = (_, _) =>
                    {
                        Detach();
                        if (_images.TryGetValue(cacheKey, out var entry) && entry.TryGetTarget(out var current) && ReferenceEquals(current, remoteImage))
                            _images.Remove(cacheKey);
                        RememberFailedRemote(cacheKey);
                    };
                    remoteImage.DownloadCompleted += completed;
                    remoteImage.DownloadFailed += failed;
                    remoteImage.DecodeFailed += failed;
                }
                return remoteImage;
            }

            if (!File.Exists(path))
            {
                return null;
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // PreparedImageCache already caches per (decodeWidth, path); bypass WPF's URI-only ImagingCache so
            // decoding the same local high-res JPEG at thumbnail and full-screen widths cannot crop/zoom via WIC DCT LOD.
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.DecodePixelWidth = decodeWidth;
            image.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            PreparedImageCache.Remember(path, decodeWidth, image);
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
