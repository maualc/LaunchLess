using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace LauncherLess.Desktop;

// The panels at the left of Console Home's game rail: Activity, Surprise me, News and Friends. Each is a tile in the rail, shaped like a
// game cover. Resting on one shows a headline, a few numbers and a strip of pictures under the rail; opening it shows its own
// page. They can be switched off in Console settings, and Home still opens on the first game.
public sealed partial class ControllerWindow
{
    private const string HomeTilePreferencePrefix = "controller.home.tile.";
    private const string SurprisePoolPreferenceKey = "controller.home.surprisePool";
    private const string ActivityScreen = "Actividad";
    private const string SurpriseScreen = "Sorpresa";
    private const string NewsScreen = "Noticias";
    private static readonly HomeTileKind[] HomeTileOrder = [HomeTileKind.Activity, HomeTileKind.Surprise, HomeTileKind.News, HomeTileKind.Friends];

    private readonly HashSet<HomeTileKind> _homeTilesHidden = [];
    private SurprisePool? _surprisePoolSaved;
    // the tiles, then the covers: the order the rail keeps and the focus walks through
    private readonly List<Button> _homeTiles = [];
    private readonly List<Button> _homeRailItems = [];
    private readonly List<Button> _homeTileCards = [];
    private readonly Dictionary<string, Image> _homeTileCardImages = new(StringComparer.Ordinal);
    private StackPanel _homeTilePanel = new() { Visibility = Visibility.Collapsed };
    private UIElement? _homeScreenshotsRoot;
    private HomeTileKind? _focusedHomeTile;
    private HomeTileKind? _homeTilePanelKind;
    private bool _homeRailSnapNext;
    private bool _homeRailPositionRetried;
    private int _homeTileGeneration;

    // the pictures under a panel are the size of those on a game's page, and smaller on a short window so they stay clear of the foot of Home
    private double HomeTileCardHeight => Math.Clamp(Height * .2, 150, HomeScreenshotCardHeight);
    private double HomeTileCardWidth => HomeTileCardHeight * HomeScreenshotCardWidth / HomeScreenshotCardHeight;

    private sealed record HomeTileCardSpec(string Title, string? Subtitle, string Glyph, Func<ImageSource?>? Image, Action Open, string? ImageUrl = null, string? PageUrl = null,
        Models.Friends.FriendEntry? Friend = null);
    private sealed record HomeTileContent(string Headline, string About, IReadOnlyList<(string Value, string Label)> Stats, IReadOnlyList<HomeTileCardSpec> Cards);

    private static string HomeTileTag(HomeTileKind kind) => "home-tile:" + kind.ToString().ToLowerInvariant();
    internal static string HomeTilePreferenceKey(HomeTileKind kind) => HomeTilePreferencePrefix + kind.ToString().ToLowerInvariant();

    private static string HomeTileScreen(HomeTileKind kind) => kind switch
    {
        HomeTileKind.Activity => ActivityScreen,
        HomeTileKind.Surprise => SurpriseScreen,
        HomeTileKind.Friends => FriendsScreen,
        _ => NewsScreen
    };

    private static HomeTileKind? HomeTileForScreen(string screen) => screen switch
    {
        ActivityScreen => HomeTileKind.Activity,
        SurpriseScreen => HomeTileKind.Surprise,
        NewsScreen => HomeTileKind.News,
        FriendsScreen => HomeTileKind.Friends,
        _ => null
    };

    private static bool IsHomeTileScreen(string screen) => HomeTileForScreen(screen) is not null;

    private static string HomeTileIconName(HomeTileKind kind) => kind switch
    {
        HomeTileKind.Activity => "Actividad",
        HomeTileKind.Surprise => "Sorpresa",
        HomeTileKind.Friends => "Amigos",
        _ => "Noticias"
    };

    private static string HomeTileTitle(HomeTileKind kind) => LocalizationService.TranslateKey(kind switch
    {
        HomeTileKind.Activity => "HomeTileActivityTitle",
        HomeTileKind.Surprise => "HomeTileSurpriseTitle",
        HomeTileKind.Friends => "HomeTileFriendsTitle",
        _ => "HomeTileNewsTitle"
    });

