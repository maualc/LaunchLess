using System.Globalization;
using System.Windows.Data;

namespace LauncherLess.Desktop.Presentation;

public sealed class SelectedGameConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values.Length == 2 && values[0] is long id && values[1] is long selected && id == selected;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
