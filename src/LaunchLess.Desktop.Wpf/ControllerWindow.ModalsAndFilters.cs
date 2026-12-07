using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private void Search()
    {
        if (_screen == FriendsScreen && _detail is null) { OpenFriendsSearch(); return; }
        // (the search opens in the bar at the top, which these pages do not show)
        if (IsHomeTileScreen(_screen)) return;
        OpenInlineSearch(offers: _screen == "Ofertas");
    }
    // (profileName: the keys of the search, as when a profile is made, for a name of up to 32 characters)
    private void Keyboard(string title, string value, Action<string> accept, string extraCharacters = "", bool pushCurrentModal = false, bool profileName = false)
    {
        var panel = new StackPanel(); panel.Children.Add(Text(title, 32));
        var input = new TextBox { Text = value, FontSize = 26, MinHeight = 56 }; panel.Children.Add(input);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleTextBox(input, UsesModernConsolePresentation);
        if (profileName)
        {
            input.MaxLength = 32;
            input.Margin = new Thickness(0, 0, 0, 16);
            AddProfileNameKeyboard(panel, input);
            var nameActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            nameActions.Children.Add(Button("Limpiar", () => input.Clear()));
            nameActions.Children.Add(Button("Aceptar", () => { Dismiss(); accept(input.Text.Trim()); }));
            panel.Children.Add(nameActions); ShowModal(panel, pushCurrentModal);
            return;
        }
        var keys = new UniformGrid { Columns = 10, Margin = new Thickness(0, 15, 0, 10) };
        var keyboardCharacters = LocalizationService.CurrentCode == "es-ES" ? "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ÁÉÍÓÚÑ" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        foreach (var key in (keyboardCharacters + extraCharacters).Distinct()) { var ch = key; keys.Children.Add(Button(ch.ToString(), () => input.Text += ch)); }
        panel.Children.Add(keys);
        var actions = new WrapPanel(); actions.Children.Add(Button("Espacio", () => input.Text += " ")); actions.Children.Add(Button("Borrar", () => { if (input.Text.Length > 0) input.Text = input.Text[..^1]; })); actions.Children.Add(Button("Limpiar", () => input.Clear()));
        actions.Children.Add(Button("Aceptar", () => { Dismiss(); accept(input.Text.Trim()); })); panel.Children.Add(actions); ShowModal(panel, pushCurrentModal);
    }
    private async void Filters()
    {
        if (_screen == "Ofertas") { ShowControllerStoreFilters(); return; }
        await Safe(async () =>
        {
            var presets = await _library.PresetsAsync(); var collections = await _store.GetSidebarCollectionsAsync();
            var panel = new StackPanel(); panel.Children.Add(Text("Filtros guardados", 32));
            var current = _filter;
            var providers = new ComboBox
            {
                ItemsSource = ControllerLibraryService.ProviderOptions(current.Provider),
                DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = current.Provider, MinHeight = 56, FontSize = 24
            };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(providers, UsesModernConsolePresentation);
            panel.Children.Add(Text("Tienda (vacío: todas)", 20)); panel.Children.Add(providers);
            var categoryItems = new[] { new SidebarCollection(0, LocalizationService.Translate("Todas las colecciones"), new HashSet<long>()) }.Concat(collections).ToList();
            if (current.CollectionId is { } missingId && categoryItems.All(item => item.Id != missingId))
                categoryItems.Add(new SidebarCollection(missingId, LocalizationService.Format("Colección desconocida: {0}", missingId), new HashSet<long>()));
            var category = new ComboBox { ItemsSource = categoryItems, DisplayMemberPath = "Name", SelectedItem = categoryItems.FirstOrDefault(c => c.Id == current.CollectionId) ?? categoryItems[0], MinHeight = 56, FontSize = 24 };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(category, UsesModernConsolePresentation);
            panel.Children.Add(category);
            var fav = new CheckBox { Content = LocalizationService.Translate("Favoritos"), IsChecked = current.Favorites, MinHeight = 56 }; var installed = new CheckBox { Content = LocalizationService.Translate("Solo instalados"), IsChecked = current.Installed, MinHeight = 56 }; var hidden = new CheckBox { Content = LocalizationService.Translate("Ver ocultos"), IsChecked = current.Hidden, MinHeight = 56 };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(fav, UsesModernConsolePresentation);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(installed, UsesModernConsolePresentation);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(hidden, UsesModernConsolePresentation);
            panel.Children.Add(fav); panel.Children.Add(installed); panel.Children.Add(hidden);
            var sort = new ComboBox
            {
                ItemsSource = ControllerLibraryService.SortOptions(current.Sort),
                DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = current.Sort, MinHeight = 56, FontSize = 24
            }; panel.Children.Add(sort);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(sort, UsesModernConsolePresentation);
            ControllerFilter Read() => current with { Provider = providers.SelectedValue as string ?? current.Provider, CollectionId = category.SelectedItem is SidebarCollection c && c.Id != 0 ? c.Id : null, Favorites = fav.IsChecked == true, Installed = installed.IsChecked == true, Hidden = hidden.IsChecked == true, Sort = sort.SelectedValue as string ?? current.Sort };
            panel.Children.Add(Button("Aplicar", () => { _activeConsolePreset = null; _filter = Read(); Dismiss(); GoWithFilter("Biblioteca"); }));
            panel.Children.Add(Button("Guardar como…", () => { var preset = Read(); Dismiss(); Keyboard("Nombre del filtro", preset.Name, name => _ = Safe(async () => { if (name.Length is < 1 or > 80) throw new InvalidOperationException("El nombre debe tener entre 1 y 80 caracteres."); var saved = preset with { Id = Guid.NewGuid().ToString("N"), Name = name }; presets.Add(saved); await _library.SavePresetsAsync(presets); InvalidateConsolePresetsCache(); _filter = saved; await _store.SetPreferenceAsync("controller.lastPreset", saved.Id); GoWithFilter("Biblioteca"); })); }));
            foreach (var preset in presets)
            {
                var row = new WrapPanel(); row.Children.Add(RawAsyncButton(preset.Name, async () => { _filter = preset; await _store.SetPreferenceAsync("controller.lastPreset", preset.Id); Dismiss(); GoWithFilter("Biblioteca"); }));
                row.Children.Add(AsyncButton("Actualizar", async () => { var index = presets.FindIndex(p => p.Id == preset.Id); presets[index] = Read() with { Id = preset.Id, Name = preset.Name }; await _library.SavePresetsAsync(presets); InvalidateConsolePresetsCache(); Dismiss(); Filters(); }));
                row.Children.Add(Button("Renombrar", () => { Dismiss(); Keyboard("Nombre del filtro", preset.Name, name => _ = Safe(async () => { if (name.Length is < 1 or > 80) return; var index = presets.FindIndex(p => p.Id == preset.Id); presets[index] = preset with { Name = name }; await _library.SavePresetsAsync(presets); InvalidateConsolePresetsCache(); Filters(); })); }));
                row.Children.Add(AsyncButton("Eliminar", async () => { presets.Remove(preset); await _library.SavePresetsAsync(presets); InvalidateConsolePresetsCache(); Dismiss(); Filters(); })); panel.Children.Add(row);
            }
            panel.Children.Add(Button("Limpiar filtros", () => { _activeConsolePreset = null; _filter = new("current", "Biblioteca"); Dismiss(); GoWithFilter("Biblioteca"); })); ShowModal(panel);
        });
    }

    private void ShowControllerLibraryFilters()
    {
        if (_screen != "Biblioteca") return;
        var panel = new StackPanel();
        panel.Children.Add(Text("Filtros", 28));
        Button? selectedOption = null;

        void AddOption(string id, string label, bool compatibleOnly)
        {
            var isSelected = _libraryCompatibleOnly == compatibleOnly;
            var option = Button(LocalizationService.Translate(label) + (isSelected ? "  ✓" : ""),
                () => _ = Safe(() => SetLibraryCompatibilityFilterAsync(compatibleOnly)), translate: false);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(option, UsesModernConsolePresentation);
            option.MinHeight = 64;
            option.Margin = new Thickness(0, 0, 0, 8);
            option.Tag = "library-compatibility-filter:" + id;
            AutomationProperties.SetName(option, LocalizationService.Translate(label));
            if (isSelected) selectedOption = option;
            panel.Children.Add(option);
        }

        AddOption("all", "Todos los juegos", compatibleOnly: false);
        AddOption("compatible", "Compatible con mando", compatibleOnly: true);
        AddConsoleQuickPresetsToFilterPopup(panel, ref selectedOption);
        var savedFiltersOption = Button(LocalizationService.TranslateKey("ConsoleOpenSavedFiltersButton"), () => { Dismiss(); Filters(); }, translate: false);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(savedFiltersOption, UsesModernConsolePresentation);
        savedFiltersOption.MinHeight = 64;
        savedFiltersOption.Margin = new Thickness(0, 4, 0, 0);
        savedFiltersOption.Tag = "library-saved-filters-modal";
        panel.Children.Add(savedFiltersOption);
        ShowSelectorPopup(panel, System.Windows.Input.Keyboard.FocusedElement as FrameworkElement, selectedOption);
    }

    private async Task SetLibraryCompatibilityFilterAsync(bool compatibleOnly)
    {
        if (_libraryCompatibleOnly == compatibleOnly)
        {
            Dismiss();
            return;
        }

        await _store.SetPreferenceAsync(LibraryCompatibleOnlyPreferenceKey, compatibleOnly ? "true" : "false");
        _libraryCompatibleOnly = compatibleOnly;
        _page = 0;
        _focusedGame = null;
        Dismiss();
        if (_refreshing)
        {
            _generation++;
            _refreshing = false;
        }
        await ReloadAsync();
    }

    private Button CreateConsoleBackRow(Action action)
    {
        var button = Button("Volver", action);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(button, modern: true);
        button.MinHeight = 64;
        button.Margin = new Thickness(0, 8, 0, 0);
        button.Padding = new Thickness(16, 8, 16, 8);
        var icon = ControllerIcons.Create("Página anterior", 27);
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        var title = Text("Volver", 24);
        title.Margin = new Thickness(0);
        button.Content = LaunchLess.Desktop.Presentation.ConsoleComponents.CreateRowContent(icon, title, null);
        return button;
    }

    private void ApplyConsoleOverlayStyles(Panel content)
    {
        foreach (var control in Descendants(content).OfType<Control>())
        {
            switch (control)
            {
                case Button button:
                    if (VisualTreeHelper.GetParent(button) is StackPanel { Orientation: Orientation.Vertical })
                    {
                        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(button, modern: true);
                        button.Margin = new Thickness(0, 0, 0, 6);
                        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    }
                    else LaunchLess.Desktop.Presentation.ConsoleComponents.StyleButton(button, modern: true);
                    break;
                case CheckBox checkBox:
                    LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(checkBox, modern: true);
                    break;
                case ComboBox comboBox:
                    LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(comboBox, modern: true);
                    break;
                case TextBox textBox:
                    LaunchLess.Desktop.Presentation.ConsoleComponents.StyleTextBox(textBox, modern: true);
                    break;
            }
        }

        foreach (var list in Descendants(content).OfType<StackPanel>().Where(panel => panel.Orientation == Orientation.Vertical).ToArray())
        {
            for (var index = list.Children.Count - 2; index >= 0; index--)
            {
                if (list.Children[index] is not System.Windows.Controls.Button
                    || list.Children[index + 1] is not System.Windows.Controls.Button) continue;
                var divider = new Border { Height = 1, Margin = new Thickness(48, 0, 0, 0) };
                divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
                list.Children.Insert(index + 1, divider);
            }
        }
    }

    private void Context(Game game, FrameworkElement? anchor = null)
    {
        _vm.SelectLibraryGameCommand.Execute(game);
        var panel = new StackPanel();
        panel.Children.Add(Button("Ver ficha y copias", () => { Dismiss(); SaveCurrentViewPosition(); _detail = game; Render(); }));
        panel.Children.Add(AsyncButton(game.IsFavorite ? "Quitar favorito" : "Añadir favorito", async () => { _vm.SelectedGame = game; await _vm.ToggleFavoriteCommand.ExecuteAsync(); Dismiss(); await ReloadAsync(); }));
        panel.Children.Add(Button("Editar en escritorio", () => { _vm.SelectedGame = game; _desktop(0); _vm.EditGameCommand.Execute(null); }));
        foreach (var copy in game.Copies.Where(copy => copy.IsInstalled))
            panel.Children.Add(AsyncButton(LocalizationService.Translate("Uninstall · ") + copy.DisplayLabel,
                async () => await ShowUninstallConfirmationAsync(game, copy)));
        ShowActionMenu(panel, anchor ?? System.Windows.Input.Keyboard.FocusedElement as FrameworkElement);
    }

    private void ShowDetailUninstallOptions(Game game, IReadOnlyList<GameCopy> installedCopies)
    {
        if (installedCopies.Count == 1)
        {
            _ = Safe(() => ShowUninstallConfirmationAsync(game, installedCopies[0]));
            return;
        }

        var panel = new StackPanel();
        foreach (var copy in installedCopies)
        {
            panel.Children.Add(Button(copy.DisplayLabel, () => _ = Safe(async () =>
            {
                Dismiss();
                await ShowUninstallConfirmationAsync(game, copy);
            })));
        }
        ShowModal(panel);
    }

    private async Task ShowUninstallConfirmationAsync(Game game, GameCopy copy)
    {
        var service = new GameUninstallService(_store, downloads: _vm.Downloads);
        var capability = await service.GetCapabilityAsync(copy);
        if (!capability.Available)
        {
            ShowConsoleActionWarning(capability.Reason, capability.MissingClientStore, "ExternalClientUninstallUnavailableTitle");
            return;
        }
        var confirm = new StackPanel(); confirm.Children.Add(RawText(LocalizationService.Format("Uninstall {0}?", game.Title), 32));
        confirm.Children.Add(RawText(copy.DisplayLabel, 19));
        confirm.Children.Add(Text("Installation folder", 18));
        confirm.Children.Add(RawText(capability.Location, 18));
        confirm.Children.Add(RawText(LocalizationService.Translate(capability.Reason), 18));
        confirm.Children.Add(Text("Your LaunchLess token and history will be preserved.", 18));
        confirm.Children.Add(AsyncButton("Confirmar desinstalación", async () =>
        {
            try
            {
                await service.UninstallAsync(copy);
                Dismiss();
                _notice.Text = LocalizationService.Translate("Se ha solicitado la desinstalación. Actualiza las instalaciones al terminar.");
            }
            catch (Exception error)
            {
                ShowConsoleActionWarning(error.Message, ExternalClientAvailability.InferMissingClientStore(copy, error), "ExternalClientUninstallUnavailableTitle");
            }
        }));
        ShowModal(confirm);
    }
    // backRow: false for a dialog with buttons of its own to leave it; footer: those buttons, kept in view under what scrolls;
    // width: a dialog narrower than the usual one, of that width
    private void ShowModal(Panel content, bool pushCurrentModal = false, bool backRow = true, double? width = null, FrameworkElement? footer = null)
    {
        CancelConsoleAchievementPreparation();
        if (pushCurrentModal && _modal is not null)
        {
            _modalStack.Push((_modal, _returnFocus));
            _modal.IsEnabled = false;
            _modal = null;
            _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        }
        else
        {
            DismissAllModals();
            _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        }
        ApplyConsoleOverlayStyles(content);
        var dock = new DockPanel();
        if (backRow) { var close = CreateConsoleBackRow(Dismiss); DockPanel.SetDock(close, Dock.Bottom); dock.Children.Add(close); }
        if (footer is not null) { DockPanel.SetDock(footer, Dock.Bottom); dock.Children.Add(footer); }
        dock.Children.Add(new ScrollViewer { Content = FocusOutlineViewport(content), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var border = new Border { Padding = new Thickness(32), Margin = new Thickness(Math.Max(20, Width * .12), 25, Math.Max(20, Width * .12), 25), Child = dock };
        if (width is { } narrow) { border.Width = Math.Min(narrow, Math.Max(320, ActualWidth - 40)); border.HorizontalAlignment = HorizontalAlignment.Center; }
        border.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        _modal = border; _root.Children.Add(border); _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(border, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(border, KeyboardNavigationMode.Cycle); FocusFirst(content);
        ScheduleAccessibilityAppearance();
    }

    private void ShowSelectorPopup(Panel content, FrameworkElement? anchor, FrameworkElement? initialFocus = null)
    {
        CancelConsoleAchievementPreparation();
        var nestedInCurrentModal = _modal is not null && anchor is not null && IsInside(anchor, _modal);
        if (anchor is null || !anchor.IsDescendantOf(_root) || _root.ActualWidth <= 0 || _root.ActualHeight <= 0)
        {
            ShowModal(content, pushCurrentModal: nestedInCurrentModal);
            return;
        }

        if (nestedInCurrentModal && _modal is not null)
        {
            _modalStack.Push((_modal, _returnFocus));
            _modal.IsEnabled = false;
            _modal = null;
            _returnFocus = anchor;
        }
        else
        {
            DismissAllModals();
            _returnFocus = anchor;
        }
        ApplyConsoleOverlayStyles(content);

        const double edgeMargin = 24;
        const double anchorGap = 8;
        var viewportWidth = _root.ActualWidth;
        var viewportHeight = _root.ActualHeight;
        var focusBounds = GetConsoleFocusBounds(anchor);
        var popupWidth = Math.Min(440, Math.Max(240, viewportWidth - edgeMargin * 2));
        var popupMaxHeight = Math.Max(120, viewportHeight - edgeMargin * 2);
        var popup = new Border
        {
            Tag = "console-selector",
            Width = popupWidth,
            MaxHeight = popupMaxHeight,
            Padding = new Thickness(16),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new ScrollViewer
            {
                Content = FocusOutlineViewport(content),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = popupMaxHeight
            }
        };
        popup.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        popup.Measure(new Size(popupWidth, popupMaxHeight));
        var popupHeight = Math.Min(popupMaxHeight, popup.DesiredSize.Height);

        var spaceRight = viewportWidth - edgeMargin - focusBounds.Right;
        var spaceLeft = focusBounds.Left - edgeMargin;
        var left = spaceRight >= popupWidth + anchorGap
            ? focusBounds.Right + anchorGap
            : spaceLeft >= popupWidth + anchorGap
                ? focusBounds.Left - popupWidth - anchorGap
                : focusBounds.Right >= viewportWidth / 2
                    ? focusBounds.Right - popupWidth
                    : focusBounds.Left;
        left = Math.Clamp(left, edgeMargin, Math.Max(edgeMargin, viewportWidth - popupWidth - edgeMargin));

        var spaceBelow = viewportHeight - edgeMargin - focusBounds.Top;
        var spaceAbove = focusBounds.Bottom - edgeMargin;
        var top = popupHeight <= spaceBelow || spaceBelow >= spaceAbove
            ? focusBounds.Top
            : focusBounds.Bottom - popupHeight;
        top = Math.Clamp(top, edgeMargin, Math.Max(edgeMargin, viewportHeight - popupHeight - edgeMargin));
        popup.Margin = new Thickness(left, top, 0, 0);

        _modal = popup; _root.Children.Add(popup); _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(popup, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(popup, KeyboardNavigationMode.Cycle);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !ReferenceEquals(_modal, popup)) return;
            var target = initialFocus is { Focusable: true, IsEnabled: true, IsVisible: true } selectedOption
                && IsInside(selectedOption, popup)
                ? selectedOption
                : Descendants(content).OfType<Control>().FirstOrDefault(control => control.Focusable
                    && control.IsEnabled && control.IsVisible
                    && (control is ButtonBase or ComboBox or TextBoxBase or PasswordBox or Slider or ListBox));
            target?.Focus();
        }));
        ScheduleAccessibilityAppearance();
    }


}
