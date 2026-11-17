using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Media.Animation;
using System.Threading;
using System.Windows.Threading;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

internal sealed class StartupProfileWindow : Window
{
    private readonly LibraryStore _store;
    private readonly bool _manageProfiles;
    private readonly StackPanel _profiles = new() { Orientation = Orientation.Vertical };
    private readonly TextBox _name = new() { MaxLength = 32, MinHeight = 38, Margin = new Thickness(0, 0, 8, 0) };
    private readonly StackPanel _create = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
    private readonly CheckBox _ask = new() { HorizontalAlignment = HorizontalAlignment.Center, FontSize = 14 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ConsoleAmbientBackground _ambient = new() { StyleId = ConsoleAmbientBackground.DefaultStyle, ParticleDensity = 1 };
    private Grid _body = null!;
    private StackPanel _welcome = null!;
    private Grid? _selectionLayer;
    private readonly CancellationTokenSource _lifetime = new();
    /// <summary>Opens the chosen profile's session behind the picker (at startup, or when another profile is chosen).</summary>
    internal Func<string, CancellationToken, Task>? PrepareDestinationAsync { get; set; }
    private bool _loading = true;
    private bool _busy;

    public bool ProfileChanged { get; private set; }
    public string? SelectedProfileId { get; private set; }

    public StartupProfileWindow(LibraryStore store, Window? owner = null)
    {
        _store = store;
        _manageProfiles = owner is not null;
        Owner = owner;
        Title = "LauncherLess";
        Width = 900; Height = 570; MinWidth = 620; MinHeight = 420;
        MaxWidth = SystemParameters.WorkArea.Width; MaxHeight = SystemParameters.WorkArea.Height;
        Width = Math.Min(Width, MaxWidth); Height = Math.Min(Height, MaxHeight);
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = owner is null || owner is MainWindow;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        FontFamily = new FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 48,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRowSpan(_ambient, 3); root.Children.Add(_ambient);
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var logo = new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/LauncherLess;component/Assets/Brand/launcherless-logo.png", UriKind.Absolute)),
            Width = 30, Height = 30, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 10, 0)
        };
        AutomationProperties.SetName(logo, "LauncherLess");
        Grid.SetColumn(logo, 0); header.Children.Add(logo);
        var brand = new TextBlock
        {
            Text = "LauncherLess", FontSize = 16, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(brand, 1); header.Children.Add(brand);
        var close = new Button { Width = 46, Height = 40, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0), ToolTip = LocalizationService.Translate("Cerrar ventana") };
        close.SetResourceReference(FrameworkElement.StyleProperty, "CloseWindowButton");
        AutomationProperties.SetName(close, LocalizationService.Translate("Cerrar ventana"));
        close.Content = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 1,1 L 11,11 M 11,1 L 1,11"),
            StrokeThickness = 1.5, Width = 12, Height = 12,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        ((System.Windows.Shapes.Path)close.Content).SetResourceReference(Shape.StrokeProperty, "TextBrush");
        close.Click += (_, _) => Close();
        WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        Grid.SetColumn(close, 3); header.Children.Add(close);
        root.Children.Add(header);

