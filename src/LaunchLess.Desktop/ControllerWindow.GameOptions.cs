using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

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
        panel.Children.Add(CreateConsoleActionButton("game-option-status",
            LocalizationService.TranslateKey("CompletionStatusLabel") + ": " + game.CompletionStatusLabel, "Checklist", () =>
            {
                Dismiss();
                ShowCompletionStatusSelector(game, anchor, generation);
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

    private void ShowCompletionStatusSelector(Game game, FrameworkElement? anchor, int generation)
    {
        var panel = new StackPanel();
        var heading = Text(LocalizationService.TranslateKey("CompletionStatusLabel"), 28);
        heading.Margin = new Thickness(4, 0, 0, 10);
        panel.Children.Add(heading);
        foreach (var statusId in GameCompletionStatus.AllIds)
        {
            var isCurrent = string.Equals(game.CompletionStatus, statusId, StringComparison.Ordinal);
            var label = GameCompletionStatus.TranslateLabel(statusId) + (isCurrent ? "  ✓" : "");
            panel.Children.Add(CreateConsoleActionButton("game-status-" + statusId, label, "Checklist", () =>
            {
                Dismiss();
                _ = Safe(async () =>
                {
                    await _vm.SetGameCompletionStatusAsync(game.Id, statusId);
                    var updated = _vm.FindLibraryGame(game.Id);
                    if (updated is not null && _detail?.Id == game.Id && generation == _detailsRenderGeneration)
                    {
                        _detail = updated;
                        RenderGameDetails(updated);
                    }
                });
            }));
        }
        ShowSelectorPopup(panel, anchor);
    }
}
