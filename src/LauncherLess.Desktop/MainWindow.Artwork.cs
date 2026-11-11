using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private void SelectedHeroArtworkFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel viewModel) viewModel.AdvanceSelectedHeroArtwork();
    }

    private void SelectedHeroArtworkUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is not Image image || image.Source is null) return;
        image.BeginAnimation(OpacityProperty, null);
        image.Opacity = 0;
        image.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }

    private void SelectedGameLogoFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is not Image image || image.Parent is not Grid container) return;
        image.Visibility = Visibility.Collapsed;
        var title = container.Children.OfType<TextBlock>().FirstOrDefault();
        if (title is not null) title.Visibility = Visibility.Visible;
        e.Handled = true;
    }
}
