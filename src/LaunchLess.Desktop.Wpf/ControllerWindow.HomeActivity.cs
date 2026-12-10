using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

// Activity: what the profile has been playing. A panel under the rail (this week's games and the ones played last) and a page.
// The page keeps a fixed header (the game in focus at the left: its title picture, platform, hours and achievements; the totals
// at the right) over rows of covers: played last, most played, one row per genre and the games not played yet. Two rows show at
// a time; the rows slide sideways to keep the focused cover in view and glide up and down only when the focus leaves them.
public sealed partial class ControllerWindow
{
    private const int ActivityPanelCards = 4;
    private const int ActivityArtDelayMilliseconds = 220;
    private const double ActivityEdge = 72;
    private const double ActivityCardGap = 12;
    private const int ActivityRowsShown = 2;

    private sealed record ActivityRow(string Key, string Title, IReadOnlyList<Game> Games, Func<Game, string> Caption);

    private readonly Dictionary<Button, Game> _activityCards = [];
    private readonly ConsoleCardRows _activityRows = new();
    private readonly Dictionary<long, string?> _activityAchievementText = [];
    private IReadOnlyDictionary<long, IReadOnlyList<string>>? _activityGenres;
    private long _activityGenresKey;
    private int _activityGenresGeneration;
    private IReadOnlyList<Game>? _activityAllGames;
    private long _activityAllGamesRevision = -1;
    private int _activityAllGamesGeneration;
    private HomeActivitySummary? _activitySummary;
    private StackPanel? _activityInfo;
    private FrameworkElement? _activityRowsHost;
    private Game? _activityCalloutGame;
    private DispatcherTimer? _activityArtTimer;
    private string? _homePageFocusTag;
    private double _activityHeaderHeight, _activityEstimatedWidth;
    private bool _activityFollowActive;
    private long _activityFollowUntil;

    private static string ActivityHoursLabel(long seconds) => seconds >= 3600
        ? ((long)TimeSpan.FromSeconds(seconds).TotalHours).ToString("N0", CultureInfo.CurrentCulture) + " h"
        : seconds > 0 ? Math.Max(1, seconds / 60).ToString(CultureInfo.CurrentCulture) + " min" : "0 h";