    private bool IsHomeTileEnabled(HomeTileKind kind) => !_homeTilesHidden.Contains(kind);

    private void ApplyHomeTilePreferences(IReadOnlyDictionary<string, string> preferences)
    {
        _homeTilesHidden.Clear();
        foreach (var kind in HomeTileOrder)
            if (preferences.TryGetValue(HomeTilePreferenceKey(kind), out var value) && value == "false") _homeTilesHidden.Add(kind);
        _surprisePoolSaved = preferences.TryGetValue(SurprisePoolPreferenceKey, out var pool) && !string.IsNullOrWhiteSpace(pool)
            ? SurprisePoolSelector.Parse(pool) : null;
    }

    private SurprisePool EffectiveSurprisePool => _surprisePoolSaved ?? SurprisePoolSelector.DefaultPool(_games);

    private async Task<bool> SetHomeTileEnabledAsync(HomeTileKind kind, bool enabled)
    {
        try
        {
            await _store.SetPreferenceAsync(HomeTilePreferenceKey(kind), enabled ? "true" : "false");
            if (enabled) _homeTilesHidden.Remove(kind); else _homeTilesHidden.Add(kind);
            if (_focusedHomeTile == kind && !enabled) _focusedHomeTile = null;
            return true;
        }
        catch (Exception error) { Fail(error); return false; }
    }

    private async Task<bool> SetSurprisePoolAsync(SurprisePool pool)
    {
        try
        {
            await _store.SetPreferenceAsync(SurprisePoolPreferenceKey, SurprisePoolSelector.Serialize(pool));
            _surprisePoolSaved = pool;
            _surpriseIdeas = [];
            return true;
        }
        catch (Exception error) { Fail(error); return false; }
    }

    // ---- the rail ----

    private void ClearHomeTiles()
    {
        _homeTiles.Clear();
        _homeRailItems.Clear();
        _homeTileCards.Clear();
        _homeTileCardImages.Clear();
        _homeTilePanelKind = null;
        _homeScreenshotsRoot = null;
        ++_homeTileGeneration;
    }

    private IReadOnlyList<Button> CreateHomeTiles(double size)
    {
        var tiles = new List<Button>();
        foreach (var kind in HomeTileOrder)
            if (IsHomeTileEnabled(kind)) tiles.Add(CreateHomeTile(kind, size));
        return tiles;
    }

