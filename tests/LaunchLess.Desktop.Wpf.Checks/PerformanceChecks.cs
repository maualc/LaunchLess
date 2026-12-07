using System.Diagnostics;
using System.IO;
using System.Net.Http;
using LaunchLess.Desktop;
using LaunchLess.Desktop.ViewModels;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task RunPerformanceChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<1000)
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) SELECT x,'Game '||x,'Windows','','2026-01-01' FROM n;
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) SELECT Id,Id,'Equipo',CAST(Id AS TEXT),'' FROM Games;
            INSERT INTO Preferences(Key,Value) SELECT 'controller.override.Equipo.'||Id,'Full' FROM Games;
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<20000)
            INSERT INTO PlaySessions(GameId,GameCopyId,ProfileId,StartedAtUtc,EndedAtUtc,DurationSeconds,State)
            SELECT (x%1000)+1,(x%1000)+1,(SELECT Id FROM LocalProfiles LIMIT 1),'2026-01-01T12:00:00+00:00','2026-01-01T13:00:00+00:00',3600,'Finished' FROM n;
            """);
        var controller = new ControllerLibraryService(library.Store);
        async Task Measure(string name, Func<Task> operation)
        {
            await operation();
            var totals = new List<double>(); var submissions = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var watch = Stopwatch.StartNew(); var task = operation(); submissions.Add(watch.Elapsed.TotalMilliseconds);
                await task; totals.Add(watch.Elapsed.TotalMilliseconds);
            }
            totals.Sort(); submissions.Sort();
            Console.WriteLine($"{name}: median total={totals[2]:F2} ms; caller occupied before await={submissions[2]:F2} ms");
        }
        await Measure("LibraryStore.GetGamesAsync (1000 games / 20000 sessions)", async () =>
        {
            var games = await library.Store.GetGamesAsync("", "all", LaunchLess.Desktop.Infrastructure.LibraryStore.AllCollectionsId);
            Check(games.Count == 1000 && games.Sum(game => game.PlaytimeSeconds) == 72000000, "Performance fixture preserves games and playtime via CTE query");
        });
        await Measure("Controller library (1000 games / 20000 sessions)", async () =>
        {
            var games = await controller.LoadAsync(true, new("current", "Library"));
            Check(games.Count == 1000 && games.Sum(game => game.PlaytimeSeconds) == 72000000, "Performance fixture preserves games and playtime");
        });
        await Measure("Profile", async () => { await library.Store.GetProfileAsync(); });
        await Measure("Profile via background boundary", () => Task.Run(() => library.Store.GetProfileAsync()));
        var backupService = new LibraryBackupService(library.Store);
        var backupPath = Path.Combine(library.Root, "synthetic.llbackup");
        await Measure("Backup export via background boundary", () => Task.Run(() => backupService.ExportAsync(backupPath)));
        await library.SqlAsync("""
            WITH RECURSIVE n(x) AS (SELECT 1001 UNION ALL SELECT x+1 FROM n WHERE x<5000)
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) SELECT x,'Game '||x,'Windows','','2026-01-01' FROM n;
            """);
        var metadataEdits = Enumerable.Range(1, 100).Select(id => new GameMetadataEdit(id,
            new Dictionary<GameMetadataField, MetadataFieldEdit> { [GameMetadataField.Description] = new(MetadataChangeAction.Set, "Fixture metadata") },
            new Dictionary<MetadataImageRole, MetadataImageEdit>())).ToArray();
        await Measure("Metadata preview (100 selected / 5000 games)", () => Task.Run(async () =>
        {
            var preview = await library.Store.CreateMetadataPreviewAsync(metadataEdits);
            Check(preview.TargetCount == 100 && preview.ChangedGameCount == 100, "Metadata preview limits work to the selected games.");
        }));
    }

    private static int RunLibraryScaleChecks(int gameCount)
    {
        using var library = new TemporaryLibrary();
        library.Store.InitializeAsync().GetAwaiter().GetResult();
        SeedLibraryScaleFixture(library, gameCount);
        library.Store.SetPreferenceAsync("offers.autoRefresh", "false").GetAwaiter().GetResult();
        library.Store.SetPreferenceAsync("sync.enabled", "false").GetAwaiter().GetResult();

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
        var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
        app.Resources = (ResourceDictionary)XamlReader.Parse(
            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
            + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
        var result = 0;
        app.Startup += async (_, _) =>
        {
            MainWindow? window = null;
            try
            {
                var loadClock = Stopwatch.StartNew();
                window = new MainWindow(library.DatabasePath)
                {
                    Width = 1440,
                    Height = 900,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Left = -10000,
                    Top = -10000
                };
                window.Show();
                var viewModel = (MainViewModel)window.DataContext;
                viewModel.IsLibraryGridView = true;
                for (var attempt = 0; (viewModel.IsLoading || viewModel.Games.Count != gameCount) && attempt < 150; attempt++)
                    await Task.Delay(100);
                if (viewModel.IsLoading || viewModel.Games.Count != gameCount)
                    throw new InvalidOperationException($"La vista no cargó los {gameCount} juegos sintéticos.");
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                loadClock.Stop();

                await WaitForPerformanceConditionAsync(() => viewModel.GalleryColumns > 1,
                    TimeSpan.FromSeconds(5), "desktop grid column count");
                var gallery = (ItemsControl)window.FindName("LibraryHomeItems");
                var galleryScroll = FindDescendant<ScrollViewer>(gallery)
                    ?? throw new InvalidOperationException("No se encontró el desplazamiento virtualizado de la galería.");
                if (viewModel.GalleryRows.Sum(row => row.Games.Count) != gameCount)
                    throw new InvalidOperationException("Las filas de galería no contienen todos los juegos sintéticos.");
                if (galleryScroll.ScrollableHeight <= 0)
                    throw new InvalidOperationException("La galería sintética no generó un recorrido desplazable.");
                Check(ReferenceEquals(galleryScroll, window.LibraryHomeScroll)
                    && Descendants(gallery).OfType<ScrollViewer>().Count(scroll => scroll.IsVisible
                        && scroll.VerticalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible
                        && scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible) == 1,
                    "La cuadrícula tiene una única barra vertical para el encabezado y todas las filas");

                var initialGalleryRows = viewModel.GalleryRows.Count;
                var initialGridContainers = CountGeneratedContainers(gallery);
                var initialGridImages = CountLoadedCoverImages(gallery);
                var gridTraversal = await TraverseVirtualizedItemsAsync(window, galleryScroll);
                var finalGridContainers = CountGeneratedContainers(gallery);
                var finalGridImages = CountLoadedCoverImages(gallery);
                var lastGridRowGenerated = gallery.ItemContainerGenerator.ContainerFromIndex(gallery.Items.Count - 1) is not null;

                viewModel.IsLibraryListView = true;
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var list = gallery;
                var listScroll = window.LibraryHomeScroll;
                Check(ReferenceEquals(galleryScroll, listScroll), "La lista usa la misma barra de desplazamiento que la cuadrícula");
                if (listScroll.ScrollableHeight <= 0)
                    throw new InvalidOperationException("La lista sintética no generó un recorrido desplazable.");
                var initialListContainers = CountGeneratedContainers(list);
                var initialListImages = CountLoadedCoverImages(list);
                var listTraversal = await TraverseVirtualizedItemsAsync(window, listScroll);
                var finalListContainers = CountGeneratedContainers(list);
                var finalListImages = CountLoadedCoverImages(list);
                var lastListItemGenerated = list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1) is not null;

                viewModel.IsLibraryTableView = true;
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var tableListView = (System.Windows.Controls.ListView)window.FindName("LibraryTableListView");
                var tableScroll = FindDescendant<ScrollViewer>(tableListView)
                    ?? throw new InvalidOperationException("No se encontró el ScrollViewer virtualizado de la vista Tabla.");
                if (tableScroll.ScrollableHeight <= 0)
                    throw new InvalidOperationException("La vista Tabla sintética no generó un recorrido desplazable.");
                var initialTableContainers = CountGeneratedContainers(tableListView);
                var tableTraversal = await TraverseVirtualizedItemsAsync(window, tableScroll);
                var finalTableContainers = CountGeneratedContainers(tableListView);
                var lastTableItemGenerated = tableListView.ItemContainerGenerator.ContainerFromIndex(tableListView.Items.Count - 1) is not null;

                var bulkIds = viewModel.Games.Take(Math.Min(500, gameCount)).Select(g => g.Id).ToArray();
                var bulkWatch = Stopwatch.StartNew();
                var bulkRes = await viewModel.ApplyBulkEditAsync(new LaunchLess.Desktop.Services.BulkEditCommand(
                    bulkIds,
                    SetCompletionStatus: LaunchLess.Desktop.Models.GameCompletionStatus.PlanToPlay,
                    AddTags: ["scale-check"]));
                bulkWatch.Stop();
                await viewModel.UndoBulkEditAsync();

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var managedBytes = GC.GetTotalMemory(forceFullCollection: false);
                using var process = Process.GetCurrentProcess();
                process.Refresh();
                Check(initialGalleryRows > 0 && viewModel.GalleryRows.Sum(row => row.Games.Count) == gameCount,
                    $"La cuadrícula presenta los {gameCount} juegos en filas completas");
                Check(initialGridContainers <= 64 && finalGridContainers <= 64 && lastGridRowGenerated,
                    $"La cuadrícula virtualiza filas, recorre el catálogo y retiene un máximo de 64 contenedores para {gameCount} juegos");
                Check(initialGridImages > 0 && finalGridImages is > 0 and <= 128,
                    $"La cuadrícula conserva imágenes cargadas solo en las filas realizadas para {gameCount} juegos");
                Check(initialListContainers <= 64 && finalListContainers <= 64 && lastListItemGenerated,
                    $"La lista virtualiza juegos, recorre el catálogo y retiene un máximo de 64 contenedores para {gameCount} juegos");
                Check(initialListImages > 0 && finalListImages is > 0 and <= 128,
                    $"La lista conserva imágenes cargadas solo en las filas realizadas para {gameCount} juegos");
                Check(initialTableContainers <= 64 && finalTableContainers <= 64 && lastTableItemGenerated,
                    $"La vista Tabla virtualiza filas, recorre el catálogo y retiene un máximo de 64 contenedores para {gameCount} juegos");
                Check(bulkRes.AffectedCount == bulkIds.Length && bulkWatch.Elapsed.TotalMilliseconds < 2500,
                    $"Edición masiva en vista Tabla ({bulkIds.Length} filas): db={bulkRes.ElapsedMs} ms, total UI={bulkWatch.Elapsed.TotalMilliseconds:F0} ms");
                Console.WriteLine(
                    $"Library UI ({gameCount} juegos; 100 portadas sintéticas): carga={loadClock.Elapsed.TotalMilliseconds:F0} ms; "
                    + $"cuadrícula={initialGalleryRows} filas; contenedores={initialGridContainers}->{finalGridContainers}; "
                    + $"imágenes={initialGridImages}->{finalGridImages}; recorrido={gridTraversal.Steps} saltos, mediana={gridTraversal.MedianMilliseconds:F1} ms, total={gridTraversal.TotalMilliseconds:F1} ms; "
                    + $"lista contenedores={initialListContainers}->{finalListContainers}; imágenes={initialListImages}->{finalListImages}; "
                    + $"recorrido={listTraversal.Steps} saltos, mediana={listTraversal.MedianMilliseconds:F1} ms, total={listTraversal.TotalMilliseconds:F1} ms; "
                    + $"tabla contenedores={initialTableContainers}->{finalTableContainers}; recorrido={tableTraversal.Steps} saltos, mediana={tableTraversal.MedianMilliseconds:F1} ms; "
                    + $"bulk({bulkIds.Length}) db={bulkRes.ElapsedMs} ms ui={bulkWatch.Elapsed.TotalMilliseconds:F0} ms; "
                    + $"heap={managedBytes / 1024d / 1024d:F1} MiB; working set={process.WorkingSet64 / 1024d / 1024d:F1} MiB; "
                    + $"commit privado={process.PrivateMemorySize64 / 1024d / 1024d:F1} MiB.");

                using var consoleHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
                using var consoleSteam = new SteamWebApiClient(consoleHttp);
                var consoleViewModel = new MainViewModel(library.Store, new GameLaunchService(library.Store),
                    new SteamIntegrationService(library.Store, consoleSteam), new SteamCredentialStore(library.Store), library.DatabasePath);
                await consoleViewModel.LoadForStartupAsync(CancellationToken.None);
                consoleViewModel.ApplyOffersFeed(new LaunchLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
                ControllerWindow? consoleWindow = null;
                try
                {
                    consoleWindow = new ControllerWindow(library.Store, consoleViewModel, _ => { }, _ => { }, playEntryAnimation: false)
                    {
                        SkipProfileSelector = true,
                        Width = 1920,
                        Height = 1080,
                        Left = -10000,
                        Top = -10000,
                        ShowActivated = false,
                        ShowInTaskbar = false
                    };
                    consoleWindow.Show();
                    var consoleFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var screenField = typeof(ControllerWindow).GetField("_screen", consoleFlags)!;
                    var gamesField = typeof(ControllerWindow).GetField("_games", consoleFlags)!;
                    var coversField = typeof(ControllerWindow).GetField("_covers", consoleFlags)!;
                    var transitionPendingField = typeof(ControllerWindow).GetField("_screenTransitionPending", consoleFlags)!;
                    var go = typeof(ControllerWindow).GetMethod("Go", consoleFlags)!;
                    var pageSizeProperty = typeof(ControllerWindow).GetProperty("LibraryPageSize", consoleFlags)!;
                    var shellField = typeof(ControllerWindow).GetField("_shell", consoleFlags)!;
                    await WaitForPerformanceConditionAsync(() => ((FrameworkElement)shellField.GetValue(consoleWindow)!).Visibility == Visibility.Visible,
                        TimeSpan.FromSeconds(25), "Console preferences loaded");
                    await consoleWindow.FirstHomeReady.WaitAsync(TimeSpan.FromSeconds(25));
                    await consoleWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                    var consoleLoadClock = Stopwatch.StartNew();
                    go.Invoke(consoleWindow, ["Biblioteca"]);
                    await WaitForPerformanceConditionAsync(() => ((System.Collections.ICollection)gamesField.GetValue(consoleWindow)!).Count == gameCount
                        && Equals(screenField.GetValue(consoleWindow), "Biblioteca")
                        && !(bool)transitionPendingField.GetValue(consoleWindow)!
                        && ((System.Collections.ICollection)coversField.GetValue(consoleWindow)!).Count > 0,
                        TimeSpan.FromSeconds(15), "Console library content loaded");
                    await consoleWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    consoleWindow.UpdateLayout();
                    await consoleWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    consoleLoadClock.Stop();

                    var pageSize = (int)pageSizeProperty.GetValue(consoleWindow)!;
                    var pageCount = Math.Max(1, (gameCount + pageSize - 1) / pageSize);
                    var changePage = typeof(ControllerWindow).GetMethod("ChangeLibraryPage", consoleFlags)!;
                    var pageTimes = new List<double>(Math.Max(0, pageCount - 1));
                    for (var page = 1; page < pageCount; page++)
                    {
                        var pageClock = Stopwatch.StartNew();
                        changePage.Invoke(consoleWindow, [1]);
                        await WaitForPerformanceConditionAsync(() => !(bool)transitionPendingField.GetValue(consoleWindow)!
                            && ((System.Collections.ICollection)coversField.GetValue(consoleWindow)!).Count > 0,
                            TimeSpan.FromSeconds(5), $"Console library page {page}");
                        await consoleWindow.Dispatcher.InvokeAsync(() => consoleWindow.UpdateLayout(), DispatcherPriority.ApplicationIdle);
                        pageClock.Stop();
                        pageTimes.Add(pageClock.Elapsed.TotalMilliseconds);
                    }

                    var finalPageContainers = ((System.Collections.ICollection)coversField.GetValue(consoleWindow)!).Count;
                    var finalPageImages = CountLoadedImages(consoleWindow);
                    var orderedPageTimes = pageTimes.Order().ToArray();
                    var medianPageTime = orderedPageTimes.Length == 0 ? 0 : orderedPageTimes[orderedPageTimes.Length / 2];
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    var consoleManagedBytes = GC.GetTotalMemory(forceFullCollection: false);
                    using var consoleProcess = Process.GetCurrentProcess();
                    consoleProcess.Refresh();
                    var effectivePageSize = (int)pageSizeProperty.GetValue(consoleWindow)!;
                    Check( Equals(screenField.GetValue(consoleWindow), "Biblioteca")
                        && finalPageContainers is > 0 && finalPageContainers <= effectivePageSize,
                        $"Console materializa una sola página acotada de {gameCount} juegos");
                    Check(finalPageImages > 0,
                        $"Console mantiene imágenes visibles en la página actual de {gameCount} juegos");
                    Console.WriteLine(
                        $"Console UI ({gameCount} juegos sintéticos): primera página={consoleLoadClock.Elapsed.TotalMilliseconds:F0} ms; "
                        + $"páginas recorridas={pageCount}; transición mediana={medianPageTime:F1} ms; "
                        + $"tarjetas/imágenes retenidas={finalPageContainers}/{finalPageImages}; "
                        + $"heap={consoleManagedBytes / 1024d / 1024d:F1} MiB; working set={consoleProcess.WorkingSet64 / 1024d / 1024d:F1} MiB; "
                        + $"commit privado={consoleProcess.PrivateMemorySize64 / 1024d / 1024d:F1} MiB.");
                }
                finally
                {
                    consoleWindow?.Close();
                    consoleViewModel.Dispose();
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"FAIL [library scale {gameCount}]: {error}");
                result = 1;
            }
            finally
            {
                if (window is not null)
                {
                    typeof(MainWindow).GetField("_allowExit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
                app.Shutdown();
            }
        };
        app.Run();
        return result;
    }

    private static void SeedLibraryScaleFixture(TemporaryLibrary library, int gameCount)
    {
        const int imageCount = 100;
        const int imageWidth = 120;
        const int imageHeight = 180;
        for (var imageIndex = 0; imageIndex < imageCount; imageIndex++)
        {
            var bitmap = new WriteableBitmap(imageWidth, imageHeight, 96, 96, PixelFormats.Bgra32, null);
            var pixels = new byte[imageWidth * imageHeight * 4];
            var red = (byte)(40 + imageIndex * 37 % 180);
            var green = (byte)(35 + imageIndex * 71 % 180);
            var blue = (byte)(50 + imageIndex * 97 % 180);
            for (var offset = 0; offset < pixels.Length; offset += 4)
            {
                pixels[offset] = blue;
                pixels[offset + 1] = green;
                pixels[offset + 2] = red;
                pixels[offset + 3] = 255;
            }
            bitmap.WritePixels(new Int32Rect(0, 0, imageWidth, imageHeight), pixels, imageWidth * 4, 0);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var imageFile = File.Create(Path.Combine(library.Root, $"cover-{imageIndex:000}.png"));
            encoder.Save(imageFile);
        }

        using var connection = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO Games(Id,Title,Platform,ExecutablePath,CoverPath,AddedAtUtc) VALUES($id,$title,'Synthetic','',$cover,$added);";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var title = command.Parameters.Add("$title", SqliteType.Text);
        var cover = command.Parameters.Add("$cover", SqliteType.Text);
        var added = command.Parameters.Add("$added", SqliteType.Text);
        for (var gameId = 1; gameId <= gameCount; gameId++)
        {
            var coverPath = Path.Combine(library.Root, $"cover-{(gameId - 1) % imageCount:000}.png");
            id.Value = gameId;
            title.Value = $"Scale Game {gameId:00000}";
            cover.Value = coverPath;
            added.Value = "2026-01-01T00:00:00Z";
            command.ExecuteNonQuery();
        }
        using (var copies = connection.CreateCommand())
        {
            copies.Transaction = transaction;
            copies.CommandText = "INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) SELECT Id,Id,'Synthetic',CAST(Id AS TEXT),'' FROM Games; INSERT OR REPLACE INTO Preferences(Key,Value) VALUES('controller.library.compatibleOnly','false');";
            copies.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static async Task WaitForPerformanceConditionAsync(Func<bool> condition, TimeSpan timeout, string stage)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed >= timeout)
                throw new TimeoutException($"Synthetic library performance fixture did not reach: {stage}.");
            await Task.Delay(50);
        }
    }

    private static async Task<(int Steps, double MedianMilliseconds, double TotalMilliseconds)> TraverseVirtualizedItemsAsync(
        Window window, ScrollViewer scroll)
    {
        scroll.ScrollToTop();
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        var maximumOffset = scroll.ScrollableHeight;
        var step = Math.Max(1, scroll.ViewportHeight * 6);
        var latencies = new List<double>();
        var totalClock = Stopwatch.StartNew();
        for (var offset = step; offset < maximumOffset; offset += step)
        {
            var transitionClock = Stopwatch.StartNew();
            scroll.ScrollToVerticalOffset(offset);
            await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.Render);
            transitionClock.Stop();
            latencies.Add(transitionClock.Elapsed.TotalMilliseconds);
        }
        var finalClock = Stopwatch.StartNew();
        scroll.ScrollToEnd();
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.Render);
        finalClock.Stop();
        latencies.Add(finalClock.Elapsed.TotalMilliseconds);
        totalClock.Stop();
        var ordered = latencies.Order().ToArray();
        var median = ordered.Length == 0 ? 0 : ordered[ordered.Length / 2];
        return (latencies.Count, median, totalClock.Elapsed.TotalMilliseconds);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T found) return found;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindDescendant<T>(VisualTreeHelper.GetChild(root, index)) is { } descendant) return descendant;
        return null;
    }

    private static int CountGeneratedContainers(ItemsControl items)
    {
        var count = 0;
        for (var index = 0; index < items.Items.Count; index++)
            if (items.ItemContainerGenerator.ContainerFromIndex(index) is not null) count++;
        return count;
    }

    private static int CountLoadedCoverImages(ItemsControl items)
    {
        var count = 0;
        for (var index = 0; index < items.Items.Count; index++)
            if (items.ItemContainerGenerator.ContainerFromIndex(index) is { } container)
                count += CountLoadedImages(container);
        return count;
    }

    private static int CountLoadedImages(DependencyObject root)
    {
        var count = root is Image image && image.Source is BitmapSource ? 1 : 0;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            count += CountLoadedImages(VisualTreeHelper.GetChild(root, index));
        return count;
    }
}
