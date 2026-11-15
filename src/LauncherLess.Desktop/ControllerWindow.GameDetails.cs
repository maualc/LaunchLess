using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using System.Globalization;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace LauncherLess.Desktop;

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
    private string[] _previewArtworkCandidates = [];
    private int _previewArtworkCandidateIndex = -1;
    private int _previewArtworkGeneration;
    private bool _previewArtworkPending;
    private Game? _previewGame;
    private MetadataImagePresentation _previewArtworkPresentation = MetadataImagePresentation.Standard;
    private double HomeInfoTopMargin => Math.Clamp((Height - 768) * .65, 0, Math.Min(Height * .15, 170));

    // Keep a bounded set of prepared titles alive between visits. The shared image
    // converter deliberately holds only weak references.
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

    private void PreviewGame(Game game)
    {
        ++_previewRequest;
        if (game.MediaSteamAppId is null && _homeMediaSteamIds.TryGetValue(game.Id, out var mediaId))
            game = game with { MediaSteamAppId = mediaId };
        if (_homePromotionalBackgrounds.TryGetValue(game.Id, out var promotionalBackground) && game.PromotionalBackgroundPath != promotionalBackground)
            game = game with { PromotionalBackgroundPath = promotionalBackground };
        _focusedGame = game.Id;
        var home = _screen == "Inicio" && _detail is null;
        _previewGame = game;
        _previewArtworkCandidates = game.HeroArtworkCandidates
            .Where(source => !string.IsNullOrWhiteSpace(source)).Select(source => source!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _previewArtworkCandidateIndex = -1;
        SetNextPreviewArtwork();
        _notice.Text = "";

        if (!home) { CancelHomeScreenshots(); return; }
        _homeInfo.Children.Clear();
        _homePrimaryActionButton = null;
        _homeMoreButton = null;
        _homeFavoriteButton = null;
        _homeAchievementButton = null;
        var logoHeight = Height < 900 ? 66 : Math.Clamp(Height * .12, 70, 130);
        var logoSource = game.LogoSource;
        var gameLogo = logoSource is not null && _homeLogos.TryGetValue(logoSource, out var preparedLogo)
            ? preparedLogo : ResolveArtwork(logoSource, 700);
        var titleSlot = new Grid
        {
            Height = logoHeight + 8,
            MaxWidth = Width * .48,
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
                MaxWidth = Width * .48, HorizontalAlignment = HorizontalAlignment.Left,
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
                    if (!_closed && _previewGame?.Id == game.Id) Ready();
                };
            }
            else Ready();
        }
        AnimateHomeGameTitle(titleSlot);
        _homeInfo.Children.Add(titleSlot);
        _homeInfo.Children.Add(HomeSourceAndPlaytime(game));

        var playCopy = ChoosePlayCopy(game);
        var actions = new WrapPanel();
        if (playCopy is not null)
        {
            var play = AsyncButton(InitialActionLabel(playCopy), () => RunPrimaryActionAsync(game, playCopy));
            var playCapability = _gameInstall.GetActionCapability(playCopy);
            play.IsEnabled = playCapability.Available;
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
        }
        _homeMoreButton = MoreActionsButton(game);
        actions.Children.Add(_homeMoreButton);
        _homeFavoriteButton = CreateHomeFavoriteButton(game);
        actions.Children.Add(_homeFavoriteButton);
        _homeInfo.Children.Add(actions);

        var summary = CreateAchievementSummary(game, true);
        _homeAchievementButton = summary.Children.OfType<Button>().FirstOrDefault();
        if (Height < 900) summary.Margin = new Thickness(0);
        _homeInfo.Children.Add(summary);
        _homeMediaRefreshRequired = false;
        ScheduleHomeScreenshots(game);
        _homeInfo.Margin = new Thickness(22, Math.Max(0, HomeInfoTopMargin - Math.Max(0, logoHeight - 78)), 0, 0);
        _homeInfo.MaxWidth = Math.Max(400, Width * .48);
        _homeInfo.HorizontalAlignment = HorizontalAlignment.Left;
        _homeInfo.SetValue(TextElement.ForegroundProperty, Brushes.White);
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

    private void AnimateHomeGameTitle(UIElement title)
    {
        if (!MotionEnabled || _consoleProfileSigningIn || _loadingScreen is not null) return;
        var rise = new TranslateTransform();
        title.RenderTransform = rise;
        var duration = TimeSpan.FromMilliseconds(260);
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

            var duration = TimeSpan.FromMilliseconds(300);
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

    private UIElement HomeSourceAndPlaytime(Game game)
    {
        var line = RawText("", 20);
        var copies = game.SourceCopies.GroupBy(copy => copy.DisplayLabel, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        for (var index = 0; index < copies.Length; index++)
        {
            if (index > 0) line.Inlines.Add(new Run(" · "));
            if (HomeStoreLogo(copies[index].Store) is { } logo)
                line.Inlines.Add(new InlineUIContainer(logo) { BaselineAlignment = BaselineAlignment.Center });
            line.Inlines.Add(new Run(copies[index].DisplayLabel));
        }
        if (copies.Length > 0) line.Inlines.Add(new Run(" · "));
        line.Inlines.Add(new Run(game.PlaytimeLabel));
        return line;
    }

    private static UIElement? HomeStoreLogo(string store)
    {
        if (StoreLogos.AssetFor(store) is not { } asset) return null;
        var value = HomeStoreLogoGeometryConverter.Convert(asset, typeof(Geometry), null!, CultureInfo.CurrentCulture);
        if (value is not Geometry geometry) return null;
        return new Viewbox
        {
            Width = 21, Height = 21, Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new System.Windows.Shapes.Path { Data = geometry, Fill = Brushes.White, Stretch = Stretch.Uniform }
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

        var layout = new Grid
        {
            Margin = new Thickness(22, 12, 22, 12)
        };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.55, GridUnitType.Star) });

        var information = new StackPanel();
        var identity = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var cover = new Border { Width = 110, Height = 146, ClipToBounds = true, BorderThickness = new Thickness(1) };
        cover.SetResourceReference(BackgroundProperty, "RaisedBrush");
        cover.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var coverContent = new Grid();
        var initials = RawText(game.Initials, 30);
        initials.HorizontalAlignment = HorizontalAlignment.Center;
        initials.VerticalAlignment = VerticalAlignment.Center;
        coverContent.Children.Add(initials);
        coverContent.Children.Add(new Image { Source = ResolveArtwork(game.ArtworkSource, 512), Stretch = System.Windows.Media.Stretch.UniformToFill });
        cover.Child = coverContent;
        identity.Children.Add(cover);

        var titleInformation = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (ResolveArtwork(game.LogoSource, 600) is { } logo)
            titleInformation.Children.Add(new Image { Source = logo, Stretch = Stretch.Uniform, Height = 74, MaxWidth = 440, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) });
        else
        {
            var title = RawText(game.Title, 34);
            title.TextWrapping = TextWrapping.Wrap;
            titleInformation.Children.Add(title);
        }
        var company = new TextBlock { FontSize = 17, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0), Visibility = Visibility.Collapsed };
        company.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
        titleInformation.Children.Add(company);
        var source = RawText(game.CopiesLabel, 15);
        source.TextWrapping = TextWrapping.Wrap;
        source.Margin = new Thickness(0, 6, 0, 0);
        titleInformation.Children.Add(source);
        Grid.SetColumn(titleInformation, 2);
        identity.Children.Add(titleInformation);
        if (UsesModernConsolePresentation)
        {
            identity.Margin = new Thickness(0);
            var identitySurface = new Border
            {
                Child = identity, Padding = new Thickness(20), Margin = new Thickness(0, 0, 0, 18),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0)
            };
            information.Children.Add(identitySurface);
        }
        else information.Children.Add(identity);

        var actions = new StackPanel { Margin = new Thickness(0, 0, 0, 20) };
        var selectedCopy = actionCopies.FirstOrDefault(copy => copy.Id == _detailPlayCopyId);
        var partialSupportNotice = _partial ? Text("Esta copia puede requerir teclado o ratón.", 17) : null;
        if (partialSupportNotice is not null) partialSupportNotice.Visibility = Visibility.Collapsed;
        if (_screen == "Biblioteca" && !_libraryCompatibleOnly && game.Copies.Count == 0)
            actions.Children.Add(Text("No hay juegos con compatibilidad verificada para este mando.", 17));
        if (actionCopies.Count > 1)
        {
            var copyOptions = actionCopies.Select(copy => (copy.Id.ToString(CultureInfo.InvariantCulture), copy.DisplayLabel)).ToArray();
            var selector = CreateConsoleValueSelector("detail-copy", "Copia", "Elige qué copia instalar o iniciar.", "Biblioteca",
                selectedCopy?.Id.ToString(CultureInfo.InvariantCulture) ?? copyOptions[0].Item1, copyOptions, value =>
            {
                var selected = actionCopies.FirstOrDefault(copy => copy.Id.ToString(CultureInfo.InvariantCulture) == value);
                if (selected is null) return;
                _detailPlayCopyId = selected.Id;
                ScheduleSteamTrailerPreview(game, selected);
                _ = RefreshDetailActionAsync(game, selected, generation);
                if (partialSupportNotice is not null)
                    _ = RefreshPartialSupportNoticeAsync(game, selected, generation, partialSupportNotice);
            });
            selector.Row.Margin = new Thickness(0, 0, 0, 12);
            actions.Children.Add(selector.Row);
        }

        var actionRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (selectedCopy is not null)
        {
            _detailPrimaryButton = AsyncButton(InitialActionLabel(selectedCopy), () => RunDetailPrimaryActionAsync(game, generation));
            var actionCapability = _gameInstall.GetActionCapability(selectedCopy);
            _detailPrimaryButton.IsEnabled = actionCapability.Available;
            _detailPrimaryButton.ToolTip = LocalizationService.Translate(actionCapability.Reason);
            _detailPrimaryButton.Tag = "console-play";
            LauncherLess.Desktop.Presentation.ConsoleComponents.StylePrimaryButton(_detailPrimaryButton, UsesModernConsolePresentation);
            _detailPrimaryButton.SetResourceReference(ForegroundProperty, UsesModernConsolePresentation ? "AccentBrush" : "AccentTextBrush");
            if (UsesModernConsolePresentation)
                _detailPrimaryButton.SetResourceReference(StyleProperty, "ConsoleDetailButton");
            _detailPrimaryButton.FontSize = 25;
            _detailPrimaryButton.MinHeight = 64;
            _detailPrimaryButton.Height = 64;
            _detailPrimaryButton.Margin = new Thickness(0, 0, 8, 0);
            _detailPrimaryButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            actionRow.Children.Add(_detailPrimaryButton);
            _ = RefreshDetailActionAsync(game, selectedCopy, generation);
        }

        var favoriteLabel = game.IsFavorite ? "Quitar de favoritos" : "Añadir a favoritos";
        var favorite = Button(favoriteLabel, () => _ = Safe(() => ToggleDetailFavoriteAsync(game, generation)));
        favorite.Width = 64;
        favorite.MinHeight = 64;
        favorite.Height = 64;
        favorite.Padding = new Thickness(0);
        favorite.Margin = new Thickness(0, 0, 6, 0);
        favorite.HorizontalAlignment = HorizontalAlignment.Stretch;
        favorite.Content = new System.Windows.Shapes.Path
        {
            Data = LauncherLess.Desktop.Presentation.ControllerIcons.FavoriteGeometry,
            Width = 25,
            Height = 25,
            Stretch = Stretch.Uniform,
            Stroke = LauncherLess.Desktop.Presentation.ControllerIcons.FavoriteBrush,
            StrokeThickness = 1.8,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = game.IsFavorite ? LauncherLess.Desktop.Presentation.ControllerIcons.FavoriteBrush : Brushes.Transparent
        };
        AutomationProperties.SetName(favorite, LocalizationService.Translate(favoriteLabel));
        AutomationProperties.SetHelpText(favorite, LocalizationService.Translate("Añade o quita este juego de tus favoritos."));
        if (UsesModernConsolePresentation)
            favorite.SetResourceReference(StyleProperty, "ConsoleDetailButton");
        Grid.SetColumn(favorite, 1);
        actionRow.Children.Add(favorite);

        var installedCopies = game.Copies.Where(copy => copy.IsInstalled).ToArray();
        var uninstall = Button("Uninstall", () => ShowDetailUninstallOptions(game, installedCopies));
        uninstall.Width = 64;
        uninstall.MinHeight = 64;
        uninstall.Height = 64;
        uninstall.Padding = new Thickness(0);
        uninstall.Margin = new Thickness(0, 0, 6, 0);
        uninstall.HorizontalAlignment = HorizontalAlignment.Stretch;
        uninstall.IsEnabled = installedCopies.Length > 0;
        uninstall.Content = LauncherLess.Desktop.Presentation.ControllerIcons.Create("Limpiar", 22);
        if (UsesModernConsolePresentation)
            uninstall.SetResourceReference(StyleProperty, "ConsoleDetailButton");
        Grid.SetColumn(uninstall, 2);
        actionRow.Children.Add(uninstall);

        var more = MoreActionsButton(game, detailActionsOnly: true);
        if (UsesModernConsolePresentation)
            more.SetResourceReference(StyleProperty, "ConsoleDetailButton");
        more.Width = 68;
        more.MinWidth = 68;
        more.MinHeight = 64;
        more.Height = 64;
        more.Margin = new Thickness(0);
        more.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(more, 3);
        actionRow.Children.Add(more);
        actions.Children.Add(actionRow);

        if (partialSupportNotice is not null)
        {
            actions.Children.Add(partialSupportNotice);
            _ = RefreshPartialSupportNoticeAsync(game, selectedCopy, generation, partialSupportNotice);
        }
        information.Children.Add(actions);

        var details = new StackPanel();
        details.Children.Add(RawText(LocalizationService.Translate("Información general"), 23));
        details.Children.Add(RawText(game.PlaytimeLabel, 18));
        details.Children.Add(RawText(game.LastPlayedLabel, 16));
        var genres = new TextBlock { FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        genres.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
        details.Children.Add(genres);
        var release = new TextBlock { FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
        release.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
        details.Children.Add(release);
        var description = new TextBlock
        {
            Text = LocalizationService.Translate("Cargando descripción…"), FontSize = 17, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 96, Margin = new Thickness(0, 12, 0, 0)
        };
        details.Children.Add(description);
        var fullDescription = Button("Ver descripción", () => ShowFullDescription(game.Title, description.Text));
        if (UsesModernConsolePresentation)
        {
            fullDescription.SetResourceReference(StyleProperty, "ConsoleDetailButton");
            fullDescription.MinHeight = 64;
            fullDescription.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        fullDescription.Visibility = Visibility.Collapsed;
        details.Children.Add(fullDescription);
        var detailsSurface = new Border { Child = details, Padding = new Thickness(18), Margin = new Thickness(0, 16, 0, 0) };
        if (UsesModernConsolePresentation)
        {
            detailsSurface.Background = Brushes.Transparent;
            detailsSurface.BorderThickness = new Thickness(0);
        }
        information.Children.Add(detailsSurface);

        var informationSurface = new Border { Child = information, Padding = new Thickness(20), Margin = new Thickness(0, 0, 0, 12) };
        if (UsesModernConsolePresentation) informationSurface.Padding = new Thickness(0);
        else LauncherLess.Desktop.Presentation.ConsoleComponents.StyleDetailSurface(informationSurface, false);
        Grid.SetColumn(informationSurface, 0);
        layout.Children.Add(informationSurface);

        var trophyContent = new StackPanel();
        var trophyHeading = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        trophyHeading.Children.Add(RawText(LocalizationService.Translate("Logros"), 30));
        trophyContent.Children.Add(trophyHeading);
        var achievementSummary = CreateAchievementSummary(game, false);
        achievementSummary.Margin = new Thickness(0);
        trophyContent.Children.Add(achievementSummary);
        var trailerHost = new Border { Margin = new Thickness(0, 12, 0, 0), Height = 300, ClipToBounds = true };
        _detailTrailerHost = trailerHost;
        trailerHost.SizeChanged += (_, e) =>
        {
            var height = Math.Clamp(e.NewSize.Width * 9 / 16, 180, 520);
            if (Math.Abs(trailerHost.Height - height) > 1) trailerHost.Height = height;
        };
        trophyContent.Children.Add(trailerHost);
        var trophySurface = new Border { Child = trophyContent, Padding = new Thickness(22), Margin = new Thickness(0, 0, 0, 12) };
        if (UsesModernConsolePresentation) trophySurface.Padding = new Thickness(0);
        else LauncherLess.Desktop.Presentation.ConsoleComponents.StyleDetailSurface(trophySurface, false);
        Grid.SetColumn(trophySurface, 2);
        layout.Children.Add(trophySurface);
        _body.Children.Add(layout);

        _ = LoadGameDescriptionAsync(game.Id, description, fullDescription, company, genres, release, generation);
        if (_restoreDetailAchievementFocus)
        {
            _restoreDetailAchievementFocus = false;
            FocusFirst(achievementSummary);
        }
        else if (_detailPrimaryButton is not null) FocusFirst(_detailPrimaryButton);
        else FocusFirst(actions);
        ScheduleSteamTrailerPreview(game, selectedCopy);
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
            () => _vm.GameLauncher.IsGameSessionActive(game.Id));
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
            && (window is GameSaveManagerWindow or GameSaveRestoreReviewWindow));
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

    private async Task LoadGameDescriptionAsync(long gameId, TextBlock target, Button fullDescription,
        TextBlock company, TextBlock genres, TextBlock release, int generation)
    {
        try
        {
            var metadata = await Task.Run(() => _store.GetMetadataSnapshotAsync(gameId));
            if (_closed || _detail?.Id != gameId || generation != _detailsRenderGeneration) return;
            var value = metadata.GetDisplayValue(GameMetadataField.Description);
            target.Text = value.Length > 0 ? value : LocalizationService.Translate("Descripción no disponible.");
            fullDescription.Visibility = value.Length > 160 ? Visibility.Visible : Visibility.Collapsed;

            var companies = new[] { metadata.GetDisplayValue(GameMetadataField.Developers), metadata.GetDisplayValue(GameMetadataField.Publishers) }
                .Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.CurrentCultureIgnoreCase);
            company.Text = string.Join(" · ", companies);
            company.Visibility = string.IsNullOrWhiteSpace(company.Text) ? Visibility.Collapsed : Visibility.Visible;
            genres.Text = metadata.GetDisplayValue(GameMetadataField.Genres);
            genres.Visibility = string.IsNullOrWhiteSpace(genres.Text) ? Visibility.Collapsed : Visibility.Visible;
            release.Text = metadata.GetDisplayValue(GameMetadataField.ReleaseDate);
            release.Visibility = string.IsNullOrWhiteSpace(release.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed && _detail?.Id == gameId && generation == _detailsRenderGeneration)
                target.Text = LocalizationService.Translate("No se pudo cargar la descripción guardada.");
        }
    }

    private void ShowFullDescription(string title, string description)
    {
        var panel = new StackPanel();
        panel.Children.Add(RawText(title + " · " + LocalizationService.Translate("Descripción"), 30));
        panel.Children.Add(new TextBlock { Text = description, FontSize = 22, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 20) });
        panel.Children.Add(Button("Volver a la ficha", Dismiss));
        ShowModal(panel);
        if (_modal is Border modalSurface)
            LauncherLess.Desktop.Presentation.ConsoleComponents.StyleDetailSurface(modalSurface, UsesModernConsolePresentation);
    }

    private async Task RefreshDetailActionAsync(Game game, GameCopy copy, int generation)
    {
        var capability = _gameInstall.GetActionCapability(copy);
        if (_closed || _detail?.Id != game.Id || generation != _detailsRenderGeneration
            || _detailPlayCopyId != copy.Id || _detailPrimaryButton is null) return;
        _detailPrimaryButton.Content = LocalizationService.Translate(capability.Label);
        _detailPrimaryButton.IsEnabled = capability.Available;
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
        button.IsEnabled = capability.Available;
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
        if (_previewGame?.Id != game.Id || _homeInfo.Children.Count == 0)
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
        var compatibleIds = game.Copies.Select(copy => copy.Id).ToHashSet();
        return copies.FirstOrDefault(copy => compatibleIds.Contains(copy.Id) && copy.IsInstalled)
            ?? copies.FirstOrDefault(copy => compatibleIds.Contains(copy.Id))
            ?? copies.FirstOrDefault(copy => IsInstallAction(copy) && !copy.IsInstalled)
            ?? copies.FirstOrDefault(copy => !copy.IsInstalled);
    }

    private string InitialActionLabel(GameCopy copy) => _gameInstall.GetActionCapability(copy).Label;

    private async Task RunPrimaryActionAsync(Game game, GameCopy copy)
    {
        var capability = _gameInstall.GetActionCapability(copy);
        if (!capability.Available) throw new InvalidOperationException(capability.Reason);
        if (capability.ActionId == "install.managed")
        {
            _vm.RequestDownload(game, copy, "Install");
            _notice.Text = LocalizationService.Format("Se ha añadido {0} a la preparación de descarga.", game.Title);
            return;
        }
        if (capability.ActionId == "install.client")
        {
            await _gameInstall.RequestInstallAsync(copy);
            _notice.Text = LocalizationService.Format("Instalación solicitada en {0}. Vuelve a LauncherLess al terminar para actualizar el estado.", copy.Store);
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

    private StackPanel CreateAchievementSummary(Game game, bool fromHome)
    {
        var summaryHeight = fromHome ? (Height < 900 ? 80 : 100) : 96;
        var panel = new StackPanel { Margin = new Thickness(0, 18, 0, 4), MaxWidth = fromHome ? 620 : double.PositiveInfinity, MinHeight = summaryHeight,
            HorizontalAlignment = fromHome ? HorizontalAlignment.Left : HorizontalAlignment.Stretch };
        var achievementCopies = game.SourceCopies.Where(copy => copy.Store is "Steam" or "Epic").ToArray();
        if (achievementCopies.Length == 0)
        {
            panel.Visibility = Visibility.Hidden;
            return panel;
        }
        var selector = new ComboBox
        {
            ItemsSource = achievementCopies, DisplayMemberPath = "DisplayLabel", FontSize = 19,
            MinHeight = 48, Margin = new Thickness(0, 0, 0, 8), Visibility = achievementCopies.Length > 1 ? Visibility.Visible : Visibility.Collapsed
        };
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(selector, UsesModernConsolePresentation && !fromHome);
        panel.Children.Add(selector);

        var card = Button("Cargando logros…", () =>
        {
            if (selector.SelectedItem is GameCopy copy) OpenGameAchievements(game, copy, fromHome);
        });
        AutomationProperties.SetName(card, LocalizationService.Format("Abrir logros de {0}", game.Title));
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.MinHeight = summaryHeight;
        card.Padding = fromHome ? new Thickness(0, 8, 0, 8) : new Thickness(8);
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(card, UsesModernConsolePresentation && !fromHome);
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
                        : _detail?.Id == gameId), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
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
                    ?? achievementCopies.First(copy => copy.Store == "Epic");
                selector.SelectedItem = selectedCopy;
                initializing = false;
                if (preferred != selectedCopy.Id.ToString(CultureInfo.InvariantCulture))
                    await _store.SetPreferenceAsync(AchievementCopyPreference(gameId), selectedCopy.Id.ToString(CultureInfo.InvariantCulture), cancellationToken);
                await SelectCopyAsync(selectedCopy, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        });
        return panel;
    }

    private static string AchievementCopyPreference(long gameId) => $"controller.achievements.copy.{gameId}";

    private async Task LoadAchievementSummaryAsync(Game game, GameCopy copy, StackPanel panel, Button card, TextBlock count,
        ProgressBar progress, TextBlock tiers, StackPanel highlights, bool includeHighlights, bool fromHome,
        Func<bool> isCurrent, CancellationToken cancellationToken)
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
            return;
        }

        panel.Visibility = Visibility.Visible;
        card.Visibility = Visibility.Visible;
        count.Visibility = Visibility.Visible;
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
        _consoleFocus.Visibility = Visibility.Collapsed;
        _body.Children.Clear();
        _bodyScroll.Visibility = Visibility.Collapsed;
        _achievementSurface.Children.Clear();
        _achievementSurface.RowDefinitions.Clear();
        _achievementSurface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _achievementSurface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _achievementSurface.Visibility = Visibility.Visible;
        var game = _detail!;
        _vm.SelectedGame = game;
        var available = game.SourceCopies.Where(copy => copy.Store is "Steam" or "Epic").ToArray();
        var chosen = available.FirstOrDefault(copy => copy.Id == _achievementCopyId)
            ?? available.FirstOrDefault(copy => copy.Store == "Steam")
            ?? available.FirstOrDefault(copy => copy.Store == "Epic")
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
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleAchievementList(list, UsesModernConsolePresentation);
        AutomationProperties.SetName(list, LocalizationService.Translate("Lista de logros"));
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
