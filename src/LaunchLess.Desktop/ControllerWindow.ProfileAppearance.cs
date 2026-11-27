using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

/// <summary>
/// The second step of making or editing a profile: its background on the left, its colour palette below, and on the right a
/// picture of Home drawn with what is chosen. Nothing is applied to the app until the profile is saved.
/// </summary>
internal sealed record ProfileLook(string Theme, string Style, string Kind, string LocalPath, bool GameArt, string ScreensMode, bool Mixed = false)
{
    public const string DefaultTheme = "default";
    public const string CustomPrefix = "custom:";

    public static ProfileLook NewProfile { get; } =
        new(DefaultTheme, ConsoleAmbientBackground.ThemeDefaultStyle, "ambient", "", GameArt: true, ScreensMode: "game");

    public bool IsCustomTheme => Theme.StartsWith(CustomPrefix, StringComparison.Ordinal);

    /// <summary>The surface and accent palettes the look paints with.</summary>
    public (string Surface, string Accent) Palettes => Theme switch
    {
        DefaultTheme => ("charcoal", "neutral"),
        _ when IsCustomTheme && Theme[CustomPrefix.Length..].Split('|') is [var surface, var accent] => (surface, accent),
        _ => (Theme, Theme)
    };

    /// <summary>Reads the look a profile has from its stored settings (the same ones Console and the appearance settings use).</summary>
    public static ProfileLook FromPreferences(Func<string, string?> read)
    {
        var linked = read("controller.appearance.linked") != "false";
        var surface = AppearancePaletteService.NormalizeSurface(read(linked ? AppearancePaletteService.SurfaceKey : "controller.appearance.surface"));
        var accent = AppearancePaletteService.NormalizeAccent(read(linked ? AppearancePaletteService.AccentKey : "controller.appearance.accent"));
        var theme = AppearancePaletteService.ActiveTheme(surface, accent)?.Key
            ?? (surface == "charcoal" && accent == "neutral" ? DefaultTheme : $"{CustomPrefix}{surface}|{accent}");
        var screens = Mode(read("controller.background.mode"), "game");
        var home = Mode(read("controller.background.homeMode"), screens);
        var kind = home != "game" ? home : screens != "game" ? screens : "ambient";
        // the game's art is the base: a profile that shows it anywhere counts as showing it, and saving puts it everywhere
        return new(theme, ConsoleAmbientBackground.NormalizeStyle(read(ConsoleAmbientBackground.PreferenceKey)), kind,
            read("controller.background.localImage") ?? "", home == "game" || screens == "game", screens, Mixed: (home == "game") != (screens == "game"));
    }

    /// <summary>The settings to store for this look: all of them for a new profile, only what changed for an existing one.</summary>
    public IReadOnlyDictionary<string, string> ToPreferences(ProfileLook initial, bool newProfile)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!IsCustomTheme && (newProfile ? Theme != DefaultTheme : Theme != initial.Theme))
        {
            var (surface, accent) = Palettes;
            values["controller.appearance.linked"] = "false";
            values["controller.appearance.surface"] = surface;
            values["controller.appearance.accent"] = accent;
            // the icons and the focus frame take the palette's accent too
            values["controller.appearance.iconColor"] = "accent";
            values[ConsoleAccessibilitySettings.FocusColorKey] = "accent";
        }
        if (newProfile || Style != initial.Style) values[ConsoleAmbientBackground.PreferenceKey] = Style;
        if (newProfile || GameArt != initial.GameArt || initial.Mixed)
        {
            // the choice for a selected game covers Home and the other Console screens alike
            var mode = GameArt ? "game" : Kind;
            values["controller.background.mode"] = mode;
            values["controller.background.homeMode"] = mode;
        }
        else if (Kind != initial.Kind)
        {
            // only a new background: the screens that showed it show the new one, the ones with the game's art keep it
            if (initial.ScreensMode != "game") values["controller.background.mode"] = Kind;
            if (!GameArt) values["controller.background.homeMode"] = Kind;
        }
        if (Kind == "local" && LocalPath != initial.LocalPath) values["controller.background.localImage"] = LocalPath;
        return values;
    }

    private static string Mode(string? value, string fallback) => value is "ambient" or "solid" or "local" or "game" ? value : fallback;
}

public sealed partial class ControllerWindow
{
    private static readonly Dictionary<string, string> ProfileLookBackgroundLabels = new(StringComparer.Ordinal)
    {
        [ConsoleAmbientBackground.ThemeDefaultStyle] = "ProfileLookBackgroundTheme",
        ["black-stars"] = "ProfileLookBackgroundStars",
        ["black-waves"] = "ProfileLookBackgroundBlackWaves",
        ["blue-waves"] = "ProfileLookBackgroundBlueWaves",
        ["pink-waves"] = "ProfileLookBackgroundPinkWaves",
        ["red-waves"] = "ProfileLookBackgroundRedWaves",
        ["solid"] = "ProfileLookBackgroundSolid",
        ["local"] = "ProfileLookBackgroundLocal"
    };

    private static readonly string[] ProfileLookAnimatedBackgrounds = ["black-stars", "black-waves", "blue-waves", "pink-waves", "red-waves"];

    private static readonly string[] ProfileLookThemeBackgrounds = [ConsoleAmbientBackground.ThemeDefaultStyle];

    private static string ProfileLookBackgroundLabel(string style) => ConsoleWallpapers.IsWallpaperStyle(style)
        ? ConsoleWallpapers.Name(style)
        : LocalizationService.TranslateKey(ProfileLookBackgroundLabels.GetValueOrDefault(style, "ProfileLookBackgroundStars"));

    // the page is laid out for this size and scaled to the screen as a whole
    private const double ProfileLookPageWidth = 1832, ProfileLookPageHeight = 1000;
    // a background tile is a slanted card: its top edge starts Slant to the right of its bottom edge
    private const double LookTileWidth = 126, LookTileHeight = 178, LookTileSlant = 30, LookTileStep = 106;
    private const string MoreBackgroundsTag = "profile-look-more-backgrounds";

    private Action? _profileLookBack;
    private Func<ControllerAction, FrameworkElement?, bool>? _profileLookDirectional;

