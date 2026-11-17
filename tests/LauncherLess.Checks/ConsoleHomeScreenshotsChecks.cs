using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static async Task CheckConsoleHomeScreenshotsAsync(TemporaryLibrary library, MainViewModel vm)
    {
        // Console only finishes preparing its first Home view once an offers catalog is available.
        vm.ApplyOffersFeed(new OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        await library.SqlAsync("UPDATE GameCopies SET Store='Steam', ExternalId='1808500' WHERE Id=1;");
        await library.Store.SetPreferenceAsync("controller.override.Steam.1808500", "Full");
        var path = Path.Combine(library.Root, "console-screenshot.png");
        await WritePngAsync(path);
        await library.Store.SetMediaSourceAsync(1, "Steam", "1808500");
        var context = await library.Store.CaptureMediaQueryAsync(1, 1, "Steam");
        var storage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        var asset = await storage.ImportLocalAsync(path, GameMediaKind.PromotionalScreenshot, MediaStorageKind.ExternalReference);
        await library.Store.SaveMediaAsync(context, asset,
            new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Steam", "1808500", "fixture", null, 0), false);
        var requests = 0;
        using var http = new HttpClient(new FakeHandler((_, _) => { requests++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }));
        using var gallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs,
            new SteamStoreScreenshotProvider(http), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), http));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, mediaGalleryService: gallery)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var logoPixels = new byte[20 * 20 * 4];
            for (var y = 8; y < 12; y++) for (var x = 3; x < 8; x++) logoPixels[(y * 20 + x) * 4 + 3] = 255;
            var logo = BitmapSource.Create(20, 20, 96, 96, PixelFormats.Bgra32, null, logoPixels, 80);
            var cropped = (BitmapSource)typeof(ControllerWindow).GetMethod("CropLogoTransparency", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [logo])!;
            Check(cropped.PixelWidth == 5 && cropped.PixelHeight == 4, "El logo descarta los márgenes transparentes al mostrarse");
            var gamesField = typeof(ControllerWindow).GetField("_games", flags)!;
            await WaitUntilAsync(() => Task.FromResult(((IEnumerable<Game>)gamesField.GetValue(window)!).Any(game => game.Id == 1)), TimeSpan.FromSeconds(15));
            // the row is only scheduled once Console has finished preparing and the loading screen and entry animation are gone
            var shell = (FrameworkElement)typeof(ControllerWindow).GetField("_shell", flags)!.GetValue(window)!;
            await WaitUntilAsync(() => Task.FromResult(typeof(ControllerWindow).GetField("_loadingScreen", flags)!.GetValue(window) is null
                && shell.IsVisible), TimeSpan.FromSeconds(30));
            var game =((IEnumerable<Game>)gamesField.GetValue(window)!).Single(item => item.Id == 1) with { MetadataLogoPath = path };
            typeof(ControllerWindow).GetMethod("PreviewGame", flags)!.Invoke(window, [game]);
            var strip = (ScrollViewer)typeof(ControllerWindow).GetField("_homeScreenshots", flags)!.GetValue(window)!;
            await WaitUntilAsync(() => Task.FromResult(strip.Visibility == Visibility.Visible
                && strip.Content is StackPanel { Children.Count: > 0 } ready && ready.Children[0] is Border { Child: Image }), TimeSpan.FromSeconds(15));
            var row = (StackPanel)strip.Content;
            var image = (Image)((Border)row.Children[0]).Child;
            var body = (StackPanel)typeof(ControllerWindow).GetField("_body", flags)!.GetValue(window)!;
            var info = (StackPanel)typeof(ControllerWindow).GetField("_homeInfo", flags)!.GetValue(window)!;
            Check(image.Source is BitmapSource && strip.Parent is Grid screenshotPanel
                && body.Children.IndexOf(screenshotPanel) == body.Children.IndexOf(info) + 1,
                "La captura Steam aparece en la fila situada debajo de los logros de Inicio");
            window.UpdateLayout();
            var viewport = (ScrollViewer)typeof(ControllerWindow).GetField("_bodyScroll", flags)!.GetValue(window)!;
            var top = strip.TranslatePoint(new Point(0, 0), viewport).Y;
            Check(strip.ActualHeight > 0 && top + strip.ActualHeight / 2 <= viewport.ViewportHeight && top + strip.ActualHeight > 0,
                $"Al menos media fila de capturas queda visible en la pantalla de Inicio (top={top:0.0}, h={strip.ActualHeight:0.0}, vp={viewport.ViewportHeight:0.0}, win={window.ActualWidth:0}x{window.ActualHeight:0})");
            Check(requests == 0, "Las capturas guardadas se muestran sin acceder a la red cuando está desactivada");
            var next = ((IEnumerable<Game>)gamesField.GetValue(window)!).Single(item => item.Id == 2);
            typeof(ControllerWindow).GetMethod("PreviewGame", flags)!.Invoke(window, [next]);
            // the row now shows loading cards straight away; what must be gone are the previous game's pictures
            Check(strip.Content is not StackPanel previousRow || previousRow.Children.OfType<Border>().All(card => card.Child is not Image),
                "Al cambiar a otro juego desaparecen las capturas anteriores");
            var render = typeof(ControllerWindow).GetMethod("Render", flags, null, Type.EmptyTypes, null)!;
            render.Invoke(window, null);
            render.Invoke(window, null);
            Check(strip.Parent is Grid currentPanel && body.Children.Contains(currentPanel),
                "Inicio conserva la fila de capturas al redibujarse repetidamente");

            // Whatever shows instead of Home leaves its preview stale, so coming back previews the game in focus again and its
            // pictures are not left as loading cards.
            bool ShowsPictures() => strip.Visibility == Visibility.Visible && strip.Content is StackPanel { Children.Count: > 0 } pictures
                && pictures.Children[0] is Border { Child: Image };
            bool Stale() => (bool)typeof(ControllerWindow).GetField("_homePreviewStale", flags)!.GetValue(window)!;
            typeof(ControllerWindow).GetMethod("PreviewGame", flags)!.Invoke(window, [game]);
            await WaitUntilAsync(() => Task.FromResult(ShowsPictures()), TimeSpan.FromSeconds(15));
            var go = typeof(ControllerWindow).GetMethod("Go", flags, null, [typeof(string)], null)!;
            go.Invoke(window, ["Biblioteca"]);
            await Task.Delay(300);
            var staleAway = Stale();
            go.Invoke(window, ["Inicio"]);
            await Task.Delay(500);
            typeof(ControllerWindow).GetMethod("PreviewGame", flags)!.Invoke(window, [game]);
            await WaitUntilAsync(() => Task.FromResult(ShowsPictures()), TimeSpan.FromSeconds(15));
            Check(staleAway && !Stale() && ShowsPictures(), "Al volver a Inicio desde otra sección el juego en foco vuelve a cargar sus capturas");
        }
        finally { window.Close(); }
    }

    // Console loads the store images of an Epic game that has none stored yet, shows them in its Home row, uses the first as the
    // game's background and shows its tall cover in the square tile from the part that has the detail.
    private static async Task CheckConsoleEpicScreenshotsAsync(TemporaryLibrary library, MainViewModel vm)
    {
        var tallCover = Path.Combine(library.Root, "tall-cover.png");
        var coverPixels = new byte[120 * 240 * 4];
        for (var y = 0; y < 240; y++)
            for (var x = 0; x < 120; x++)
            {
                var shade = y >= 150 ? Detailed(x, y) : (byte)70;   // plain on top, lettering-like detail at the bottom
                var at = (y * 120 + x) * 4;
                coverPixels[at] = coverPixels[at + 1] = coverPixels[at + 2] = shade;
                coverPixels[at + 3] = 255;
            }
        var coverEncoder = new PngBitmapEncoder();
        coverEncoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(120, 240, 96, 96, PixelFormats.Bgra32, null, coverPixels, 120 * 4)));
        using (var coverFile = File.Create(tallCover)) coverEncoder.Save(coverFile);
        await library.SqlAsync("UPDATE GameCopies SET Store='Epic', ExternalId='focus-two-app', ProviderNamespace='focus-two-ns', CatalogItemId='focus-two-cat', ArtifactId='focus-two-app', "
            + $"CoverCachePath='{tallCover.Replace("'", "''", StringComparison.Ordinal)}' WHERE Id=2;");
        await library.Store.SetPreferenceAsync("controller.override.Epic.focus-two-app", "Full");
        var png = EpicChecksPngBytes();
        int indexRequests = 0, contentRequests = 0, downloads = 0, unexpected = 0;
        using var epicHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var address = request.RequestUri!.AbsoluteUri;
            if (address == EpicContentRoot + "content/productmapping") { indexRequests++; return Json(EpicIndexJson(("focus-two-ns", "focus-two"))); }
            if (address == EpicContentRoot + "en-US/content/products/focus-two")
            {
                contentRequests++;
                return Json(Encoding.UTF8.GetString(EpicStoreJson("focus-two-ns",
                    EpicCarousel("https://cdn2.unrealengine.com/focus-1.jpg", "https://cdn2.unrealengine.com/focus-2.jpg"))));
            }
            unexpected++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var otherHttp = new HttpClient(new FakeHandler((_, _) => { unexpected++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }));
        using var gallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs,
            new SteamStoreScreenshotProvider(otherHttp), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), otherHttp),
            new EpicStoreScreenshotProvider(epicHttp), (_, _) => Task.FromResult<uint?>(null),
            () => new FakeHandler((request, _) =>
            {
                downloads++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent([.. png, .. Encoding.UTF8.GetBytes(request.RequestUri!.AbsolutePath)]) };
            }));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, mediaGalleryService: gallery)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var gamesField = typeof(ControllerWindow).GetField("_games", flags)!;
            var loadingField = typeof(ControllerWindow).GetField("_loadingScreen", flags)!;
            await WaitUntilAsync(() => Task.FromResult(((IEnumerable<Game>)gamesField.GetValue(window)!).Any(game => game.Id == 2)), TimeSpan.FromSeconds(15));
            await WaitUntilAsync(() => Task.FromResult(loadingField.GetValue(window) is null), TimeSpan.FromSeconds(30));
            var epicGame = ((IEnumerable<Game>)gamesField.GetValue(window)!).Single(item => item.Id == 2);
            typeof(ControllerWindow).GetMethod("PreviewGame", flags)!.Invoke(window, [epicGame]);
            var strip = (ScrollViewer)typeof(ControllerWindow).GetField("_homeScreenshots", flags)!.GetValue(window)!;
            await WaitUntilAsync(() => Task.FromResult(strip.Visibility == Visibility.Visible && strip.Content is StackPanel row
                && row.Children.OfType<Border>().Count(card => card.Child is Image { Source: BitmapSource }) == 2), TimeSpan.FromSeconds(30));
            var stored = await gallery.GetCachedAsync(2);
            Check(stored.Entries.Count == 2 && stored.Entries.All(entry => entry.Link.Provider == "Epic" && entry.Link.ExternalProductId == "focus-two-ns"),
                "Las capturas de la tienda de Epic de un juego de Console quedan guardadas con su origen");
            Check(indexRequests == 1 && contentRequests == 1 && downloads == 2 && unexpected == 0,
                "Console consulta la tienda de Epic una vez, descarga sus imágenes y no pasa por Steam ni IGDB");

            // the row lists the pictures in the provider's order (the shared gallery lists the last download first)
            var firstEntry = stored.Entries.OrderBy(entry => entry.Link.SortOrder).First();
            var cardsByAsset = (Dictionary<string, Border>)typeof(ControllerWindow).GetField("_homeScreenshotCardsByAsset", flags)!.GetValue(window)!;
            var rowCards = ((StackPanel)strip.Content!).Children.OfType<Border>().ToList();
            Check(rowCards.Count == 2 && cardsByAsset.TryGetValue(firstEntry.Asset.Id, out var firstCard) && ReferenceEquals(rowCards[0], firstCard),
                "La fila de Inicio de un juego de Epic empieza por la primera imagen del proveedor");

            // the game's background is that first picture of its row, enlarged, and no longer its cover art
            var firstPicture = firstEntry.Asset.LocalPath!;
            var candidates = (string[])typeof(ControllerWindow).GetField("_previewArtworkCandidates", flags)!.GetValue(window)!;
            var backgroundImage = (Image)typeof(ControllerWindow).GetField("_background", flags)!.GetValue(window)!;
            Check(candidates.Length > 0 && string.Equals(candidates[0], firstPicture, StringComparison.OrdinalIgnoreCase)
                && backgroundImage.Source is BitmapImage shown
                && (shown.UriSource is null || string.Equals(shown.UriSource.LocalPath, firstPicture, StringComparison.OrdinalIgnoreCase)),
                "El fondo de Inicio de un juego de Epic es la primera imagen de su fila, ampliada");

            // the tall cover shows the part with the detail in the square tile
            var artworks = (System.Collections.IDictionary)typeof(ControllerWindow).GetField("_homeCoverArtwork", flags)!.GetValue(window)!;
            Image? tile = null;
            await WaitUntilAsync(() =>
            {
                foreach (var artwork in artworks.Values)
                    if (((Game)artwork.GetType().GetProperty("Game")!.GetValue(artwork)!).Id == 2)
                        tile = (Image)artwork.GetType().GetProperty("Image")!.GetValue(artwork)!;
                return Task.FromResult(tile?.Source is not null);
            }, TimeSpan.FromSeconds(15));
            Check(tile!.Source is CroppedBitmap { SourceRect: { Y: > 0 } crop } && crop.Width == crop.Height,
                "La portada alta de un juego de Epic se muestra en la baldosa cuadrada desde la parte con más detalle");
        }
        finally { window.Close(); }
    }
}
