using System.Globalization;
using System.Windows.Data;

namespace LauncherLess.Desktop.Presentation;

public sealed class PlayingTrackConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string trackPath, string currentPath] && string.Equals(trackPath, currentPath, StringComparison.OrdinalIgnoreCase);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
