using System.Windows;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private void ManageGameSaves_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        var manager = new GameSaveManagerWindow(this, _store, _viewModel.GameSaveSnapshots, _viewModel.LudusaviTools, game,
            () => _viewModel.GameLauncher.IsGameSessionActive(game.Id), _viewModel.CloudSaveSync);
        manager.ShowDialog();
    }
}
