using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop;

// The title of an offer: its text, and over it the logo of the game when Steam has one. The logo is looked for whichever store the
// offer is from: a Steam offer names its app, and for any other store the Steam game that has exactly the same name is used.
public sealed partial class ControllerWindow
{
    private const int StoreTitleLogoDelayMilliseconds = 220;
    private const int StoreTitleLogoTimeoutSeconds = 15;

    // The logos found, by Steam app; null is a game known to have none. Kept for the session.
    private readonly Dictionary<string, ImageSource?> _storeTitleLogos = new(StringComparer.Ordinal);

    // The Steam app an offer names or the popularity catalog knows, without asking anyone.
    private string? KnownStoreOfferSteamApp(GameOffer offer) =>
        offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)
        && string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
        && uint.TryParse(offer.StoreProductId, out _)
            ? offer.StoreProductId
            : _storePopularity.Find(offer)?.SteamAppId;

    // The Steam app behind an offer: the known one, or the Steam game that has exactly the same name (searched once per title).
    private Task<string?> FindStoreOfferSteamAppAsync(GameOffer offer, CancellationToken cancellationToken) =>
        _storeArtworkSearch.FindSteamAppIdAsync(offer.Title, KnownStoreOfferSteamApp(offer), cancellationToken);

    // The slot of the title: as tall as the logo, with the title text at its foot until the logo is there. A logo already found
    // is shown at once; otherwise it is looked for after a short wait, so that moving along a row does not search for every offer
    // the focus passes over.
    private Grid CreateStoreOfferTitle(GameOffer offer, double logoHeight, double textSize, double maxWidth, bool wrapText)
    {
        var slot = new Grid
        {
            Height = logoHeight + 6, MaxWidth = maxWidth, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var text = PreviewText(offer.Title, textSize, FontWeights.SemiBold);
        text.VerticalAlignment = VerticalAlignment.Bottom;
        text.TextWrapping = wrapText ? TextWrapping.Wrap : TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.WordEllipsis;
        text.MaxHeight = slot.Height;
        slot.Children.Add(text);
        var logo = new Image
        {
            Stretch = Stretch.Uniform, Height = logoHeight, MaxWidth = maxWidth, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed, IsHitTestVisible = false
        };
        slot.Children.Add(logo);
        AutomationProperties.SetName(slot, offer.Title);

        void Show(ImageSource source, bool animate)
        {
            logo.Source = source;
            logo.Visibility = Visibility.Visible;
            text.Visibility = Visibility.Collapsed;
            if (animate) AnimateHomeGameLogo(logo);
        }
        if (KnownStoreOfferSteamApp(offer) is { } app && _storeTitleLogos.TryGetValue(app, out var found))
        {
            if (found is not null) Show(found, animate: false);
        }
        else _ = LoadStoreOfferTitleLogoAsync(offer, slot, Show);
        return slot;
    }

    private async Task LoadStoreOfferTitleLogoAsync(GameOffer offer, FrameworkElement slot, Action<ImageSource, bool> show)
    {
        try
        {
            var token = _storeLifetime.Token;
            await Task.Delay(StoreTitleLogoDelayMilliseconds, token);
            if (_closed || !slot.IsVisible) return;
            if (await FindStoreOfferSteamAppAsync(offer, token) is not { } app || _closed) return;
            if (!_storeTitleLogos.TryGetValue(app, out var logo))
            {
                logo = await LoadStoreTitleLogoAsync(app);
                // a bounded set, like the one of the logos of Home
                if (_storeTitleLogos.Count >= 96) _storeTitleLogos.Remove(_storeTitleLogos.Keys.First());
                _storeTitleLogos[app] = logo;
            }
            if (logo is not null && !_closed && slot.IsVisible) show(logo, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or UriFormatException) { }
    }

    // The logo of a Steam app (the one the Steam client keeps, or Steam's own server's), trimmed of its transparent margins. Null
    // when Steam has none for it.
    private async Task<ImageSource?> LoadStoreTitleLogoAsync(string appId)
    {
        var source = GameArtworkResolver.ForSteamApp(appId, "logo.png");
        if (ResolveArtwork(source, 700) is not { } image) return null;
        ImageSource? Prepared() => image is BitmapSource { PixelWidth: > 1, PixelHeight: > 1 } ? PrepareHomeLogo(source!, image) : null;
        if (image is not BitmapImage { IsDownloading: true } downloading) return Prepared();
        var completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        downloading.DownloadCompleted += (_, _) => completion.TrySetResult(Prepared());
        downloading.DownloadFailed += (_, _) => completion.TrySetResult(null);
        try { return await completion.Task.WaitAsync(TimeSpan.FromSeconds(StoreTitleLogoTimeoutSeconds)); }
        catch (TimeoutException) { return null; }
    }
}
