using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Core.Services.Offers;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Windows-matching Console Offers experience (ControllerWindow.Store.cs / StoreDetail.cs / StoreWishlist.cs):
/// 3 routes (Browse with live hero preview + horizontal editorial shelves, Offer Detail, and Dedicated Wishlist).
/// </summary>
public sealed partial class ConsoleShellWindow
{
    private enum ConsoleOffersRoute { Browse, Detail, Wishlist }

    private ConsoleOffersRoute _offersRoute = ConsoleOffersRoute.Browse;
    private GameOffer? _activeOfferDetail;
    private GameOffer? _hoveredOfferPreview;
    private string _offersWishlistFilter = "all";
    private string _offersWishlistSearch = "";

    private void OpenOfferDetailInConsole(GameOffer offer)
    {
        _activeOfferDetail = offer;
        _offersRoute = ConsoleOffersRoute.Detail;
        if (ActiveSection != ConsoleSection.Offers)
            NavigateToSection((int)ConsoleSection.Offers);
        else
            RenderActiveSection();
    }

    private bool TryHandleOffersBack()
    {
        if (ActiveSection != ConsoleSection.Offers) return false;
        if (_offersRoute != ConsoleOffersRoute.Browse)
        {
            _offersRoute = ConsoleOffersRoute.Browse;
            _activeOfferDetail = null;
            RenderActiveSection();
            return true;
        }
        return false;
    }

    private Control BuildOffersView() => _offersRoute switch
    {
        ConsoleOffersRoute.Detail when _activeOfferDetail is { } offer => BuildConsoleOfferDetailView(offer),
        ConsoleOffersRoute.Wishlist => BuildConsoleOffersWishlistView(),
        _ => BuildConsoleOffersBrowseView()
    };

