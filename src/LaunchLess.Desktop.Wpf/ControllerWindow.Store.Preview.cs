using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private string? _storeBackdropOfferKey;

    private void UpdateControllerStorePreview(ControllerStoreItem? item)
    {
        _storePreviewItem = item;
        RenderControllerStorePreviewInfo(item);
        var key = ControllerStoreBackdropKey(item);
        if (string.Equals(key, _storeBackdropOfferKey, StringComparison.OrdinalIgnoreCase)) return;

        _storePreviewDelay.Stop();
        var generation = ++_storePreviewGeneration;
        _storeBackdropOfferKey = key;
        if (item is null)
        {
            ClearControllerStoreBackdrop(generation);
            return;
        }
        FadeStoreBackdrop(_storeBackdropA, 0);
        FadeStoreBackdrop(_storeBackdropB, 0);
        _storePreviewDelay.Start();
    }

    private void RenderControllerStorePreviewInfo(ControllerStoreItem? item)
    {
        _storePreviewInfo.Children.Clear();
        if (item is null)
        {
            _storePreviewInfo.Children.Add(PreviewText("Explora las ofertas disponibles", 30, FontWeights.SemiBold));
            return;
        }

        var compact = _storePreviewInfo.MaxHeight < 170;
        var storeLine = new StackPanel { Orientation = Orientation.Horizontal };
        if (CreateOfferStoreLogo(item.Offer.Store, 21) is { } logo) storeLine.Children.Add(logo);
        storeLine.Children.Add(PreviewText(OfferStoreName(item.Offer.Store), 15, FontWeights.SemiBold, muted: true));
        storeLine.Margin = new Thickness(0, 0, 0, 5);
        _storePreviewInfo.Children.Add(storeLine);

        // the logo of the game takes the place of the title text when Steam has one
        var logoHeight = compact ? 38 : Math.Clamp(Height * .085, 56, 92);
        _storePreviewInfo.Children.Add(CreateStoreOfferTitle(item.Offer, logoHeight,
            compact ? 28 : Math.Clamp(42 * LibraryTextScale, 32, 48), _storePreviewInfo.MaxWidth, wrapText: !compact));

        if (StoreOfferFactsLine(item.Offer) is { } factsLine && !compact)
        {
            var factLine = PreviewText(factsLine, 16, FontWeights.Normal, muted: true);
            factLine.Margin = new Thickness(0, 6, 0, 0);
            _storePreviewInfo.Children.Add(factLine);
        }

        _storePreviewInfo.Children.Add(CreateStorePriceLine(item, compact));

        if (StoreOfferNotesLine(item.Offer) is { } notesLine && !compact)
        {
            var note = PreviewText(notesLine, 15, FontWeights.Normal, muted: true);
            note.Margin = new Thickness(0, 2, 0, 0);
            note.TextWrapping = TextWrapping.Wrap;
            note.MaxHeight = 42;
            _storePreviewInfo.Children.Add(note);
        }

        if (!compact && !string.IsNullOrWhiteSpace(item.Offer.Description))
        {
            var description = PreviewText(CleanStoreDescription(item.Offer.Description), 17, FontWeights.Normal);
            description.Margin = new Thickness(0, 9, 0, 0);
            description.TextWrapping = TextWrapping.Wrap;
            description.TextTrimming = TextTrimming.WordEllipsis;
            description.MaxHeight = 66 * LibraryTextScale;
            _storePreviewInfo.Children.Add(description);
        }
    }

    // Release date and kind of product, when the offer says them.
    private static string? StoreOfferFactsLine(GameOffer offer)
    {
        var facts = new List<string>();
        if (offer.ReleaseDate is { } released)
            facts.Add(released.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture));
        if (offer.ProductKindLabel is { Length: > 0 } productKind) facts.Add(productKind);
        return facts.Count == 0 ? null : string.Join("  ·  ", facts);
    }

    // When the offer ends (or starts) and the conditions it comes with.
    private static string? StoreOfferNotesLine(GameOffer offer)
    {
        var notes = new List<string>();
        if (offer.EndsAtUtc is { } expiry)
            notes.Add(LocalizationService.Translate("Termina ") + expiry.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture));
        else if (offer.GetPromotionState(DateTimeOffset.UtcNow) == OfferPromotionState.Upcoming && offer.StartsAtUtc is { } starts)
            notes.Add(LocalizationService.Translate("Disponible ") + starts.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture));
        if (!string.IsNullOrWhiteSpace(offer.Conditions)) notes.Add(CleanStoreDescription(offer.Conditions));
        return notes.Count == 0 ? null : string.Join("  ·  ", notes);
    }

    // The discount, the old and the current price, and whether the game is in the library or followed. The detail of an offer
    // reads the current price first, then the discount and the old price, and adds the mark of controller support.
    private WrapPanel CreateStorePriceLine(ControllerStoreItem item, bool compact, bool detail = false)
    {
        var priceLine = new WrapPanel { Margin = new Thickness(0, compact ? 7 : 11, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var promotion = StoreBadge(StoreDiscountText(item.Offer));
        promotion.Margin = new Thickness(0, 0, 10, 5);
        TextBlock? oldPrice = null;
        if (item.Offer.OriginalPrice is { } original)
        {
            oldPrice = PreviewText(original.ToDisplayString(), 18, FontWeights.Normal, muted: true);
            oldPrice.TextDecorations = TextDecorations.Strikethrough;
            oldPrice.VerticalAlignment = VerticalAlignment.Center;
            oldPrice.Margin = new Thickness(0, 0, 10, 5);
        }
        var currentPrice = PreviewText(item.Offer.CardPriceLabel, compact ? 24 : 28, FontWeights.SemiBold);
        currentPrice.VerticalAlignment = VerticalAlignment.Center;
        currentPrice.Margin = new Thickness(0, 0, 10, 5);
        foreach (var element in detail ? new UIElement?[] { currentPrice, promotion, oldPrice } : [promotion, oldPrice, currentPrice])
            if (element is not null) priceLine.Children.Add(element);
        if (item.Offer.IsAtOrBelowHistoricalLow)
        {
            var historicalLowBadge = StoreBadge(LocalizationService.TranslateKey("OfferHistoricalLowBadge"));
            historicalLowBadge.VerticalAlignment = VerticalAlignment.Center;
            historicalLowBadge.Margin = new Thickness(0, 0, 10, 5);
            priceLine.Children.Add(historicalLowBadge);
        }
        if (item.OwnedGameId.HasValue)
        {
            var owned = StoreBadge(LocalizationService.Translate("En tu biblioteca"), subdued: true);
            owned.VerticalAlignment = VerticalAlignment.Center;
            owned.Margin = new Thickness(2, 0, 0, 5);
            priceLine.Children.Add(owned);
        }
        if (detail && CreateStoreControllerBadge(item) is { } controller)
        {
            controller.VerticalAlignment = VerticalAlignment.Center;
            controller.Margin = new Thickness(item.OwnedGameId.HasValue ? 7 : 2, 0, 0, 5);
            priceLine.Children.Add(controller);
        }
        if (item.IsTracked)
        {
            var tracked = StoreBadge(LocalizationService.TranslateKey("OfferWishlistTitle"), subdued: true);
            tracked.VerticalAlignment = VerticalAlignment.Center;
            tracked.Margin = new Thickness(7, 0, 0, 5);
            priceLine.Children.Add(tracked);
        }
        return priceLine;
    }

    // "Controller compatible" for a game with full or partial support; what the support is, and the evidence for it, is its tooltip.
    // A game without confirmed support has no mark, as on its card.
    private Border? CreateStoreControllerBadge(ControllerStoreItem item)
    {
        if (item.ControllerSupport is not (ControllerSupport.Full or ControllerSupport.Partial)) return null;
        var badge = StoreBadge(LocalizationService.Translate("Compatible con mando"), subdued: true);
        var support = LocalizationService.Translate(item.ControllerSupport == ControllerSupport.Full
            ? "Compatible con mando · soporte completo verificado" : "Compatible con mando · soporte parcial verificado");
        var details = string.IsNullOrWhiteSpace(item.SupportEvidence) ? support : support + Environment.NewLine + item.SupportEvidence;
        ToolTipService.SetToolTip(badge, details);
        AutomationProperties.SetHelpText(badge, details);
        return badge;
    }

    private static string OfferStoreName(string store) => store.Trim().ToLowerInvariant() switch
    {
        "gog.com" or "gog" => "GOG",
        "epic" or "epic games" or "epic games store" => "Epic",
        "steam" => "Steam",
        "humble" or "humble bundle" => "Humble",
        "green man gaming" or "gmg" => "Green Man Gaming",
        "xbox" or "microsoft store" => "Xbox",
        "playstation" or "playstation store" => "PlayStation",
        _ => store.Trim()
    };

    private static FrameworkElement? CreateOfferStoreLogo(string store, double size)
    {
        var name = OfferStoreName(store);
        var asset = name switch
        {
            "Steam" => "steam", "GOG" => "gogdotcom", "Epic" => "epicgames",
            "Humble" => "humblebundle", "Green Man Gaming" => "greenmangaming", _ => null
        };
        if (asset is null) return null;
        if (HomeStoreLogoGeometryConverter.Convert(asset, typeof(Geometry), null!,
            System.Globalization.CultureInfo.InvariantCulture) is not Geometry geometry) return null;
        var path = new System.Windows.Shapes.Path { Data = geometry, Stretch = Stretch.Uniform };
        path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextBrush");
        return new Viewbox { Width = size, Height = size, Child = path,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
    }

    private TextBlock PreviewText(string value, double size, FontWeight weight, bool muted = false)
    {
        var text = new TextBlock
        {
            Text = value,
            FontSize = size,
            FontWeight = weight,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, muted ? "MutedBrush" : "TextBrush");
        return text;
    }

    private Border StoreBadge(string value, bool subdued = false)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        badge.SetResourceReference(Border.BackgroundProperty, subdued ? "RaisedBrush" : "OfferDiscountBrush");
        var label = new TextBlock
        {
            Text = value,
            FontSize = Math.Clamp(15 * LibraryTextScale, 12, 17),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, subdued ? "TextBrush" : "AccentTextBrush");
        badge.Child = label;
        AutomationProperties.SetName(badge, value);
        return badge;
    }

    private void ShowControllerStoreBackdrop(long generation)
    {
        if (_closed || generation != _storePreviewGeneration || _storePreviewItem is null) return;
        var snapshot = _storeSnapshot;
        if (snapshot is null)
        {
            ClearControllerStoreBackdrop(generation);
            return;
        }

        var target = _storeBackdropFront ? _storeBackdropB : _storeBackdropA;
        var previous = _storeBackdropFront ? _storeBackdropA : _storeBackdropB;
        DetachStoreBackdropHandlers(target);
        target.Tag = generation;
        var sources = ControllerStoreBackdropSources(_storePreviewItem);
        var previewItem = _storePreviewItem;
        var steamFallbackRequested = false;

        EventHandler loaded = (_, _) =>
        {
            if (target.Tag is not long current || current != generation || generation != _storePreviewGeneration || !target.HasLoadedImage) return;
            DetachStoreBackdropHandlers(target);
            _storeBackdropFront = target == _storeBackdropA;
            FadeStoreBackdrop(target, 1);
            FadeStoreBackdrop(previous, 0);
        };
        EventHandler exhausted = null!;
        exhausted = (_, _) =>
        {
            if (target.Tag is not long current || current != generation || generation != _storePreviewGeneration) return;
            DetachStoreBackdropHandlers(target);
            target.Source = null;
            FadeStoreBackdrop(target, 0);
            if (!steamFallbackRequested)
            {
                steamFallbackRequested = true;
                _ = LoadSteamBackdropAsync();
            }
        };
        _storeImageLoadedHandlers[target] = loaded;
        _storeImageExhaustedHandlers[target] = exhausted;
        target.ImageLoaded += loaded;
        target.SourcesExhausted += exhausted;

        target.Sources = sources;

        async Task LoadSteamBackdropAsync()
        {
            try
            {
                var offer = previewItem.Offer;
                var confirmedAppId = offer.SteamAppId ?? _storePopularity.Find(offer)?.SteamAppId;
                var appId = await _storeArtworkSearch.FindSteamAppIdAsync(offer.Title, confirmedAppId, _storeLifetime.Token);
                if (appId is null || _closed || _storeLifetime.IsCancellationRequested
                    || generation != _storePreviewGeneration || target.Tag is not long current || current != generation) return;
                var hero = GameArtworkResolver.ForSteamApp(appId, "library_hero.jpg");
                if (string.IsNullOrWhiteSpace(hero)) return;
                // Reattach for the fallback image; the same generation checks keep
                // a late search from replacing the newly focused offer's backdrop.
                _storeImageLoadedHandlers[target] = loaded;
                _storeImageExhaustedHandlers[target] = exhausted;
                target.ImageLoaded += loaded;
                target.SourcesExhausted += exhausted;
                target.Sources = new[] { hero };
            }
            catch (OperationCanceledException) when (_storeLifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is System.Net.Http.HttpRequestException or IOException
                or InvalidOperationException or UnauthorizedAccessException) { }
        }
    }

    private string? ControllerStoreBackdropKey(ControllerStoreItem? item) => item is null
        ? null
        : item.OfferKey + "\u001f" + string.Join("\u001f", ControllerStoreBackdropSources(item));

    private IReadOnlyList<string> ControllerStoreBackdropSources(ControllerStoreItem item)
    {
        var sources = new List<string>();
        if (_storeSnapshot is not null && ResolveStoreBannerArtwork(_storeSnapshot, item).WideImage is { } wideImage)
            sources.Add(wideImage);
        foreach (var source in OfferArtworkResolver.GetHeroSources(item.Offer,
            _storePopularity.Find(item.Offer)?.SteamAppId))
            if (!sources.Contains(source, StringComparer.OrdinalIgnoreCase)) sources.Add(source);
        return sources;
    }

    private void ClearControllerStoreBackdrop(long generation)
    {
        foreach (var image in new[] { _storeBackdropA, _storeBackdropB })
        {
            DetachStoreBackdropHandlers(image);
            image.Tag = generation;
            image.Sources = Array.Empty<string>();
            FadeStoreBackdrop(image, 0);
        }
        _storeBackdropOfferKey = null;
    }

    private void SuspendControllerStorePreview()
    {
        // coming back to the offers lands on their main screen, not on the offer that was open
        _storeRoute = ControllerStoreRoute.Browse;
        _storeSelectedItem = null;
        StopStoreOfferTrailer();
        _storeBackgroundSurface.Visibility = Visibility.Collapsed;
        _storePreviewDelay.Stop();
        var generation = ++_storePreviewGeneration;
        foreach (var image in new[] { _storeBackdropA, _storeBackdropB })
        {
            DetachStoreBackdropHandlers(image);
            image.Tag = generation;
            image.Sources = Array.Empty<string>();
            FadeStoreBackdrop(image, 0);
        }
        _storeBackdropOfferKey = null;
    }

    // The fade of the art into the dark at its foot; the trailer that replaces the art in the detail of an offer has the same one.
    private Brush? _storeBackdropMask;

    private void DetachStoreBackdropHandlers(OfferArtworkImage image)
    {
        if (_storeImageLoadedHandlers.Remove(image, out var loaded)) image.ImageLoaded -= loaded;
        if (_storeImageExhaustedHandlers.Remove(image, out var exhausted)) image.SourcesExhausted -= exhausted;
    }

    private void FadeStoreBackdrop(Image image, double opacity)
    {
        if (_accessibilitySettings.AnimateBackground)
            image.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        else
        {
            image.BeginAnimation(UIElement.OpacityProperty, null);
            image.Opacity = opacity;
        }
    }

    private OfferArtworkImage StoreOfferWideImage(IReadOnlyList<string> sources, int width)
    {
        var image = new OfferArtworkImage
        {
            SourceConverter = _images,
            DecodePixelWidth = Math.Clamp(width, 480, 1600),
            Stretch = Stretch.UniformToFill,
            ExpectedOrientation = OfferArtworkOrientation.Landscape,
            AllowUpscaling = true,
            MinimumSourcePixelWidth = 320,
            MinimumSourcePixelHeight = 120,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        image.Sources = sources;
        return image;
    }
}
