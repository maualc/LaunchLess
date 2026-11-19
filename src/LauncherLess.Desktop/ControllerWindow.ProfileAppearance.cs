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
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

/// <summary>
/// The second step of making or editing a profile: its background on the left, its colour palette below, and on the right a
/// picture of Home drawn with what is chosen. Nothing is applied to the app until the profile is saved.
/// </summary>
internal sealed record ProfileLook(string Theme, string Style, string Kind, string LocalPath, bool HomeArt, string ScreensMode)
{
    public const string DefaultTheme = "default";
    public const string CustomPrefix = "custom:";

    public static ProfileLook NewProfile { get; } =
        new(DefaultTheme, ConsoleAmbientBackground.ThemeDefaultStyle, "ambient", "", HomeArt: false, ScreensMode: "game");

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
        return new(theme, ConsoleAmbientBackground.NormalizeStyle(read(ConsoleAmbientBackground.PreferenceKey)), kind,
            read("controller.background.localImage") ?? "", home == "game", screens);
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
        if (newProfile || Kind != initial.Kind || HomeArt != initial.HomeArt)
        {
            // Console screens that showed the game's art keep it (the new background shows where there is none)
            values["controller.background.mode"] = initial.ScreensMode == "game" ? "game" : Kind;
            values["controller.background.homeMode"] = HomeArt ? "game" : Kind;
        }
        if (Kind == "local" && LocalPath != initial.LocalPath) values["controller.background.localImage"] = LocalPath;
        return values;
    }

    private static string Mode(string? value, string fallback) => value is "ambient" or "solid" or "local" or "game" ? value : fallback;
}

public sealed partial class ControllerWindow
{
    private static readonly (string Style, string LabelKey)[] ProfileLookBackgrounds =
    [
        (ConsoleAmbientBackground.ThemeDefaultStyle, "ProfileLookBackgroundTheme"),
        (ConsoleThemeBackdrop.Gradient, "ProfileLookBackgroundGradient"),
        (ConsoleThemeBackdrop.Dots, "ProfileLookBackgroundDots"),
        (ConsoleThemeBackdrop.Grid, "ProfileLookBackgroundGrid"),
        (ConsoleThemeBackdrop.Lines, "ProfileLookBackgroundLines"),
        (ConsoleThemeBackdrop.Glow, "ProfileLookBackgroundGlow"),
        ("black-stars", "ProfileLookBackgroundStars"),
        ("black-waves", "ProfileLookBackgroundBlackWaves"),
        ("blue-waves", "ProfileLookBackgroundBlueWaves"),
        ("pink-waves", "ProfileLookBackgroundPinkWaves"),
        ("red-waves", "ProfileLookBackgroundRedWaves"),
        ("solid", "ProfileLookBackgroundSolid"),
        ("local", "ProfileLookBackgroundLocal")
    ];

    // the page is laid out for this size and scaled to the screen as a whole
    private const double ProfileLookPageWidth = 1832, ProfileLookPageHeight = 1000;
    // a background tile is a slanted card: its top edge starts Slant to the right of its bottom edge
    private const double LookTileWidth = 126, LookTileHeight = 178, LookTileSlant = 30, LookTileStep = 106;

    private Action? _profileLookBack;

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
    /// left, Home as it would look on the right. <paramref name="save"/> stores the profile with the look; B or Back returns to the
    /// first page with everything kept.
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
        var preview = BuildProfileLookPreview();
        var status = QuickMenuText("", 16);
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

