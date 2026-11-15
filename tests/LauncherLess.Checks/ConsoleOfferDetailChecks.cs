using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.Net;
using System.Net.Http;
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

    // A transparent picture with an opaque panel in the middle, standing in for the logo of a game.
    private static BitmapSource DetailLogo()
    {
        const int width = 400, height = 100;
        var pixels = new byte[width * height * 4];
        for (var y = 10; y < height - 10; y++)
            for (var x = 10; x < width - 10; x++)
            {
                var at = (y * width + x) * 4;
                pixels[at] = 255; pixels[at + 1] = 255; pixels[at + 2] = 255; pixels[at + 3] = 255;
            }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    // Which part of a check that joins several conditions failed: one digit for each.
    private static string Flags(params bool[] values) => string.Join("", values.Select(value => value ? "1" : "0"));

    // The offers of Console: the logo of the game in place of the title on the main screen.
    private static async Task CheckConsoleOfferDetailAsync(TemporaryLibrary library, MainViewModel vm)
    {
        vm.ApplyOffersFeed(new OfferFeedSnapshot([
            DetailOffer("arena", "Detail Arena", "Steam", "SteamStore", "https://store.steampowered.com/app/1808500", "app", "1808500"),
            DetailOffer("legends", "Detail Legends", "Steam", "SteamStore", "https://store.steampowered.com/app/1808501", "app", "1808501"),
            DetailOffer("quest", "Detail Quest", "Epic Games Store", "Fixture", "https://store.epicgames.com/en-US/p/detail-quest"),
            DetailOffer("nothing", "Unknown Thing", "Humble", "Fixture", "https://www.humblebundle.com/store/unknown-thing")],
            DateTimeOffset.UtcNow, false, "Fixture"));
        // Steam's search finds a game for every title but one, so no check reaches the network
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var term = Uri.UnescapeDataString(Regex.Match(request.RequestUri!.Query, "term=([^&]*)").Groups[1].Value);
            var rows = term == "Unknown Thing" ? "" :
                $"<a class=\"search_result_row\" href=\"https://store.steampowered.com/app/777/Fixture/\"><span class=\"title\">{term}</span></a>";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"<html><body><div id=\"search_resultsRows\">{rows}</div></body></html>", System.Text.Encoding.UTF8, "text/html"),
                RequestMessage = request
            };
        }));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeRailFlags)!
                .Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..]])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null), TimeSpan.FromSeconds(30));
            await Task.Delay(800);
            typeof(ControllerWindow).GetField("_storeArtworkSearch", HomeRailFlags)!.SetValue(window, new SteamOfferArtworkSearch(library.Root, http));
            var logos = HomeRailField<Dictionary<string, ImageSource?>>(window, "_storeTitleLogos");
            var logo = DetailLogo();
            logos["1808500"] = logo; logos["777"] = logo;
            window.Width = 1920; window.Height = 1080;
            await Task.Delay(500);

            typeof(ControllerWindow).GetMethod("Go", HomeRailFlags, null, [typeof(string)], null)!.Invoke(window, ["Ofertas"]);
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_storeSnapshot") is not null
                && HomeRailField<ControllerStoreItem[]>(window, "_storeItems").Length >= 4), TimeSpan.FromSeconds(30));
            await Task.Delay(600);
            window.UpdateLayout();
            var items = HomeRailField<ControllerStoreItem[]>(window, "_storeItems");
            ControllerStoreItem Item(string title) => items.First(item => item.Offer.Title == title);
            var preview = HomeRailField<StackPanel>(window, "_storePreviewInfo");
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
        }
        finally { window.Close(); }
    }
}
