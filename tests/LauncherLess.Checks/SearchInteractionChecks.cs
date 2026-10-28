using LauncherLess.Desktop;
using LauncherLess.Desktop.ViewModels;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Data;
using System.Windows.Input;

internal static partial class Program
{
    private static async Task RunSearchInteractionChecksAsync(MainWindow window, MainViewModel vm)
    {
        if (vm.Games.Count != 1201) throw new Exception("La carga inicial no terminó");
        var profile = vm.Profile;
        var collectionChanges = 0;
        vm.CollectionFilters.CollectionChanged += (_, _) => collectionChanges++;
        var input = (TextBox)window.FindName("LibrarySearchInput");
        var clock = Stopwatch.StartNew();
        var previous = clock.Elapsed;
        var longest = TimeSpan.Zero;
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) => { var now = clock.Elapsed; if (now - previous > longest) longest = now - previous; previous = now; };
        timer.Start();
        try
        {
            const string query = "Stress Game 1200";
            for (var repeat = 0; repeat < 4; repeat++)
            {
                for (var length = 0; length <= query.Length; length++)
                {
                    input.SetCurrentValue(TextBox.TextProperty, query[..length]);
                    await Task.Delay(20);
                }
                await Task.Delay(300);
                if (vm.Games.Count != 1 || vm.Games[0].Title != query || !vm.IsLibraryHome)
                    throw new Exception("La búsqueda muestra resultados antiguos o cambia de pantalla");
                for (var length = query.Length; length >= 0; length--)
                {
                    input.SetCurrentValue(TextBox.TextProperty, query[..length]);
                    await Task.Delay(20);
                }
                await Task.Delay(300);
                if (vm.Games.Count != 1201 || vm.GalleryGames.Count != 32) throw new Exception("Borrar la búsqueda no restaura la biblioteca por bloques");
            }
            if (!ReferenceEquals(profile, vm.Profile) || collectionChanges != 0)
                throw new Exception("Escribir provoca una recarga del perfil o de los filtros");
            vm.SelectedCollection = "A, B";
            await Task.Delay(300);
            if (vm.Games.Count != 1 || vm.Games[0].Id != 1) throw new Exception("Filtro de colección con coma incorrecto");
            vm.SelectedCollection = null!;
            if (vm.SelectedCollection != "A, B") throw new Exception("La selección transitoria nula provoca otra carga");
            foreach (var (filter, store) in new[] { (MainViewModel.GogSourceFilter, "GOG"), (MainViewModel.RockstarSourceFilter, "Rockstar") })
            {
                vm.SelectedCollection = filter; await Task.Delay(300);
                if (vm.Games.Count != 1 || vm.Games.Any(game => game.Copies.All(copy => copy.Store != store))) throw new Exception($"Filtro {store} incorrecto");
            }
            vm.SelectedCollection = "Todas las colecciones";
            await Task.Delay(300);
            vm.LoadMoreGamesCommand.Execute(null);
            if (vm.GalleryGames.Count != 64) throw new Exception("Mostrar más no aumenta el bloque de portadas");
            await Task.WhenAll(vm.RefreshAsync(), vm.RefreshAsync());
            if (vm.IsLoading || vm.Games.Count != 1201 || vm.CollectionFilters.Count != 6)
                throw new Exception("Las recargas simultáneas dejan resultados o filtros inconsistentes");
            var groups = vm.SidebarGames.Groups!.Cast<CollectionViewGroup>().ToArray();
            if (groups.Length != 2 || (string)groups[0].Name != "Favoritos" || groups[0].ItemCount != 2
                || (string)groups[1].Name != "Todos" || groups[1].ItemCount != 1199)
                throw new Exception("Favoritos no aparecen primero o se duplican entre grupos");
            vm.SelectedCollection = MainViewModel.SteamSourceFilter;
            await Task.Delay(300);
            if (vm.Games.Count != 2 || vm.Games.Any(game => !game.Copies.Any(copy => copy.Store == "Steam")))
                throw new Exception("El filtro Steam no usa las copias del juego");
            vm.SelectedCollection = MainViewModel.EpicSourceFilter;
            await Task.Delay(300);
            if (vm.Games.Count != 2 || vm.Games.Any(game => !game.Copies.Any(copy => copy.Store == "Epic")))
                throw new Exception("El filtro Epic no incluye juegos con varias copias");
            vm.SelectedCollection = "Todas las colecciones";
            await Task.Delay(300);
            window.Width = 1080; window.Height = 700;
            var pageScroll = (ScrollViewer)window.FindName("LibraryHomeScroll");
            var recentScroll = (ScrollViewer)window.FindName("RecentGamesScroll");
            pageScroll.ScrollToTop();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            recentScroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (pageScroll.VerticalOffset <= 0) throw new Exception("La rueda sobre Recientes no desplaza la biblioteca");
        }
        finally { timer.Stop(); }
        Console.WriteLine($"PASS: WPF typing/deleting, 1201 games, profile unchanged during search, collection binding, paging, concurrent refresh, favorite groups, Steam/Epic filters and wheel routing. Longest input heartbeat gap: {longest.TotalMilliseconds:F0} ms.");
        if (longest > TimeSpan.FromSeconds(1.5)) throw new Exception("El hilo de entrada permanece bloqueado demasiado tiempo");
    }
}
