using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    // The preview of a game beside its cover (trailer and screenshots from the network, as Console gets them) and the sidebar
    // collapsed by dragging its edge. Uses a temporary library; the trailer and the screenshots need the network.
    private static int RunDesktopHoverPreviewChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            AppearancePaletteService.Apply(app.Resources, false, "charcoal", "neutral");
            LocalizationService.SetLanguage("es-ES");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckDesktopHoverPreviewAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} desktop hover preview checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckDesktopHoverPreviewAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["media.policy.images.networkMode"] = "selection", ["media.policy.images.streaming"] = "true", ["media.policy.images.persistent"] = "true",
            ["media.policy.trailers.networkMode"] = "selection", ["media.policy.trailers.streaming"] = "true"
        })
            await library.Store.SetPreferenceAsync(key, value);
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Counter-Strike 2','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','730','steam://rungameid/730');
            """);
        var window = new MainWindow(library.DatabasePath) { ShowActivated = true, ShowInTaskbar = false, Left = 0, Top = 0, Width = 1280, Height = 820 };
        window.Show();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(1500);

            // ---- the sidebar collapses and expands by dragging its edge ----
            var thumb = (Thumb)window.FindName("DesktopSidebarResizeThumb");
            var column = (ColumnDefinition)window.FindName("DesktopSidebarColumn");
            Check(thumb.IsVisible && column.ActualWidth == 240, "La barra lateral tiene un borde que se puede arrastrar");
            Check(!MainWindow.DesktopSidebarDragCollapses(false, -10) && MainWindow.DesktopSidebarDragCollapses(false, -24)
                && MainWindow.DesktopSidebarDragCollapses(false, -300) && !MainWindow.DesktopSidebarDragCollapses(false, 40),
                "Un tirón corto a la izquierda la contrae; menos, no hace nada");
            Check(MainWindow.DesktopSidebarDragCollapses(true, 10) && !MainWindow.DesktopSidebarDragCollapses(true, 30),
                "Un tirón corto a la derecha la expande");
            var setCollapsed = typeof(MainWindow).GetMethod("SetDesktopSidebarCollapsed", flags)!;
            thumb.RaiseEvent(new DragStartedEventArgs(0, 0));
            setCollapsed.Invoke(window, [true]);
            window.UpdateLayout();
            Check(column.ActualWidth == 64, "Contraída, ocupa el ancho de los iconos y nada más");
            thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
            for (var wait = 0; wait < 30 && await library.Store.GetPreferenceAsync("desktop.sidebarCollapsed") != "true"; wait++) await Task.Delay(100);
            Check(await library.Store.GetPreferenceAsync("desktop.sidebarCollapsed") == "true", "Al soltar se recuerda contraída");
            CapturePicker(window, "hover-1-collapsed");
            thumb.RaiseEvent(new DragStartedEventArgs(0, 0));
            setCollapsed.Invoke(window, [false]);
            thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
            window.UpdateLayout();
            for (var wait = 0; wait < 30 && await library.Store.GetPreferenceAsync("desktop.sidebarCollapsed") != "false"; wait++) await Task.Delay(100);
            Check(column.ActualWidth == 240 && await library.Store.GetPreferenceAsync("desktop.sidebarCollapsed") == "false", "Arrastrarla a la derecha la expande del todo");

            // ---- the preview beside a cover ----
            var cover = Descendants(window).OfType<Grid>().First(grid => grid.DataContext is Game && grid.IsVisible && grid.ActualHeight > 150);
            var game = (Game)cover.DataContext;
            typeof(MainWindow).GetMethod("OpenGameHoverPreview", flags)!.Invoke(window, [cover, game]);
            await Task.Delay(400);
            var card = Field<Border?>("_hoverCard");
            Check(card is { IsVisible: true }, "La vista previa se abre junto a la carátula");
            var cardBounds = card!.TransformToAncestor(window).TransformBounds(new Rect(card.RenderSize));
            var coverBounds = cover.TransformToAncestor(window).TransformBounds(new Rect(cover.RenderSize));
            Check(cardBounds.Left >= coverBounds.Right || cardBounds.Right <= coverBounds.Left, "La vista previa no tapa la carátula");
            CapturePicker(window, "hover-2-opened");
            for (var wait = 0; wait < 300 && (!Field<bool>("_hoverHasTrailer") || ((System.Collections.IList)Field<object>("_hoverShots")).Count == 0); wait++)
                await Task.Delay(100);
            var shots = ((System.Collections.IList)Field<object>("_hoverShots")).Count;
            Console.WriteLine($"trailer: {Field<bool>("_hoverHasTrailer")}, screenshots: {shots}");
            Check(Field<bool>("_hoverHasTrailer"), "El tráiler del juego se reproduce en la vista previa");
            Check(shots > 0, "La vista previa trae las capturas del juego");
            await Task.Delay(2500);
            CapturePicker(window, "hover-3-trailer");
            typeof(MainWindow).GetMethod("StepGameHoverItem", flags)!.Invoke(window, [1]);
            await Task.Delay(300);
            Check(Field<int>("_hoverIndex") == 1 && ((FrameworkElement)Field<object>("_hoverPicture")).IsVisible, "La flecha pasa del tráiler a las capturas");
            CapturePicker(window, "hover-4-screenshot");
            typeof(MainWindow).GetMethod("CloseGameHoverPreview", flags)!.Invoke(window, []);
            await Task.Delay(300);
            Check(Field<Border?>("_hoverCard") is null, "La vista previa se cierra y detiene el tráiler");
        }
        finally { window.Close(); SqliteConnection.ClearAllPools(); }
    }
}
