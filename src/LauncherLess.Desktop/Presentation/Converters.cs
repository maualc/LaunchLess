using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Presentation;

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

public sealed class CollectionLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        LauncherLess.Desktop.ViewModels.MainViewModel.SteamSourceFilter => "Steam",
        LauncherLess.Desktop.ViewModels.MainViewModel.EpicSourceFilter => "Epic Games",
        LauncherLess.Desktop.ViewModels.MainViewModel.GogSourceFilter => "GOG",
        LauncherLess.Desktop.ViewModels.MainViewModel.RockstarSourceFilter => "Rockstar Games",
        _ => value
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class FileImageConverter : IValueConverter
{
    private readonly Dictionary<string, WeakReference<BitmapImage>> _images = new();

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path)
        {
            return null;
        }

        try
        {
            var decodeWidth = int.TryParse(parameter?.ToString(), out var width) ? Math.Clamp(width, 24, 1600) : 480;
            var cacheKey = $"{decodeWidth}:{path}";
            if (_images.TryGetValue(cacheKey, out var cached) && cached.TryGetTarget(out var existing))
            {
                return existing;
            }

            if (Uri.TryCreate(path, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps)
            {
                var remoteImage = new BitmapImage();
                remoteImage.BeginInit();
                remoteImage.UriSource = uri;
                remoteImage.CacheOption = BitmapCacheOption.OnDemand;
                remoteImage.DecodePixelWidth = decodeWidth;
                remoteImage.EndInit();
                _images[cacheKey] = new WeakReference<BitmapImage>(remoteImage);
                return remoteImage;
            }

            if (!File.Exists(path))
            {
                return null;
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = decodeWidth;
            image.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            _images[cacheKey] = new WeakReference<BitmapImage>(image);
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
