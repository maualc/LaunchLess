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
        var layers = await Services.Emulation.EmulatorLayeredConfigService.LoadAsync(_store, ct);
        var biosVerifier = new Services.Emulation.BiosVerificationService();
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
            var discNote = Path.GetExtension(content).Equals(".m3u", StringComparison.OrdinalIgnoreCase)
                ? " · Multidisco (.m3u)"
                : "";
            panel.Children.Add(RawText($"{engine}{core} · {Path.GetFileName(content)}{discNote}", 17));

            if (profile is not null)
            {
                var biosResults = biosVerifier.VerifySystem(profile.SystemKey, [profile]);
                var missingReq = biosResults.Count(b => !b.Requirement.IsOptional && b.Status != Models.Emulation.BiosVerificationStatus.Verified);
                if (biosResults.Count > 0)
                {
                    var biosText = missingReq == 0
                        ? "BIOS: verificada"
                        : $"BIOS: faltan {missingReq} archivos requeridos";
                    var biosLine = RawText(biosText, 15);
                    biosLine.SetResourceReference(TextBlock.ForegroundProperty, missingReq == 0 ? "MutedBrush" : "ErrorBrush");
                    panel.Children.Add(biosLine);
                }

                var resolved = Services.Emulation.EmulatorLayeredConfigService.Resolve(
                    layers, profile.PresetKey, profile.SystemKey, $"game:{game.Id}");
                var overridden = resolved.Settings.Where(s => s.EffectiveScope != Services.Emulation.EmulatorConfigLayerScope.Default).ToArray();
                if (overridden.Length > 0)
                {
                    var summary = string.Join(" · ", overridden.Take(3).Select(s => $"{s.DisplayName}: {s.EffectiveValue} ({s.InheritanceLabel})"));
                    var cfgLine = RawText(summary, 15);
                    cfgLine.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    panel.Children.Add(cfgLine);
                }

                var capturedProfile = profile;
                var capturedRom = content;
                var capturedCopy = copy;
                panel.Children.Add(CreateConsoleActionButton("emulation-switch-emu-" + copy.Id, "Cambiar emulador / core", "Ajustes", () =>
                {
                    Dismiss();
                    _ = Safe(() => ShowConsoleSwitchEmulatorModalAsync(game, capturedCopy, anchor, generation));
                }));
                var discs = await _store.GetRomDiscEntriesAsync(copy.Id, ct);
                if (discs.Count > 1)
                {
                    panel.Children.Add(CreateConsoleActionButton("emulation-switch-disc-" + copy.Id, $"Cambiar disco ({discs.Count} discos)", "Ajustes", () =>
                    {
                        Dismiss();
                        _ = Safe(() => ShowConsoleSwitchDiscModalAsync(game, capturedCopy, discs, anchor, generation));
                    }));
                }
                var extras = await _store.GetRomGameExtrasAsync(copy.Id, ct);
                var manualPdf = !string.IsNullOrWhiteSpace(extras?.ManualPdfPath) && File.Exists(extras.ManualPdfPath)
                    ? extras.ManualPdfPath
                    : Services.Emulation.RomManualService.FindLocalManualPdf(copy.ExternalId, game.Title);
                if (!string.IsNullOrWhiteSpace(manualPdf) && File.Exists(manualPdf))
                {
                    var capturedPdf = manualPdf;
                    panel.Children.Add(CreateConsoleActionButton("emulation-manual-" + copy.Id, "Ver manual PDF", "Checklist", () =>
                    {
                        Dismiss();
                        new RomManualViewerWindow(this, capturedPdf, game.Title).ShowDialog();
                    }));
                }
                panel.Children.Add(CreateConsoleActionButton("emulation-states-" + copy.Id, "Estados del emulador", "Descargas", () =>
                {
                    Dismiss();
                    _ = Safe(() => ShowConsoleEmulatedSaveStatesAsync(game, capturedProfile, capturedRom, anchor, generation));
                }));
            }

            if (ready)
            {
                panel.Children.Add(CreateConsoleActionButton("emulation-test-" + copy.Id, "Relanzar prueba", "Jugar", () =>
                {
                    Dismiss();
                    _ = Safe(() => RunPrimaryActionAsync(game, copy));
                }));
            }
            else
            {
                panel.Children.Add(Text("Falta la ROM o el emulador. Abre el asistente en Escritorio para corregirlo.", 15));
                panel.Children.Add(CreateConsoleActionButton("emulation-fix-" + copy.Id, "Abrir ajustes en Escritorio", "Ajustes", () =>
                {
                    Dismiss();
                    _desktop(0);
                }));
            }
        }
        if (_closed || generation != _detailsRenderGeneration) return;
        panel.Children.Add(CreateConsoleActionButton("emulation-status-close", "Cerrar", "Atrás", Dismiss));
        ShowSelectorPopup(panel, anchor);
    }

    private async Task ShowConsoleSwitchEmulatorModalAsync(Game game, GameCopy copy, FrameworkElement? anchor, int generation)
    {
        var ct = _discoveryCancellation.Token;
        var profiles = (await _store.GetEmulatorProfilesAsync(ct)).Where(p => p.IsEnabled).ToArray();
        var extras = await _store.GetRomGameExtrasAsync(copy.Id, ct);
        if (_closed || generation != _detailsRenderGeneration) return;

        var panel = new StackPanel();
        panel.Children.Add(Text("Cambiar emulador / core", 26));
        panel.Children.Add(CreateConsoleActionButton("emu-override-inherit",
            (extras?.OverrideEmulatorProfileId is null ? "● " : "") + "Heredar de la carpeta/copia", "Ajustes", () =>
            {
                Dismiss();
                _ = Safe(async () =>
                {
                    var cur = await _store.GetRomGameExtrasAsync(copy.Id, ct)
                        ?? new Models.Emulation.RomGameExtras(copy.Id, null, "", "", "", "", "", null, DateTimeOffset.UtcNow);
                    await _store.SaveRomGameExtrasAsync(cur with { OverrideEmulatorProfileId = null }, ct);
                    _notice.Text = "Emulador restablecido al predeterminado.";
                });
            }));
        foreach (var profile in profiles)
        {
            var captured = profile;
            var active = extras?.OverrideEmulatorProfileId == profile.Id;
            panel.Children.Add(CreateConsoleActionButton($"emu-override-{profile.Id}",
                $"{(active ? "● " : "")}{profile.Name}" + (!string.IsNullOrWhiteSpace(profile.RetroArchCorePath) ? $" ({Path.GetFileNameWithoutExtension(profile.RetroArchCorePath)})" : ""),
                "Ajustes", () =>
                {
                    Dismiss();
                    _ = Safe(async () =>
                    {
                        var cur = await _store.GetRomGameExtrasAsync(copy.Id, ct)
                            ?? new Models.Emulation.RomGameExtras(copy.Id, null, "", "", "", "", "", null, DateTimeOffset.UtcNow);
                        await _store.SaveRomGameExtrasAsync(cur with { OverrideEmulatorProfileId = captured.Id }, ct);
                        _notice.Text = $"Emulador cambiado a {captured.Name}.";
                    });
                }));
        }
        panel.Children.Add(CreateConsoleActionButton("emu-override-cancel", "Cancelar", "Atrás", Dismiss));
        ShowSelectorPopup(panel, anchor);
    }

    private async Task ShowConsoleSwitchDiscModalAsync(
        Game game,
        GameCopy copy,
        IReadOnlyList<Models.Emulation.RomDiscEntry> discs,
        FrameworkElement? anchor,
        int generation)
    {
        var ct = _discoveryCancellation.Token;
        var extras = await _store.GetRomGameExtrasAsync(copy.Id, ct);
        if (_closed || generation != _detailsRenderGeneration) return;

        var panel = new StackPanel();
        panel.Children.Add(Text("Seleccionar disco", 26));
        panel.Children.Add(CreateConsoleActionButton("disc-auto",
            (extras?.PreferredDiscNumber is null ? "● " : "") + "Automático (lista .m3u / Disco 1)", "Jugar", () =>
            {
                Dismiss();
                _ = Safe(async () =>
                {
                    var cur = await _store.GetRomGameExtrasAsync(copy.Id, ct)
                        ?? new Models.Emulation.RomGameExtras(copy.Id, null, "", "", "", "", "", null, DateTimeOffset.UtcNow);
                    await _store.SaveRomGameExtrasAsync(cur with { PreferredDiscNumber = null }, ct);
                    _notice.Text = "Arranque multidisco automático activo.";
                });
            }));
        foreach (var disc in discs.OrderBy(d => d.DiscNumber))
        {
            var captured = disc;
            var active = extras?.PreferredDiscNumber == disc.DiscNumber;
            panel.Children.Add(CreateConsoleActionButton($"disc-pick-{disc.DiscNumber}",
                $"{(active ? "● " : "")}{disc.Label} · {Path.GetFileName(disc.DiscPath)}", "Jugar", () =>
                {
                    Dismiss();
                    _ = Safe(async () =>
                    {
                        var cur = await _store.GetRomGameExtrasAsync(copy.Id, ct)
                            ?? new Models.Emulation.RomGameExtras(copy.Id, null, "", "", "", "", "", null, DateTimeOffset.UtcNow);
                        await _store.SaveRomGameExtrasAsync(cur with { PreferredDiscNumber = captured.DiscNumber }, ct);
                        _notice.Text = $"Próximo arranque en {captured.Label}.";
                    });
                }));
        }
        panel.Children.Add(CreateConsoleActionButton("disc-generate-m3u", "Generar lista .m3u multidisco", "Ajustes", () =>
        {
            Dismiss();
            _ = Safe(async () =>
            {
                var m3u = await Services.Emulation.RomMultiDiscService.GenerateM3uPlaylistAsync(game.Title, discs, overwrite: false, ct: ct);
                if (!string.IsNullOrWhiteSpace(m3u))
                {
                    await _store.SaveRomDiscEntriesAsync(copy.Id, discs.Select(d => d with { M3uPath = m3u }).ToArray(), ct);
                    _notice.Text = $"Lista multidisco creada: {Path.GetFileName(m3u)}";
                }
            });
        }));
        panel.Children.Add(CreateConsoleActionButton("disc-cancel", "Cancelar", "Atrás", Dismiss));
        ShowSelectorPopup(panel, anchor);
    }

    private async Task ShowConsoleEmulatedSaveStatesAsync(
        Game game,
        Models.Emulation.EmulatorProfile profile,
        string romPath,
        FrameworkElement? anchor,
        int generation)
    {
        var ct = _discoveryCancellation.Token;
        var detailed = await Task.Run(() => Services.Emulation.EmulatorSaveManagerService.ScanSaveStatesDetailed(profile, romPath), ct);
        if (_closed || generation != _detailsRenderGeneration) return;

        var cfgPath = Services.Emulation.EmulatorConfigSyncService.ResolveConfigFilePath(profile);
        var hardcore = profile.PresetKey.Equals("retroarch", StringComparison.OrdinalIgnoreCase)
            ? Services.Emulation.RetroArchUdpClient.ReadHardcoreModeFromConfig(cfgPath)
            : Services.Emulation.RetroArchHardcoreMode.Disabled;

        var panel = new StackPanel();
        panel.Children.Add(Text("Estados del emulador", 28));
        var subtitle = RawText($"{profile.Name} · {Path.GetFileName(romPath)}", 16);
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(subtitle);

        foreach (var shared in detailed.SharedTargets.Take(2))
        {
            var note = RawText("⚠ " + shared.Description, 15);
            note.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            note.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(note);
        }

        if (detailed.Assigned.Count == 0)
        {
            panel.Children.Add(Text("No hay estados guardados compatibles con esta ROM.", 16));
        }
        else
        {
            foreach (var state in detailed.Assigned.Take(8))
            {
                var compat = Services.Emulation.EmulatorSaveManagerService.EvaluateCompatibility(state, profile, romPath, hardcore);
                var label = $"{state.FileName} · {(state.SlotNumber is { } slot ? $"slot {slot}" : "—")} · {(compat.CanDirectResume ? "Reanudar" : compat.Status.ToString())}";
                var capturedState = state;
                var capturedCompat = compat;
                panel.Children.Add(CreateConsoleActionButton("retro-state-" + state.FileName, label, compat.CanDirectResume ? "Jugar" : "Ajustes", () =>
                {
                    if (!capturedCompat.CanDirectResume)
                    {
                        _notice.Text = LocalizationService.Translate(capturedCompat.Reason);
                        return;
                    }
                    var tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "ResumeStates");
                    var args = Services.Emulation.EmulatorSaveManagerService.BuildResumeLaunchArguments(profile, romPath, capturedState, tempDir, hardcore);
                    if (args is null)
                    {
                        _notice.Text = LocalizationService.Translate(capturedCompat.Reason);
                        return;
                    }
                    Dismiss();
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo(profile.ExecutablePath)
                        {
                            WorkingDirectory = Path.GetDirectoryName(profile.ExecutablePath) ?? "",
                            UseShellExecute = false
                        };
                        foreach (var arg in args) psi.ArgumentList.Add(arg);
                        System.Diagnostics.Process.Start(psi);
                        _notice.Text = LocalizationService.Translate("Reanudando desde el estado seleccionado.");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    {
                        _notice.Text = error.Message;
                    }
                }));
            }
        }

        if (detailed.UnassignedOrAmbiguous.Count > 0)
        {
            var amb = RawText($"Estados ambiguos sin asignar: {detailed.UnassignedOrAmbiguous.Count}", 15);
            amb.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            panel.Children.Add(amb);
        }

        panel.Children.Add(CreateConsoleActionButton("retro-states-close", "Cerrar", "Atrás", Dismiss));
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
