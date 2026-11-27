using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static GameOffer DetailOffer(string id, string title, string store, string provider, string url, string? productType = null,
        string? productId = null, string? description = null, DateTimeOffset? release = null) =>
        new(provider, id, title, GameOfferKind.Discount, OfferProductKind.Game, store, "ES", new OfferMoney(1999, "EUR", 2),
            new OfferMoney(3999, "EUR", 2), 50, url, null, null, null, null, null, "Fixture", null, DateTimeOffset.UtcNow,
            ReleaseDate: release, StoreProductType: productType, StoreProductId: productId, Description: description);

    // A transparent picture with an opaque panel in the middle, standing in for the logo of a game (the bytes of its PNG).
    private static byte[] DetailLogoBytes()
    {
        const int width = 400, height = 100;
        var pixels = new byte[width * height * 4];
        for (var y = 10; y < height - 10; y++)
            for (var x = 10; x < width - 10; x++)
            {
                var at = (y * width + x) * 4;
                pixels[at] = 255; pixels[at + 1] = 255; pixels[at + 2] = 255; pixels[at + 3] = 255;
            }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // A small picture that stands in for a screenshot of Steam.
    private static byte[] DetailPicture()
    {
        const int size = 64;
        var pixels = new byte[size * size * 4];
        for (var at = 0; at < pixels.Length; at += 4) { pixels[at] = 120; pixels[at + 1] = 90; pixels[at + 2] = 60; pixels[at + 3] = 255; }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // Which part of a check that joins several conditions failed: one digit for each.
    private static string Flags(params bool[] values) => string.Join("", values.Select(value => value ? "1" : "0"));

    // The address that opens an offer in the application of its store, and the stores that have none.
    private static void CheckOfferStoreApps()
    {
        GameOffer Offer(string store, string url, string? type = null, string? id = null, string provider = "Fixture") =>
            DetailOffer("apps-" + store, "Apps", store, provider, url, type, id);
        Check(OfferStoreApps.ResolveAddress(Offer("Steam", "https://store.steampowered.com/app/1808500", "app", "1808500", "SteamStore")) == "steam://store/1808500"
                && OfferStoreApps.ResolveAddress(Offer("Steam", "https://store.steampowered.com/sub/123")) == "steam://openurl/https://store.steampowered.com/sub/123"
                && OfferStoreApps.ResolveAddress(Offer("Epic Games Store", "https://store.epicgames.com/en-US/p/detail-quest")) == "com.epicgames.launcher://store/p/detail-quest"
                && OfferStoreApps.ResolveAddress(Offer("GOG.com", "https://www.gog.com/en/game/cyberpunk_2077"))
                    == "goggalaxy://openStoreUrl/https%3A%2F%2Fwww.gog.com%2Fen%2Fgame%2Fcyberpunk_2077",
            "Una oferta de Steam, Epic o GOG se abre en la aplicación de su tienda por su identificador o su dirección");
        Check(OfferStoreApps.ResolveAddress(Offer("Humble", "https://www.humblebundle.com/store/detail")) is null
                && OfferStoreApps.ResolveAddress(Offer("Green Man Gaming", "https://www.greenmangaming.com/games/detail")) is null
                && OfferStoreApps.ResolveAddress(Offer("Epic Games Store", "https://www.gamerpower.com/open/giveaway")) is null
                && OfferStoreApps.ResolveAddress(Offer("Steam", "http://store.steampowered.com/sub/1")) is null
                && OfferStoreApps.AppName("Epic Games Store") == "Epic Games" && OfferStoreApps.AppName("Humble") is null,
            "Sin aplicación, o con un enlace que no es de la tienda o no es seguro, la oferta no se envía a ninguna aplicación");
    }

    // The screenshots of the game behind an offer: asked of Steam, kept on disk in Steam's order, and not asked again while they are fresh.
    private static async Task CheckSteamOfferScreenshotsAsync(TemporaryLibrary library)
    {
        var picture = DetailPicture();
        var requests = new List<string>();
        var steamAnswers = false;
        var picturesAreImages = true;
        HttpClient NewClient() => new(new FakeHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.ToString());
            if (request.RequestUri.Host == "store.steampowered.com")
            {
                if (!steamAnswers) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
                // the second picture is on a host that is not Steam's
                var app = Regex.Match(request.RequestUri.Query, "appids=(\\d+)").Groups[1].Value;
                var json = $"{{\"{app}\":{{\"success\":true,\"data\":{{\"screenshots\":["
                    + "{\"id\":1,\"path_full\":\"https://shared.akamai.steamstatic.com/ss_1.jpg\"},"
                    + "{\"id\":2,\"path_full\":\"https://evil.example.com/ss_2.jpg\"},"
                    + "{\"id\":3,\"path_full\":\"https://cdn.akamai.steamstatic.com/ss_3.jpg\"}]}}}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request };
            }
            var content = new ByteArrayContent(picturesAreImages ? picture : [1, 2, 3, 4]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
        }));
        var root = Path.Combine(library.Root, "offer-screenshots-check");
        using var first = NewClient();
        using var service = new SteamOfferScreenshots(root, first);
        var nothingKept = (await service.LoadAsync(42)).Count == 0 && service.GetCached(42).Count == 0;
        steamAnswers = true;
        var loaded = await service.LoadAsync(42);
        var inOrder = loaded.Count == 2 && loaded.All(File.Exists) && Path.GetFileName(loaded[0]).StartsWith("00-1.", StringComparison.Ordinal)
            && Path.GetFileName(loaded[1]).StartsWith("01-3.", StringComparison.Ordinal) && service.GetCached(42).SequenceEqual(loaded);
        var onlySteam = requests.All(url => !url.Contains("evil.example.com", StringComparison.Ordinal));
        Check(nothingKept && inOrder && onlySteam,
            "Lo que falló no se recuerda; las capturas se guardan en el orden de Steam y solo de sus servidores: " + Flags(nothingKept, inOrder, onlySteam));
        var asked = requests.Count;
        using var second = NewClient();
        using var again = new SteamOfferScreenshots(root, second);
        var freshAsksNothing = (await again.LoadAsync(42)).SequenceEqual(loaded) && requests.Count == asked;
        var cache = Path.Combine(root, "Cache", "OfferScreenshots");
        File.SetLastWriteTimeUtc(Path.Combine(cache, "42", ".complete"), DateTime.UtcNow.AddDays(-31));
        using var third = NewClient();
        using var stale = new SteamOfferScreenshots(root, third);
        var staleAsksTheList = (await stale.LoadAsync(42)).SequenceEqual(loaded) && requests.Count == asked + 1;
        Check(freshAsksNothing && staleAsksTheList,
            "Con las capturas al día no se pide nada a Steam; pasado un mes solo se consulta su lista: " + Flags(freshAsksNothing, staleAsksTheList));
        picturesAreImages = false;
        using var fourth = NewClient();
        using var broken = new SteamOfferScreenshots(root, fourth);
        Check((await broken.LoadAsync(43)).Count == 0 && !Directory.EnumerateFiles(Path.Combine(cache, "43")).Any(path => path.EndsWith(".part", StringComparison.Ordinal)),
            "Un archivo que no es una imagen no se guarda ni deja restos");
    }

    // The title logos of Steam apps: kept on disk, "Steam has none" kept too, what could not be asked is not remembered, and nothing is
    // asked again once it is on disk.
    private static async Task CheckSteamOfferLogosAsync(TemporaryLibrary library)
    {
        var logo = DetailLogoBytes();
        var requests = new List<string>();
        var steamAnswers = false;
        HttpClient NewClient() => new(new FakeHandler((request, _) =>
        {
            var url = request.RequestUri!.ToString();
            requests.Add(url);
            if (url.Contains("/apps/11/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
            if (url.Contains("/apps/12/", StringComparison.Ordinal) && !steamAnswers) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
            var content = new ByteArrayContent(logo);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
        }));
        var root = Path.Combine(library.Root, "offer-logos-check");
        using var first = NewClient();
        using var service = new SteamOfferLogos(root, first);
        var found = await service.LoadAsync(10);
        var kept = found is not null && File.Exists(found) && service.GetCached(10) == found;
        var none = await service.LoadAsync(11) is null && service.IsKnownMissing(11);
        var undecided = await service.LoadAsync(12) is null && !service.IsKnownMissing(12);
        steamAnswers = true;
        var retried = await service.LoadAsync(12) is not null;
        var asked = requests.Count;
        using var second = NewClient();
        using var again = new SteamOfferLogos(root, second);
        var disk = await again.LoadAsync(10) == found && await again.LoadAsync(11) is null && await again.LoadAsync(12) is not null && requests.Count == asked;
        Check(kept && none && undecided && retried && disk,
            "El logo de un juego de Steam se guarda en disco, «Steam no tiene logo» también, lo que no se pudo pedir se reintenta y lo guardado no se vuelve a pedir: "
            + Flags(kept, none, undecided, retried, disk));
    }

    // The offers of Console: the logo of the game in place of the title on the main screen, and the detail of an offer in the manner of
    // the page of a game.
    private static async Task CheckConsoleOfferDetailAsync(TemporaryLibrary library, MainViewModel vm)
    {
        var description = string.Join(" ", Enumerable.Range(1, 130).Select(number => "palabra" + number));
        vm.ApplyOffersFeed(new OfferFeedSnapshot([
            DetailOffer("arena", "Detail Arena", "Steam", "SteamStore", "https://store.steampowered.com/app/1808500", "app", "1808500", description, DateTimeOffset.UtcNow.AddYears(-1)),
            DetailOffer("legends", "Detail Legends", "Steam", "SteamStore", "https://store.steampowered.com/app/1808501", "app", "1808501"),
            DetailOffer("rivals", "Detail Rivals", "Steam", "SteamStore", "https://store.steampowered.com/app/1808502", "app", "1808502"),
            DetailOffer("quest", "Detail Quest", "Epic Games Store", "Fixture", "https://store.epicgames.com/en-US/p/detail-quest"),
            DetailOffer("nothing", "Unknown Thing", "Humble", "Fixture", "https://www.humblebundle.com/store/unknown-thing")],
            DateTimeOffset.UtcNow, true, "Fixture"));
        // Steam answers from a fake, so no check reaches the network: its search finds a game for every title but one, each app has
        // three screenshots and a logo, and the pictures are always the same small ones
        var steamRequests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var picture = DetailPicture();
        var logoBytes = DetailLogoBytes();
        var steam = new FakeHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            steamRequests.Enqueue(uri.ToString());
            HttpResponseMessage Answer(HttpContent content) => new(HttpStatusCode.OK) { Content = content, RequestMessage = request };
            HttpContent Png(byte[] bytes) { var content = new ByteArrayContent(bytes); content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png"); return content; }
            if (uri.Host == "store.steampowered.com" && uri.AbsolutePath.StartsWith("/search", StringComparison.Ordinal))
            {
                var term = Uri.UnescapeDataString(Regex.Match(uri.Query, "term=([^&]*)").Groups[1].Value);
                var rows = term == "Unknown Thing" ? "" :
                    $"<a class=\"search_result_row\" href=\"https://store.steampowered.com/app/777/Fixture/\"><span class=\"title\">{term}</span></a>";
                return Answer(new StringContent($"<html><body><div id=\"search_resultsRows\">{rows}</div></body></html>", System.Text.Encoding.UTF8, "text/html"));
            }
            if (uri.Host == "store.steampowered.com")
            {
                var app = Regex.Match(uri.Query, "appids=(\\d+)").Groups[1].Value;
                var list = string.Join(",", Enumerable.Range(1, 3).Select(number =>
                    $"{{\"id\":{number},\"path_full\":\"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{app}/ss_{number}.1920x1080.jpg\"}}"));
                return Answer(new StringContent($"{{\"{app}\":{{\"success\":true,\"data\":{{\"screenshots\":[{list}]}}}}}}", System.Text.Encoding.UTF8, "application/json"));
            }
            return Answer(Png(uri.AbsolutePath.EndsWith("/logo.png", StringComparison.Ordinal) ? logoBytes : picture));
        });
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, offersMediaHandler: steam)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeRailFlags)!
                .Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null), TimeSpan.FromSeconds(30));
            await Task.Delay(800);
            // The section is prepared while Console loads: its catalog is read, and the first offers have their logos and screenshots.
            var preparedCatalog = HomeRailField<object?>(window, "_storeSnapshot") is not null && HomeRailField<ControllerStoreItem[]>(window, "_storeItems").Length >= 5;
            var preparedLogos = HomeRailField<Dictionary<string, ImageSource?>>(window, "_storeTitleLogos").Count > 0;
            var shotsCache = Path.Combine(library.Root, "Cache", "OfferScreenshots");
            var preparedShots = Directory.Exists(shotsCache) && Directory.EnumerateDirectories(shotsCache).Any();
            Check(preparedCatalog && preparedLogos && preparedShots,
                "Mientras carga Console se prepara la sección de ofertas: su catálogo, y los logos y capturas de las primeras: " + Flags(preparedCatalog, preparedLogos, preparedShots));
            window.Width = 1920; window.Height = 1080;
            await Task.Delay(500);

            typeof(ControllerWindow).GetMethod("Go", HomeRailFlags, null, [typeof(string)], null)!.Invoke(window, ["Ofertas"]);
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_storeSnapshot") is not null
                && HomeRailField<ControllerStoreItem[]>(window, "_storeItems").Length >= 5), TimeSpan.FromSeconds(30));
            await Task.Delay(600);
            window.UpdateLayout();
            var items = HomeRailField<ControllerStoreItem[]>(window, "_storeItems");
            ControllerStoreItem Item(string title) => items.First(item => item.Offer.Title == title);
            var preview = HomeRailField<StackPanel>(window, "_storePreviewInfo");
            var input = typeof(ControllerWindow).GetMethod("Input", HomeRailFlags)!;
            Grid TitleSlot() => preview.Children.OfType<Grid>().First();
            bool ShowsLogo(Grid slot) => slot.Children.OfType<Image>().Any(image => image.Visibility == Visibility.Visible && image.Source is not null)
                && slot.Children.OfType<TextBlock>().All(text => text.Visibility == Visibility.Collapsed);
            async Task PreviewAsync(string title, int wait)
            {
                typeof(ControllerWindow).GetMethod("UpdateControllerStorePreview", HomeRailFlags)!.Invoke(window, [Item(title)]);
                await Task.Delay(wait);
            }

            // Main screen: the title is the logo of the game when it has one, for any store; otherwise the title text stays.
            await PreviewAsync("Detail Arena", 30);
            var knownLogo = ShowsLogo(TitleSlot());
            await PreviewAsync("Detail Quest", 1200);
            var otherStoreLogo = ShowsLogo(TitleSlot());
            Check(knownLogo && otherStoreLogo, "El título de una oferta es el logo de su juego de Steam, sea de la tienda que sea: " + Flags(knownLogo, otherStoreLogo));
            await PreviewAsync("Unknown Thing", 1200);
            var find = typeof(ControllerWindow).GetMethod("FindStoreOfferSteamAppAsync", HomeRailFlags)!;
            var textStays = !ShowsLogo(TitleSlot()) && TitleSlot().Children.OfType<TextBlock>().Any(text => text.Text == "Unknown Thing" && text.Visibility == Visibility.Visible);
            var appsFound = await (Task<string?>)find.Invoke(window, [Item("Detail Legends").Offer, CancellationToken.None])! == "1808501"
                && await (Task<string?>)find.Invoke(window, [Item("Detail Quest").Offer, CancellationToken.None])! == "777"
                && await (Task<string?>)find.Invoke(window, [Item("Unknown Thing").Offer, CancellationToken.None])! is null;
            Check(textStays && appsFound, "Sin juego de Steam con su nombre el título sigue siendo el texto, y el juego tras una oferta es el que ella nombra o el de su nombre exacto: "
                + Flags(textStays, appsFound));

            // The detail: no store tabs, preview or notice about the catalog, and the art as on the lists.
            var content = HomeRailField<StackPanel>(window, "_storeContent");
            var notice = LocalizationService.Translate("Mostrando ofertas guardadas · comprueba el precio en la tienda.");
            bool HasNotice() => ControllerDescendants(content).OfType<TextBlock>().Any(text => text.Text == notice);
            var listNotice = HasNotice();
            var open = typeof(ControllerWindow).GetMethod("OpenControllerStoreDetail", HomeRailFlags)!;
            open.Invoke(window, [Item("Detail Arena")]);
            await Task.Delay(700);
            window.UpdateLayout();
            var toolbar = HomeRailField<Grid>(window, "_storeToolbar");
            var backdrop = HomeRailField<Image>(window, "_storeBackdropA");
            var surface = HomeRailField<Grid>(window, "_storeBackgroundSurface");
            var layout = toolbar.Visibility == Visibility.Collapsed && preview.Visibility == Visibility.Collapsed
                && backdrop.Stretch == Stretch.Uniform && backdrop.HorizontalAlignment == HorizontalAlignment.Right
                && backdrop.VerticalAlignment == VerticalAlignment.Top && backdrop.OpacityMask is not null && HomeRailField<bool>(window, "_storeDetailLayout");
            var detailNotice = HasNotice();
            Check(listNotice && !detailNotice && layout,
                "La lista avisa de que muestra ofertas guardadas; el detalle no lo repite, quita las pestañas y la vista previa y deja el arte como en las listas: "
                + Flags(listNotice, !detailNotice, layout));

            // The actions: the store (when its application is installed), the browsers and following, with the two last as an icon only.
            var actions = HomeRailField<List<Button>>(window, "_storeDetailActions");
            var steamInstalled = OfferStoreApps.IsInstalled("steam://store/1");
            var expectedTags = (steamInstalled ? new[] { "store:detail:app" } : [])
                .Concat(["store:detail:browser", "store:detail:external", "store:detail:track"]).ToArray();
            Button Action(string tag) => actions.First(button => Equals(button.Tag, tag));
            var tagsOk = actions.Select(button => (string)button.Tag!).SequenceEqual(expectedTags);
            var firstFocus = Equals(System.Windows.Input.Keyboard.FocusedElement is Button focusedAction ? focusedAction.Tag : null, expectedTags[0]);
            var noLibrary = ControllerDescendants(content).OfType<Button>().All(button => !Equals(button.Tag, "store:detail:library"));
            Check(tagsOk && firstFocus && noLibrary,
                "Las acciones son la tienda (si su aplicación está instalada), el navegador de Console, el del sistema y el seguimiento; el foco empieza en la primera y no hay ficha de biblioteca: "
                + Flags(tagsOk, firstFocus, noLibrary) + " " + string.Join(",", actions.Select(button => button.Tag)));
            bool IconOnly(Button button) => button.Content is Border { Child: System.Windows.Shapes.Path } && button.Width == 58 && button.Height == 58
                && ReferenceEquals(button.Style, window.FindResource("ConsoleHomeFavoriteButton")) && AutomationPropertiesName(button).Length > 0;
            var consoleFocus = HomeRailField<Border>(window, "_consoleFocus");
            Action("store:detail:external").Focus();
            await Task.Delay(300);
            var externalRound = consoleFocus.CornerRadius.TopLeft >= 1000;
            Action("store:detail:track").Focus();
            await Task.Delay(300);
            var followRound = consoleFocus.CornerRadius.TopLeft >= 1000;
            actions[0].Focus();
            await Task.Delay(100);
            var iconOnly = IconOnly(Action("store:detail:external")) && IconOnly(Action("store:detail:track"));
            Check(iconOnly && externalRound && followRound,
                "El navegador del sistema y el seguimiento son solo icono, sin fondo, con su nombre y con selector circular: " + Flags(iconOnly, externalRound, followRound));

            // The price first, then the discount and the old price; «Compatible con mando» is a mark like «En tu biblioteca».
            var priceLine = ControllerDescendants(content).OfType<WrapPanel>()
                .First(panel => panel.Children.OfType<TextBlock>().Any(text => text.TextDecorations == TextDecorations.Strikethrough));
            var priceOrder = priceLine.Children.Count >= 3 && priceLine.Children[0] is TextBlock { TextDecorations.Count: 0 } firstPrice
                && firstPrice.Text == Item("Detail Arena").Offer.CardPriceLabel && priceLine.Children[1] is Border
                && priceLine.Children[2] is TextBlock { TextDecorations: var decorations } && decorations == TextDecorations.Strikethrough;
            string Badge(UIElement element) => ControllerDescendants((DependencyObject)element).OfType<TextBlock>().FirstOrDefault()?.Text ?? "";
            var marks = priceLine.Children.OfType<Border>().Skip(1).Select(Badge).ToArray();
            var marksOk = marks.SequenceEqual([LocalizationService.Translate("En tu biblioteca"), LocalizationService.Translate("Compatible con mando")]);
            var shortSupport = !ControllerDescendants(content).OfType<TextBlock>().Any(text => text.Text.Contains("soporte", StringComparison.OrdinalIgnoreCase)
                || text.Text.Contains("support verified", StringComparison.OrdinalIgnoreCase));
            Check(priceOrder && marksOk && shortSupport,
                "El precio actual va primero, luego el descuento y el precio anterior, y la compatibilidad con mando es una marca corta: "
                + Flags(priceOrder, marksOk, shortSupport) + " " + string.Join(" | ", marks));

            // The title is the logo of the game, the description shows five lines, and more offers of the store are under the detail.
            var logoShown = ShowsLogo(ControllerDescendants(content).OfType<Grid>().First(grid => AutomationPropertiesName(grid) == "Detail Arena" && grid.Children.OfType<Image>().Any()));
            var descriptionScroll = HomeRailField<ScrollViewer?>(window, "_gameDescriptionScroll")!;
            var line = Math.Ceiling(((TextBlock)descriptionScroll.Content).FontSize * ((TextBlock)descriptionScroll.Content).FontFamily.LineSpacing);
            var fiveLines = descriptionScroll.ActualHeight <= line * 5 + .5 && descriptionScroll.ScrollableHeight > line * 3 && !descriptionScroll.Focusable;
            List<FrameworkElement> BandItems(string key) => HomeRailField<System.Collections.IList>(window, "_storeDetailBands").Cast<object>()
                .Where(band => (string)band.GetType().GetProperty("Key")!.GetValue(band)! == key)
                .SelectMany(band => ((System.Collections.IEnumerable)band.GetType().GetProperty("Items")!.GetValue(band)!).Cast<FrameworkElement>()).ToList();
            var cards = BandItems("more");
            var moreOk = cards.Count == 2 && cards.All(card => items.First(entry => entry.OfferKey == (string)card.Tag!).Offer.Store == "Steam"
                && (string)card.Tag! != Item("Detail Arena").OfferKey);
            Check(logoShown && fiveLines && moreOk,
                "El detalle muestra el logo del juego, la descripción en cinco líneas y más ofertas de la misma tienda: " + Flags(logoShown, fiveLines, moreOk));

            // The screenshots of the game: asked of Steam once, kept on disk, and shown as a band under the description.
            await WaitUntilAsync(() => Task.FromResult(BandItems("screenshots").Count == 3), TimeSpan.FromSeconds(10));
            var shots = BandItems("screenshots");
            string ShotPath(FrameworkElement card) => (string)card.Tag!.GetType().GetProperty("Path")!.GetValue(card.Tag)!;
            var stored = Path.Combine(library.Root, "Cache", "OfferScreenshots", "1808500");
            var shotsOk = shots.Count == 3 && shots.All(card => card is Border { Focusable: true, Child: Image } && card.Tag?.GetType().Name == "ConsoleViewerPicture"
                && File.Exists(ShotPath(card)) && Path.GetDirectoryName(ShotPath(card)) == stored);
            var shotsHeading = ControllerDescendants(content).OfType<TextBlock>().Any(text => text.Text == LocalizationService.Translate("Capturas"));
            var ofArena = steamRequests.Where(url => url.Contains("1808500", StringComparison.Ordinal) && !url.EndsWith("/logo.png", StringComparison.Ordinal)).ToArray();
            var askedOnce = ofArena.Count(url => url.Contains("appdetails", StringComparison.Ordinal)) == 1 && ofArena.Count(url => url.Contains("steamstatic.com", StringComparison.Ordinal)) == 3;
            Check(shotsOk && shotsHeading && askedOnce,
                "El detalle muestra, bajo la descripción, las capturas del juego de Steam, guardadas en disco y pedidas una vez: " + Flags(shotsOk, shotsHeading, askedOnce));

            // Moving through the detail: along a row, down to the screenshots and to more offers of the store (the page glides with the
            // focus), and back up, remembering the picture, to the actions and from them to the navigation.
            FrameworkElement Focused() => (FrameworkElement)System.Windows.Input.Keyboard.FocusedElement;
            var scroller = HomeRailField<ScrollViewer>(window, "_storeScroller");
            input.Invoke(window, [ControllerAction.Right]);
            var toNextAction = Equals(Focused().Tag, expectedTags[1]);
            input.Invoke(window, [ControllerAction.Down]);
            await Task.Delay(200);
            var toShots = ReferenceEquals(Focused(), shots[0]);
            input.Invoke(window, [ControllerAction.Right]);
            var alongShots = ReferenceEquals(Focused(), shots[1]);
            input.Invoke(window, [ControllerAction.Down]);
            await Task.Delay(500);
            var toMore = cards.Contains(Focused());
            var glided = scroller.VerticalOffset > 50;
            input.Invoke(window, [ControllerAction.Right]);
            var alongMore = cards.IndexOf(Focused()) == 1;
            Check(toNextAction && toShots && alongShots && toMore && glided && alongMore,
                "Izquierda y derecha recorren cada fila, abajo pasa de las acciones a las capturas y a las ofertas de la tienda, y el detalle se desplaza con el foco: "
                + Flags(toNextAction, toShots, alongShots, toMore, glided, alongMore));
            input.Invoke(window, [ControllerAction.Up]);
            await Task.Delay(300);
            var backToShot = ReferenceEquals(Focused(), shots[1]);
            input.Invoke(window, [ControllerAction.Up]);
            await Task.Delay(500);
            var backToActions = Focused() is Button upAction && actions.Contains(upAction);
            var backAtTop = scroller.VerticalOffset < 5;
            input.Invoke(window, [ControllerAction.Up]);
            var toNavigation = Equals(Focused(), HomeRailField<Dictionary<string, Button>>(window, "_navButtons")["Ofertas"]);
            Check(backToShot && backToActions && backAtTop && toNavigation,
                "Arriba vuelve fila a fila, a la captura que se tenía, la primera pantalla recupera su sitio y desde las acciones se llega a la navegación: "
                + Flags(backToShot, backToActions, backAtTop, toNavigation));

            // The keyboard leaves the screenshots too (they are not buttons): Down to more offers, Up to the actions, Escape back to the list.
            void Press(System.Windows.Input.Key key) => window.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window), Environment.TickCount, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
            shots[1].Focus();
            Press(System.Windows.Input.Key.Down);
            await Task.Delay(300);
            var keyDown = BandItems("more").Contains(Focused());
            shots[1].Focus();
            Press(System.Windows.Input.Key.Up);
            await Task.Delay(300);
            var keyUp = Focused() is Button keyAction && actions.Contains(keyAction);
            shots[0].Focus();
            Press(System.Windows.Input.Key.Escape);
            await Task.Delay(700);
            var keyBack = HomeRailField<object>(window, "_storeRoute").ToString() == "Browse";
            Check(keyDown && keyUp && keyBack, "Con el teclado se baja de las capturas a las ofertas de la tienda, se sube a las acciones y Esc vuelve a la lista: " + Flags(keyDown, keyUp, keyBack));
            // Going to another section and coming back lands on the main screen of the offers, not on the offer that was open.
            open.Invoke(window, [Item("Detail Arena")]);
            await Task.Delay(700);
            var go = typeof(ControllerWindow).GetMethod("Go", HomeRailFlags, null, [typeof(string)], null)!;
            go.Invoke(window, ["Inicio"]);
            await Task.Delay(700);
            go.Invoke(window, ["Ofertas"]);
            await Task.Delay(1500);
            Check(HomeRailField<object>(window, "_storeRoute").ToString() == "Browse" && toolbar.Visibility == Visibility.Visible && actions.Count == 0,
                "Al volver a las ofertas desde otra sección se ve su pantalla principal, no la oferta que estaba abierta");
            open.Invoke(window, [Item("Detail Arena")]);
            await Task.Delay(1200);
            shots = BandItems("screenshots");

            // Accept on a screenshot opens the viewer on its stored file; Back closes it and the focus returns to the thumbnail.
            shots[0].Focus();
            input.Invoke(window, [ControllerAction.Confirm]);
            await Task.Delay(500);
            var viewerOpened = HomeRailField<object?>(window, "_viewerOverlay") is not null;
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(700);
            var viewerClosed = HomeRailField<object?>(window, "_viewerOverlay") is null && ReferenceEquals(Focused(), shots[0]);
            Check(viewerOpened && viewerClosed, "Aceptar una captura abre el visor y Volver lo cierra devolviendo el foco a la miniatura: " + Flags(viewerOpened, viewerClosed));

            // Adding to wishlist: the star fills in, the price line shows the wishlist badge, and the action offers to remove it.
            System.Windows.Shapes.Path WishlistPath() => (System.Windows.Shapes.Path)((Border)Action("store:detail:track").Content).Child;
            var initialFill = WishlistPath().Fill;
            var addWishlistName = AutomationPropertiesName(Action("store:detail:track"));
            var wishlistBadge = LocalizationService.TranslateKey("OfferWishlistTitle");
            bool WishlistHasFocus() => System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "store:detail:track" } focusedWish && actions.Contains(focusedWish);
            Action("store:detail:track").Focus();
            await Task.Delay(100);
            Action("store:detail:track").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<ControllerStoreItem?>(window, "_storeSelectedItem")?.IsTracked == true), TimeSpan.FromSeconds(10));
            // the detail is drawn again once the catalog has been read again; the focus stays on the action
            await Task.Delay(1500);
            var nowWishlisted = initialFill is null && WishlistPath().Fill is not null
                && AutomationPropertiesName(Action("store:detail:track")) == LocalizationService.TranslateKey("OfferWishlistRemove")
                && ControllerDescendants(content).OfType<TextBlock>().Any(text => text.Text == wishlistBadge);
            var wishlistFocus = WishlistHasFocus();
            var wishlistTranslated = LocalizationService.CurrentCode != "en-US" || wishlistBadge == "Wishlist";
            Check(nowWishlisted && wishlistFocus && wishlistTranslated,
                "Añadir a la lista de deseados rellena la estrella, muestra la insignia (traducida), cambia la acción a quitar y mantiene el foco: "
                + Flags(nowWishlisted, wishlistFocus, wishlistTranslated));
            Action("store:detail:track").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<ControllerStoreItem?>(window, "_storeSelectedItem")?.IsTracked == false), TimeSpan.FromSeconds(10));
            await Task.Delay(1500);
            Check(WishlistPath().Fill is null && AutomationPropertiesName(Action("store:detail:track")) == addWishlistName && WishlistHasFocus(),
                "Quitar de la lista de deseados vacía la estrella, restaura el texto y mantiene el foco en la acción");

            // The trailer takes the place of the art, between the art and the shading, fades into the dark at its foot with the same mask
            // as the art, and fades in once it shows a picture.
            var trailer = new Border { Background = Brushes.DarkSlateBlue };
            typeof(ControllerWindow).GetMethod("AttachTrailerBackground", HomeRailFlags)!.Invoke(window, [trailer]);
            var trailerAt = surface.Children.IndexOf(trailer);
            var placed = trailerAt > surface.Children.IndexOf(backdrop) && surface.Children.Cast<UIElement>().Skip(trailerAt + 1).OfType<Border>().Count() >= 2;
            var masked = trailer.OpacityMask is not null && ReferenceEquals(trailer.OpacityMask, backdrop.OpacityMask);
            var fadesIn = true;
            if (trailer.Opacity == 0)
            {
                typeof(ControllerWindow).GetMethod("HomeTrailerPreviewVisibilityChanged", HomeRailFlags)!.Invoke(window, [true]);
                await Task.Delay(100);
                fadesIn = trailer.HasAnimatedProperties;
            }
            typeof(ControllerWindow).GetMethod("DetachTrailerBackground", HomeRailFlags)!.Invoke(window, [trailer]);
            var gone = !surface.Children.Contains(trailer);
            Check(placed && masked && fadesIn && gone,
                "El tráiler se pone sobre el arte y bajo el oscurecido, se difumina por abajo como el arte, aparece con un fundido y al terminar sale del fondo: "
                + Flags(placed, masked, fadesIn, gone));

            // With the pictures turned off in the Media settings Steam is not asked for screenshots, and the stored ones show without it.
            await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Images, MediaContentPolicy.Disabled, vm.MediaJobs);
            // (the screenshots that the loading left on disk for this app are taken away, so that only the policy decides)
            Directory.Delete(Path.Combine(library.Root, "Cache", "OfferScreenshots", "1808501"), recursive: true);
            var requestsBefore = steamRequests.Count;
            open.Invoke(window, [Item("Detail Legends")]);
            await Task.Delay(1500);
            var policyHolds = steamRequests.Count == requestsBefore && BandItems("screenshots").Count == 0;
            await vm.MediaPolicy.ResetAsync(vm.MediaJobs);
            open.Invoke(window, [Item("Detail Arena")]);
            await Task.Delay(1200);
            var storedShown = BandItems("screenshots").Count == 3 && steamRequests.Count == requestsBefore;
            Check(policyHolds && storedShown,
                "Con las imágenes desactivadas en Medios no se piden capturas a Steam, y las guardadas se muestran sin acceder a la red: " + Flags(policyHolds, storedShown));

            // An offer of another store shows the screenshots of the Steam game that has its name; without that game there is no band.
            open.Invoke(window, [Item("Detail Quest")]);
            await WaitUntilAsync(() => Task.FromResult(BandItems("screenshots").Count == 3), TimeSpan.FromSeconds(10));
            var otherStoreShots = BandItems("screenshots").Count == 3 && Directory.Exists(Path.Combine(library.Root, "Cache", "OfferScreenshots", "777"));
            open.Invoke(window, [Item("Unknown Thing")]);
            await Task.Delay(1500);
            var noGameNoBand = BandItems("screenshots").Count == 0;
            open.Invoke(window, [Item("Detail Arena")]);
            await Task.Delay(1200);
            Check(otherStoreShots && noGameNoBand,
                "Una oferta de otra tienda muestra las capturas del juego de Steam que tiene su nombre, y sin ese juego no hay banda: " + Flags(otherStoreShots, noGameNoBand));

            // Another offer of the row opens its own detail; Back returns to the list with everything as it was.
            var moreCards = BandItems("more");
            var chosenKey = (string)moreCards[0].Tag!;
            moreCards[0].Focus();
            input.Invoke(window, [ControllerAction.Confirm]);
            await Task.Delay(700);
            var opensItsOwn = HomeRailField<ControllerStoreItem?>(window, "_storeSelectedItem")?.OfferKey == chosenKey && chosenKey != Item("Detail Arena").OfferKey;
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(700);
            window.UpdateLayout();
            var listRestored = HomeRailField<object>(window, "_storeRoute").ToString() == "Browse" && toolbar.Visibility == Visibility.Visible
                && preview.Visibility == Visibility.Visible && HasNotice() && backdrop.Stretch == Stretch.Uniform && backdrop.OpacityMask is not null
                && HomeRailField<List<Button>>(window, "_storeDetailActions").Count == 0;
            Check(opensItsOwn && listRestored,
                "Aceptar una oferta de la fila abre su detalle y Volver deja la lista como estaba, con sus pestañas, su vista previa y su aviso: " + Flags(opensItsOwn, listRestored));
        }
        finally { window.Close(); }
    }

    private static string AutomationPropertiesName(DependencyObject element) => System.Windows.Automation.AutomationProperties.GetName(element) ?? "";

    private static int RunConsoleWishlistChecks()
    {
        Application? app = null;
        try
        {
            _checks = 0;
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            var task = CheckConsoleWishlistAsync();
            while (!task.IsCompleted)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background, new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console Wishlist checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckConsoleWishlistAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync(LocalizationService.PreferenceKey, "es-ES");
        LocalizationService.SetLanguage("es-ES");

        var artDir = Path.Combine(library.Root, "Art");
        Directory.CreateDirectory(artDir);
        string MakeCover(string file, Color a, Color b)
        {
            var path = Path.Combine(artDir, file);
            var dv = new DrawingVisual();
            using (var ctx = dv.RenderOpen())
                ctx.DrawRectangle(new LinearGradientBrush(a, b, 35), null, new Rect(0, 0, 460, 215));
            var rtb = new RenderTargetBitmap(460, 215, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(path);
            enc.Save(fs);
            return path;
        }

        var c1 = MakeCover("cyberpunk.png", Color.FromRgb(235, 195, 36), Color.FromRgb(30, 35, 62));
        var c2 = MakeCover("rdr2.png", Color.FromRgb(185, 32, 32), Color.FromRgb(25, 14, 14));
        var c3 = MakeCover("hades2.png", Color.FromRgb(35, 165, 128), Color.FromRgb(20, 24, 50));
        var c4 = MakeCover("bg3.png", Color.FromRgb(126, 72, 168), Color.FromRgb(22, 18, 34));

        var now = DateTimeOffset.UtcNow;
        var o1 = new GameOffer("SteamStore", "app:1091500", "Cyberpunk 2077", GameOfferKind.Discount, OfferProductKind.Game,
            "Steam", "ES", new OfferMoney(2399, "EUR", 2), new OfferMoney(5999, "EUR", 2), 60,
            "https://store.steampowered.com/app/1091500/", c1, null, null, null, null, "Fixture", null, now,
            ReleaseDate: new DateTimeOffset(2020, 12, 10, 0, 0, 0, TimeSpan.Zero), StoreProductType: "app", StoreProductId: "1091500", HeroImageUrl: c1, CoverImageUrl: c1);
        var o2 = new GameOffer("SteamStore", "app:1174180", "Red Dead Redemption 2", GameOfferKind.Discount, OfferProductKind.Game,
            "Steam", "ES", new OfferMoney(1979, "EUR", 2), new OfferMoney(5999, "EUR", 2), 67,
            "https://store.steampowered.com/app/1174180/", c2, null, null, null, null, "Fixture", null, now,
            ReleaseDate: new DateTimeOffset(2019, 12, 5, 0, 0, 0, TimeSpan.Zero), StoreProductType: "app", StoreProductId: "1174180", HeroImageUrl: c2, CoverImageUrl: c2);
        var o3 = new GameOffer("EpicStore", "hades-2", "Hades II", GameOfferKind.Discount, OfferProductKind.Game,
            "Epic Games Store", "ES", new OfferMoney(2399, "EUR", 2), new OfferMoney(2999, "EUR", 2), 20,
            "https://store.epicgames.com/p/hades-ii", c3, null, null, null, null, "Fixture", null, now,
            ReleaseDate: new DateTimeOffset(2025, 9, 25, 0, 0, 0, TimeSpan.Zero), HeroImageUrl: c3, CoverImageUrl: c3);
        var o4 = new GameOffer("GogStore", "bg3", "Baldur's Gate 3", GameOfferKind.Discount, OfferProductKind.Game,
            "GOG", "ES", new OfferMoney(4799, "EUR", 2), new OfferMoney(5999, "EUR", 2), 20,
            "https://www.gog.com/en/game/baldurs_gate_iii", c4, null, null, null, null, "Fixture", null, now,
            ReleaseDate: new DateTimeOffset(2023, 8, 3, 0, 0, 0, TimeSpan.Zero), HeroImageUrl: c4, CoverImageUrl: c4);

        using var http = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var api = new SteamWebApiClient(http);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, api),
            new SteamCredentialStore(library.Store), library.DatabasePath) { DeferAchievementPreparation = true };
        await vm.LoadAsync();
        vm.ApplyOffersFeed(new OfferFeedSnapshot([o1, o2, o3, o4], now, true, "Fixture"));
        await vm.SetOfferTrackingAsync(o1, true);
        await vm.SetOfferTrackingAsync(o2, true);
        await vm.SetOfferTrackingAsync(o3, true);

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000, Width = 1920, Height = 1080 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeRailFlags)!
                .Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null), TimeSpan.FromSeconds(30));
            window.Width = 1920; window.Height = 1080;
            await Task.Delay(500);

            typeof(ControllerWindow).GetMethod("Go", HomeRailFlags, null, [typeof(string)], null)!.Invoke(window, ["Ofertas"]);
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_storeSnapshot") is not null), TimeSpan.FromSeconds(30));
            await Task.Delay(700);
            var wishlistBtn = ControllerDescendants(window).OfType<Button>()
                .FirstOrDefault(button => Equals(button.Tag, "store:tool:Deseados"));
            Check(wishlistBtn is not null && wishlistBtn.IsVisible, "El botón de Lista de deseados aparece arriba a la derecha en Ofertas de Consola");
            wishlistBtn!.Focus();
            await Task.Delay(700);
            SaveTileShot(window, "console-offers-wishlist-button");

            typeof(ControllerWindow).GetMethod("OpenControllerStoreWishlist", HomeRailFlags)!.Invoke(window, null);
            await Task.Delay(700);
            Check(HomeRailField<object>(window, "_storeRoute").ToString() == "Wishlist", "Al pulsar Lista de deseados se abre la ruta dedicada Wishlist");
            var openButtons = ControllerDescendants(window).OfType<Button>()
                .Where(button => (button.Tag as string)?.StartsWith("store:wishlist:open:", StringComparison.Ordinal) == true).ToList();
            Check(openButtons.Count == 3, $"La pantalla de Lista de deseados muestra los 3 juegos guardados (encontrados: {openButtons.Count})");
            openButtons[0].Focus();
            await Task.Delay(700);
            SaveTileShot(window, "console-offers-wishlist-screen");

            var sortBtn = ControllerDescendants(window).OfType<Button>()
                .FirstOrDefault(button => Equals(button.Tag, "store:wishlist:sort"));
            Check(sortBtn is not null, "Existe el selector de ordenación adaptado a mando");
            sortBtn!.Focus();
            sortBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(700);
            SaveTileShot(window, "console-offers-wishlist-sort");

            var input = typeof(ControllerWindow).GetMethod("Input", HomeRailFlags)!;
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(250);
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(400);
            Check(HomeRailField<object>(window, "_storeRoute").ToString() == "Browse", "Pulsar Atrás desde Lista de deseados vuelve a Ofertas");
        }
        finally { window.Close(); }
    }
}
