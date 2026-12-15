using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private const int HomePreviewCardCount = 4;
    private const string HomeActivityGlyph = "M3,3 H21 V21 H3 Z M7,16 L10,11 L13,14 L17,8";
    private const string HomeSurpriseGlyph = "M2,6 H6 C11,6 12,18 17,18 H21 M18,15 L21,18 L18,21 M2,18 H6 C8,18 9,16 10,14 M14,10 C15,8 16,6 17,6 H21 M18,3 L21,6 L18,9";
    private double HomePreviewTextScale => Math.Clamp(ClientSize.Height / 864, 1, 1.25) * _accessibility.TextScale;
    private HomeUtilityKind? _homeUtilityPreviewKind;
    private IReadOnlyList<Game> _homeSurpriseIdeas = [];
    private long[] _homeSurprisePoolIds = [];
    private IReadOnlyDictionary<long, LocalGameActivity> _homeLocalGameActivity = new Dictionary<long, LocalGameActivity>();

    private sealed record HomePreview(string Headline, string About, (string Value, string Label)[] Stats, HomePreviewCard[] Cards);
    private sealed record HomePreviewCard(string Title, string? Subtitle, IReadOnlyList<string> Artwork, Action Open, FriendEntry? Friend = null);

    private void BuildHomeUtilityPreviewPanel(HomeUtilityKind kind)
    {
        if (_homeUtilityPanel is not { } panel) return;
        var index = _homeUtilityPreviewKind == kind ? _homeUtilityCardIndex : 0;
        _homeUtilityPreviewKind = kind;
        var preview = kind switch
        {
            HomeUtilityKind.Activity => BuildActivityPreview(),
            HomeUtilityKind.Surprise => BuildSurprisePreview(),
            HomeUtilityKind.News => BuildNewsPreview(),
            _ => BuildFriendsPreview()
        };

        panel.Children.Clear();
        _homeUtilityCardBorders.Clear();
        _homeUtilityCardActions.Clear();
        var scale = HomePreviewTextScale;

        panel.Children.Add(new TextBlock
        {
            Text = preview.Headline, FontSize = 40 * scale, FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new TextBlock
        {
            Text = preview.About, FontSize = 18 * scale, Foreground = ConsoleThemeHelper.TextBrush, Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Left, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14)
        });

        if (preview.Stats.Length > 0)
        {
            var stats = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 34, Margin = new Thickness(0, 0, 0, 18) };
            foreach (var (value, label) in preview.Stats)
            {
                stats.Children.Add(new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = label.ToUpper(CultureInfo.CurrentCulture), FontSize = 12 * scale, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush },
                        new TextBlock { Text = value, FontSize = 20 * scale, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush }
                    }
                });
            }
            panel.Children.Add(stats);
        }

        if (preview.Cards.Length > 0)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(6) };
            foreach (var spec in preview.Cards)
            {
                var card = CreateHomePreviewCard(kind, spec);
                _homeUtilityCardBorders.Add(card);
                _homeUtilityCardActions.Add(spec.Open);
                strip.Children.Add(card);
            }
            panel.Children.Add(new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = strip
            });
        }

        _homeUtilityCardIndex = Math.Clamp(index, 0, Math.Max(0, _homeUtilityCardBorders.Count - 1));
        if (_homeFocusZone == HomeFocusZone.UtilityCards && _homeUtilityCardBorders.Count == 0)
            _homeFocusZone = HomeFocusZone.Rail;
        UpdateHomeUtilityPreviewLayout();
        UpdateHomeSubFocusVisuals();
    }

    private void UpdateHomeUtilityPreviewLayout()
    {
        if (_homeUtilityPanel is not { } panel) return;
        var height = ClientSize.Height > 0 ? ClientSize.Height : 720;
        var top = Math.Max(18, Math.Clamp((height - 768) * 0.65, 0, Math.Min(height * 0.19, 205)));
        panel.Margin = new Thickness(Math.Max(22, ClientSize.Width * 0.024), top, 0, 0);
        if (panel.Children.Count > 1 && panel.Children[1] is TextBlock about)
            about.MaxWidth = Math.Max(420, ClientSize.Width * 0.52);
        var cardHeight = Math.Clamp(height * 0.2, 150, HomeScreenshotHeight);
        foreach (var card in _homeUtilityCardBorders)
        {
            card.Height = cardHeight;
            card.Width = cardHeight * HomeScreenshotWidth / HomeScreenshotHeight;
        }
    }

    private HomePreview BuildActivityPreview()
    {
        var now = DateTimeOffset.UtcNow;
        var activity = HomeActivitySummary.Build(_games, now, resumeAfterDays: 30);
        var week = activity.GamesThisWeek;
        var headline = week switch
        {
            0 => LocalizationService.TranslateKey("ActivityHeadlineNone"),
            1 => LocalizationService.TranslateKey("ActivityHeadlineOne"),
            _ => LocalizationService.FormatKey("ActivityHeadlineMany", week)
        };
        var seconds = activity.TotalPlaytimeSeconds;
        var hours = seconds >= 3600 ? $"{seconds / 3600:N0} h" : Game.FormatDuration(seconds);
        var about = seconds >= 3600
            ? LocalizationService.FormatKey("ActivityAboutTotal", hours)
            : LocalizationService.TranslateKey("ActivityAboutEmpty");
        if (seconds >= 3600 && activity.TopGame is { } top)
            about += " " + LocalizationService.FormatKey("ActivityAboutMost", top.Title, Game.FormatDuration(top.PlaytimeSeconds));
        if (activity.PlayedLast.Count > 0) about += " " + LocalizationService.TranslateKey("ActivityAboutDown");

        return new HomePreview(headline, about,
        [
            (week == 1 ? LocalizationService.TranslateKey("ActivityStatGamesOne") : LocalizationService.FormatKey("ActivityStatGames", week), LocalizationService.TranslateKey("ActivityStatWeek")),
            (hours, LocalizationService.TranslateKey("ActivityStatTime")),
            (activity.GamesTotal.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("ActivityStatLibrary"))
        ], activity.PlayedLast.Take(HomePreviewCardCount).Select(game => new HomePreviewCard(
            game.Title, HomeLastPlayedLabel(game.LastPlayedAtUtc, now), HomePreviewArtwork(game), () => OpenGamePage(game))).ToArray());
    }

    private static string HomeLastPlayedLabel(DateTimeOffset? lastPlayed, DateTimeOffset now)
    {
        if (lastPlayed is not { } date) return LocalizationService.TranslateKey("ActivityAgoNever");
        var days = (now.LocalDateTime.Date - date.LocalDateTime.Date).Days;
        return days switch
        {
            <= 0 => LocalizationService.TranslateKey("ActivityAgoToday"),
            1 => LocalizationService.TranslateKey("ActivityAgoYesterday"),
            < 7 => LocalizationService.FormatKey("ActivityAgoDays", days),
            _ => date.LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentCulture)
        };
    }

    private HomePreview BuildSurprisePreview()
    {
        var library = SurprisePoolSelector.Candidates(_games, SurprisePool.All);
        var installed = library.Where(IsGameInstalledLocally).ToArray();
        var fresh = SurprisePoolSelector.Candidates(library, SurprisePool.NotPlayed, _homeLocalGameActivity).Count;
        var about = library.Count == 0 ? LocalizationService.TranslateKey("SurpriseAboutEmpty")
            : installed.Length == 0 ? LocalizationService.FormatKey("SurpriseAboutAll", library.Count)
            : fresh == 0 ? LocalizationService.FormatKey("SurpriseAboutInstalledOnly", installed.Length)
            : LocalizationService.FormatKey("SurpriseAboutInstalled", installed.Length, fresh);

        var candidates = installed.Length > 0 ? installed : library;
        var withArtwork = candidates.Where(game => HomePreviewArtwork(game).Count > 0).ToArray();
        var pool = withArtwork.Length >= HomePreviewCardCount ? withArtwork : candidates;
        var ids = pool.Select(game => game.Id).ToArray();
        if (!_homeSurprisePoolIds.SequenceEqual(ids))
        {
            _homeSurprisePoolIds = ids;
            _homeSurpriseIdeas = SurprisePoolSelector.Pick(pool, HomePreviewCardCount);
        }
        if (_homeSurpriseIdeas.Count > 0) about += " " + LocalizationService.TranslateKey("SurpriseAboutIdeas");

        return new HomePreview(LocalizationService.TranslateKey("SurpriseHeadline"), about,
        [
            (installed.Length.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("SurpriseStatInstalled")),
            (library.Count.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("SurpriseStatGames"))
        ], _homeSurpriseIdeas.Select(game => new HomePreviewCard(game.Title,
            IsGameInstalledLocally(game) ? LocalizationService.TranslateKey("SurpriseGameInstalled") : null,
            HomePreviewArtwork(game), () => OpenHomeSurpriseIdea(game))).ToArray());
    }

    private void OpenHomeSurpriseIdea(Game game)
    {
        _surprisePoolFilter = IsGameInstalledLocally(game) ? "installed" : "all";
        _surpriseDurationFilter = "any";
        OpenHomeUtilitySubPage(HomeUtilityKind.Surprise);
        _surpriseWheel.StartSpin(game);
    }

    private HomePreview BuildNewsPreview()
    {
        if (_cachedNews.Count == 0)
            return new HomePreview(LocalizationService.TranslateKey("NewsPanelHeadlineNone"), LocalizationService.TranslateKey("NewsNoArticles"), [], []);

        var now = DateTimeOffset.UtcNow;
        var sources = _cachedNews.Select(article => article.FeedTitle).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var latest = NewsDigest.Newest(_cachedNews);
        string CountLabel(int count) => count switch
        {
            0 => LocalizationService.TranslateKey("NewsStatNothing"),
            1 => LocalizationService.TranslateKey("NewsStatOneArticle"),
            _ => LocalizationService.FormatKey("NewsStatArticles", count)
        };

        return new HomePreview(LocalizationService.TranslateKey("NewsPanelHeadline"),
            LocalizationService.FormatKey(sources == 1 ? "NewsPanelAboutOne" : "NewsPanelAboutMany", sources),
        [
            (CountLabel(NewsDigest.CountSince(_cachedNews, now, TimeSpan.FromDays(1))), LocalizationService.TranslateKey("NewsStatToday")),
            (CountLabel(NewsDigest.CountSince(_cachedNews, now, TimeSpan.FromDays(7))), LocalizationService.TranslateKey("NewsStatWeek")),
            (sources.ToString(CultureInfo.CurrentCulture), LocalizationService.TranslateKey("NewsStatSources")),
            (new NewsArticle("", "", "", "", latest).AgeLabel(now), LocalizationService.TranslateKey("NewsStatLatest"))
        ], NewsDigest.Pick(_cachedNews, HomePreviewCardCount).Select(article => new HomePreviewCard(article.Title, article.FeedTitle,
            article.ImageUrl is { Length: > 0 } artwork ? [artwork] : [], () =>
            {
                if (NewsFeedService.TryValidateArticleUrl(article.ArticleUrl, out var address)) OpenUrlInEmbeddedBrowser(address.AbsoluteUri);
            })).ToArray());
    }

    private HomePreview BuildFriendsPreview()
    {
        if (_coreServices?.Friends is not { TotalCount: > 0 } friends)
            return new HomePreview(LocalizationService.TranslateKey("FriendsHeadlineNone"), LocalizationService.TranslateKey("FriendsAboutConnect"), [], []);

        var playing = friends.PlayingFriends;
        var headline = playing.Count switch
        {
            0 when friends.OnlineCount == 0 => LocalizationService.TranslateKey("FriendsHeadlineNobody"),
            0 when friends.OnlineCount == 1 => LocalizationService.TranslateKey("FriendsHeadlineOneOnline"),
            0 => LocalizationService.FormatKey("FriendsHeadlineOnline", friends.OnlineCount),
            1 => LocalizationService.TranslateKey("FriendsHeadlineOnePlaying"),
            _ => LocalizationService.FormatKey("FriendsHeadlinePlaying", playing.Count)
        };
        var about = playing.Count > 0
            ? string.Join(" · ", playing.Take(3).Select(friend => LocalizationService.FormatKey("FriendsAboutPlays", friend.Name, friend.GameTitle ?? ""))) + (playing.Count > 3 ? " …" : "")
            : LocalizationService.TranslateKey("FriendsAboutQuiet");
        about += " " + LocalizationService.TranslateKey("FriendsAboutDown");
        var shown = (friends.OnlineCount > 0 ? friends.Friends.Where(friend => friend.IsOnline) : friends.Friends).Take(HomePreviewCardCount);

        return new HomePreview(headline, about,
        [
            (playing.Count.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("FriendsStatPlaying")),
            (friends.OnlineCount.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("FriendsStatOnline")),
            (friends.TotalCount.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("FriendsStatTotal"))
        ], shown.Select(friend => new HomePreviewCard(friend.Name, friend.ActivityText,
            friend.LinkedGameId is { } id && _games.FirstOrDefault(game => game.Id == id) is { } game ? HomePreviewArtwork(game) : [],
            () => { _friendsSubPageSearch = friend.Name; OpenConsoleFriendsScreen(); }, friend)).ToArray());
    }

    private static IReadOnlyList<string> HomePreviewArtwork(Game game) => AvaloniaArtworkCache.GetHeroCandidates(game)
        .Concat(AvaloniaArtworkCache.GetCoverCandidates(game)).Distinct(StringComparer.Ordinal).ToArray();

    private Border CreateHomePreviewCard(HomeUtilityKind kind, HomePreviewCard spec)
    {
        var glyph = kind switch
        {
            HomeUtilityKind.News => ConsoleThemeHelper.IconNews,
            HomeUtilityKind.Surprise => HomeSurpriseGlyph,
            _ => HomeActivityGlyph
        };
        var surface = new Grid { Background = ConsoleThemeHelper.RaisedBrush, ClipToBounds = true };
        if (spec.Friend is null)
        {
            var placeholder = ConsoleThemeHelper.MakeIcon(glyph, 44, ConsoleThemeHelper.TextBrush, 1.7);
            placeholder.Opacity = 0.55;
            placeholder.Margin = new Thickness(0, 0, 0, 28);
            surface.Children.Add(placeholder);
            if (kind == HomeUtilityKind.News && spec.Subtitle is { } source) surface.Background = HomeNewsSourceBrush(source);
        }
        else if (spec.Friend.AvatarPath is { Length: > 0 } avatar)
        {
            // Pre-blurred off the UI thread via Skia to avoid 4 live full-card BlurEffect GPU/CPU passes every frame.
            var blurredAvatar = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.45 };
            AvaloniaArtworkCache.LoadBlurredIntoImage(blurredAvatar, [avatar], 96, blurSigma: 8f, null, _lifetime.Token);
            surface.Children.Add(blurredAvatar);
        }

        if (spec.Artwork.Count > 0)
        {
            var artwork = new Image { Stretch = Stretch.UniformToFill };
            AvaloniaArtworkCache.LoadIntoImage(artwork, spec.Artwork, AvaloniaArtworkCache.ConsoleThumbnailDecodeWidth, null, _lifetime.Token);
            surface.Children.Add(artwork);
        }
        surface.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Height = 96,
            Background = new LinearGradientBrush
            {
                StartPoint = RelativePoint.TopLeft, EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(205, 0, 0, 0), 1)]
            }
        });

        if (spec.Friend is { } friend) AddHomeFriendPreviewDetails(surface, friend);
        var caption = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14, 0, 14, 12), Spacing = 2 };
        caption.Children.Add(new TextBlock
        {
            Text = spec.Title, FontSize = 17 * HomePreviewTextScale, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2
        });
        if (!string.IsNullOrWhiteSpace(spec.Subtitle))
            caption.Children.Add(new TextBlock { Text = spec.Subtitle, FontSize = 13 * HomePreviewTextScale, Foreground = Brushes.White, Opacity = 0.85, TextTrimming = TextTrimming.CharacterEllipsis });
        surface.Children.Add(caption);

        var card = new Border
        {
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(3), ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand), Child = surface
        };
        AutomationProperties.SetName(card, spec.Title);
        card.PointerPressed += (_, e) => { _uiSounds.Play(UiSound.Confirm); spec.Open(); e.Handled = true; };
        return card;
    }

    private LinearGradientBrush HomeNewsSourceBrush(string source)
    {
        var sources = _cachedNews.Select(article => article.FeedTitle).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var index = Array.FindIndex(sources, item => string.Equals(item, source, StringComparison.OrdinalIgnoreCase));
        var hue = (210 + Math.Max(0, index) * 137.5) % 360;
        return new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft, EndPoint = RelativePoint.BottomRight,
            GradientStops = [new GradientStop(new HslColor(1, hue, 0.42, 0.27).ToRgb(), 0), new GradientStop(new HslColor(1, (hue + 28) % 360, 0.46, 0.14).ToRgb(), 1)]
        };
    }

    private void AddHomeFriendPreviewDetails(Grid surface, FriendEntry friend)
    {
        var avatarSize = Math.Clamp(ClientSize.Height * 0.08, 48, 86);
        var avatar = new Border
        {
            CornerRadius = new CornerRadius(avatarSize / 2), ClipToBounds = true, Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.MutedBrush, BorderThickness = new Thickness(2),
            Child = new TextBlock
            {
                Text = friend.Initials, FontSize = avatarSize * 0.36, FontWeight = FontWeight.SemiBold,
                Foreground = ConsoleThemeHelper.AccentBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        if (friend.AvatarPath is { Length: > 0 } path)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            AvaloniaArtworkCache.LoadIntoImage(image, [path], 128, loaded => { if (loaded) avatar.Child = image; }, _lifetime.Token);
        }
        var status = friend.Availability switch
        {
            FriendAvailability.Playing => Color.Parse("#4ADE80"),
            FriendAvailability.Online => Color.Parse("#60A5FA"),
            FriendAvailability.Away or FriendAvailability.Busy => Color.Parse("#FBBF24"),
            _ => Color.Parse("#6B7280")
        };
        surface.Children.Add(new Grid
        {
            Width = avatarSize, Height = avatarSize, Margin = new Thickness(14, 14, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Children =
            {
                avatar, new Ellipse { Width = 16, Height = 16, Fill = new SolidColorBrush(status), Stroke = Brushes.Black,
                    StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom }
            }
        });
        var providers = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 14, 14, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
        };
        foreach (var provider in friend.Providers.Take(3))
            if (StorefrontIconView.Create(provider, 28, Brushes.White) is { } icon) providers.Children.Add(icon);
        surface.Children.Add(providers);
    }
}