    private Control BuildConsoleOffersBrowseView()
    {
        // Row 0: Windows-matching Store Tabs + right toolbar (Wishlist pill with count, Sort, Refresh)
        (string Key, string Label)[] storeTabs =
        [
            ("all", "All stores"),
            ("steam", "Steam"),
            ("epic", "Epic Games"),
            ("gog", "GOG"),
            ("xbox", "Xbox"),
            ("humble", "Humble"),
            ("gmg", "GMG"),
            ("playstation", "PlayStation")
        ];

        var tabsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (key, label) in storeTabs)
        {
            var ck = key;
            var active = string.Equals(_offersStoreFilter, key, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = label,
                    FontSize = 17,
                    FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = active ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush
                },
                Background = Brushes.Transparent,
                BorderBrush = active ? ConsoleThemeHelper.AccentBrush : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, active ? 2 : 0),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(12, 8),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.Click += (_, _) =>
            {
                _offersStoreFilter = ck;
                _hoveredOfferPreview = null;
                RenderActiveSection();
            };
            tabsRow.Children.Add(btn);
        }

        var wishlistBtn = new Button
        {
            Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            Height = 44,
            Padding = new Thickness(14, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconStar, 16, ConsoleThemeHelper.AccentBrush, filled: true),
                    new TextBlock { Text = "Wishlist", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center },
                    new Border
                    {
                        Background = ConsoleThemeHelper.AccentBrush,
                        CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(7, 1),
                        Child = new TextBlock { Text = _trackedOffers.Count.ToString(CultureInfo.InvariantCulture), FontSize = 12, FontWeight = FontWeight.Bold, Foreground = ConsoleThemeHelper.AccentTextBrush }
                    }
                }
            }
        };
        wishlistBtn.Click += (_, _) => { _offersRoute = ConsoleOffersRoute.Wishlist; RenderActiveSection(); };

        var refreshBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconRefresh, "Refresh offers", () => _ = RefreshOffersFromConsoleAsync(), size: 44, iconSize: 18);

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(0, 0, 0, 12),
            Children =
            {
                new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = tabsRow },
                new StackPanel
                {
                    [Grid.ColumnProperty] = 1,
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { wishlistBtn, refreshBtn }
                }
            }
        };

        var filtered = _cachedOffers
            .Where(o => string.Equals(_offersStoreFilter, "all", StringComparison.OrdinalIgnoreCase)
                || o.Store.Contains(_offersStoreFilter, StringComparison.OrdinalIgnoreCase)
                || o.Provider.Contains(_offersStoreFilter, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (filtered.Length == 0)
        {
            return new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    toolbar,
                    ConsoleThemeHelper.MakeSectionSurface(new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = _offersRefreshing
                                    ? "Importing offers from Steam, Epic, GOG, Xbox, PlayStation, Humble and GMG…"
                                    : "No cached offers for this store filter yet.",
                                FontSize = 18,
                                Foreground = ConsoleThemeHelper.MutedBrush,
                                TextWrapping = TextWrapping.Wrap
                            },
                            ConsoleThemeHelper.MakeConsoleButton("Refresh offers", () => _ = RefreshOffersFromConsoleAsync(), primary: true, iconData: ConsoleThemeHelper.IconRefresh)
                        }
                    })
                }
            };
        }

        // Row 1: Live Hero Preview Banner (updates dynamically when hovering/selecting any card!)
        var previewOffer = _hoveredOfferPreview is { } hp && filtered.Any(o => o.StableKey == hp.StableKey)
            ? hp
            : filtered.FirstOrDefault(o => o.IsDiscount || o.Kind == GameOfferKind.Giveaway) ?? filtered[0];

        var heroArtImg = new Image { Stretch = Stretch.UniformToFill };
        var heroTitle = new TextBlock { FontSize = 34, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap };
        var heroStore = new TextBlock { FontSize = 15, Foreground = new SolidColorBrush(Color.Parse("#D0D0D8")) };
        var heroDiscountPill = new Border
        {
            Background = ConsoleThemeHelper.DiscountBgBrush,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(9, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        var heroDiscountText = new TextBlock { FontSize = 15, FontWeight = FontWeight.Bold, Foreground = ConsoleThemeHelper.DiscountFgBrush };
        heroDiscountPill.Child = heroDiscountText;
        var heroOrigPrice = new TextBlock { FontSize = 16, Foreground = ConsoleThemeHelper.MutedBrush, TextDecorations = TextDecorations.Strikethrough, VerticalAlignment = VerticalAlignment.Center };
        var heroCurPrice = new TextBlock { FontSize = 26, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
        var heroLowBadge = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.SuccessBrush };
        var heroDesc = new TextBlock { FontSize = 15, Foreground = new SolidColorBrush(Color.Parse("#DCDCE2")), TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
        var heroCurrentRef = previewOffer;

        void ApplyHeroPreview(GameOffer offer)
        {
            heroCurrentRef = offer;
            _hoveredOfferPreview = offer;
            heroTitle.Text = offer.Title;
            heroStore.Text = offer.StoreAndPlatformLabel;
            var disc = offer.ShortKindLabel;
            heroDiscountPill.IsVisible = !string.IsNullOrWhiteSpace(disc);
            heroDiscountText.Text = disc;
            heroOrigPrice.Text = offer.OriginalPriceLabel;
            heroOrigPrice.IsVisible = !string.IsNullOrWhiteSpace(offer.OriginalPriceLabel);
            heroCurPrice.Text = offer.CardPriceLabel;
            heroLowBadge.Text = offer.HistoricalLowContextLabel ?? "";
            heroLowBadge.IsVisible = !string.IsNullOrWhiteSpace(offer.HistoricalLowContextLabel);
            heroDesc.Text = !string.IsNullOrWhiteSpace(offer.Description) ? offer.Description : $"Available on {offer.Store}.";

            var artUrl = offer.HeroImageUrl ?? offer.ImageUrl ?? offer.CoverImageUrl;
            if (!string.IsNullOrWhiteSpace(artUrl))
            {
                if (!AvaloniaArtworkCache.TryGetCachedBitmap([artUrl], AvaloniaArtworkCache.ConsoleHeroDecodeWidth, out _))
                    heroArtImg.Source = null;
                AvaloniaArtworkCache.LoadIntoImage(heroArtImg, [artUrl], AvaloniaArtworkCache.ConsoleHeroDecodeWidth, null, _lifetime.Token);
            }
            else
            {
                AvaloniaArtworkCache.CancelImageLoad(heroArtImg);
                heroArtImg.Source = null;
            }
        }

        ApplyHeroPreview(previewOffer);

        var heroBanner = new Border
        {
            Height = 290,
            CornerRadius = new CornerRadius(0),
            ClipToBounds = true,
            Background = ConsoleThemeHelper.SurfaceBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new Grid
            {
                Children =
                {
                    heroArtImg,
                    new Border
                    {
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(0.9, 0.5, RelativeUnit.Relative),
                            GradientStops =
                            [
                                new GradientStop(Color.FromArgb(245, 10, 10, 12), 0.0),
                                new GradientStop(Color.FromArgb(215, 10, 10, 12), 0.42),
                                new GradientStop(Color.FromArgb(85, 10, 10, 12), 0.72),
                                new GradientStop(Color.FromArgb(20, 10, 10, 12), 1.0)
                            ]
                        }
                    },
                    new StackPanel
                    {
                        MaxWidth = 680,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(28, 18),
                        Spacing = 8,
                        Children =
                        {
                            heroStore,
                            heroTitle,
                            new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Spacing = 10,
                                VerticalAlignment = VerticalAlignment.Center,
                                Children = { heroDiscountPill, heroOrigPrice, heroCurPrice }
                            },
                            heroLowBadge,
                            heroDesc,
                            new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Spacing = 10,
                                Margin = new Thickness(0, 6, 0, 0),
                                Children =
                                {
                                    ConsoleThemeHelper.MakeConsoleButton("View offer", () => OpenOfferDetailInConsole(heroCurrentRef), primary: true, minHeight: 42, fontSize: 15),
                                    ConsoleThemeHelper.MakeConsoleButton("Wishlist", () => _ = ToggleConsoleOfferWishlistAsync(heroCurrentRef), iconData: ConsoleThemeHelper.IconStar, minHeight: 42, fontSize: 15)
                                }
                            }
                        }
                    }
                }
            }
        };
        heroBanner.PointerPressed += (_, _) => OpenOfferDetailInConsole(heroCurrentRef);

        // Row 2: Horizontal Editorial Shelves (matching Windows ControllerWindow.Store.cs!)
        var shelvesStack = new StackPanel { Spacing = 22, Margin = new Thickness(0, 4, 8, 28) };
        shelvesStack.Children.Add(heroBanner);

        // Pre-index owned titles & wishlisted keys once (O(1) per card instead of O(N) scan x 170+ cards).
        var ownedTitles = new HashSet<string>(_games.Select(g => g.Title), StringComparer.OrdinalIgnoreCase);
        var wishlistedKeys = new HashSet<string>(
            _trackedOffers.Select(t => $"{t.Provider}|{t.ProductId}"),
            StringComparer.OrdinalIgnoreCase);

        void AddOfferShelf(string title, IEnumerable<GameOffer> items)
        {
            var list = items.Take(16).ToArray();
            if (list.Length == 0) return;
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            foreach (var offer in list)
                strip.Children.Add(BuildPanoramicOfferCard(offer, ApplyHeroPreview, ownedTitles, wishlistedKeys));

            shelvesStack.Children.Add(new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush },
                    new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = strip }
                }
            });
        }

        OfferEditorialSnapshot? editorial = null;
        if (string.Equals(_offersStoreFilter, "all", StringComparison.OrdinalIgnoreCase)
            && _coreServices?.CachedOffersState?.Editorial is { } cachedEditorial)
        {
            editorial = cachedEditorial;
        }
        else
        {
            try
            {
                var selector = _coreServices?.OfferEditorialSelector ?? new OfferEditorialSelector(OfferPopularityCatalog.LoadBuiltIn());
                editorial = selector.Select(filtered, null, DateTimeOffset.UtcNow);
            }
            catch { }
        }

        if (editorial is not null)
        {
            AddOfferShelf("Free for a limited time", editorial.TemporaryGiveaways);
            AddOfferShelf("Popular games on sale", editorial.PopularDiscounts);
            AddOfferShelf("Top discounts", editorial.HighestDiscounts);
            AddOfferShelf("Featured deals", editorial.Featured);
        }
        else
        {
            AddOfferShelf("Free games & giveaways", filtered.Where(o => o.Kind == GameOfferKind.Giveaway && !o.IsComingSoon));
            AddOfferShelf("Top discounts", filtered.Where(o => o.IsDiscount).OrderByDescending(o => o.DiscountPercent ?? 0));
        }

        AddOfferShelf("Coming soon", filtered.Where(o => o.IsComingSoon));

        if (string.Equals(_offersStoreFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var grp in filtered.GroupBy(o => o.Store).Where(g => g.Count() >= 3).Take(6))
                AddOfferShelf(grp.Key, grp.OrderByDescending(o => o.DiscountPercent ?? 0));
        }
        else
        {
            AddOfferShelf($"All {_offersStoreFilter} deals", filtered.OrderByDescending(o => o.DiscountPercent ?? 0).Take(24));
        }

        var rootGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(toolbar, 0);
        var scroller = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = shelvesStack };
        Grid.SetRow(scroller, 1);
        rootGrid.Children.Add(toolbar);
        rootGrid.Children.Add(scroller);
        return rootGrid;
    }

    private Border BuildPanoramicOfferCard(
        GameOffer offer,
        Action<GameOffer>? onHoverPreview = null,
        HashSet<string>? ownedTitles = null,
        HashSet<string>? wishlistedKeys = null)
    {
        var isWishlisted = wishlistedKeys is not null
            ? wishlistedKeys.Contains($"{offer.Provider}|{offer.OfferId}")
            : _trackedOffers.Any(t =>
                string.Equals(t.Provider, offer.Provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.ProductId, offer.OfferId, StringComparison.OrdinalIgnoreCase));
        var isOwned = ownedTitles is not null
            ? ownedTitles.Contains(offer.Title)
            : _games.Any(g => g.Title.Equals(offer.Title, StringComparison.OrdinalIgnoreCase));

        var img = new Image { Stretch = Stretch.UniformToFill };
        var imgUrl = offer.HeroImageUrl ?? offer.ImageUrl ?? offer.CoverImageUrl;

        var topBadges = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10)
        };
        if (isOwned)
            topBadges.Children.Add(ConsoleThemeHelper.MakeStatusPill("In library", ConsoleThemeHelper.SuccessBrush, new SolidColorBrush(Color.FromArgb(205, 16, 20, 24))));
        if (isWishlisted)
            topBadges.Children.Add(ConsoleThemeHelper.MakeStatusPill("Wishlist", ConsoleThemeHelper.AccentBrush, new SolidColorBrush(Color.FromArgb(205, 16, 20, 24))));

        var discLabel = offer.ShortKindLabel;
        var priceLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(discLabel))
        {
            priceLine.Children.Add(new Border
            {
                Background = ConsoleThemeHelper.DiscountBgBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2),
                Child = new TextBlock { Text = discLabel, FontSize = 12, FontWeight = FontWeight.Bold, Foreground = ConsoleThemeHelper.DiscountFgBrush }
            });
        }
        priceLine.Children.Add(new TextBlock { Text = offer.CardPriceLabel, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
        if (!string.IsNullOrWhiteSpace(offer.OriginalPriceLabel))
        {
            priceLine.Children.Add(new TextBlock { Text = offer.OriginalPriceLabel, FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#B4B4BE")), TextDecorations = TextDecorations.Strikethrough, VerticalAlignment = VerticalAlignment.Center });
        }

        var storeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (StorefrontIconView.Create(offer.Store, 15, Brushes.White) is { } sIcon)
            storeRow.Children.Add(sIcon);
        storeRow.Children.Add(new TextBlock { Text = offer.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 });

        var card = new Border
        {
            Width = 320,
            Height = 180,
            CornerRadius = new CornerRadius(0),
            ClipToBounds = true,
            Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new Grid
            {
                Children =
                {
                    img,
                    topBadges,
                    new Border
                    {
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Height = 92,
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                            GradientStops =
                            [
                                new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0),
                                new GradientStop(Color.FromArgb(205, 0, 0, 0), 0.65),
                                new GradientStop(Color.FromArgb(245, 0, 0, 0), 1.0)
                            ]
                        }
                    },
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(12, 0, 12, 10),
                        Spacing = 4,
                        Children = { storeRow, priceLine }
                    }
                }
            }
        };
        Action openOffer = () => OpenOfferDetailInConsole(offer);
        card.Tag = openOffer;
        if (!string.IsNullOrWhiteSpace(imgUrl))
        {
            ConsoleViewportMediaLoader.AttachLazyImage(
                img,
                card,
                [imgUrl],
                decodeWidth: AvaloniaArtworkCache.ConsoleThumbnailDecodeWidth,
                lifetimeToken: _lifetime.Token);
        }
        card.PointerEntered += (_, _) =>
        {
            ApplySpatialFocus(card);
            onHoverPreview?.Invoke(offer);
        };
        card.PointerPressed += (_, e) => { openOffer(); e.Handled = true; };
        return card;
    }

    private Control BuildConsoleOfferDetailView(GameOffer offer)
    {
        var isWishlisted = _trackedOffers.Any(t =>
            string.Equals(t.Provider, offer.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.ProductId, offer.OfferId, StringComparison.OrdinalIgnoreCase));

        var backBtn = ConsoleThemeHelper.MakeConsoleButton("Back to Offers", () =>
        {
            _offersRoute = ConsoleOffersRoute.Browse;
            _activeOfferDetail = null;
            RenderActiveSection();
        }, iconData: ConsoleThemeHelper.IconBack, minHeight: 44, fontSize: 15);

        var heroImg = new Image { Stretch = Stretch.UniformToFill };
        var heroUrl = offer.HeroImageUrl ?? offer.ImageUrl ?? offer.CoverImageUrl;
        if (!string.IsNullOrWhiteSpace(heroUrl))
            AvaloniaArtworkCache.LoadIntoImage(heroImg, [heroUrl], AvaloniaArtworkCache.ConsoleHeroDecodeWidth, null, _lifetime.Token);

        var priceRow = new WrapPanel { ItemSpacing = 12, LineSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(offer.ShortKindLabel))
        {
            priceRow.Children.Add(new Border
            {
                Background = ConsoleThemeHelper.DiscountBgBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(10, 4),
                Child = new TextBlock { Text = offer.ShortKindLabel, FontSize = 18, FontWeight = FontWeight.Bold, Foreground = ConsoleThemeHelper.DiscountFgBrush }
            });
        }
        priceRow.Children.Add(new TextBlock { Text = offer.CardPriceLabel, FontSize = 30, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
        if (!string.IsNullOrWhiteSpace(offer.OriginalPriceLabel))
            priceRow.Children.Add(new TextBlock { Text = offer.OriginalPriceLabel, FontSize = 18, Foreground = ConsoleThemeHelper.MutedBrush, TextDecorations = TextDecorations.Strikethrough, VerticalAlignment = VerticalAlignment.Center });
        if (offer.IsAtOrBelowHistoricalLow)
            priceRow.Children.Add(ConsoleThemeHelper.MakeStatusPill("Historical Low", ConsoleThemeHelper.DiscountFgBrush, ConsoleThemeHelper.DiscountBgBrush));

        var actionsRow = new WrapPanel
        {
            ItemSpacing = 12,
            LineSpacing = 10,
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                ConsoleThemeHelper.MakeConsoleButton("Open in Console Browser", () =>
                {
                    if (!string.IsNullOrWhiteSpace(offer.Url)) OpenUrlInEmbeddedBrowser(offer.Url);
                }, primary: true, iconData: ConsoleThemeHelper.IconBrowser, minHeight: 52, fontSize: 18),
                ConsoleThemeHelper.MakeConsoleButton(isWishlisted ? "In Wishlist" : "Add to Wishlist", () => _ = ToggleConsoleOfferWishlistAsync(offer), iconData: ConsoleThemeHelper.IconStar, minHeight: 52, fontSize: 17),
                ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconExternal, "Open in external browser", () =>
                {
                    if (Uri.TryCreate(offer.Url, UriKind.Absolute, out var u) && OfferUrlPolicy.IsTrustedOfferUrl(u))
                        _ = Launcher.LaunchUriAsync(u);
                }, size: 52, iconSize: 20, circular: true)
            }
        };

        var heroCard = new Border
        {
            MinHeight = 360,
            CornerRadius = new CornerRadius(0),
            ClipToBounds = true,
            Background = ConsoleThemeHelper.SurfaceBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            Child = new Grid
            {
                Children =
                {
                    heroImg,
                    new Border
                    {
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(0.92, 0.5, RelativeUnit.Relative),
                            GradientStops =
                            [
                                new GradientStop(Color.FromArgb(245, 10, 10, 12), 0.0),
                                new GradientStop(Color.FromArgb(220, 10, 10, 12), 0.45),
                                new GradientStop(Color.FromArgb(95, 10, 10, 12), 0.78),
                                new GradientStop(Color.FromArgb(30, 10, 10, 12), 1.0)
                            ]
                        }
                    },
                    new StackPanel
                    {
                        MaxWidth = 740,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(30, 24),
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock { Text = offer.StoreAndPlatformLabel, FontSize = 15, Foreground = ConsoleThemeHelper.AccentBrush, FontWeight = FontWeight.SemiBold },
                            new TextBlock { Text = offer.Title, FontSize = 38, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
                            priceRow,
                            new TextBlock
                            {
                                Text = offer.HistoricalLowContextLabel ?? (offer.EndsAtUtc is { } ends ? $"Offer ends {ends.ToLocalTime():g}" : ""),
                                FontSize = 14,
                                Foreground = ConsoleThemeHelper.SuccessBrush,
                                IsVisible = !string.IsNullOrWhiteSpace(offer.HistoricalLowContextLabel) || offer.EndsAtUtc.HasValue
                            },
                            actionsRow,
                            new TextBlock
                            {
                                Text = !string.IsNullOrWhiteSpace(offer.Description) ? offer.Description : $"Available on {offer.Store}.",
                                FontSize = 16,
                                LineHeight = 24,
                                Foreground = new SolidColorBrush(Color.Parse("#E2E2E8")),
                                TextWrapping = TextWrapping.Wrap,
                                MaxLines = 5,
                                Margin = new Thickness(0, 6, 0, 0)
                            }
                        }
                    }
                }
            }
        };

        var moreFromStore = _cachedOffers
            .Where(o => o.StableKey != offer.StableKey && string.Equals(o.Store, offer.Store, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(o => o.DiscountPercent ?? 0)
            .Take(10)
            .ToArray();

        var body = new StackPanel
        {
            Spacing = 22,
            Margin = new Thickness(0, 6, 8, 32),
            Children = { backBtn, heroCard }
        };

        if (moreFromStore.Length > 0)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            foreach (var item in moreFromStore)
                strip.Children.Add(BuildPanoramicOfferCard(item));
            body.Children.Add(new TextBlock { Text = $"More from {offer.Store}", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });
            body.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = strip });
        }

        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body };
    }

    private Control BuildConsoleOffersWishlistView()
    {
        var backBtn = ConsoleThemeHelper.MakeConsoleButton("Back to Offers", () =>
        {
            _offersRoute = ConsoleOffersRoute.Browse;
            RenderActiveSection();
        }, iconData: ConsoleThemeHelper.IconBack, minHeight: 44, fontSize: 15);

        var offersByKey = _cachedOffers.ToLookup(o => (o.Provider, o.OfferId, o.CountryCode));
        var rows = _trackedOffers.Where(t =>
        {
            if (!string.IsNullOrWhiteSpace(_offersWishlistSearch)
                && !t.Title.Contains(_offersWishlistSearch, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_offersWishlistFilter == "discounted")
            {
                var match = offersByKey[(t.Provider, t.ProductId, t.CountryCode)].FirstOrDefault();
                return match is { IsDiscount: true };
            }
            return true;
        }).ToArray();

        var filterBar = new WrapPanel
        {
            ItemSpacing = 10,
            LineSpacing = 8,
            Children =
            {
                ConsoleThemeHelper.MakeConsoleButton(
                    string.IsNullOrWhiteSpace(_offersWishlistSearch) ? "Search wishlist" : $"\"{_offersWishlistSearch}\"",
                    () =>
                    {
                        _virtualKeyboardCustomSubmit = text => { _offersWishlistSearch = text.Trim(); RenderActiveSection(); };
                        _virtualKeyboard.Open(_offersWishlistSearch, "Search wishlist");
                    },
                    iconData: ConsoleThemeHelper.IconSearch, minHeight: 42, fontSize: 14),
                ConsoleThemeHelper.MakeChipButton("All", _offersWishlistFilter == "all", () => { _offersWishlistFilter = "all"; RenderActiveSection(); }, fontSize: 14, minHeight: 42),
                ConsoleThemeHelper.MakeChipButton("Discounted", _offersWishlistFilter == "discounted", () => { _offersWishlistFilter = "discounted"; RenderActiveSection(); }, fontSize: 14, minHeight: 42)
            }
        };

        var listStack = new StackPanel { Spacing = 12, MaxWidth = 1180, HorizontalAlignment = HorizontalAlignment.Left };
        if (rows.Length == 0)
        {
            listStack.Children.Add(ConsoleThemeHelper.MakeSectionSurface(new TextBlock
            {
                Text = _trackedOffers.Count == 0
                    ? "Your wishlist is empty. Select any offer to add it to your wishlist."
                    : "No wishlist items match the current filter.",
                FontSize = 18,
                Foreground = ConsoleThemeHelper.MutedBrush
            }));
        }
        else
        {
            foreach (var saved in rows)
            {
                var captured = saved;
                var live = offersByKey[(saved.Provider, saved.ProductId, saved.CountryCode)].FirstOrDefault();
                var artUrl = live?.HeroImageUrl ?? live?.ImageUrl ?? saved.Presentation?.HeroImageUrl ?? saved.Presentation?.ImageUrl;
                var img = new Image { Stretch = Stretch.UniformToFill };
                var imgFrame = new Border
                {
                    Width = 184,
                    Height = 104,
                    CornerRadius = new CornerRadius(4),
                    ClipToBounds = true,
                    Background = ConsoleThemeHelper.RaisedBrush,
                    Child = img
                };
                if (!string.IsNullOrWhiteSpace(artUrl))
                {
                    ConsoleViewportMediaLoader.AttachLazyImage(
                        img,
                        imgFrame,
                        [artUrl],
                        decodeWidth: AvaloniaArtworkCache.ConsoleCoverDecodeWidth,
                        lifetimeToken: _lifetime.Token);
                }

                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("184,*,Auto,Auto"),
                    ColumnSpacing = 16
                };
                rowGrid.Children.Add(imgFrame);

                var info = new StackPanel
                {
                    [Grid.ColumnProperty] = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = saved.Title, FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = saved.Store, FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush },
                        new TextBlock
                        {
                            Text = saved.TargetPrice is { } target ? $"Target alert ≤ {target.ToDisplayString()}" : $"Added {saved.AddedAtUtc.ToLocalTime():d}",
                            FontSize = 13,
                            Foreground = saved.TargetPrice is not null ? ConsoleThemeHelper.SuccessBrush : ConsoleThemeHelper.MutedBrush
                        }
                    }
                };
                rowGrid.Children.Add(info);

                var priceCol = new StackPanel
                {
                    [Grid.ColumnProperty] = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 4
                };
                if (live is not null)
                {
                    if (!string.IsNullOrWhiteSpace(live.ShortKindLabel))
                        priceCol.Children.Add(new Border
                        {
                            Background = ConsoleThemeHelper.DiscountBgBrush,
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(8, 2),
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Child = new TextBlock { Text = live.ShortKindLabel, FontSize = 13, FontWeight = FontWeight.Bold, Foreground = ConsoleThemeHelper.DiscountFgBrush }
                        });
                    if (!string.IsNullOrWhiteSpace(live.OriginalPriceLabel))
                        priceCol.Children.Add(new TextBlock { Text = live.OriginalPriceLabel, FontSize = 13, Foreground = ConsoleThemeHelper.MutedBrush, TextDecorations = TextDecorations.Strikethrough, HorizontalAlignment = HorizontalAlignment.Right });
                    priceCol.Children.Add(new TextBlock { Text = live.CardPriceLabel, FontSize = 19, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, HorizontalAlignment = HorizontalAlignment.Right });
                }
                rowGrid.Children.Add(priceCol);

                var btns = new StackPanel
                {
                    [Grid.ColumnProperty] = 3,
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        ConsoleThemeHelper.MakeConsoleButton("View offer", () =>
                        {
                            if (live is not null) OpenOfferDetailInConsole(live);
                            else if (!string.IsNullOrWhiteSpace(captured.Presentation?.Url)) OpenUrlInEmbeddedBrowser(captured.Presentation.Url);
                        }, primary: true, minHeight: 42, fontSize: 14),
                        ConsoleThemeHelper.MakeConsoleButton("Remove", async () =>
                        {
                            await _store.RemoveTrackedOfferAsync(captured.Provider, captured.ProductId, captured.CountryCode, _lifetime.Token);
                            _trackedOffers = await _store.GetTrackedOffersAsync(_lifetime.Token);
                            _coreServices?.UpdateCachedTrackedOffers(_trackedOffers);
                            RenderActiveSection();
                        }, minHeight: 42, fontSize: 14)
                    }
                };
                rowGrid.Children.Add(btns);

                listStack.Children.Add(ConsoleThemeHelper.MakeSectionSurface(rowGrid, new Thickness(14)));
            }
        }

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 18,
                Margin = new Thickness(0, 6, 8, 32),
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 16,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            backBtn,
                            new TextBlock { Text = $"Wishlist ({rows.Length})", FontSize = 32, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center }
                        }
                    },
                    filterBar,
                    listStack
                }
            }
        };
    }

    private async Task ToggleConsoleOfferWishlistAsync(GameOffer offer)
    {
        try
        {
            var existing = _trackedOffers.FirstOrDefault(t =>
                string.Equals(t.Provider, offer.Provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.ProductId, offer.OfferId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.CountryCode, offer.CountryCode, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
                await _store.RemoveTrackedOfferAsync(existing.Provider, existing.ProductId, existing.CountryCode, _lifetime.Token);
            else
                await _store.SetOfferTrackedAsync(offer, true, _lifetime.Token);
            _trackedOffers = await _store.GetTrackedOffersAsync(_lifetime.Token);
            _coreServices?.UpdateCachedTrackedOffers(_trackedOffers);
            Dispatcher.UIThread.Post(() => { if (!_closed) RenderActiveSection(); });
        }
        catch { }
    }
}
