using System.Windows;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private void ManageGameSaves_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        var manager = new GameSaveManagerWindow(_store, _viewModel.GameSaveSnapshots, _viewModel.LudusaviTools, game,
            () => _viewModel.GameLauncher.IsGameSessionActive(game.Id)) { Owner = this };
        manager.ShowDialog();
    }
}
