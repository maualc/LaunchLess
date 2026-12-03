using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

// The page of a game: its title or cover, the actions, the facts and the description in a first screen, and below it
// bands of screenshots, progress, and similar games from the library and from the offers. The art of the game stays behind
// the page while the bands glide up as the focus goes down into them.
public sealed partial class ControllerWindow
{
    private const double GameCarouselSelectionScale = 1.07;

    // A band is a row of the page the focus moves through: the buttons of the first screen, or a row of cards.
    private sealed class GameBand(string key, FrameworkElement anchor)
    {
        public string Key { get; } = key;
        // The page glides so that the anchor (the band's heading) sits at the top of the window.
        public FrameworkElement Anchor { get; } = anchor;
        public List<FrameworkElement> Items { get; } = [];
        public ScrollViewer? Scroller { get; set; }
        public int SelectedIndex { get; set; }
    }

    private readonly List<GameBand> _gameBands = [];
    private StackPanel? _gamePage;
    private GameBand? _gameFocusedBand;
    private CancellationTokenSource? _gamePageCancellation;
    private TextBlock? _detailPlaytimeValue;
    private TextBlock? _detailLastPlayedValue;
    private Action<GameCopy?>? _updateDetailAchievementsCopy;

    private bool GamePageActive => _detail is not null && !_achievementPage;

    private void CancelGamePageWork()
    {
        StopGameTrailerTimers();
        var cancellation = _gamePageCancellation;
        _gamePageCancellation = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        _gameBands.Clear();
        _gameFocusedBand = null;
        _gamePage = null;
        _gameSlot = null;
        _gameIdentity = null;
        _gameMetaTitle = null;
        _gameDescriptionScroll = null;
        _descriptionPageScroller = null;
        _detailTrailerHost = null;
        _detailPlaytimeValue = null;
        _detailLastPlayedValue = null;
        _updateDetailAchievementsCopy = null;
        _gameTrailerReady = false;
        _gameTrailerDelayElapsed = false;
        _gameTrailerRevealed = false;
    }

    private void RenderGameDetails(Game game)
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        _vm.YouTubeTrailers.SelectGame(game.Id);
        PreviewGame(game);
        var generation = ++_detailsRenderGeneration;
        _detailPrimaryButton = null;
        var actionCopies = GetGameActionCopies(game);
        if (_detailPlayCopyId is null || actionCopies.All(copy => copy.Id != _detailPlayCopyId))
            _detailPlayCopyId = ChoosePlayCopy(game)?.Id;
        var selectedCopy = actionCopies.FirstOrDefault(copy => copy.Id == _detailPlayCopyId);
        var cancellation = _gamePageCancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        bool Current() => !_closed && !cancellation.IsCancellationRequested && GamePageActive
            && _detail?.Id == game.Id && generation == _detailsRenderGeneration;

