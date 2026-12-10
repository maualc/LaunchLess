using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace LaunchLess.Desktop.Presentation;

public sealed class HeatmapLevelOpacityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not int level) return 0.12d;
        return level switch
        {
            1 => 0.30d,
            2 => 0.54d,
            3 => 0.78d,
            >= 4 => 1.0d,
            _ => 0.0d
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
