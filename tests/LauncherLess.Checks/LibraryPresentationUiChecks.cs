using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Metadata;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunSidebarMenuDensityChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunSidebarMenuDensityChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} sidebar context menu density checks");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task RunSidebarMenuDensityChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Compact menu fixture','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Steam','compact-steam',''),(2,1,'Epic','compact-epic','');
            """);
        var window = new MainWindow(library.DatabasePath) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            var vm = (MainViewModel)window.DataContext;
            await WaitUntilAsync(() => Task.FromResult(!vm.IsLoading && vm.Games.Count == 1), TimeSpan.FromSeconds(20));
            var collectionCombo = Descendants(window).OfType<ComboBox>().First(combo => ReferenceEquals(combo.ItemsSource, vm.CollectionFilters));
            string CollectionComboText()
            {
                window.UpdateLayout();
                var presenter = Descendants(collectionCombo).OfType<ContentPresenter>().FirstOrDefault();
                return presenter is null ? "" : Descendants(presenter).OfType<TextBlock>().FirstOrDefault()?.Text ?? "";
            }
            var allCollectionsLabel = LocalizationService.Translate("Todas las colecciones");
            Check(collectionCombo.SelectedIndex == 0 && CollectionComboText() == allCollectionsLabel,
                "El selector de categorías muestra el texto de la opción seleccionada al iniciar");
            await vm.RefreshAsync();
            Check(collectionCombo.SelectedIndex == 0 && CollectionComboText() == allCollectionsLabel,
                "Refrescar la biblioteca conserva el texto visible del selector de categorías");
            collectionCombo.SelectedIndex = 1;
            var steamLabel = LocalizationService.Translate("Steam");
            Check(vm.SelectedCollection == MainViewModel.SteamSourceFilter && CollectionComboText() == steamLabel,
                "Seleccionar una categoría muestra su texto en el selector");
            await vm.RefreshAsync();
            Check(collectionCombo.SelectedIndex == 1 && CollectionComboText() == steamLabel,
                "Refrescar la biblioteca mantiene visible la categoría seleccionada");
            await library.Store.CreateCollectionAsync("Zeta");
            var zetaId = (await library.Store.GetSidebarCollectionsAsync()).Single(c => c.Name == "Zeta").Id;
            await vm.RefreshAsync();
            vm.SelectedCollection = "Zeta";
            Check(collectionCombo.SelectedIndex >= 0 && CollectionComboText() == "Zeta",
                "Seleccionar una categoría personalizada muestra su nombre");
            await library.Store.CreateCollectionAsync("Alpha");
            var alphaId = (await library.Store.GetSidebarCollectionsAsync()).Single(c => c.Name == "Alpha").Id;
            await vm.RefreshAsync();
            Check(collectionCombo.SelectedIndex >= 0 && CollectionComboText() == "Zeta",
                "Insertar una categoría anterior conserva el texto visible de la categoría seleccionada");
            await library.Store.DeleteCollectionAsync(zetaId);
            await vm.RefreshAsync();
            Check(vm.SelectedCollection == LauncherLess.Desktop.Infrastructure.LibraryStore.AllCollectionsId
                && collectionCombo.SelectedIndex == 0 && CollectionComboText() == allCollectionsLabel,
                "Eliminar la categoría seleccionada vuelve a Todas las colecciones con texto visible");
            var previousLanguage = LocalizationService.CurrentCode;
            try
            {
                var alternateLanguage = string.Equals(previousLanguage, "es-ES", StringComparison.OrdinalIgnoreCase) ? "en-US" : "es-ES";
                LocalizationService.SetLanguage(alternateLanguage);
                Check(collectionCombo.SelectedIndex == 0 && CollectionComboText() == LocalizationService.Translate("Todas las colecciones"),
                    "Cambiar el idioma actualiza el texto visible del selector de categorías");
            }
            finally
            {
                LocalizationService.SetLanguage(previousLanguage);
                await library.Store.DeleteCollectionAsync(alphaId);
                await vm.RefreshAsync();
            }
            var game = vm.Games.Single();
            await library.Store.CreateCollectionAsync("Sidebar destination");
            await vm.RefreshAsync();
            var category = (await library.Store.GetSidebarCollectionsAsync()).Single();
            var categoryKey = "collection:" + category.Id;
            await vm.MoveSidebarCategoryAsync(categoryKey, "favorites", false);
            Check(vm.DesktopSidebarEntries.OfType<SidebarCategory>().First().Key == categoryKey
                && (await library.Store.GetPreferenceAsync("library.sidebarOrder"))!.Contains(categoryKey), "Reordenar mueve la categoría y guarda su ID estable");
            await vm.RefreshAsync();
            Check(vm.DesktopSidebarEntries.OfType<SidebarCategory>().First().Key == categoryKey, "Refrescar conserva el orden de categorías");
            var categoryDialog = (Window)Activator.CreateInstance(typeof(MainWindow).Assembly.GetType("LauncherLess.Desktop.CreateCategoryWindow")!, library.Store)!;
            Check(categoryDialog.WindowStyle == WindowStyle.None && System.Windows.Shell.WindowChrome.GetWindowChrome(categoryDialog).CaptionHeight == 40,
                "Crear categoría usa la barra de título integrada y arrastrable");
            categoryDialog.Close();
            var renameDialog = (Window)Activator.CreateInstance(typeof(MainWindow).Assembly.GetType("LauncherLess.Desktop.CreateCategoryWindow")!, library.Store, category)!;
            var nameInput = ((DockPanel)renameDialog.Content).Children.OfType<StackPanel>().Single().Children.OfType<TextBox>().Single();
            Check(renameDialog.WindowStyle == WindowStyle.None && System.Windows.Shell.WindowChrome.GetWindowChrome(renameDialog).CaptionHeight == 40
                && nameInput.Text == category.Name && renameDialog.Title == LocalizationService.Translate("Rename category"),
                "Renombrar precarga el nombre y comparte la barra de título integrada");
            renameDialog.Close();
            var categoryMenuBuilder = typeof(MainWindow).GetMethod("BuildSidebarCategoryContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var categorySection = vm.DesktopSidebarEntries.OfType<SidebarCategory>().Single(item => item.Key == categoryKey);
            var categoryMenu = (ContextMenu)categoryMenuBuilder.Invoke(window, [categorySection])!;
            Check(categoryMenu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(new[] {
                LocalizationService.Translate("Rename category"), LocalizationService.Translate("Delete category") }), "La categoría ofrece renombrar y eliminar al pulsar con el botón derecho");
            var builtInMenus = new[] { "favorites", "all" }
                .Select(key => (ContextMenu)categoryMenuBuilder.Invoke(window,
                    [vm.DesktopSidebarEntries.OfType<SidebarCategory>().Single(item => item.Key == key)])!)
                .ToArray();
            Check(builtInMenus.All(menu => menu.Padding == new Thickness(1)
                    && menu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(new[] {
                        LocalizationService.Translate("Rename category"), LocalizationService.Translate("Delete category") })
                    && menu.Items.OfType<MenuItem>().All(item => item.Padding == new Thickness(4, 0, 4, 0)
                        && item.Margin == new Thickness(0) && item.MinHeight == 18)),
                "Favoritos y Todos conservan sus acciones integradas en menús compactos");
            await library.Store.RenameCollectionAsync(category.Id, "Renamed sidebar destination");
            await vm.RefreshAsync();
            category = (await library.Store.GetSidebarCollectionsAsync()).Single();
            Check(vm.DesktopSidebarEntries.OfType<SidebarCategory>().First().Key == categoryKey
                && vm.DesktopSidebarEntries.OfType<SidebarCategory>().First().Name == category.Name, "Renombrar actualiza la barra lateral sin cambiar el orden");
            var build = (Task<ContextMenu>)typeof(MainWindow).GetMethod("BuildGameContextMenuAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [game])!;
            var menu = await build;
            var addTo = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, LocalizationService.Translate("Add to")));
            Check(addTo.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(new[] { LocalizationService.Translate("Favoritos"), category.Name }),
                "Añadir a ofrece Favoritos y las categorías creadas en un submenú");
            var destination = addTo.Items.OfType<MenuItem>().Last();
            destination.IsChecked = true;
            destination.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, destination));
            await WaitUntilAsync(async () => (await library.Store.GetSidebarCollectionsAsync()).Single().GameIds.Contains(game.Id), TimeSpan.FromSeconds(5));
            destination.IsChecked = false;
            destination.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, destination));
            await WaitUntilAsync(async () => !(await library.Store.GetSidebarCollectionsAsync()).Single().GameIds.Contains(game.Id), TimeSpan.FromSeconds(5));
            Check(true, "El submenú añade y retira el juego de la categoría");
            var favorites = addTo.Items.OfType<MenuItem>().First();
            favorites.IsChecked = true;
            favorites.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, favorites));
            await WaitUntilAsync(() => Task.FromResult(vm.FindLibraryGame(game.Id)?.IsFavorite == true), TimeSpan.FromSeconds(5));
            Check(true, "Añadir a Favoritos conserva la acción existente");
            var items = menu.Items.OfType<MenuItem>().SelectMany(FlattenMenuItems).ToArray();
            Check(menu.Padding == new Thickness(1) && items.Length >= 4
                    && items.All(item => item.Padding == new Thickness(4,0,4,0)
                        && item.Margin == new Thickness(0) && item.MinHeight == 18),
                "El menú contextual reduce el espacio vertical de las filas en acciones principales y submenús");
            Check(menu.Items.OfType<Separator>().All(item => item.Margin == new Thickness(8,0.5,8,0.5)),
                "El separador reduce también el espacio vertical entre grupos");
            var deleteLabel = LocalizationService.TranslateKey("DeleteUserGameAction");
            Check(items.All(item => !Equals(item.Header, deleteLabel)),
                "El menú contextual de un juego de tienda no muestra Eliminar juego");

            vm.SelectLibraryGameCommand.Execute(game);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            window.UpdateLayout();
            Button FindDeleteButton() => Descendants(window).OfType<Button>().Single(b => b.Name == "DeleteUserGameButton");
            Check(!vm.CanDeleteSelectedGame && !vm.DeleteGameCommand.CanExecute(null) && FindDeleteButton().Visibility == Visibility.Collapsed,
                "La ficha de un juego de tienda oculta y deshabilita Eliminar juego");

            var tempRoot = Path.GetDirectoryName(library.DatabasePath)!;
            var userExe = Path.Combine(tempRoot, "manual-ui.exe");
            var userRom = Path.Combine(tempRoot, "manual-ui.sfc");
            await File.WriteAllTextAsync(userExe, "exe");
            await File.WriteAllTextAsync(userRom, "rom");
            var manualId = await library.Store.SaveGameAsync(new GameDraft("Manual UI Game", "Windows", userExe, "", tempRoot, null, "", ""));
            var emuId = await library.Store.SaveGameAsync(new GameDraft("Emulated UI Game", "SNES", userExe, "{rom}", tempRoot, null, "", "", IsEmulated: true, RomPath: userRom));
            await vm.RefreshAsync();

            var manualGame = vm.Games.Single(g => g.Id == manualId);
            var emuGame = vm.Games.Single(g => g.Id == emuId);
            var buildMenuMethod = typeof(MainWindow).GetMethod("BuildGameContextMenuAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var userMenu = await (Task<ContextMenu>)buildMenuMethod.Invoke(window, [manualGame])!;
            var userMenuItems = userMenu.Items.OfType<MenuItem>().SelectMany(FlattenMenuItems).ToArray();
            var deleteMenuItem = userMenuItems.SingleOrDefault(item => Equals(item.Header, deleteLabel));
            Check(deleteMenuItem is not null
                    && deleteMenuItem.Padding == new Thickness(4, 0, 4, 0)
                    && deleteMenuItem.Margin == new Thickness(0)
                    && deleteMenuItem.MinHeight == 18,
                "El menú contextual de un juego añadido por el usuario muestra Eliminar juego con estilo compacto");

            vm.SelectLibraryGameCommand.Execute(manualGame);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            window.UpdateLayout();
            Check(vm.CanDeleteSelectedGame && vm.DeleteGameCommand.CanExecute(null) && FindDeleteButton().Visibility == Visibility.Visible,
                "La ficha de un juego añadido por el usuario muestra y habilita Eliminar juego");

            await vm.DeleteUserAddedGameAsync(emuGame);
            window.UpdateLayout();
            Check(vm.Games.All(g => g.Id != emuId)
                    && vm.DesktopSidebarGames.All(g => g.Id != emuId)
                    && await library.ScalarAsync($"SELECT COUNT(*) FROM Games WHERE Id={emuId};") == 0
                    && vm.SelectedGame?.Id == manualId && !vm.IsLibraryHome,
                "Eliminar un juego añadido no seleccionado lo borra de la lista, barra lateral y base de datos sin cerrar la ficha abierta");

            await vm.DeleteUserAddedGameAsync(manualGame);
            window.UpdateLayout();
            Check(vm.Games.All(g => g.Id != manualId)
                    && vm.DesktopSidebarGames.All(g => g.Id != manualId)
                    && await library.ScalarAsync($"SELECT COUNT(*) FROM Games WHERE Id={manualId};") == 0
                    && vm.IsLibraryHome,
                "Eliminar el juego añadido seleccionado lo borra por completo y vuelve al inicio de la biblioteca");

            static IEnumerable<MenuItem> FlattenMenuItems(MenuItem parent)
            {
                yield return parent;
                foreach (var child in parent.Items.OfType<MenuItem>())
                    foreach (var nested in FlattenMenuItems(child)) yield return nested;
            }
        }
        finally { window.Close(); }
    }

    private static async Task VerifyLibraryPresentationUiAsync(MainWindow window, MainViewModel vm, TemporaryLibrary library, TabControl tabs)
    {
        tabs.SelectedIndex = 0; window.UpdateLayout();
        var sidebar = (Border)window.FindName("DesktopSidebar");
        var sidebarToggle = (Button)window.FindName("DesktopSidebarToggleButton");
        var sidebarLibraryLabel = (TextBlock)window.FindName("DesktopLibraryLabel");
        var profileButton = (Button)window.FindName("DesktopProfileButton");
        var settingsButton = (Button)window.FindName("DesktopSettingsButton");
        var profilePoint = profileButton.TranslatePoint(new Point(), (UIElement)window.Content);
        var settingsPoint = settingsButton.TranslatePoint(new Point(), (UIElement)window.Content);
        Check(window.FindName("SidebarGameList") is null && Math.Abs(sidebar.ActualWidth - 240) <= 1
                && sidebarLibraryLabel.Visibility == Visibility.Visible
                && new[] { "DesktopLibraryButton", "DesktopOffersButton", "DesktopStoresButton", "DesktopConnectionsButton", "DesktopConsoleButton", "DesktopAddGameButton", "DesktopDownloadsButton" }
                    .Select(name => (Button)window.FindName(name)).All(button => !string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(button)))
                && profilePoint.X > window.ActualWidth - 170 && settingsPoint.X > profilePoint.X,
            "La navegación lateral expandida sustituye la lista antigua de juegos");
        var connectionsPositionButton = (Button)window.FindName("DesktopConnectionsButton");
        var consoleButton = (Button)window.FindName("DesktopConsoleButton");
        var addGameButton = (Button)window.FindName("DesktopAddGameButton");
        var connectionsY = connectionsPositionButton.TranslatePoint(new Point(), sidebar).Y;
        var consoleY = consoleButton.TranslatePoint(new Point(), sidebar).Y;
        var addGameY = addGameButton.TranslatePoint(new Point(), sidebar).Y;
        Check(connectionsY < consoleY && consoleY < addGameY,
            "Modo consola queda debajo de Conexiones y encima de las acciones inferiores");
        sidebarToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, sidebarToggle));
        window.UpdateLayout();
        Check(Math.Abs(sidebar.ActualWidth - 64) <= 1 && sidebarLibraryLabel.Visibility == Visibility.Collapsed,
            "Plegar la navegación conserva centrados los iconos y el ancho compacto");
        await WaitUntilAsync(async () => await library.Store.GetPreferenceAsync("desktop.sidebarCollapsed") == "true", TimeSpan.FromSeconds(4));
        var sidebarButtons = new[] { sidebarToggle, (Button)window.FindName("DesktopLibraryButton"), (Button)window.FindName("DesktopOffersButton"),
            (Button)window.FindName("DesktopStoresButton"), (Button)window.FindName("DesktopConnectionsButton"), (Button)window.FindName("DesktopConsoleButton"),
            (Button)window.FindName("DesktopAddGameButton"), (Button)window.FindName("DesktopDownloadsButton") };
        Check(!string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(sidebarToggle))
                && sidebarButtons.All(button => button.ToolTip is null),
            "La navegación plegada conserva nombres accesibles sin mostrar cuadros al pasar el ratón");
        sidebarToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, sidebarToggle));
        window.UpdateLayout();
        await WaitUntilAsync(async () => await library.Store.GetPreferenceAsync("desktop.sidebarCollapsed") == "false", TimeSpan.FromSeconds(4));
        Check(Math.Abs(sidebar.ActualWidth - 240) <= 1 && sidebarLibraryLabel.Visibility == Visibility.Visible,
            "Expandir la navegación restaura nombres y ancho");
        var restoreSidebar = typeof(MainWindow).GetMethod("LoadDesktopSidebarStateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await library.Store.SetPreferenceAsync("desktop.sidebarCollapsed", "true");
        await (Task)restoreSidebar.Invoke(window, [CancellationToken.None])!;
        window.UpdateLayout();
        Check(Math.Abs(sidebar.ActualWidth - 64) <= 1 && sidebarLibraryLabel.Visibility == Visibility.Collapsed,
            "Al iniciar, la barra recupera el estado plegado guardado");
        await library.Store.SetPreferenceAsync("desktop.sidebarCollapsed", "false");
        await (Task)restoreSidebar.Invoke(window, [CancellationToken.None])!;
        window.UpdateLayout();

        var search = (TextBox)window.FindName("LibrarySearchInput");
        Check(window.FindName("LibrarySearchDetailInput") is null,
            "La ficha no duplica la búsqueda de la vista general");
        vm.NavigateCommand.Execute(0);
        window.UpdateLayout();
        Check(search.IsVisible
                && Descendants(window).OfType<ComboBox>().Any(combo => ReferenceEquals(combo.ItemsSource, vm.Filters))
                && Descendants(window).OfType<ComboBox>().Any(combo => ReferenceEquals(combo.ItemsSource, vm.CollectionFilters)),
            "La búsqueda y los filtros aparecen en la vista general de Biblioteca");
        search.Text = "Search fixture";
        Check(vm.SearchText == "Search fixture", "La búsqueda de Biblioteca actualiza el filtro compartido");
        search.Clear();
        var offersButton = (Button)window.FindName("DesktopOffersButton");
        vm.NavigateCommand.Execute(4); window.UpdateLayout();
        Check(tabs.SelectedIndex == 0 && vm.SelectedPageIndex == 4
                && offersButton.Foreground.ToString() == ((Brush)window.FindResource("AccentBrush")).ToString(),
            "El destino Ofertas navega a su página y muestra la selección activa");
        var connectionsButton = (Button)window.FindName("DesktopConnectionsButton");
        vm.NavigateCommand.Execute(3); window.UpdateLayout();
        Check(vm.SelectedPageIndex == 3 && connectionsButton.Foreground.ToString() == ((Brush)window.FindResource("AccentBrush")).ToString(),
            "El destino Conexiones conserva su navegación y selección activa");
        vm.ConnectionCards.Single(card => card.Provider == "Epic").IsExpanded = true;
        vm.ConnectionCards.Single(card => card.Provider == "GOG").IsExpanded = true;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var providerOptionPanels = Descendants(window).OfType<StackPanel>()
            .Where(panel => panel.Margin == new Thickness(0, 10, 0, 0)
                && panel.DataContext is ConnectionCardViewModel { Provider: "Epic" or "GOG" })
            .ToArray();
        var epicOptions = Descendants(window).OfType<StackPanel>().Single(panel => panel.Margin == new Thickness(0, 10, 0, 0)
            && panel.DataContext is ConnectionCardViewModel { Provider: "Epic" } && panel.Children.OfType<CheckBox>().Any());
        var gogOptions = Descendants(window).OfType<StackPanel>().Single(panel => panel.Margin == new Thickness(0, 10, 0, 0)
            && panel.DataContext is ConnectionCardViewModel { Provider: "GOG" }
            && panel.Children.OfType<TextBlock>().Count() == 2 && panel.Children.OfType<Button>().Any());
        Check(epicOptions.Visibility == Visibility.Visible && gogOptions.Visibility == Visibility.Visible,
            "Epic y GOG muestran sus opciones de descarga cuando se abre su conexión");
        var epicGogOptions = providerOptionPanels.Single(panel => panel.DataContext is ConnectionCardViewModel { Provider: "Epic" }
            && panel.Children.OfType<TextBlock>().Count() == 2 && panel.Children.OfType<Button>().Any());
        var gogEpicOptions = providerOptionPanels.Single(panel => panel.DataContext is ConnectionCardViewModel { Provider: "GOG" }
            && panel.Children.OfType<CheckBox>().Any());
        Check(epicGogOptions.Visibility == Visibility.Collapsed && gogEpicOptions.Visibility == Visibility.Collapsed,
            "Las opciones de Epic y GOG permanecen ocultas en la conexión del otro proveedor");
        var downloadsButton = (Button)window.FindName("DesktopDownloadsButton");
        vm.NavigateCommand.Execute(6); window.UpdateLayout();
        Check(vm.SelectedPageIndex == 6 && downloadsButton.Foreground.ToString() == ((Brush)window.FindResource("AccentBrush")).ToString(),
            "El acceso inferior abre la página actual de Descargas");
        vm.NavigateCommand.Execute(0); window.UpdateLayout();
        search.Text = "Alignment"; window.UpdateLayout();
        var textRect = search.GetRectFromCharacterIndex(0);
        search.Text = "";
        Check(Math.Abs(textRect.Left - 13) <= 1, "Texto escrito y placeholder comparten el mismo inset horizontal");
        var summary = (TabItem)tabs.Items[0]; summary.ApplyTemplate();
        var surface = (Border)summary.Template.FindName("TabSurface", summary);
        var mouseKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach (var hovered in new[] { true, false, true, false })
        {
            summary.SetValue(mouseKey, hovered); surface.SetValue(mouseKey, hovered);
            Check(surface.Background.ToString() == ((Brush)window.FindResource("RaisedBrush")).ToString() && surface.BorderThickness == new Thickness(0), "Pestaña seleccionada estable sin subrayado al alternar hover");
        }
        Check(summary.FocusVisualStyle is not null, "Las pestañas conservan foco accesible por teclado");
        var selected = vm.SelectedGame ?? vm.Games.First(game => game.Id == 1);
        var other = vm.Games.First(game => game.Id == 2);
        var menuTask = (Task<ContextMenu>)typeof(MainWindow).GetMethod("BuildGameContextMenuAsync",BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,[other])!;
        var menu = await menuTask;
        Check(menu.Padding == new Thickness(1)
                && menu.Items.OfType<MenuItem>().All(item => item.Padding == new Thickness(4,0,4,0)
                    && item.Margin == new Thickness(0) && item.MinHeight == 18)
                && menu.Items.OfType<Separator>().All(item => item.Margin == new Thickness(8,0.5,8,0.5)),
            "El menú contextual de los juegos usa filas compactas sin perder su área de clic");
        Check(!menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, LocalizationService.Translate("Desinstalar"))).IsEnabled,"El menú deshabilita una instalación no verificable y conserva su explicación");
        var favorite = menu.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, LocalizationService.Translate("Add to")))
            .Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, LocalizationService.Translate("Favoritos")));
        Check(favorite.IsChecked, "El submenú refleja que el juego indicado ya es favorito");
        favorite.IsChecked = false;
        favorite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WaitUntilAsync(async () => await library.ScalarAsync("SELECT IsFavorite FROM ProfileGameState WHERE GameId=2") == 0,TimeSpan.FromSeconds(4));
        Check(await library.ScalarAsync("SELECT IsFavorite FROM ProfileGameState WHERE GameId=1") == 1,"El menú actúa sobre el juego señalado y conserva el favorito de la selección anterior");
        await library.Store.SetFavoriteAsync(2,true); await vm.RefreshAsync(preserveGallery:true); vm.SelectLibraryGameCommand.Execute(vm.Games.First(game => game.Id==1));

        Check(vm.EditGameCommand.CanExecute(null), "Un juego exclusivamente remoto permite Editar");
        vm.NavigateCommand.Execute(0); Check(vm.IsLibraryHome,"Biblioteca superior siempre vuelve a la vista general");
        vm.SelectLibraryGameCommand.Execute(vm.Games.First(game => game.Id == 1));
        vm.SelectedActivityPeriod = "Últimas 2 semanas";
        await WaitUntilAsync(() => Task.FromResult(vm.ActivityWeeks.Count == 14),TimeSpan.FromSeconds(4));
        vm.SelectedActivityPeriod = "Últimos 7 días";
        await WaitUntilAsync(() => Task.FromResult(vm.ActivityWeeks.Count == 7),TimeSpan.FromSeconds(4));
        vm.SelectedActivityPeriod = "Últimas 52 semanas";
        await WaitUntilAsync(() => Task.FromResult(vm.ActivityWeeks.Count == 52),TimeSpan.FromSeconds(4));
        Check(true,"Selector de actividad actualiza los tres períodos");
        vm.SelectedGameCopy = vm.SelectedGame!.Copies.First(copy => copy.Store == "Steam");
        await WaitUntilAsync(() => Task.FromResult(vm.SelectedAchievements.Count >= 2), TimeSpan.FromSeconds(4));
        await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle);
        var scroll = (ScrollViewer)window.FindName("SelectedGameScroll");
        var liveTabs = Descendants(scroll).OfType<TabControl>().FirstOrDefault() ?? tabs;
        liveTabs.SelectedIndex = 1;
        await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle);
        for (var index = 0; index < 35; index++) vm.VisibleAchievements.Add(new("fixture-"+index,"Logro de ejemplo " + index,"Descripción larga para comprobar lectura y desplazamiento del juego seleccionado.",null,false,null,false));
        await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        Check(scroll.ScrollableHeight > 400,"Los logros extensos amplían el scroll de toda la ficha");
        var nested = Descendants(scroll).OfType<ScrollViewer>().Where(view => view.VerticalScrollBarVisibility == ScrollBarVisibility.Auto).ToArray();
        Check(nested.Length == 0,"La ficha no contiene otro scroll vertical automático");
        scroll.ScrollToTop(); await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle);
        var wheelSource = Descendants(scroll).OfType<TextBlock>().First();
        wheelSource.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice,Environment.TickCount,-120) { RoutedEvent=Mouse.PreviewMouseWheelEvent });
        await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle);
        Check(scroll.VerticalOffset > 0,"La rueda sobre la cabecera desplaza la ficha completa");

        scroll.ScrollToVerticalOffset(180); await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle);
        await vm.RefreshAsync(preserveGallery:true); window.UpdateLayout();
        Check(scroll.VerticalOffset > 0,"Refrescar el mismo juego conserva el desplazamiento");

        using var credentialsProvider = new IgdbMetadataProvider(new IgdbCredentialStore(library.Store));
        using var images = new MetadataImageStore(library.Root);
        var metadata = new GameMetadataService(library.Store,credentialsProvider,images,new LibraryOperationGate(),new IgdbCredentialStore(library.Store));
        var selectedForEditor = vm.SelectedGame!;
        var steamCopy = selectedForEditor.Copies.First(copy => copy.Store == "Steam");
        var mediaContext = await library.Store.CaptureMediaQueryAsync(selectedForEditor.Id, steamCopy.Id, "Steam");
        var mediaCandidate = new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Steam", steamCopy.ExternalId, "fixture-shot", null, 0);
        var mediaAsset = new MediaAsset("ui-media-fixture", GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed, null, null,
            null, null, null, null, null, null, DateTimeOffset.UtcNow, MediaAvailability.RemoteOnly);
        await library.Store.SaveMediaAsync(mediaContext, mediaAsset, mediaCandidate, true);
        var editor = new GameEditorWindow(library.Store,selectedForEditor,metadata,new LibraryOperationGate()) { Owner=window,ShowActivated=false,ShowInTaskbar=false,Left=-10000,Top=-10000 };
        editor.Show(); await Task.Delay(200);
        var editorTabs = Descendants(editor).OfType<TabControl>().Single();
        Check(editorTabs.Items.Count == 3,"Editor individual ofrece información, metadatos y organización");
        Directory.CreateDirectory("artifacts/library-presentation");
        editorTabs.SelectedIndex = 1;
        for (var attempt = 0; attempt < 100 && !Descendants(editor).OfType<Button>().Any(button => Equals(button.Content, LocalizationService.Translate("Guardar fuente Steam"))); attempt++) await Task.Delay(50);
        var sourceButton = Descendants(editor).OfType<Button>().Single(button => Equals(button.Content, LocalizationService.Translate("Guardar fuente Steam")));
        sourceButton.BringIntoView(); await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); editor.UpdateLayout();
        Check(sourceButton.IsVisible && sourceButton.IsEnabled, "El editor muestra la selección de fuente Steam con una acción accesible");
        SavePresentationImage(editor,"artifacts/library-presentation/media-source.png",1d);
        sourceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var attempt = 0; attempt < 100 && (await library.Store.GetMediaSourcesAsync(selectedForEditor.Id)).Count == 0; attempt++) await Task.Delay(50);
        Check((await library.Store.GetMediaSourcesAsync(selectedForEditor.Id)).Any(source => source.Provider == "Steam" && source.ExternalProductId == "100"),
            "La selección de fuente guarda la identidad confirmada de la copia Steam");
        var mediaHeading = Descendants(editor).OfType<TextBlock>().Single(text => text.Text == LocalizationService.Translate("Medios asociados"));
        mediaHeading.BringIntoView(); await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); editor.UpdateLayout();
        var mediaLabel = Descendants(editor).OfType<TextBlock>().FirstOrDefault(text => text.Text.Contains("Steam · 100", StringComparison.Ordinal)
            && text.Text.Contains(LocalizationService.Translate("Solo remoto"), StringComparison.Ordinal));
        Check(mediaLabel is not null, "El editor muestra proveedor, producto y estado del medio");
        mediaLabel!.BringIntoView(); await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); editor.UpdateLayout();
        SavePresentationImage(editor,"artifacts/library-presentation/media-provenance.png",1d);
        foreach (var scale in new[] { 1d,1.25,1.5 })
        {
            vm.NavigateCommand.Execute(0); window.LibraryHomeScroll.ScrollToTop();
            await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle); window.UpdateLayout();
            SavePresentationImage((FrameworkElement)window.Content,$"artifacts/library-presentation/dark-library-{scale:0.00}.png",scale);
            for (var page = 1; page <= 2; page++)
            {
                vm.SelectedPageIndex=page; if (page == 2) ((ScrollViewer)window.FindName("SettingsScroll")).ScrollToEnd(); await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                SavePresentationImage((FrameworkElement)window.Content,$"artifacts/library-presentation/dark-page-{page}-{scale:0.00}.png",scale);
            }
            for (var tab = 0; tab < 3; tab++)
            {
                editorTabs.SelectedIndex=tab; editor.UpdateLayout();
                SavePresentationImage(editor,$"artifacts/library-presentation/dark-editor-{tab}-{scale:0.00}.png",scale);
            }
        }
        var sidebarToggleForRender = (Button)window.FindName("DesktopSidebarToggleButton");
        foreach (var size in new[] { (1080, 700), (1440, 900) })
        {
            window.WindowState = WindowState.Normal;
            window.Width = size.Item1; window.Height = size.Item2;
            vm.NavigateCommand.Execute(0);
            window.LibraryHomeScroll.ScrollToTop();
            sidebarToggleForRender.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, sidebarToggleForRender));
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Check(Math.Abs(sidebar.ActualWidth - 64) <= 1 && search.ActualWidth >= 250,
                "La barra plegada y la búsqueda caben en las ventanas mínimas y estándar");
            SavePresentationImage((FrameworkElement)window.Content, $"artifacts/library-presentation/dark-collapsed-{size.Item1}.png", 1);
            sidebarToggleForRender.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, sidebarToggleForRender));
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }
        editor.Close();
        var previousLanguage = LocalizationService.CurrentCode;
        LocalizationService.SetLanguage("es-ES");
        var spanishEditor = new GameEditorWindow(library.Store, selectedForEditor, metadata, new LibraryOperationGate()) { Owner = window, ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        spanishEditor.Show();
        try
        {
            Descendants(spanishEditor).OfType<TabControl>().Single().SelectedIndex = 1;
            await WaitUntilAsync(() => Descendants(spanishEditor).OfType<Button>().Any(button => Equals(button.Content, "Guardar fuente Steam")), TimeSpan.FromSeconds(5));
            var spanishMedia = Descendants(spanishEditor).OfType<TextBlock>().Single(text => text.Text.Contains("Steam · 100", StringComparison.Ordinal)
                && text.Text.Contains("Solo remoto", StringComparison.Ordinal));
            spanishMedia.BringIntoView(); await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); spanishEditor.UpdateLayout();
            Check(spanishMedia.IsVisible, "El editor muestra la procedencia de medios en español");
            SavePresentationImage(spanishEditor, "artifacts/library-presentation/media-provenance-es.png", 1d);
        }
        finally { spanishEditor.Close(); LocalizationService.SetLanguage(previousLanguage); }
        await VerifySavedFilterEditorAsync(window, vm, library);
        vm.SelectLibraryGameCommand.Execute(vm.Games.First(game => game.Id==1));
        Console.WriteLine("PASS: desktop sidebar, library navigation, activity, game information and individual editor; DPI render matrix.");
    }
    private static async Task VerifySavedFilterEditorAsync(Window owner, MainViewModel vm, TemporaryLibrary library)
    {
        var service = new ControllerLibraryService(library.Store);
        var original = new ControllerFilter("unknown-fixture", "Filter fixture", Provider: "UnknownFixtureProvider", CollectionId: 987654, Sort: "UnknownFixtureSort");
        await service.SavePresetsAsync([original]);
        var editor = new SavedFiltersWindow(library.Store, vm) { Owner = owner, ShowActivated = false, ShowInTaskbar = false };
        editor.Show();
        try
        {
            await WaitUntilAsync(() => Descendants(editor).OfType<Button>().Any(button => Equals(button.Content, LocalizationService.Translate("Editar opciones"))), TimeSpan.FromSeconds(5));
            var edit = Descendants(editor).OfType<Button>().Single(button => Equals(button.Content, LocalizationService.Translate("Editar opciones")));
            edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => Descendants(editor).OfType<ComboBox>().Any(combo => Equals(combo.SelectedValue, original.Provider)), TimeSpan.FromSeconds(5));
            var combos = Descendants(editor).OfType<ComboBox>().ToArray();
            Check(combos.Any(combo => Equals(combo.SelectedValue, original.Provider))
                && combos.Any(combo => Equals(combo.SelectedValue, original.Sort))
                && combos.Any(combo => combo.SelectedItem is SidebarCollection collection && collection.Id == original.CollectionId),
                "El editor conserva proveedor, orden y colección desconocidos");
            var save = Descendants(editor).OfType<Button>().Single(button => Equals(button.Content, LocalizationService.Translate("Guardar filtro")));
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            ControllerFilter? saved;
            do
            {
                await Task.Delay(25);
                saved = (await service.PresetsAsync()).SingleOrDefault();
            } while (saved != original && DateTime.UtcNow < deadline);
            Check(saved == original, "Guardar un filtro no sustituye sus valores desconocidos");
        }
        finally { editor.Close(); await library.Store.DeletePreferencesAsync(["library.controllerPresets"]); }
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index=0;index<VisualTreeHelper.GetChildrenCount(root);index++)
        {
            var child=VisualTreeHelper.GetChild(root,index); yield return child;
            foreach(var descendant in Descendants(child)) yield return descendant;
        }
    }
    private static void SavePresentationImage(FrameworkElement root,string path,double scale)
    {
        var image=new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth*scale),(int)Math.Ceiling(root.ActualHeight*scale),96*scale,96*scale,PixelFormats.Pbgra32);
        image.Render(root);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var output=File.Create(path);encoder.Save(output);
    }
}
