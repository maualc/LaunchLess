using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunDesktopMediaGalleryChecks()
    {
        Application? app = null;
        try
        {
            LocalizationService.SetLanguage("es-ES");
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunDesktopMediaGalleryChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} desktop media gallery checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { app?.Shutdown(); }
    }

    private static async Task RunDesktopMediaGalleryChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Gallery fixture','Windows','','2026-01-01T00:00:00Z');");
        var imagePath = Path.Combine(library.Root, "desktop-gallery.png");
        await WritePngAsync(imagePath);
        await library.Store.SetMediaSourceAsync(1, "Manual", "local-files");
        var context = await library.Store.CaptureMediaQueryAsync(1, null, "Manual");
        var storage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        var asset = await storage.ImportLocalAsync(imagePath, GameMediaKind.PromotionalScreenshot, MediaStorageKind.ExternalReference);
        await library.Store.SaveMediaAsync(context, asset,
            new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Manual", context.ExternalProductId, null, null, 0), true);

        var window = new MainWindow(library.DatabasePath)
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000
        };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            var vm = (MainViewModel)window.DataContext;
            await WaitUntilAsync(() => Task.FromResult(!vm.IsLoading && vm.Games.Count == 1), TimeSpan.FromSeconds(20));
            vm.SelectLibraryGameCommand.Execute(vm.Games.Single());
            window.UpdateLayout();
            var content = (ContentControl)window.FindName("SelectedGameContent");
            await WaitUntilAsync(() =>
            {
                window.UpdateLayout();
                var strip = VisualDescendants<StackPanel>(content).FirstOrDefault(panel => panel.Name == "MediaGalleryStrip");
                return Task.FromResult(strip?.Children.Count == 1);
            }, TimeSpan.FromSeconds(12));
            var galleryStrip = VisualDescendants<StackPanel>(content).Single(panel => panel.Name == "MediaGalleryStrip");
            Check(!VisualDescendants<TabControl>(content).Any() && galleryStrip.Children.Count == 1,
                "Information muestra la galeria sin una pestana separada");
            var description = VisualDescendants<StackPanel>(content).Single(panel => panel.Name == "DesktopGameDescription");
            var layout = (Grid)((StackPanel)description.Parent).Parent;
            var sidebar = (FrameworkElement)layout.Children[1];
            layout.Width = 700;
            window.UpdateLayout();
            Check(Grid.GetRow(sidebar) == 1 && Grid.GetColumn(sidebar) == 0,
                "La columna lateral baja cuando la ficha es estrecha");
            layout.Width = 800;
            window.UpdateLayout();
            Check(Grid.GetRow(sidebar) == 0 && Grid.GetColumn(sidebar) == 1,
                "La columna lateral vuelve a la derecha cuando hay espacio");
            layout.ClearValue(FrameworkElement.WidthProperty);
            window.UpdateLayout();

            var opener = (Button)galleryStrip.Children[0];
            Check(opener.Focus(), "La miniatura de escritorio recibe foco antes de abrir el visor");
            Exception? viewerError = null;
            var closeViewer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            closeViewer.Tick += (_, _) =>
            {
                closeViewer.Stop();
                var viewer = Application.Current.Windows.OfType<Window>().SingleOrDefault(candidate =>
                    ReferenceEquals(candidate.Owner, window) && candidate.Title == LocalizationService.Translate("MediaGalleryTab"));
                try
                {
                    Check(viewer is not null && viewer.WindowState == WindowState.Maximized,
                        "El visor de escritorio se abre maximizado dentro del tema de LauncherLess");
                    var images = viewer is null ? [] : VisualDescendants<Image>(viewer).ToArray();
                    var buttons = viewer is null ? [] : VisualDescendants<Button>(viewer).ToArray();
                    Check(images.Length == 1 && images[0].Source is BitmapSource
                        && buttons.Any(button => button.Content?.ToString() == LocalizationService.Translate("MediaGalleryPrevious") && !button.IsEnabled)
                        && buttons.Any(button => button.Content?.ToString() == LocalizationService.Translate("MediaGalleryNext") && !button.IsEnabled),
                        "El visor muestra la imagen y desactiva anterior/siguiente cuando solo hay una");
                }
                catch (Exception error) { viewerError = error; }
                finally { viewer?.Close(); }
            };
            closeViewer.Start();
            opener.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, opener));
            if (viewerError is not null) throw viewerError;
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, opener),
                "Al cerrar el visor de escritorio se restaura el foco en la miniatura que lo abrió");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in VisualDescendants<T>(child)) yield return nested;
        }
    }
}
