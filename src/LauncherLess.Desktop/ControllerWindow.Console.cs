using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.ViewModels;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private readonly Border _consoleFocus = new() { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Canvas _focusLayer = new() { IsHitTestVisible = false, ClipToBounds = true };
    private FrameworkElement? _focusTarget;
    private Rect _focusRect;
    private bool _achievementPage;
    private bool MotionEnabled => !_reducedMotion && SystemParameters.ClientAreaAnimation;
    private readonly Random _ambientRandom = new(73421);
    private readonly List<Ellipse> _ambientStars = [];
    private readonly System.Windows.Shapes.Path _shootingStar = new()
    {
        Data = Geometry.Parse("M 0,0 L 190,0"),
        StrokeThickness = 1.5,
        Opacity = 0,
        IsHitTestVisible = false,
        RenderTransform = new RotateTransform(25)
    };
    private DispatcherTimer? _shootingStarTimer;

    private static ListBox? ParentList(DependencyObject? element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ListBox list) return list;
        return null;
    }

    private void InitializeConsolePresentation()
    {
        _consoleFocus.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        Panel.SetZIndex(_focusLayer, 100);
        _focusLayer.Children.Add(_consoleFocus); _root.Children.Add(_focusLayer);
        _root.AddHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            var target = e.NewFocus as DependencyObject;
            while (target is not null && target != _root)
            {
                if (target is Control control && control is ButtonBase or ComboBox or TextBoxBase or PasswordBox or Slider or ListBox)
                { MoveConsoleFocus(control); return; }
                target = VisualTreeHelper.GetParent(target);
            }
            _focusTarget = null; _consoleFocus.Visibility = Visibility.Collapsed;
        }), true);
        _root.LayoutUpdated += (_, _) => UpdateConsoleFocus();
    }

    private void InitializeAmbientBackground()
    {
        _ambientBackground.Background = new RadialGradientBrush
        {
            Center = new Point(.5, .48),
            GradientOrigin = new Point(.47, .43),
            RadiusX = .88,
            RadiusY = .92,
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            GradientStops = new GradientStopCollection
            {
                new(Color.FromRgb(20, 24, 33), 0),
                new(Color.FromRgb(10, 12, 17), .57),
                new(Color.FromRgb(3, 4, 7), 1)
            }
        };
        var random = new Random(3187);
        for (var index = 0; index < 74; index++)
        {
            var radius = random.Next(1, 4) * .45;
            var star = new Ellipse
            {
                Width = radius,
                Height = radius,
                Fill = new SolidColorBrush(Color.FromRgb(206, 218, 239)),
                Opacity = .16 + random.NextDouble() * .32,
                IsHitTestVisible = false,
                Tag = new Point(random.NextDouble(), random.NextDouble())
            };
            _ambientStars.Add(star);
            _ambientBackground.Children.Add(star);
        }
        _shootingStar.Stroke = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0, 210, 225, 255), 0),
            new(Color.FromArgb(205, 218, 231, 255), .72),
            new(Color.FromArgb(0, 255, 255, 255), 1)
        }, new Point(0, 0), new Point(1, 0));
        _ambientBackground.Children.Add(_shootingStar);
        _ambientBackground.SizeChanged += (_, _) => PositionAmbientStars();
        _shootingStarTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5 + _ambientRandom.Next(5))
        };
        _shootingStarTimer.Tick += (_, _) => ShowShootingStar();
        PositionAmbientStars();
    }

    private void PositionAmbientStars()
    {
        var width = _ambientBackground.ActualWidth;
        var height = _ambientBackground.ActualHeight;
        if (width <= 0 || height <= 0) return;
        foreach (var star in _ambientStars)
        {
            var position = (Point)star.Tag;
            Canvas.SetLeft(star, position.X * width);
            Canvas.SetTop(star, position.Y * height);
        }
    }

    private void UpdateAmbientBackground()
    {
        var primaryScreens = _screen is "Inicio" or "Biblioteca" or "Ofertas";
        var hasSelectedGame = _detail is not null || _focusedGame.HasValue;
        var showAmbient = !primaryScreens || !hasSelectedGame;
        _ambientBackground.Visibility = showAmbient ? Visibility.Visible : Visibility.Collapsed;
        if (showAmbient && MotionEnabled)
        {
            if (_shootingStarTimer is { IsEnabled: false } timer) timer.Start();
        }
        else StopShootingStarTimer();
    }

    private void ShowShootingStar()
    {
        if (_closed || _ambientBackground.Visibility != Visibility.Visible || !MotionEnabled) return;
        _shootingStarTimer?.Stop();
        _shootingStarTimer!.Interval = TimeSpan.FromSeconds(12 + _ambientRandom.Next(13));
        var width = _ambientBackground.ActualWidth;
        var height = _ambientBackground.ActualHeight;
        if (width < 1 || height < 1) { _shootingStarTimer.Start(); return; }
        var left = width * (.47 + _ambientRandom.NextDouble() * .48);
        var top = height * (.04 + _ambientRandom.NextDouble() * .32);
        Canvas.SetLeft(_shootingStar, left);
        Canvas.SetTop(_shootingStar, top);
        _shootingStar.BeginAnimation(OpacityProperty, null);
        _shootingStar.BeginAnimation(Canvas.LeftProperty, null);
        _shootingStar.BeginAnimation(Canvas.TopProperty, null);
        _shootingStar.Opacity = 0;
        var fade = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(1.35),
            KeyFrames = new DoubleKeyFrameCollection
            {
                new LinearDoubleKeyFrame(.68, KeyTime.FromPercent(.22)),
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
            }
        };
        fade.Completed += (_, _) =>
        {
            _shootingStar.BeginAnimation(OpacityProperty, null);
            _shootingStar.BeginAnimation(Canvas.LeftProperty, null);
            _shootingStar.BeginAnimation(Canvas.TopProperty, null);
            _shootingStar.Opacity = 0;
            if (!_closed && _ambientBackground.Visibility == Visibility.Visible && MotionEnabled) _shootingStarTimer?.Start();
        };
        _shootingStar.BeginAnimation(OpacityProperty, fade);
        var travel = TimeSpan.FromSeconds(1.35);
        _shootingStar.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(left, left - width * .24, travel) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
        _shootingStar.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(top, top + height * .18, travel) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
    }

    private void StopShootingStarTimer()
    {
        _shootingStarTimer?.Stop();
        _shootingStar.BeginAnimation(OpacityProperty, null);
        _shootingStar.BeginAnimation(Canvas.LeftProperty, null);
        _shootingStar.BeginAnimation(Canvas.TopProperty, null);
        _shootingStar.Opacity = 0;
    }

    private void StopAmbientBackground()
    {
        _shootingStarTimer?.Stop();
        _shootingStarTimer = null;
    }

    private void MoveConsoleFocus(FrameworkElement button)
    {
        _focusTarget = button;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(UpdateConsoleFocus));
    }

    private void UpdateConsoleFocus()
    {
        if (_focusTarget is not { IsKeyboardFocusWithin: true, IsVisible: true } target || !target.IsDescendantOf(_root))
        { _consoleFocus.Visibility = Visibility.Collapsed; return; }
        var rect = target.TransformToAncestor(_root).TransformBounds(new Rect(target.RenderSize));
        rect.Inflate(3, 3);
        if (rect.Width <= 0 || rect.Height <= 0 || rect == _focusRect && _consoleFocus.Visibility == Visibility.Visible) return;
        var animate = MotionEnabled && _consoleFocus.Visibility == Visibility.Visible;
        _focusRect = rect; _consoleFocus.Visibility = Visibility.Visible;
        Move(Canvas.LeftProperty, rect.Left); Move(Canvas.TopProperty, rect.Top);
        Move(WidthProperty, rect.Width); Move(HeightProperty, rect.Height);
        void Move(DependencyProperty property, double value)
        {
            var current = (double)_consoleFocus.GetValue(property);
            _consoleFocus.BeginAnimation(property, null); _consoleFocus.SetValue(property, value);
            if (animate && double.IsFinite(current))
                _consoleFocus.BeginAnimation(property, new DoubleAnimation(current, value, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        }
    }

    private void AnimateHomeCoverSelection(Button? selected)
    {
        var selectedIndex = selected is null ? -1 : _covers.IndexOf(selected);
        var extraWidth = selected?.ActualWidth * .25 ?? 0;
        var anchor = selected?.RenderTransformOrigin.X ?? 0;
        for (var index = 0; index < _covers.Count; index++)
        {
            var offset = selectedIndex < 0 || index == selectedIndex ? 0
                : index < selectedIndex ? -extraWidth * anchor : extraWidth * (1 - anchor);
            AnimateCover(_covers[index], index == selectedIndex ? 1.25 : 1, offset);
        }
    }

    private void AnimateCover(Button card, double scale, double offset = 0)
    {
        if (card.RenderTransform is not TransformGroup group)
        {
            group = new TransformGroup();
            group.Children.Add(new ScaleTransform(1, 1)); group.Children.Add(new TranslateTransform());
            card.RenderTransform = group;
        }
        var sizing = (ScaleTransform)group.Children[0];
        var position = (TranslateTransform)group.Children[1];
        Animate(sizing, ScaleTransform.ScaleXProperty, scale);
        Animate(sizing, ScaleTransform.ScaleYProperty, scale);
        Animate(position, TranslateTransform.XProperty, offset);
        void Animate(Animatable transform, DependencyProperty property, double value)
        {
            var previous = (double)transform.GetValue(property); transform.BeginAnimation(property, null); transform.SetValue(property, value);
            if (MotionEnabled) transform.BeginAnimation(property, new DoubleAnimation(previous, value, TimeSpan.FromMilliseconds(100)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        }
    }

    private void AnimateGamePreview()
    {
        _background.BeginAnimation(OpacityProperty, null);
        if (MotionEnabled) _background.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, _background.Opacity, TimeSpan.FromMilliseconds(230)) { FillBehavior = FillBehavior.Stop });
    }

    private void AddTrophySummary(Panel panel)
    {
        var summary = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        var hideEmptyOrSynchronized = new HideEmptyOrSynchronizedAchievementStatusConverter();
        var count = Text("", 26);
        count.SetBinding(TextBlock.TextProperty, new Binding("SelectedAchievementCountLabel"));
        count.SetBinding(UIElement.VisibilityProperty, new Binding("SelectedAchievementCountLabel") { Converter = hideEmptyOrSynchronized });
        summary.Children.Add(count);
        var progressLabel = Text("", 20);
        progressLabel.SetBinding(TextBlock.TextProperty, new Binding("SelectedAchievementProgressLabel"));
        progressLabel.SetBinding(UIElement.VisibilityProperty, new Binding("SelectedAchievementProgressLabel") { Converter = hideEmptyOrSynchronized });
        summary.Children.Add(progressLabel);
        BoundText(summary, "SelectedPlatinumLabel", 22);
        BoundText(summary, "SelectedOfficialAwardLabel", 18);
        var progress = new ProgressBar { Maximum = 1, Height = 6, Margin = new Thickness(0, 6, 0, 16) };
        progress.SetBinding(ProgressBar.ValueProperty, new Binding("SelectedAchievementProgress") { Mode = BindingMode.OneWay }); summary.Children.Add(progress);
        void UpdateProgressVisibility() => progress.Visibility = _vm.HasVerifiedAchievementProgress ? Visibility.Visible : Visibility.Collapsed;
        PropertyChangedEventHandler summaryChanged = (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.HasVerifiedAchievementProgress) or nameof(MainViewModel.SelectedAchievementProgress)) UpdateProgressVisibility();
        };
        _vm.PropertyChanged += summaryChanged; _unwire.Add(() => _vm.PropertyChanged -= summaryChanged); UpdateProgressVisibility();
        var tiers = new WrapPanel(); summary.Children.Add(tiers); panel.Children.Add(summary);
        void Refresh()
        {
            tiers.Children.Clear();
            foreach (var tier in new[] { ("Platinum", "Platino", "#8FDFFF"), ("Gold", "Oro", "#F3CB68"), ("Silver", "Plata", "#CCD7E3"), ("Bronze", "Bronce", "#D9A482") })
            {
                var known = _vm.SelectedAchievements.Where(a => a.IsVerified && string.Equals(a.Tier, tier.Item1, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (known.Length == 0) continue;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 28, 8) };
                var icon = ControllerIcons.Create("Logros", 28); icon.Stroke = (Brush)new BrushConverter().ConvertFromString(tier.Item3)!;
                row.Children.Add(icon); row.Children.Add(new TextBlock { Text = $"  {tier.Item2}  {known.Count(a => a.IsUnlocked)} / {known.Length}", FontSize = 21 }); tiers.Children.Add(row);
            }
        }

        NotifyCollectionChangedEventHandler changed = (_, _) => Refresh();
        _vm.SelectedAchievements.CollectionChanged += changed;
        _unwire.Add(() => _vm.SelectedAchievements.CollectionChanged -= changed); Refresh();
    }

    private sealed class HideEmptyOrSynchronizedAchievementStatusConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var text = value?.ToString();
            return string.IsNullOrWhiteSpace(text) || text.Contains("Progreso sincronizado", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Binding.DoNothing;
    }

    private static DataTemplate AchievementRowTemplate() => (DataTemplate)System.Windows.Markup.XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                      xmlns:p="clr-namespace:LauncherLess.Desktop.Presentation;assembly=LauncherLess">
          <DataTemplate.Resources><p:FileImageConverter x:Key="Artwork" /></DataTemplate.Resources>
          <Grid Margin="12,14">
            <Grid.ColumnDefinitions><ColumnDefinition Width="80"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
            <Grid Width="64" Height="64" VerticalAlignment="Top" Margin="0,0,16,0">
              <Border Background="{DynamicResource RaisedBrush}" CornerRadius="5"/>
              <Path Data="M7,2 H17 V9 C17,16 7,16 7,9 Z M7,4 H2 V7 C2,11 5,12 8,12 M17,4 H22 V7 C22,11 19,12 16,12 M12,14 V20 M7,22 H17"
                    Width="34" Height="34" Stretch="Uniform" StrokeThickness="1.6">
                <Path.Style><Style TargetType="Path"><Setter Property="Stroke" Value="{DynamicResource MutedBrush}"/>
                  <Style.Triggers>
                    <DataTrigger Binding="{Binding Tier}" Value="Gold"><Setter Property="Stroke" Value="#F3CB68"/></DataTrigger>
                    <DataTrigger Binding="{Binding Tier}" Value="Silver"><Setter Property="Stroke" Value="#CCD7E3"/></DataTrigger>
                    <DataTrigger Binding="{Binding Tier}" Value="Bronze"><Setter Property="Stroke" Value="#D9A482"/></DataTrigger>
                    <DataTrigger Binding="{Binding Tier}" Value="Platinum"><Setter Property="Stroke" Value="#8FDFFF"/></DataTrigger>
                  </Style.Triggers>
                </Style></Path.Style>
              </Path>
              <Image Source="{Binding IconUrl, Converter={StaticResource Artwork}, ConverterParameter=96}" Stretch="Uniform"/>
            </Grid>
            <StackPanel Grid.Column="1">
              <TextBlock Text="{Binding Name}" FontSize="24" FontWeight="SemiBold" TextWrapping="Wrap"/>
              <TextBlock Text="{Binding Description}" FontSize="19" Foreground="{DynamicResource MutedBrush}" TextWrapping="Wrap" Margin="0,5,0,0"/>
              <TextBlock Text="{Binding StateLabel}" FontSize="17" Foreground="{DynamicResource AccentBrush}" Margin="0,8,0,0"/>
              <TextBlock Text="{Binding DetailLabel}" FontSize="16" Foreground="{DynamicResource MutedBrush}" TextWrapping="Wrap" Margin="0,3,0,0"/>
            </StackPanel>
          </Grid>
        </DataTemplate>
        """);

    private int _trophyRenderGeneration;
    private int _trophyPagingFocus;
    private async void TrophyLibrary()
    {
        var generation = ++_trophyRenderGeneration;
        _body.Children.Add(Text("Tus trofeos", 36));
        BoundText(_body, "Profile.AchievementCountLabel", 24);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 20) };
        var trophy = ControllerIcons.Create("Logros", 38); trophy.Stroke = Brushes.LightSkyBlue; trophy.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(trophy);
        var count = new TextBlock { FontSize = 30, Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        count.SetBinding(TextBlock.TextProperty, new Binding("Profile.PlatinumGames")); row.Children.Add(count);
        row.Children.Add(new TextBlock { Text = LocalizationService.Translate("juegos completados al 100 %"), FontSize = 22, VerticalAlignment = VerticalAlignment.Center }); _body.Children.Add(row);
        var gamesPanel = new StackPanel(); _body.Children.Add(gamesPanel);
        try
        {
            var games = await Task.Run(async () => (await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).OrderBy(g => g.Title).ToArray());
            if (_closed || _screen != "Logros" || generation != _trophyRenderGeneration) return;
            _page = Math.Clamp(_page, 0, Math.Max(0, (games.Length - 1) / 12));
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = Width >= 1400 ? 3 : 2 };
            gamesPanel.Children.Add(grid);
            foreach (var game in games.Skip(_page * 12).Take(12))
            {
                var button = RawButton(game.Title + " · " + LocalizationService.Translate("Ver logros"), () => { _detail = game; _vm.SelectLibraryGameCommand.Execute(game); Achievements(); });
                button.GotKeyboardFocus += (_, _) => _trophyPagingFocus = 0;
                var content = new DockPanel();
                var art = new Image { Width = 58, Height = 76, Margin = new Thickness(0, 0, 16, 0), Stretch = Stretch.UniformToFill, Source = _images.Convert(game.ArtworkSource!, typeof(ImageSource), 120, System.Globalization.CultureInfo.CurrentCulture) as ImageSource };
                DockPanel.SetDock(art, Dock.Left); content.Children.Add(art);
                var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                title.Children.Add(new TextBlock { Text = game.Title, FontSize = 21, TextWrapping = TextWrapping.Wrap, MaxHeight = 58, TextTrimming = TextTrimming.CharacterEllipsis });
                title.Children.Add(new TextBlock { Text = LocalizationService.Translate("Ver logros"), FontSize = 17, Margin = new Thickness(0, 7, 0, 0) }); content.Children.Add(title);
                button.Content = content; button.HorizontalContentAlignment = HorizontalAlignment.Stretch; grid.Children.Add(button);
            }
            if (games.Length == 0) gamesPanel.Children.Add(Text("Importa juegos para consultar sus logros guardados.", 22));
            if (games.Length > 12)
            {
                var paging = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
                var previous = Button("←", () => { _page--; _trophyPagingFocus = -1; Render(); });
                System.Windows.Automation.AutomationProperties.SetName(previous, LocalizationService.Translate("Página anterior")); previous.IsEnabled = _page > 0; paging.Children.Add(previous);
                paging.Children.Add(Text($"{_page + 1} / {(games.Length + 11) / 12}", 22));
                var next = Button("→", () => { _page++; _trophyPagingFocus = 1; Render(); });
                System.Windows.Automation.AutomationProperties.SetName(next, LocalizationService.Translate("Página siguiente")); next.IsEnabled = (_page + 1) * 12 < games.Length; paging.Children.Add(next); _libraryPager.Children.Add(paging); _libraryPager.Visibility = Visibility.Visible;
            }
            if (_trophyPagingFocus != 0 && _libraryPager.Children.OfType<WrapPanel>().LastOrDefault() is { } pager)
            { var buttons = pager.Children.OfType<Button>().Where(b => b.IsEnabled).ToArray(); var target = _trophyPagingFocus < 0 ? buttons.FirstOrDefault() : buttons.LastOrDefault();
              _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => { if (generation == _trophyRenderGeneration && _screen == "Logros") { target?.Focus(); target?.BringIntoView(); } })); }
            else FocusFirst(gamesPanel);
        }
        catch (Exception error) { if (!_closed && _screen == "Logros") gamesPanel.Children.Add(RawText(LocalizationService.Translate("No se pudieron cargar los juegos: ") + error.Message, 22)); }
    }
}