        var body = _body = new Grid { Margin = new Thickness(26, 22, 26, 16) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var profilePanel = new Border { Padding = new Thickness(16, 14, 16, 14) };
        var profileScroll = new ScrollViewer
        {
            Content = _profiles,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Center
        };
        profilePanel.Child = profileScroll;
        Grid.SetRow(body, 1); root.Children.Add(body);
        body.Children.Add(profilePanel);

        var welcome = _welcome = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(36, 0, 20, 0) };
        welcome.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("StartupProfileHeading"),
            FontSize = 32, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12)
        });
        var instruction = new TextBlock
        {
            Text = LocalizationService.TranslateKey("StartupProfileInstruction"),
            FontSize = 15, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 390
        };
        instruction.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        welcome.Children.Add(instruction);
        Grid.SetColumn(welcome, 1); body.Children.Add(welcome);

        _ask.Content = LocalizationService.Translate("Elegir perfil al iniciar LauncherLess");
        _ask.HorizontalAlignment = HorizontalAlignment.Center;
        _ask.VerticalAlignment = VerticalAlignment.Center;
        _ask.Margin = new Thickness(12, 15, 12, 18);
        _ask.Checked += AskChanged;
        _ask.Unchecked += AskChanged;
        Grid.SetRow(_ask, 2); root.Children.Add(_ask);
        Content = root;
        _ambient.SetPlaybackEnabled(true);
        Loaded += async (_, _) =>
        {
            DialogWindowAppearance.Apply(this);
            await LoadAsync();
        };
        Closed += (_, _) => { _lifetime.Cancel(); _ambient.Dispose(); };
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && _name.IsKeyboardFocusWithin) { e.Handled = true; await CreateAsync(); }
            else if (e.Key == Key.Escape && _create.Visibility == Visibility.Visible) { e.Handled = true; _create.Visibility = Visibility.Collapsed; }
        };
    }

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            _profiles.Children.Clear();
            var profiles = await _store.GetLocalProfilesAsync();
            var active = await _store.GetActiveLocalProfileIdAsync();
            _ask.IsChecked = string.Equals(await _store.GetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference), "true", StringComparison.OrdinalIgnoreCase);
            Button? activeCard = null;
            foreach (var profile in profiles)
            {
                var card = ProfileCard(profile, profile.Id == active);
                card.Tag = profile;
                card.Click += async (_, _) => await SelectAsync(profile.Id);
                if (_manageProfiles && profiles.Count > 1) AddDeleteMenu(card, profile);
                _profiles.Children.Add(card);
                if (profile.Id == active) activeCard = card;
            }
            _profiles.Children.Add(CreateAddProfileButton());
            _profiles.Children.Add(_create);
            _profiles.Children.Add(_status);
            (activeCard ?? _profiles.Children.OfType<Button>().FirstOrDefault())?.Focus();
        }
        catch (Exception error) { ShowError(error); }
        finally { _loading = false; }
    }

    private Button ProfileCard(LocalProfileInfo profile, bool active)
    {
        var content = new Grid { Margin = new Thickness(2) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var avatar = new Border
        {
            Width = 50, Height = 50, CornerRadius = new CornerRadius(25),
            ClipToBounds = true, Background = new SolidColorBrush(Color.FromArgb(72, 40, 40, 40)),
            Child = Avatar(profile)
        };
        avatar.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(avatar);
        var name = new TextBlock
        {
            Text = profile.Name, FontSize = 15, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), ToolTip = profile.Name
        };
        Grid.SetColumn(name, 1); content.Children.Add(name);
        var button = Button(string.Format(LocalizationService.TranslateKey("StartupProfileChoose"), profile.Name), "SecondaryButton");
        button.Content = content;
        button.Background = new SolidColorBrush(active ? Color.FromArgb(54, 61, 61, 61) : Color.FromArgb(20, 29, 29, 29));
        button.BorderThickness = active ? new Thickness(1.5) : new Thickness(1);
        ApplySingleBorderStyle(button, active ? "AccentBrush" : "LineBrush");
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(10, 8, 10, 8);
        button.Margin = new Thickness(0, 0, 0, 8);
        button.ToolTip = profile.Name;
        return button;
    }

    private void AddDeleteMenu(Button card, LocalProfileInfo profile)
    {
        var menu = new ContextMenu();
        var delete = new MenuItem { Header = LocalizationService.Translate("Eliminar perfil") };
        AutomationProperties.SetName(delete, LocalizationService.Format("Eliminar el perfil {0}", profile.Name));
        delete.Click += async (_, _) => await DeleteProfileAsync(profile);
        menu.Items.Add(delete);
        card.ContextMenu = menu;
    }

    private async Task DeleteProfileAsync(LocalProfileInfo profile)
    {
        var message = LocalizationService.Format(
            "¿Eliminar el perfil “{0}”? Se eliminarán su biblioteca, sus conexiones de tiendas, sus suscripciones y todos sus ajustes. Los juegos instalados seguirán en el PC.",
            profile.Name);
        if (DialogService.Show(this, message, LocalizationService.Translate("Eliminar perfil"), AppDialogButtons.YesNo, AppDialogKind.Warning) != AppDialogResult.Yes)
            return;
        try
        {
            var activeId = await _store.GetActiveLocalProfileIdAsync();
            var deleted = await _store.DeleteLocalProfileAsync(profile.Id);
            ProfileChanged |= string.Equals(profile.Id, activeId, StringComparison.Ordinal);
            try
            {
                if (LocalProfileAvatarStorage.ResolveRelativePath(deleted) is not null)
                {
                    var path = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, deleted);
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            await LoadAsync();
            _status.Text = LocalizationService.Translate("El perfil se ha eliminado.");
        }
        catch (Exception error) { ShowError(error); }
    }

    private UIElement Avatar(LocalProfileInfo profile)
    {
        try
        {
            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                using var input = File.OpenRead(LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile));
                var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = 120; bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
                return new Ellipse { Width = 50, Height = 50, Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill } };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException) { }
        var initial = new TextBlock
        {
            Text = profile.Name.Trim().Length > 0 ? profile.Name.Trim()[..1].ToUpperInvariant() : "?",
            FontSize = 27, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        initial.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return initial;
    }

    private Button CreateAddProfileButton()
    {
        var addProfile = new Button
        {
            MinHeight = 48, Padding = new Thickness(10, 6, 10, 6),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = AddProfileContent(),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            ToolTip = LocalizationService.TranslateKey("StartupProfileAdd")
        };
        ApplySingleBorderStyle(addProfile, "LineBrush");
        AutomationProperties.SetName(addProfile, LocalizationService.TranslateKey("StartupProfileAdd"));
        addProfile.Click += (_, _) => { _create.Visibility = Visibility.Visible; _name.Focus(); };
        return addProfile;
    }

    private void ApplySingleBorderStyle(Button button, string restingBorderKey)
    {
        var baseStyle = (Style)FindResource("SecondaryButton");
        var style = new Style(typeof(Button), baseStyle);
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension(restingBorderKey)));
        var keyboardFocus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        keyboardFocus.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("AccentBrush")));
        style.Triggers.Add(keyboardFocus);
        button.Style = style;
    }

    private UIElement AddProfileContent()
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var plus = new Grid { Width = 32, Height = 32, Margin = new Thickness(0, 0, 10, 0) };
        var horizontal = new Rectangle { Width = 18, Height = 2, VerticalAlignment = VerticalAlignment.Center };
        var vertical = new Rectangle { Width = 2, Height = 18, HorizontalAlignment = HorizontalAlignment.Center };
        horizontal.SetResourceReference(Shape.FillProperty, "AccentBrush");
        vertical.SetResourceReference(Shape.FillProperty, "AccentBrush");
        plus.Children.Add(horizontal); plus.Children.Add(vertical);
        content.Children.Add(plus);
        content.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("StartupProfileAdd"), VerticalAlignment = VerticalAlignment.Center });
        return content;
    }

    private Button Button(string label, string style)
    {
        var button = new Button { Content = label, MinHeight = 40, Padding = new Thickness(14, 8, 14, 8) };
        button.SetResourceReference(StyleProperty, style);
        AutomationProperties.SetName(button, label);
        return button;
    }

    private async Task SelectAsync(string id)
    {
        if (_busy) return;
        _busy = true;
        var activeId = "";
        var switchedDirectly = false;
        try
        {
            activeId = await _store.GetActiveLocalProfileIdAsync();
            var changed = !string.Equals(activeId, id, StringComparison.Ordinal);
            var delegatedSessionSwitch = _manageProfiles && PrepareDestinationAsync is not null && changed;
            if (changed && !delegatedSessionSwitch)
            {
                await _store.SwitchLocalProfileAsync(id);
                switchedDirectly = true;
                ProfileChanged = true;
            }
            SelectedProfileId = id;
            _lifetime.Token.ThrowIfCancellationRequested();
            if (PrepareDestinationAsync is not null && (!_manageProfiles || changed))
            {
                await AnimateSelectionAsync(id);
                // the desktop that opens behind must not cover the picker (and its progress) while it is still being painted
                Topmost = true;
                await PrepareDestinationAsync(id, _lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
                if (delegatedSessionSwitch) ProfileChanged = true;
            }
            DialogResult = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (switchedDirectly && !string.IsNullOrEmpty(activeId))
            {
                try { await _store.SwitchLocalProfileAsync(activeId); ProfileChanged = false; }
                catch { }
            }
            ResetSelection();
            ShowError(error);
            _busy = false;
        }
    }

    private async Task AnimateSelectionAsync(string id)
    {
        _profiles.IsEnabled = false;
        _ask.IsEnabled = false;
        var cards = _profiles.Children.OfType<Button>().Where(card => card.Tag is LocalProfileInfo).ToArray();
        var selected = cards.FirstOrDefault(card => ((LocalProfileInfo)card.Tag).Id == id);
        if (selected is null) return;
        selected.BringIntoView();
        _body.UpdateLayout();
        var target = selected.TransformToAncestor(_body).Transform(new Point());
        var layer = _selectionLayer = new Grid { IsHitTestVisible = false };
        Grid.SetColumnSpan(layer, 2);
        var canvas = new Canvas { ClipToBounds = true };
        layer.Children.Add(canvas);
        _body.Children.Add(layer);
        var motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast
            && !string.Equals(await _store.GetPreferenceAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
        _lifetime.Token.ThrowIfCancellationRequested();
        Button? chosen = null;
        foreach (var card in cards)
        {
            var point = card.TransformToAncestor(_body).Transform(new Point());
            var copy = ProfileCard((LocalProfileInfo)card.Tag, ReferenceEquals(card, selected));
            copy.Width = selected.ActualWidth; copy.Height = selected.ActualHeight;
            copy.Margin = new Thickness(0);
            Canvas.SetLeft(copy, point.X); Canvas.SetTop(copy, point.Y);
            canvas.Children.Add(copy);
            var translate = new TranslateTransform(); copy.RenderTransform = translate;
            if (ReferenceEquals(card, selected)) chosen = copy;
            else
            {
                copy.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(motion ? 180 : 0)));
                translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(target.Y - point.Y, TimeSpan.FromMilliseconds(motion ? 180 : 0)));
            }
        }
        _profiles.Visibility = Visibility.Hidden;
        _welcome.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(motion ? 180 : 0)));
        _ask.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(motion ? 180 : 0)));
        if (motion) await Task.Delay(180, _lifetime.Token);
        if (chosen is null) return;
        var shift = (TranslateTransform)chosen.RenderTransform;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation((_body.ActualWidth - chosen.Width) / 2 - target.X, TimeSpan.FromMilliseconds(motion ? 180 : 0)) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation((_body.ActualHeight - chosen.Height) / 2 - target.Y - 24, TimeSpan.FromMilliseconds(motion ? 180 : 0)) { EasingFunction = ease });
        if (motion) await Task.Delay(180, _lifetime.Token);
        canvas.Children.Remove(chosen);
        chosen.RenderTransform = Transform.Identity;
        chosen.Margin = new Thickness(0);
        layer.Children.Add(new Viewbox
        {
            Child = chosen, Width = 172, Height = 50, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 170, 0, 0)
        });
        layer.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/LauncherLess;component/Assets/Brand/launcherless-logo.png")),
            Width = 38, Height = 38, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 70)
        });
        var preparing = new TextBlock
        {
            Text = LocalizationService.TranslateKey("StartupPreparing"), FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 48, 0, 0)
        };
        preparing.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        layer.Children.Add(preparing);
        var spinner = CreateLoadingSpinner(motion);
        AutomationProperties.SetName(spinner, LocalizationService.TranslateKey("StartupPreparing"));
        layer.Children.Add(spinner);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render, _lifetime.Token);
    }

    // A faint ring with a comet that fades out behind its head: overlapping round-capped arcs stack their opacity, so the tail
    // dissolves with no visible seams, and the turn is one linear rotation (animated by the render thread, so it stays fluid
    // while the UI thread is busy loading the desktop).
    private static FrameworkElement CreateLoadingSpinner(bool motion)
    {
        const double size = 64, radius = 26, sweep = 250, arcs = 10;
        var surface = new Canvas
        {
            Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 70), RenderTransformOrigin = new Point(.5, .5)
        };
        RenderOptions.SetEdgeMode(surface, EdgeMode.Unspecified);
        var track = new System.Windows.Shapes.Ellipse
        {
            Width = radius * 2, Height = radius * 2, StrokeThickness = 3, Opacity = .14
        };
        track.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        Canvas.SetLeft(track, size / 2 - radius); Canvas.SetTop(track, size / 2 - radius);
        surface.Children.Add(track);
        static Point OnRing(double degrees)
        {
            var radians = (degrees - 90) * Math.PI / 180;
            return new Point(size / 2 + radius * Math.Cos(radians), size / 2 + radius * Math.Sin(radians));
        }
        for (var index = 0; index < arcs; index++)
        {
            var from = sweep * index / arcs;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(OnRing(from), false, false);
                context.ArcTo(OnRing(sweep), new Size(radius, radius), 0, sweep - from > 180, SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();
            var arc = new System.Windows.Shapes.Path
            {
                Data = geometry, StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = .24
            };
            arc.SetResourceReference(Shape.StrokeProperty, "TextBrush");
            surface.Children.Add(arc);
        }
        if (motion)
        {
            var rotation = new RotateTransform(); surface.RenderTransform = rotation;
            var turn = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(turn, 60);
            rotation.BeginAnimation(RotateTransform.AngleProperty, turn);
        }
        return surface;
    }

    private void ResetSelection()
    {
        if (_selectionLayer is not null) _body.Children.Remove(_selectionLayer);
        _selectionLayer = null;
        Topmost = false;
        _profiles.Visibility = Visibility.Visible; _profiles.IsEnabled = true;
        _ask.IsEnabled = true;
        _welcome.BeginAnimation(OpacityProperty, null); _ask.BeginAnimation(OpacityProperty, null);
    }

    private async Task CreateAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var profile = await _store.CreateLocalProfileAsync(_name.Text);
            await _store.SwitchLocalProfileAsync(profile.Id);
            ProfileChanged = true;
            await LoadAsync();
            _busy = false;
            await SelectAsync(profile.Id);
        }
        catch (Exception error) { ShowError(error); _busy = false; }
    }

    private async void AskChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { await _store.SetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference, _ask.IsChecked == true ? "true" : "false"); }
        catch (Exception error) { ShowError(error); }
    }

    private void ShowError(Exception error) => _status.Text = LocalizationService.Translate(error.Message);
}
