using LaunchLess.Desktop;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunDesktopCapturesUiChecks()
    {
        Application? app = null;
        try
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(App).TypeHandle);
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckDesktopCapturesUiAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} desktop captures UI checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckDesktopCapturesUiAsync()
    {
        // 1. Responsive grid metrics scale cleanly with screen width
        var small = PersonalCapturesView.CalculateGridMetrics(780);
        var medium = PersonalCapturesView.CalculateGridMetrics(1140);
        var wide = PersonalCapturesView.CalculateGridMetrics(1620);
        var ultrawide = PersonalCapturesView.CalculateGridMetrics(2100);
        Check(small.Columns == 3 && medium.Columns == 4 && wide.Columns == 6 && ultrawide.Columns == 7,
            $"El número de columnas escala con el tamaño de pantalla ({small.Columns}->{medium.Columns}->{wide.Columns}->{ultrawide.Columns})");
        Check(Math.Abs(medium.ThumbHeight - Math.Round(medium.CardWidth * 9d / 16d)) <= 1,
            "Las miniaturas conservan proporción 16:9 exacta");

        // 2. Friendly folder names in Spanish and English
        LocalizationService.SetLanguage("es-ES");
        Check(PersonalCapturesView.FriendlyFolderName(@"C:\Program Files (x86)\Steam\userdata\123456789\760\remote") == "Capturas de Steam (123456789)",
            "Las carpetas de Steam muestran un nombre limpio en español");
        Check(PersonalCapturesView.FriendlyFolderName(@"C:\Users\ExampleUser\Videos") == "Videos",
            "Las carpetas normales muestran su nombre corto");

        // 3. Full live Desktop Captures view test + Cinema video & lightbox opening
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("media.personal.defaultsInitialized", "true");

        var videosDir = Path.Combine(library.Root, "Videos");
        var steamDir = Path.Combine(library.Root, "Steam", "userdata", "123456789", "760", "remote");
        var screensDir = Path.Combine(steamDir, "1091500", "screenshots");
        Directory.CreateDirectory(videosDir);
        Directory.CreateDirectory(screensDir);

        var mp4 = Convert.FromBase64String(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", "h264-aac.mp4.b64")));
        for (var i = 0; i < 6; i++)
        {
            var clipPath = Path.Combine(videosDir, $"2026-11-22 21-4{i}-10.mp4");
            await File.WriteAllBytesAsync(clipPath, mp4);
            File.SetCreationTimeUtc(clipPath, DateTime.UtcNow.AddMinutes(-i * 12));
            File.SetLastWriteTimeUtc(clipPath, DateTime.UtcNow.AddMinutes(-i * 12));
        }
        for (var i = 0; i < 6; i++)
        {
            var imgPath = Path.Combine(screensDir, $"Cyberpunk_20261122_{i:00}.png");
            WriteSceneImage(imgPath, 1280, 720,
                Color.FromRgb((byte)(30 + i * 25), (byte)(50 + i * 15), (byte)(120 + i * 18)),
                Color.FromRgb(18, 22, 34),
                Color.FromRgb(245, 200, 95), false);
            File.SetCreationTimeUtc(imgPath, DateTime.UtcNow.AddMinutes(-(6 + i) * 15));
            File.SetLastWriteTimeUtc(imgPath, DateTime.UtcNow.AddMinutes(-(6 + i) * 15));
        }

        await using var catalog = WindowsPersonalMediaCatalog.Create(library.Store);
        await catalog.InitializeAsync();
        await catalog.AddFolderAsync(steamDir);
        await catalog.AddFolderAsync(videosDir);

        PersonalCaptureOpenRequest? lastRequest = null;
        var view = new PersonalCapturesView(library.Store, catalog, request =>
        {
            lastRequest = request;
            return Task.CompletedTask;
        });

        // Apply warm gold theme resources similar to user's screenshot for realistic visual check
        var shotsDir = Environment.GetEnvironmentVariable("LL_CAPTURES_SHOT");
        var host = new Window
        {
            Width = 1220,
            Height = 860,
            WindowStyle = WindowStyle.None,
            Background = (Brush)Application.Current.Resources["CanvasBrush"],
            Foreground = (Brush)Application.Current.Resources["TextBrush"],
            FontFamily = new FontFamily("Segoe UI"),
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = shotsDir is null ? -10000 : 40,
            Top = shotsDir is null ? -10000 : 40,
            Content = view
        };
        host.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(view.VisibleCardCount == 12), TimeSpan.FromSeconds(20));
            await Task.Delay(700);
            host.UpdateLayout();

            // Verify symmetry: every card in first row has identical ActualWidth, first aligns to X=0, last aligns to right edge
            var cardsGrid = (Grid)typeof(PersonalCapturesView).GetField("_cardsGrid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            var cardButtons = cardsGrid.Children.OfType<Button>().ToArray();
            var cols = view.CurrentColumns;
            Check(cols == 4, $"A 1220px de ancho se muestran 4 columnas (obtenidas: {cols})");
            var firstRow = cardButtons.Take(cols).ToArray();
            var expectedWidth = firstRow[0].ActualWidth;
            Check(firstRow.All(b => Math.Abs(b.ActualWidth - expectedWidth) < 1.5),
                $"Todas las tarjetas de la fila tienen el mismo ancho simétrico ({expectedWidth:0.0}px)");
            var firstLeft = firstRow[0].TransformToAncestor(cardsGrid).Transform(new Point(0, 0)).X;
            var lastRight = firstRow[^1].TransformToAncestor(cardsGrid).Transform(new Point(firstRow[^1].ActualWidth, 0)).X;
            Check(Math.Abs(firstLeft) < 1.0 && Math.Abs(lastRight - cardsGrid.ActualWidth) < 1.5,
                $"La cuadrícula queda pegada simétricamente a ambos bordes (izq={firstLeft:0.0}, der={lastRight:0.0} de {cardsGrid.ActualWidth:0.0})");

            if (shotsDir is not null)
            {
                Directory.CreateDirectory(shotsDir);
                SaveVisualPng(host, Path.Combine(shotsDir, "captures-1220-collapsed.png"));
            }

            host.Height = 700;
            host.UpdateLayout();
            var scroll = (ScrollViewer)cardsGrid.Parent;
            var presenter = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
            Check(scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible,
                "La barra vertical aparece cuando no caben todas las filas de Media");
            Check(cardsGrid.Children.OfType<Button>().All(card =>
            {
                var right = card.TransformToAncestor(presenter).Transform(new Point(card.ActualWidth, 0)).X;
                return right <= presenter.ActualWidth - 11;
            }), "Los bordes derechos de las tarjetas dejan margen dentro del area visible");
            host.Height = 860;

            // Expand watched folders and verify expanded view renders cleanly
            var toggleButton = (Button)typeof(PersonalCapturesView).GetField("_foldersToggle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            toggleButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(200);
            host.UpdateLayout();
            Check(view.AreFoldersExpanded, "El panel de carpetas vigiladas se despliega al pulsar Gestionar");
            if (shotsDir is not null) SaveVisualPng(host, Path.Combine(shotsDir, "captures-1220-folders-open.png"));

            // Collapse again and widen window to verify more columns appear automatically
            toggleButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            host.Width = 1720;
            await Task.Delay(400);
            host.UpdateLayout();
            Check(view.CurrentColumns >= 6, $"Al agrandar la pantalla caben más tarjetas por fila ({view.CurrentColumns} columnas a 1720px)");
            if (shotsDir is not null) SaveVisualPng(host, Path.Combine(shotsDir, "captures-1720-wide.png"));

            // Direct click on a clip card opens it immediately (no separate Play button!)
            var clipCard = cardButtons.First(b => ((PersonalMediaCatalogEntry)b.Tag).Asset.Kind == GameMediaKind.PersonalClip);
            var tooltipOpening = (ToolTipEventArgs)Activator.CreateInstance(typeof(ToolTipEventArgs),
                BindingFlags.Instance | BindingFlags.NonPublic, null, [true], null)!;
            clipCard.RaiseEvent(tooltipOpening);
            Check(tooltipOpening.Handled, "Escritorio cancela el tooltip al pasar el ratón sobre una captura");
            var menu = clipCard.ContextMenu;
            typeof(PersonalCapturesView).GetMethod("PopulateCardContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(view, [menu, clipCard.Tag]);
            var menuItems = menu.Items.OfType<MenuItem>().ToArray();
            Check(menuItems.Length == 6 && menu.Items.OfType<Separator>().Count() == 2
                && menuItems.All(item => item.MinHeight == 22 && item.Icon is TextBlock { Text.Length: > 0 }),
                "El menú de un clip agrupa las acciones y muestra iconos en filas compactas");
            clipCard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(150);
            Check(lastRequest is not null && lastRequest.Selected.Kind == GameMediaKind.PersonalClip && lastRequest.AllItems.Count == 12,
                "Hacer clic en un clip lo abre directamente sin necesidad de pulsar otro botón");

            // Verify Desktop Cinema VideoPlayerWindow creates Cinema icon layout without gamepad-only hint
            var cinemaPlayer = new VideoPlayerWindow(consoleMode: false, previewMode: false, cinemaMode: true)
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000
            };
            var hint = (TextBlock)typeof(VideoPlayerWindow).GetField("_controllerHint", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cinemaPlayer)!;
            var playBtn = (Button)typeof(VideoPlayerWindow).GetField("_playPause", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cinemaPlayer)!;
            Check(cinemaPlayer.WindowStyle == WindowStyle.None && playBtn.Content is not string && hint.Visibility == Visibility.Collapsed,
                "El reproductor Cinema de escritorio usa iconos limpios sin texto ni pista de mando");
            cinemaPlayer.Close();

            // Direct click on a screenshot opens it and CaptureLightboxWindow loads it cleanly
            var imageCard = cardButtons.First(b => ((PersonalMediaCatalogEntry)b.Tag).Asset.Kind == GameMediaKind.PersonalScreenshot);
            lastRequest = null;
            imageCard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(150);
            Check(lastRequest is not null && lastRequest.Selected.Kind == GameMediaKind.PersonalScreenshot,
                "Hacer clic en una imagen la abre directamente");

            var lightbox = new CaptureLightboxWindow(lastRequest!.Selected)
            {
                Owner = host,
                CaptionProvider = lastRequest.CaptionProvider,
                NeighbourProvider = (asset, dir) =>
                {
                    var idx = lastRequest.AllItems.ToList().FindIndex(a => a.Id == asset.Id);
                    var nextIdx = idx + dir;
                    return idx >= 0 && nextIdx >= 0 && nextIdx < lastRequest.AllItems.Count ? lastRequest.AllItems[nextIdx] : null;
                },
                ShowActivated = false,
                ShowInTaskbar = false
            };
            if (shotsDir is null) { lightbox.Left = -10000; lightbox.Top = -10000; }
            else lightbox.UseBounds(new Rect(140, 120, 1080, 608));
            lightbox.Show();
            await Task.Delay(250);
            lightbox.UpdateLayout();
            var lbImg = (Image)typeof(CaptureLightboxWindow).GetField("_image", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lightbox)!;
            Check(lbImg.Source is not null, "El visor Cinema de capturas carga la imagen correctamente");
            if (shotsDir is not null) SaveVisualPng(lightbox, Path.Combine(shotsDir, "captures-lightbox.png"));
            lightbox.Close();

            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var previous = (Button)typeof(PersonalCapturesView).GetField("_previous", flags)!.GetValue(view)!;
            var next = (Button)typeof(PersonalCapturesView).GetField("_next", flags)!.GetValue(view)!;
            Check(Equals(previous.Content, "Página anterior") && Equals(next.Content, "Página siguiente"),
                "La paginacion de Capturas usa el idioma seleccionado en espanol");
            LocalizationService.SetLanguage("en-US");
            Check(Equals(previous.Content, "Previous page") && Equals(next.Content, "Next page"),
                "Los dos botones de paginacion cambian a ingles");

            var deletedClip = ((PersonalMediaCatalogEntry)clipCard.Tag).Asset;
            File.Delete(deletedClip.LocalPath!);
            await catalog.ScanAllAsync();
            Check((await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 20)).Items
                .Any(item => item.Asset.Id == deletedClip.Id && item.Asset.Availability == MediaAvailability.Missing),
                "El escaneo automatico conserva el clip marcado como Missing");
            var rescan = (Button)typeof(PersonalCapturesView).GetField("_rescan", flags)!.GetValue(view)!;
            rescan.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(view.VisibleCardCount == 11 && rescan.IsEnabled), TimeSpan.FromSeconds(10));
            Check(view.VisibleCardCount == 11 && (await catalog.GetPageAsync(new PersonalMediaQuery(), 0, 20)).Items
                .All(item => item.Asset.Id != deletedClip.Id),
                "Reescanear carpetas retira el clip borrado del indice y de la vista");
        }
        finally
        {
            host.Close();
            view.Dispose();
        }
    }

    private static void SaveVisualPng(FrameworkElement element, string filePath)
    {
        element.UpdateLayout();
        var width = Math.Max(1, (int)Math.Round(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Round(element.ActualHeight));
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var stream = File.Create(filePath);
        encoder.Save(stream);
    }
}
