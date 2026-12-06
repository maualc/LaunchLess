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
        if (game.Copies.Any(copy => copy.Store == "Emulador" && !copy.IsRetired))
            panel.Children.Add(CreateConsoleActionButton("game-option-emulation", "Estado de emulación", "Ajustes", () =>
            {
                Dismiss();
                _ = Safe(() => ShowEmulatedCopyStatusAsync(game, anchor, generation));
            }));
        panel.Children.Add(CreateConsoleActionButton("game-option-metadata-sources", "Fuentes de metadatos", "Ajustes", () =>
        {
            Dismiss();
            _ = Safe(() => ShowGameMetadataSourcesAsync(game, anchor, generation));
        }));
        panel.Children.Add(CreateConsoleActionButton("game-option-launch-tools", LocalizationService.TranslateKey("LaunchToolsConsoleMenuLabel"), "Ajustes", () =>
        {
            Dismiss();
            _ = Safe(() => ShowGameLaunchToolsModalAsync(game));
        }));
        var installed = game.Copies.Where(copy => copy.IsInstalled).ToArray();
        if (installed.Length > 0)
            panel.Children.Add(CreateConsoleActionButton("game-option-uninstall", "Uninstall", "Limpiar", () =>
            {
                Dismiss();
                ShowDetailUninstallOptions(game, installed);
            }));
        if (_vm.Plugins is { } plugins)
        {
            var declActions = plugins.Manager.GetDeclarativeGameActions(game);
            foreach (var action in declActions)
            {
                var captured = action;
                panel.Children.Add(CreateConsoleActionButton(
                    $"game-option-plugin-{captured.PluginId}-{captured.ActionId}",
                    $"{captured.Label} ({captured.PluginName})",
                    "Ajustes",
                    () =>
                    {
                        Dismiss();
                        _ = Safe(async () =>
                        {
                            var combined = new Services.Plugins.CombinedPluginGameAction(
                                captured.PluginId, captured.PluginName, captured.ActionId, captured.Label,
                                IsDeclarative: true, DeclarativeUri: captured.TargetUri);
                            await plugins.ExecuteGameActionAsync(combined, game);
                        });
                    }));
            }
            if (plugins.HasCodeActionPlugins)
            {
                panel.Children.Add(CreateConsoleActionButton("game-option-plugin-actions", LocalizationService.TranslateKey("PluginsConsoleActionsTitle"), "Ajustes", () =>
                {
                    Dismiss();
                    _ = Safe(() => ShowCodePluginGameActionsAsync(game, anchor));
                }));
            }
        }
        panel.Children.Add(CreateConsoleActionButton("game-option-edit", "Edit on desktop", "Editar", () =>
        {
            Dismiss();
            _vm.SelectedGame = game;
            _desktop(0);
            _vm.EditGameCommand.Execute(null);
        }));
        ShowSelectorPopup(panel, anchor);
    }

    private async Task ShowGameMetadataSourcesAsync(Game game, FrameworkElement? anchor, int generation)
    {
        var snapshot = await _store.GetMetadataSnapshotAsync(game.Id, _discoveryCancellation.Token);
        if (_closed || generation != _detailsRenderGeneration) return;
        var panel = new StackPanel();
        panel.Children.Add(Text("Fuentes de metadatos", 28));
        foreach (var (slot, value) in snapshot.Fields.Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Value)))
        {
            var marker = value.IsManualOverride
                ? $" · {LocalizationService.Translate("edición manual")}"
                : value.PinnedProvider is { } pin ? $" · {LocalizationService.Format("fuente fijada ({0})", pin)}" : "";
            panel.Children.Add(RawText($"{MetadataManagerWindow.FieldLabel(slot)} · {LocalizationService.Translate(value.SourceLabel)}{marker}", 16));
        }
        foreach (var (slot, value) in snapshot.Images)
        {
            var marker = value.IsManual
                ? $" · {LocalizationService.Translate("manual")}"
                : value.PinnedProvider is { } pin ? $" · {LocalizationService.Format("fuente fijada ({0})", pin)}" : "";
            panel.Children.Add(RawText($"{MetadataManagerWindow.ImageLabel(slot)} · {LocalizationService.Translate(value.SourceLabel)}{marker}", 16));
        }
        if (panel.Children.Count == 1) panel.Children.Add(Text("Esta ficha aún no tiene metadatos guardados.", 16));
        panel.Children.Add(CreateConsoleActionButton("metadata-sources-close", "Cerrar", "Atrás", Dismiss));
        ShowSelectorPopup(panel, anchor);
    }

    private async Task ShowEmulatedCopyStatusAsync(Game game, FrameworkElement? anchor, int generation)
    {
        var ct = _discoveryCancellation.Token;
        var panel = new StackPanel();
        panel.Children.Add(Text("Estado de emulación", 28));
        foreach (var copy in game.Copies.Where(copy => copy.Store == "Emulador" && !copy.IsRetired))
        {
            var (emulated, profile, _) = await _store.ResolveEmulatedCopyAsync(copy, ct);
            var content = emulated.ExternalId;
            var executable = emulated.LaunchTarget;
            var ready = File.Exists(content) && File.Exists(executable);
            var core = !string.IsNullOrWhiteSpace(profile?.RetroArchCorePath) ? $" · {Path.GetFileNameWithoutExtension(profile.RetroArchCorePath)}" : "";
            var engine = profile?.Name ?? Path.GetFileNameWithoutExtension(executable) ?? "";
            panel.Children.Add(RawText($"{engine}{core} · {Path.GetFileName(content)}", 16));
            if (ready)
                panel.Children.Add(CreateConsoleActionButton("emulation-test-" + copy.Id, "Probar arranque", "Jugar", () =>
                {
                    Dismiss();
                    _ = Safe(() => RunPrimaryActionAsync(game, copy));
                }));
            else
                panel.Children.Add(Text("Comprueba la ubicación de la ROM y del emulador en Desktop.", 16));
        }
        if (_closed || generation != _detailsRenderGeneration) return;
        panel.Children.Add(CreateConsoleActionButton("emulation-status-close", "Cerrar", "Atrás", Dismiss));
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

    private async Task ShowCodePluginGameActionsAsync(Game game, FrameworkElement? anchor)
    {
        if (_vm.Plugins is null) return;
        var all = await _vm.Plugins.GetGameActionsAsync(game);
        var codeActions = all.Where(a => !a.IsDeclarative).ToArray();
        if (codeActions.Length == 0)
        {
            _notice.Text = LocalizationService.TranslateKey("PluginsConsoleNoActions");
            return;
        }

        var panel = new StackPanel();
        var heading = Text(LocalizationService.TranslateKey("PluginsConsoleActionsTitle"), 28);
        heading.Margin = new Thickness(4, 0, 0, 10);
        panel.Children.Add(heading);
        foreach (var action in codeActions)
        {
            var captured = action;
            panel.Children.Add(CreateConsoleActionButton(
                $"game-plugin-code-{captured.PluginId}-{captured.ActionId}",
                $"{captured.Label} ({captured.PluginName})",
                "Ajustes",
                () =>
                {
                    Dismiss();
                    _ = Safe(async () =>
                    {
                        var res = await _vm.Plugins.ExecuteGameActionAsync(captured, game);
                        if (!string.IsNullOrWhiteSpace(res.Message))
                            _notice.Text = LocalizationService.Translate(res.Message);
                    });
                }));
        }
        ShowSelectorPopup(panel, anchor);
    }

    private async Task ShowGameLaunchToolsModalAsync(Game game)
    {
        var tools = (await _store.GetGameLaunchToolsAsync(game.Id, _discoveryCancellation.Token)).ToList();
        if (_closed) return;
        var panel = new StackPanel();
        panel.Children.Add(Text(LocalizationService.TranslateKey("LaunchToolsConsoleMenuLabel"), 30));
        var subtitle = RawText(game.Title, 18);
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        subtitle.Margin = new Thickness(0, 4, 0, 12);
        panel.Children.Add(subtitle);

        var rowsHost = new StackPanel();
        string FormatToolRowLabel(GameLaunchTool tool)
        {
            var phaseText = tool.Phase switch
            {
                GameLaunchToolPhase.PreLaunch => LocalizationService.TranslateKey("LaunchToolsPhasePreLaunch"),
                GameLaunchToolPhase.PostExit => LocalizationService.TranslateKey("LaunchToolsPhasePostExit"),
                _ => LocalizationService.TranslateKey("LaunchToolsPhaseCompanion")
            };
            return (tool.IsEnabled ? "☑ " : "☐ ") + $"{tool.Name} · {phaseText}";
        }

        if (tools.Count == 0)
        {
            var empty = RawText(LocalizationService.TranslateKey("LaunchToolsConsoleEmpty"), 19);
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            empty.TextWrapping = TextWrapping.Wrap;
            empty.Margin = new Thickness(0, 8, 0, 12);
            rowsHost.Children.Add(empty);
        }
        else
        {
            for (var i = 0; i < tools.Count; i++)
            {
                var index = i;
                var label = FormatToolRowLabel(tools[index]);
                Button btn = null!;
                var toggling = false;
                btn = RawButton(label, () => _ = Safe(async () =>
                {
                    if (toggling || _closed) return;
                    toggling = true;
                    btn.IsEnabled = false;
                    try
                    {
                        var next = !tools[index].IsEnabled;
                        await _store.SetGameLaunchToolEnabledAsync(tools[index].Id, next, _discoveryCancellation.Token);
                        if (_closed) return;
                        tools[index] = tools[index] with { IsEnabled = next };
                        var updatedLabel = FormatToolRowLabel(tools[index]);
                        btn.Content = updatedLabel;
                        System.Windows.Automation.AutomationProperties.SetName(btn, updatedLabel);
                        ScheduleAccessibilityAppearance();
                    }
                    finally
                    {
                        toggling = false;
                        if (!_closed) btn.IsEnabled = true;
                    }
                }));
                btn.HorizontalContentAlignment = HorizontalAlignment.Left;
                btn.Margin = new Thickness(0, 0, 0, 8);
                rowsHost.Children.Add(btn);
            }
        }

        var latest = GameLaunchSessionLogStore.Shared.GetLatestLogForGame(game.Id);
        if (latest is { Events.Count: > 0 })
        {
            var logHeader = RawText(LocalizationService.TranslateKey("LaunchToolsLogHeading"), 19);
            logHeader.FontWeight = FontWeights.SemiBold;
            logHeader.Margin = new Thickness(0, 12, 0, 6);
            rowsHost.Children.Add(logHeader);
            foreach (var evt in latest.Events.TakeLast(4))
            {
                var entry = RawText($"[{evt.TimestampUtc.ToLocalTime():HH:mm}] {evt.ToolName}: {evt.Message}", 16);
                entry.TextWrapping = TextWrapping.Wrap;
                entry.SetResourceReference(TextBlock.ForegroundProperty, evt.Succeeded ? "MutedBrush" : "ErrorBrush");
                entry.Margin = new Thickness(0, 2, 0, 2);
                rowsHost.Children.Add(entry);
            }
        }

        panel.Children.Add(rowsHost);
        ShowModal(panel, width: 880);
    }
}
