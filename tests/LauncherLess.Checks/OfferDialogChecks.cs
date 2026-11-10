using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using System.Reflection;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunOfferDialogChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
            System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunOfferDialogChecksAsync();
            var dispatcher = Dispatcher.CurrentDispatcher;
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                    TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} offer dialog checks");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task RunOfferDialogChecksAsync()
    {
        var games = Enumerable.Range(0, 1000)
            .Select(index => new Game(index + 1, $"Synthetic offer game {index:0000}", "Windows", "", "", "", null, "", false, false, 0, null, ""))
            .ToArray();
        var picker = new OfferGameLinkWindow(games, hasExistingLink: true)
        {
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        picker.Show();
        try
        {
            await picker.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            picker.UpdateLayout();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var list = (ListBox)typeof(OfferGameLinkWindow).GetField("_games", flags)!.GetValue(picker)!;
            var confirm = (Button)typeof(OfferGameLinkWindow).GetField("_confirm", flags)!.GetValue(picker)!;
            var listView = (System.ComponentModel.ICollectionView)typeof(OfferGameLinkWindow).GetField("_gamesView", flags)!.GetValue(picker)!;
            list.ApplyTemplate();
            picker.UpdateLayout();
            var scroll = Descendants(list).OfType<ScrollViewer>().Single();
            var realized = Enumerable.Range(0, list.Items.Count)
                .Count(index => list.ItemContainerGenerator.ContainerFromIndex(index) is not null);
            Check(VirtualizingPanel.GetIsVirtualizing(list)
                    && VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling
                    && list.ActualHeight > 0 && double.IsFinite(list.ActualHeight)
                    && scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto
                    && scroll.ScrollableHeight > 0 && realized < games.Length,
                "El selector limita la lista a su fila disponible y virtualiza una biblioteca de 1.000 juegos");

            var search = Descendants(picker).OfType<TextBox>().Single();
            var selected = games[450];
            list.SelectedItem = selected;
            search.Text = "0450";
            await picker.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(ReferenceEquals(list.SelectedItem, selected) && listView.Contains(selected) && confirm.IsEnabled,
                "Filtrar conserva la selección que sigue coincidiendo");
            search.Text = "no matching synthetic title";
            await picker.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(list.SelectedItem is null && !confirm.IsEnabled && picker.SelectedGame is null,
                "Sin resultados, el diálogo desactiva la confirmación de una selección inexistente");
            search.Clear();
            await picker.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(ReferenceEquals(list.SelectedItem, selected) && confirm.IsEnabled,
                "Al retirar el filtro, el diálogo recupera la selección anterior que volvió a la lista");
            scroll.ScrollToEnd();
            await picker.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            picker.UpdateLayout();
            var endRealized = Enumerable.Range(0, list.Items.Count)
                .Count(index => list.ItemContainerGenerator.ContainerFromIndex(index) is not null);
            Check(list.ItemContainerGenerator.ContainerFromItem(games[^1]) is not null && endRealized < games.Length,
                "Se puede recorrer hasta el último juego sin crear contenedores para todo el catálogo");
        }
        finally { picker.Close(); }

        var longTitle = string.Join(" ", Enumerable.Repeat("Promoción con un título traducido y extenso", 14));
        var offer = new GameOffer("IsThereAnyDeal", "synthetic-offer", longTitle, GameOfferKind.Discount, OfferProductKind.Game,
            "Steam", "ES", new OfferMoney(1999, "EUR", 2), new OfferMoney(3999, "EUR", 2), 50,
            "https://itad.link/synthetic/", null, null, null, null, "synthetic-game", "Tests", null, DateTimeOffset.UtcNow);
        var watch = new OfferWatchSettingsWindow(offer, null)
        {
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        watch.Show();
        try
        {
            await watch.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            watch.Width = watch.MinWidth;
            watch.Height = watch.MinHeight;
            watch.UpdateLayout();
            await watch.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var scroll = Descendants(watch).OfType<ScrollViewer>().FirstOrDefault(view => view.ScrollableHeight > 0)
                ?? throw new InvalidOperationException("La alerta no creó un área de contenido desplazable para el título largo.");
            var save = Descendants(watch).OfType<Button>().Single(button => Equals(button.Content, LocalizationService.Translate("Guardar alerta")));
            var cancel = Descendants(watch).OfType<Button>().Single(button => Equals(button.Content, LocalizationService.Translate("Cancelar")));
            var saveBounds = save.TransformToAncestor(watch).TransformBounds(new Rect(save.RenderSize));
            var cancelBounds = cancel.TransformToAncestor(watch).TransformBounds(new Rect(cancel.RenderSize));
            Check(watch.ResizeMode == ResizeMode.CanResizeWithGrip && scroll.ScrollableHeight > 0
                    && save.IsVisible && cancel.IsVisible
                    && saveBounds.Top >= 0 && saveBounds.Bottom <= watch.ActualHeight
                    && cancelBounds.Top >= 0 && cancelBounds.Bottom <= watch.ActualHeight,
                "Con títulos largos y espacio mínimo, la alerta desplaza su contenido y mantiene visibles los botones");

            var target = (TextBox)typeof(OfferWatchSettingsWindow).GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(watch)!;
            var error = (TextBlock)typeof(OfferWatchSettingsWindow).GetField("_validationError", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(watch)!;
            target.Text = new string('9', 100);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(error.Visibility == Visibility.Visible && !error.Text.Equals("", StringComparison.Ordinal)
                    && watch.TargetPrice is null
                    && System.Windows.Automation.AutomationProperties.GetLiveSetting(error) == System.Windows.Automation.AutomationLiveSetting.Assertive,
                "La alerta muestra junto al campo el precio fuera de rango sin abrir un mensaje bloqueante");
        }
        finally { watch.Close(); }
    }

}
