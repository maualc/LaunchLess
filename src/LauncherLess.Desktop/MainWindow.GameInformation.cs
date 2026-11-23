using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private void DesktopGameInformation_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid { Children.Count: 2 } grid || !e.WidthChanged) return;
        var narrow = e.NewSize.Width < 765;
        grid.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        var sidebar = (FrameworkElement)grid.Children[1];
        Grid.SetColumn(sidebar, narrow ? 0 : 1);
        Grid.SetRow(sidebar, narrow ? 1 : 0);
        sidebar.Margin = narrow ? new Thickness(0, 20, 0, 0) : new Thickness(20, 0, 0, 0);
        if (_desktopDescriptionHost is { } description)
            description.Margin = narrow ? new Thickness(12, 0, 12, 0) : new Thickness(40, 0, 40, 0);
    }
}
