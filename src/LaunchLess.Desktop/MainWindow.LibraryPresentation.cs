using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private GameUninstallService? _uninstaller;
    private readonly HashSet<long> _uninstalling = [];
    private readonly HashSet<long> _deletingGames = [];
    private GameCopy? _pendingUninstall;
    private bool _checkingInstallation;
    private long? _detailGameId;
    private int _detailViewGeneration;

    private void SelectedGameScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.Delta == 0) return;
        var wheelLines = SystemParameters.WheelScrollLines == 0 ? 3 : SystemParameters.WheelScrollLines;
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, scroll);)
        {
            if (node is ComboBox { IsDropDownOpen: true }) return;
            if (node is TextBox { AcceptsReturn: true } or Slider) return;
            if (node is ScrollViewer nested && nested.ScrollableHeight > 0.5)
            {
                var scrollingDown = e.Delta < 0;
                var canScrollNested = scrollingDown
                    ? nested.VerticalOffset < nested.ScrollableHeight - 0.5
                    : nested.VerticalOffset > 0.5;
                if (canScrollNested)
                {
                    var nestedStep = wheelLines < 0 ? nested.ViewportHeight : 16d * wheelLines;
                    nested.ScrollToVerticalOffset(nested.VerticalOffset - e.Delta / 120d * nestedStep);
                    e.Handled = true;
                    return;
                }
            }
            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        var step = wheelLines < 0 ? scroll.ViewportHeight : 16d * wheelLines;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta / 120d * step);
        e.Handled = true;
    }

    private void SelectedGameScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateDesktopGameStickyBar();

    private void UpdateDesktopGameStickyBar()
    {
        if (DesktopGameStickyBar is null || SelectedGameScroll is null || _viewModel is null) return;
        if (_viewModel.IsLibraryHome || _viewModel.SelectedGame is null)
        {
            DesktopGameStickyBar.Visibility = Visibility.Collapsed;
            return;
        }
        var heroSection = FindMediaGalleryControl<FrameworkElement>("DesktopGameHeroSection");
        var threshold = heroSection is { ActualHeight: > 100 } ? heroSection.ActualHeight - 12d : 320d;
        DesktopGameStickyBar.Visibility = SelectedGameScroll.VerticalOffset >= threshold
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ScrollSelectedGameToTop_Click(object sender, RoutedEventArgs e) => SelectedGameScroll.ScrollToTop();

    private void InitializeLibraryPresentation()
    {
        _uninstaller = new GameUninstallService(_store, downloads: _viewModel.Downloads);
        PropertyChangedEventHandler selectedGameScrollHandler = (_, e) =>
        {
            if (e.PropertyName == nameof(_viewModel.IsLibraryHome))
            {
                UpdateDesktopGameStickyBar();
                return;
            }
            if (e.PropertyName != nameof(_viewModel.SelectedGame)) return;
            var id = _viewModel.SelectedGame?.Id;
            var changedGame = _detailGameId != id;
            var offset = changedGame ? 0 : SelectedGameScroll.VerticalOffset;
            if (changedGame && DesktopGameStickyBar is not null)
                DesktopGameStickyBar.Visibility = Visibility.Collapsed;
            _detailGameId = id;
            var generation = ++_detailViewGeneration;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (generation == _detailViewGeneration && _viewModel.SelectedGame?.Id == id)
                {
                    SelectedGameScroll.ScrollToVerticalOffset(offset);
                    UpdateDesktopGameStickyBar();
                }
            }));
        };
        _viewModel.PropertyChanged += selectedGameScrollHandler;
        EventHandler activatedHandler = async (_, _) =>
        {
            try { await CheckPendingInstallationAsync(); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.LibraryPresentation", "MainWindow.LibraryPresentation suppressed exception", diagnosticError); }
        };
        Activated += activatedHandler;
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= selectedGameScrollHandler;
            Activated -= activatedHandler;
        };
    }
    internal async void SidebarGame_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Game game } target) return;
        e.Handled = true;
        try
        {
            var menu = await BuildGameContextMenuAsync(game);
            if (_exitCancellation.IsCancellationRequested) return;
            menu.PlacementTarget = target; menu.Placement = PlacementMode.MousePoint;
            target.ContextMenu = menu; menu.IsOpen = true;
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }

    internal void LibraryCoverDownload_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is not Button { DataContext: Game game } button) return;
        var copies = game.Copies.Where(copy => !copy.IsRetired && !copy.IsInstalled).ToArray();
        var label = _viewModel.DownloadJobs.Any(job => job.GameId == game.Id && job.State is "Downloading" or "Paused")
            ? "Open Downloads" : copies.Length switch
        {
            0 => "Edit game source",
            1 when _viewModel.DownloadJobs.Any(job => job.GameCopyId == copies[0].Id && job.State is "Queued" or "Downloading" or "Paused" or "NeedsAccount" or "NeedsReview" or "SetupPending" or "Failed") => "Open Downloads",
            1 => _viewModel.GetLibraryCoverAction(copies[0], game.Title).Label,
            _ => "Choose installation platform"
        };
        button.ToolTip = LocalizationService.Translate(label);
        System.Windows.Automation.AutomationProperties.SetName(button, LocalizationService.Translate(label));
    }

    internal void LibraryCoverDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Game game } button) return;
        e.Handled = true;
        var currentGame = _viewModel.FindLibraryGame(game.Id);
        if (currentGame is null) return;
        if (_viewModel.DownloadJobs.Any(job => job.GameId == game.Id && job.State is "Downloading" or "Paused"))
        {
            _viewModel.SelectedPageIndex = 6;
            return;
        }

        var copies = currentGame.Copies.Where(copy => !copy.IsRetired && !copy.IsInstalled)
            .OrderBy(copy => _viewModel.GetLibraryCoverAction(copy, currentGame.Title).Kind is "managed" or "reconnect" ? 0 : 1)
            .ThenBy(copy => copy.DisplayLabel, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        if (currentGame.IsInstalled) return;
        if (copies.Length == 0)
        {
            _viewModel.SelectedGame = currentGame;
            DialogService.Show(this, LocalizationService.Format("No download destination is available for {0}. Edit the game source.", currentGame.Title), LocalizationService.Translate("Edit game source"), AppDialogButtons.OK, AppDialogKind.Information);
            _viewModel.EditGameCommand.Execute(null);
            return;
        }
        if (copies.Length == 1)
        {
            _ = RequestLibraryCoverDownloadAsync(currentGame.Id, copies[0].Id);
            return;
        }

        var menu = new ContextMenu { Padding = new Thickness(1) };
        foreach (var copy in copies)
        {
            var item = new MenuItem
            {
                Header = copy.DisplayLabel + " · " + LocalizationService.Translate(_viewModel.GetLibraryCoverAction(copy, currentGame.Title).Label),
                Icon = CreateLibraryContextMenuIcon("Descargas")
            };
            item.Click += async (_, _) => await RequestLibraryCoverDownloadAsync(currentGame.Id, copy.Id);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Top;
        button.ContextMenu = menu;
        menu.IsOpen = true;
        if (menu.Items[0] is MenuItem first) first.Focus();
    }

    private async Task RequestLibraryCoverDownloadAsync(long gameId, long copyId)
    {
        var game = _viewModel.FindLibraryGame(gameId);
        var copy = game?.Copies.FirstOrDefault(candidate => candidate.Id == copyId && !candidate.IsRetired && !candidate.IsInstalled);
        if (game is null || game.IsInstalled || copy is null) return;
        if (_viewModel.DownloadJobs.Any(job => job.GameCopyId == copy.Id
            && job.State is "Queued" or "Downloading" or "Paused" or "NeedsAccount" or "NeedsReview" or "SetupPending" or "Failed"))
        {
            _viewModel.SelectedPageIndex = 6;
            return;
        }
        try
        {
            _viewModel.SelectedGame = game;
            _viewModel.SelectedGameCopy = copy;
            var action = _viewModel.GetLibraryCoverAction(copy, game.Title);
            if (action.MissingClientStore is { } missingStore && ExternalClientAvailability.TryGetClientInfo(missingStore) is { } missingClient)
            {
                ShowClientOrActionWarning(
                    LocalizationService.FormatKey("ExternalClientMissingTitle", missingClient.DisplayName),
                    LocalizationService.FormatKey("ExternalClientMissingCoverMessage", missingClient.DisplayName),
                    missingStore);
                return;
            }
            switch (action.Kind)
            {
                case "managed": _viewModel.RequestDownload(game, copy); break;
                case "external": await _viewModel.OpenLibraryCoverTargetAsync(action, _exitCancellation.Token); break;
                case "reconnect":
                    _viewModel.SelectedPageIndex = 3;
                    _viewModel.SetStatusMessage(LocalizationService.Translate("Reconnect the account to install this game."));
                    break;
                case "edit": _viewModel.EditGameCommand.Execute(null); break;
                case "client" when action.Provider is "Steam" or "Epic" or "EA" or "EA app" or "Ubisoft" or "Rockstar" or "Rockstar Games" or "BattleNet" or "Xbox" or "Itch" or "itch.io":
                    DialogService.Show(this, LocalizationService.Format("Find {0} in the platform library.", game.Title), LocalizationService.Translate("Open platform library"), AppDialogButtons.OK, AppDialogKind.Information);
                    await OpenOfficialStoreClientAsync(action.Provider switch { "Rockstar Games" => "Rockstar", "EA app" => "EA", "itch.io" => "Itch", _ => action.Provider });
                    break;
                case "client" when action.Target is not null:
                    DialogService.Show(this, LocalizationService.Format("Find {0} in the platform library.", game.Title), LocalizationService.Translate("Open platform library"), AppDialogButtons.OK, AppDialogKind.Information);
                    await _viewModel.OpenLibraryCoverTargetAsync(action, _exitCancellation.Token);
                    break;
                default:
                    DialogService.Show(this, LocalizationService.Format("No download destination is available for {0}. Edit the game source.", game.Title), LocalizationService.Translate("Edit game source"), AppDialogButtons.OK, AppDialogKind.Information);
                    _viewModel.EditGameCommand.Execute(null);
                    break;
            }
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            var inferredMissing = ExternalClientAvailability.InferMissingClientStore(copy, error);
            ShowClientOrActionWarning(LocalizationService.Translate("Descargas"), LocalizationService.Translate(error.Message), inferredMissing);
        }
    }

    internal async void LibraryListGameMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Game game } target) return;
        e.Handled = true;
        try
        {
            var menu = await BuildGameContextMenuAsync(game);
            if (_exitCancellation.IsCancellationRequested) return;
            menu.PlacementTarget = target;
            menu.Placement = PlacementMode.Bottom;
            target.ContextMenu = menu;
            menu.IsOpen = true;
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }

    private async Task<ContextMenu> BuildGameContextMenuAsync(Game game)
    {
        var menu = new ContextMenu { Padding = new Thickness(1) };
        if (_viewModel.LibrarySelection.Count >= 2 && _viewModel.LibrarySelection.Contains(game.Id))
        {
            var bulkItem = new MenuItem
            {
                Header = LocalizationService.FormatKey("BulkContextMenuEditSelected", _viewModel.LibrarySelection.Count),
                Icon = CreateLibraryContextMenuIcon("Editar")
            };
            bulkItem.Click += async (_, _) => await OpenBulkEditorDialogAsync();
            menu.Items.Add(bulkItem);
            menu.Items.Add(new Separator());
        }
        void Action(string title, string iconName, Func<Game, Task> action, bool selectGame = true)
        {
            var item = new MenuItem { Header = LocalizationService.Translate(title), Icon = CreateLibraryContextMenuIcon(iconName) };
            item.Click += async (_, _) =>
            {
                try
                {
                    var current = _viewModel.FindLibraryGame(game.Id);
                    if (current is null) throw new InvalidOperationException(LocalizationService.Translate("El juego ya no está en esta vista. Actualiza la biblioteca."));
                    if (selectGame) _viewModel.SelectedGame = current;
                    await action(current);
                }
                catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
            };
            menu.Items.Add(item);
        }
        if (game.Copies.Count > 1)
        {
            var launch = new MenuItem
            {
                Header = LocalizationService.Translate("Iniciar o instalar"),
                Icon = CreateLibraryContextMenuIcon(game.Copies.Any(copy => !copy.IsInstalled) ? "Descargas" : "Jugar")
            };
            foreach (var copy in game.Copies)
            {
                var capability = _viewModel.GetCopyActionCapability(copy);
                var item = new MenuItem
                {
                    Header = copy.DisplayLabel + " · " + CopyActionLabel(copy),
                    Icon = CreateLibraryContextMenuIcon(CopyActionIcon(capability.ActionId)),
                    IsEnabled = capability.Available || !string.IsNullOrWhiteSpace(capability.Reason),
                    ToolTip = string.IsNullOrWhiteSpace(capability.Reason) ? null : LocalizationService.Translate(capability.Reason)
                };
                ToolTipService.SetShowOnDisabled(item, true);
                item.Click += async (_, _) =>
                {
                    var current = _viewModel.FindLibraryGame(game.Id);
                    var selectedCopy = current?.Copies.FirstOrDefault(candidate => candidate.Id == copy.Id);
                    if (current is null || selectedCopy is null) { _viewModel.SetStatusMessage(LocalizationService.Translate("La copia ya no está disponible.")); return; }
                    _viewModel.SelectedGame = current; _viewModel.SelectedGameCopy = selectedCopy;
                    await _viewModel.LaunchGameCommand.ExecuteAsync();
                };
                launch.Items.Add(item);
            }
            menu.Items.Add(launch);
        }
        else if (game.Copies.Count == 1)
        {
            var copy = game.Copies[0];
            var capability = _viewModel.GetCopyActionCapability(copy);
            var item = new MenuItem
            {
                Header = CopyActionLabel(copy),
                Icon = CreateLibraryContextMenuIcon(CopyActionIcon(capability.ActionId)),
                IsEnabled = capability.Available || !string.IsNullOrWhiteSpace(capability.Reason),
                ToolTip = string.IsNullOrWhiteSpace(capability.Reason) ? null : LocalizationService.Translate(capability.Reason)
            };
            ToolTipService.SetShowOnDisabled(item, true);
            item.Click += async (_, _) =>
            {
                var current = _viewModel.FindLibraryGame(game.Id);
                var selectedCopy = current?.Copies.FirstOrDefault(candidate => candidate.Id == copy.Id);
                if (current is null || selectedCopy is null) { _viewModel.SetStatusMessage(LocalizationService.Translate("La copia ya no está disponible.")); return; }
                _viewModel.SelectedGame = current; _viewModel.SelectedGameCopy = selectedCopy;
                await _viewModel.LaunchGameCommand.ExecuteAsync();
            };
            menu.Items.Add(item);
        }
        else Action("Iniciar", "Jugar", _ => _viewModel.LaunchGameCommand.ExecuteAsync());
        Action("Editar", "Editar", _ => { _viewModel.EditGameCommand.Execute(null); return Task.CompletedTask; });
        var addTo = new MenuItem { Header = LocalizationService.Translate("Add to"), Icon = CreateLibraryContextMenuIcon("Favorito") };
        void Destination(string title, bool included, Func<Game, bool, Task> update)
        {
            var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = included };
            if (included)
            {
                var check = new System.Windows.Shapes.Path { Data = System.Windows.Media.Geometry.Parse("M1,5 L4,8 L11,1"),
                    Width = 12, Height = 10, Stretch = System.Windows.Media.Stretch.Uniform, StrokeThickness = 1.6 };
                check.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
                item.Icon = check;
            }
            item.Click += async (_, _) =>
            {
                try
                {
                    var current = _viewModel.FindLibraryGame(game.Id);
                    if (current is null) return;
                    await update(current, item.IsChecked);
                }
                catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
            };
            addTo.Items.Add(item);
        }
        Destination(LocalizationService.Translate("Favoritos"), game.IsFavorite, async (current, included) =>
        {
            if (current.IsFavorite != included) await _viewModel.ToggleFavoriteForGameAsync(current);
        });
        foreach (var category in await _store.GetSidebarCollectionsAsync(_exitCancellation.Token))
            Destination(category.Name, category.GameIds.Contains(game.Id), async (current, included) =>
            {
                await using var lease = await _libraryOperationGate.EnterAsync(_exitCancellation.Token);
                await _store.SetGameCollectionMembershipAsync(current.Id, category.Id, included, _exitCancellation.Token);
                await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            });
        menu.Items.Add(addTo);
        if (_plugins is not null)
        {
            var pluginActions = await _plugins.GetGameActionsAsync(game, _exitCancellation.Token);
            if (pluginActions.Count > 0)
            {
                menu.Items.Add(new Separator { Style = (Style)FindResource("SidebarGameContextMenuSeparator") });
                var targetCollection = pluginActions.Count > 2
                    ? new MenuItem { Header = LocalizationService.TranslateKey("PluginsSettingsTitle"), Icon = CreateLibraryContextMenuIcon("Ajustes") }
                    : null;
                foreach (var pluginAction in pluginActions)
                {
                    var captured = pluginAction;
                    var item = new MenuItem
                    {
                        Header = $"{captured.Label} ({captured.PluginName})",
                        Icon = CreateLibraryContextMenuIcon("Ajustes")
                    };
                    item.Click += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
                    {
                        if (captured.ConfirmBeforeRun && !DialogService.Confirm(
                            this,
                            LocalizationService.FormatKey("PluginsActionConfirmRun", captured.Label, captured.PluginName, game.Title),
                            captured.PluginName,
                            LocalizationService.TranslateKey("PluginsActionRunVerb"),
                            AppDialogKind.Question))
                            return;
                        var res = await _plugins.ExecuteGameActionAsync(captured, game, _exitCancellation.Token);
                        if (!string.IsNullOrWhiteSpace(res.Message))
                            _viewModel.SetStatusMessage(res.Message);
                    }, "Plugins", _viewModel.SetStatusMessage);
                    if (targetCollection is not null) targetCollection.Items.Add(item);
                    else menu.Items.Add(item);
                }
                if (targetCollection is not null) menu.Items.Add(targetCollection);
            }
        }
        Action(game.IsHidden ? "Mostrar en biblioteca" : "Ocultar", game.IsHidden ? "Mostrar" : "Ocultar", _ => _viewModel.ToggleHiddenCommand.ExecuteAsync());
        var uninstall = new MenuItem
        {
            Header = LocalizationService.Translate("Desinstalar"),
            Icon = CreateLibraryContextMenuIcon("Limpiar"),
            ToolTip = LocalizationService.Translate("Comprobando las instalaciones…")
        };
        menu.Items.Add(new Separator { Style = (Style)FindResource("SidebarGameContextMenuSeparator") }); menu.Items.Add(uninstall);
        try
        {
            foreach (var copy in game.Copies)
            {
                var capability = await Task.Run(() => _uninstaller!.GetCapabilityAsync(copy, _exitCancellation.Token));
                var reason = LocalizationService.Translate(capability.Reason);
                var item = new MenuItem
                {
                    Header = copy.DisplayLabel + " · " + (string.IsNullOrWhiteSpace(capability.Location) ? LocalizationService.Translate("Sin instalación") : capability.Location),
                    Icon = CreateLibraryContextMenuIcon("Limpiar"),
                    IsEnabled = (capability.Available || capability.MissingClientStore is not null) && !_uninstalling.Contains(copy.Id),
                    ToolTip = reason
                };
                ToolTipService.SetShowOnDisabled(item, true);
                if (game.Copies.Count == 1)
                {
                    uninstall.IsEnabled = item.IsEnabled;
                    uninstall.ToolTip = reason + "\n" + capability.Location;
                    ToolTipService.SetShowOnDisabled(uninstall, true);
                    uninstall.Click += async (_, _) => await UninstallCopyAsync(game, copy, capability);
                }
                else
                {
                    item.Click += async (_, _) => await UninstallCopyAsync(game, copy, capability);
                    uninstall.Items.Add(item);
                }
            }
            if (game.Copies.Count == 0) { uninstall.IsEnabled = false; uninstall.ToolTip = LocalizationService.Translate("No hay una copia con desinstalador verificable."); ToolTipService.SetShowOnDisabled(uninstall, true); }
        }
        catch (OperationCanceledException) { menu.IsOpen = false; }
        catch (Exception error) { uninstall.IsEnabled = false; uninstall.ToolTip = error.Message; }

        if (game.IsUserAdded)
        {
            var delete = new MenuItem
            {
                Header = LocalizationService.TranslateKey("DeleteUserGameAction"),
                Icon = CreateLibraryContextMenuIcon("Limpiar")
            };
            delete.Click += async (_, _) => await DeleteUserAddedGameFromUiAsync(game.Id);
            menu.Items.Add(delete);
        }

        ApplyCompactSidebarMenuItemStyle(menu);
        return menu;
    }

    private async Task DeleteUserAddedGameFromUiAsync(long gameId)
    {
        if (!_deletingGames.Add(gameId)) return;
        try
        {
            var current = _viewModel.FindLibraryGame(gameId);
            if (current is null)
            {
                _viewModel.SetStatusMessage(LocalizationService.TranslateKey("DeleteUserGameMissing"));
                return;
            }
            if (!current.IsUserAdded)
            {
                _viewModel.SetStatusMessage(LocalizationService.TranslateKey("DeleteUserGameNotAllowed"));
                return;
            }
            if (await _store.HasRunningSessionAsync(current.Id, _exitCancellation.Token))
            {
                _viewModel.SetStatusMessage(LocalizationService.TranslateKey("DeleteUserGameRunning"));
                return;
            }

            var confirmed = DialogService.Confirm(
                this,
                LocalizationService.FormatKey("DeleteUserGameConfirmMessage", current.Title),
                LocalizationService.TranslateKey("DeleteUserGameTitle"),
                LocalizationService.TranslateKey("DeleteUserGameConfirmAction"),
                AppDialogKind.Warning);
            if (!confirmed) return;

            await using var lease = await _libraryOperationGate.EnterAsync(_exitCancellation.Token);
            current = _viewModel.FindLibraryGame(gameId);
            if (current is null) return;
            await _viewModel.DeleteUserAddedGameAsync(current, _exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
        finally { _deletingGames.Remove(gameId); }
    }

    private void ApplyCompactSidebarMenuItemStyle(ItemsControl parent)
    {
        var itemStyle = (Style)FindResource("SidebarGameContextMenuItem");
        foreach (var item in parent.Items)
        {
            if (item is not MenuItem menuItem) continue;
            menuItem.Style = itemStyle;
            ApplyCompactSidebarMenuItemStyle(menuItem);
        }
    }

    private string CopyActionLabel(GameCopy copy) =>
        LocalizationService.Translate(_viewModel.GetCopyActionCapability(copy).Label);
    private static string CopyActionIcon(string actionId) => actionId switch
    {
        "launch.local" or "launch.managed" or "launch.client" => "Jugar",
        "install.managed" or "install.client" => "Descargas",
        "open.store" or "open.client" => "Tiendas",
        _ => "Informacion"
    };
    private static FrameworkElement CreateLibraryContextMenuIcon(string name)
    {
        var icon = ControllerIcons.Create(name, 16);
        if (name != "Favorito" && name != "Quitar favorito")
            icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        return icon;
    }
    private async void UninstallSelectedCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game || _viewModel.SelectedGameCopy is not { IsInstalled: true } copy) return;
        try
        {
            var capability = await Task.Run(() => _uninstaller!.GetCapabilityAsync(copy, _exitCancellation.Token), _exitCancellation.Token);
            if (_viewModel.SelectedGame?.Id != game.Id || _viewModel.SelectedGameCopy?.Id != copy.Id) return;
            if (!capability.Available)
            {
                var translated = LocalizationService.Translate(capability.Reason);
                _viewModel.SetStatusMessage(translated);
                ShowClientOrActionWarning(LocalizationService.TranslateKey("ExternalClientUninstallUnavailableTitle"), translated, capability.MissingClientStore);
                return;
            }
            await UninstallCopyAsync(game, copy, capability);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            var translated = LocalizationService.Translate(error.Message);
            _viewModel.SetStatusMessage(translated);
            ShowClientOrActionWarning(LocalizationService.TranslateKey("ExternalClientUninstallUnavailableTitle"), translated, ExternalClientAvailability.InferMissingClientStore(copy, error));
        }
    }
    private async Task UninstallCopyAsync(Game game, GameCopy copy, UninstallCapability capability)
    {
        if (!capability.Available)
        {
            var translated = LocalizationService.Translate(capability.Reason);
            _viewModel.SetStatusMessage(translated);
            ShowClientOrActionWarning(LocalizationService.TranslateKey("ExternalClientUninstallUnavailableTitle"), translated, capability.MissingClientStore);
            return;
        }
        if (!_uninstalling.Add(copy.Id)) return;
        try
        {
            var confirmation = new UninstallConfirmationWindow(game.Title, copy.DisplayLabel, capability.Location, capability.Reason) { Owner = this };
            if (confirmation.ShowDialog() != true) return;
            var result = await Task.Run(() => _uninstaller!.UninstallAsync(copy, _exitCancellation.Token));
            if (result.ExitCode is { } code && code != 0) { _viewModel.SetStatusMessage(LocalizationService.Format("El desinstalador terminó con el código {0}. Puede haberse cancelado.", code)); return; }
            _pendingUninstall = copy;
            _viewModel.SetStatusMessage("Solicitud de desinstalación enviada. Se comprobará la instalación al regresar a LaunchLess.");
            await CheckPendingInstallationAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            var translated = LocalizationService.Translate(error.Message);
            _viewModel.SetStatusMessage("No se pudo desinstalar: " + translated);
            ShowClientOrActionWarning(LocalizationService.TranslateKey("ExternalClientUninstallUnavailableTitle"), translated, ExternalClientAvailability.InferMissingClientStore(copy, error));
        }
        finally { _uninstalling.Remove(copy.Id); }
    }
    private async Task CheckPendingInstallationAsync()
    {
        if (_checkingInstallation || _pendingUninstall is not { } pending || _exitCancellation.IsCancellationRequested) return;
        _checkingInstallation = true;
        try
        {
            if (pending.Store == "Epic")
                await Task.Run(async () => await _store.ReconcileEpicInstallationsAsync(new Services.Epic.EpicInstalledGameScanner().Scan(), _exitCancellation.Token), _exitCancellation.Token);
            await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            var games = await Task.Run(() => _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, _exitCancellation.Token), _exitCancellation.Token);
            var copy = games.SelectMany(game => game.Copies).FirstOrDefault(copy => copy.Id == pending.Id);
            if (copy is { IsInstalled: false }) { _pendingUninstall = null; _viewModel.SetStatusMessage("La copia ya no está instalada. Se conserva su historial."); }
            else _viewModel.SetStatusMessage("La copia sigue instalada; la desinstalación puede estar pendiente o haberse cancelado.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _viewModel.SetStatusMessage("No se pudo verificar la instalación: " + error.Message); }
        finally { _checkingInstallation = false; }
    }
}
