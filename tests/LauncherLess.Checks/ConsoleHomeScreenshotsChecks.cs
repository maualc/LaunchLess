using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static async Task CheckConsoleHomeScreenshotsAsync(TemporaryLibrary library, MainViewModel vm)
    {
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
            var game = ((IEnumerable<Game>)gamesField.GetValue(window)!).Single(item => item.Id == 1) with { MetadataLogoPath = path };
            typeof(ControllerWindow).GetMethod("PreviewGame", flags)!.Invoke(window, [game]);
            var strip = (ScrollViewer)typeof(ControllerWindow).GetField("_homeScreenshots", flags)!.GetValue(window)!;
            await WaitUntilAsync(() => Task.FromResult(strip.Visibility == Visibility.Visible
                && strip.Content is StackPanel { Children.Count: > 0 }), TimeSpan.FromSeconds(15));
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
                "Al menos media fila de capturas queda visible en la pantalla de Inicio");
            Check(requests == 0, "Las capturas guardadas se muestran sin acceder a la red cuando está desactivada");
            var next = ((IEnumerable<Game>)gamesField.GetValue(window)!).Single(item => item.Id == 2);
            typeof(ControllerWindow).GetMethod("PreviewGame", flags)!.Invoke(window, [next]);
            Check(strip.Visibility == Visibility.Collapsed && strip.Content is null,
                "Al cambiar a otro juego desaparecen las capturas anteriores");
            var render = typeof(ControllerWindow).GetMethod("Render", flags, null, Type.EmptyTypes, null)!;
            render.Invoke(window, null);
            render.Invoke(window, null);
            Check(strip.Parent is Grid currentPanel && body.Children.Contains(currentPanel),
                "Inicio conserva la fila de capturas al redibujarse repetidamente");
        }
        finally { window.Close(); }
    }
}
