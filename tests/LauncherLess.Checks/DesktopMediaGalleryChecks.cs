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
                var picture = VisualDescendants<Image>(content).FirstOrDefault(image => image.Name == "DesktopMediaPicture");
                return Task.FromResult(picture is { Visibility: Visibility.Visible, Source: BitmapSource });
            }, TimeSpan.FromSeconds(12));
            Check(!VisualDescendants<TabControl>(content).Any()
                && !VisualDescendants<FrameworkElement>(content).Any(element => element.Name is "MediaGalleryStrip"
                    or "MediaGalleryStatus" or "MediaGallerySearchButton" or "MediaGalleryTrailerButton"
                    or "MediaGalleryTrailerCacheButton" or "MediaGalleryAddFilesButton"),
                "La ficha usa el visor Media sin los controles de la galeria antigua");
            var description = VisualDescendants<StackPanel>(content).Single(panel => panel.Name == "DesktopGameDescription");
            var descriptionFallback = description.Children.OfType<TextBlock>().Single();
            Check(description.Margin.Left >= 32 && description.Margin.Right >= 32
                && descriptionFallback.TextAlignment == TextAlignment.Justify,
                "La descripción mantiene márgenes laterales amplios y texto justificado");

            var mediaStage = VisualDescendants<Border>(content).Single(border => border.Name == "DesktopMediaStage");
            var mediaPicture = VisualDescendants<Image>(mediaStage).Single(img => img.Name == "DesktopMediaPicture");
            Check(mediaPicture.Visibility == Visibility.Visible && mediaPicture.Source is BitmapSource,
                "La sección Media muestra el visor interactivo con la captura cargada");

            var newsScroll = VisualDescendants<ScrollViewer>(content).Single(sv => sv.Name == "DesktopGameNewsScroll");
            Check(newsScroll.MaxHeight <= 210 && newsScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto,
                "Las notas de parche se muestran en un contenedor vertical desplazable para 2 tarjetas a la vez");

            var seeAllButton = VisualDescendants<Button>(content).Single(btn => btn.Name == "DesktopGameSeeAllAchievementsButton");
            var achievementsTiles = VisualDescendants<Grid>(content).Single(g => g.Name == "DesktopAchievementTilesRow");
            var achievementsProgress = VisualDescendants<StackPanel>(content).Single(sp => sp.Name == "DesktopAchievementProgressBlock");
            var achievementsStack = (StackPanel)achievementsTiles.Parent;
            Check(achievementsStack.Children.IndexOf(achievementsTiles) < achievementsStack.Children.IndexOf(achievementsProgress),
                "La barra de progreso de logros aparece debajo de la fila de iconos y Ver todos");
            Check(!VisualDescendants<Expander>(content).Any(exp => exp.Name == "DesktopGameAllAchievementsExpander"),
                "See all replaces the inline achievements expander");
            var achievement = new LauncherLess.Desktop.Models.GameAchievement("test-achievement", "Achievement fixture", "", null,
                true, null, false, RarityPercent: 19.5);
            vm.VisibleAchievements.Add(achievement);
            var achievementsOpened = false;
            var rarityToggleWorked = false;
            var backgroundBlurred = false;
            var tabSkipsAchievementsScroll = false;
            var closeAchievements = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            closeAchievements.Tick += (_, _) =>
            {
                closeAchievements.Stop();
                var dialog = Application.Current.Windows.OfType<DesktopAchievementsWindow>()
                    .SingleOrDefault(candidate => ReferenceEquals(candidate.Owner, window));
                if (dialog is null) return;
                try
                {
                    var scroll = VisualDescendants<ScrollViewer>(dialog).FirstOrDefault();
                    achievementsOpened = scroll is not null;
                    var close = (Button)dialog.FindName("CloseButton");
                    close.Focus();
                    tabSkipsAchievementsScroll = scroll is { IsTabStop: false }
                        && close.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next))
                        && System.Windows.Input.Keyboard.FocusedElement is Control next && next is not ScrollViewer
                        && !ReferenceEquals(next, close);
                    backgroundBlurred = (window.Content as UIElement)?.Effect is System.Windows.Media.Effects.BlurEffect;
                    var label = VisualDescendants<TextBlock>(dialog).FirstOrDefault(element => element.Text == achievement.GlobalUnlockPercentageLabel);
                    var hiddenInitially = label is { IsVisible: false };
                    dialog.GlobalStatsToggle.IsChecked = true;
                    dialog.UpdateLayout();
                    var shown = label is { IsVisible: true };
                    dialog.GlobalStatsToggle.IsChecked = false;
                    dialog.UpdateLayout();
                    rarityToggleWorked = hiddenInitially && shown && label is { IsVisible: false };
                }
                finally { dialog.Close(); }
            };
            var originalEffect = (window.Content as UIElement)?.Effect;
            closeAchievements.Start();
            seeAllButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, seeAllButton));
            vm.VisibleAchievements.Remove(achievement);
            Check(achievementsOpened, "See all opens the scrollable achievements dialog");
            Check(tabSkipsAchievementsScroll, "Tab skips the achievements scroll container and focuses a control");
            Check(rarityToggleWorked, "The switch shows and hides the global unlock percentage");
            Check(backgroundBlurred && ReferenceEquals((window.Content as UIElement)?.Effect, originalEffect),
                "The game details are blurred only while the dialog is open");

            var stickyBar = (Border)window.FindName("DesktopGameStickyBar");
            var detailScroll = (ScrollViewer)window.FindName("SelectedGameScroll");
            Check(!detailScroll.IsTabStop && !((TabControl)window.FindName("MainPages")).IsTabStop,
                "Tab skips the Desktop page containers");
            var scrollTopButton = (Button)window.FindName("DesktopGameScrollTopButton");
            Check(stickyBar.Visibility == Visibility.Collapsed, "La barra superior fija está oculta al inicio de la ficha");
            descriptionFallback.Text = string.Join("\n\n", Enumerable.Repeat("Lorem ipsum dolor sit amet, consectetur adipiscing elit. Sed do eiusmod tempor incididunt ut labore et dolore magna aliqua.", 40));
            window.UpdateLayout();
            detailScroll.ScrollToVerticalOffset(500);
            window.UpdateLayout();
            Check(stickyBar.Visibility == Visibility.Visible, "Al bajar más allá de la cabecera aparece la barra superior compacta fija");
            scrollTopButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, scrollTopButton));
            window.UpdateLayout();
            Check(detailScroll.VerticalOffset < 1 && stickyBar.Visibility == Visibility.Collapsed,
                "El botón de subir al inicio devuelve la ficha arriba y oculta la barra fija");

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

            var opener = mediaStage;
            Check(opener.Focus(), "El visor Media recibe foco antes de abrir la captura");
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
            opener.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(opener), 0, System.Windows.Input.Key.Enter)
                { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
            if (viewerError is not null) throw viewerError;
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, opener),
                "Al cerrar el visor de escritorio se restaura el foco en el visor Media que lo abrió");

            // Non-Steam (Epic) game details should resolve and render a title logo without clobbering bindings on failure.
            await library.SqlAsync(
                "INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(2,'Epic Logo Fixture','Windows','','2026-01-02T00:00:00Z');" +
                "INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,Arguments,WorkingDirectory,InstallState,PlaytimeSeconds,SourceTitle,IsRetired) " +
                "VALUES(2,'Epic','epic-logo-fixture','','','','NotInstalled',0,'Epic Logo Fixture',0);");
            var logoPng = await File.ReadAllBytesAsync(imagePath);
            var logoSearchCount = 0;
            using var offlineHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)));
            var testGallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs,
                new SteamStoreScreenshotProvider(offlineHttp),
                new LauncherLess.Desktop.Services.Metadata.IgdbMetadataProvider(new LauncherLess.Desktop.Services.Metadata.IgdbCredentialStore(library.Store), offlineHttp),
                null,
                (title, _) =>
                {
                    if (title == "Epic Logo Fixture") { logoSearchCount++; return Task.FromResult<uint?>(320140); }
                    return Task.FromResult<uint?>(null);
                },
                () => new FakeHandler((request, _) => request.RequestUri?.AbsolutePath == "/steam/apps/320140/logo.png"
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(logoPng) }
                    : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));
            window.SetMediaGalleryServiceForTests(testGallery);
            await vm.RefreshAsync();
            var epicGame = vm.Games.Single(game => game.Id == 2);
            var firstGame = vm.Games.Single(game => game.Id == 1);
            Check(epicGame.LogoSource is null, "El juego de Epic no trae un logo directo en el modelo");
            vm.SelectLibraryGameCommand.Execute(epicGame);
            await WaitUntilAsync(() =>
            {
                window.UpdateLayout();
                var logoImg = VisualDescendants<Image>(content).FirstOrDefault(image => image.Name == "SelectedGameLogoImage");
                return Task.FromResult(vm.HasSelectedGameLogo && logoImg is { Visibility: Visibility.Visible, Source: BitmapSource });
            }, TimeSpan.FromSeconds(10));
            var heroLogo = VisualDescendants<Image>(content).Single(image => image.Name == "SelectedGameLogoImage");
            var heroTitle = VisualDescendants<TextBlock>(content).Single(text => text.Name == "SelectedGameTitleText");
            Check(heroLogo.Visibility == Visibility.Visible && heroLogo.Source is BitmapSource && heroTitle.Visibility == Visibility.Collapsed && logoSearchCount == 1,
                "Los detalles de un juego no-Steam resuelven y muestran la imagen del título");

            vm.MarkSelectedGameLogoFailed();
            window.UpdateLayout();
            Check(heroLogo.Visibility == Visibility.Collapsed && heroTitle.Visibility == Visibility.Visible,
                "Si el logo falla se vuelve al título en texto sin romper los enlaces");

            vm.SelectLibraryGameCommand.Execute(firstGame);
            vm.SelectLibraryGameCommand.Execute(epicGame);
            window.UpdateLayout();
            Check(vm.HasSelectedGameLogo && heroLogo.Visibility == Visibility.Visible && heroTitle.Visibility == Visibility.Collapsed && logoSearchCount == 1,
                "Al volver al juego no-Steam el logo en caché se muestra al instante y los enlaces siguen intactos");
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
