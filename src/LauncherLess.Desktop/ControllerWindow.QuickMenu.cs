using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private enum QuickMenuPanel { Power, Sound }

    private readonly WindowsAudioEndpointService _systemAudio = new();
    private readonly List<Button> _quickMenuRailButtons = [];
    private Button? _quickMenuButton;
    private Button? _quickMenuPowerButton;
    private Button? _quickMenuSoundButton;
    private Button? _quickProfileAddButton;
    private Button? _quickProfileCreateButton;
    private Grid? _quickMenuOverlay;
    private Border? _quickMenuPopup;
    private Grid? _quickProfileCreationLayer;
    private TextBox? _quickProfileNameInput;
    private ComboBox? _quickAudioOutputSelector;
    private Slider? _quickAudioVolumeSlider;
    private TextBlock? _quickAudioVolumeText;
    private TextBlock? _quickAudioStatus;
    private QuickMenuPanel? _quickMenuPanel;
    private bool _quickAudioUpdating;
    private double _quickMenuRailRightMargin = 32;

    private void QuickMenu()
    {
        if (_modal?.Tag is string tag && tag == "console-quick-menu")
        {
            BackQuickMenu();
            return;
        }

        var returnFocus = _quickMenuButton ?? System.Windows.Input.Keyboard.FocusedElement;
        Dismiss();
        _returnFocus = returnFocus;
        _quickMenuPanel = null;
        _quickMenuRailButtons.Clear();

        var overlay = new Grid { Tag = "console-quick-menu", Background = Brushes.Transparent };
        var dimmer = new Border { Background = new SolidColorBrush(Color.FromArgb(168, 0, 0, 0)) };
        dimmer.MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, dimmer)) { Dismiss(); e.Handled = true; }
        };
        overlay.Children.Add(dimmer);

        var height = Math.Max(1, _root.ActualHeight);
        var anchorTop = Math.Max(24, height * .035);
        if (_quickMenuButton is { IsVisible: true } anchor)
        {
            var anchorBounds = GetConsoleFocusBounds(anchor);
            anchorTop = anchorBounds.Top;
            _quickMenuRailRightMargin = Math.Max(16, _root.ActualWidth - anchorBounds.Right);
        }
        else _quickMenuRailRightMargin = 32;
        var minimumRailHeight = 6 * 64d;
        anchorTop = Math.Clamp(anchorTop, 12, Math.Max(12, height - minimumRailHeight - 12));
        var rail = new Border
        {
            Width = 82,
            Height = Math.Max(minimumRailHeight, height - anchorTop - 20),
            Padding = new Thickness(8),
            Margin = new Thickness(0, anchorTop, _quickMenuRailRightMargin, 20),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new UniformGrid { Rows = 6, Columns = 1 }
        };
        rail.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        var railItems = (UniformGrid)rail.Child;

        AddRailButton("QuickProfile", "Perfil", () => NavigateFromQuickMenu("Perfil"));
        AddRailButton("QuickSettings", "Ajustes", () => NavigateFromQuickMenu("Ajustes"));
        AddRailButton("QuickDesktop", "Desktop", () => { Dismiss(); Close(); });
        _quickMenuPowerButton = AddRailButton("QuickPower", "Power", () => ToggleQuickMenuPanel(QuickMenuPanel.Power));
        _quickMenuSoundButton = AddRailButton("QuickSound", "Sound", () => ToggleQuickMenuPanel(QuickMenuPanel.Sound));
        AddRailButton("QuickSwitchProfile", "Switch Profile", () => _ = Safe(OpenQuickProfileSelectorAsync));

        overlay.Children.Add(rail);
        _quickMenuOverlay = overlay;
        _modal = overlay;
        _root.Children.Add(overlay);
        _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(overlay, KeyboardNavigationMode.Cycle);

        for (var index = 0; index < _quickMenuRailButtons.Count; index++)
            AnimateQuickMenuButton(_quickMenuRailButtons[index], index);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (ReferenceEquals(_modal, overlay) && _quickMenuRailButtons.Count > 0)
                _quickMenuRailButtons[0].Focus();
        }));
        ScheduleAccessibilityAppearance();

        Button AddRailButton(string resourceKey, string icon, Action action)
        {
            var label = LocalizationService.TranslateKey(resourceKey);
            var button = RawButton(label, action);
            button.Tag = "quick-menu-icon:" + resourceKey;
            button.Width = 58;
            button.Height = 58;
            button.MinHeight = 58;
            button.Margin = new Thickness(0, 3, 0, 3);
            button.Padding = new Thickness(14);
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.VerticalAlignment = VerticalAlignment.Center;
            button.SetResourceReference(FrameworkElement.StyleProperty, "DownloadSelectionButton");
            button.SetResourceReference(ForegroundProperty, "ConsoleIconBrush");
            var path = ControllerIcons.Create(icon, 28);
            path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
            button.Content = path;
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
            railItems.Children.Add(button);
            _quickMenuRailButtons.Add(button);
            return button;
        }
    }

    private void AnimateQuickMenuButton(Button button, int index)
    {
        var translation = new TranslateTransform(0, -20);
        button.RenderTransform = translation;
        if (_reducedMotion)
        {
            button.Opacity = 1;
            translation.Y = 0;
            return;
        }

        button.Opacity = 0;
        var duration = TimeSpan.FromMilliseconds(190);
        var delay = TimeSpan.FromMilliseconds(index * 58);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, 1, duration)
        {
            BeginTime = delay,
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            if (_modal?.Tag is not string modalTag || modalTag != "console-quick-menu") return;
            button.BeginAnimation(OpacityProperty, null);
            button.Opacity = 1;
        };
        button.BeginAnimation(OpacityProperty, fade);
        var rise = new DoubleAnimation(-20, 0, duration)
        {
            BeginTime = delay,
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        rise.Completed += (_, _) =>
        {
            if (_modal?.Tag is not string modalTag || modalTag != "console-quick-menu") return;
            translation.BeginAnimation(TranslateTransform.YProperty, null);
            translation.Y = 0;
        };
        translation.BeginAnimation(TranslateTransform.YProperty, rise);
    }

    private void NavigateFromQuickMenu(string screen)
    {
        Dismiss();
        Go(screen);
    }

    private void ToggleQuickMenuPanel(QuickMenuPanel panel)
    {
        if (_quickMenuPanel == panel)
        {
            CloseQuickMenuPanel();
            return;
        }
        CloseQuickMenuPanel();
        if (_quickMenuOverlay is null) return;

        var popupContent = panel == QuickMenuPanel.Power ? BuildQuickPowerPanel() : BuildQuickSoundPanel();
        var anchorIndex = panel == QuickMenuPanel.Power ? 3 : 4;
        var anchorBounds = _quickMenuRailButtons[anchorIndex].TransformToAncestor(_root)
            .TransformBounds(new Rect(_quickMenuRailButtons[anchorIndex].RenderSize));
        var popupWidth = Math.Min(390, Math.Max(280, _root.ActualWidth - 180));
        var popupHeight = Math.Min(Math.Max(300, _root.ActualHeight - 48), 460);
        var top = Math.Clamp(anchorBounds.Top + anchorBounds.Height / 2 - popupHeight / 2,
            20, Math.Max(20, _root.ActualHeight - popupHeight - 20));
        var left = Math.Max(20, _root.ActualWidth - _quickMenuRailRightMargin - 82 - 14 - popupWidth);
        var popup = new Border
        {
            Tag = "quick-menu-child",
            Width = popupWidth,
            MaxHeight = popupHeight,
            Padding = new Thickness(20, 18, 20, 18),
            Margin = new Thickness(left, top, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new ScrollViewer
            {
                Content = popupContent,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };
        popup.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        _quickMenuOverlay.Children.Add(popup);
        _quickMenuPopup = popup;
        _quickMenuPanel = panel;
        KeyboardNavigation.SetTabNavigation(popup, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(popup, KeyboardNavigationMode.Cycle);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (ReferenceEquals(_quickMenuPopup, popup)) FocusFirst(popupContent);
        }));
        ScheduleAccessibilityAppearance();
    }

    private void CloseQuickMenuPanel()
    {
        if (_quickMenuPopup is not null) _quickMenuOverlay?.Children.Remove(_quickMenuPopup);
        _quickMenuPopup = null;
        _quickMenuPanel = null;
    }

    private Panel BuildQuickPowerPanel()
    {
        var content = new StackPanel();
        content.Children.Add(QuickMenuHeading("QuickPower"));
        content.Children.Add(QuickMenuAction("QuickSleep", "Sleep", () => RunPowerAction(WindowsPowerActions.Sleep)));
        content.Children.Add(QuickMenuAction("QuickRestart", "Restart", () => RunPowerAction(WindowsPowerActions.Restart)));
        content.Children.Add(QuickMenuAction("QuickShutdown", "Shutdown", () => RunPowerAction(WindowsPowerActions.ShutDown)));
        content.Children.Add(QuickMenuAction("QuickExit", "Exit", () =>
        {
            Dismiss();
            Application.Current.Shutdown();
        }));
        return content;
    }

    private void RunPowerAction(Action action)
    {
        Dismiss();
        try { action(); }
        catch (Exception error) { Fail(error); }
    }

    private Panel BuildQuickSoundPanel()
    {
        var content = new StackPanel();
        content.Children.Add(QuickMenuHeading("QuickSound"));
        _quickAudioStatus = QuickMenuText("", 14);
        _quickAudioStatus.TextWrapping = TextWrapping.Wrap;
        _quickAudioStatus.Margin = new Thickness(0, 8, 0, 0);
        _quickAudioStatus.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");

        var volumeRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var volumeLabel = QuickMenuText(LocalizationService.TranslateKey("QuickSystemVolume"), 18);
        DockPanel.SetDock(volumeLabel, Dock.Left);
        volumeRow.Children.Add(volumeLabel);
        _quickAudioVolumeText = QuickMenuText("—", 18);
        _quickAudioVolumeText.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(_quickAudioVolumeText, Dock.Right);
        volumeRow.Children.Add(_quickAudioVolumeText);
        content.Children.Add(volumeRow);

        var currentVolume = 0d;
        try { currentVolume = _systemAudio.GetMasterVolume() * 100; }
        catch (Exception error) { SetQuickAudioStatus(error.Message); }
        _quickAudioVolumeSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = currentVolume,
            SmallChange = 2,
            LargeChange = 10,
            TickFrequency = 5,
            IsSnapToTickEnabled = false,
            Margin = new Thickness(0, 6, 0, 20),
            MinWidth = 280
        };
        UpdateQuickAudioVolumeLabel(currentVolume);
        _quickAudioVolumeSlider.ValueChanged += (_, e) =>
        {
            UpdateQuickAudioVolumeLabel(e.NewValue);
            if (_quickAudioUpdating) return;
            try { _systemAudio.SetMasterVolume((float)(e.NewValue / 100)); SetQuickAudioStatus(null); }
            catch (Exception error) { SetQuickAudioStatus(error.Message); }
        };
        content.Children.Add(_quickAudioVolumeSlider);

        content.Children.Add(QuickMenuText(LocalizationService.TranslateKey("QuickAudioOutput"), 18));
        _quickAudioOutputSelector = new ComboBox
        {
            MinHeight = 54,
            Margin = new Thickness(0, 8, 0, 0),
            DisplayMemberPath = nameof(WindowsAudioOutput.Name),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        ConsoleComponents.StyleComboBox(_quickAudioOutputSelector, modern: true);
        var outputs = Array.Empty<WindowsAudioOutput>();
        try { outputs = _systemAudio.GetOutputs().ToArray(); }
        catch (Exception error) { SetQuickAudioStatus(error.Message); }
        _quickAudioOutputSelector.ItemsSource = outputs;
        string? activeOutput = null;
        try { activeOutput = _systemAudio.GetDefaultOutputId(); }
        catch (Exception error) { SetQuickAudioStatus(error.Message); }
        _quickAudioOutputSelector.SelectedItem = outputs.FirstOrDefault(output => output.Id == activeOutput)
            ?? outputs.FirstOrDefault();
        _quickAudioOutputSelector.IsEnabled = outputs.Length > 0;
        _quickAudioOutputSelector.SelectionChanged += (_, _) =>
        {
            if (_quickAudioUpdating || _quickAudioOutputSelector.SelectedItem is not WindowsAudioOutput output) return;
            try
            {
                _systemAudio.SetDefaultOutput(output.Id);
                _quickAudioUpdating = true;
                if (_quickAudioVolumeSlider is not null)
                    _quickAudioVolumeSlider.Value = _systemAudio.GetMasterVolume() * 100;
                SetQuickAudioStatus(null);
            }
            catch (Exception error) { SetQuickAudioStatus(error.Message); }
            finally { _quickAudioUpdating = false; }
        };
        content.Children.Add(_quickAudioOutputSelector);

        content.Children.Add(_quickAudioStatus);
        return content;
    }

    private void UpdateQuickAudioVolumeLabel(double value)
    {
        if (_quickAudioVolumeText is not null) _quickAudioVolumeText.Text = $"{Math.Round(value):0}%";
    }

    private void SetQuickAudioStatus(string? message)
    {
        if (_quickAudioStatus is not null)
            _quickAudioStatus.Text = string.IsNullOrWhiteSpace(message) ? "" : LocalizationService.Translate(message);
    }

    private Button QuickMenuAction(string resourceKey, string iconName, Action action)
    {
        var label = LocalizationService.TranslateKey(resourceKey);
        var button = RawButton(label, action);
        button.Tag = "quick-menu-action:" + resourceKey;
        button.MinHeight = 60;
        button.Margin = new Thickness(0, 4, 0, 4);
        button.Padding = new Thickness(14, 8, 14, 8);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDetailButton");
        var icon = ControllerIcons.Create(iconName, 25);
        icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        var text = QuickMenuText(label, 20);
        text.Margin = new Thickness(14, 0, 0, 0);
        button.Content = ConsoleComponents.CreateRowContent(icon, text, null);
        AutomationProperties.SetName(button, label);
        return button;
    }

    private TextBlock QuickMenuHeading(string resourceKey)
    {
        var heading = QuickMenuText(LocalizationService.TranslateKey(resourceKey), 27);
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0, 0, 0, 12);
        return heading;
    }

    private TextBlock QuickMenuText(string text, double fontSize)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return label;
    }

    private async Task OpenQuickProfileSelectorAsync()
    {
        var returnFocus = _quickMenuButton;
        try
        {
            var profiles = await _store.GetLocalProfilesAsync();
            var activeId = await _store.GetActiveLocalProfileIdAsync();
            Dismiss();
            var overlay = new Grid { Tag = "console-profile-switcher", Background = Brushes.Black };
            var starryBackground = new ConsoleAmbientBackground
            {
                StyleId = "black-stars",
                ParticleDensity = 1,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            overlay.Children.Add(starryBackground);
            overlay.Unloaded += (_, _) => starryBackground.Dispose();
            starryBackground.SetPlaybackEnabled(true);
            var clickSurface = new Border { Background = Brushes.Transparent };
            clickSurface.MouseLeftButtonDown += (_, e) =>
            {
                if (ReferenceEquals(e.OriginalSource, clickSurface)) { Dismiss(); e.Handled = true; }
            };
            overlay.Children.Add(clickSurface);

            var content = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(42, 28, 42, 28)
            };
            var heading = QuickMenuText(LocalizationService.TranslateKey("QuickProfilesHeading"), 42);
            heading.FontWeight = FontWeights.SemiBold;
            heading.TextAlignment = TextAlignment.Center;
            heading.HorizontalAlignment = HorizontalAlignment.Center;
            heading.Margin = new Thickness(0, 0, 0, 26);
            content.Children.Add(heading);

            var cards = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            Button? activeCard = null;
            foreach (var profile in profiles)
            {
                var isActive = profile.Id == activeId;
                var card = CreateQuickProfileCard(profile, isActive, async () => await SelectQuickProfileAsync(profile.Id));
                cards.Children.Add(card);
                if (isActive) activeCard = card;
            }
            _quickProfileAddButton = CreateQuickAddProfileCard();
            _quickProfileAddButton.Click += (_, _) => ShowQuickProfileCreationDialog();
            cards.Children.Add(_quickProfileAddButton);

            var scroll = new ScrollViewer
            {
                Content = cards,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MaxHeight = 420
            };
            content.Children.Add(scroll);
            overlay.Children.Add(content);

            _quickMenuOverlay = null;
            _quickMenuPopup = null;
            _quickMenuPanel = null;
            _quickProfileCreationLayer = null;
            _returnFocus = returnFocus;
            _modal = overlay;
            _root.Children.Add(overlay);
            _shell.IsEnabled = false;
            KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
            KeyboardNavigation.SetDirectionalNavigation(overlay, KeyboardNavigationMode.Cycle);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (ReferenceEquals(_modal, overlay)) (activeCard ?? _quickProfileAddButton)?.Focus();
            }));
            ScheduleAccessibilityAppearance();
        }
        catch (Exception error)
        {
            Fail(error);
            if (_modal is null) QuickMenu();
        }
    }

    private Button CreateQuickProfileCard(LocalProfileInfo profile, bool active, Func<Task> select)
    {
        var button = RawButton(profile.Name, () => _ = Safe(select));
        button.Tag = "quick-profile-card:" + profile.Id;
        button.Width = 218;
        button.Height = 308;
        button.Margin = new Thickness(12, 4, 12, 4);
        button.Padding = new Thickness(16, 20, 16, 16);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.SetResourceReference(FrameworkElement.StyleProperty, "DownloadSelectionButton");
        if (active)
        {
            button.BorderBrush = TryFindResource("AccentBrush") as Brush;
            button.BorderThickness = new Thickness(2);
        }

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(CreateQuickProfileAvatar(profile, 142));
        var name = QuickMenuText(profile.Name, 24);
        name.TextAlignment = TextAlignment.Center;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.MaxWidth = 180;
        name.Margin = new Thickness(0, 18, 0, 0);
        stack.Children.Add(name);
        if (active)
        {
            var statusRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 9, 0, 0) };
            var activeDot = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
            activeDot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            statusRow.Children.Add(activeDot);
            var status = QuickMenuText(LocalizationService.TranslateKey("QuickProfileActive"), 16);
            status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            statusRow.Children.Add(status);
            stack.Children.Add(statusRow);
        }
        button.Content = stack;
        AutomationProperties.SetName(button, active
            ? $"{profile.Name}, {LocalizationService.TranslateKey("QuickProfileActive")}"
            : profile.Name);
        AnimateQuickProfileCardOnFocus(button);
        return button;
    }

    private Button CreateQuickAddProfileCard()
    {
        var button = RawButton(LocalizationService.TranslateKey("StartupProfileAdd"), static () => { });
        button.Tag = "quick-profile-add";
        button.Width = 218;
        button.Height = 308;
        button.Margin = new Thickness(12, 4, 12, 4);
        button.Padding = new Thickness(16, 20, 16, 16);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.SetResourceReference(FrameworkElement.StyleProperty, "DownloadSelectionButton");
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Border
        {
            Width = 126,
            Height = 126,
            CornerRadius = new CornerRadius(63),
            Background = new SolidColorBrush(Color.FromArgb(54, 255, 255, 255)),
            Child = ControllerIcons.Create("Add profile", 50)
        };
        ((System.Windows.Shapes.Path)circle.Child).SetResourceReference(Shape.StrokeProperty, "TextBrush");
        stack.Children.Add(circle);
        var label = QuickMenuText(LocalizationService.TranslateKey("StartupProfileAdd"), 22);
        label.TextAlignment = TextAlignment.Center;
        label.Margin = new Thickness(0, 18, 0, 0);
        stack.Children.Add(label);
        button.Content = stack;
        AutomationProperties.SetName(button, LocalizationService.TranslateKey("StartupProfileAdd"));
        AnimateQuickProfileCardOnFocus(button);
        return button;
    }

    private UIElement CreateQuickProfileAvatar(LocalProfileInfo profile, double size)
    {
        try
        {
            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                using var input = File.OpenRead(LocalProfileAvatarStorage.GetFullPath(_store.DatabasePath, profile));
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = (int)size;
                bitmap.StreamSource = input;
                bitmap.EndInit();
                bitmap.Freeze();
                return new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill }
                };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException) { }

        var initial = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(profile.Name) ? "?" : profile.Name.Trim()[..1].ToUpperInvariant(),
            FontSize = size * .43,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        initial.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var avatar = new Ellipse
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush(Color.FromArgb(82, 180, 190, 200)),
            Stroke = Brushes.White,
            StrokeThickness = 1,
            ToolTip = initial.Text
        };
        var fallback = new Grid { Width = size, Height = size };
        fallback.Children.Add(avatar);
        fallback.Children.Add(initial);
        return fallback;
    }

    private void AnimateQuickProfileCardOnFocus(Button button)
    {
        button.RenderTransformOrigin = new Point(.5, .5);
        var scale = new ScaleTransform(1, 1);
        button.RenderTransform = scale;
        button.GotKeyboardFocus += (_, _) => Animate(1.035);
        button.LostKeyboardFocus += (_, _) => Animate(1);
        void Animate(double target)
        {
            if (_reducedMotion)
            {
                scale.ScaleX = scale.ScaleY = target;
                return;
            }
            var transition = new DoubleAnimation(target, TimeSpan.FromMilliseconds(170))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, transition);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, transition.Clone());
        }
    }

    private void ShowQuickProfileCreationDialog()
    {
        if (_quickMenuOverlay is not null) return;
        var overlay = _modal as Grid;
        if (overlay is null) return;
        var layer = new Grid { Tag = "quick-profile-create" };
        var dimmer = new Border { Background = new SolidColorBrush(Color.FromArgb(152, 0, 0, 0)) };
        dimmer.MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, dimmer)) { CloseQuickProfileCreationDialog(); e.Handled = true; }
        };
        layer.Children.Add(dimmer);
        var panel = new Border
        {
            Width = Math.Min(520, Math.Max(320, _root.ActualWidth - 60)),
            Padding = new Thickness(30),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        var content = new StackPanel();
        var title = QuickMenuText(LocalizationService.TranslateKey("QuickAddProfileHeading"), 30);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 0, 18);
        content.Children.Add(title);
        content.Children.Add(QuickMenuText(LocalizationService.TranslateKey("QuickProfileName"), 18));
        _quickProfileNameInput = new TextBox { MaxLength = 32, MinHeight = 54, Margin = new Thickness(0, 8, 0, 14) };
        ConsoleComponents.StyleTextBox(_quickProfileNameInput, modern: true);
        content.Children.Add(_quickProfileNameInput);
        var status = QuickMenuText("", 16);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(0, 0, 0, 10);
        content.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = RawButton(LocalizationService.TranslateKey("QuickCancel"), CloseQuickProfileCreationDialog);
        cancel.MinHeight = 54;
        cancel.Margin = new Thickness(0, 0, 10, 0);
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDetailButton");
        actions.Children.Add(cancel);
        _quickProfileCreateButton = RawButton(LocalizationService.TranslateKey("QuickCreateProfile"), () => _ = Safe(async () =>
        {
            var name = _quickProfileNameInput?.Text.Trim() ?? "";
            if (name.Length == 0)
            {
                status.Text = LocalizationService.TranslateKey("QuickProfileNameRequired");
                _quickProfileNameInput?.Focus();
                return;
            }
            if (_quickProfileCreateButton is null) return;
            _quickProfileCreateButton.IsEnabled = false;
            try
            {
                var profile = await _store.CreateLocalProfileAsync(name);
                await _store.SwitchLocalProfileAsync(profile.Id);
                _quickProfileCreationLayer = null;
                Dismiss();
                await ReloadAfterLocalProfileSwitchAsync();
            }
            catch (Exception error)
            {
                status.Text = LocalizationService.Translate(error.Message);
                _quickProfileCreateButton.IsEnabled = true;
            }
        }));
        _quickProfileCreateButton.MinHeight = 54;
        _quickProfileCreateButton.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDetailButton");
        actions.Children.Add(_quickProfileCreateButton);
        content.Children.Add(actions);
        panel.Child = content;
        layer.Children.Add(panel);
        overlay.Children.Add(layer);
        _quickProfileCreationLayer = layer;
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => _quickProfileNameInput?.Focus()));
    }

    private void CloseQuickProfileCreationDialog()
    {
        if (_quickProfileCreationLayer is null) return;
        (_modal as Grid)?.Children.Remove(_quickProfileCreationLayer);
        _quickProfileCreationLayer = null;
        _quickProfileNameInput = null;
        _quickProfileCreateButton = null;
        _quickProfileAddButton?.Focus();
    }

    private async Task SelectQuickProfileAsync(string profileId)
    {
        var activeId = await _store.GetActiveLocalProfileIdAsync();
        if (string.Equals(activeId, profileId, StringComparison.Ordinal))
        {
            Dismiss();
            return;
        }
        await _store.SwitchLocalProfileAsync(profileId);
        Dismiss();
        await ReloadAfterLocalProfileSwitchAsync();
    }

    private void BackQuickMenu()
    {
        if (_quickProfileCreationLayer is not null)
        {
            CloseQuickProfileCreationDialog();
            return;
        }
        if (_modal?.Tag is string tag && tag == "console-profile-switcher")
        {
            Dismiss();
            return;
        }
        if (_modal?.Tag is string quickTag && quickTag == "console-quick-menu")
        {
            if (_quickMenuPanel is not null)
            {
                var focus = _quickMenuPanel == QuickMenuPanel.Power ? _quickMenuPowerButton : _quickMenuSoundButton;
                CloseQuickMenuPanel();
                focus?.Focus();
            }
            else Dismiss();
        }
    }

    private bool HandleQuickMenuDirectionalInput(ControllerAction action, FrameworkElement? focused)
    {
        if (_modal?.Tag is not string tag || tag != "console-quick-menu") return false;
        if (action is ControllerAction.Up or ControllerAction.Down)
        {
            var items = _quickMenuPanel is null
                ? _quickMenuRailButtons.Cast<Control>().ToList()
                : _quickMenuPopup is null
                    ? new List<Control>()
                    : Descendants(_quickMenuPopup).OfType<Control>()
                        .Where(control => control.Focusable && control.IsEnabled && control.IsVisible
                            && control is ButtonBase or ComboBox or TextBoxBase or Slider)
                        .ToList();
            if (items.Count == 0) return true;
            var index = items.FindIndex(item => ReferenceEquals(item, focused));
            items[(index + (action == ControllerAction.Down ? 1 : items.Count - 1)) % items.Count].Focus();
            return true;
        }
        if (action == ControllerAction.Right && _quickMenuPanel is null)
        {
            if (ReferenceEquals(focused, _quickMenuPowerButton)) { ToggleQuickMenuPanel(QuickMenuPanel.Power); return true; }
            if (ReferenceEquals(focused, _quickMenuSoundButton)) { ToggleQuickMenuPanel(QuickMenuPanel.Sound); return true; }
        }
        if (action == ControllerAction.Left && _quickMenuPanel is not null && focused is ButtonBase)
        {
            BackQuickMenu();
            return true;
        }
        return false;
    }

}