        // ---- left: the backgrounds, then the colour palettes ----
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        Grid.SetRow(left, 1);
        page.Children.Add(left);
        left.Children.Add(SectionLabel("ProfileLookBackgrounds"));
        var choices = ProfileLookBackgrounds.Where(entry => entry.Style != "local" || localImage is not null).ToArray();
        var perRow = (choices.Length + 1) / 2;
        var backgroundRows = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
        left.Children.Add(backgroundRows);
        for (var index = 0; index < choices.Length; index++)
        {
            if (index % perRow == 0)
                backgroundRows.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) });
            var (style, labelKey) = choices[index];
            var tile = BackgroundTile(style, LocalizationService.TranslateKey(labelKey));
            ((Panel)backgroundRows.Children[^1]).Children.Add(tile);
        }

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
        var previewBox = new Viewbox { Stretch = Stretch.Uniform, Child = preview.Stage };
        // a border's corner radius does not clip what is inside it: the picture is cut to the same rounded corners
        previewBox.SizeChanged += (_, args) => previewBox.Clip = new RectangleGeometry(new Rect(args.NewSize), 9, 9);
        var frame = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = previewBox };
        frame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        frame.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 6, Opacity = .55, Color = Colors.Black };
        right.Children.Add(frame);

        // ---- actions ----
        status.TextWrapping = TextWrapping.Wrap;
        status.HorizontalAlignment = HorizontalAlignment.Center;
        status.Margin = new Thickness(0, 8, 0, 0);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        var footer = new StackPanel();
        footer.Children.Add(status);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 2);
        Grid.SetColumnSpan(footer, 2);
        page.Children.Add(footer);
        var back = RawButton(LocalizationService.TranslateKey("ProfileLookBack"), () => _profileLookBack?.Invoke());
        SetClickSound(back, Services.Media.UiSound.Back);
        back.Tag = "profile-look-back";
        actions.Children.Add(back);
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
        actions.Children.Add(finish);
        // the same size and the same line for both (the console buttons carry a margin of their own)
        foreach (var button in new[] { back, finish })
        {
            button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDetailButton");
            button.MinHeight = 60; button.Height = 60; button.MinWidth = 0; button.Width = 220;
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Margin = new Thickness(ReferenceEquals(button, back) ? 0 : 8, 0, ReferenceEquals(button, back) ? 8 : 0, 0);
        }

        page.Unloaded += (_, _) => { preview.Ambient.Dispose(); foreach (var (_, ambient) in thumbnails) ambient?.Dispose(); };
        panel.Child = new Viewbox { Stretch = Stretch.Uniform, Child = page };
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
            var start = backgroundTiles.FirstOrDefault(tile => tile.Style == SelectedBackground(look)).Button ?? backgroundTiles[0].Button;
            start.Focus();
        }));

        TextBlock SectionLabel(string key, double top = 0)
        {
            var label = QuickMenuText(LocalizationService.TranslateKey(key), 19);
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            label.Margin = new Thickness(3, top, 0, 10);
            return label;
        }

        // a slanted card with the background drawn in it and its name under it
        Button BackgroundTile(string style, string label)
        {
            const double w = LookTileWidth, h = LookTileHeight, s = LookTileSlant;
            var shape = new PointCollection { new(s, 0), new(w, 0), new(w - s, h), new(0, h) };
            var thumbnail = new Grid
            {
                Width = w, Height = h,
                Clip = new PathGeometry([new PathFigure(shape[0], [new PolyLineSegment(shape.Skip(1), true)], true)])
            };
            ConsoleAmbientBackground? ambient = null;
            if (style == "solid")
            {
                var solid = new Border();
                solid.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
                thumbnail.Children.Add(solid);
            }
            else if (style == "local") thumbnail.Children.Add(new Image { Stretch = Stretch.UniformToFill, Source = localImage });
            else
            {
                ambient = new ConsoleAmbientBackground { StyleId = style, ParticleDensity = 1, Width = w, Height = h };
                thumbnail.Children.Add(ambient);
            }
            thumbnails.Add((thumbnail, ambient));
            var outline = new Polygon { Points = shape, StrokeThickness = 0, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false };
            var card = new Grid { Width = w, Height = h };
            card.Children.Add(thumbnail);
            card.Children.Add(outline);
            var caption = QuickMenuText(label, 13);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            caption.TextAlignment = TextAlignment.Center;
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            caption.MaxWidth = LookTileStep - 8;
            caption.Margin = new Thickness(0, 6, 0, 0);
            var content = new StackPanel { Background = Brushes.Transparent };
            content.Children.Add(card);
            content.Children.Add(caption);
            var tile = new Button
            {
                Content = content, Tag = "profile-look-background:" + style, Width = w, Focusable = true, Cursor = System.Windows.Input.Cursors.Hand,
                Margin = new Thickness(0, 0, LookTileStep - w, 0), FocusVisualStyle = null,
                Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }
            };
            AutomationProperties.SetName(tile, label);
            tile.Click += (_, _) => { ChooseBackground(style); };
            tile.GotKeyboardFocus += (_, _) => { previewBackground = style; RefreshSelection(); SchedulePreview(); };
            tile.LostKeyboardFocus += (_, _) => { if (previewBackground == style) previewBackground = null; RefreshSelection(); SchedulePreview(); };
            backgroundTiles.Add((style, tile, outline));
            return tile;
        }

        void ChooseBackground(string style)
        {
            // what is chosen here is what Home shows (not the game's art over it)
            look = style switch
            {
                "local" => look with { Kind = "local", HomeArt = false },
                "solid" => look with { Kind = "solid", HomeArt = false },
                _ => look with { Kind = "ambient", Style = style, HomeArt = false }
            };
            status.Text = "";
            RefreshSelection();
            SchedulePreview();
        }

        void RefreshSelection()
        {
            var background = look.HomeArt ? null : SelectedBackground(look);
            foreach (var (style, button, outline) in backgroundTiles)
            {
                if (button.IsKeyboardFocused)
                {
                    outline.Stroke = Brushes.White;
                    outline.StrokeThickness = 4;
                }
                else if (style == background)
                {
                    outline.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
                    outline.StrokeThickness = 3;
                }
                else outline.StrokeThickness = 0;
            }
            foreach (var (theme, _, face) in paletteTiles) MarkSelected(face, theme == look.Theme);
            // the thumbnails take the palette the look will have, so the theme's own backgrounds show in its colours
            var (surface, accent) = new ProfileLook(previewTheme ?? look.Theme, "", "", "", false, "").Palettes;
            foreach (var (host, ambient) in thumbnails)
            {
                AppearancePaletteService.Apply(host.Resources, false, surface, accent);
                ambient?.RefreshTheme();
            }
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
                    "solid" => shown with { Kind = "solid", HomeArt = false },
                    "local" => shown with { Kind = "local", HomeArt = false },
                    _ => shown with { Kind = "ambient", Style = hovered, HomeArt = false }
                };
            preview.Show(shown, localImage, MotionEnabled && _accessibilitySettings.AnimateBackground);
        }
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

        public void Show(ProfileLook look, ImageSource? localImage, bool animate)
        {
            var (surface, accent) = look.Palettes;
            var key = $"{surface}|{accent}|{look.Kind}|{look.Style}|{look.HomeArt}|{localImage?.GetHashCode()}";
            if (key == _shownKey) return;
            var changedTheme = _shownKey is null || !_shownKey.StartsWith($"{surface}|{accent}|", StringComparison.Ordinal);
            _shownKey = key;
            AppearancePaletteService.Apply(Stage.Resources, false, surface, accent);
            // Home's icons follow the palette's accent, as they will once it is saved
            Stage.Resources["ConsoleIconBrush"] = Stage.Resources["AccentBrush"];
            Ambient.StyleId = look.Style;
            if (changedTheme) Ambient.RefreshTheme();
            var art = look.HomeArt && Art.Source is not null;
            var local = !art && look.Kind == "local" && localImage is not null;
            Art.Visibility = art ? Visibility.Visible : Visibility.Collapsed;
            ArtScrim.Visibility = art || local ? Visibility.Visible : Visibility.Collapsed;
            Wallpaper.Source = localImage;
            Wallpaper.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            Ambient.Visibility = !art && !local && look.Kind != "solid" ? Visibility.Visible : Visibility.Collapsed;
            Ambient.SetPlaybackEnabled(animate && Ambient.Visibility == Visibility.Visible);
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
        var wallpaper = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        stage.Children.Add(wallpaper);
        var games = GetVisibleGames("Inicio");
        if (games.Count == 0) games = _games;
        var featured = games.FirstOrDefault(game => game.Id == _focusedGame) ?? games.FirstOrDefault(game => game.HeroArtworkSource is not null) ?? games.FirstOrDefault();
        var art = new Image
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
            var label = Text(LocalizationService.Translate(section), 13, "TextBrush");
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
            var name = new TextBlock { Text = featured?.Title ?? "LauncherLess", FontSize = 42, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 12) };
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
