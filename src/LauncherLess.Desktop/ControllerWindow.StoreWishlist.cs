using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private string _storeWishlistSearch = string.Empty;
    private string _storeWishlistFilter = "all";
    private string _storeWishlistSort = "recent";
    private string? _storeWishlistFocusKey;
    private bool _storeDetailFromWishlist;
    private readonly List<List<Button>> _storeWishlistRows = [];

    private bool OfferWishlistActive => _screen == "Ofertas" && _storeRoute == ControllerStoreRoute.Wishlist;

    private void OpenControllerStoreWishlist()
    {
        _storeDetailFromWishlist = false;
        _storeSelectedItem = null;
        _storeWishlistFocusKey = null;
        _storeRoute = ControllerStoreRoute.Wishlist;
        _storeScroller.ScrollToTop();
        RenderControllerStore();
    }

    private void AddStoreWishlistTool()
    {
        var count = _vm.OfferWishlistCount;
        var title = LocalizationService.TranslateKey("OfferWishlistTitle");
        var icon = ControllerIcons.Create(count > 0 || OfferWishlistActive ? "En deseados" : "Deseados", 18);
        var label = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(icon);
        content.Children.Add(label);
        if (count > 0)
        {
            var badgeText = new TextBlock
            {
                Text = count.ToString("N0", CultureInfo.CurrentCulture),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center
            };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
            var badge = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 1, 7, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeText
            };
            badge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            content.Children.Add(badge);
        }

        var button = RawButton(title, OpenControllerStoreWishlist);
        ConsoleComponents.StyleNavigationButton(button, UsesModernConsolePresentation);
        button.Tag = "store:tool:Deseados";
        button.Content = content;
        button.MinHeight = 48;
        button.Padding = new Thickness(14, 0, 14, 0);
        button.Margin = new Thickness(0, 0, 8, 0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, count > 0 ? $"{title} ({count})" : title);
        ToolTipService.SetIsEnabled(button, true);
        ToolTipService.SetToolTip(button, title);
        _storeToolbarButtons.Add(button);
        _storeToolbarActions.Children.Add(button);
    }

    private void RenderControllerStoreWishlist()
    {
        _storeWishlistRows.Clear();
        _storeBackgroundSurface.Visibility = Visibility.Collapsed;
        UpdateAmbientBackground();

        var allEntries = _vm.GetOfferWishlistSnapshot();
        var query = _storeWishlistSearch.Trim();
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        var filtered = allEntries.Where(entry =>
            (_storeWishlistFilter != "discounted" || entry.DiscountPercent > 0)
            && (query.Length == 0
                || compare.IndexOf(entry.Offer.Title, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0
                || compare.IndexOf(entry.Offer.Store, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0));
        var visible = (_storeWishlistSort switch
        {
            "discount" => filtered.OrderByDescending(entry => entry.DiscountPercent).ThenByDescending(entry => entry.Saved.AddedAtUtc),
            "name" => filtered.OrderBy(entry => entry.Offer.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => filtered.OrderByDescending(entry => entry.Saved.AddedAtUtc)
        }).ToArray();

        var page = new StackPanel
        {
            MaxWidth = 1180,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(26, 12, 26, 48)
        };

        // ---- Header row ----
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var back = RawStoreButton(LocalizationService.Translate("Ofertas"), BackControllerStore);
        back.Tag = "store:wishlist:back";
        var backIcon = ControllerIcons.Create("Página anterior", 16);
        backIcon.Margin = new Thickness(0, 0, 8, 0);
        var backContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        backContent.Children.Add(backIcon);
        backContent.Children.Add(new TextBlock { Text = LocalizationService.Translate("Ofertas"), VerticalAlignment = VerticalAlignment.Center });
        back.Content = backContent;
        StyleWishlistPillButton(back);
        back.Margin = new Thickness(0, 0, 18, 0);
        AutomationProperties.SetName(back, LocalizationService.TranslateKey("OfferWishlistBack"));
        DockPanel.SetDock(back, Dock.Left);
        header.Children.Add(back);
        RegisterWishlistButton(back, 0);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = RawText(LocalizationService.TranslateKey("OfferWishlistTitle"), 32);
        titleBlock.FontWeight = FontWeights.SemiBold;
        titleBlock.Margin = new Thickness(0);
        titleStack.Children.Add(titleBlock);

        var countText = visible.Length != allEntries.Count
            ? LocalizationService.FormatKey("OfferWishlistFilteredCount", visible.Length, allEntries.Count)
            : LocalizationService.FormatKey(allEntries.Count == 1 ? "OfferWishlistSingleCount" : "OfferWishlistCount", allEntries.Count);
        var countLabel = RawText(countText, 15);
        countLabel.Margin = new Thickness(0, 2, 0, 0);
        countLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        titleStack.Children.Add(countLabel);
        header.Children.Add(titleStack);
        page.Children.Add(header);

        // ---- Controls row: Search, Clear (optional), Filter, Sort ----
        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        var searchCaption = query.Length > 0
            ? LocalizationService.Format("«{0}»", query)
            : LocalizationService.TranslateKey("OfferWishlistSearch");
        var searchButton = RawStoreButton(searchCaption, OpenControllerStoreWishlistSearch);
        searchButton.Tag = "store:wishlist:search";
        var searchIcon = ControllerIcons.Create("Buscar", 16);
        searchIcon.Margin = new Thickness(0, 0, 8, 0);
        var searchContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        searchContent.Children.Add(searchIcon);
        searchContent.Children.Add(new TextBlock { Text = searchCaption, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis });
        searchButton.Content = searchContent;
        StyleWishlistPillButton(searchButton);
        AutomationProperties.SetName(searchButton, LocalizationService.TranslateKey("OfferWishlistSearch"));
        controls.Children.Add(searchButton);
        RegisterWishlistButton(searchButton, 1);

        if (query.Length > 0)
        {
            var clearSearch = RawStoreButton(LocalizationService.TranslateKey("AddGameSteamSearchClear"), () =>
            {
                _storeWishlistSearch = string.Empty;
                _storeWishlistFocusKey = "store:wishlist:search";
                RenderControllerStore();
            });
            clearSearch.Tag = "store:wishlist:clear-search";
            StyleWishlistPillButton(clearSearch);
            controls.Children.Add(clearSearch);
            RegisterWishlistButton(clearSearch, 1);
        }

        var filterLabel = LocalizationService.TranslateKey(_storeWishlistFilter == "discounted" ? "OfferWishlistDiscounted" : "OfferWishlistAll");
        Button? filterButton = null;
        filterButton = RawStoreButton(filterLabel, () => ShowControllerStoreWishlistFilterPopup(filterButton));
        filterButton.Tag = "store:wishlist:filter";
        StyleWishlistPillButton(filterButton);
        var filterContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var filterIcon = ControllerIcons.Create("Filtros", 16);
        filterIcon.Margin = new Thickness(0, 0, 8, 0);
        filterContent.Children.Add(filterIcon);
        filterContent.Children.Add(new TextBlock { Text = filterLabel, VerticalAlignment = VerticalAlignment.Center });
        filterButton.Content = filterContent;
        controls.Children.Add(filterButton);
        RegisterWishlistButton(filterButton, 1);

        var sortLabel = LocalizationService.TranslateKey(_storeWishlistSort switch
        {
            "discount" => "OfferWishlistSortDiscount",
            "name" => "OfferWishlistSortName",
            _ => "OfferWishlistSortRecent"
        });
        Button? sortButton = null;
        sortButton = RawStoreButton(sortLabel, () => ShowControllerStoreWishlistSortPopup(sortButton));
        sortButton.Tag = "store:wishlist:sort";
        StyleWishlistPillButton(sortButton);
        var sortContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var sortIcon = ControllerIcons.Create("Sort", 16);
        sortIcon.Margin = new Thickness(0, 0, 8, 0);
        sortContent.Children.Add(sortIcon);
        sortContent.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("OfferWishlistSort") + ": " + sortLabel, VerticalAlignment = VerticalAlignment.Center });
        sortButton.Content = sortContent;
        controls.Children.Add(sortButton);
        RegisterWishlistButton(sortButton, 1);

        page.Children.Add(controls);

        // ---- Empty state or rows ----
        if (visible.Length == 0)
        {
            var emptyCard = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(28, 32, 28, 32),
                Margin = new Thickness(0, 6, 0, 0)
            };
            ConsoleComponents.StyleSurface(emptyCard, UsesModernConsolePresentation);
            var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var emptyText = RawText(LocalizationService.TranslateKey(allEntries.Count == 0 ? "OfferWishlistEmpty" : "OfferWishlistNoMatches"), 20);
            emptyText.TextAlignment = TextAlignment.Center;
            emptyText.MaxWidth = 560;
            emptyText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            emptyStack.Children.Add(emptyText);
            if (allEntries.Count > 0)
            {
                var reset = StoreButton("Limpiar filtros", () =>
                {
                    _storeWishlistSearch = string.Empty;
                    _storeWishlistFilter = "all";
                    _storeWishlistSort = "recent";
                    _storeWishlistFocusKey = "store:wishlist:search";
                    RenderControllerStore();
                });
                reset.Tag = "store:wishlist:reset";
                reset.HorizontalAlignment = HorizontalAlignment.Center;
                reset.Margin = new Thickness(0, 14, 0, 0);
                emptyStack.Children.Add(reset);
                RegisterWishlistButton(reset, 2);
            }
            emptyCard.Child = emptyStack;
            page.Children.Add(emptyCard);
        }
        else
        {
            for (var index = 0; index < visible.Length; index++)
            {
                var entry = visible[index];
                var rowIndex = 2 + index;
                page.Children.Add(CreateControllerStoreWishlistRow(entry, rowIndex, visible, index));
            }
        }

        _storeContent.Children.Add(page);
    }

    private Border CreateControllerStoreWishlistRow(OfferWishlistEntry entry, int rowIndex, OfferWishlistEntry[] visible, int itemIndex)
    {
        var key = $"{entry.Saved.Provider}|{entry.Saved.ProductId}|{entry.Saved.CountryCode}";
        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Artwork
        var artHost = new Border
        {
            Width = 184,
            Height = 104,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        artHost.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        var art = new OfferArtworkImage
        {
            SourceConverter = _images,
            DecodePixelWidth = 368,
            Stretch = Stretch.UniformToFill,
            Sources = entry.ArtworkSources
        };
        artHost.Child = art;
        Grid.SetColumn(artHost, 0);
        rowGrid.Children.Add(artHost);

        // Info
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 18, 0) };
        var title = RawText(entry.Offer.Title, 21);
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.Margin = new Thickness(0, 0, 0, 4);
        info.Children.Add(title);

        var storeRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
        var brush = TryFindResource("MutedBrush") as Brush ?? Brushes.White;
        if (StoreLogos.Create(entry.Offer.Store, 15, brush) is { } storeMark)
        {
            storeMark.Margin = new Thickness(0, 0, 7, 0);
            storeRow.Children.Add(storeMark);
        }
        var storeText = RawText(entry.StoreLabel, 14);
        storeText.Margin = new Thickness(0);
        storeText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        storeRow.Children.Add(storeText);
        info.Children.Add(storeRow);

        var dates = string.IsNullOrWhiteSpace(entry.ReleaseLabel)
            ? entry.AddedLabel
            : $"{entry.AddedLabel} · {entry.ReleaseLabel}";
        var datesBlock = RawText(dates, 14);
        datesBlock.Margin = new Thickness(0);
        datesBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        datesBlock.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        info.Children.Add(datesBlock);
        Grid.SetColumn(info, 1);
        rowGrid.Children.Add(info);

        // Price & discount
        var pricing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 18, 0)
        };
        if (entry.DiscountLabel is { } discountText)
        {
            var discountLabel = new TextBlock
            {
                Text = discountText,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(13, 17, 23)),
                VerticalAlignment = VerticalAlignment.Center
            };
            var discountPill = new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromRgb(102, 201, 125)),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = discountLabel
            };
            pricing.Children.Add(discountPill);
        }
        var priceStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        if (entry.OriginalPriceLabel is { } originalPrice)
        {
            var original = new TextBlock
            {
                Text = originalPrice,
                FontSize = 13,
                TextDecorations = TextDecorations.Strikethrough,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            original.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            priceStack.Children.Add(original);
        }
        var currentPrice = RawText(entry.PriceLabel, 19);
        currentPrice.FontWeight = FontWeights.SemiBold;
        currentPrice.HorizontalAlignment = HorizontalAlignment.Right;
        currentPrice.Margin = new Thickness(0);
        priceStack.Children.Add(currentPrice);
        pricing.Children.Add(priceStack);
        Grid.SetColumn(pricing, 2);
        rowGrid.Children.Add(pricing);

        // Actions
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var snapshotMatch = FindWishlistOfferInSnapshot(entry);
        var canOpen = snapshotMatch is not null || entry.CanOpen;
        var openLabel = snapshotMatch is not null
            ? LocalizationService.Translate("Ver oferta")
            : LocalizationService.TranslateKey("OfferWishlistOpenStore");
        var openButton = RawStoreButton(openLabel, () => OpenControllerStoreWishlistEntry(entry, snapshotMatch));
        openButton.Tag = "store:wishlist:open:" + key;
        openButton.IsEnabled = canOpen;
        StyleWishlistPillButton(openButton, primary: canOpen);
        openButton.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(openButton);
        RegisterWishlistButton(openButton, rowIndex);

        var removeButton = RawStoreButton(LocalizationService.TranslateKey("OfferWishlistRemoveShort"), () =>
            _ = Safe(async () =>
            {
                if (_storeWishlistUpdating) return;
                _storeWishlistUpdating = true;
                try
                {
                    await _vm.SetOfferTrackingAsync(entry.Offer, false, _storeLifetime.Token);
                    _notice.Text = LocalizationService.FormatKey("OfferWishlistRemovedStatus", entry.Offer.Title);
                    var nextFocus = itemIndex + 1 < visible.Length
                        ? "store:wishlist:open:" + $"{visible[itemIndex + 1].Saved.Provider}|{visible[itemIndex + 1].Saved.ProductId}|{visible[itemIndex + 1].Saved.CountryCode}"
                        : itemIndex > 0
                            ? "store:wishlist:open:" + $"{visible[itemIndex - 1].Saved.Provider}|{visible[itemIndex - 1].Saved.ProductId}|{visible[itemIndex - 1].Saved.CountryCode}"
                            : "store:wishlist:back";
                    _storeWishlistFocusKey = nextFocus;
                    RenderControllerStore();
                }
                finally { _storeWishlistUpdating = false; }
            }));
        removeButton.Tag = "store:wishlist:remove:" + key;
        StyleWishlistPillButton(removeButton);
        removeButton.Margin = new Thickness(0);
        AutomationProperties.SetName(removeButton, $"{LocalizationService.TranslateKey("OfferWishlistRemove")} · {entry.Offer.Title}");
        actions.Children.Add(removeButton);
        RegisterWishlistButton(removeButton, rowIndex);

        Grid.SetColumn(actions, 3);
        rowGrid.Children.Add(actions);

        var card = new Border
        {
            Child = rowGrid,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 12)
        };
        ConsoleComponents.StyleSurface(card, UsesModernConsolePresentation);
        return card;
    }

    private ControllerStoreItem? FindWishlistOfferInSnapshot(OfferWishlistEntry entry)
    {
        if (_storeSnapshot is null) return null;
        return _storeSnapshot.All.FirstOrDefault(item =>
            string.Equals(item.Offer.Provider, entry.Saved.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Offer.OfferId, entry.Saved.ProductId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Offer.CountryCode, entry.Saved.CountryCode, StringComparison.OrdinalIgnoreCase));
    }

    private void OpenControllerStoreWishlistEntry(OfferWishlistEntry entry, ControllerStoreItem? snapshotMatch)
    {
        if (snapshotMatch is not null)
        {
            _storeWishlistFocusKey = System.Windows.Input.Keyboard.FocusedElement is Button focused ? focused.Tag as string : null;
            _storeDetailFromWishlist = true;
            _storeSelectedItem = snapshotMatch;
            _storeDetailFocusKey = null;
            UpdateControllerStorePreview(snapshotMatch);
            _storeRoute = ControllerStoreRoute.Detail;
            _storeScroller.ScrollToTop();
            RenderControllerStore();
            return;
        }
        if (entry.OpenUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            OpenControllerBrowserAddress(uri);
    }

    private void OpenControllerStoreWishlistSearch() => OpenConsoleSearch(
        FilterSearchOptions("OfferWishlistTitle", "OfferWishlistSearch", _storeWishlistSearch, query =>
        {
            _storeWishlistSearch = query.Trim();
            _storeWishlistFocusKey = "store:wishlist:search";
            RenderControllerStore();
        }));

    private void ShowControllerStoreWishlistFilterPopup(FrameworkElement? anchor)
    {
        var panel = new StackPanel();
        panel.Children.Add(RawText(LocalizationService.TranslateKey("OfferToolbarCategories"), 26));
        Button? selected = null;
        foreach (var (id, key) in new[] { ("all", "OfferWishlistAll"), ("discounted", "OfferWishlistDiscounted") })
        {
            var isCurrent = _storeWishlistFilter == id;
            var label = LocalizationService.TranslateKey(key);
            var option = RawButton(label, () =>
            {
                Dismiss();
                if (_storeWishlistFilter == id) return;
                _storeWishlistFilter = id;
                _storeWishlistFocusKey = "store:wishlist:filter";
                RenderControllerStore();
            });
            ConsoleComponents.StyleActionRow(option, UsesModernConsolePresentation);
            option.MinHeight = 50;
            option.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var text = RawText(label, 20);
            text.Margin = new Thickness(0);
            option.Content = ConsoleComponents.CreateRowContent(ControllerIcons.Create("Filtros", 20), text, isCurrent ? ControllerIcons.Create("Siguiendo", 18) : null);
            if (isCurrent) selected = option;
            panel.Children.Add(option);
        }
        ShowSelectorPopup(panel, anchor, selected);
    }

    private void ShowControllerStoreWishlistSortPopup(FrameworkElement? anchor)
    {
        var panel = new StackPanel();
        panel.Children.Add(RawText(LocalizationService.TranslateKey("OfferWishlistSort"), 26));
        Button? selected = null;
        foreach (var (id, key) in new[]
        {
            ("recent", "OfferWishlistSortRecent"),
            ("discount", "OfferWishlistSortDiscount"),
            ("name", "OfferWishlistSortName")
        })
        {
            var isCurrent = _storeWishlistSort == id;
            var label = LocalizationService.TranslateKey(key);
            var option = RawButton(label, () =>
            {
                Dismiss();
                if (_storeWishlistSort == id) return;
                _storeWishlistSort = id;
                _storeWishlistFocusKey = "store:wishlist:sort";
                RenderControllerStore();
            });
            ConsoleComponents.StyleActionRow(option, UsesModernConsolePresentation);
            option.MinHeight = 50;
            option.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var text = RawText(label, 20);
            text.Margin = new Thickness(0);
            option.Content = ConsoleComponents.CreateRowContent(ControllerIcons.Create("Sort", 20), text, isCurrent ? ControllerIcons.Create("Siguiendo", 18) : null);
            if (isCurrent) selected = option;
            panel.Children.Add(option);
        }
        ShowSelectorPopup(panel, anchor, selected);
    }

    private static void StyleWishlistPillButton(Button button, bool primary = false)
    {
        button.Padding = new Thickness(16, 0, 16, 0);
        button.BorderThickness = new Thickness(1);
        if (primary)
        {
            button.SetResourceReference(BackgroundProperty, "AccentBrush");
            button.SetResourceReference(BorderBrushProperty, "AccentBrush");
            button.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.SetResourceReference(BackgroundProperty, "RaisedBrush");
            button.SetResourceReference(BorderBrushProperty, "LineBrush");
            button.SetResourceReference(ForegroundProperty, "TextBrush");
        }
    }

    private void RegisterWishlistButton(Button button, int rowIndex)
    {
        while (_storeWishlistRows.Count <= rowIndex)
            _storeWishlistRows.Add([]);
        _storeWishlistRows[rowIndex].Add(button);
        _storeItemButtons.Add(button);
        button.GotKeyboardFocus += (_, _) =>
        {
            if (button.Tag is string tag) _storeWishlistFocusKey = tag;
            BringConsoleFocusIntoView(button);
        };
    }

    private bool HandleControllerStoreWishlistInput(ControllerAction action)
    {
        if (!OfferWishlistActive || _storeWishlistRows.Count == 0) return false;
        var focused = System.Windows.Input.Keyboard.FocusedElement as Button;
        var rowIndex = -1;
        var colIndex = -1;
        for (var r = 0; r < _storeWishlistRows.Count; r++)
        {
            var c = focused is null ? -1 : _storeWishlistRows[r].IndexOf(focused);
            if (c >= 0) { rowIndex = r; colIndex = c; break; }
        }
        if (rowIndex < 0)
        {
            var first = _storeWishlistRows.SelectMany(row => row).FirstOrDefault(button => button.IsEnabled && button.IsVisible);
            if (first is not null) { first.Focus(); BringConsoleFocusIntoView(first); }
            return true;
        }
        if (action is ControllerAction.Left or ControllerAction.Right)
        {
            var row = _storeWishlistRows[rowIndex];
            var step = action == ControllerAction.Right ? 1 : -1;
            for (var next = colIndex + step; next >= 0 && next < row.Count; next += step)
            {
                if (!row[next].IsEnabled || !row[next].IsVisible) continue;
                row[next].Focus();
                BringConsoleFocusIntoView(row[next]);
                return true;
            }
            return true;
        }
        if (action is ControllerAction.Up or ControllerAction.Down)
        {
            var step = action == ControllerAction.Down ? 1 : -1;
            for (var nextRow = rowIndex + step; nextRow >= 0 && nextRow < _storeWishlistRows.Count; nextRow += step)
            {
                var candidates = _storeWishlistRows[nextRow].Where(button => button.IsEnabled && button.IsVisible).ToList();
                if (candidates.Count == 0) continue;
                var target = candidates[Math.Clamp(colIndex, 0, candidates.Count - 1)];
                target.Focus();
                BringConsoleFocusIntoView(target);
                return true;
            }
            if (action == ControllerAction.Up && _modal is null)
            {
                FocusCurrentSection();
                return true;
            }
            return true;
        }
        return false;
    }
}
