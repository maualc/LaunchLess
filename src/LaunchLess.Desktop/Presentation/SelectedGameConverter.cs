using System.Globalization;
using System.Windows;
using System.Windows.Data;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop.Presentation;

public sealed class SelectedGameConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values.Length == 2 && values[0] is long id && values[1] is long selected && id == selected;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// O(1) multi-selection lookup for Grid cards, List rows, and Table checkboxes.
/// Bindings: [0] Game.Id (long), [1] LibrarySelectionState, [2] LibrarySelectionState.Version (long).
/// </summary>
public sealed class GameMultiSelectedConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var selected = values.Length >= 2 && values[0] is long id && values[1] is LibrarySelectionState state && state.Contains(id);
        if (targetType == typeof(Visibility))
            return selected ? Visibility.Visible : Visibility.Collapsed;
        return selected;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
