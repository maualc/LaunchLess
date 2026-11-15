using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Offers;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop;

// The title of an offer: its text, and over it the logo of the game when Steam has one. The logo is looked for whichever store the
// offer is from: a Steam offer names its app, and for any other store the Steam game that has exactly the same name is used. The
// logos are kept on disk, so the offers show them at once on the next visit, and the first offers have theirs ready before the
// section opens (see ControllerWindow.StorePreload.cs).
public sealed partial class ControllerWindow
{
    private const int StoreTitleLogoDelayMilliseconds = 220;

    private SteamOfferLogos _storeLogos = null!;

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

    // The logo of an app that is already on disk: the file of the Steam client, or the one Console kept.
    private string? StoredStoreLogoPath(string appId) =>
        uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var app)
            ? GameArtworkResolver.SteamLibraryLogo(appId) ?? _storeLogos.GetCached(app)
            : null;

    // That logo decoded and trimmed, ready to show; null when it is not on disk (or has not been prepared yet during the entry).
    private ImageSource? CachedStoreTitleLogo(string appId)
    {
        if (StoredStoreLogoPath(appId) is not { } path
            || ResolveArtwork(path, 700) is not BitmapSource { PixelWidth: > 1, PixelHeight: > 1 } image) return null;
        var prepared = PrepareHomeLogo(path, image);
        RememberStoreTitleLogo(appId, prepared);
        return prepared;
    }

    private void RememberStoreTitleLogo(string appId, ImageSource? logo)
    {
        // a bounded set, like the one of the logos of Home
        if (!_storeTitleLogos.ContainsKey(appId) && _storeTitleLogos.Count >= 96) _storeTitleLogos.Remove(_storeTitleLogos.Keys.First());
        _storeTitleLogos[appId] = logo;
    }

    // The slot of the title: as tall as the logo, with the title text at its foot until the logo is there. A logo already found or
    // on disk is shown at once; otherwise it is looked for after a short wait, so that moving along a row does not search for every
    // offer the focus passes over.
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
        var known = KnownStoreOfferSteamApp(offer);
        if (known is not null && _storeTitleLogos.TryGetValue(known, out var found))
        {
            if (found is not null) Show(found, animate: false);
        }
        else if (known is not null && CachedStoreTitleLogo(known) is { } stored) Show(stored, animate: false);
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
                var (loaded, final) = await LoadStoreTitleLogoAsync(app, token);
                logo = loaded;
                if (final) RememberStoreTitleLogo(app, logo);
            }
            if (logo is not null && !_closed && slot.IsVisible) show(logo, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or UriFormatException) { }
    }

    // The logo of a Steam app, trimmed of its transparent margins: the one on disk, or the one Steam's server gives when the Media
    // settings allow it (it is then kept on disk). Final is false when the answer could be different later (not allowed now, or
    // Steam could not be asked).
    private async Task<(ImageSource? Logo, bool Final)> LoadStoreTitleLogoAsync(string appId, CancellationToken token)
    {
        if (CachedStoreTitleLogo(appId) is { } stored) return (stored, true);
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var app)) return (null, true);
        var images = (await _vm.MediaPolicy.LoadAsync(token)).Images;
        if (images.NetworkMode != MediaNetworkMode.OnSelection || !images.AllowPersistentDownloads) return (null, false);
        var path = await _storeLogos.LoadAsync(app, token);
        if (path is null) return (null, _storeLogos.IsKnownMissing(app));
        return CachedStoreTitleLogo(appId) is { } logo ? (logo, true) : (null, false);
    }
}