        var page = new StackPanel { Margin = new Thickness(22, 6, 22, 72) };
        _gamePage = page;
        page.AddHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.NewFocus is FrameworkElement item) OnGamePageFocus(item);
        }), true);
        page.AddHandler(System.Windows.Input.Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.NewFocus is not DependencyObject next || !IsInside(next, page)) ResetGameCarouselSelection();
        }), true);

        page.Children.Add(BuildGameHero(game, actionCopies, selectedCopy, generation, Current, cancellation.Token));
        AddGameScreenshotsBand(page, game, Current, cancellation.Token);
        AddGameAchievementsBand(page, game, actionCopies.Count > 1 ? selectedCopy : null);
        AddGameNewsBand(page, game, Current, cancellation.Token);
        AddGameSimilarLibraryBand(page, game);
        AddGameSimilarOffersBand(page, game, Current, cancellation.Token);
        _body.Children.Add(page);

        var firstFocus = _detailPrimaryButton is { IsEnabled: true } ? _detailPrimaryButton
            : _gameBands.FirstOrDefault()?.Items.FirstOrDefault(item => item.IsEnabled);
        if (_restoreDetailAchievementFocus)
        {
            _restoreDetailAchievementFocus = false;
            var progress = _gameBands.FirstOrDefault(band => band.Key == "progress")?.Items.FirstOrDefault();
            if (progress is not null) firstFocus = progress;
        }
        if (firstFocus is not null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (Current() && _modal is null && !firstFocus.Focus()) _detailPrimaryButton?.Focus();
        }));
        StartGameTrailerTimer();
        ScheduleSteamTrailerPreview(game, selectedCopy);
    }

    private static TextBlock GameText(string value, double size, bool muted = false, FontWeight? weight = null, bool translate = false)
    {
        var text = new TextBlock
        {
            Text = translate ? LocalizationService.Translate(value) : value, FontSize = size,
            TextWrapping = TextWrapping.Wrap, FontWeight = weight ?? FontWeights.Normal
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, muted ? "MutedBrush" : "TextBrush");
        return text;
    }

    private static TextBlock GameBandHeading(string source)
    {
        var heading = GameText(source, 23, weight: FontWeights.SemiBold, translate: true);
        heading.Margin = new Thickness(4, 0, 0, 2);
        return heading;
    }

    private static Border GameChip(string text)
    {
        var chip = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 3, 10, 4), Margin = new Thickness(0, 0, 8, 8), Child = GameText(text, 14) };
        chip.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        return chip;
    }

    // A small caption over a value, in the way of the facts of the page.
    private static string FormatGameDetailLastPlayed(DateTimeOffset? lastPlayedAtUtc) =>
        lastPlayedAtUtc is { } played ? played.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture) : "—";

    private static StackPanel GameFact(string caption, UIElement value)
    {
        var fact = new StackPanel { Margin = new Thickness(0, 0, 34, 10) };
        var label = GameText(caption, 12, muted: true, weight: FontWeights.SemiBold, translate: true);
        label.Text = label.Text.ToUpper(CultureInfo.CurrentCulture);
        fact.Children.Add(label);
        if (value is FrameworkElement element) element.Margin = new Thickness(0, 3, 0, 0);
        fact.Children.Add(value);
        return fact;
    }

    private void StyleGamePageButton(Button button, bool primary)
    {
        button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "ConsoleKeyboardKey");
        button.SetResourceReference(ForegroundProperty, primary ? "AccentTextBrush" : "TextBrush");
        button.MinHeight = 58;
        button.FontSize = 22;
        button.Margin = new Thickness(0, 0, 12, 12);
        button.Padding = new Thickness(18, 8, 18, 8);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
    }

    private FrameworkElement BuildGameHero(Game game, IReadOnlyList<GameCopy> actionCopies, GameCopy? selectedCopy,
        int generation, Func<bool> current, CancellationToken token)
    {
        var slotWidth = Math.Clamp(Width * .22, 320, 480);
        var videoHeight = Math.Round(slotWidth * 9 / 16);
        var identityHeight = Height < 900 ? 128d : 150d;
        var hero = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = Math.Max(480, Math.Min(Width * .52, 900)) };

        // The title or the cover fills the top-left slot; a few seconds later the trailer takes its place, small, in the same corner.
        var slot = new Grid { Height = identityHeight, MinWidth = slotWidth, HorizontalAlignment = HorizontalAlignment.Left };
        var identity = new Grid { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
        var coverBlock = new Grid { VerticalAlignment = VerticalAlignment.Top };
        coverBlock.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        coverBlock.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var cover = new Border { Width = 110, Height = 146, ClipToBounds = true, BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 18, 0) };
        cover.SetResourceReference(BackgroundProperty, "RaisedBrush");
        cover.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var coverContent = new Grid();
        var initials = RawText(game.Initials, 30);
        initials.HorizontalAlignment = HorizontalAlignment.Center;
        initials.VerticalAlignment = VerticalAlignment.Center;
        coverContent.Children.Add(initials);
        var coverImage = CreateConsoleCover(512, game);
        coverContent.Children.Add(coverImage);
        cover.Child = coverContent;
        coverBlock.Children.Add(cover);
        var title = GameText(game.Title, 36, weight: FontWeights.SemiBold);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.MaxHeight = 140;
        Grid.SetColumn(title, 1);
        coverBlock.Children.Add(title);
        identity.Children.Add(coverBlock);

        var logoSource = GetPreviewLogoSource(game);
        if (logoSource is null && _homeMediaSteamIds.TryGetValue(game.Id, out var steamId))
            logoSource = GetPreviewLogoSource(game with { MediaSteamAppId = steamId });
        Image? activeLogo = null;
        void AttachLogo(string resolvedLogoSource, ImageSource resolvedArtwork)
        {
            var logo = new Image
            {
                Stretch = Stretch.Uniform, Height = identityHeight - 30, MaxWidth = slotWidth * 1.25,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed
            };
            identity.Children.Add(logo);
            void ShowLogo()
            {
                if (!current() || resolvedArtwork is not BitmapSource bitmap || bitmap.PixelWidth <= 1 || bitmap.PixelHeight <= 1) return;
                if (activeLogo is not null) identity.Children.Remove(activeLogo);
                activeLogo = logo;
                logo.Source = PrepareHomeLogo(resolvedLogoSource, resolvedArtwork);
                coverBlock.Visibility = Visibility.Collapsed;
                logo.Visibility = Visibility.Visible;
                AnimateHomeGameLogo(logo);
            }
            if (resolvedArtwork is BitmapImage { IsDownloading: true } downloading) downloading.DownloadCompleted += (_, _) => ShowLogo();
            else ShowLogo();
        }
        if (logoSource is not null && ResolveArtwork(logoSource, 700) is { } artwork)
            AttachLogo(logoSource, artwork);
        else if (!game.IsUserAdded && logoSource is null && _mediaGalleryService is { } logoGallery && !logoGallery.IsTitleLogoKnownAbsent(game))
            _ = LoadGamePageTitleLogoAsync(game, logoGallery, AttachLogo, current, token);
        if (MediaGalleryService.NeedsUserAddedSteamArtwork(game))
        {
            async Task UpdateArtworkAsync()
            {
                var updated = await LoadConsoleUserAddedSteamArtworkAsync(game, selectedCopy, token);
                if (!current() || ReferenceEquals(updated, game)) return;
                updated = ApplyResolvedConsoleArtwork(updated);
                coverImage.Sources = updated.ArtworkCandidates.ToArray();
                var updatedLogo = GetPreviewLogoSource(updated);
                if (updatedLogo != logoSource && updatedLogo is not null && ResolveArtwork(updatedLogo, 700) is { } logo)
                    AttachLogo(updatedLogo, logo);
            }
            _ = Safe(UpdateArtworkAsync);
        }
        slot.Children.Add(identity);

        var host = new Border
        {
            Width = slotWidth, Height = videoHeight, CornerRadius = new CornerRadius(4), ClipToBounds = true, Background = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Opacity = 0, IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0, 0), RenderTransform = new ScaleTransform(.96, .96)
        };
        slot.Children.Add(host);
        _gameSlot = slot; _gameIdentity = identity; _detailTrailerHost = host; _gameVideoHeight = videoHeight; _gameIdentityHeight = identityHeight;
        hero.Children.Add(slot);

        // Who made it and where it lives; the title joins them once the trailer has replaced it.
        var meta = new StackPanel { Margin = new Thickness(2, 10, 0, 0) };
        _gameMetaTitle = GameText(game.Title, 24, weight: FontWeights.SemiBold);
        _gameMetaTitle.Visibility = Visibility.Collapsed;
        meta.Children.Add(_gameMetaTitle);
        var company = GameText("", 17, muted: true);
        company.Visibility = Visibility.Collapsed;
        company.Margin = new Thickness(0, 0, 0, 4);
        meta.Children.Add(company);
        meta.Children.Add(GameSourcesLine(game));
        if (FriendsPlayingLine(game) is { } friendsLine) meta.Children.Add(friendsLine);
        hero.Children.Add(meta);

        var actionsBand = new GameBand("actions", slot);
        var actions = new WrapPanel { Margin = new Thickness(0, 20, 0, 0) };
        var partialSupportNotice = _partial ? Text("Esta copia puede requerir teclado o ratón.", 17) : null;
        if (partialSupportNotice is not null) partialSupportNotice.Visibility = Visibility.Collapsed;
        if (selectedCopy is not null)
        {
            _detailPrimaryButton = AsyncButton(InitialActionLabel(selectedCopy), () => RunDetailPrimaryActionAsync(game, generation));
            var capability = _gameInstall.GetActionCapability(selectedCopy);
            _detailPrimaryButton.IsEnabled = capability.Available || !string.IsNullOrWhiteSpace(capability.Reason);
            _detailPrimaryButton.ToolTip = LocalizationService.Translate(capability.Reason);
            _detailPrimaryButton.Tag = "console-play";
            StyleGamePageButton(_detailPrimaryButton, primary: true);
            _detailPrimaryButton.MinWidth = 200;
            actions.Children.Add(_detailPrimaryButton);
            actionsBand.Items.Add(_detailPrimaryButton);
            _ = RefreshDetailActionAsync(game, selectedCopy, generation);
        }
        Button options = null!;
        options = Button("Opciones del juego", () => ShowGameOptions(game, options));
        options.Tag = "console-game-options";
        StyleGamePageButton(options, primary: false);
        actions.Children.Add(options);
        actionsBand.Items.Add(options);

        var favoriteLabel = game.IsFavorite ? "Quitar de favoritos" : "Añadir a favoritos";
        var favorite = Button(favoriteLabel, () => _ = Safe(() => ToggleDetailFavoriteAsync(game, generation)));
        // As on Home, the heart has no background of its own: only the heart, and the round frame of the focus around it.
        favorite.SetResourceReference(StyleProperty, "ConsoleHomeFavoriteButton");
        favorite.Tag = "console-home-favorite";
        favorite.Width = favorite.MinWidth = 58;
        favorite.Height = favorite.MinHeight = 58;
        favorite.Margin = new Thickness(0, 0, 12, 12);
        favorite.Padding = new Thickness(0);
        favorite.Content = new Border
        {
            Width = 58, Height = 58, CornerRadius = new CornerRadius(29), Background = Brushes.Transparent,
            Child = new System.Windows.Shapes.Path
            {
                Data = ControllerIcons.FavoriteGeometry, Width = 26, Height = 26, Stretch = Stretch.Uniform,
                Stroke = ControllerIcons.FavoriteBrush, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Fill = game.IsFavorite ? ControllerIcons.FavoriteBrush : Brushes.Transparent
            }
        };
        AutomationProperties.SetName(favorite, LocalizationService.Translate(favoriteLabel));
        AutomationProperties.SetHelpText(favorite, LocalizationService.Translate("Añade o quita este juego de tus favoritos."));
        actions.Children.Add(favorite);
        actionsBand.Items.Add(favorite);

        TextBlock? provenanceValue = null;
        if (actionCopies.Count > 1)
        {
            var copyOptions = actionCopies.Select(copy => (copy.Id.ToString(CultureInfo.InvariantCulture), copy.DisplayLabel)).ToArray();
            var selector = CreateConsoleValueSelector("detail-copy", "Copia", "Elige qué copia instalar o iniciar.", "Biblioteca",
                selectedCopy?.Id.ToString(CultureInfo.InvariantCulture) ?? copyOptions[0].Item1, copyOptions, value =>
            {
                var selected = actionCopies.FirstOrDefault(copy => copy.Id.ToString(CultureInfo.InvariantCulture) == value);
                if (selected is null) return;
                _detailPlayCopyId = selected.Id;
                if (_detailPlaytimeValue is not null) _detailPlaytimeValue.Text = selected.PlaytimeLabel;
                if (_detailLastPlayedValue is not null) _detailLastPlayedValue.Text = FormatGameDetailLastPlayed(selected.LastPlayedAtUtc);
                if (provenanceValue is not null) provenanceValue.Text = $"{selected.ProvenanceBadgeText} · {selected.WillLaunchWithClientText}";
                if (Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements(selected.Store))
                    _ = Safe(() => _store.SetPreferenceAsync(AchievementCopyPreference(game.Id), selected.Id.ToString(CultureInfo.InvariantCulture), token));
                _updateDetailAchievementsCopy?.Invoke(selected);
                ScheduleSteamTrailerPreview(game, selected);
                _ = RefreshDetailActionAsync(game, selected, generation);
                if (partialSupportNotice is not null) _ = RefreshPartialSupportNoticeAsync(game, selected, generation, partialSupportNotice);
            }, compact: true);
            selector.Row.SetResourceReference(StyleProperty, "ConsoleKeyboardKey");
            selector.Row.HorizontalAlignment = HorizontalAlignment.Left;
            selector.Row.Margin = new Thickness(0, 0, 12, 12);
            selector.Row.MinHeight = 58;
            selector.Row.Padding = new Thickness(16, 5, 12, 5);
            actions.Children.Add(selector.Row);
            actionsBand.Items.Add(selector.Row);
        }
        hero.Children.Add(actions);
        if (partialSupportNotice is not null)
        {
            hero.Children.Add(partialSupportNotice);
            _ = RefreshPartialSupportNoticeAsync(game, selectedCopy, generation, partialSupportNotice);
        }
        _gameBands.Add(actionsBand);

        var facts = new WrapPanel { Margin = new Thickness(2, 12, 0, 0) };
        _detailPlaytimeValue = GameText(selectedCopy?.PlaytimeLabel ?? game.PlaytimeLabel, 18);
        _detailLastPlayedValue = GameText(FormatGameDetailLastPlayed(selectedCopy?.LastPlayedAtUtc ?? game.LastPlayedAtUtc), 18);
        facts.Children.Add(GameFact("Tiempo de juego", _detailPlaytimeValue));
        facts.Children.Add(GameFact("Última partida", _detailLastPlayedValue));
        if (selectedCopy is not null)
        {
            provenanceValue = GameText($"{selectedCopy.ProvenanceBadgeText} · {selectedCopy.WillLaunchWithClientText}", 18);
            facts.Children.Add(GameFact(LocalizationService.TranslateKey("CopyProvenanceLabel"), provenanceValue));
        }
        var release = GameText("—", 18);
        facts.Children.Add(GameFact("Lanzamiento", release));
        if (game.HasCompletionStatus)
            facts.Children.Add(GameFact(LocalizationService.TranslateKey("CompletionStatusLabel"), GameText(game.CompletionStatusLabel, 18)));
        var hltbText = GameText("", 18);
        var hltbFact = GameFact(LocalizationService.TranslateKey("HltbTitle"), hltbText);
        hltbFact.Visibility = Visibility.Collapsed;
        facts.Children.Add(hltbFact);
        _ = Safe(async () =>
        {
            var hltb = await _vm.HowLongToBeat.GetCachedAsync(game.Id, token);
            if (!current() || hltb is not { HasAnyEstimate: true }) return;
            hltbText.Text = hltb.CompactSummary;
            hltbFact.Visibility = Visibility.Visible;
        });
        // the store of the game is already named above the buttons
        hero.Children.Add(facts);

        var genres = new WrapPanel { Margin = new Thickness(2, 2, 0, 0) };
        hero.Children.Add(genres);

        var description = GameText(LocalizationService.Translate("Cargando descripción…"), 18);
        hero.Children.Add(CreateGameDescription(description, _bodyScroll));

        _ = LoadGamePageMetadataAsync(game, selectedCopy, company, release, genres, description, generation, current, token);
        return hero;
    }

    private const int GameDescriptionLines = 5;
    private const double GameDescriptionStickSpeed = 520; // pixels a second with the stick pushed all the way

    private ScrollViewer? _gameDescriptionScroll;
    private ScrollViewer? _descriptionPageScroller;
    private DateTime _gameStickSampleUtc;

    // The description shows five lines at most. A longer one scrolls inside its box with the right stick or the mouse wheel,
    // and never takes the focus: Up and Down keep moving through the page, so a long text does not hold back the bands below
    // it. A fade at the cut edge says there is more. The page it belongs to (the game page, the detail of an offer) scrolls
    // when the wheel finds the text at its end.
    private ScrollViewer CreateGameDescription(TextBlock description, ScrollViewer pageScroller)
    {
        var text = new ScrollViewer
        {
            Content = description, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false, Focusable = false, IsTabStop = false,
            PanningMode = PanningMode.VerticalOnly, Margin = new Thickness(2, 8, 0, 0)
        };
        AutomationProperties.SetName(text, LocalizationService.Translate("Descripción"));
        _gameDescriptionScroll = text;
        _descriptionPageScroller = pageScroller;
        (bool Top, bool Bottom, double Height) fade = default;
        void Refresh()
        {
            text.MaxHeight = Math.Ceiling(description.FontSize * description.FontFamily.LineSpacing) * GameDescriptionLines;
            var state = (Top: text.VerticalOffset > 1, Bottom: text.VerticalOffset < text.ScrollableHeight - 1, Height: text.ActualHeight);
            if (state == fade) return;
            fade = state;
            if (state.Height < 40 || !state.Top && !state.Bottom) { text.OpacityMask = null; return; }
            var edge = Math.Min(28, state.Height / 3) / state.Height;
            var mask = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(0, state.Height) };
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(state.Top ? (byte)0 : (byte)255, 0, 0, 0), 0));
            mask.GradientStops.Add(new GradientStop(Colors.Black, edge));
            mask.GradientStops.Add(new GradientStop(Colors.Black, 1 - edge));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(state.Bottom ? (byte)0 : (byte)255, 0, 0, 0), 1));
            mask.Freeze();
            text.OpacityMask = mask;
        }
        description.SizeChanged += (_, _) => Refresh();
        text.ScrollChanged += (_, _) => Refresh();
        // The wheel scrolls the text, two lines a notch, while it can and the page when it cannot (or has reached the end).
        text.PreviewMouseWheel += (_, e) =>
        {
            var line = Math.Ceiling(description.FontSize * description.FontFamily.LineSpacing);
            if (!ScrollGameDescription(-e.Delta / 120d * line * 2))
                pageScroller.ScrollToVerticalOffset(pageScroller.VerticalOffset - e.Delta);
            e.Handled = true;
        };
        return text;
    }

    // Moves the text of the description; false when it is already at that end (or has nothing to scroll to).
    private bool ScrollGameDescription(double pixels)
    {
        if (_gameDescriptionScroll is not { } text) return false;
        var target = Math.Clamp(text.VerticalOffset + pixels, 0, text.ScrollableHeight);
        if (Math.Abs(target - text.VerticalOffset) < .01) return false;
        text.ScrollToVerticalOffset(target);
        return true;
    }

    // The right stick scrolls the description while it is on the screen, wherever the focus is.
    private void ControllerGamePageSampled(ControllerSample sample)
    {
        var now = DateTime.UtcNow;
        if (_closed || !IsVisible || !IsActive || !(GamePageActive || OfferDetailActive) || _modal is not null
            || _gameDescriptionScroll is not { ScrollableHeight: > 1 } text)
        {
            _gameStickSampleUtc = default;
            return;
        }
        var elapsed = _gameStickSampleUtc == default ? 1d / 60 : Math.Clamp((now - _gameStickSampleUtc).TotalSeconds, .001, .08);
        _gameStickSampleUtc = now;
        var axis = BrowserAxis(sample.RightY);
        if (axis != 0 && IsGameDescriptionInView(text)) ScrollGameDescription(axis * GameDescriptionStickSpeed * elapsed);
    }

    // Once the page has glided down to a band, the description is out of sight and the stick leaves it alone.
    private bool IsGameDescriptionInView(ScrollViewer text)
    {
        var viewport = Descendants(_descriptionPageScroller ?? _bodyScroll).OfType<ScrollContentPresenter>().FirstOrDefault(item => item.IsVisible);
        if (!text.IsVisible || text.ActualHeight < 1 || viewport is null || viewport.ActualHeight <= 0) return false;
        try
        {
            var bounds = text.TransformToAncestor(viewport).TransformBounds(new Rect(text.RenderSize));
            var visible = Rect.Intersect(bounds, new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight));
            return !visible.IsEmpty && visible.Height > bounds.Height * .6;
        }
        catch (InvalidOperationException) { return false; }
    }

    // The stores the game is in, with their marks.
    private UIElement GameSourcesLine(Game game)
    {
        var line = GameText("", 17);
        var copies = game.SourceCopies.GroupBy(copy => copy.DisplayLabel, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        for (var index = 0; index < copies.Length; index++)
        {
            if (index > 0) line.Inlines.Add(new Run("  ·  "));
            if (HomeCopyLogo(copies[index], 21, Brushes.White) is { } logo)
                line.Inlines.Add(new InlineUIContainer(logo) { BaselineAlignment = BaselineAlignment.Center });
            line.Inlines.Add(new Run(copies[index].DisplayLabel));
        }
        return line;
    }

    private async Task LoadGamePageMetadataAsync(Game game, GameCopy? selectedCopy, TextBlock company, TextBlock release, WrapPanel genres,
        TextBlock description, int generation, Func<bool> current, CancellationToken token)
    {
        void Apply(GameMetadataSnapshot metadata)
        {
            var value = metadata.GetDisplayValue(GameMetadataField.Description);
            description.Text = value.Length > 0 ? value : LocalizationService.Translate("Descripción no disponible.");
            var companies = new[] { metadata.GetDisplayValue(GameMetadataField.Developers), metadata.GetDisplayValue(GameMetadataField.Publishers) }
                .Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.CurrentCultureIgnoreCase);
            company.Text = string.Join(" · ", companies);
            company.Visibility = string.IsNullOrWhiteSpace(company.Text) ? Visibility.Collapsed : Visibility.Visible;
            var date = metadata.GetDisplayValue(GameMetadataField.ReleaseDate);
            if (!string.IsNullOrWhiteSpace(date)) release.Text = date;
            genres.Children.Clear();
            foreach (var genre in Services.Offers.GameOfferSimilarity.ReadList(metadata.GetValue(GameMetadataField.Genres)).Take(6))
                genres.Children.Add(GameChip(genre));
        }

        try
        {
            var metadata = await Task.Run(() => _store.GetMetadataSnapshotAsync(game.Id, token), token);
            if (!current()) return;
            Apply(metadata);

            if (_offersMediaHandler is null && _mediaPolicySettings.Images.NetworkMode != Services.Media.MediaNetworkMode.Off)
            {
                var (enriched, _, imagesUpdated) = await _vm.EnrichGamePageMetadataWithMediaAsync(game, selectedCopy, metadata, token);
                if (current() && !ReferenceEquals(metadata, enriched))
                {
                    Apply(enriched);
                    if (imagesUpdated)
                    {
                        var updatedGame = game with
                        {
                            MetadataCoverPath = enriched.Images.GetValueOrDefault(MetadataImageRole.Cover)?.LocalPath ?? game.MetadataCoverPath,
                            MetadataBackgroundPath = enriched.Images.GetValueOrDefault(MetadataImageRole.Background)?.LocalPath ?? game.MetadataBackgroundPath,
                            MetadataIconPath = enriched.Images.GetValueOrDefault(MetadataImageRole.Icon)?.LocalPath ?? game.MetadataIconPath
                        };
                        ApplyPreviewArtwork(updatedGame, force: true);
                    }
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (current()) description.Text = LocalizationService.Translate("No se pudo cargar la descripción guardada.");
        }
    }

    // ---- moving through the page ----

    private static bool IsUsableGameItem(FrameworkElement item) => item is { IsEnabled: true, IsVisible: true, Focusable: true };

    private IEnumerable<GameBand> GameBandsWithItems() => _gameBands.Where(band => band.Items.Any(IsUsableGameItem));

    // Left and Right move along a band; Up and Down move to the neighbouring band, to the card it last had selected.
    private bool HandleGamePageInput(ControllerAction action, FrameworkElement? focused)
    {
        if (!GamePageActive || _modal is not null || focused is null || _gameBands.Count == 0
            || action is not (ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)) return false;
        var band = _gameBands.FirstOrDefault(candidate => candidate.Items.Contains(focused));
        if (band is null) return false;
        var items = band.Items.Where(IsUsableGameItem).ToList();
        var index = items.IndexOf(focused);
        if (action is ControllerAction.Left or ControllerAction.Right)
        {
            var next = index + (action == ControllerAction.Right ? 1 : -1);
            if (next >= 0 && next < items.Count) FocusGameItem(band, items[next]);
            return true;
        }
        var bands = GameBandsWithItems().ToList();
        var bandIndex = bands.IndexOf(band);
        var target = bandIndex + (action == ControllerAction.Down ? 1 : -1);
        if (target < 0)
        {
            FocusCurrentSection();
            return true;
        }
        if (target >= bands.Count) return true;
        var targetItems = bands[target].Items.Where(IsUsableGameItem).ToList();
        FocusGameItem(bands[target], targetItems[Math.Clamp(bands[target].SelectedIndex, 0, targetItems.Count - 1)]);
        return true;
    }

    private void FocusGameItem(GameBand band, FrameworkElement item)
    {
        band.SelectedIndex = Math.Max(0, band.Items.Where(IsUsableGameItem).ToList().IndexOf(item));
        if (item.Focus()) BringGamePageIntoView(item);
    }

    private void OnGamePageFocus(FrameworkElement item)
    {
        var band = _gameBands.FirstOrDefault(candidate => candidate.Items.Contains(item));
        if (band is null) { ResetGameCarouselSelection(); return; }
        if (!ReferenceEquals(_gameFocusedBand, band)) ResetGameCarouselSelection();
        _gameFocusedBand = band;
        band.SelectedIndex = Math.Max(0, band.Items.Where(IsUsableGameItem).ToList().IndexOf(item));
        if (band.Scroller is not null) SetGameCarouselSelection(band, item);
        // whichever way the focus got there (controller, keys or pointer), the page follows it
        BringGamePageIntoView(item);
    }

    private void ResetGameCarouselSelection()
    {
        if (_gameFocusedBand is { Scroller: not null } band) SetGameCarouselSelection(band, null);
        _gameFocusedBand = null;
    }

    // The focused card grows a little and its neighbours make room, as in the shelves of the offers.
    private void SetGameCarouselSelection(GameBand band, FrameworkElement? selected)
    {
        var cards = band.Items;
        var selectedIndex = selected is null ? -1 : cards.IndexOf(selected);
        var scale = selected is not null && _accessibilitySettings.FocusCoverZoom ? GameCarouselSelectionScale : 1;
        var selectedWidth = selected is null ? 0
            : selected.ActualWidth > 0 ? selected.ActualWidth
            : double.IsFinite(selected.Width) ? selected.Width : 0;
        var extraWidth = selectedWidth * (scale - 1);
        var anchor = selectedIndex == 0 ? 0 : selectedIndex == cards.Count - 1 ? 1 : .5;
        for (var index = 0; index < cards.Count; index++)
        {
            var card = cards[index];
            var offset = selectedIndex < 0 || index == selectedIndex ? 0
                : index < selectedIndex ? -extraWidth * anchor : extraWidth * (1 - anchor);
            var cardAnchor = index == 0 ? 0 : index == cards.Count - 1 ? 1 : .5;
            card.RenderTransformOrigin = new Point(cardAnchor, .5);
            Panel.SetZIndex(card, index == selectedIndex ? 5 : 0);
            AnimateCover(card, index == selectedIndex ? scale : 1, offset, index == selectedIndex ? 0 : 160);
        }
    }

    // The first screen sits at the top; a band glides up until its heading is at the top, and a card of a long row
    // slides into view along it.
    private void BringGamePageIntoView(FrameworkElement item)
    {
        var band = _gameBands.FirstOrDefault(candidate => candidate.Items.Contains(item));
        if (band is null || _gamePage is not { } page || !item.IsDescendantOf(page)) return;
        if (band.Scroller is { } scroller && scroller.Content is FrameworkElement row && item.IsDescendantOf(row))
        {
            var bounds = item.TransformToAncestor(row).TransformBounds(new Rect(item.RenderSize));
            var margin = 14d;
            var target = scroller.HorizontalOffset;
            if (bounds.Left - margin < target) target = bounds.Left - margin;
            else if (bounds.Right + margin > target + scroller.ViewportWidth) target = bounds.Right + margin - scroller.ViewportWidth;
            AnimateOfferScroll(scroller, Math.Max(0, target), horizontal: true);
        }
        var first = band.Key == "actions";
        var top = first ? 0 : band.Anchor.TransformToAncestor(page).Transform(new Point()).Y - 16;
        AnimateOfferScroll(_bodyScroll, Math.Min(Math.Max(0, top), ContentEndScrollLimit(_bodyScroll, page)), horizontal: false);
    }

    // The furthest a page of bands may glide: until its last band sits at the foot of the view, never past it into the empty
    // space below. A page that fits whole stays where it is.
    private static double ContentEndScrollLimit(ScrollViewer scroller, FrameworkElement page)
    {
        if (scroller.Content is not Visual content || !page.IsDescendantOf(content)) return double.MaxValue;
        var bottom = page.TransformToAncestor(content).Transform(new Point(0, page.ActualHeight)).Y;
        return Math.Max(0, bottom + 16 - scroller.ViewportHeight);
    }

    // A row of cards that scrolls sideways as the focus moves along it. The wheel scrolls the page that holds it (the page of a game
    // by default), not the row.
    private ScrollViewer CreateGameCarousel(StackPanel row, double height, ScrollViewer? pageScroller = null)
    {
        var scroller = new ScrollViewer
        {
            Content = row, Height = height, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false,
            Focusable = false, IsTabStop = false, PanningMode = PanningMode.HorizontalOnly
        };
        scroller.PreviewMouseWheel += (_, e) =>
        {
            var page = pageScroller ?? _bodyScroll;
            page.ScrollToVerticalOffset(page.VerticalOffset - e.Delta);
            e.Handled = true;
        };
        return scroller;
    }

    private async Task LoadGamePageTitleLogoAsync(Game game, Services.Media.MediaGalleryService gallery,
        Action<string, ImageSource> attachLogo, Func<bool> current, CancellationToken token)
    {
        try
        {
            var path = await gallery.FindTitleLogoAsync(game, token);
            if (!current() || string.IsNullOrWhiteSpace(path)) return;
            if (ResolveArtwork(path, 700) is { } artwork) attachLogo(path, artwork);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ControllerWindow.GamePage", "ControllerWindow.GamePage suppressed exception", diagnosticError); }
    }
}
