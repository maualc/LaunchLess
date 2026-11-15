using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

// Activity: what the profile has been playing. A panel under the rail (this week's games and the ones played last) and a page
// with the numbers, the top game, and rows of covers: most played, played last, games to pick up again and games still waiting.
public sealed partial class ControllerWindow
{
    private const int ActivityPanelCards = 4;
    private const int ActivityRowGames = 14;
    private const double ActivityCoverWidth = 132;
    private const double ActivityCoverHeight = 198;
    private const int ActivityArtDelayMilliseconds = 220;

    private readonly Dictionary<Button, Game> _activityCards = [];
    private readonly Dictionary<Button, string> _activityCardRows = [];
    private HomeActivitySummary? _activitySummary;
    private Border? _activityCallout;
    private Game? _activityCalloutGame;
    private DispatcherTimer? _activityArtTimer;
    private string? _homePageFocusTag;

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

    private HomeTileContent BuildActivityTileContent()
    {
        var summary = HomeActivitySummary.Build(_games, DateTimeOffset.UtcNow, _vm.ActivityResumeAfterDays);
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

    // ---- the page ----

    private void RenderActivityPage()
    {
        CancelActivityArt();
        _activityCards.Clear();
        _activityCardRows.Clear();
        _activityCallout = null;
        _activityCalloutGame = null;
        var summary = _activitySummary = HomeActivitySummary.Build(_games, DateTimeOffset.UtcNow, _vm.ActivityResumeAfterDays);
        var generation = _generation;

        _body.Children.Add(Text(LocalizationService.TranslateKey("HomeTileActivityTitle"), 36));
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var numbers = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        AddActivityNumber(numbers, summary.GamesThisWeek.ToString("N0", CultureInfo.CurrentCulture),
            LocalizationService.TranslateKey(summary.GamesThisWeek == 1 ? "ActivityNumberWeekOne" : "ActivityNumberWeek"));
        AddActivityNumber(numbers, summary.GamesThisMonth.ToString("N0", CultureInfo.CurrentCulture),
            LocalizationService.TranslateKey(summary.GamesThisMonth == 1 ? "ActivityNumberMonthOne" : "ActivityNumberMonth"));
        AddActivityNumber(numbers, ActivityHoursLabel(summary.TotalPlaytimeSeconds), LocalizationService.TranslateKey("ActivityNumberTime"));
        AddActivityNumber(numbers, summary.GamesPlayed.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("ActivityNumberPlayed"));
        AddActivityNumber(numbers, summary.GamesTotal.ToString("N0", CultureInfo.CurrentCulture),
            LocalizationService.FormatKey("ActivityNumberLibrary", summary.InstalledCount, summary.NeverPlayedCount));
        header.Children.Add(numbers);
        _activityCallout = new Border { MinWidth = 380, MaxWidth = 520, Margin = new Thickness(24, 0, 0, 0), Padding = new Thickness(18, 12, 18, 14), CornerRadius = new CornerRadius(8) };
        _activityCallout.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        Grid.SetColumn(_activityCallout, 1);
        header.Children.Add(_activityCallout);
        _body.Children.Add(header);

        var rows = new (string Key, IReadOnlyList<Game> Games, Func<Game, string> Caption)[]
        {
            ("ActivityRowMost", summary.MostPlayed, game => Game.FormatDuration(game.PlaytimeSeconds)),
            ("ActivityRowLast", summary.PlayedLast, game => ActivityAgoLabel(game.LastPlayedAtUtc)),
            ("ActivityRowAgain", summary.PickUpAgain, game => ActivityAgoLabel(game.LastPlayedAtUtc)),
            ("ActivityRowWaiting", summary.StillWaiting, game => LocalizationService.TranslateKey(game.IsInstalled ? "ActivityCalloutInstalled" : "ActivityCalloutNotInstalled"))
        };
        var artQueue = new List<(Game Game, Image Image, TextBlock Initials)>();
        Button? firstCard = null;
        Button? restoredCard = null;
        foreach (var (key, games, caption) in rows)
        {
            if (games.Count == 0) continue;
            var title = LocalizationService.TranslateKey(key);
            var heading = new TextBlock { Text = title, FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) };
            _body.Children.Add(heading);
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 6, 6, 10) };
            KeyboardNavigation.SetDirectionalNavigation(strip, KeyboardNavigationMode.Contained);
            foreach (var game in games.Take(ActivityRowGames))
            {
                var card = CreateActivityCover(game, caption(game), out var image, out var initials);
                card.Tag = $"activity-game:{key}:{game.Id}";
                _activityCards[card] = game;
                _activityCardRows[card] = title;
                strip.Children.Add(card);
                artQueue.Add((game, image, initials));
                firstCard ??= card;
                if (_homePageFocusTag is not null && Equals(card.Tag, _homePageFocusTag)) restoredCard = card;
            }
            _body.Children.Add(new ScrollViewer
            {
                Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false, PanningMode = PanningMode.HorizontalOnly
            });
        }

        if (firstCard is null)
        {
            _body.Children.Add(RawText(LocalizationService.TranslateKey("ActivityPageEmpty"), 21));
            FillActivityCallout(null, null);
            ShowHomePageBackground(null);
            FocusFirst(_body);
            return;
        }

        FillActivityCallout(summary.TopGame ?? _activityCards[firstCard],
            summary.TopGame is not null ? LocalizationService.TranslateKey("ActivityCalloutTop") : null);
        LoadActivityCoversAsync(artQueue, generation);
        var target = restoredCard ?? firstCard;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _modal is not null || _screen != ActivityScreen || generation != _generation) return;
            target.Focus();
            BringConsoleFocusIntoView(target);
        }));
    }

    private static void AddActivityNumber(Panel panel, string value, string label)
    {
        var stat = new StackPanel { Margin = new Thickness(0, 4, 34, 8) };
        stat.Children.Add(new TextBlock { Text = value, FontSize = 32, FontWeight = FontWeights.SemiBold });
        var caption = new TextBlock { Text = label.ToUpperInvariant(), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = .62, MaxWidth = 210, TextWrapping = TextWrapping.Wrap };
        stat.Children.Add(caption);
        panel.Children.Add(stat);
    }

    private Button CreateActivityCover(Game game, string caption, out Image image, out TextBlock initials)
    {
        var card = RawButton(game.Title, () => { _homePageFocusTag = null; OpenGameDetails(game); });
        ConsoleComponents.StyleCardButton(card, false);
        card.Width = ActivityCoverWidth + 10;
        card.Padding = new Thickness(5);
        card.Margin = new Thickness(0, 0, 14, 0);
        card.MinHeight = 0;
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.VerticalContentAlignment = VerticalAlignment.Top;
        card.RequestBringIntoView += (_, e) => e.Handled = true;
        AutomationProperties.SetName(card, game.Title + ", " + caption);

        var art = new Grid { Height = ActivityCoverHeight, ClipToBounds = true };
        art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        initials = new TextBlock { Text = game.Initials, FontSize = 34, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        initials.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        art.Children.Add(initials);
        image = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        art.Children.Add(image);
        var column = new StackPanel();
        column.Children.Add(art);
        column.Children.Add(new TextBlock
        {
            Text = caption, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 8, 2, 2),
            TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .85
        });
        card.Content = column;
        card.GotKeyboardFocus += (_, _) => ActivityCardFocused(card);
        return card;
    }

    // Covers are read one after another, row by row, so the page appears at once.
    private void LoadActivityCoversAsync(List<(Game Game, Image Image, TextBlock Initials)> queue, int generation)
    {
        var index = 0;
        void Next()
        {
            if (_closed || generation != _generation || _screen != ActivityScreen || index >= queue.Count) return;
            var (game, image, initials) = queue[index++];
            if (ResolveArtwork(game.ArtworkSource, 300) is { } source)
            {
                image.Source = source;
                image.Visibility = Visibility.Visible;
                initials.Visibility = Visibility.Collapsed;
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Next));
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Next));
    }

    private void ActivityCardFocused(Button card)
    {
        BringConsoleFocusIntoView(card);
        if (!_activityCards.TryGetValue(card, out var game)) return;
        _homePageFocusTag = card.Tag as string;
        var rowTitle = _activityCardRows.GetValueOrDefault(card);
        var summary = _activitySummary;
        // the callout and the art behind follow once the focus rests on a game
        CancelActivityArt();
        var timer = _activityArtTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ActivityArtDelayMilliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_closed || _screen != ActivityScreen || !ReferenceEquals(_activityArtTimer, timer)) return;
            var label = summary is not null && summary.MostPlayed.ToList().FindIndex(item => item.Id == game.Id) is var rank and >= 0
                && rowTitle == LocalizationService.TranslateKey("ActivityRowMost")
                ? (rank == 0 ? LocalizationService.TranslateKey("ActivityCalloutTop") : LocalizationService.FormatKey("ActivityCalloutRank", rank + 1))
                : rowTitle;
            FillActivityCallout(game, label);
        };
        timer.Start();
    }

    private void CancelActivityArt()
    {
        _activityArtTimer?.Stop();
        _activityArtTimer = null;
    }

    private void FillActivityCallout(Game? game, string? label)
    {
        if (_activityCallout is not { } callout) return;
        if (game is null)
        {
            callout.Visibility = Visibility.Collapsed;
            return;
        }
        if (_activityCalloutGame?.Id == game.Id && callout.Child is not null) return;
        _activityCalloutGame = game;
        callout.Visibility = Visibility.Visible;
        var summary = _activitySummary;
        var panel = new StackPanel();
        if (!string.IsNullOrWhiteSpace(label))
            panel.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = .62 });
        panel.Children.Add(new TextBlock
        {
            Text = game.Title, FontSize = 26, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 70, Margin = new Thickness(0, 4, 0, 8)
        });
        var numbers = new StackPanel { Orientation = Orientation.Horizontal };
        if (game.PlaytimeSeconds > 0)
        {
            AddActivityNumber(numbers, ActivityHoursLabel(game.PlaytimeSeconds), LocalizationService.TranslateKey("ActivityCalloutPlayed"));
            var share = summary?.ShareOfPlaytime(game) ?? 0;
            var part = new StackPanel { Margin = new Thickness(0, 4, 0, 8), Width = 150 };
            part.Children.Add(new TextBlock { Text = (share < 1 ? "<1" : share.ToString(CultureInfo.CurrentCulture)) + "%", FontSize = 32, FontWeight = FontWeights.SemiBold });
            part.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("ActivityCalloutShare").ToUpperInvariant(), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = .62, TextWrapping = TextWrapping.Wrap });
            var track = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 8, 0, 0), Opacity = .35 };
            track.SetResourceReference(Border.BackgroundProperty, "MutedBrush");
            var fill = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, Width = Math.Max(4, 150 * Math.Min(100, share) / 100d) };
            fill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            var bar = new Grid();
            bar.Children.Add(track);
            bar.Children.Add(fill);
            part.Children.Add(bar);
            numbers.Children.Add(part);
        }
        else
            AddActivityNumber(numbers, LocalizationService.TranslateKey(game.IsInstalled ? "ActivityCalloutInstalled" : "ActivityCalloutNotInstalled"),
                LocalizationService.TranslateKey("ActivityCalloutNever"));
        panel.Children.Add(numbers);
        if (game.LastPlayedAtUtc.HasValue)
            panel.Children.Add(new TextBlock
            {
                Text = LocalizationService.FormatKey("ActivityCalloutLast", ActivityAgoLabel(game.LastPlayedAtUtc).ToLower(CultureInfo.CurrentCulture)),
                FontSize = 15, Opacity = .8, Margin = new Thickness(0, 2, 0, 0)
            });
        if (_vm.LocalGameActivityById.TryGetValue(game.Id, out var local) && local.SessionCount > 0)
            panel.Children.Add(new TextBlock
            {
                Text = LocalizationService.FormatKey("SelectedGameLocalActivity", local.SessionCount, Game.FormatDuration(local.TrackedSeconds)),
                FontSize = 15, Opacity = .8, Margin = new Thickness(0, 2, 0, 0)
            });
        callout.Child = panel;
        ConsoleFontScaling.Apply(callout, LibraryTextScale, _accessibilitySettings.BoldText);
        ShowHomePageBackground(ResolveArtwork(game.HeroArtworkSource));
    }
}
