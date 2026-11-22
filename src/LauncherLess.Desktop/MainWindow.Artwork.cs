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

    private void GameCoverImage_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is not Image image || image.DataContext is not Models.Game game) return;
        var candidates = game.ArtworkCandidates.ToArray();
        var current = image.Tag is ValueTuple<long, string> state && state.Item1 == game.Id
            ? state.Item2
            : game.ArtworkSource;
        var index = Array.IndexOf(candidates, current);
        var next = index >= 0 && index + 1 < candidates.Length ? candidates[index + 1] : null;
        if (next is null) return;
        image.Tag = (game.Id, next);
        if (TryFindResource("FileImage") is Presentation.FileImageConverter converter)
        {
            var decodeWidth = image.ActualWidth is > 0 and <= 100 ? "160" : "480";
            image.Source = converter.Convert(next, typeof(System.Windows.Media.ImageSource), decodeWidth,
                System.Globalization.CultureInfo.CurrentCulture) as System.Windows.Media.ImageSource;
        }
        e.Handled = true;
    }
}