    private Button CreateHomeTile(HomeTileKind kind, double size)
    {
        var title = HomeTileTitle(kind);
        var tile = RawButton(title, () => OpenHomeTile(kind));
        ConsoleComponents.StyleCardButton(tile, false);
        tile.Padding = new Thickness(5);
        tile.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        tile.Tag = HomeTileTag(kind);
        tile.Width = size;
        AutomationProperties.SetName(tile, title);

        var surface = new Grid { Height = size - 11, ClipToBounds = true };
        surface.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        var face = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var icon = ControllerIcons.Create(HomeTileIconName(kind), Math.Clamp(size * .34, 30, 52));
        icon.StrokeThickness = 1.9;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        face.Children.Add(icon);
        var label = new TextBlock
        {
            Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = size - 16, Margin = new Thickness(0, 9, 0, 0)
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        face.Children.Add(label);
        surface.Children.Add(face);
        if (kind == HomeTileKind.Friends) AddFriendsTileBadge(surface, size);
        var dimmer = new Border { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
        surface.Children.Add(dimmer);
        _homeCoverDimmers[tile] = dimmer;
        tile.Content = new StackPanel { Children = { ConsoleComponents.Raise(surface) } };

        tile.RequestBringIntoView += (_, e) => e.Handled = true;
        tile.GotKeyboardFocus += (_, _) =>
        {
            Panel.SetZIndex(tile, 1);
            AnimateHomeCoverSelection(tile);
            ShowHomeTilePanel(kind);
        };
        tile.LostKeyboardFocus += (_, e) =>
        {
            Panel.SetZIndex(tile, 0);
            // the next tile's or cover's GotKeyboardFocus animates both together; reset only when the focus leaves the rail
            if (e.NewFocus is not Button next || !_homeRailItems.Contains(next)) AnimateHomeCoverSelection(null);
            tile.BorderBrush = Brushes.Transparent;
        };
        return tile;
    }

    // true for what takes part in the rail's zoom, dimming and scrolling: the tiles and the covers
    private bool IsHomeRailItem(FrameworkElement? element) => element is Button button && _homeRailItems.Contains(button);

    private bool FocusHomeRailSelection()
    {
        if (_screen != "Inicio" || _detail is not null) return false;
        if (_focusedHomeTile is { } kind
            && _homeTiles.FirstOrDefault(tile => Equals(tile.Tag, HomeTileTag(kind))) is { IsEnabled: true, IsVisible: true } selectedTile)
        {
            selectedTile.Focus();
            BringConsoleFocusIntoView(selectedTile);
            return true;
        }
        if (_focusedGame is { } gameId
            && _covers.FirstOrDefault(cover => cover.Tag is long id && id == gameId && cover.IsEnabled && cover.IsVisible) is { } selectedCover)
        {
            selectedCover.Focus();
            BringConsoleFocusIntoView(selectedCover);
            return true;
        }
        return false;
    }

    // Home opens on the first game, or on the tile it was left from (a page of a panel, or the details of one of its games).
    // Console entry clears the tile, so entering always starts on the first game.
    private Button ResolveHomeInitialFocus()
    {
        if (_focusedHomeTile is { } kind && _homeTiles.FirstOrDefault(tile => Equals(tile.Tag, HomeTileTag(kind))) is { } tile) return tile;
        return _covers.FirstOrDefault(cover => cover.Tag is long id && id == _focusedGame) ?? _covers[0];
    }

    private void OpenHomeTile(HomeTileKind kind)
    {
        if (kind == HomeTileKind.Friends) { OpenFriendsPage(null); return; }
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        _focusedHomeTile = kind;
        if (kind == HomeTileKind.Surprise) PrepareSurprisePage(null);
        if (kind == HomeTileKind.News) PrepareNewsPage();
        Go(HomeTileScreen(kind));
    }

    private void BackHomeTilePage()
    {
        _notice.Text = "";
        if (_screen == NewsScreen && _newsManaging) { CloseNewsFeedsPage(); return; }
        _focusedHomeTile = HomeTileForScreen(_screen);
        Go("Inicio");
    }

    // ---- the panel under the rail ----

    private UIElement CreateHomeTilePanel()
    {
        _homeTileCards.Clear();
        _homeTileCardImages.Clear();
        _homeTilePanelKind = null;
        _homeTilePanel = new StackPanel
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(22, Math.Max(18, HomeInfoTopMargin), 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = Math.Max(480, Width - 120)
        };
        _homeTilePanel.SetValue(TextElement.ForegroundProperty, Brushes.White);
        return _homeTilePanel;
    }

    // The game that was in focus leaves the page, and nothing about it stays on screen or keeps running for it.
    private void ShowHomeTilePanel(HomeTileKind kind)
    {
        if (_screen != "Inicio" || _detail is not null || _closed) return;
        _focusedHomeTile = kind;
        _notice.Text = "";
        if (_homeTilePanelKind == kind && _homeTilePanel.Visibility == Visibility.Visible) return;
        ++_previewRequest;
        _homePreviewStale = true;
        CancelHomeScreenshots();
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        _previewArtworkCandidates = [];
        _previewArtworkCandidateIndex = -1;
        SetNextPreviewArtwork();
        _homeInfo.Children.Clear();
        _homeInfo.Visibility = Visibility.Collapsed;
        if (_homeScreenshotsRoot is not null) _homeScreenshotsRoot.Visibility = Visibility.Collapsed;

        var content = kind switch
        {
            HomeTileKind.Activity => BuildActivityTileContent(),
            HomeTileKind.Surprise => BuildSurpriseTileContent(),
            HomeTileKind.Friends => BuildFriendsTileContent(),
            _ => BuildNewsTileContent()
        };
        FillHomeTilePanel(kind, content);
        _homeTilePanelKind = kind;
        _homeTilePanel.Visibility = Visibility.Visible;
        if (kind == HomeTileKind.News) StartNewsTileImages(content.Cards);
    }

    private void HideHomeTilePanel()
    {
        if (_focusedHomeTile is null && _homeTilePanel.Visibility != Visibility.Visible) return;
        ++_homeTileGeneration;
        _focusedHomeTile = null;
        _homeTilePanelKind = null;
        _homeTilePanel.Visibility = Visibility.Collapsed;
        _homeTilePanel.Children.Clear();
        _homeTileCards.Clear();
        _homeTileCardImages.Clear();
        _homeInfo.Visibility = Visibility.Visible;
        if (_homeScreenshotsRoot is not null) _homeScreenshotsRoot.Visibility = Visibility.Visible;
    }

    // The panel follows what changed under it (a feed read, a game played) while the tile stays in focus.
    private void RefreshHomeTilePanel()
    {
        if (_homeTilePanelKind is not { } kind || _focusedHomeTile != kind || _homeTilePanel.Visibility != Visibility.Visible) return;
        var cardHadFocus = System.Windows.Input.Keyboard.FocusedElement is Button focused && _homeTileCards.Contains(focused);
        _homeTilePanelKind = null;
        ShowHomeTilePanel(kind);
        if (cardHadFocus && _homeTileCards.FirstOrDefault() is { } first)
        {
            first.Focus();
            BringConsoleFocusIntoView(first);
        }
    }

    private void FillHomeTilePanel(HomeTileKind kind, HomeTileContent content)
    {
        ++_homeTileGeneration;
        _homeTilePanel.Children.Clear();
        _homeTileCards.Clear();
        _homeTileCardImages.Clear();
        var scale = LibraryTextScale;

        var headline = new TextBlock
        {
            Text = content.Headline, FontSize = 40, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8)
        };
        _homeTilePanel.Children.Add(headline);
        var about = new TextBlock
        {
            Text = content.About, FontSize = 18, TextWrapping = TextWrapping.Wrap, MaxWidth = Math.Max(420, Width * .52),
            HorizontalAlignment = HorizontalAlignment.Left, Opacity = .85, Margin = new Thickness(0, 0, 0, 14)
        };
        _homeTilePanel.Children.Add(about);

        if (content.Stats.Count > 0)
        {
            var stats = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 18) };
            foreach (var (value, label) in content.Stats)
            {
                var stat = new StackPanel { Margin = new Thickness(0, 0, 34, 0) };
                stat.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = .62 });
                stat.Children.Add(new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 0) });
                stats.Children.Add(stat);
            }
            _homeTilePanel.Children.Add(stats);
        }

        if (content.Cards.Count > 0)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6) };
            KeyboardNavigation.SetTabNavigation(strip, KeyboardNavigationMode.Continue);
            KeyboardNavigation.SetDirectionalNavigation(strip, KeyboardNavigationMode.Continue);
            for (var index = 0; index < content.Cards.Count; index++)
            {
                var spec = content.Cards[index];
                var card = CreateHomeTileCard(kind, index, spec, out var image);
                strip.Children.Add(card);
                _homeTileCards.Add(card);
                _homeTileCardImages[(string)card.Tag] = image;
            }
            _homeTilePanel.Children.Add(new ScrollViewer
            {
                Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false,
                PanningMode = PanningMode.HorizontalOnly
            });
        }
        ConsoleFontScaling.Apply(_homeTilePanel, scale, _accessibilitySettings.BoldText);
    }

    private Button CreateHomeTileCard(HomeTileKind kind, int index, HomeTileCardSpec spec, out Image image)
    {
        var card = RawButton(spec.Title, spec.Open);
        ConsoleComponents.StyleCardButton(card, false);
        card.Tag = $"home-tile-card:{kind.ToString().ToLowerInvariant()}:{index}";
        card.Width = HomeTileCardWidth;
        card.Height = HomeTileCardHeight;
        card.MinHeight = 0;
        card.Padding = new Thickness(0);
        card.Margin = new Thickness(0, 0, 16, 0);
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.VerticalContentAlignment = VerticalAlignment.Stretch;
        card.RequestBringIntoView += (_, e) => e.Handled = true;
        AutomationProperties.SetName(card, string.IsNullOrWhiteSpace(spec.Subtitle) ? spec.Title : spec.Title + ", " + spec.Subtitle);

        // the card is the size of the pictures of a game's page; the surface fills it whatever the button's template does
        var surface = new Grid { Width = HomeTileCardWidth, Height = HomeTileCardHeight, ClipToBounds = true };
        var placeholder = new Border();
        // an article without a picture takes the colour of its source
        if (kind == HomeTileKind.News && !string.IsNullOrWhiteSpace(spec.Subtitle)) placeholder.Background = NewsSourceTint(spec.Subtitle);
        else placeholder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        var glyph = ControllerIcons.Create(spec.Glyph, 44);
        glyph.StrokeThickness = 1.7;
        glyph.Opacity = .55;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        glyph.Margin = new Thickness(0, 0, 0, 28);
        glyph.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        if (spec.Friend is null) placeholder.Child = glyph;
        surface.Children.Add(placeholder);
        image = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        surface.Children.Add(image);
        surface.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Height = 96, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(205, 0, 0, 0), 90)
        });
        var caption = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14, 0, 14, 12) };
        caption.Children.Add(new TextBlock
        {
            Text = spec.Title, FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 46
        });
        if (!string.IsNullOrWhiteSpace(spec.Subtitle))
            caption.Children.Add(new TextBlock
            {
                Text = spec.Subtitle, FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)),
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0)
            });
        surface.Children.Add(caption);
        card.Content = ConsoleComponents.Raise(surface);
        card.GotKeyboardFocus += (_, _) => BringConsoleFocusIntoView(card);
        if (spec.Image?.Invoke() is { } source) SetHomeTileCardImage(image, source);
        if (spec.Friend is { } friend) DecorateFriendCard(surface, image, friend, HomeTileCardHeight);
        return card;
    }

    private static void SetHomeTileCardImage(Image image, ImageSource source)
    {
        image.Source = source;
        image.Visibility = Visibility.Visible;
    }

    private static ImageSource? LoadLocalBitmap(string? path, int decodePixelWidth)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is System.IO.IOException or UriFormatException or NotSupportedException
            or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { return null; }
    }

    // A game's own picture for a card: its background art, else its cover.
    private ImageSource? GameTileImage(Game game) =>
        ResolveArtwork(game.HeroArtworkSource, 720) ?? ResolveArtwork(game.ArtworkSource, 520);

    // ---- settings ----

    private static string HomeTileSettingTitle(HomeTileKind kind) => kind switch
    {
        HomeTileKind.Activity => "HomeTileSettingActivityTitle",
        HomeTileKind.Surprise => "HomeTileSettingSurpriseTitle",
        HomeTileKind.Friends => "HomeTileSettingFriendsTitle",
        _ => "HomeTileSettingNewsTitle"
    };

    private static string HomeTileSettingDescription(HomeTileKind kind) => kind switch
    {
        HomeTileKind.Activity => "HomeTileSettingActivityDescription",
        HomeTileKind.Surprise => "HomeTileSettingSurpriseDescription",
        HomeTileKind.Friends => "HomeTileSettingFriendsDescription",
        _ => "HomeTileSettingNewsDescription"
    };

    private void BuildHomeTileSettings(Panel page)
    {
        foreach (var kind in HomeTileOrder)
        {
            var captured = kind;
            AddSettingsToggle(page, "home-tile-" + kind.ToString().ToLowerInvariant(), HomeTileSettingTitle(kind),
                HomeTileSettingDescription(kind), IsHomeTileEnabled(kind), HomeTilePreferenceKey(kind), settings => settings,
                value => SetHomeTileEnabledAsync(captured, value), icon: HomeTileIconName(kind));
        }
        var pool = EffectiveSurprisePool;
        AddSettingsChoice(page, "home-surprise-pool", "HomeSurprisePoolTitle", "HomeSurprisePoolDescription",
            SurprisePoolLabel(pool), "Filtros",
            [
                (SurprisePoolSelector.Serialize(SurprisePool.Installed), SurprisePoolLabel(SurprisePool.Installed)),
                (SurprisePoolSelector.Serialize(SurprisePool.NotPlayed), SurprisePoolLabel(SurprisePool.NotPlayed)),
                (SurprisePoolSelector.Serialize(SurprisePool.All), SurprisePoolLabel(SurprisePool.All))
            ],
            value => SetSurprisePoolAsync(SurprisePoolSelector.Parse(value)),
            selectedId: SurprisePoolSelector.Serialize(pool));
        AddSettingsRow(page, "home-news-feeds", "HomeNewsFeedsTitle", "HomeNewsFeedsDescription", "Streaming", null, null, () =>
        {
            PrepareNewsPage();
            _newsManaging = true;
            Go(NewsScreen);
        });
    }

    // ---- input ----

    private bool HandleHomeTileInput(FrameworkElement? focused, ControllerAction action)
    {
        if (_screen != "Inicio" || _detail is not null || focused is not Button button) return false;
        if (_homeTiles.Contains(button))
        {
            if (action != ControllerAction.Down) return false;
            // Down reaches the strip; with nothing in it, Down stays on the tile
            if (_homeTileCards.FirstOrDefault(card => card.IsVisible && card.IsEnabled) is { } first)
            {
                first.Focus();
                BringConsoleFocusIntoView(first);
            }
            return true;
        }
        var index = _homeTileCards.IndexOf(button);
        if (index < 0) return false;
        switch (action)
        {
            case ControllerAction.Left or ControllerAction.Right:
                var next = Math.Clamp(index + (action == ControllerAction.Right ? 1 : -1), 0, _homeTileCards.Count - 1);
                if (next != index && _homeTileCards[next].Focus()) BringConsoleFocusIntoView(_homeTileCards[next]);
                return true;
            case ControllerAction.Up:
                if (!FocusHomeRailSelection() && _homeTiles.FirstOrDefault() is { } tile) tile.Focus();
                return true;
            case ControllerAction.Down:
                return true;
            default:
                return false;
        }
    }

    // ---- the picture behind the pages of the panels ----

    // Shows a picture behind the page (a game's art, an article's picture), fading from the one before; null leaves the plain background.
    private void ShowHomePageBackground(ImageSource? source)
    {
        var generation = ++_previewArtworkGeneration;
        _previewArtworkCandidates = [];
        _previewArtworkCandidateIndex = -1;
        if (source is null)
        {
            _previewArtworkPending = false;
            ClearOutgoingGameBackground();
            _background.Source = null;
            _previewArtworkPresentation = MetadataImagePresentation.Standard with { Scrim = 0 };
            UpdateAmbientBackground();
            return;
        }
        void Show()
        {
            if (_closed || generation != _previewArtworkGeneration) return;
            _previewArtworkPending = false;
            if (MotionEnabled && _background.Visibility == Visibility.Visible && _background.Source is not null)
            {
                _outgoingGameBackground.Source = _background.Source;
                _outgoingGameBackground.RenderTransformOrigin = _background.RenderTransformOrigin;
                _outgoingGameBackground.RenderTransform = _background.RenderTransform.CloneCurrentValue();
                _outgoingGameBackground.Opacity = _background.Opacity;
                _outgoingGameBackground.Visibility = Visibility.Visible;
            }
            _background.Source = source;
            _previewArtworkPresentation = MetadataImagePresentation.Standard with { Scrim = 0 };
            _background.RenderTransformOrigin = new Point(.5, .5);
            _background.RenderTransform = new ScaleTransform(1, 1);
            UpdateAmbientBackground();
            AnimateGamePreview();
        }
        if (source is BitmapImage { IsDownloading: true } downloading)
        {
            _previewArtworkPending = true;
            downloading.DownloadCompleted += (_, _) => Show();
        }
        else Show();
    }
}
