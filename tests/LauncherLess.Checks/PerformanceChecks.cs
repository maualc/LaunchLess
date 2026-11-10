using System.Diagnostics;
using System.IO;
using LauncherLess.Desktop;
using LauncherLess.Desktop.ViewModels;
using LauncherLess.Desktop.Services;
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
            INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State)
            SELECT (x%1000)+1,(x%1000)+1,'2026-01-01T12:00:00+00:00','2026-01-01T13:00:00+00:00',3600,'Finished' FROM n;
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
        await Measure("Controller library (1000 games / 20000 sessions)", async () =>
        {
            var games = await controller.LoadAsync(true, new("current", "Library"));
            Check(games.Count == 1000 && games.Sum(game => game.PlaytimeSeconds) == 72000000, "Performance fixture preserves games and playtime");
        });
        await Measure("Profile", async () => { await library.Store.GetProfileAsync(); });
    }

    private static int RunLibraryScaleChecks(int gameCount)
    {
        using var library = new TemporaryLibrary();
        library.Store.InitializeAsync().GetAwaiter().GetResult();
        SeedLibraryScaleFixture(library, gameCount);
        library.Store.SetPreferenceAsync("offers.autoRefresh", "false").GetAwaiter().GetResult();
        library.Store.SetPreferenceAsync("sync.enabled", "false").GetAwaiter().GetResult();

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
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

                var gallery = FindGalleryItemsControl(window, viewModel.GalleryGames)
                    ?? throw new InvalidOperationException("No se encontró el ItemsControl de portadas.");
                var initialGalleryCount = viewModel.GalleryGames.Count;
                var initialContainers = CountGeneratedContainers(gallery);
                var initialCoverImages = CountLoadedCoverImages(gallery);
                var scroll = (ScrollViewer)window.FindName("LibraryHomeScroll");
                if (scroll.ScrollableHeight <= 0)
                    throw new InvalidOperationException("La galería sintética no generó un recorrido desplazable.");

                var scrollClock = Stopwatch.StartNew();
                var galleryBeforeScroll = viewModel.GalleryGames.Count;
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                await Task.Delay(60);
                scrollClock.Stop();
                var galleryAfterScroll = viewModel.GalleryGames.Count;
                var containersAfterScroll = CountGeneratedContainers(gallery);
                var coverImagesAfterScroll = CountLoadedCoverImages(gallery);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var managedBytes = GC.GetTotalMemory(forceFullCollection: false);
                using var process = Process.GetCurrentProcess();
                process.Refresh();
                Check(initialGalleryCount is > 0 and <= 32 && initialContainers >= initialGalleryCount,
                    $"La vista inicial mantiene páginas de portada acotadas para {gameCount} juegos");
                Check(initialCoverImages > 0 && coverImagesAfterScroll >= initialCoverImages,
                    $"La vista carga imágenes sintéticas y las conserva al recorrer {gameCount} juegos");
                Check(galleryAfterScroll >= galleryBeforeScroll && containersAfterScroll >= initialContainers,
                    $"El desplazamiento progresa sin perder juegos ni contenedores para {gameCount} juegos");
                Console.WriteLine(
                    $"Library UI ({gameCount} juegos; 100 portadas sintéticas): carga={loadClock.Elapsed.TotalMilliseconds:F0} ms; "
                    + $"galería={initialGalleryCount}->{galleryAfterScroll}; contenedores={initialContainers}->{containersAfterScroll}; "
                    + $"imágenes visibles={initialCoverImages}->{coverImagesAfterScroll}; scroll/layout={scrollClock.Elapsed.TotalMilliseconds:F1} ms; "
                    + $"heap={managedBytes / 1024d / 1024d:F1} MiB; working set={process.WorkingSet64 / 1024d / 1024d:F1} MiB; "
                    + $"commit privado={process.PrivateMemorySize64 / 1024d / 1024d:F1} MiB.");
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
        transaction.Commit();
    }

    private static ItemsControl? FindGalleryItemsControl(DependencyObject root, System.Collections.ObjectModel.ObservableCollection<LauncherLess.Desktop.Models.Game> games)
    {
        if (root is ItemsControl items && ReferenceEquals(items.ItemsSource, games)) return items;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindGalleryItemsControl(VisualTreeHelper.GetChild(root, index), games) is { } found) return found;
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
