using System.IO;
using System.Runtime.ExceptionServices;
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
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

/// <summary>
/// The profile picker of the desktop (at startup and from Profile). Under the profiles, Manage profiles and a square add button;
/// managing stretches the add button across the row, shows a pencil in each profile and a bin beside it. The pencil and the add
/// button open the profile editor, the bin asks before deleting.
/// </summary>
internal sealed partial class StartupProfileWindow : Window
{
    private const double ActionHeight = 48, BinWidth = 40, BinGap = 8, ProfileCardWidth = 268;
    private static readonly Geometry PencilGeometry = Frozen(Geometry.Parse("M 3,17 L 3,21 L 7,21 L 18,10 L 14,6 Z M 12,8 L 16,12 M 15,5 L 16.5,3.5 C 17.3,2.7 18.3,2.7 19,3.5 L 20.5,5 C 21.3,5.7 21.3,6.7 20.5,7.5 L 19,9"));
    private static readonly Geometry BinGeometry = Frozen(Geometry.Parse("M 4,6.5 L 20,6.5 M 9,6.5 L 9,4 L 15,4 L 15,6.5 M 6,6.5 L 7,20 L 17,20 L 18,6.5 M 10,10.5 L 10,16 M 14,10.5 L 14,16"));

    private readonly LibraryStore _store;
    private readonly bool _manageProfiles;
    private readonly bool _editActiveProfile;
    private readonly LocalProfileInfo? _directProfile;
    private readonly LocalProfileInfo? _editTargetProfile;
    private readonly bool _reducedMotionProvided;
    private readonly StackPanel _profiles = new() { Orientation = Orientation.Vertical };
    private readonly List<Button> _cards = [];
    private readonly List<(Button Card, FrameworkElement Pencil, Button? Bin)> _manageParts = [];
    private readonly CheckBox _ask = new() { HorizontalAlignment = HorizontalAlignment.Center, FontSize = 14 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly ConsoleAmbientBackground _ambient = new() { StyleId = ConsoleAmbientBackground.DefaultStyle, ParticleDensity = 1 };
    private readonly Grid _screens = new();
    private Grid _body = null!;
    private Border _profilePanel = null!;
    private StackPanel _welcome = null!;
    private TextBlock _heading = null!, _instruction = null!;
    private Button _done = null!;
    private Grid _actions = null!;
    private Button _manage = null!, _add = null!;
    private TextBlock _addLabel = null!;
    private Grid? _selectionLayer;
    private readonly CancellationTokenSource _lifetime = new();
    /// <summary>Opens the chosen profile's session behind the picker (at startup, or when another profile is chosen).</summary>
    internal Func<string, CancellationToken, Task>? PrepareDestinationAsync { get; set; }
    /// <summary>Captures an unexpected startup failure when loading a profile directly.</summary>
    internal ExceptionDispatchInfo? StartupFailure { get; private set; }
    private bool _loading = true;
    private bool _busy;
    private bool _managing;
    private bool _motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    public bool ProfileChanged { get; private set; }
    public string? SelectedProfileId { get; private set; }

    public StartupProfileWindow(LibraryStore store, Window? owner = null, LocalProfileInfo? directProfile = null, bool? reducedMotion = null, bool editActiveProfile = false, LocalProfileInfo? editTargetProfile = null)
    {
        _store = store;
        _manageProfiles = owner is not null;
        _editActiveProfile = editActiveProfile || editTargetProfile is not null;
        _directProfile = directProfile;
        _editTargetProfile = editTargetProfile;
        _reducedMotionProvided = reducedMotion.HasValue;
        if (reducedMotion == true) _motion = false;
        Owner = owner;
        Title = "LaunchLess";
        var workArea = SystemParameters.WorkArea;
        Width = MinWidth = MaxWidth = Math.Min(960, workArea.Width);
        Height = MinHeight = MaxHeight = Math.Min(570, workArea.Height);
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = owner is null || owner is MainWindow;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = new FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 48,
            ResizeBorderThickness = new Thickness(0),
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
            Source = new BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Brand/launchless-logo.png", UriKind.Absolute)),
            Width = 30, Height = 30, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 10, 0)
        };
        AutomationProperties.SetName(logo, "LaunchLess");
        Grid.SetColumn(logo, 0); header.Children.Add(logo);
        var brand = new TextBlock
        {
            Text = "LaunchLess", FontSize = 16, FontWeight = FontWeights.SemiBold,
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
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var profilePanel = _profilePanel = new Border { Padding = new Thickness(16, 14, 16, 14) };
        var list = new StackPanel();
        list.Children.Add(_profiles);
        list.Children.Add(CreateActions());
        list.Children.Add(_status);
        var profileScroll = new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Center
        };
        profilePanel.Child = profileScroll;
        Grid.SetRow(body, 1); root.Children.Add(body);
        body.Children.Add(profilePanel);

