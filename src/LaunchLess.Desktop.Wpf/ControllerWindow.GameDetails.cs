using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.Globalization;
using System.Collections.Specialized;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private static readonly ConnectionLogoGeometryConverter HomeStoreLogoGeometryConverter = new();
    private readonly GameInstallService _gameInstall;
    private CancellationTokenSource? _achievementSummaryCancellation;
    private long? _detailPlayCopyId;
    private long? _achievementCopyId;
    private int _achievementSummaryGeneration;
    private int _detailsRenderGeneration;
    private bool _achievementFromHome;
    private bool _restoreHomeAchievementFocus;
    private bool _restoreHomeFavoriteFocus;
    private bool _restoreDetailAchievementFocus;
    private Button? _detailPrimaryButton;
    private Button? _homePrimaryActionButton;
    private Button? _homeMoreButton;
    private Button? _homeFavoriteButton;
    private Button? _homeAchievementButton;
    private Button? _homePlatformButton;
    private UIElement? _homeSourcePlaytime;
    // the platform chosen on Home for a game that is on more than one (by game, the id of its copy), while the app runs
    private readonly Dictionary<long, long> _homeChosenCopies = new();
    private string[] _previewArtworkCandidates = [];
    private int _previewArtworkCandidateIndex = -1;
    private int _previewArtworkGeneration;
    private bool _previewArtworkPending;
    private Game? _previewGame;
    private Game? _homePreviewGame;
    private sealed record HomePreviewBackground(string Path, ImageSource Source, MetadataImagePresentation Presentation);
    private HomePreviewBackground? _homePreviewBackground;
    private MetadataImagePresentation _previewArtworkPresentation = MetadataImagePresentation.Standard;
    private double HomeInfoTopMargin => Math.Clamp((Height - 768) * .65, 0, Math.Min(Height * .15, 170));
    private double HomeBaseLogoHeight => Height < 820 ? 54 : Height < 900 ? 66 : Math.Clamp(Height * .12, 70, 130);
    private double HomeInfoResolvedTopMargin
    {
        get
        {
            var baseLogoHeight = HomeBaseLogoHeight;
            var logoHeight = baseLogoHeight * HomeTitleScale;
            var raise = logoHeight + 8 - baseLogoHeight;
            return Math.Max(0, HomeInfoTopMargin - Math.Max(0, baseLogoHeight - 78) - (logoHeight - baseLogoHeight) - raise);
        }
    }

    // Keep a bounded set of prepared titles alive between visits. The shared image
    // converter deliberately holds only weak references.
    // The title picture of Home is drawn 26.5% larger than the layout was designed for (10%, then 15% more), and the title takes 21%
    // longer to appear (10%, then 10% more).
    private const double HomeTitleScale = 1.1 * 1.15;
    private const double TitleAppearScale = 1.1 * 1.1;
    private readonly Dictionary<string, ImageSource> _homeLogos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _homeMediaSteamIds = new();

    private ImageSource PrepareHomeLogo(string source, ImageSource image)
    {
        if (_homeLogos.TryGetValue(source, out var ready)) return ready;
        ready = CropLogoTransparency(image);
        if (_homeLogos.Count >= 96) _homeLogos.Remove(_homeLogos.Keys.First());
        _homeLogos[source] = ready;
        return ready;
    }

    private Game WithCachedPreviewArtwork(Game game)
    {
        if (game.MediaSteamAppId is null && _homeMediaSteamIds.TryGetValue(game.Id, out var mediaId))
            game = game with { MediaSteamAppId = mediaId };
        if (_homePromotionalBackgrounds.TryGetValue(game.Id, out var promotionalBackground) && game.PromotionalBackgroundPath != promotionalBackground)
            game = game with { PromotionalBackgroundPath = promotionalBackground };
        return game;
    }

    private void PreviewGame(Game game)
    {
        ++_previewRequest;
        game = WithCachedPreviewArtwork(game);
        _focusedGame = game.Id;
        var home = ShowingHome;
        if (home)
        {
            if (_homePreviewGame?.Id != game.Id) _homePreviewBackground = null;
            _homePreviewGame = game;
        }
        ApplyPreviewArtwork(game);
        _notice.Text = "";

        if (!home) return;
        _homePreviewStale = false;
        _homeInfo.Children.Clear();
        _homePrimaryActionButton = null;
        _homeMoreButton = null;
        _homeFavoriteButton = null;
        _homeAchievementButton = null;
        var baseLogoHeight = HomeBaseLogoHeight;
        // The title picture is larger than the size the layout was drawn for (HomeTitleScale). It stays anchored at the bottom left, so it grows
        // upwards and to the right and what is under it does not move.
        var logoHeight = baseLogoHeight * HomeTitleScale;
        var titleWidth = Width * .48 * HomeTitleScale;
        var logoSource = GetPreviewLogoSource(game);
        var gameLogo = logoSource is not null && _homeLogos.TryGetValue(logoSource, out var preparedLogo)
            ? preparedLogo : ResolveArtwork(logoSource, 700);
        var titleSlot = new Grid
        {
            Height = logoHeight + 8,
            MaxWidth = titleWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        var fallbackTitle = RawText(game.Title, 42);
        fallbackTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        fallbackTitle.TextWrapping = TextWrapping.NoWrap;
        fallbackTitle.VerticalAlignment = VerticalAlignment.Bottom;
        titleSlot.Children.Add(fallbackTitle);
        if (gameLogo is not null)
        {
            var logo = new Image
            {
                Source = gameLogo, Stretch = Stretch.Uniform, Height = logoHeight,
                MaxWidth = titleWidth, HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 8)
            };
            titleSlot.Children.Add(logo);
            void Ready()
            {
                if (gameLogo is not BitmapSource bitmap || bitmap.PixelWidth <= 1 || bitmap.PixelHeight <= 1) return;
                logo.Source = PrepareHomeLogo(logoSource!, gameLogo);
                fallbackTitle.Visibility = Visibility.Collapsed;
            }
            if (gameLogo is BitmapImage { IsDownloading: true } pendingLogo)
            {
                pendingLogo.DownloadCompleted += (_, _) =>
                {
                    if (!_closed && ReferenceEquals(titleSlot.Parent, _homeInfo) && _homePreviewGame?.Id == game.Id) Ready();
                };
            }
            else Ready();
        }
        AnimateHomeGameTitle(titleSlot);
        _homeInfo.Children.Add(titleSlot);
        var (actions, summary, playCopy) = CreateHomeActionsAndSummary(game);
        _homeSourcePlaytime = HomeSourceAndPlaytime(game, playCopy);
        _homeInfo.Children.Add(_homeSourcePlaytime);
        _homeInfo.Children.Add(actions);
        _homeInfo.Children.Add(summary);
        _homeMediaRefreshRequired = false;
        ScheduleHomeScreenshots(game);
        // The block sits higher than it was drawn for, by the height the larger title adds once more: the buttons and the
        // screenshots rise by that much and the title grows upwards into the space over it.
        _homeInfo.Margin = new Thickness(22, HomeInfoResolvedTopMargin, 0, 0);
        _homeInfo.MaxWidth = Math.Max(400, titleWidth);
        _homeInfo.HorizontalAlignment = HorizontalAlignment.Left;
        _homeInfo.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
        ConsoleFontScaling.Apply(_homeInfo, LibraryTextScale, _accessibilitySettings.BoldText);
        if (_restoreHomeAchievementFocus)
        {
            _restoreHomeAchievementFocus = false;
            FocusFirst(summary);
        }
        if (_restoreHomeFavoriteFocus && _homeFavoriteButton is { } favorite)
        {
            _restoreHomeFavoriteFocus = false;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_closed && ReferenceEquals(_homeFavoriteButton, favorite) && favorite.IsVisible && favorite.IsEnabled)
                {
                    favorite.Focus();
                    BringConsoleFocusIntoView(favorite);
                }
            }));
        }
    }

    private string? GetPreviewLogoSource(Game game)
    {
        var source = game.LogoSource;
        return (!game.IsUserAdded || File.Exists(source) ? source : null)
            ?? _mediaGalleryService?.GetCachedTitleLogoPath(game);
    }

    private void ApplyPreviewArtwork(Game game, bool force = true)
    {
        _previewGame = game;
        var candidates = game.HeroArtworkCandidates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!force && candidates.SequenceEqual(_previewArtworkCandidates, StringComparer.OrdinalIgnoreCase)) return;
        _previewArtworkCandidates = candidates;
        _previewArtworkCandidateIndex = -1;
        SetNextPreviewArtwork();
    }

    private void RestoreHomeGameBackground()
    {
        if (_homePreviewGame is not { } game)
        {
            ShowHomePageBackground(null);
            return;
        }
        if (_homePreviewBackground is not { } background)
        {
            ApplyPreviewArtwork(game);
            return;
        }

        ++_previewArtworkGeneration;
        _previewArtworkPending = false;
        _previewGame = game;
        _previewArtworkCandidates = game.HeroArtworkCandidates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _previewArtworkCandidateIndex = Array.IndexOf(_previewArtworkCandidates, background.Path);
        var presentation = _previewArtworkPresentation = background.Presentation;
        ClearOutgoingGameBackground();
        _background.Source = background.Source;
        _background.RenderTransformOrigin = new Point(presentation.FocusX, presentation.FocusY);
        _background.RenderTransform = new ScaleTransform(presentation.Zoom, presentation.Zoom);
        UpdateAmbientBackground();
    }

    private OfferArtworkImage CreateConsoleCover(int decodeWidth, Game? game = null) => new()
    {
        SourceConverter = _images,
        DecodePixelWidth = decodeWidth,
        AllowUpscaling = true,
        Stretch = Stretch.UniformToFill,
        Sources = game?.ArtworkCandidates.ToArray()
    };

    private Game ApplyResolvedConsoleArtwork(Game game, bool fromHome = false)
    {
        _preparedLibraries.Clear();
        if (_homePreviewGame?.Id == game.Id)
            game = game with { PromotionalBackgroundPath = _homePreviewGame.PromotionalBackgroundPath };
        var index = _games.FindIndex(item => item.Id == game.Id);
        if (index >= 0) _games[index] = game;
        if (!fromHome && _detail?.Id == game.Id) _detail = game;
        if (_homeCoverArtwork.Values.FirstOrDefault(artwork => artwork.Game.Id == game.Id) is { } tile)
            UpdateHomeCoverArtwork(tile, game);
        if (fromHome) _homePreviewGame = game;
        if (!fromHome || ShowingHome && _focusedHomeTile is null) ApplyPreviewArtwork(game, force: false);
        else _homePreviewBackground = null;
        return game;
    }

    private async Task<Game> LoadConsoleUserAddedSteamArtworkAsync(Game game, GameCopy? copy, CancellationToken token)
    {
        if (_mediaGalleryService is not { } gallery) return game;
        try { return await gallery.EnsureUserAddedSteamArtworkAsync(game, copy, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return game; }
        catch (Exception error) when (error is MediaPolicyDeniedException or HttpRequestException
            or IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException
            or OperationCanceledException) { return game; }
    }

    // The buttons of the game in focus and its achievements. A game on more than one platform has a button with the logo of
    // the platform in use between the main action and the options: pressing it moves to the next platform, and the main
    // action and the achievements follow it.
    private (WrapPanel Actions, StackPanel Summary, GameCopy? PlayCopy) CreateHomeActionsAndSummary(Game game)
    {
        _homePrimaryActionButton = null;
        _homePlatformButton = null;
        var platforms = HomePlatformCopies(game);
        var playCopy = (_homeChosenCopies.TryGetValue(game.Id, out var chosenId) ? platforms.FirstOrDefault(copy => copy.Id == chosenId) : null)
            ?? ChoosePlayCopy(game);
        var actions = new WrapPanel();
        if (playCopy is not null)
        {
            var play = AsyncButton(InitialActionLabel(playCopy), () => RunPrimaryActionAsync(game, playCopy));
            var playCapability = _gameInstall.GetActionCapability(playCopy);
            play.IsEnabled = playCapability.Available || !string.IsNullOrWhiteSpace(playCapability.Reason);
            play.ToolTip = LocalizationService.Translate(playCapability.Reason);
            play.Tag = "console-play";
            play.SetResourceReference(StyleProperty, "PrimaryButton");
            play.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            play.MinWidth = 190;
            play.MinHeight = 58;
            if (!playCopy.IsInstalled && (playCopy.Store is "Steam" or "Epic"))
                _ = RefreshHomeActionAsync(game, playCopy, play);
            actions.Children.Add(play);
            _homePrimaryActionButton = play;
            if (platforms.Count > 1 && platforms.Any(copy => copy.Id == playCopy.Id))
            {
                _homePlatformButton = CreateHomePlatformButton(game, playCopy, platforms);
                actions.Children.Add(_homePlatformButton);
            }
        }
        _homeMoreButton = MoreActionsButton(game);
        actions.Children.Add(_homeMoreButton);
        _homeFavoriteButton = CreateHomeFavoriteButton(game);
        actions.Children.Add(_homeFavoriteButton);

        var summary = CreateAchievementSummary(game, true, forcedCopy: _homePlatformButton is not null ? playCopy : null);
        _homeAchievementButton = summary.Children.OfType<Button>().FirstOrDefault();
        if (Height < 900) summary.Margin = new Thickness(0);
        return (actions, summary, playCopy);
    }

    // One copy per platform (the one Play would choose there: installed first), in the order the game lists them.
    private IReadOnlyList<GameCopy> HomePlatformCopies(Game game)
    {
        var copies = GetGameActionCopies(game);
        var compatibleIds = game.Copies.Select(copy => copy.Id).ToHashSet();
        return copies.GroupBy(copy => copy.Store, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.FirstOrDefault(copy => compatibleIds.Contains(copy.Id) && copy.IsInstalled)
                ?? group.FirstOrDefault(copy => compatibleIds.Contains(copy.Id))
                ?? group.First())
            .ToArray();
    }

    private Button CreateHomePlatformButton(Game game, GameCopy current, IReadOnlyList<GameCopy> platforms)
    {
        var index = Math.Max(0, platforms.ToList().FindIndex(copy => copy.Id == current.Id));
        var next = platforms[(index + 1) % platforms.Count];
        var button = Button(current.DisplayLabel, () => SwitchHomePlatform(game, next));
        button.Tag = "console-home-platform";
        button.Width = 68;
        button.MinHeight = 64;
        button.Padding = new Thickness(0);
        if (HomeCopyLogo(current, 28, Brushes.White) is { } logo)
        {
            logo.Margin = new Thickness(0);
            logo.HorizontalAlignment = HorizontalAlignment.Center;
            if (logo is Viewbox { Child: System.Windows.Shapes.Path path }) path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextBrush");
            button.Content = logo;
        }
        else button.Content = new TextBlock { Text = current.DisplayLabel, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 6, 0) };
        var label = LocalizationService.FormatKey("ConsolePlatformSwitch", current.DisplayLabel, next.DisplayLabel);
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
        return button;
    }

    // The buttons and the achievements are built again for the platform chosen; the title, the background and the screenshots stay.
    private void SwitchHomePlatform(Game game, GameCopy copy)
    {
        if (_closed || _screen != "Inicio" || _detail is not null || _previewGame?.Id != game.Id) return;
        _homeChosenCopies[game.Id] = copy.Id;
        if (Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements(copy.Store))
            _ = Safe(() => _store.SetPreferenceAsync(AchievementCopyPreference(game.Id), copy.Id.ToString(CultureInfo.InvariantCulture), _discoveryCancellation.Token));
        // (the summary always follows the buttons)
        if (_homeInfo.Children.OfType<WrapPanel>().FirstOrDefault() is not { } oldActions) return;
        var position = _homeInfo.Children.IndexOf(oldActions);
        var (actions, summary, playCopy) = CreateHomeActionsAndSummary(game);
        if (_homeSourcePlaytime is not null && _homeInfo.Children.IndexOf(_homeSourcePlaytime) is >= 0 and var sourcePosition)
        {
            _homeSourcePlaytime = HomeSourceAndPlaytime(game, playCopy);
            _homeInfo.Children.RemoveAt(sourcePosition);
            _homeInfo.Children.Insert(sourcePosition, _homeSourcePlaytime);
        }
        _homeInfo.Children.RemoveRange(position, Math.Min(2, _homeInfo.Children.Count - position));
        _homeInfo.Children.Insert(position, actions);
        _homeInfo.Children.Insert(position + 1, summary);
        ConsoleFontScaling.Apply(_homeInfo, LibraryTextScale, _accessibilitySettings.BoldText);
        var platform = _homePlatformButton;
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || platform is null || !ReferenceEquals(platform, _homePlatformButton) || !platform.IsVisible) return;
            platform.Focus();
            BringConsoleFocusIntoView(platform);
        }));
    }

    private void AnimateHomeGameTitle(UIElement title)
    {
        if (!MotionEnabled || _consoleProfileSigningIn || _loadingScreen is not null) return;
        var rise = new TranslateTransform();
        title.RenderTransform = rise;
        var duration = TimeSpan.FromMilliseconds(260 * TitleAppearScale);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        title.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration)
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, duration)
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    private void AnimateHomeGameLogo(Image logo, Action? completed = null)
    {
        if (!MotionEnabled) return;

        var rise = new TranslateTransform(0, 12);
        logo.RenderTransform = rise;
        logo.Opacity = 0;
        void Start()
        {
            if (!MotionEnabled)
            {
                logo.Opacity = 1;
                rise.Y = 0;
                return;
            }

            var duration = TimeSpan.FromMilliseconds(300 * TitleAppearScale);
            var easing = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
            var enter = new DoubleAnimation(12, 0, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
            fade.Completed += (_, _) =>
            {
                logo.BeginAnimation(UIElement.OpacityProperty, null);
                logo.Opacity = 1;
                completed?.Invoke();
            };
            enter.Completed += (_, _) => { rise.BeginAnimation(TranslateTransform.YProperty, null); rise.Y = 0; };
            logo.BeginAnimation(UIElement.OpacityProperty, fade);
            rise.BeginAnimation(TranslateTransform.YProperty, enter);
        }
        if (logo.IsLoaded) Start();
        else
        {
            RoutedEventHandler? loaded = null;
            loaded = (_, _) => { logo.Loaded -= loaded; Start(); };
            logo.Loaded += loaded;
        }
    }

    private Button CreateHomeFavoriteButton(Game game)
    {
        var label = game.IsFavorite ? "Quitar de favoritos" : "Añadir a favoritos";
        System.Windows.Shapes.Path heart = new()
        {
            Data = ControllerIcons.FavoriteGeometry,
            Width = 26,
            Height = 26,
            Stretch = Stretch.Uniform,
            Stroke = ControllerIcons.FavoriteBrush,
            StrokeThickness = 1.8,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = game.IsFavorite ? ControllerIcons.FavoriteBrush : Brushes.Transparent
        };
        Button button = null!;
        button = Button(label, () => _ = Safe(() => ToggleHomeFavoriteAsync(game, button, heart)));
        button.Tag = "console-home-favorite";
        button.Width = 58;
        button.Height = 58;
        button.MinWidth = 58;
        button.MinHeight = 58;
        button.Padding = new Thickness(0);
        button.SetResourceReference(StyleProperty, "ConsoleHomeFavoriteButton");
        button.Content = new Border
        {
            Width = 58,
            Height = 58,
            CornerRadius = new CornerRadius(29),
            Background = Brushes.Transparent,
            Child = heart
        };
        AutomationProperties.SetName(button, LocalizationService.Translate(label));
        AutomationProperties.SetHelpText(button, LocalizationService.Translate("Añade o quita este juego de tus favoritos."));
        return button;
    }

    private async Task ToggleHomeFavoriteAsync(Game game, Button button, System.Windows.Shapes.Path heart)
    {
        button.IsEnabled = false;
        try
        {
            if (!await _vm.ToggleFavoriteForGameAsync(game)) return;
            var isFavorite = !game.IsFavorite;
            heart.Fill = isFavorite ? ControllerIcons.FavoriteBrush : Brushes.Transparent;
            var label = LocalizationService.Translate(isFavorite ? "Quitar de favoritos" : "Añadir a favoritos");
            AutomationProperties.SetName(button, label);
            if (_closed || _screen != "Inicio" || _detail is not null || _focusedGame != game.Id) return;

            _restoreHomeFavoriteFocus = true;
            await ReloadAsync();
            if (_restoreHomeFavoriteFocus)
            {
                _restoreHomeFavoriteFocus = false;
                if (_homeFavoriteButton is { IsVisible: true, IsEnabled: true } favorite && favorite.Focus())
                    BringConsoleFocusIntoView(favorite);
            }
        }
        finally
        {
            if (button.IsVisible) button.IsEnabled = true;
        }
    }

    private UIElement HomeSourceAndPlaytime(Game game, GameCopy? activeCopy = null)
    {
        var line = RawText("", 20);
        if (activeCopy is not null)
        {
            if (HomeCopyLogo(activeCopy, 21, Brushes.White) is { } logo)
                line.Inlines.Add(new InlineUIContainer(logo) { BaselineAlignment = BaselineAlignment.Center });
            line.Inlines.Add(new Run(activeCopy.DisplayLabel));
            line.Inlines.Add(new Run(" · "));
            line.Inlines.Add(new Run(activeCopy.PlaytimeLabel));
            return line;
        }
        var copies = game.SourceCopies.GroupBy(copy => copy.DisplayLabel, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        for (var index = 0; index < copies.Length; index++)
        {
            if (index > 0) line.Inlines.Add(new Run(" · "));
            if (HomeCopyLogo(copies[index], 21, Brushes.White) is { } logo)
                line.Inlines.Add(new InlineUIContainer(logo) { BaselineAlignment = BaselineAlignment.Center });
            line.Inlines.Add(new Run(copies[index].DisplayLabel));
        }
        if (copies.Length > 0) line.Inlines.Add(new Run(" · "));
        line.Inlines.Add(new Run(game.PlaytimeLabel));
        return line;
    }

    // The mark of where a copy comes from: LaunchLess for a copy it installed, Windows for a game added by hand to this
    // computer, else the store's own.
    private static readonly Geometry WindowsLogoGeometry = Geometry.Parse("M0,0 H11 V11 H0 Z M13,0 H24 V11 H13 Z M0,13 H11 V24 H0 Z M13,13 H24 V24 H13 Z");
    private static ImageSource? _launchLessLogo;

    private static FrameworkElement? HomeCopyLogo(GameCopy copy, double size, Brush fill) =>
        HomeCopyLogo(copy.Store, copy.IsManagedInstallation, size, fill);

    private static FrameworkElement? HomeCopyLogo(string store, bool managed, double size, Brush fill)
    {
        if (managed)
        {
            _launchLessLogo ??= new BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Brand/launchless-logo.png", UriKind.Absolute));
            return new Image { Source = _launchLessLogo, Width = size, Height = size, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        }
        var geometry = store == "Equipo" ? WindowsLogoGeometry
            : StoreLogos.AssetFor(store) is { } asset ? HomeStoreLogoGeometryConverter.Convert(asset, typeof(Geometry), null!, CultureInfo.CurrentCulture) as Geometry : null;
        if (geometry is null) return null;
        return new Viewbox
        {
            Width = size, Height = size, Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new System.Windows.Shapes.Path { Data = geometry, Fill = fill, Stretch = Stretch.Uniform }
        };
    }

    private void BackgroundImageFailed(object? sender, ExceptionRoutedEventArgs e) => SetNextPreviewArtwork();

    private void SetNextPreviewArtwork()
    {
        var generation = ++_previewArtworkGeneration;
        while (++_previewArtworkCandidateIndex < _previewArtworkCandidates.Length)
        {
            var candidatePath = _previewArtworkCandidates[_previewArtworkCandidateIndex];
            var source = ResolveArtwork(candidatePath);
            if (source is null) continue;
            var previewGame = _previewGame;
            var presentation = previewGame is not null
                && string.Equals(candidatePath, previewGame.MetadataBackgroundPath, StringComparison.OrdinalIgnoreCase)
                ? SafePresentation(previewGame.MetadataBackgroundPresentation)
                : MetadataImagePresentation.Standard with { Scrim = 0 };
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
                _previewArtworkPresentation = presentation;
                if (ShowingHome && _focusedHomeTile is null && previewGame?.Id == _homePreviewGame?.Id)
                    _homePreviewBackground = new(candidatePath, source, presentation);
                _background.RenderTransformOrigin = new Point(presentation.FocusX, presentation.FocusY);
                _background.RenderTransform = new ScaleTransform(presentation.Zoom, presentation.Zoom);
                UpdateAmbientBackground();
                AnimateGamePreview();
            }
            if (source is BitmapImage { IsDownloading: true } downloading)
            {
                _previewArtworkPending = true;
                downloading.DownloadCompleted += (_, _) => Show();
                downloading.DownloadFailed += (_, _) =>
                {
                    if (!_closed && generation == _previewArtworkGeneration) SetNextPreviewArtwork();
                };
            }
            else Show();
            return;
        }
        _previewArtworkPending = false;
        if (ShowingHome && _focusedHomeTile is null) _homePreviewBackground = null;
        ClearOutgoingGameBackground();
        _background.Source = null;
        _previewArtworkPresentation = MetadataImagePresentation.Standard with { Scrim = 0 };
        _background.RenderTransformOrigin = new Point(.5, .5);
        _background.RenderTransform = new ScaleTransform(1, 1);
        UpdateAmbientBackground();
    }

    private static MetadataImagePresentation SafePresentation(MetadataImagePresentation presentation)
    {
        try { return presentation.Validate(); }
        catch (ArgumentOutOfRangeException) { return MetadataImagePresentation.Standard; }
    }

    private static ImageSource CropLogoTransparency(ImageSource image) => GameLogoArtwork.CropTransparency(image);

    private ImageSource? ResolveArtwork(string? source, int decodeSize = 1600)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        try
        {
            return _images.Convert(source, typeof(ImageSource), decodeSize, CultureInfo.CurrentCulture) as ImageSource;
        }
        catch (Exception error) when (error is IOException or UriFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task OpenGameSaveManagerAsync(Game game)
    {
        if (_gameSaveWindow is { IsVisible: true })
        {
            _gameSaveWindow.Activate();
            return;
        }
        var returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        var window = new GameSaveManagerWindow(this, _store, _vm.GameSaveSnapshots, _vm.LudusaviTools, game,
            () => _vm.GameLauncher.IsGameSessionActive(game.Id), _vm.CloudSaveSync);
        _gameSaveWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_gameSaveWindow, window)) _gameSaveWindow = null;
            if (returnFocus is IInputElement input) System.Windows.Input.Keyboard.Focus(input);
        };
        window.ShowDialog();
        await Task.CompletedTask;
    }

    private void HandleGameSaveWindowInput(ControllerAction action)
    {
        var active = Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive
            && (window is GameSaveManagerWindow or GameSaveRestoreReviewWindow or GameSaveConflictWindow));
        if (active is null) return;
        if (action == ControllerAction.Back) { active.Close(); return; }
        if (action == ControllerAction.Confirm && System.Windows.Input.Keyboard.FocusedElement is Button button && button.IsEnabled)
        {
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            return;
        }
        if (action is ControllerAction.Left or ControllerAction.Right && System.Windows.Input.Keyboard.FocusedElement is ComboBox combo)
        {
            combo.SelectedIndex = Math.Clamp(combo.SelectedIndex + (action == ControllerAction.Right ? 1 : -1),
                0, combo.Items.Count - 1);
            return;
        }
        if (action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)
        {
            var direction = action switch
            {
                ControllerAction.Up => System.Windows.Input.FocusNavigationDirection.Up,
                ControllerAction.Down => System.Windows.Input.FocusNavigationDirection.Down,
                ControllerAction.Left => System.Windows.Input.FocusNavigationDirection.Left,
                _ => System.Windows.Input.FocusNavigationDirection.Right
            };
            (System.Windows.Input.Keyboard.FocusedElement as FrameworkElement)?.MoveFocus(new System.Windows.Input.TraversalRequest(direction));
        }
    }

    private Task<CloudSaveResolution> ShowConsoleCloudSaveConflictAsync(Game game, CloudSaveComparison comparison)
    {
        var tcs = new TaskCompletionSource<CloudSaveResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panel = new StackPanel();
        panel.Children.Add(Text(LocalizationService.FormatKey("CloudSaveConflictTitle", game.Title), 28));
        var intro = RawText(LocalizationService.TranslateKey("CloudSaveConflictIntro"), 18);
        intro.TextWrapping = TextWrapping.Wrap;
        intro.Margin = new Thickness(0, 8, 0, 12);
        intro.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(intro);

        var localSummary = RawText(
            LocalizationService.TranslateKey("CloudSaveConflictLocalCard") + ": "
            + LocalizationService.FormatKey("CloudSaveSideStats", comparison.Local.FileCount, DownloadSetupWindow.FormatBytes(comparison.Local.TotalBytes)), 18);
        localSummary.Margin = new Thickness(0, 0, 0, 4);
        panel.Children.Add(localSummary);

        var remoteSummary = RawText(
            LocalizationService.TranslateKey("CloudSaveConflictRemoteCard") + ": "
            + LocalizationService.FormatKey("CloudSaveSideStats", comparison.Remote.FileCount, DownloadSetupWindow.FormatBytes(comparison.Remote.TotalBytes)), 18);
        remoteSummary.Margin = new Thickness(0, 0, 0, 14);
        panel.Children.Add(remoteSummary);

        var keepLocal = Button(LocalizationService.TranslateKey("CloudSaveConflictKeepLocal"), () =>
        {
            tcs.TrySetResult(CloudSaveResolution.KeepLocalUpload);
            Dismiss();
        });
        keepLocal.Margin = new Thickness(0, 0, 0, 8);
        keepLocal.SetResourceReference(StyleProperty, "PrimaryButton");
        keepLocal.SetResourceReference(ForegroundProperty, "AccentTextBrush");

        var useRemote = Button(LocalizationService.TranslateKey("CloudSaveConflictUseRemote"), () =>
        {
            tcs.TrySetResult(CloudSaveResolution.UseRemoteDownload);
            Dismiss();
        });
        useRemote.Margin = new Thickness(0, 0, 0, 8);

        var skip = Button(LocalizationService.TranslateKey("CloudSaveConflictSkip"), () =>
        {
            tcs.TrySetResult(CloudSaveResolution.Skip);
            Dismiss();
        });

        panel.Children.Add(keepLocal);
        panel.Children.Add(useRemote);
        panel.Children.Add(skip);
        ShowModal(panel, width: 920);
        if (_modal is { } modal)
            modal.Unloaded += (_, _) => tcs.TrySetResult(CloudSaveResolution.Skip);
        else
            tcs.TrySetResult(CloudSaveResolution.Skip);
        return tcs.Task;
    }

    private async Task RefreshDetailActionAsync(Game game, GameCopy copy, int generation)
    {
        var capability = _gameInstall.GetActionCapability(copy);
        if (_closed || _detail?.Id != game.Id || generation != _detailsRenderGeneration
            || _detailPlayCopyId != copy.Id || _detailPrimaryButton is null) return;
        _detailPrimaryButton.Content = LocalizationService.Translate(capability.Label);
        _detailPrimaryButton.IsEnabled = capability.Available || !string.IsNullOrWhiteSpace(capability.Reason);
        _detailPrimaryButton.ToolTip = LocalizationService.Translate(capability.Reason);
        AutomationProperties.SetName(_detailPrimaryButton, LocalizationService.Translate(capability.Label));
    }

    private async Task RefreshPartialSupportNoticeAsync(Game game, GameCopy? copy, int generation, TextBlock notice)
    {
        notice.Visibility = Visibility.Collapsed;
        if (!_partial || copy is null) return;
        ControllerSupport support;
        try { support = await _library.SupportAsync(copy); }
        catch (Exception) { return; }
        if (_closed || _detail?.Id != game.Id || generation != _detailsRenderGeneration
            || _detailPlayCopyId != copy.Id) return;
        notice.Visibility = support == ControllerSupport.Partial ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshHomeActionAsync(Game game, GameCopy copy, Button button)
    {
        var capability = _gameInstall.GetActionCapability(copy);
        if (_closed || _screen != "Inicio" || _detail is not null || _focusedGame != game.Id || !button.IsVisible) return;
        button.Content = LocalizationService.Translate(capability.Label);
        button.IsEnabled = capability.Available || !string.IsNullOrWhiteSpace(capability.Reason);
        button.ToolTip = LocalizationService.Translate(capability.Reason);
        AutomationProperties.SetName(button, LocalizationService.Translate(capability.Label));
    }

    private bool ReturnHomeActionFocusToGame(FrameworkElement? focused)
    {
        if (_screen != "Inicio" || _detail is not null
            || focused is not Button { Tag: "console-play" or "console-game-actions" or "console-home-favorite" }
            || _focusedGame is not { } gameId) return false;
        var cover = _covers.FirstOrDefault(item => item.Tag is long id && id == gameId && item.IsVisible);
        if (cover is null || !cover.Focus()) return false;
        BringConsoleFocusIntoView(cover);
        return true;
    }

    // Down from any cover lands on the primary action (Play or Install). WPF's own directional search would pick
    // whichever action lies under the cover: the "..." button for the second cover and the heart for the rest.
    // From there Left and Right reach the remaining actions.
    private bool MoveHomeCoverFocusToActions(FrameworkElement? focused)
    {
        if (_screen != "Inicio" || _detail is not null || focused is not Button cover || !_covers.Contains(cover)
            || cover.Tag is not long gameId || _games.FirstOrDefault(game => game.Id == gameId) is not { } game) return false;
        // The actions describe the previewed game, which follows the focused cover after a short pause: build
        // them now so the focus never lands on the buttons of the game that was previewed before.
        if (_homePreviewGame?.Id != game.Id || _homeInfo.Children.Count == 0 || _homePreviewStale)
        {
            PreviewGame(game);
            var trailerCopy = game.SourceCopies.FirstOrDefault(copy => copy.Store == "Steam" && !copy.IsRetired)
                ?? game.SourceCopies.FirstOrDefault(copy => !copy.IsRetired);
            ScheduleSteamTrailerPreview(game, trailerCopy);
        }
        var target = new[] { _homePrimaryActionButton, _homeMoreButton, _homeFavoriteButton }
            .FirstOrDefault(button => button is { IsEnabled: true, IsVisible: true });
        if (target is null || !target.Focus()) return false;
        BringConsoleFocusIntoView(target);
        return true;
    }

    private bool ReturnHomeAchievementFocusToPlay(FrameworkElement? focused)
    {
        if (_screen != "Inicio" || _detail is not null
            || !ReferenceEquals(focused, _homeAchievementButton)
            || _homePrimaryActionButton is not { IsEnabled: true, IsVisible: true } play
            || !play.Focus()) return false;
        BringConsoleFocusIntoView(play);
        return true;
    }

    private async Task ToggleDetailFavoriteAsync(Game game, int generation)
    {
        _vm.SelectedGame = game;
        await _vm.ToggleFavoriteCommand.ExecuteAsync();
        if (_closed || generation != _detailsRenderGeneration) return;
        await ReloadAsync();
    }

    private IReadOnlyList<GameCopy> GetGameActionCopies(Game game)
    {
        var compatibleIds = game.Copies.Select(copy => copy.Id).ToHashSet();
        return game.SourceCopies.Where(copy => !copy.IsRetired
                && (string.IsNullOrEmpty(_filter.Provider) || copy.Store == _filter.Provider)
                && (!_filter.Installed || copy.IsInstalled))
            .Where(copy => compatibleIds.Contains(copy.Id) || !copy.IsInstalled)
            .ToArray();
    }

    private bool IsInstallAction(GameCopy copy) => _gameInstall.GetActionCapability(copy).ActionId is "install.managed" or "install.client";

    private GameCopy? ChoosePlayCopy(Game game)
    {
        var copies = GetGameActionCopies(game);
        var steamCopies = copies.Where(copy => copy.Store == "Steam").ToArray();
        if (steamCopies.Length > 0) copies = steamCopies;
        var compatibleIds = game.Copies.Select(copy => copy.Id).ToHashSet();
        return copies.FirstOrDefault(copy => compatibleIds.Contains(copy.Id) && copy.IsInstalled)
            ?? copies.FirstOrDefault(copy => compatibleIds.Contains(copy.Id))
            ?? copies.FirstOrDefault(copy => IsInstallAction(copy) && !copy.IsInstalled)
            ?? copies.FirstOrDefault(copy => !copy.IsInstalled);
    }

    private string InitialActionLabel(GameCopy copy) => _gameInstall.GetActionCapability(copy).Label;

    private void ShowConsoleActionWarning(string reason, string? missingClientStore = null, string? fallbackTitle = null)
    {
        var translatedMessage = LocalizationService.Translate(reason);
        _notice.Text = translatedMessage;
        PlayConsoleSound(Services.Media.UiSound.Alert);

        var client = ExternalClientAvailability.TryGetClientInfo(missingClientStore);
        var title = client is not null
            ? LocalizationService.FormatKey("ExternalClientMissingTitle", client.DisplayName)
            : string.IsNullOrWhiteSpace(fallbackTitle)
                ? LocalizationService.TranslateKey("ExternalClientLaunchUnavailableTitle")
                : LocalizationService.Translate(fallbackTitle);

        var panel = new StackPanel();
        panel.Children.Add(RawText(title, 30));
        var messageText = RawText(
            client is not null
                ? LocalizationService.FormatKey("ExternalClientMissingDownloadPrompt", translatedMessage, client.DisplayName)
                : translatedMessage,
            20);
        messageText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(messageText);

        if (client is not null)
        {
            var downloadButton = Button(
                LocalizationService.FormatKey("ExternalClientDownloadAction", client.DisplayName),
                () =>
                {
                    if (!ExternalClientAvailability.TryOpenDownloadPage(client.Store, out var openError)
                        && !string.IsNullOrWhiteSpace(openError))
                    {
                        _notice.Text = openError;
                    }
                    Dismiss();
                },
                translate: false);
            panel.Children.Add(downloadButton);
        }

        ShowModal(panel, width: 780);
    }

    private async Task RunPrimaryActionAsync(Game game, GameCopy copy)
    {
        var capability = _gameInstall.GetActionCapability(copy);
        if (!capability.Available)
        {
            ShowConsoleActionWarning(capability.Reason, capability.MissingClientStore);
            return;
        }
        if (capability.ActionId == "install.managed")
        {
            // Console's own setup (drive, folder, options, schedule), not the window of the desktop
            await OpenConsoleDownloadSetupAsync(game, copy);
            return;
        }
        if (capability.ActionId == "install.client")
        {
            try
            {
                await _gameInstall.RequestInstallAsync(copy);
                _notice.Text = LocalizationService.Format("Instalación solicitada en {0}. Vuelve a LaunchLess al terminar para actualizar el estado.", copy.Store);
            }
            catch (Exception error)
            {
                ShowConsoleActionWarning(error.Message, ExternalClientAvailability.InferMissingClientStore(copy, error));
            }
            return;
        }
        if (capability.ActionId == "open.store")
        {
            await _gameInstall.OpenStorePageAsync(copy);
            _notice.Text = LocalizationService.Translate("Se ha abierto la tienda para revisar esta copia.");
            return;
        }
        await LaunchAsync(game, copy);
    }

    private async Task RunDetailPrimaryActionAsync(Game game, int generation)
    {
        if (_closed || generation != _detailsRenderGeneration || _detail?.Id != game.Id) return;
        var copy = GetGameActionCopies(game).FirstOrDefault(item => item.Id == _detailPlayCopyId);
        if (copy is null) throw new InvalidOperationException("Selecciona una copia disponible para este juego.");
        await RunPrimaryActionAsync(game, copy);
    }

    // forcedCopy: the platform chosen with the platform button of Home. The summary shows that copy's achievements (none when
    // the platform does not have them) and no selector; Home never shows the selector.
    private StackPanel CreateAchievementSummary(Game game, bool fromHome, Action<bool>? onVisibilityResolved = null, GameCopy? forcedCopy = null)
    {
        var summaryHeight = fromHome ? (Height < 900 ? 80 : 100) : 96;
        var panel = new StackPanel { Margin = new Thickness(0, 18, 0, 4), MaxWidth = fromHome ? 620 : double.PositiveInfinity, MinHeight = summaryHeight,
            HorizontalAlignment = fromHome ? HorizontalAlignment.Left : HorizontalAlignment.Stretch };
        var achievementCopies = game.SourceCopies.Where(copy => Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements(copy.Store)).ToArray();
        if (forcedCopy is not null)
            achievementCopies = achievementCopies.Where(copy => copy.Id == forcedCopy.Id).ToArray() is { Length: > 0 } forced ? forced
                : achievementCopies.Where(copy => string.Equals(copy.Store, forcedCopy.Store, StringComparison.OrdinalIgnoreCase)).Take(1).ToArray();
        if (achievementCopies.Length == 0)
        {
            panel.Visibility = Visibility.Hidden;
            onVisibilityResolved?.Invoke(false);
            return panel;
        }
        var selector = new ComboBox
        {
            ItemsSource = achievementCopies, DisplayMemberPath = "DisplayLabel", FontSize = 19,
            MinHeight = 48, Margin = new Thickness(0, 0, 0, 8), Visibility = achievementCopies.Length > 1 && !fromHome ? Visibility.Visible : Visibility.Collapsed
        };
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(selector, UsesModernConsolePresentation && !fromHome);
        panel.Children.Add(selector);

        var card = Button("Cargando logros…", () =>
        {
            if (selector.SelectedItem is GameCopy copy) OpenGameAchievements(game, copy, fromHome);
        });
        AutomationProperties.SetName(card, LocalizationService.Format("Abrir logros de {0}", game.Title));
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.MinHeight = summaryHeight;
        card.Padding = fromHome ? new Thickness(0, 8, 0, 8) : new Thickness(8);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(card, UsesModernConsolePresentation && !fromHome);
        panel.Children.Add(card);

        var content = new StackPanel();
        var heading = new StackPanel { Orientation = Orientation.Horizontal };
        heading.Children.Add(ControllerIcons.Create("Logros", 24));
        heading.Children.Add(new TextBlock { Text = LocalizationService.Translate("  Tus logros"), FontSize = 21, FontWeight = FontWeights.SemiBold });
        content.Children.Add(heading);
        var count = new TextBlock { Text = LocalizationService.Translate("Cargando progreso guardado…"), FontSize = 18, Margin = new Thickness(0, 8, 0, 2), TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressBar
        {
            Maximum = 1,
            Width = fromHome ? 373 : double.NaN,
            HorizontalAlignment = fromHome ? HorizontalAlignment.Left : HorizontalAlignment.Stretch,
            Height = 6,
            Margin = new Thickness(0, 7, 0, 4),
            Visibility = Visibility.Collapsed
        };
        var tiers = new TextBlock { FontSize = 16, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var highlights = new StackPanel { Margin = new Thickness(0, fromHome ? 14 : 4, 0, 0), Visibility = Visibility.Collapsed };
        content.Children.Add(count); content.Children.Add(progress); content.Children.Add(tiers); content.Children.Add(highlights);
        card.Content = content;

        var gameId = game.Id;
        var generation = ++_achievementSummaryGeneration;
        _achievementSummaryCancellation?.Cancel();
        _achievementSummaryCancellation?.Dispose();
        _achievementSummaryCancellation = new CancellationTokenSource();
        var cancellationToken = _achievementSummaryCancellation.Token;
        var selectionGeneration = 0;

        async Task SelectCopyAsync(GameCopy copy, bool persist)
        {
            var request = ++selectionGeneration;
            panel.Visibility = Visibility.Visible;
            card.Visibility = Visibility.Visible;
            card.Content = content;
            card.IsEnabled = true;
            count.Text = LocalizationService.Format("Cargando logros de {0}…", copy.DisplayLabel);
            count.Visibility = Visibility.Visible;
            AutomationProperties.SetName(card, LocalizationService.Format("Abrir logros de {0}: {1}", game.Title, count.Text));
            progress.Visibility = Visibility.Collapsed;
            tiers.Text = "";
            tiers.Visibility = Visibility.Collapsed;
            highlights.Children.Clear();
            highlights.Visibility = Visibility.Collapsed;
            try
            {
                if (persist) await _store.SetPreferenceAsync(AchievementCopyPreference(gameId), copy.Id.ToString(CultureInfo.InvariantCulture), cancellationToken);
                await LoadAchievementSummaryAsync(game, copy, panel, card, count, progress, tiers, highlights, !fromHome, fromHome,
                    () => request == selectionGeneration && generation == _achievementSummaryGeneration && (fromHome
                        ? _screen == "Inicio" && _detail is null && _focusedGame == gameId
                        : _detail?.Id == gameId), onVisibilityResolved, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception)
            {
                if (request == selectionGeneration && generation == _achievementSummaryGeneration)
                {
                    count.Text = string.Empty;
                    card.Visibility = Visibility.Hidden;
                    panel.Visibility = Visibility.Visible;
                    onVisibilityResolved?.Invoke(false);
                }
            }
        }

        var initializing = true;
        selector.SelectionChanged += (_, _) =>
        {
            if (!initializing && selector.SelectedItem is GameCopy copy)
                _ = Safe(() => SelectCopyAsync(copy, true));
        };
        _ = Safe(async () =>
        {
            try
            {
                var preferred = await _store.GetPreferenceAsync(AchievementCopyPreference(gameId), cancellationToken);
                var selectedCopy = achievementCopies.FirstOrDefault(copy => copy.Id.ToString(CultureInfo.InvariantCulture) == preferred)
                    ?? achievementCopies.FirstOrDefault(copy => copy.Store == "Steam")
                    ?? achievementCopies.FirstOrDefault(copy => copy.Store == "Epic")
                    ?? achievementCopies[0];
                selector.SelectedItem = selectedCopy;
                initializing = false;
                if (preferred != selectedCopy.Id.ToString(CultureInfo.InvariantCulture))
                    await _store.SetPreferenceAsync(AchievementCopyPreference(gameId), selectedCopy.Id.ToString(CultureInfo.InvariantCulture), cancellationToken);
                await SelectCopyAsync(selectedCopy, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception)
            {
                if (generation == _achievementSummaryGeneration)
                {
                    count.Text = string.Empty;
                    card.Visibility = Visibility.Hidden;
                    panel.Visibility = Visibility.Visible;
                    onVisibilityResolved?.Invoke(false);
                }
            }
        });
        return panel;
    }

    private static string AchievementCopyPreference(long gameId) => $"controller.achievements.copy.{gameId}";

    private async Task LoadAchievementSummaryAsync(Game game, GameCopy copy, StackPanel panel, Button card, TextBlock count,
        ProgressBar progress, TextBlock tiers, StackPanel highlights, bool includeHighlights, bool fromHome,
        Func<bool> isCurrent, Action<bool>? onVisibilityResolved, CancellationToken cancellationToken)
    {
        var view = await Task.Run(() => _vm.AchievementReads.GetCopyViewAsync(copy.Id, ct: cancellationToken), cancellationToken);
        if (_closed || cancellationToken.IsCancellationRequested || !isCurrent()) return;
        var verified = view.Achievements.Where(item => item.IsVerified).ToArray();
        var unavailableStatus = view.Status.Contains("no publica logros", StringComparison.OrdinalIgnoreCase)
            || view.Status.Contains("no ofrece logros sincronizables", StringComparison.OrdinalIgnoreCase)
            || view.Status.Contains("no expone el progreso", StringComparison.OrdinalIgnoreCase)
            || view.Status.Contains("does not publish achievements", StringComparison.OrdinalIgnoreCase)
            || view.Status.Contains("does not expose progress", StringComparison.OrdinalIgnoreCase);
        if (verified.Length == 0 || unavailableStatus)
        {
            count.Text = string.Empty;
            card.Visibility = Visibility.Hidden;
            panel.Visibility = Visibility.Visible;
            onVisibilityResolved?.Invoke(false);
            return;
        }

        panel.Visibility = Visibility.Visible;
        card.Visibility = Visibility.Visible;
        count.Visibility = Visibility.Visible;
        onVisibilityResolved?.Invoke(true);
        var unlocked = verified.Count(item => item.IsUnlocked);
        var known = verified.Count(item => item.State != AchievementState.Unknown);
        var complete = view.CatalogComplete && view.ProgressComplete && verified.Length == view.Achievements.Count
            && verified.Length > 0 && verified.All(item => item.State != AchievementState.Unknown);

        count.Text = complete
            ? (unlocked == verified.Length
                ? LocalizationService.Format("{0} de {1} · Completado al 100 %", unlocked, verified.Length)
                : LocalizationService.Format("{0} de {1} · {2} completado", unlocked, verified.Length,
                    ((double)unlocked / verified.Length).ToString("P0", CultureInfo.CurrentCulture)))
            : (known == 0
                ? LocalizationService.Format("{0} logros en el catálogo", verified.Length)
                : LocalizationService.Format("{0} de {1} desbloqueados · progreso incompleto", unlocked, verified.Length));

        progress.Visibility = complete ? Visibility.Visible : Visibility.Collapsed;
        progress.Value = complete ? (double)unlocked / verified.Length : 0;
        var extras = new List<string>();
        var hideEpicMedalSummary = fromHome && string.Equals(copy.Store, "Epic", StringComparison.OrdinalIgnoreCase);
        if (!hideEpicMedalSummary)
        {
            foreach (var tier in new[] { ("Bronze", "Bronce"), ("Silver", "Plata"), ("Gold", "Oro"), ("Platinum", "Platino") })
            {
                var items = verified.Where(item => string.Equals(item.Tier, tier.Item1, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (items.Length > 0) extras.Add($"{LocalizationService.Translate(tier.Item2)}: {items.Count(item => item.IsUnlocked)}/{items.Length}");
            }
            var awards = (view.Awards ?? []).GroupBy(award => award.AwardType, StringComparer.OrdinalIgnoreCase)
                .Select(group => $"{LocalizationService.Translate(TranslateAward(group.Key))} × {group.Count()}").ToArray();
            if (awards.Length > 0) extras.Add(LocalizationService.Format("Premios oficiales de Epic: {0}", string.Join(", ", awards)));
        }
        tiers.Text = string.Join(" · ", extras);
        tiers.Visibility = extras.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        highlights.Children.Clear();
        if (includeHighlights)
        {
            var unlockedAchievements = verified.Where(item => item.IsUnlocked).ToArray();
            var mostRecent = unlockedAchievements.Where(item => item.UnlockedAtUtc is not null)
                .OrderByDescending(item => item.UnlockedAtUtc).FirstOrDefault();
            var rarest = unlockedAchievements.Where(item => item.RarityPercent is >= 0 and <= 100)
                .OrderBy(item => item.RarityPercent).ThenByDescending(item => item.UnlockedAtUtc).FirstOrDefault();

            if (mostRecent is not null)
                highlights.Children.Add(CreateAchievementHighlight(LocalizationService.Translate("Most recent achievement"), mostRecent));
            if (rarest is not null && rarest.ExternalId != mostRecent?.ExternalId)
                highlights.Children.Add(CreateAchievementHighlight(LocalizationService.Translate("Rarest unlocked achievement"), rarest));
            highlights.Visibility = highlights.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        var timestamp = view.LastSyncedAtUtc is { } synced ? " · " + LocalizationService.Translate("Actualizado ") + synced.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture) : "";
        AutomationProperties.SetName(card, LocalizationService.Format("Abrir logros de {0}: {1}{2}{3}", game.Title, count.Text,
            string.IsNullOrWhiteSpace(view.AccountName) ? "" : " · " + view.AccountName, timestamp));
    }

    private Border CreateAchievementHighlight(string heading, GameAchievement achievement)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(4), ClipToBounds = true };
        icon.SetResourceReference(BackgroundProperty, "RaisedBrush");
        if (ResolveArtwork(achievement.IconUrl, 96) is { } iconSource)
            icon.Child = new Image { Source = iconSource, Stretch = System.Windows.Media.Stretch.UniformToFill };
        else
        {
            var fallback = RawText(achievement.Name.Length > 0 ? achievement.Name[..1] : "•", 23);
            fallback.HorizontalAlignment = HorizontalAlignment.Center;
            fallback.VerticalAlignment = VerticalAlignment.Center;
            icon.Child = fallback;
        }
        row.Children.Add(icon);

        var description = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock
        {
            Text = heading, FontSize = 14, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        title.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
        description.Children.Add(title);
        var name = new TextBlock
        {
            Text = achievement.Name, FontSize = 17, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 48
        };
        description.Children.Add(name);
        var metadata = achievement.DetailLabel;
        if (!string.IsNullOrWhiteSpace(metadata))
        {
            var detail = new TextBlock { Text = metadata, FontSize = 14, TextWrapping = TextWrapping.Wrap };
            detail.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
            description.Children.Add(detail);
        }
        Grid.SetColumn(description, 1);
        row.Children.Add(description);

        return new Border { Child = row, Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(0, 3, 0, 0) };
    }

    private static string TranslateAward(string awardType) => awardType.ToUpperInvariant() switch
    {
        "PLATINUM" => "Platino",
        "GOLD" => "Oro",
        "SILVER" => "Plata",
        "BRONZE" => "Bronce",
        _ => awardType
    };

    private void OpenGameAchievements(Game game, GameCopy copy, bool fromHome)
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        SaveCurrentViewPosition();
        _detail = game;
        _achievementCopyId = copy.Id;
        _achievementFromHome = fromHome;
        _achievementPage = true;
        _bodyScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _libraryPager.Visibility = Visibility.Collapsed;
        ApplyConsoleShellPresentation();
        _vm.SelectLibraryGameCommand.Execute(game);
        _vm.SelectedGameCopy = copy;
        Render();
    }

    private void RenderGameAchievements()
    {
        _achievementPage = true;
        ApplyConsoleShellPresentation();
        ClearBindings();
        HideConsoleFocus();
        _body.Children.Clear();
        _bodyScroll.Visibility = Visibility.Collapsed;
        _achievementSurface.Children.Clear();
        _achievementSurface.RowDefinitions.Clear();
        _achievementSurface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _achievementSurface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _achievementSurface.Visibility = Visibility.Visible;
        var game = _detail!;
        if (_previewGame?.Id != game.Id) _background.Source = null;
        ApplyPreviewArtwork(WithCachedPreviewArtwork(game));
        _vm.SelectedGame = game;
        var available = game.SourceCopies.Where(copy => Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements(copy.Store)).ToArray();
        var chosen = available.FirstOrDefault(copy => copy.Id == _achievementCopyId)
            ?? available.FirstOrDefault(copy => copy.Store == "Steam")
            ?? available.FirstOrDefault(copy => copy.Store == "Epic")
            ?? available.FirstOrDefault()
            ?? game.SourceCopies.FirstOrDefault();
        if (chosen is not null)
        {
            _achievementCopyId = chosen.Id;
            _vm.SelectedGameCopy = chosen;
        }

        var panel = new StackPanel();
        var title = new Grid { Tag = "achievement-game-title", Height = 76, MaxWidth = 620,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 12) };
        AutomationProperties.SetName(title, game.Title);
        var fallback = RawText(game.Title, 32);
        fallback.VerticalAlignment = VerticalAlignment.Center;
        title.Children.Add(fallback);
        var logoSource = game.LogoSource;
        if (logoSource is null && _homeMediaSteamIds.TryGetValue(game.Id, out var appId))
            logoSource = (game with { MediaSteamAppId = appId }).LogoSource;
        logoSource ??= _mediaGalleryService?.GetCachedTitleLogoPath(game);
        if (ResolveArtwork(logoSource, 700) is { } artwork)
        {
            var logo = new Image { Stretch = Stretch.Uniform, MaxHeight = 76, MaxWidth = 620,
                HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
            title.Children.Add(logo);
            void ShowLogo()
            {
                if (_closed || _detail?.Id != game.Id || !_achievementPage
                    || artwork is not BitmapSource bitmap || bitmap.PixelWidth <= 1 || bitmap.PixelHeight <= 1) return;
                logo.Source = PrepareHomeLogo(logoSource!, artwork);
                fallback.Visibility = Visibility.Collapsed;
                logo.Visibility = Visibility.Visible;
            }
            if (artwork is BitmapImage { IsDownloading: true } downloading)
                downloading.DownloadCompleted += (_, _) => ShowLogo();
            else ShowLogo();
        }
        panel.Children.Add(title);
        var controls = new StackPanel();
        if (available.Length > 1)
        {
            var options = available.Select(copy => (copy.Id.ToString(CultureInfo.InvariantCulture), copy.DisplayLabel)).ToArray();
            var copySelector = CreateConsoleValueSelector("achievement-copy", "Copia de logros",
                "Elige la tienda de la que se muestran los logros.", "Logros",
                chosen?.Id.ToString(CultureInfo.InvariantCulture) ?? options[0].Item1, options, value =>
            {
                if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var copyId)) return;
                var selected = available.FirstOrDefault(copy => copy.Id == copyId);
                if (selected is null) return;
                _achievementCopyId = selected.Id;
                _vm.SelectedGameCopy = selected;
                _ = Safe(() => _store.SetPreferenceAsync(AchievementCopyPreference(game.Id), selected.Id.ToString(CultureInfo.InvariantCulture)));
            });
            copySelector.Row.Margin = new Thickness(0, 0, 0, 10);
            controls.Children.Add(copySelector.Row);
        }
        var filterOptions = _vm.AchievementFilters.Select(option => (option.Id, option.Label)).ToArray();
        var filter = CreateConsoleValueSelector("achievement-filter", "Filtrar logros", "Elige qué logros se muestran.", "Filtros",
            _vm.SelectedAchievementFilter, filterOptions, value => _vm.SelectedAchievementFilter = value);
        var orderOptions = _vm.AchievementSortOptions.Select(option => (option.Id, option.Label)).ToArray();
        var order = CreateConsoleValueSelector("achievement-sort", "Ordenar logros", "Elige cómo se ordena la lista.", "Biblioteca",
            _vm.SelectedAchievementSort, orderOptions, value => _vm.SelectedAchievementSort = value);
        void StyleToolbar(Button button, FrameworkElement icon)
        {
            button.SetResourceReference(StyleProperty, "DownloadSelectionButton");
            button.Background = Brushes.Transparent;
            button.SetResourceReference(BorderBrushProperty, "LineBrush");
            button.BorderThickness = new Thickness(1); button.Width = 64; button.Height = 64;
            button.MinWidth = 0; button.MinHeight = 0; button.Padding = new Thickness(12);
            button.Margin = new Thickness(6, 0, 0, 0); button.Content = icon;
            ApplyConsoleIconBrush(button, icon);
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
        }
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var search = DownloadSelectionIconButton("achievement:search", "Buscar logros", DownloadSearchIcon(), () => OpenInlineSearch());
        StyleToolbar(search, DownloadSearchIcon()); toolbar.Children.Add(search);
        var sync = AsyncButton("Sincronizar logros", () => _vm.SyncAchievementsCommand.ExecuteAsync());
        sync.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("CanSyncSelectedCopy"));
        var syncIcon = ControllerIcons.Create("Actualizar", 26);
        StyleToolbar(sync, syncIcon); toolbar.Children.Add(sync);
        var sortIcon = ControllerIcons.Create("Biblioteca", 26);
        StyleToolbar(order.Row, sortIcon); toolbar.Children.Add(order.Row);
        StyleToolbar(filter.Row, DownloadFilterIcon()); toolbar.Children.Add(filter.Row);
        _achievementToolbarButtons = [search, sync, order.Row, filter.Row];
        AddTrophySummary(panel, toolbar);
        panel.Children.Add(controls);
        var list = new ListBox { FontSize = 22, HorizontalContentAlignment = HorizontalAlignment.Stretch, ItemsSource = _vm.VisibleAchievements, ItemTemplate = AchievementRowTemplate() };
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleAchievementList(list, UsesModernConsolePresentation);
        AutomationProperties.SetName(list, LocalizationService.Translate("Lista de logros"));
        ListBoxItem? pressedAchievementItem = null;
        list.PreviewMouseLeftButtonDown += (_, e) => pressedAchievementItem = ParentListItem(e.OriginalSource as DependencyObject);
        list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            var releasedItem = ParentListItem(e.OriginalSource as DependencyObject);
            var pressed = pressedAchievementItem;
            pressedAchievementItem = null;
            if (releasedItem is null || !ReferenceEquals(releasedItem, pressed) || _modal is not null) return;
            if (TryOpenAchievementDetail(releasedItem)) e.Handled = true;
        };
        NotifyCollectionChangedEventHandler visibleChanged = (_, _) => ScheduleAccessibilityAppearance();
        _vm.VisibleAchievements.CollectionChanged += visibleChanged;
        _unwire.Add(() => _vm.VisibleAchievements.CollectionChanged -= visibleChanged);
        // Reserve room inside the list viewport for the external focus outline on all edges.
        list.Padding = new Thickness(FocusOutlineExtent);
        Grid.SetIsSharedSizeScope(list, true);
        _achievementSurface.Children.Add(FocusOutlineViewport(panel));
        _achievementListScroll.Content = list;
        Grid.SetRow(_achievementListScroll, 1);
        _achievementSurface.Children.Add(_achievementListScroll);
        _achievementBackButton?.Focus();
        ScheduleAccessibilityAppearance();
    }
}
