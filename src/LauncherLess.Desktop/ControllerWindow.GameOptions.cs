using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop;

// The options of a game, in a list over its page: what can be done with the game besides playing it.
public sealed partial class ControllerWindow
{
    private void ShowGameOptions(Game game, FrameworkElement? anchor)
    {
        // opened from the menu button, the list belongs to the options button of the page wherever the focus is
        anchor ??= _gameBands.SelectMany(band => band.Items).FirstOrDefault(item => Equals(item.Tag, "console-game-options"));
        _vm.SelectLibraryGameCommand.Execute(game);
        var panel = new StackPanel();
        var heading = Text("Opciones del juego", 30);
        heading.Margin = new Thickness(4, 0, 0, 2);
        panel.Children.Add(heading);
        var name = RawText(game.Title, 18);
        name.Margin = new Thickness(4, 0, 0, 12);
        name.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(name);

        var generation = _detailsRenderGeneration;
        var achievementCopy = game.SourceCopies.FirstOrDefault(copy => copy.Store == "Steam" && !copy.IsRetired)
            ?? game.SourceCopies.FirstOrDefault(copy => copy.Store == "Epic" && !copy.IsRetired);
        if (achievementCopy is not null)
            panel.Children.Add(CreateConsoleActionButton("game-option-achievements", "Logros", "Logros", () =>
            {
                Dismiss();
                OpenGameAchievements(game, achievementCopy, fromHome: false);
            }));
        panel.Children.Add(CreateConsoleActionButton("game-option-favorite",
            game.IsFavorite ? "Quitar de favoritos" : "Añadir a favoritos", game.IsFavorite ? "Quitar favorito" : "Favorito", () =>
            {
                Dismiss();
                _ = Safe(() => ToggleDetailFavoriteAsync(game, generation));
            }));
        panel.Children.Add(CreateConsoleActionButton("game-option-hidden",
            game.IsHidden ? "Mostrar en biblioteca" : "Ocultar juego", game.IsHidden ? "Mostrar" : "Ocultar", () =>
            {
                Dismiss();
                _ = Safe(async () =>
                {
                    _vm.SelectedGame = game;
                    await _vm.ToggleHiddenCommand.ExecuteAsync();
                    await ReloadAsync();
                });
            }));
        panel.Children.Add(CreateConsoleActionButton("game-option-saves", LocalizationService.TranslateKey("GameSavesLabel"), "Descargas", () =>
        {
            Dismiss();
            _ = Safe(() => OpenGameSaveManagerAsync(game));
        }));
        var installed = game.Copies.Where(copy => copy.IsInstalled).ToArray();
        if (installed.Length > 0)
            panel.Children.Add(CreateConsoleActionButton("game-option-uninstall", "Uninstall", "Limpiar", () =>
            {
                Dismiss();
                ShowDetailUninstallOptions(game, installed);
            }));
        panel.Children.Add(CreateConsoleActionButton("game-option-edit", "Edit on desktop", "Editar", () =>
        {
            Dismiss();
            _vm.SelectedGame = game;
            _desktop(0);
            _vm.EditGameCommand.Execute(null);
        }));
        ShowSelectorPopup(panel, anchor);
    }
}
