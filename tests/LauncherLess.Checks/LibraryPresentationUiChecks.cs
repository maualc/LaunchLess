using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Metadata;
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
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\">"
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
            var game = vm.Games.Single();
            var build = (Task<ContextMenu>)typeof(MainWindow).GetMethod("BuildGameContextMenuAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [game])!;
            var menu = await build;
            var items = menu.Items.OfType<MenuItem>().SelectMany(FlattenMenuItems).ToArray();
            Check(menu.Padding == new Thickness(1) && items.Length >= 4
                    && items.All(item => item.Padding == new Thickness(4,0,4,0)
                        && item.Margin == new Thickness(0) && item.MinHeight == 18),
                "El menú contextual reduce el espacio vertical de las filas en acciones principales y submenús");
            Check(menu.Items.OfType<Separator>().All(item => item.Margin == new Thickness(8,0.5,8,0.5)),
                "El separador reduce también el espacio vertical entre grupos");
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
        var search = (TextBox)window.FindName("LibrarySearchInput");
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
        var selected = vm.SelectedGame!;
        var other = vm.Games.First(game => game.Id == 2);
        var menuTask = (Task<ContextMenu>)typeof(MainWindow).GetMethod("BuildGameContextMenuAsync",BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,[other])!;
        var menu = await menuTask;
        Check(menu.Padding == new Thickness(1)
                && menu.Items.OfType<MenuItem>().All(item => item.Padding == new Thickness(4,0,4,0)
                    && item.Margin == new Thickness(0) && item.MinHeight == 18)
                && menu.Items.OfType<Separator>().All(item => item.Margin == new Thickness(8,0.5,8,0.5)),
            "El menú contextual de la barra lateral usa filas compactas sin perder su área de clic");
        Check(!menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"Desinstalar")).IsEnabled,"El menú deshabilita una instalación no verificable y conserva su explicación");
        var favorite = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"Quitar de favoritos"));
        favorite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WaitUntilAsync(async () => await library.ScalarAsync("SELECT IsFavorite FROM Games WHERE Id=2") == 0,TimeSpan.FromSeconds(4));
        Check(await library.ScalarAsync("SELECT IsFavorite FROM Games WHERE Id=1") == 1,"El menú actúa sobre el juego señalado y conserva el favorito de la selección anterior");
        await library.Store.SetFavoriteAsync(2,true); await vm.RefreshAsync(preserveGallery:true); vm.SelectLibraryGameCommand.Execute(vm.Games.First(game => game.Id==1));

        var all = vm.SidebarCategories.Single(category => category.Key == "all"); var entries = vm.SidebarEntries.Count;
        all.IsExpanded = false;
        Check(vm.SidebarEntries.Count < entries && vm.SelectedGame?.Id == selected.Id, "Plegar categoría no cierra ni cambia la ficha");
        await WaitUntilAsync(async () => (await library.Store.GetPreferenceAsync("library.collapsedGroups"))?.Contains("all") == true, TimeSpan.FromSeconds(4));
        all.IsExpanded = true;
        Check(vm.EditGameCommand.CanExecute(null), "Un juego exclusivamente remoto permite Editar");
        vm.NavigateCommand.Execute(0); Check(vm.IsLibraryHome,"Biblioteca superior siempre vuelve a la vista general");
        vm.SelectLibraryGameCommand.Execute(selected);
        vm.SelectedActivityPeriod = "Últimas 2 semanas";
        await WaitUntilAsync(() => Task.FromResult(vm.ActivityWeeks.Count == 14),TimeSpan.FromSeconds(4));
        vm.SelectedActivityPeriod = "Últimos 7 días";
        await WaitUntilAsync(() => Task.FromResult(vm.ActivityWeeks.Count == 7),TimeSpan.FromSeconds(4));
        vm.SelectedActivityPeriod = "Últimas 52 semanas";
        await WaitUntilAsync(() => Task.FromResult(vm.ActivityWeeks.Count == 52),TimeSpan.FromSeconds(4));
        Check(true,"Selector de actividad actualiza los tres períodos");
        await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle);
        tabs.SelectedIndex = 1;
        for (var index = 0; index < 35; index++) vm.VisibleAchievements.Add(new("fixture-"+index,"Logro de ejemplo " + index,"Descripción larga para comprobar lectura y desplazamiento del juego seleccionado.",null,false,null,false));
        window.UpdateLayout();
        var scroll = (ScrollViewer)window.FindName("SelectedGameScroll");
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
        var editor = new GameEditorWindow(library.Store,vm.SelectedGame!,metadata,new LibraryOperationGate()) { Owner=window,ShowActivated=false,ShowInTaskbar=false,Left=-10000,Top=-10000 };
        editor.Show(); await Task.Delay(200);
        var editorTabs = Descendants(editor).OfType<TabControl>().Single();
        Check(editorTabs.Items.Count == 3,"Editor individual ofrece información, metadatos y organización");
        Directory.CreateDirectory("artifacts/library-presentation");
        foreach (var theme in new[] { "Oscuro","Claro" })
        {
            vm.ThemePreference = theme;
            foreach (var scale in new[] { 1d,1.25,1.5 })
            {
                vm.NavigateCommand.Execute(0); ((ScrollViewer)window.FindName("LibraryHomeScroll")).ScrollToTop();
                await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                SavePresentationImage((FrameworkElement)window.Content,$"artifacts/library-presentation/{theme}-library-{scale:0.00}.png",scale);
                for (var page = 1; page <= 2; page++)
                {
                    vm.SelectedPageIndex=page; if (page == 2) ((ScrollViewer)window.FindName("SettingsScroll")).ScrollToEnd(); await window.Dispatcher.InvokeAsync(() => { },DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                    SavePresentationImage((FrameworkElement)window.Content,$"artifacts/library-presentation/{theme}-page-{page}-{scale:0.00}.png",scale);
                }
                for (var tab = 0; tab < 3; tab++)
                {
                    editorTabs.SelectedIndex=tab; editor.UpdateLayout();
                    SavePresentationImage(editor,$"artifacts/library-presentation/{theme}-editor-{tab}-{scale:0.00}.png",scale);
                }
            }
        }
        editor.Close(); vm.SelectLibraryGameCommand.Execute(vm.Games.First(game => game.Id==1)); tabs.SelectedIndex=1;
        Console.WriteLine("PASS: library navigation, collapsible groups, activity, selected tabs and individual editor; theme/DPI render matrix.");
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