    private static string ActivityAgoLabel(DateTimeOffset? when)
    {
        if (when is not { } value) return LocalizationService.TranslateKey("ActivityAgoNever");
        var days = (DateTime.Now.Date - value.ToLocalTime().Date).Days;
        if (days <= 0) return LocalizationService.TranslateKey("ActivityAgoToday");
        if (days == 1) return LocalizationService.TranslateKey("ActivityAgoYesterday");
        if (days < 7) return LocalizationService.FormatKey("ActivityAgoDays", days);
        return value.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    // ---- the panel under the rail ----

    private IReadOnlyList<Game> ActivityLibraryGames()
    {
        EnsureActivityLibrary();
        if (_activityAllGames is { Count: > 0 } loaded && _activityAllGamesRevision == _libraryRevision) return loaded;
        var viewModelGames = _vm.OfferLinkCandidates;
        return viewModelGames.Count > _games.Count ? viewModelGames : _games;
    }

    private void EnsureActivityLibrary()
    {
        if (_activityAllGames is not null && _activityAllGamesRevision == _libraryRevision) return;
        var revision = _libraryRevision;
        var generation = ++_activityAllGamesGeneration;
        _ = Safe(async () =>
        {
            try
            {
                var all = await Task.Run(() => _store.GetGamesAsync("", "all", Infrastructure.LibraryStore.AllCollectionsId, _discoveryCancellation.Token),
                    _discoveryCancellation.Token);
                if (_closed || generation != _activityAllGamesGeneration) return;
                var visible = all.Where(game => !game.IsHidden).ToArray();
                _activityAllGames = visible;
                _activityAllGamesRevision = revision;
                if (_screen == ActivityScreen && _detail is null && _modal is null) Render();
                else if (ShowingHome && _focusedHomeTile == HomeTileKind.Activity) RefreshHomeTilePanel();
            }
            catch (OperationCanceledException) { }
        });
    }

    private HomeTileContent BuildActivityTileContent()
    {
        EnsureActivityGenres();
        var summary = HomeActivitySummary.Build(ActivityLibraryGames(), DateTimeOffset.UtcNow, _vm.ActivityResumeAfterDays);
        var week = summary.GamesThisWeek;
        var headline = week == 0 ? LocalizationService.TranslateKey("ActivityHeadlineNone")
            : week == 1 ? LocalizationService.TranslateKey("ActivityHeadlineOne")
            : LocalizationService.FormatKey("ActivityHeadlineMany", week);
        var about = summary.TotalPlaytimeSeconds < 3600
            ? LocalizationService.TranslateKey("ActivityAboutEmpty")
            : LocalizationService.FormatKey("ActivityAboutTotal", ActivityHoursLabel(summary.TotalPlaytimeSeconds));
        if (summary.TotalPlaytimeSeconds >= 3600 && summary.TopGame is { } top)
            about += " " + LocalizationService.FormatKey("ActivityAboutMost", top.Title, Game.FormatDuration(top.PlaytimeSeconds));
        if (summary.PlayedLast.Count > 0) about += " " + LocalizationService.TranslateKey("ActivityAboutDown");
        var stats = new List<(string Value, string Label)>
        {
            (week == 1 ? LocalizationService.TranslateKey("ActivityStatGamesOne") : LocalizationService.FormatKey("ActivityStatGames", week), LocalizationService.TranslateKey("ActivityStatWeek")),
            (ActivityHoursLabel(summary.TotalPlaytimeSeconds), LocalizationService.TranslateKey("ActivityStatTime")),
            (summary.GamesTotal.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("ActivityStatLibrary"))
        };
        var cards = summary.PlayedLast.Take(ActivityPanelCards).Select(game => new HomeTileCardSpec(
            game.Title, ActivityAgoLabel(game.LastPlayedAtUtc), "Actividad", () => GameTileImage(game),
            () => { _homePageFocusTag = null; OpenGameDetails(game); })).ToArray();
        return new HomeTileContent(headline, about, stats, cards);
    }

    // ---- the genres of the games, read once from the metadata ----

    private void EnsureActivityGenres()
    {
        var ids = _games.Select(game => game.Id).Distinct().ToArray();
        if (ids.Length == 0) return;
        var key = ids.Length * 1_000_003L + ids.Sum();
        if (_activityGenres is not null && key == _activityGenresKey) return;
        var generation = ++_activityGenresGeneration;
        _ = Safe(async () =>
        {
            try
            {
                var genres = new Dictionary<long, IReadOnlyList<string>>();
                foreach (var batch in ids.Chunk(400))
                {
                    var snapshots = await Task.Run(() => _store.GetMetadataSnapshotsAsync(batch, _discoveryCancellation.Token), _discoveryCancellation.Token);
                    foreach (var (id, snapshot) in snapshots)
                        if (GameDiscoveryService.ParseNames(snapshot.GetValue(GameMetadataField.Genres)) is { Count: > 0 } names) genres[id] = names;
                }
                if (_closed || generation != _activityGenresGeneration) return;
                var changed = _activityGenres is null || !_activityGenres.Keys.OrderBy(id => id).SequenceEqual(genres.Keys.OrderBy(id => id));
                _activityGenres = genres;
                _activityGenresKey = key;
                // the page is open and has rows to add: it is built again where the focus is
                if (changed && _screen == ActivityScreen && _detail is null && _modal is null) Render();
            }
            catch (OperationCanceledException) { }
        });
    }

    // ---- the page ----

    private void InitializeActivityPage()
    {
        _activityRows.MotionEnabled = () => MotionEnabled;
        _activityRows.Follow = BeginActivityFollow;
        _activityRows.Edge = ActivityEdge;
        _activityRows.Gap = ActivityCardGap;
        _activityRows.RowsShown = ActivityRowsShown;
        _activityRows.HostWidth = () => _activityRowsHost?.ActualWidth ?? 0;
    }

    private void RenderActivityPage()
    {
        CancelActivityArt();
        StopActivityFollow();
        _activityCards.Clear();
        _activityRows.Clear();
        _activityInfo = null;
        _activityCalloutGame = null;
        EnsureActivityGenres();
        var activityGames = ActivityLibraryGames();
        var summary = _activitySummary = HomeActivitySummary.Build(activityGames, DateTimeOffset.UtcNow, _vm.ActivityResumeAfterDays);
        var generation = _generation;

        var definitions = new List<ActivityRow>();
        if (summary.PlayedLast.Count > 0)
            definitions.Add(new("last", LocalizationService.TranslateKey("ActivityRowLast"), summary.PlayedLast, game => ActivityAgoLabel(game.LastPlayedAtUtc)));
        if (summary.MostPlayed.Count > 0)
            definitions.Add(new("most", LocalizationService.TranslateKey("ActivityRowMost"), summary.MostPlayed, game => Game.FormatDuration(game.PlaytimeSeconds)));
        if (_activityGenres is not null)
            foreach (var genre in ActivityGenres.Build(activityGames, _activityGenres))
                definitions.Add(new("genre:" + genre.Name.ToLowerInvariant(), genre.Name, genre.Games, ActivityGameCaption));
        if (summary.StillWaiting.Count > 0)
            definitions.Add(new("waiting", LocalizationService.TranslateKey("ActivityRowWaiting"), summary.StillWaiting, ActivityGameCaption));

        if (definitions.Count == 0)
        {
            _body.Children.Add(RawText(LocalizationService.TranslateKey("ActivityPageEmpty"), 21));
            ShowHomePageBackground(null);
            FocusFirst(_body);
            return;
        }

        // the header and two rows share the page: a short window gets a smaller header and smaller covers
        var viewport = LibraryViewportHeight;
        var pageWidth = Math.Max(480, (_bodyScroll.ViewportWidth > 0 ? _bodyScroll.ViewportWidth : Width - 80) - FocusOutlineClearance * 2);
        _activityEstimatedWidth = pageWidth;
        _activityRows.EstimatedWidth = pageWidth;
        _activityHeaderHeight = Math.Clamp(viewport * .24, 108, 210);
        // (a little room is left under the last row, so the frame around a cover is not cut)
        var rowsHeight = viewport - _activityHeaderHeight - 8;
        // two rows show in full, and the heading and the top of the covers of the third peek in from below
        const double headingHeight = 28, captionHeight = 20;
        var cardHeight = ConsoleCardRows.CardHeightFor(rowsHeight, ActivityRowsShown, headingHeight, captionHeight, 96, 260);
        _activityRows.Pitch = ConsoleCardRows.PitchFor(cardHeight, headingHeight, captionHeight);
        var cardWidth = Math.Round(cardHeight * 2 / 3);
        var buttonWidth = cardWidth + 10;
        _activityRows.ItemPitch = buttonWidth + ActivityCardGap;

        var page = new Grid { Height = viewport, Width = pageWidth, HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
        page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_activityHeaderHeight) });
        page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(rowsHeight) });

        // the header: the game in focus at the left, the totals at the right
        var header = new Grid { Margin = new Thickness(ActivityEdge, 6, ActivityEdge, 0), ClipToBounds = true };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _activityInfo = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        header.Children.Add(_activityInfo);
        var totals = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12),
            MaxWidth = Math.Max(360, pageWidth * .46)
        };
        Grid.SetColumn(totals, 1);
        AddActivityNumber(totals, summary.GamesThisWeek.ToString("N0", CultureInfo.CurrentCulture),
            LocalizationService.TranslateKey(summary.GamesThisWeek == 1 ? "ActivityNumberWeekOne" : "ActivityNumberWeek"));
        AddActivityNumber(totals, summary.GamesThisMonth.ToString("N0", CultureInfo.CurrentCulture),
            LocalizationService.TranslateKey(summary.GamesThisMonth == 1 ? "ActivityNumberMonthOne" : "ActivityNumberMonth"));
        AddActivityNumber(totals, ActivityHoursLabel(summary.TotalPlaytimeSeconds), LocalizationService.TranslateKey("ActivityNumberTime"));
        AddActivityNumber(totals, summary.GamesPlayed.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("ActivityNumberPlayed"));
        AddActivityNumber(totals, summary.GamesTotal.ToString("N0", CultureInfo.CurrentCulture),
            LocalizationService.FormatKey("ActivityNumberLibrary", summary.InstalledCount, summary.NeverPlayedCount));
        header.Children.Add(totals);
        page.Children.Add(header);

        // the rows: laid out one under the other, the whole stack slides up and down
        var rowsHost = new Grid { ClipToBounds = true };
        Grid.SetRow(rowsHost, 1);
        _activityRowsHost = rowsHost;
        var rowsCanvas = new Canvas { RenderTransform = _activityRows.PageShift };
        rowsHost.Children.Add(rowsCanvas);
        page.Children.Add(rowsHost);
        _activityRows.AddBottomFade(rowsHost, Math.Min(80, _activityRows.Pitch * .3));

        var artQueue = new List<(Game Game, CenteredCoverImage Image, TextBlock Initials)>();
        Button? firstCard = null, restoredCard = null;
        var coverDecode = (int)Math.Clamp(cardWidth * 2, 160, 480);
        for (var rowIndex = 0; rowIndex < definitions.Count; rowIndex++)
        {
            var definition = definitions[rowIndex];
            var view = _activityRows.AddRow(definition.Key, definition.Title);
            var rowPanel = new StackPanel { Width = pageWidth };
            Canvas.SetTop(rowPanel, rowIndex * _activityRows.Pitch + 4);
            rowPanel.Children.Add(new TextBlock
            {
                Text = definition.Title, FontSize = 21, FontWeight = FontWeights.SemiBold, Height = headingHeight,
                Margin = new Thickness(ActivityEdge + 6, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis
            });
            var strip = new StackPanel { Orientation = Orientation.Horizontal, RenderTransform = view.Shift };
            var lane = new Canvas { Height = cardHeight + captionHeight + ConsoleCardRows.LaneClearance };
            Canvas.SetLeft(strip, ActivityEdge);
            Canvas.SetTop(strip, 4);
            lane.Children.Add(strip);
            _activityRows.AddEdgeFades(lane, view, pageWidth, lane.Height);
            rowPanel.Children.Add(lane);
            rowsCanvas.Children.Add(rowPanel);

            foreach (var game in definition.Games)
            {
                var card = CreateActivityCover(game, definition.Caption(game), cardWidth, cardHeight, buttonWidth, out var image, out var initials);
                card.Tag = $"activity-game:{definition.Key}:{game.Id}";
                _activityCards[card] = game;
                _activityRows.Add(view, card);
                strip.Children.Add(card);
                artQueue.Add((game, image, initials));
                firstCard ??= card;
                if (_homePageFocusTag is not null && Equals(card.Tag, _homePageFocusTag)) restoredCard = card;
            }
        }

        page.PreviewMouseWheel += (sender, e) =>
        {
            if (System.Windows.Input.Keyboard.FocusedElement is Button focused && _activityRows.TryGet(focused, out _))
                MoveActivityFocus(focused, e.Delta < 0 ? ControllerAction.Down : ControllerAction.Up);
            e.Handled = true;
        };
        _body.Children.Add(page);

        var target = restoredCard ?? firstCard!;
        _activityRows.TryGet(target, out var at);
        _activityRows.ScrollTo(at.Row, at.Column, animate: false);
        _activityRows.RefreshAllEdges();
        FillActivityCallout(_activityCards[target]);
        LoadActivityCoversAsync(artQueue, coverDecode, generation);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _modal is not null || _screen != ActivityScreen || generation != _generation) return;
            target.Focus();
            _activityRows.ScrollTo(at.Row, at.Column, animate: false);
            // (the width of the rows is known now)
            _activityRows.RefreshAllEdges();
        }));
    }

    private string ActivityGameCaption(Game game) => game.PlaytimeSeconds > 0
        ? Game.FormatDuration(game.PlaytimeSeconds)
        : LocalizationService.TranslateKey(game.IsInstalled ? "ActivityCalloutInstalled" : "ActivityCalloutNotInstalled");

    private static void AddActivityNumber(Panel panel, string value, string label)
    {
        var stat = new StackPanel { Margin = new Thickness(26, 0, 0, 6) };
        stat.Children.Add(new TextBlock { Text = value, FontSize = 28, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right });
        stat.Children.Add(new TextBlock
        {
            Text = label.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = .62, MaxWidth = 190,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right, HorizontalAlignment = HorizontalAlignment.Right
        });
        panel.Children.Add(stat);
    }

    private Button CreateActivityCover(Game game, string caption, double coverWidth, double coverHeight, double buttonWidth,
        out CenteredCoverImage image, out TextBlock initials)
    {
        var card = RawButton(game.Title, () => { OpenGameDetails(game); });
        ConsoleComponents.StyleCardButton(card, false);
        card.Width = buttonWidth;
        card.Padding = new Thickness(5);
        card.Margin = new Thickness(0, 0, ActivityCardGap, 0);
        card.MinHeight = 0;
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.VerticalContentAlignment = VerticalAlignment.Top;
        // the row slides by itself: nothing may scroll the page to a card
        card.RequestBringIntoView += (_, e) => e.Handled = true;
        AutomationProperties.SetName(card, game.Title + ", " + caption);

        var art = new Grid { Width = coverWidth, Height = coverHeight, ClipToBounds = true };
        art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        initials = new TextBlock { Text = game.Initials, FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        initials.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        art.Children.Add(initials);
        // the picture is cut from its middle, as the desktop library does: a poster that is not 2:3 keeps both sides alike
        image = new CenteredCoverImage { Visibility = Visibility.Collapsed };
        art.Children.Add(image);
        var column = new StackPanel();
        column.Children.Add(ConsoleComponents.Raise(art));
        column.Children.Add(new TextBlock
        {
            Text = caption, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(1, 6, 1, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .85
        });
        card.Content = column;
        card.GotKeyboardFocus += (_, _) => ActivityCardFocused(card);
        return card;
    }

    // Covers are read one after another, row by row, so the page appears at once.
    private void LoadActivityCoversAsync(List<(Game Game, CenteredCoverImage Image, TextBlock Initials)> queue, int decodeWidth, int generation)
    {
        var index = 0;
        void Next()
        {
            if (_closed || generation != _generation || _screen != ActivityScreen || index >= queue.Count) return;
            var (game, image, initials) = queue[index++];
            if (ResolveArtwork(game.ArtworkSource, decodeWidth) is { } source)
            {
                image.Source = source;
                image.Visibility = Visibility.Visible;
                initials.Visibility = Visibility.Collapsed;
                // a picture still arriving draws once it is complete
                if (source is BitmapImage { IsDownloading: true } downloading) downloading.DownloadCompleted += (_, _) => image.InvalidateVisual();
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Next));
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Next));
    }

    // ---- moving through the rows ----

    private bool HandleActivityInput(FrameworkElement? focused, ControllerAction action)
    {
        if (_screen != ActivityScreen || _detail is not null || focused is not Button card || !_activityRows.TryGet(card, out _)) return false;
        if (action is not (ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)) return false;
        MoveActivityFocus(card, action);
        return true;
    }

    private void MoveActivityFocus(Button card, ControllerAction action)
    {
        if (_activityRows.Move(card, action) == ConsoleCardMove.UpOutOfTop) FocusCurrentSection();
    }

    private bool FocusActivityCard()
    {
        if (_screen != ActivityScreen || _activityRows.Count == 0) return false;
        var card = _activityRows.Find(_homePageFocusTag) ?? _activityRows.Rows.FirstOrDefault()?.Cards.FirstOrDefault();
        return card?.Focus() == true;
    }

    // The focus frame sits on its own layer, so it has to follow the rows while they slide.
    private void BeginActivityFollow(int milliseconds)
    {
        _activityFollowUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * milliseconds / 1000;
        if (_activityFollowActive) return;
        _activityFollowActive = true;
        CompositionTarget.Rendering += ActivityFollow_Rendering;
    }

    private void ActivityFollow_Rendering(object? sender, EventArgs e)
    {
        if (_closed || _screen != ActivityScreen) { StopActivityFollow(); return; }
        UpdateConsoleFocus(animateTransition: false);
        if (Stopwatch.GetTimestamp() >= _activityFollowUntil) StopActivityFollow();
    }

    private void StopActivityFollow()
    {
        if (!_activityFollowActive) return;
        CompositionTarget.Rendering -= ActivityFollow_Rendering;
        _activityFollowActive = false;
    }

    private void ActivityCardFocused(Button card)
    {
        if (!_activityCards.TryGetValue(card, out var game) || !_activityRows.TryGet(card, out var at)) return;
        _homePageFocusTag = card.Tag as string;
        _activityRows.ScrollTo(at.Row, at.Column, animate: true);
        // the game's information and the art behind follow once the focus rests on it
        CancelActivityArt();
        var timer = _activityArtTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ActivityArtDelayMilliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_closed || _screen != ActivityScreen || !ReferenceEquals(_activityArtTimer, timer)) return;
            FillActivityCallout(game);
        };
        timer.Start();
    }

    private void CancelActivityArt()
    {
        _activityArtTimer?.Stop();
        _activityArtTimer = null;
    }

    // ---- the game in focus, at the top left ----

    private void FillActivityCallout(Game game)
    {
        if (_activityInfo is not { } info) return;
        if (_activityCalloutGame?.Id == game.Id && info.Children.Count > 0) return;
        _activityCalloutGame = game;
        info.Children.Clear();
        var compact = _activityHeaderHeight < 150;
        var logoHeight = Math.Clamp(_activityHeaderHeight * .4, 42, 92);
        info.Children.Add(CreateGameTitleArt(game, logoHeight, Math.Max(240, _activityEstimatedWidth * .42)));

        if (HomeSourceAndPlaytime(game) is TextBlock source)
        {
            source.FontSize = compact ? 16 : 18;
            source.Margin = new Thickness(0, 6, 0, 0);
            source.TextWrapping = TextWrapping.NoWrap;
            source.TextTrimming = TextTrimming.CharacterEllipsis;
            info.Children.Add(source);
        }

        var achievements = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        var trophy = ControllerIcons.Create("Logros", compact ? 16 : 19);
        trophy.Margin = new Thickness(0, 0, 7, 0);
        trophy.VerticalAlignment = VerticalAlignment.Center;
        trophy.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        achievements.Children.Add(trophy);
        var achievementText = new TextBlock { FontSize = compact ? 15 : 17, VerticalAlignment = VerticalAlignment.Center };
        achievements.Children.Add(achievementText);
        info.Children.Add(achievements);
        LoadActivityAchievements(game, achievements, achievementText);

        if (!compact && game.PlaytimeSeconds > 0 && _activitySummary is { } summary)
        {
            var share = summary.ShareOfPlaytime(game);
            var parts = new List<string>();
            if (game.LastPlayedAtUtc.HasValue)
                parts.Add(LocalizationService.FormatKey("ActivityCalloutLast", ActivityAgoLabel(game.LastPlayedAtUtc).ToLower(CultureInfo.CurrentCulture)));
            parts.Add(LocalizationService.FormatKey("ActivityCalloutShareLine", share < 1 ? "<1" : share.ToString(CultureInfo.CurrentCulture)));
            info.Children.Add(new TextBlock { Text = string.Join("  ·  ", parts), FontSize = 15, Opacity = .72, Margin = new Thickness(0, 4, 0, 0) });
        }
        ShowHomePageBackground(ResolveArtwork(game.HeroArtworkSource));
    }

    // The picture of the game's title; the title in words only when the game has none (or it cannot be read).
    private Grid CreateGameTitleArt(Game game, double height, double maxWidth)
    {
        var slot = new Grid { Height = height, MaxWidth = maxWidth, HorizontalAlignment = HorizontalAlignment.Left };
        var fallback = new TextBlock
        {
            Text = game.Title, FontSize = Math.Clamp(height * .5, 24, 40), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        slot.Children.Add(fallback);
        var logoSource = game.LogoSource;
        var logoImage = logoSource is null ? null
            : _homeLogos.TryGetValue(logoSource, out var prepared) ? prepared : ResolveArtwork(logoSource, 700);
        if (logoImage is null)
        {
            fallback.Visibility = Visibility.Visible;
            return slot;
        }
        var logo = new Image { Source = logoImage, Stretch = Stretch.Uniform, Height = height, MaxWidth = maxWidth, HorizontalAlignment = HorizontalAlignment.Left };
        slot.Children.Add(logo);
        fallback.Visibility = Visibility.Visible;
        void Ready()
        {
            if (logoImage is not BitmapSource bitmap || bitmap.PixelWidth <= 1 || bitmap.PixelHeight <= 1) return;
            logo.Source = PrepareHomeLogo(logoSource!, logoImage);
            fallback.Visibility = Visibility.Collapsed;
        }
        void Failed()
        {
            logo.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
        }
        logo.ImageFailed += (_, _) => Failed();
        if (logoImage is BitmapImage { IsDownloading: true } pending)
        {
            pending.DownloadCompleted += (_, _) => { if (!_closed) Ready(); };
            pending.DownloadFailed += (_, _) => { if (!_closed) Failed(); };
        }
        else Ready();
        return slot;
    }

    // The achievements the game's account has won, read once per game; the line stays hidden for a game that has none.
    private void LoadActivityAchievements(Game game, UIElement line, TextBlock text)
    {
        var copy = game.SourceCopies.FirstOrDefault(item => Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements(item.Store) && !item.IsRetired);
        if (copy is null) return;
        if (_activityAchievementText.TryGetValue(copy.Id, out var known))
        {
            if (known is not null) { text.Text = known; line.Visibility = Visibility.Visible; }
            return;
        }
        var generation = _generation;
        _ = Safe(async () =>
        {
            try
            {
                var view = await Task.Run(() => _vm.AchievementReads.GetCopyViewAsync(copy.Id, ct: _discoveryCancellation.Token), _discoveryCancellation.Token);
                var verified = view.Achievements.Where(item => item.IsVerified).ToArray();
                string? summary = null;
                if (verified.Length > 0)
                {
                    var unlocked = verified.Count(item => item.IsUnlocked);
                    summary = verified.All(item => item.State == AchievementState.Unknown)
                        ? LocalizationService.FormatKey("ActivityAchievementsCatalog", verified.Length)
                        : LocalizationService.FormatKey("ActivityAchievementsCount", unlocked, verified.Length);
                }
                _activityAchievementText[copy.Id] = summary;
                if (_closed || generation != _generation || _screen != ActivityScreen || _activityCalloutGame?.Id != game.Id || summary is null) return;
                text.Text = summary;
                line.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException) { }
        });
    }
}