        var welcome = _welcome = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(36, 0, 20, 0) };
        _heading = new TextBlock
        {
            Text = LocalizationService.TranslateKey("StartupProfileHeading"),
            FontSize = 32, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12)
        };
        welcome.Children.Add(_heading);
        _instruction = new TextBlock
        {
            Text = LocalizationService.TranslateKey("StartupProfileInstruction"),
            FontSize = 15, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 390
        };
        _instruction.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        welcome.Children.Add(_instruction);
        _done = Button(LocalizationService.TranslateKey("StartupProfileDone"), "SecondaryButton");
        _done.MinWidth = 120;
        _done.HorizontalAlignment = HorizontalAlignment.Center;
        _done.Margin = new Thickness(0, 20, 0, 0);
        _done.Visibility = Visibility.Collapsed;
        _done.Click += (_, _) => SetManaging(false);
        welcome.Children.Add(_done);
        Grid.SetColumn(welcome, 1); body.Children.Add(welcome);

        // the editor and the delete confirmation take the place of the list
        _screens.Visibility = Visibility.Collapsed;
        _screens.Margin = new Thickness(26, 10, 26, 16);
        Grid.SetRow(_screens, 1); root.Children.Add(_screens);

        _ask.Content = LocalizationService.Translate("Elegir perfil al iniciar LaunchLess");
        _ask.HorizontalAlignment = HorizontalAlignment.Center;
        _ask.VerticalAlignment = VerticalAlignment.Center;
        _ask.Margin = new Thickness(12, 15, 12, 18);
        _ask.Checked += AskChanged;
        _ask.Unchecked += AskChanged;
        Grid.SetRow(_ask, 2); root.Children.Add(_ask);
        Content = root;
        _ambient.SetPlaybackEnabled(true);
        if (_directProfile is not null)
        {
            _loading = false;
            _busy = true;
            ShowDirectLoadingLayer(_directProfile);
        }
        Loaded += async (_, _) =>
        {
            DialogWindowAppearance.Apply(this);
            if (_directProfile is not null) await LoadDirectAsync(_directProfile);
            else
            {
                await LoadAsync();
                if (_editActiveProfile && !_lifetime.IsCancellationRequested)
                {
                    var target = _editTargetProfile ?? await _store.GetActiveLocalProfileAsync(_lifetime.Token);
                    await ShowEditorAsync(target);
                }
            }
        };
        _statusTimer.Tick += (_, _) => ClearStatus();
        Closed += (_, _) => { _statusTimer.Stop(); _lifetime.Cancel(); _ambient.Dispose(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_screens.Visibility == Visibility.Visible) { e.Handled = true; CloseScreen(); }
            else if (_managing) { e.Handled = true; SetManaging(false); }
        };
    }

    private async Task LoadAsync(string? focusProfileId = null)
    {
        _loading = true;
        try
        {
            _profiles.Children.Clear();
            _cards.Clear();
            _manageParts.Clear();
            var profiles = await _store.GetLocalProfilesAsync();
            var active = await _store.GetActiveLocalProfileIdAsync();
            _ask.IsChecked = string.Equals(await _store.GetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference), "true", StringComparison.OrdinalIgnoreCase);
            _motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast
                && !string.Equals(await _store.GetPreferenceAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
            Button? focusCard = null;
            foreach (var profile in profiles)
            {
                var card = ProfileCard(profile, profile.Id == active, out var pencil);
                card.Tag = profile;
                card.Click += async (_, _) =>
                {
                    if (_managing) await ShowEditorAsync(profile);
                    else await SelectAsync(profile.Id);
                };
                var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(card);
                // a profile can be deleted while another one is left
                var bin = profiles.Count > 1 ? BinButton(profile) : null;
                if (bin is not null) { Grid.SetColumn(bin, 1); row.Children.Add(bin); }
                _profiles.Children.Add(row);
                _cards.Add(card);
                _manageParts.Add((card, pencil, bin));
                if (profile.Id == (focusProfileId ?? active)) focusCard = card;
            }
            ShowManageParts(_managing, animate: false);
            (focusCard ?? _cards.FirstOrDefault())?.Focus();
        }
        catch (Exception error) { ShowError(error); }
        finally { _loading = false; }
    }

    private Button ProfileCard(LocalProfileInfo profile, bool active, out FrameworkElement pencil)
    {
        var content = new Grid { Margin = new Thickness(2) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var avatar = new Border
        {
            Width = 50, Height = 50, CornerRadius = new CornerRadius(25),
            ClipToBounds = true, SnapsToDevicePixels = false, CacheMode = null,
            Background = new SolidColorBrush(Color.FromArgb(72, 40, 40, 40)),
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
        var icon = StrokeIcon(PencilGeometry, 18);
        pencil = new Border { Width = 30, Height = 30, Child = icon, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Visibility = Visibility.Collapsed };
        Grid.SetColumn(pencil, 2); content.Children.Add(pencil);
        var button = Button(string.Format(LocalizationService.TranslateKey("StartupProfileChoose"), profile.Name), "SecondaryButton");
        button.Content = content;
        button.Background = new SolidColorBrush(active ? Color.FromArgb(54, 61, 61, 61) : Color.FromArgb(20, 29, 29, 29));
        button.BorderThickness = active ? new Thickness(1.5) : new Thickness(1);
        ApplySingleBorderStyle(button, active ? "AccentBrush" : "LineBrush");
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(10, 8, 10, 8);
        button.Margin = new Thickness(0);
        button.ToolTip = profile.Name;
        return button;
    }

    private Button BinButton(LocalProfileInfo profile)
    {
        var label = string.Format(LocalizationService.TranslateKey("StartupProfileDelete"), profile.Name);
        var bin = new Button
        {
            Width = BinWidth, Height = BinWidth, Padding = new Thickness(0), Margin = new Thickness(BinGap, 0, 0, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            Content = StrokeIcon(BinGeometry, 20), ToolTip = label, Visibility = Visibility.Collapsed, Opacity = 0
        };
        ApplySingleBorderStyle(bin, "LineBrush");
        AutomationProperties.SetName(bin, label);
        bin.Click += (_, _) => ShowDeleteConfirmation(profile);
        return bin;
    }

    // Manage profiles, and a square add button that stretches across the row while profiles are managed.
    private Grid CreateActions()
    {
        _actions = new Grid { Height = ActionHeight, Margin = new Thickness(0, 0, 0, 0) };
        _manage = new Button
        {
            Content = LocalizationService.TranslateKey("StartupProfileManage"), Padding = new Thickness(12, 6, 12, 6),
            HorizontalContentAlignment = HorizontalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, ActionHeight + BinGap, 0)
        };
        ApplySingleBorderStyle(_manage, "LineBrush");
        AutomationProperties.SetName(_manage, LocalizationService.TranslateKey("StartupProfileManage"));
        _manage.Click += (_, _) => SetManaging(true);
        _actions.Children.Add(_manage);

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var plus = new Grid { Width = 30, Height = 30 };
        var horizontal = new Rectangle { Width = 18, Height = 2, VerticalAlignment = VerticalAlignment.Center };
        var vertical = new Rectangle { Width = 2, Height = 18, HorizontalAlignment = HorizontalAlignment.Center };
        horizontal.SetResourceReference(Shape.FillProperty, "AccentBrush");
        vertical.SetResourceReference(Shape.FillProperty, "AccentBrush");
        plus.Children.Add(horizontal); plus.Children.Add(vertical);
        content.Children.Add(plus);
        _addLabel = new TextBlock
        {
            Text = LocalizationService.TranslateKey("StartupProfileAdd"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), Visibility = Visibility.Collapsed, Opacity = 0
        };
        content.Children.Add(_addLabel);
        _add = new Button
        {
            Width = ActionHeight, Height = ActionHeight, HorizontalAlignment = HorizontalAlignment.Right,
            // the plus stays where it is while the button stretches to the left of it
            Padding = new Thickness((ActionHeight - 2 - 30) / 2, 0, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent, BorderThickness = new Thickness(1), ClipToBounds = true,
            Content = content, ToolTip = LocalizationService.TranslateKey("StartupProfileAdd")
        };
        ApplySingleBorderStyle(_add, "LineBrush");
        AutomationProperties.SetName(_add, LocalizationService.TranslateKey("StartupProfileAdd"));
        _add.Click += async (_, _) => await ShowEditorAsync(null);
        _actions.Children.Add(_add);
        return _actions;
    }

    private void SetManaging(bool managing)
    {
        if (_managing == managing || _busy) return;
        _managing = managing;
        _heading.Text = LocalizationService.TranslateKey(managing ? "StartupProfileManageHeading" : "StartupProfileHeading");
        _instruction.Text = LocalizationService.TranslateKey(managing ? "StartupProfileManageInstruction" : "StartupProfileInstruction");
        _done.Visibility = managing ? Visibility.Visible : Visibility.Collapsed;
        ShowManageParts(managing, animate: true);
        if (managing) _add.Focus();
        else _manage.Focus();
    }

    private void ShowManageParts(bool managing, bool animate)
    {
        var duration = TimeSpan.FromMilliseconds(animate && _motion ? 260 : 0);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        foreach (var (card, pencil, bin) in _manageParts)
        {
            card.SetValue(AutomationProperties.NameProperty, managing
                ? string.Format(LocalizationService.TranslateKey("StartupProfileEdit"), ((LocalProfileInfo)card.Tag).Name)
                : string.Format(LocalizationService.TranslateKey("StartupProfileChoose"), ((LocalProfileInfo)card.Tag).Name));
            pencil.Visibility = managing ? Visibility.Visible : Visibility.Collapsed;
            if (managing) pencil.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration));
            if (bin is null) continue;
            // the bin opens a space beside the card: the card gives up the room as the bin grows into it
            bin.Visibility = Visibility.Visible;
            var grow = new DoubleAnimation(managing ? BinWidth : 0, duration) { EasingFunction = ease };
            if (!managing) grow.Completed += (_, _) => { if (!_managing) bin.Visibility = Visibility.Collapsed; };
            bin.BeginAnimation(WidthProperty, grow);
            bin.BeginAnimation(MarginProperty, new ThicknessAnimation(new Thickness(managing ? BinGap : 0, 0, 0, 0), duration) { EasingFunction = ease });
            bin.BeginAnimation(OpacityProperty, new DoubleAnimation(managing ? 1 : 0, duration));
        }

        // Manage profiles gives way to the add button, which stretches across the row and shows its label
        var full = Math.Max(ActionHeight, _actions.ActualWidth);
        if (managing)
        {
            _addLabel.Visibility = Visibility.Visible;
            _manage.IsHitTestVisible = false;
            _manage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, duration));
            var stretch = new DoubleAnimation(ActionHeight, full, duration) { EasingFunction = ease };
            stretch.Completed += (_, _) =>
            {
                if (!_managing) return;
                _manage.Visibility = Visibility.Collapsed;
                // from here the button follows the width of the window
                _add.BeginAnimation(WidthProperty, null);
                _add.Width = double.NaN;
                _add.HorizontalAlignment = HorizontalAlignment.Stretch;
            };
            _add.HorizontalAlignment = HorizontalAlignment.Right;
            _add.BeginAnimation(WidthProperty, stretch);
            _addLabel.BeginAnimation(OpacityProperty, new DoubleAnimation(1, duration));
        }
        else
        {
            _manage.Visibility = Visibility.Visible;
            _manage.IsHitTestVisible = true;
            _manage.BeginAnimation(OpacityProperty, new DoubleAnimation(1, duration));
            var width = _add.ActualWidth > 0 ? _add.ActualWidth : full;
            _add.HorizontalAlignment = HorizontalAlignment.Right;
            var shrink = new DoubleAnimation(width, ActionHeight, duration) { EasingFunction = ease };
            shrink.Completed += (_, _) => { if (!_managing) _addLabel.Visibility = Visibility.Collapsed; };
            _add.BeginAnimation(WidthProperty, shrink);
            _addLabel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, duration));
        }
    }

    private static System.Windows.Shapes.Path StrokeIcon(Geometry geometry, double size)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = geometry, Width = size, Height = size, Stretch = Stretch.Uniform, StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        return icon;
    }

    private static Geometry Frozen(Geometry geometry) { geometry.Freeze(); return geometry; }

    private async Task DeleteProfileAsync(LocalProfileInfo profile)
    {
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
            if (_lifetime.IsCancellationRequested) return;
            _status.Text = LocalizationService.Translate("El perfil se ha eliminado.");
            _statusTimer.Stop();
            _statusTimer.Start();
        }
        catch (Exception error) { ShowError(error); }
    }

    private UIElement Avatar(LocalProfileInfo profile, double size = 50)
    {
        try
        {
            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                var path = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile);
                if (AnimatedGifDecoder.IsGif(path))
                {
                    var animated = new Ellipse { Width = size, Height = size, SnapsToDevicePixels = false, CacheMode = null };
                    AnimatedAvatar.Fill(animated, path, 256,
                        () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
                    if (animated.Fill is not null) return animated;
                }
                using var input = File.OpenRead(path);
                var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = (int)(size * 2.4); bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
                return new Ellipse { Width = size, Height = size, Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill } };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException) { }
        return Initial(profile.Name, size);
    }

    private static TextBlock Initial(string name, double size)
    {
        var initial = new TextBlock
        {
            Text = name.Trim().Length > 0 ? name.Trim()[..1].ToUpperInvariant() : "?",
            FontSize = size * .54, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        initial.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return initial;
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
        ClearStatus();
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
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("StartupProfileWindow", "StartupProfileWindow suppressed exception", diagnosticError); }
            }
            ResetSelection();
            ShowError(error);
            _busy = false;
        }
    }

    private async Task AnimateSelectionAsync(string id)
    {
        _profiles.IsEnabled = false;
        _actions.IsEnabled = false;
        _ask.IsEnabled = false;
        var cards = _cards.ToArray();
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
        var motion = _motion;
        _lifetime.Token.ThrowIfCancellationRequested();
        Button? chosen = null;
        foreach (var card in cards)
        {
            var point = card.TransformToAncestor(_body).Transform(new Point());
            var copy = ProfileCard((LocalProfileInfo)card.Tag, ReferenceEquals(card, selected), out _);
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
        _profilePanel.Visibility = Visibility.Hidden;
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
        chosen.Focusable = false;
        chosen.IsTabStop = false;
        AddLoadingContent(layer, chosen, motion);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render, _lifetime.Token);
    }

    private void ShowDirectLoadingLayer(LocalProfileInfo profile)
    {
        if (_selectionLayer is not null) _body.Children.Remove(_selectionLayer);
        _profilePanel.Visibility = Visibility.Hidden;
        _profilePanel.IsEnabled = false;
        _welcome.Visibility = Visibility.Hidden;
        _welcome.IsEnabled = false;
        _ask.Visibility = Visibility.Hidden;
        _ask.IsEnabled = false;
        _ask.IsHitTestVisible = false;
        var layer = _selectionLayer = new Grid { IsHitTestVisible = false };
        Grid.SetColumnSpan(layer, 2);
        var chosen = ProfileCard(profile, active: true, out _);
        chosen.Width = ProfileCardWidth;
        chosen.Margin = new Thickness(0);
        chosen.Focusable = false;
        chosen.IsTabStop = false;
        AddLoadingContent(layer, chosen, _motion);
        _body.Children.Add(layer);
    }

    private async Task LoadDirectAsync(LocalProfileInfo profile)
    {
        SelectedProfileId = profile.Id;
        try
        {
            if (!_reducedMotionProvided && _motion
                && string.Equals(await _store.GetPreferenceAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase))
            {
                _motion = false;
                ShowDirectLoadingLayer(profile);
            }
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render, _lifetime.Token);
            if (PrepareDestinationAsync is not null)
            {
                // the desktop that opens behind must not cover the loading screen while it is still being painted
                Topmost = true;
                await PrepareDestinationAsync(profile.Id, _lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
            }
            DialogResult = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            StartupFailure = ExceptionDispatchInfo.Capture(error);
            if (!_lifetime.IsCancellationRequested) Close();
        }
    }

    private static void AddLoadingContent(Grid layer, Button chosen, bool motion)
    {
        layer.Children.Add(new Viewbox
        {
            Child = chosen, Width = 172, Height = 50, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 170, 0, 0)
        });
        layer.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Brand/launchless-logo.png")),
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
        _profilePanel.Visibility = Visibility.Visible;
        _profiles.IsEnabled = true;
        _actions.IsEnabled = true;
        _ask.IsEnabled = true;
        _welcome.BeginAnimation(OpacityProperty, null); _ask.BeginAnimation(OpacityProperty, null);
    }

    private async void AskChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { await _store.SetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference, _ask.IsChecked == true ? "true" : "false"); }
        catch (Exception error) { ShowError(error); }
    }

    private void ClearStatus()
    {
        _statusTimer.Stop();
        _status.Text = "";
    }

    private void ShowError(Exception error)
    {
        _statusTimer.Stop();
        _status.Text = LocalizationService.Translate(error.Message);
    }
}