    private async Task<ProfileLook> ReadProfileLookAsync(LocalProfileInfo? profile)
    {
        if (profile is null) return ProfileLook.NewProfile;
        string[] keys =
        [
            "controller.appearance.linked", AppearancePaletteService.SurfaceKey, AppearancePaletteService.AccentKey,
            "controller.appearance.surface", "controller.appearance.accent", ConsoleAmbientBackground.PreferenceKey,
            "controller.background.mode", HomeBackgroundPreferenceKey, "controller.background.localImage"
        ];
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in keys) values[key] = await _store.GetLocalProfilePreferenceAsync(profile.Id, key);
        return ProfileLook.FromPreferences(key => values.GetValueOrDefault(key));
    }

    /// <summary>
    /// Replaces the name and avatar page of the profile dialog with the look page: the backgrounds and below them the palettes on the
    /// left, Home as it would look on the right. The last background card opens every background with a large preview.
    /// <paramref name="save"/> stores the profile with the look; B or Back returns to the first page with everything kept.
    /// </summary>
    private async Task ShowProfileLookStepAsync(Border panel, UIElement firstStep, Button returnFocus, LocalProfileInfo? editing,
        Func<ProfileLook, ProfileLook, Task> save)
    {
        var initial = await ReadProfileLookAsync(editing);
        if (_closed || _quickProfileCreationLayer is null) return;
        var look = initial;
        string? previewTheme = null, previewBackground = null;
        // the picture a profile already has stays on offer; a new one is chosen in the settings
        ImageSource? localImage = initial.Kind == "local" && !string.IsNullOrWhiteSpace(initial.LocalPath)
            ? await LoadConsoleBackgroundImageAsync(initial.LocalPath) : null;
        if (_closed || _quickProfileCreationLayer is null) return;

        var previewQueued = false;
        var paletteTiles = new List<(string Theme, Button Button, Border Face)>();
        var backgroundTiles = new List<(string Style, Button Button, Polygon Outline)>();
        var thumbnails = new List<(FrameworkElement Host, ConsoleAmbientBackground? Ambient)>();
        var gameBackgroundChoices = new List<(bool GameArt, Button Button, Border Face)>();
        var preview = BuildProfileLookPreview();
        var activePreview = preview;
        Action<RenderTargetBitmap>? animatePreview = null, fadePreview = null;
        var paletteStrip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 18, 0, 0), Height = 22, Tag = "profile-look-palette-strip" };
        var paletteName = QuickMenuText("", 24);
        string? stripTheme = null;
        var paletteLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        Button? moreTile = null;
        Polygon? moreOutline = null;
        var mainStyles = ConsoleWallpapers.Featured.Select(ConsoleWallpapers.Style).Concat(ProfileLookAnimatedBackgrounds).Append("solid").ToHashSet(StringComparer.Ordinal);
        var status = QuickMenuText("", 16);
        var lookRoot = new Viewbox { Stretch = Stretch.Uniform };
        var page = new Grid { Width = ProfileLookPageWidth, Height = ProfileLookPageHeight };
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(790) });
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var title = QuickMenuText(LocalizationService.TranslateKey("ProfileLookTitle"), 30);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 0, 16);
        Grid.SetColumnSpan(title, 2);
        page.Children.Add(title);

        // ---- left: the backgrounds (the pictures, then the animated ones, the plain colour and more), then the colour palettes ----
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        Grid.SetRow(left, 1);
        page.Children.Add(left);
        left.Children.Add(SectionLabel("ProfileLookBackgrounds"));
        var backgroundRows = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
        left.Children.Add(backgroundRows);
        var pictures = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        foreach (var id in ConsoleWallpapers.Featured)
            pictures.Children.Add(BackgroundTile(ConsoleWallpapers.Style(id), 1, backgroundTiles));
        backgroundRows.Children.Add(pictures);
        var others = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        foreach (var style in ProfileLookAnimatedBackgrounds.Append("solid"))
            others.Children.Add(BackgroundTile(style, 1, backgroundTiles));
        moreTile = MoreTile();
        others.Children.Add(moreTile);
        backgroundRows.Children.Add(others);

        left.Children.Add(SectionLabel("ProfileLookPalettes", top: 14));
        var palettes = new UniformGrid { Columns = 5, HorizontalAlignment = HorizontalAlignment.Left };
        left.Children.Add(palettes);
        var paletteChoices = new List<(string Theme, string Name, string[] Colors, string Accent)>();
        if (initial.IsCustomTheme)
        {
            var (surface, accent) = initial.Palettes;
            paletteChoices.Add((initial.Theme, LocalizationService.TranslateKey("ProfileLookPaletteCurrent"), PaletteColors(surface), AccentColor(accent)));
        }
        paletteChoices.Add((ProfileLook.DefaultTheme, LocalizationService.TranslateKey("ProfileLookPaletteDefault"), PaletteColors("charcoal"), AccentColor("neutral")));
        paletteChoices.AddRange(AppearanceThemeCatalog.All.Select(theme => (theme.Key, theme.Name, theme.Surface, theme.Accent)));
        foreach (var (theme, label, colors, accentColor) in paletteChoices)
        {
            var swatches = new Grid { Height = 40, Width = 134 };
            for (var stripes = 0; stripes < 3; stripes++) swatches.ColumnDefinitions.Add(new ColumnDefinition());
            var column = 0;
            foreach (var index in new[] { 0, 2, 3 })
            {
                var stripe = new Border { Background = Frozen(colors[index]) };
                Grid.SetColumn(stripe, column++);
                swatches.Children.Add(stripe);
            }
            var sample = new TextBlock
            {
                Text = "Aa", FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Frozen(colors[5]),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0)
            };
            Grid.SetColumnSpan(sample, 2);
            swatches.Children.Add(sample);
            var dot = new Ellipse { Width = 15, Height = 15, Fill = Frozen(accentColor), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 9, 0) };
            Grid.SetColumn(dot, 2);
            swatches.Children.Add(dot);
            var face = new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = swatches, BorderThickness = new Thickness(0) };
            var caption = QuickMenuText(label, 13);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            caption.MaxWidth = 134;
            caption.Margin = new Thickness(0, 4, 0, 0);
            var content = new StackPanel();
            content.Children.Add(face);
            content.Children.Add(caption);
            var tile = RawButton(label, () => { });
            tile.Tag = "profile-look-palette:" + theme;
            tile.Content = content;
            tile.MinHeight = 0; tile.Padding = new Thickness(5); tile.Margin = new Thickness(3);
            tile.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
            tile.Click += (_, _) => { look = look with { Theme = theme }; RefreshSelection(); SchedulePreview(); };
            tile.GotKeyboardFocus += (_, _) => { previewTheme = theme; SchedulePreview(); };
            tile.LostKeyboardFocus += (_, _) => { if (previewTheme == theme) { previewTheme = null; SchedulePreview(); } };
            paletteTiles.Add((theme, tile, face));
            palettes.Children.Add(tile);
        }

        // ---- right: Home as it would look ----
        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(40, 0, 0, 0) };
        Grid.SetRow(right, 1);
        Grid.SetColumn(right, 1);
        page.Children.Add(right);
        right.Children.Add(SectionLabel("ProfileLookPreview"));
        right.Children.Add(PreviewFrame(preview, out var mainHost));
        // under the preview, the colours of the palette in view (they come in one after another when it changes) and its name
        right.Children.Add(paletteStrip);
        paletteName.Margin = new Thickness(2, 10, 0, 0);
        paletteName.Tag = "profile-look-palette-name";
        right.Children.Add(paletteName);
        foreach (var choice in paletteChoices) paletteLabels[choice.Theme] = choice.Name;
        // what the background is while a game is selected: the game's own art, or the background chosen here
        right.Children.Add(SectionLabel("ProfileLookGameBackground", top: 22));
        var gameBackground = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(gameBackground);
        foreach (var (gameArt, key, tag) in new[] { (true, "ProfileLookGameArt", "profile-look-game-art"), (false, "ProfileLookChosenBackground", "profile-look-chosen-background") })
        {
            var label = LocalizationService.TranslateKey(key);
            var text = QuickMenuText(label, 18);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            var face = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(18, 10, 18, 10), Child = text };
            var choice = RawButton(label, () => { });
            choice.Tag = tag;
            choice.Content = face;
            choice.MinHeight = 0; choice.Width = 260; choice.Padding = new Thickness(4); choice.Margin = new Thickness(0, 0, 12, 0);
            choice.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            choice.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
            choice.Click += (_, _) => { look = look with { GameArt = gameArt }; RefreshSelection(); SchedulePreview(); };
            choice.GotKeyboardFocus += (_, _) => RefreshSelection();
            choice.LostKeyboardFocus += (_, _) => RefreshSelection();
            gameBackgroundChoices.Add((gameArt, choice, face));
            gameBackground.Children.Add(choice);
        }
        fadePreview = before => AnimatePreviewChange(mainHost, before);
        animatePreview = fadePreview;

        // ---- actions ----
        status.TextWrapping = TextWrapping.Wrap;
        status.HorizontalAlignment = HorizontalAlignment.Center;
        status.Margin = new Thickness(0, 8, 0, 0);
        var footer = new StackPanel();
        footer.Children.Add(status);
        Grid.SetRow(footer, 2);
        Grid.SetColumnSpan(footer, 2);
        page.Children.Add(footer);
        Button? finish = null;
        finish = RawButton(LocalizationService.TranslateKey(editing is null ? "QuickCreateProfile" : "ConsoleSaveProfile"), () => _ = Safe(async () =>
        {
            if (finish is null) return;
            finish.IsEnabled = false;
            status.Text = "";
            try { await save(initial, look); }
            catch (Exception error)
            {
                if (_closed || PresentationSource.FromVisual(finish) is null) return;
                status.Text = LocalizationService.Translate(error.Message);
                finish.IsEnabled = true;
            }
        }));
        finish.Tag = "profile-look-save";
        footer.Children.Add(FooterButtons("profile-look-back", finish));

        lookRoot.Child = page;
        page.Unloaded += (_, _) =>
        {
            if (lookRoot.IsDescendantOf(panel)) return;
            if (panel.Child is Viewbox { Tag: "profile-look-more" }) return;
            preview.Ambient.Dispose();
            foreach (var (_, ambient) in thumbnails) ambient?.Dispose();
        };
        panel.Child = lookRoot;
        _profileLookBack = () =>
        {
            _profileLookBack = null;
            panel.Child = firstStep;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => returnFocus.Focus()));
        };
        RefreshSelection();
        RenderPreview();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var start = backgroundTiles.FirstOrDefault(tile => tile.Style == SelectedBackground(look)).Button ?? moreTile;
            start.Focus();
        }));

        TextBlock SectionLabel(string key, double top = 0)
        {
            var label = QuickMenuText(LocalizationService.TranslateKey(key), 19);
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            label.Margin = new Thickness(3, top, 0, 10);
            return label;
        }

        // Back (which leaves the page shown) and the button that ends it: the same size and on the same line
        StackPanel FooterButtons(string backTag, Button primary)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
            var back = RawButton(LocalizationService.TranslateKey("ProfileLookBack"), () => _profileLookBack?.Invoke());
            SetClickSound(back, Services.Media.UiSound.Back);
            back.Tag = backTag;
            actions.Children.Add(back);
            actions.Children.Add(primary);
            foreach (var button in new[] { back, primary })
            {
                button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleProfileActionButton");
                button.MinHeight = 60; button.Height = 60; button.MinWidth = 0; button.Width = 240;
                button.VerticalAlignment = VerticalAlignment.Center;
                button.Margin = new Thickness(ReferenceEquals(button, back) ? 0 : 8, 0, ReferenceEquals(button, back) ? 8 : 0, 0);
            }
            return actions;
        }

        // the picture of Home in a rounded frame (a border's corner radius does not clip what is inside it, so the picture is cut too)
        Border PreviewFrame(ProfileLookPreviewView view, out Grid host)
        {
            host = new Grid();
            host.Children.Add(view.Stage);
            var box = new Viewbox { Stretch = Stretch.Uniform, Child = host };
            box.SizeChanged += (_, args) => box.Clip = new RectangleGeometry(new Rect(args.NewSize), 9, 9);
            var frame = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = box };
            frame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            frame.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 6, Opacity = .55, Color = Colors.Black };
            return frame;
        }

        (Polygon Outline, Grid Card) SlantedCard(double scale)
        {
            double w = LookTileWidth * scale, h = LookTileHeight * scale, s = LookTileSlant * scale;
            var shape = new PointCollection { new(s, 0), new(w, 0), new(w - s, h), new(0, h) };
            var outline = new Polygon { Points = shape, StrokeThickness = 0, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false };
            var card = new Grid
            {
                Width = w, Height = h, Tag = "profile-look-card",
                Clip = new PathGeometry([new PathFigure(shape[0], [new PolyLineSegment(shape.Skip(1), true)], true)])
            };
            return (outline, card);
        }

        Button SlantedButton(Grid card, Polygon outline, string label, string tag, double scale, bool showCaption = true)
        {
            var frame = new Grid { Width = card.Width, Height = card.Height };
            frame.Children.Add(card);
            frame.Children.Add(outline);
            UIElement content;
            if (showCaption)
            {
                var caption = QuickMenuText(label, 13);
                caption.HorizontalAlignment = HorizontalAlignment.Center;
                caption.TextAlignment = TextAlignment.Center;
                caption.TextTrimming = TextTrimming.CharacterEllipsis;
                caption.MaxWidth = LookTileStep * scale - 8;
                caption.Margin = new Thickness(0, 6, 0, 0);
                var stack = new StackPanel { Background = Brushes.Transparent };
                stack.Children.Add(frame);
                stack.Children.Add(caption);
                content = stack;
            }
            else
            {
                frame.Background = Brushes.Transparent;
                content = frame;
            }
            var tile = new Button
            {
                Content = content, Tag = tag, Width = card.Width, Focusable = true, Cursor = System.Windows.Input.Cursors.Hand,
                Margin = new Thickness(0, 0, (LookTileStep - LookTileWidth) * scale, 0), FocusVisualStyle = null,
                Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }
            };
            AutomationProperties.SetName(tile, label);
            tile.GotKeyboardFocus += (_, _) => Panel.SetZIndex(tile, 1);
            tile.LostKeyboardFocus += (_, _) => Panel.SetZIndex(tile, 0);
            return tile;
        }

        // a slanted card with the background drawn in it and optionally its name under it
        Button BackgroundTile(string style, double scale, List<(string Style, Button Button, Polygon Outline)> list,
            bool showCaption = true, bool keepPreviewOnBlur = false,
            Queue<(string Style, Image Thumbnail)>? pendingWallpapers = null)
        {
            var (outline, card) = SlantedCard(scale);
            if (style == "solid")
            {
                var solid = new Border();
                solid.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
                card.Children.Add(solid);
                thumbnails.Add((card, null));
            }
            else if (style == "local") card.Children.Add(new Image { Stretch = Stretch.UniformToFill, Source = localImage });
            else if (pendingWallpapers is not null && ConsoleWallpapers.IsWallpaperStyle(style))
            {
                card.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
                var image = new Image { Width = card.Width, Height = card.Height, Stretch = Stretch.UniformToFill };
                card.Children.Add(image);
                pendingWallpapers.Enqueue((style, image));
            }
            else
            {
                var ambient = new ConsoleAmbientBackground { StyleId = style, ParticleDensity = 1, Width = card.Width, Height = card.Height };
                card.Children.Add(ambient);
                thumbnails.Add((card, ambient));
            }
            var fullLabel = ProfileLookBackgroundLabel(style);
            var cardLabel = showCaption && fullLabel.IndexOf(" · ", StringComparison.Ordinal) is > 0 and var sep ? fullLabel[(sep + 3)..] : fullLabel;
            var tile = SlantedButton(card, outline, cardLabel, "profile-look-background:" + style, scale, showCaption);
            AutomationProperties.SetName(tile, fullLabel);
            tile.Click += (_, _) => ChooseBackground(style);
            tile.GotKeyboardFocus += (_, _) => { previewBackground = style; RefreshSelection(); SchedulePreview(); };
            tile.LostKeyboardFocus += (_, _) => { if (!keepPreviewOnBlur && previewBackground == style) previewBackground = null; RefreshSelection(); SchedulePreview(); };
            list.Add((style, tile, outline));
            return tile;
        }

        // the last card: a plus that opens every background
        Button MoreTile()
        {
            var (outline, card) = SlantedCard(1);
            card.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
            var plus = ControllerIcons.Create("Add profile", 34);
            plus.SetResourceReference(Shape.StrokeProperty, "TextBrush");
            plus.HorizontalAlignment = HorizontalAlignment.Center;
            plus.VerticalAlignment = VerticalAlignment.Center;
            card.Children.Add(plus);
            moreOutline = outline;
            var tile = SlantedButton(card, outline, LocalizationService.TranslateKey("ProfileLookMoreTile"), MoreBackgroundsTag, 1);
            tile.Click += (_, _) => OpenMoreBackgrounds();
            tile.GotKeyboardFocus += (_, _) => RefreshSelection();
            tile.LostKeyboardFocus += (_, _) => RefreshSelection();
            return tile;
        }

        // a scrollable grid of wallpapers on the left, a large Home preview on the right, and the focused wallpaper's title below it
        void OpenMoreBackgrounds()
        {
            if (_closed || !lookRoot.IsDescendantOf(panel)) return;
            var stripTiles = new List<(string Style, Button Button, Polygon Outline)>();
            var moreRoot = new Viewbox { Stretch = Stretch.Uniform, Tag = "profile-look-more" };
            var previousBack = _profileLookBack;
            var bigPreview = BuildProfileLookPreview();
            var more = new Grid { Width = ProfileLookPageWidth, Height = ProfileLookPageHeight };
            more.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            more.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            more.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            more.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(640) });
            more.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var heading = QuickMenuText(LocalizationService.TranslateKey("ProfileLookMoreBackgrounds"), 30);
            heading.FontWeight = FontWeights.SemiBold;
            heading.Margin = new Thickness(0, 0, 0, 16);
            Grid.SetColumnSpan(heading, 2);
            more.Children.Add(heading);

            var rowsPanel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(4, 6, 4, 10), Tag = "profile-look-more-grid" };
            var gridScroll = new ScrollViewer
            {
                Content = rowsPanel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                Focusable = false, Padding = new Thickness(0)
            };
            var scrollCueChevron = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 0,0 L 8,7 L 16,0"),
                Stroke = Brushes.White,
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var scrollCue = new Border
            {
                Child = scrollCueChevron,
                Width = 44,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(Color.FromArgb(0xC8, 0x0A, 0x0C, 0x10)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 6),
                IsHitTestVisible = false,
                Focusable = false,
                Tag = "profile-look-more-scroll-cue"
            };
            void UpdateScrollCue()
            {
                var hasMoreBelow = gridScroll.ScrollableHeight > 6 && gridScroll.VerticalOffset < gridScroll.ScrollableHeight - 6;
                if (hasMoreBelow && rowsPanel.Children.Count > 0 && rowsPanel.Children[^1] is FrameworkElement lastRow && lastRow.ActualHeight > 0 && gridScroll.ViewportHeight > 0)
                {
                    var lastBottom = lastRow.TransformToAncestor(rowsPanel).TransformBounds(new Rect(lastRow.RenderSize)).Bottom + rowsPanel.Margin.Top;
                    if (lastBottom <= gridScroll.VerticalOffset + gridScroll.ViewportHeight + 6) hasMoreBelow = false;
                }
                scrollCue.Visibility = hasMoreBelow ? Visibility.Visible : Visibility.Collapsed;
            }
            gridScroll.PreviewMouseWheel += (_, args) =>
            {
                gridScroll.ScrollToVerticalOffset(Math.Clamp(gridScroll.VerticalOffset - args.Delta * 0.85, 0, gridScroll.ScrollableHeight));
                UpdateScrollCue();
                args.Handled = true;
            };
            var gridContainer = new Grid();
            gridContainer.Children.Add(gridScroll);
            gridContainer.Children.Add(scrollCue);
            Grid.SetRow(gridContainer, 1);
            Grid.SetColumn(gridContainer, 0);
            more.Children.Add(gridContainer);

            var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(44, 0, 0, 0) };
            Grid.SetRow(right, 1);
            Grid.SetColumn(right, 1);
            more.Children.Add(right);

            var frame = PreviewFrame(bigPreview, out var host);
            frame.Width = 1080;
            frame.HorizontalAlignment = HorizontalAlignment.Center;
            right.Children.Add(frame);

            var backgroundTitle = QuickMenuText("", 26);
            backgroundTitle.FontWeight = FontWeights.SemiBold;
            backgroundTitle.HorizontalAlignment = HorizontalAlignment.Center;
            backgroundTitle.TextAlignment = TextAlignment.Center;
            backgroundTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            backgroundTitle.MaxWidth = 1040;
            backgroundTitle.Margin = new Thickness(0, 22, 0, 0);
            backgroundTitle.Tag = "profile-look-background-name";
            right.Children.Add(backgroundTitle);

            void ShowMoreTitle(string style, bool animate = true)
            {
                var next = ProfileLookBackgroundLabel(style);
                if (backgroundTitle.Text == next) return;
                backgroundTitle.Text = next;
                if (animate && MotionEnabled)
                    backgroundTitle.BeginAnimation(UIElement.OpacityProperty,
                        new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }

            // only what the look page does not already show: the theme's own wallpaper and the rest of the Omarchy wallpapers
            var styles = ProfileLookThemeBackgrounds.Concat(ConsoleWallpapers.All.Select(ConsoleWallpapers.Style)).Where(style => !mainStyles.Contains(style)).ToList();
            if (localImage is not null) styles.Insert(0, "local");
            const int columnsPerRow = 6;
            const double gridScale = .94;
            const double rowSpacing = 12;
            const double rowStep = LookTileHeight * gridScale + rowSpacing;
            var lastRowStart = styles.Count > 0 ? ((styles.Count - 1) / columnsPerRow) * columnsPerRow : 0;
            var pendingRows = new List<Queue<(string Style, Image Thumbnail)>>();
            string? lastFocused = null;
            for (var startIndex = 0; startIndex < styles.Count; startIndex += columnsPerRow)
            {
                var pendingWallpapers = new Queue<(string Style, Image Thumbnail)>();
                pendingRows.Add(pendingWallpapers);
                var rowPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 0, 0, startIndex + columnsPerRow < styles.Count ? rowSpacing : 0)
                };
                var endIndex = Math.Min(startIndex + columnsPerRow, styles.Count);
                for (var index = startIndex; index < endIndex; index++)
                {
                    var cardIndex = index;
                    var style = styles[index];
                    var tile = BackgroundTile(style, gridScale, stripTiles, showCaption: false, keepPreviewOnBlur: true,
                        pendingWallpapers: pendingWallpapers);
                    if (index == endIndex - 1) tile.Margin = new Thickness(0);
                    tile.GotKeyboardFocus += (_, _) =>
                    {
                        lastFocused = style;
                        ShowMoreTitle(style);
                        if (cardIndex < columnsPerRow) gridScroll.ScrollToVerticalOffset(0);
                        else if (cardIndex >= lastRowStart) gridScroll.ScrollToVerticalOffset(gridScroll.ScrollableHeight);
                        else
                        {
                            var bounds = tile.TransformToAncestor(rowsPanel).TransformBounds(new Rect(tile.RenderSize));
                            var top = bounds.Top + rowsPanel.Margin.Top;
                            var bottom = bounds.Bottom + rowsPanel.Margin.Top;
                            if (top < gridScroll.VerticalOffset + 20) gridScroll.ScrollToVerticalOffset(Math.Max(0, top - 20));
                            else if (bottom > gridScroll.VerticalOffset + gridScroll.ViewportHeight - 20)
                                gridScroll.ScrollToVerticalOffset(Math.Min(gridScroll.ScrollableHeight, bottom - gridScroll.ViewportHeight + 20));
                        }
                        UpdateScrollCue();
                    };
                    // A on a card takes it and goes back to the look
                    tile.Click += (_, _) => Close(focusMore: true);
                    rowPanel.Children.Add(tile);
                }
                rowsPanel.Children.Add(rowPanel);
            }
            backgroundTiles.AddRange(stripTiles);

            (string Style, Image Thumbnail)? TakeVisibleWallpaper()
            {
                var top = gridScroll.VerticalOffset - rowsPanel.Margin.Top;
                var bottom = top + gridScroll.ViewportHeight;
                var firstRow = Math.Max(0, (int)Math.Floor(top / rowStep));
                var lastRow = Math.Min(pendingRows.Count - 1, (int)Math.Ceiling(bottom / rowStep) - 1);
                for (var row = firstRow; row <= lastRow; row++)
                    if (pendingRows[row].TryDequeue(out var wallpaper)) return wallpaper;
                return null;
            }

            var loadingWallpapers = false;
            async Task LoadVisibleWallpapersAsync()
            {
                if (loadingWallpapers || gridScroll.ViewportHeight <= 0) return;
                loadingWallpapers = true;
                try
                {
                    var dpi = VisualTreeHelper.GetDpi(gridScroll).DpiScaleX;
                    // Recheck the viewport after each decode in case navigation has already scrolled to another row.
                    while (!_closed && gridScroll.IsVisible && moreRoot.IsDescendantOf(panel)
                        && TakeVisibleWallpaper() is { } next)
                        next.Thumbnail.Source = await ConsoleWallpapers.ImageAsync(next.Style, next.Thumbnail.Width * dpi);
                }
                finally
                {
                    loadingWallpapers = false;
                }
            }

            gridScroll.ScrollChanged += (_, _) =>
            {
                UpdateScrollCue();
                _ = LoadVisibleWallpapersAsync();
            };
            gridScroll.Loaded += (_, _) =>
            {
                UpdateScrollCue();
                _ = LoadVisibleWallpapersAsync();
            };

            var use = RawButton(LocalizationService.TranslateKey("ProfileLookUseBackground"), () =>
            {
                if (lastFocused is not null) ChooseBackground(lastFocused);
                Close(focusMore: true);
            });
            use.Tag = "profile-look-use-background";
            var moreFooter = FooterButtons("profile-look-more-back", use);
            var backButton = (Button)moreFooter.Children[0];
            Grid.SetRow(moreFooter, 2);
            Grid.SetColumnSpan(moreFooter, 2);
            more.Children.Add(moreFooter);

            bool HandleMoreDirection(ControllerAction action, FrameworkElement? focused)
            {
                if (action is not (ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right))
                    return false;
                if (stripTiles.Count == 0) return false;
                if (ReferenceEquals(focused, backButton) || ReferenceEquals(focused, use))
                {
                    if (action == ControllerAction.Up) stripTiles[^1].Button.Focus();
                    else if (action == ControllerAction.Left && ReferenceEquals(focused, use)) backButton.Focus();
                    else if (action == ControllerAction.Right && ReferenceEquals(focused, backButton)) use.Focus();
                    return true;
                }
                var tileIndex = stripTiles.FindIndex(entry => ReferenceEquals(entry.Button, focused));
                if (tileIndex < 0) return false;
                var row = tileIndex / columnsPerRow;
                var col = tileIndex % columnsPerRow;
                if (action == ControllerAction.Up)
                {
                    if (row > 0) stripTiles[tileIndex - columnsPerRow].Button.Focus();
                    return true;
                }
                if (action == ControllerAction.Down)
                {
                    if (tileIndex + columnsPerRow < stripTiles.Count) stripTiles[tileIndex + columnsPerRow].Button.Focus();
                    else if (tileIndex < lastRowStart) stripTiles[^1].Button.Focus();
                    else backButton.Focus();
                    return true;
                }
                if (action == ControllerAction.Left)
                {
                    if (col > 0) stripTiles[tileIndex - 1].Button.Focus();
                    return true;
                }
                if (col < columnsPerRow - 1 && tileIndex + 1 < stripTiles.Count) stripTiles[tileIndex + 1].Button.Focus();
                return true;
            }

            System.Windows.Input.KeyboardNavigation.SetDirectionalNavigation(more, System.Windows.Input.KeyboardNavigationMode.Contained);
            more.PreviewKeyDown += (_, args) =>
            {
                var action = args.Key switch
                {
                    System.Windows.Input.Key.Up => ControllerAction.Up,
                    System.Windows.Input.Key.Down => ControllerAction.Down,
                    System.Windows.Input.Key.Left => ControllerAction.Left,
                    System.Windows.Input.Key.Right => ControllerAction.Right,
                    _ => (ControllerAction?)null
                };
                if (action is { } dir && HandleMoreDirection(dir, System.Windows.Input.Keyboard.FocusedElement as FrameworkElement))
                    args.Handled = true;
            };
            more.Unloaded += (_, _) => { if (!moreRoot.IsDescendantOf(panel)) _profileLookDirectional = null; };

            var initialEntry = stripTiles.FirstOrDefault(entry => entry.Style == SelectedBackground(look));
            lastFocused = initialEntry.Style ?? stripTiles[0].Style;
            previewBackground = lastFocused;
            ShowMoreTitle(lastFocused, animate: false);

            moreRoot.Child = more;
            panel.Child = moreRoot;
            activePreview = bigPreview;
            animatePreview = before => AnimatePreviewChange(host, before);
            _profileLookBack = () => Close(focusMore: true);
            _profileLookDirectional = HandleMoreDirection;
            RefreshSelection();
            RenderPreview();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                var start = initialEntry.Button ?? stripTiles[0].Button;
                start.Focus();
            }));
            use.GotKeyboardFocus += (_, _) => { if (lastFocused is not null) { previewBackground = lastFocused; SchedulePreview(); } };

            void Close(bool focusMore)
            {
                if (!moreRoot.IsDescendantOf(panel)) return;
                foreach (var entry in stripTiles) backgroundTiles.Remove(entry);
                thumbnails.RemoveAll(item =>
                {
                    if (!item.Host.IsDescendantOf(moreRoot)) return false;
                    item.Ambient?.Dispose();
                    return true;
                });
                bigPreview.Ambient.Dispose();
                activePreview = preview;
                animatePreview = fadePreview;
                previewBackground = null;
                _profileLookBack = previousBack;
                _profileLookDirectional = null;
                panel.Child = lookRoot;
                RefreshSelection();
                RenderPreview();
                if (focusMore) _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                    (backgroundTiles.FirstOrDefault(entry => entry.Style == SelectedBackground(look)).Button ?? moreTile)?.Focus()));
            }
        }

        void ChooseBackground(string style)
        {
            // the background chosen here is the base: with the game's art chosen for a selected game, Home and the rest show that over it
            look = style switch
            {
                "local" => look with { Kind = "local" },
                "solid" => look with { Kind = "solid" },
                _ => look with { Kind = "ambient", Style = style }
            };
            status.Text = "";
            RefreshSelection();
            SchedulePreview();
        }

        void RefreshSelection()
        {
            var background = SelectedBackground(look);
            foreach (var (style, button, outline) in backgroundTiles) Outline(outline, button.IsKeyboardFocused, style == background);
            // the plus stands for the chosen background when it is not one of the cards on this page
            if (moreTile is not null && moreOutline is not null) Outline(moreOutline, moreTile.IsKeyboardFocused, !mainStyles.Contains(background));
            foreach (var (theme, _, face) in paletteTiles) MarkSelected(face, theme == look.Theme);
            foreach (var (gameArt, button, face) in gameBackgroundChoices)
            {
                var showBorder = gameArt == look.GameArt && !button.IsKeyboardFocused;
                MarkSelected(face, showBorder);
                face.Padding = showBorder ? new Thickness(15, 7, 15, 7) : new Thickness(18, 10, 18, 10);
            }
            // the thumbnails take the palette the look will have, so the theme's own backgrounds show in its colours
            var (surface, accent) = new ProfileLook(previewTheme ?? look.Theme, "", "", "", false, "").Palettes;
            foreach (var (host, ambient) in thumbnails)
            {
                AppearancePaletteService.Apply(host.Resources, false, surface, accent);
                ambient?.RefreshTheme();
            }
        }

        static void Outline(Polygon outline, bool focused, bool selected)
        {
            if (focused)
            {
                outline.Stroke = Brushes.White;
                outline.StrokeThickness = 4;
            }
            else if (selected)
            {
                outline.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
                outline.StrokeThickness = 3;
            }
            else outline.StrokeThickness = 0;
        }

        void SchedulePreview()
        {
            if (previewQueued) return;
            previewQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => { previewQueued = false; if (!_closed) { RefreshSelection(); RenderPreview(); } }));
        }

        void RenderPreview()
        {
            var shown = look with { Theme = previewTheme ?? look.Theme };
            if (previewBackground is { } hovered)
                shown = hovered switch
                {
                    "solid" => shown with { Kind = "solid", GameArt = false },
                    "local" => shown with { Kind = "local", GameArt = false },
                    _ => shown with { Kind = "ambient", Style = hovered, GameArt = false }
                };
            var animate = animatePreview;
            var before = animate is null ? null : SnapshotPreview(activePreview.Stage);
            if (activePreview.Show(shown, localImage, MotionEnabled && _accessibilitySettings.AnimateBackground) && before is not null) animate!(before);
            ShowPaletteStrip(shown.Theme);
        }

        void ShowPaletteStrip(string theme)
        {
            if (theme == stripTheme) return;
            stripTheme = theme;
            paletteName.Text = paletteLabels.GetValueOrDefault(theme, "");
            paletteStrip.Children.Clear();
            var (surface, accent) = new ProfileLook(theme, "", "", "", false, "").Palettes;
            var resources = new ResourceDictionary();
            AppearancePaletteService.Apply(resources, false, surface, accent);
            var keys = new[] { "CanvasBrush", "SidebarBrush", "SurfaceBrush", "RaisedBrush", "LineBrush", "HoverBrush", "SelectedBrush", "MutedBrush", "TextBrush", "AccentBrush" };
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            for (var index = 0; index < keys.Length; index++)
            {
                if (resources[keys[index]] is not Brush brush) continue;
                var pill = new Border { Width = 40, Height = 20, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 9, 0), Background = brush };
                pill.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                pill.BorderThickness = new Thickness(1);
                paletteStrip.Children.Add(pill);
                if (!MotionEnabled) continue;
                // each colour fades in a moment after the one before it, sliding a little into place
                var delay = TimeSpan.FromMilliseconds(45 * index);
                var slide = new TranslateTransform(-8, 0);
                pill.RenderTransform = slide;
                pill.Opacity = 0;
                pill.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { BeginTime = delay, EasingFunction = ease });
                slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(260)) { BeginTime = delay, EasingFunction = ease });
            }
            if (MotionEnabled)
                paletteName.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        }
    }

    // the picture of Home as it is before it changes, so it can fade away over the new one
    private RenderTargetBitmap? SnapshotPreview(FrameworkElement stage)
    {
        if (!MotionEnabled || stage.ActualWidth <= 0) return null;
        var bitmap = new RenderTargetBitmap((int)stage.ActualWidth, (int)stage.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(stage);
        bitmap.Freeze();
        return bitmap;
    }

    // the old picture fades away over the new one
    private static void AnimatePreviewChange(Grid host, ImageSource before)
    {
        foreach (var old in host.Children.OfType<Image>().Where(image => Equals(image.Tag, "profile-look-preview-ghost")).ToList()) host.Children.Remove(old);
        var ghost = new Image { Source = before, Stretch = Stretch.Fill, IsHitTestVisible = false, Tag = "profile-look-preview-ghost" };
        host.Children.Add(ghost);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        fade.Completed += (_, _) => host.Children.Remove(ghost);
        ghost.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private static string SelectedBackground(ProfileLook look) => look.Kind is "solid" or "local" ? look.Kind : look.Style;

    private static void MarkSelected(Border face, bool selected)
    {
        face.BorderThickness = new Thickness(selected ? 3 : 0);
        if (selected) face.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
    }

    private static string[] PaletteColors(string surface)
    {
        var resources = new ResourceDictionary();
        AppearancePaletteService.Apply(resources, false, surface, "neutral");
        return new[] { "CanvasBrush", "SidebarBrush", "SurfaceBrush", "RaisedBrush", "LineBrush", "TextBrush" }
            .Select(key => resources[key] is SolidColorBrush brush ? $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}" : "#101010").ToArray();
    }

    private static string AccentColor(string accent)
    {
        var resources = new ResourceDictionary();
        AppearancePaletteService.Apply(resources, false, "charcoal", accent);
        return resources["AccentBrush"] is SolidColorBrush brush ? $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}" : "#E6E6E6";
    }

    private static SolidColorBrush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    /// <summary>Console Home at 1280x720 drawn in the palette and background of a look, laid out as Home lays itself out.</summary>
    private sealed class ProfileLookPreviewView
    {
        public required Grid Stage { get; init; }
        public required ConsoleAmbientBackground Ambient { get; init; }
        public required Image Wallpaper { get; init; }
        public required Image Art { get; init; }
        public required UIElement ArtScrim { get; init; }
        private string? _shownKey;

        /// <summary>Draws the look; false when it was already the one shown.</summary>
        public bool Show(ProfileLook look, ImageSource? localImage, bool animate)
        {
            var (surface, accent) = look.Palettes;
            var key = $"{surface}|{accent}|{look.Kind}|{look.Style}|{look.GameArt}|{localImage?.GetHashCode()}";
            if (key == _shownKey) return false;
            var changedTheme = _shownKey is null || !_shownKey.StartsWith($"{surface}|{accent}|", StringComparison.Ordinal);
            _shownKey = key;
            AppearancePaletteService.Apply(Stage.Resources, false, surface, accent);
            // Home's icons follow the palette's accent, as they will once it is saved
            Stage.Resources["ConsoleIconBrush"] = Stage.Resources["AccentBrush"];
            Ambient.StyleId = look.Style;
            if (changedTheme) Ambient.RefreshTheme();
            var art = look.GameArt && Art.Source is not null;
            var local = !art && look.Kind == "local" && localImage is not null;
            Art.Visibility = art ? Visibility.Visible : Visibility.Collapsed;
            ArtScrim.Visibility = art || local ? Visibility.Visible : Visibility.Collapsed;
            Wallpaper.Source = localImage;
            Wallpaper.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            Ambient.Visibility = !art && !local && look.Kind != "solid" ? Visibility.Visible : Visibility.Collapsed;
            Ambient.SetPlaybackEnabled(animate && Ambient.Visibility == Visibility.Visible);
            return true;
        }
    }

    private ProfileLookPreviewView BuildProfileLookPreview()
    {
        const double width = 1280, height = 720;
        var stage = new Grid { Width = width, Height = height, ClipToBounds = true };
        AppearancePaletteService.Apply(stage.Resources, false, "charcoal", "neutral");
        var solid = new Border();
        solid.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        stage.Children.Add(solid);
        var ambient = new ConsoleAmbientBackground { ParticleDensity = 1, Width = width, Height = height };
        stage.Children.Add(ambient);
        var wallpaper = new CenteredCropImage { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        stage.Children.Add(wallpaper);
        var games = GetVisibleGames("Inicio");
        if (games.Count == 0) games = _games;
        var featured = games.FirstOrDefault(game => game.Id == _focusedGame) ?? games.FirstOrDefault(game => game.HeroArtworkSource is not null) ?? games.FirstOrDefault();
        var art = new CenteredCropImage
        {
            Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed,
            Source = featured?.HeroArtworkSource is { } hero ? ResolveArtwork(hero, 1280) : null
        };
        stage.Children.Add(art);
        // the shading Home lays over a picture: from the left, where the words are, and from the bottom
        var scrim = new Grid { Visibility = Visibility.Collapsed };
        scrim.Children.Add(new Border
        {
            Background = new LinearGradientBrush(
                [new GradientStop(Color.FromArgb(220, 0, 0, 0), 0), new GradientStop(Color.FromArgb(150, 0, 0, 0), .4), new GradientStop(Color.FromArgb(0, 0, 0, 0), .8)],
                new Point(0, .5), new Point(1, .5))
        });
        scrim.Children.Add(new Border
        {
            Background = new LinearGradientBrush(
                [new GradientStop(Color.FromArgb(0, 0, 0, 0), .5), new GradientStop(Color.FromArgb(200, 0, 0, 0), 1)],
                new Point(.5, 0), new Point(.5, 1))
        });
        stage.Children.Add(scrim);

        var canvas = new Canvas { Width = width, Height = height };
        stage.Children.Add(canvas);

        // the top bar: shoulder, the sections with their icons, shoulder; on the right search, refresh, menu and the clock
        Place(Shoulder("LB"), 40, 45);
        var x = 79.0;
        foreach (var section in _navigationOrder)
        {
            var item = new StackPanel { Width = 88 };
            var icon = ControllerIcons.Create(section, 23);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.SetResourceReference(Shape.StrokeProperty, "ConsoleIconBrush");
            item.Children.Add(icon);
            var label = Text(NavigationSectionTitle(section), 13, "TextBrush");
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.Margin = new Thickness(0, 4, 0, 0);
            item.Children.Add(label);
            Place(item, x, 34);
            x += 88;
        }
        Place(Shoulder("RB"), x + 4, 45);
        foreach (var (name, left) in new[] { ("Buscar", 975.0), ("Actualizar", 1037.0), ("Menú", 1099.0) })
        {
            var icon = ControllerIcons.Create(name, 24);
            icon.SetResourceReference(Shape.StrokeProperty, "ConsoleIconBrush");
            Place(icon, left, 45);
        }
        Place(Text(DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture), 21, "TextBrush"), 1166, 43);

        // the rail: Home's own tiles, then the games with the first one in focus (larger, with the white frame)
        x = 45;
        foreach (var (icon, label) in HomeTileOrder.Where(IsHomeTileEnabled).Select(kind => (HomeTileIconName(kind), HomeTileTitle(kind))))
        {
            var tile = new Grid { Width = 90, Height = 90 };
            tile.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var glyph = ControllerIcons.Create(icon, 30);
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            glyph.SetResourceReference(Shape.StrokeProperty, "ConsoleIconBrush");
            content.Children.Add(glyph);
            var caption = Text(label, 11, "TextBrush");
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            caption.Margin = new Thickness(0, 8, 0, 0);
            content.Children.Add(caption);
            tile.Children.Add(content);
            Place(tile, x, 130);
            x += 114;
        }
        var covers = games.Take(12).ToList();
        if (featured is not null) { covers.Remove(featured); covers.Insert(0, featured); }
        for (var index = 0; index < covers.Count && x < width; index++)
        {
            var focused = index == 0;
            var size = focused ? 112.0 : 90;
            var cover = new Grid { Width = size, Height = size, ClipToBounds = true };
            cover.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
            var initials = Text(covers[index].Initials, focused ? 44 : 36, "TextBrush");
            initials.HorizontalAlignment = HorizontalAlignment.Center;
            initials.Opacity = .8;
            cover.Children.Add(initials);
            if (ResolveArtwork(covers[index].ArtworkSource, 240) is { } source)
                cover.Children.Add(new Image { Source = source, Stretch = Stretch.UniformToFill });
            if (focused)
            {
                var frame = new Border
                {
                    Width = 134, Height = 134, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2),
                    Padding = new Thickness(9), Child = cover
                };
                // the focus frame is drawn in the accent of the palette
                frame.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                Place(frame, x + 2, 121);
                x += 152;
            }
            else
            {
                Place(cover, x, 130);
                x += 114;
            }
        }

        // the game in focus: its title picture (or name), where it comes from and the time played, Play, more and favourite
        var info = new StackPanel { MaxWidth = 620 };
        info.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, Brushes.White);
        if (featured?.LogoSource is { } logoPath && ResolveArtwork(logoPath, 600) is { } logo)
            info.Children.Add(new Image { Source = logo, Height = 84, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 0, 8) });
        else
        {
            var name = new TextBlock { Text = featured?.Title ?? "LaunchLess", FontSize = 42, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 12) };
            info.Children.Add(name);
        }
        if (featured is not null && HomeSourceAndPlaytime(featured) is TextBlock source2)
        {
            source2.Foreground = Brushes.White;
            source2.FontSize = 20;
            source2.Margin = new Thickness(0, 0, 0, 12);
            info.Children.Add(source2);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var play = new Border { MinWidth = 190, Height = 64, CornerRadius = new CornerRadius(4), Padding = new Thickness(22, 0, 22, 0), Margin = new Thickness(0, 0, 12, 0) };
        play.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        var playText = Text(LocalizationService.Translate("Jugar"), 22, "AccentTextBrush");
        playText.HorizontalAlignment = HorizontalAlignment.Center;
        play.Child = playText;
        buttons.Children.Add(play);
        var more = new Border { Width = 68, Height = 64, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 12, 0) };
        more.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        more.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (var dot = 0; dot < 3; dot++)
        {
            var mark = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(3) };
            mark.SetResourceReference(Shape.FillProperty, "TextBrush");
            dots.Children.Add(mark);
        }
        more.Child = dots;
        buttons.Children.Add(more);
        buttons.Children.Add(new System.Windows.Shapes.Path
        {
            Data = ControllerIcons.FavoriteGeometry, Width = 26, Height = 26, Stretch = Stretch.Uniform, Stroke = ControllerIcons.FavoriteBrush,
            StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0)
        });
        info.Children.Add(buttons);
        info.Loaded += (_, _) => Canvas.SetTop(info, 460 - info.ActualHeight);
        Place(info, 66, 285);

        // the hints along the bottom
        var hints = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (key, label) in new[] { ("A", LocalizationService.Translate("Aceptar")), ("B", LocalizationService.Translate("Volver")), ("X", LocalizationService.TranslateKey("ProfileLookPreviewOptions")), ("Y", LocalizationService.Translate("Buscar")), ("≡", LocalizationService.Translate("Menú")) })
        {
            var pill = new Border { MinWidth = 26, Height = 22, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1.5), Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(0, 0, 7, 0) };
            pill.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
            var keyText = Text(key, 12, "TextBrush");
            keyText.HorizontalAlignment = HorizontalAlignment.Center;
            pill.Child = keyText;
            hints.Children.Add(pill);
            var text = Text(label, 15, "TextBrush");
            text.Margin = new Thickness(0, 0, 18, 0);
            hints.Children.Add(text);
        }
        Place(hints, 40, 676);

        return new ProfileLookPreviewView { Stage = stage, Ambient = ambient, Wallpaper = wallpaper, Art = art, ArtScrim = scrim };

        void Place(UIElement element, double left, double top)
        {
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            canvas.Children.Add(element);
        }

        static TextBlock Text(string value, double size, string brush)
        {
            var text = new TextBlock { Text = value, FontSize = size, VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return text;
        }

        static Border Shoulder(string label)
        {
            var pill = new Border { Height = 24, MinWidth = 38, CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 0, 6, 0) };
            pill.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            pill.Child = Text(label, 11, "TextBrush");
            ((TextBlock)pill.Child).HorizontalAlignment = HorizontalAlignment.Center;
            return pill;
        }
    }

    /// <summary>Saves the look of a profile; when it is the profile open here, Console takes it at once.</summary>
    private async Task SaveProfileLookAsync(string profileId, ProfileLook initial, ProfileLook look, bool newProfile)
    {
        var values = look.ToPreferences(initial, newProfile);
        if (values.Count == 0) return;
        await _store.SetLocalProfilePreferencesAsync(profileId, values);
        if (newProfile || profileId != await _store.GetActiveLocalProfileIdAsync()) return;
        if (_appearanceDraft is not null) DiscardControllerAppearanceDraft();
        var current = CurrentControllerAppearance();
        string Value(string key, string fallback) => values.TryGetValue(key, out var value) ? value : fallback;
        var updated = current with
        {
            LinkPalette = Value("controller.appearance.linked", current.LinkPalette ? "true" : "false") != "false",
            Surface = Value("controller.appearance.surface", current.Surface),
            Accent = Value("controller.appearance.accent", current.Accent),
            IconColor = Value("controller.appearance.iconColor", current.IconColor),
            FocusColor = Value(ConsoleAccessibilitySettings.FocusColorKey, current.FocusColor),
            BackgroundStyle = Value(ConsoleAmbientBackground.PreferenceKey, current.BackgroundStyle),
            BackgroundMode = Value("controller.background.mode", current.BackgroundMode),
            HomeBackgroundMode = Value(HomeBackgroundPreferenceKey, current.HomeBackgroundMode),
            LocalBackgroundPath = Value("controller.background.localImage", current.LocalBackgroundPath)
        };
        var newImage = updated.LocalBackgroundPath != current.LocalBackgroundPath;
        ApplyControllerAppearancePreferences(updated, newImage ? await LoadConsoleBackgroundImageAsync(updated.LocalBackgroundPath) : null, updateLocalImage: newImage);
        UpdateAmbientBackground();
    }
}
