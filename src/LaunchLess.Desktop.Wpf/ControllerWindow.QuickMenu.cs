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
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private enum QuickMenuPanel { Power, Sound, Music, Device }

    private readonly WindowsAudioEndpointService _systemAudio = new();
    private readonly List<Button> _quickMenuRailButtons = [];
    private Button? _quickMenuButton;
    private Button? _quickMenuPowerButton;
    private Button? _quickMenuSoundButton;
    private Button? _quickMenuMusicButton;
    private Button? _quickMenuDeviceButton;
    private Button? _quickProfileAddButton;
    private Button? _quickProfileCreateButton;
    private Grid? _quickMenuOverlay;
    private Border? _quickMenuPopup;
    private Grid? _quickProfileCreationLayer;
    private TextBox? _quickProfileNameInput;
    private ComboBox? _quickAudioOutputSelector;
    private Slider? _quickAudioVolumeSlider;
    private Border? _quickAudioVolumeFrame;
    private TextBlock? _quickAudioVolumeText;
    private TextBlock? _quickAudioStatus;
    private QuickMenuPanel? _quickMenuPanel;
    private bool _quickAudioUpdating;
    private bool _quickAudioVolumeEditing;

    private void QuickMenu()
    {
        if (_consoleProfileEntryRequired || _consoleProfileSigningIn) return;
        if (_modal?.Tag is string tag && tag == "console-quick-menu")
        {
            BackQuickMenu();
            return;
        }

        PlayConsoleSound(Services.Media.UiSound.OpenPanel);
        var returnFocus = _quickMenuButton ?? System.Windows.Input.Keyboard.FocusedElement;
        DismissAllModals();
        _returnFocus = returnFocus;
        _quickMenuPanel = null;
        _quickMenuRailButtons.Clear();

        var overlay = new Grid { Tag = "console-quick-menu", Background = Brushes.Transparent };
        var vignette = new RadialGradientBrush
        {
            Center = new Point(.5, .48),
            GradientOrigin = new Point(.5, .48),
            RadiusX = .72,
            RadiusY = .78,
            SpreadMethod = GradientSpreadMethod.Pad,
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(48, 0, 0, 0), 0),
                new(Color.FromArgb(92, 0, 0, 0), .48),
                new(Color.FromArgb(160, 0, 0, 0), .78),
                new(Color.FromArgb(220, 0, 0, 0), 1)
            }
        };
        overlay.Children.Add(new Border { Background = vignette, IsHitTestVisible = false });
        var clickSurface = new Border { Background = Brushes.Transparent };
        clickSurface.MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, clickSurface) && !_consoleProfileEntryRequired) { Dismiss(); e.Handled = true; }
        };
        overlay.Children.Add(clickSurface);

        var menuButtonBounds = _quickMenuButton is { IsVisible: true } menuButton
            ? menuButton.TransformToAncestor(_root).TransformBounds(new Rect(menuButton.RenderSize))
            : new Rect(_root.ActualWidth - 52, 24, 32, 32);
        var railTop = Math.Clamp(menuButtonBounds.Bottom + 14, 18, Math.Max(18, _root.ActualHeight - 120));
        var railBottom = 18d;
        var railWidth = Math.Clamp(_root.ActualWidth / 14, 96, 128);
        var railRight = Math.Max(18, _root.ActualWidth - menuButtonBounds.Left - menuButtonBounds.Width / 2 - railWidth / 2);
        var gameRunning = _vm.GameLauncher.ActiveGameLaunch is { Process.WindowHandle: not 0 };
        var railHeight = Math.Max(1, _root.ActualHeight - railTop - railBottom);
        var itemHeight = railHeight / (gameRunning ? 13 : 11);
        var rail = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = railWidth,
            Height = railHeight,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, railTop, railRight, railBottom)
        };

        // while a game runs: back to it, or close it (both were in Console's menu before the sidebar redesign)
        if (gameRunning)
        {
            var active = _vm.GameLauncher.ActiveGameLaunch;
            AddRailButton(active is not null && _vm.GameLauncher.IsQuickResumePaused(active.LaunchId)
                ? "QuickResumeAction" : "GameLaunchReturnToGame", "Jugar", ReturnToGame);
            AddRailButton("GameLaunchCloseGame", "Cross", () => _ = Safe(CloseActiveGameAsync));
        }
        AddRailButton("QuickProfile", "Perfil", () => NavigateFromQuickMenu("Perfil"));
        AddRailButton("ConsoleEditProfile", "Editar", () => _ = Safe(EditActiveProfileFromQuickMenuAsync));
        AddRailButton("QuickChangeTheme", "Palette", () => _ = Safe(OpenQuickChangeThemeAsync));
        AddRailButton("QuickSwitchProfile", "Switch Profile", () => _ = Safe(() => OpenQuickProfileSelectorAsync()));
        AddRailButton("QuickConnections", "Conexiones", () => NavigateFromQuickMenu(ConnectionsScreen));
        AddRailButton("QuickSettings", "Ajustes", () => NavigateFromQuickMenu("Ajustes"));
        _quickMenuDeviceButton = AddRailButton("QuickDevice", "Speedtest", () => ToggleQuickMenuPanel(QuickMenuPanel.Device));
        _quickMenuSoundButton = AddRailButton("QuickSound", "Sound", () => ToggleQuickMenuPanel(QuickMenuPanel.Sound));
        _quickMenuMusicButton = AddRailButton("QuickMusic", "Music", () => ToggleQuickMenuPanel(QuickMenuPanel.Music));
        AddRailButton("QuickDesktop", "Desktop", () => { Dismiss(); Close(); });
        _quickMenuPowerButton = AddRailButton("QuickPower", "Power", () => ToggleQuickMenuPanel(QuickMenuPanel.Power));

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
            var itemWidth = railWidth;
            var ringSize = Math.Clamp(itemHeight - 24, 40, 66);
            button.Width = itemWidth;
            button.Height = itemHeight;
            button.MinHeight = 0;
            button.Margin = new Thickness(0);
            button.Padding = new Thickness(0);
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.VerticalAlignment = VerticalAlignment.Center;
            button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleQuickMenuButton");
            button.SetResourceReference(ForegroundProperty, "ConsoleIconBrush");
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
            button.FocusVisualStyle = null;
            UIElement iconContent;
            if (resourceKey == "QuickProfile")
            {
                var avatar = new Grid { Width = 32, Height = 32 };
                ProfileAvatarIcon.SetImage(avatar, null);
                _ = ProfileAvatarIcon.RefreshAsync(avatar, _store, () => !_reducedMotion && !SystemParameters.HighContrast);
                iconContent = avatar;
            }
            else
            {
                var path = ControllerIcons.Create(icon, 28);
                path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
                iconContent = path;
            }
            var ring = new Border
            {
                Width = ringSize,
                Height = ringSize,
                CornerRadius = new CornerRadius(ringSize / 2),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = iconContent,
                RenderTransformOrigin = new Point(.5, .5),
                RenderTransform = new ScaleTransform(1, 1)
            };
            var caption = new TextBlock
            {
                Text = label,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = itemWidth,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Height = Math.Max(18, itemHeight - ringSize - 6),
                Margin = new Thickness(0, 2, 0, 0),
                Visibility = Visibility.Hidden,
                Opacity = 0
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var item = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
            item.Children.Add(ring);
            item.Children.Add(caption);
            button.Content = item;
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
            button.GotKeyboardFocus += (_, _) => SetQuickMenuSelection(button, ring, caption, selected: true);
            button.LostKeyboardFocus += (_, _) => SetQuickMenuSelection(button, ring, caption,
                selected: IsQuickMenuPanelOpenFor(button));
            rail.Children.Add(button);
            _quickMenuRailButtons.Add(button);
            return button;
        }
    }

    private void AnimateQuickMenuButton(Button button, int index)
    {
        var translation = new TranslateTransform(0, -12);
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
        var easing = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut };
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
        var rise = new DoubleAnimation(-12, 0, duration)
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

    private void SetQuickMenuSelection(Button button, Border ring, TextBlock caption, bool selected)
    {
        var scale = (ScaleTransform)ring.RenderTransform;
        if (selected)
        {
            ring.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
            ring.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
            caption.Visibility = Visibility.Visible;
            caption.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(130))
            { EasingFunction = new ExponentialEase { Exponent = 4, EasingMode = EasingMode.EaseOut } });
            AnimateScale(1.12);
            return;
        }

        ring.BorderBrush = Brushes.Transparent;
        ring.Background = Brushes.Transparent;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(110))
        { EasingFunction = new ExponentialEase { Exponent = 4, EasingMode = EasingMode.EaseOut } };
        fade.Completed += (_, _) =>
        {
            if (!button.IsKeyboardFocused) caption.Visibility = Visibility.Hidden;
        };
        caption.BeginAnimation(OpacityProperty, fade);
        AnimateScale(1);

        void AnimateScale(double target)
        {
            if (_reducedMotion)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = scale.ScaleY = target;
                return;
            }
            var transition = new DoubleAnimation(target, TimeSpan.FromMilliseconds(160))
            { EasingFunction = new ExponentialEase { Exponent = 4, EasingMode = EasingMode.EaseOut } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, transition);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, transition.Clone());
        }
    }

    private bool IsQuickMenuPanelOpenFor(Button button) =>
        _quickMenuPanel == QuickMenuPanel.Power && ReferenceEquals(button, _quickMenuPowerButton)
        || _quickMenuPanel == QuickMenuPanel.Sound && ReferenceEquals(button, _quickMenuSoundButton)
        || _quickMenuPanel == QuickMenuPanel.Music && ReferenceEquals(button, _quickMenuMusicButton)
        || _quickMenuPanel == QuickMenuPanel.Device && ReferenceEquals(button, _quickMenuDeviceButton);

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

        FrameworkElement popupContent = panel switch
        {
            QuickMenuPanel.Power => BuildQuickPowerPanel(),
            QuickMenuPanel.Sound => BuildQuickSoundPanel(),
            QuickMenuPanel.Device => BuildQuickDevicePanel(),
            _ => BuildQuickMusicPanel()
        };
        var anchor = (panel switch
        {
            QuickMenuPanel.Power => _quickMenuPowerButton,
            QuickMenuPanel.Sound => _quickMenuSoundButton,
            QuickMenuPanel.Device => _quickMenuDeviceButton,
            _ => _quickMenuMusicButton
        }) ?? _quickMenuRailButtons.LastOrDefault();
        if (anchor is null) return;
        var anchorBounds = anchor.TransformToAncestor(_root)
            .TransformBounds(new Rect(anchor.RenderSize));
        var popupWidth = panel == QuickMenuPanel.Music
            ? Math.Min(470, Math.Max(340, _root.ActualWidth - 180))
            : Math.Min(390, Math.Max(280, _root.ActualWidth - 48));
        var popupHeight = panel == QuickMenuPanel.Music
            ? Math.Min(Math.Max(380, _root.ActualHeight - 64), 540)
            : Math.Min(Math.Max(300, _root.ActualHeight - 48), 460);
        var top = Math.Clamp(anchorBounds.Top + anchorBounds.Height / 2 - popupHeight / 2,
            20, Math.Max(20, _root.ActualHeight - popupHeight - 20));
        var left = Math.Clamp(anchorBounds.Left - popupWidth - 14,
            20, Math.Max(20, _root.ActualWidth - popupWidth - 20));
        UIElement popupChild = panel == QuickMenuPanel.Music
            ? popupContent
            : new ScrollViewer
            {
                Content = popupContent,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
        var popup = new Border
        {
            Tag = "quick-menu-child",
            Width = popupWidth,
            MaxHeight = popupHeight,
            Padding = new Thickness(20, 18, 20, 18),
            Margin = new Thickness(left, top, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = popupChild
        };
        popup.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        _quickMenuOverlay.Children.Add(popup);
        _quickMenuPopup = popup;
        _quickMenuPanel = panel;
        KeyboardNavigation.SetTabNavigation(popup, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(popup, KeyboardNavigationMode.Cycle);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!ReferenceEquals(_quickMenuPopup, popup)) return;
            if (panel == QuickMenuPanel.Music && _quickMusicPlayPauseButton is { IsEnabled: true } playPause)
                playPause.Focus();
            else
                FocusFirst(popupContent);
        }));
        ScheduleAccessibilityAppearance();
    }

    private void CloseQuickMenuPanel()
    {
        SetQuickAudioVolumeEditing(false);
        DisposeQuickMusicPanel();
        if (_quickMenuPopup is not null) _quickMenuOverlay?.Children.Remove(_quickMenuPopup);
        _quickMenuPopup = null;
        _quickMenuPanel = null;
    }

    private Panel BuildQuickDevicePanel()
    {
        var content = new StackPanel();
        content.Children.Add(QuickMenuHeading("QuickDevice"));

        // Brightness controls (laptops / Windows handhelds)
        var brightness = WindowsDeviceQuickControls.ReadBrightness();
        if (brightness.IsSupported)
        {
            var currentBrightness = brightness.Percent;
            var brightLabel = QuickMenuText($"{LocalizationService.TranslateKey("QuickDeviceBrightness")}: {currentBrightness}%", 17);
            brightLabel.Margin = new Thickness(0, 4, 0, 6);
            content.Children.Add(brightLabel);

            var brightRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
            var downBtn = RawButton("− 10%", () =>
            {
                currentBrightness = Math.Clamp(currentBrightness - 10, 5, 100);
                if (WindowsDeviceQuickControls.TrySetBrightness(currentBrightness))
                    brightLabel.Text = $"{LocalizationService.TranslateKey("QuickDeviceBrightness")}: {currentBrightness}%";
            });
            downBtn.MinHeight = 46; downBtn.MinWidth = 110; downBtn.Margin = new Thickness(0, 0, 10, 0);
            var upBtn = RawButton("+ 10%", () =>
            {
                currentBrightness = Math.Clamp(currentBrightness + 10, 5, 100);
                if (WindowsDeviceQuickControls.TrySetBrightness(currentBrightness))
                    brightLabel.Text = $"{LocalizationService.TranslateKey("QuickDeviceBrightness")}: {currentBrightness}%";
            });
            upBtn.MinHeight = 46; upBtn.MinWidth = 110; upBtn.Margin = new Thickness(0);
            brightRow.Children.Add(downBtn);
            brightRow.Children.Add(upBtn);
            content.Children.Add(brightRow);
        }

        // Windows Power Plan selector
        var activePlan = WindowsDeviceQuickControls.GetActivePowerPlan();
        var planStatus = QuickMenuText($"{LocalizationService.TranslateKey("QuickDevicePowerPlan")}: {WindowsDeviceQuickControls.PowerPlanLabel(activePlan)}", 17);
        planStatus.Margin = new Thickness(0, 4, 0, 8);
        content.Children.Add(planStatus);

        void AddPlanBtn(string key, WindowsPowerPlanKind plan)
        {
            var btn = RawButton(LocalizationService.TranslateKey(key), () =>
            {
                if (WindowsDeviceQuickControls.TrySetPowerPlan(plan))
                    planStatus.Text = $"{LocalizationService.TranslateKey("QuickDevicePowerPlan")}: {WindowsDeviceQuickControls.PowerPlanLabel(plan)}";
            });
            btn.MinHeight = 46;
            btn.Margin = new Thickness(0, 0, 0, 8);
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            content.Children.Add(btn);
        }
        AddPlanBtn("PowerPlanSaver", WindowsPowerPlanKind.PowerSaver);
        AddPlanBtn("PowerPlanBalanced", WindowsPowerPlanKind.Balanced);
        AddPlanBtn("PowerPlanHighPerformance", WindowsPowerPlanKind.HighPerformance);

        // Toggle Performance HUD right from Console Quick Menu
        if (ConnectionCallbacks is { } cb)
        {
            var hud = cb.GetHudSettings();
            Button? hudBtn = null;
            hudBtn = RawAsyncButton(FormatHudToggleLabel(hud.Enabled), async () =>
            {
                var updated = cb.GetHudSettings() with { Enabled = !cb.GetHudSettings().Enabled };
                await cb.SaveHudSettingsAsync(updated);
                if (hudBtn is not null) hudBtn.Content = FormatHudToggleLabel(updated.Enabled);
            });
            hudBtn.MinHeight = 48;
            hudBtn.Margin = new Thickness(0, 8, 0, 0);
            hudBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            content.Children.Add(hudBtn);
        }

        return content;

        static string FormatHudToggleLabel(bool enabled) =>
            $"{LocalizationService.TranslateKey("PerformanceHudSectionTitle")}: {LocalizationService.TranslateKey(enabled ? "QuickToggleOn" : "QuickToggleOff")}";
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
            IsMoveToPointEnabled = true,
            MinWidth = 280
        };
        _quickAudioVolumeSlider.SetResourceReference(FrameworkElement.StyleProperty, "AudioVolumeSlider");
        AutomationProperties.SetName(_quickAudioVolumeSlider, LocalizationService.TranslateKey("QuickSystemVolume"));
        UpdateQuickAudioVolumeLabel(currentVolume);
        _quickAudioVolumeSlider.ValueChanged += (_, e) =>
        {
            UpdateQuickAudioVolumeLabel(e.NewValue);
            if (_quickAudioUpdating) return;
            try { _systemAudio.SetMasterVolume((float)(e.NewValue / 100)); SetQuickAudioStatus(null); }
            catch (Exception error) { SetQuickAudioStatus(error.Message); }
        };
        _quickAudioVolumeSlider.LostKeyboardFocus += (_, _) => SetQuickAudioVolumeEditing(false);
        _quickAudioVolumeFrame = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 6, 0, 20), Child = _quickAudioVolumeSlider
        };
        content.Children.Add(_quickAudioVolumeFrame);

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
        _quickAudioOutputSelector.SelectedItem = outputs.FirstOrDefault(output => output.Id == activeOutput);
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

    private async Task EditActiveProfileFromQuickMenuAsync()
    {
        var profile = await _store.GetActiveLocalProfileAsync();
        await OpenQuickProfileSelectorAsync();
        if (!_closed && _modal?.Tag is string tag && tag == "console-profile-switcher")
            ShowQuickProfileCreationDialog(profile);
    }

    private async Task OpenQuickChangeThemeAsync()
    {
        var profile = await _store.GetActiveLocalProfileAsync();
        if (_closed) return;
        DismissAllModals();

        var overlay = new Grid { Tag = "quick-theme-changer", Background = Brushes.Transparent };
        overlay.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        var stars = new ConsoleAmbientBackground { StyleId = "black-stars", ParticleDensity = 1, IsHitTestVisible = false };
        overlay.Children.Add(stars);
        overlay.Unloaded += (_, _) => stars.Dispose();
        stars.SetPlaybackEnabled(_accessibilitySettings.AnimateBackground && MotionEnabled && !IsLightConsoleTheme);

        var panel = new Border
        {
            Padding = new Thickness(44, 28, 44, 28),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent
        };
        overlay.Children.Add(panel);

        _quickMenuOverlay = null;
        _quickMenuPopup = null;
        _quickMenuPanel = null;
        _quickProfileCreationLayer = overlay;
        _modal = overlay;
        _root.Children.Add(overlay);
        _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(overlay, KeyboardNavigationMode.Cycle);

        await ShowProfileLookStepAsync(panel, firstStep: null, returnFocus: null, editing: profile, showProgressDots: false,
            save: async (initial, look) =>
            {
                await SaveProfileLookAsync(profile.Id, initial, look, newProfile: false);
                _profileLookBack = null;
                _quickProfileCreationLayer = null;
                PlayConsoleSound(Services.Media.UiSound.Success);
                Dismiss();
            },
            onCancelDirect: () =>
            {
                _profileLookBack = null;
                _quickProfileCreationLayer = null;
                Dismiss();
            });
    }

    private async Task OpenQuickProfileSelectorAsync(CancellationToken cancellationToken = default)
    {
        var returnFocus = _quickMenuButton;
        try
        {
            var profiles = await Task.Run(() => _store.GetLocalProfilesAsync(), cancellationToken).WaitAsync(cancellationToken);
            var activeId = await Task.Run(() => _store.GetActiveLocalProfileIdAsync(), cancellationToken).WaitAsync(cancellationToken);
            if (cancellationToken.CanBeCanceled)
                await Task.WhenAll(profiles.Where(profile => LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
                    .Select(profile => PreparedImageCache.PreloadAsync(LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile), 256, cancellationToken))).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_closed) return;
            CancelSteamTrailerPreview(stopAnyTrailer: true);
            _consoleSelectedProfile = profiles.FirstOrDefault(profile => profile.Id == activeId);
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
            var profileBackground = new Image { Stretch = Stretch.UniformToFill, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            overlay.Children.Add(profileBackground);
            var backgroundGeneration = 0;
            async Task ShowProfileBackgroundAsync(LocalProfileInfo profile)
            {
                var generation = ++backgroundGeneration;
                var style = await _store.GetLocalProfilePreferenceAsync(profile.Id, ConsoleAmbientBackground.PreferenceKey);
                var mode = await _store.GetLocalProfilePreferenceAsync(profile.Id, "controller.background.mode");
                var path = await _store.GetLocalProfilePreferenceAsync(profile.Id, "controller.background.localImage");
                var image = mode == "local" ? await LoadConsoleBackgroundImageAsync(path) : null;
                // the backgrounds drawn from a colour theme take the profile's own palette
                var (surface, accent) = (await ReadProfileLookAsync(profile)).Palettes;
                if (_closed || generation != backgroundGeneration || !ReferenceEquals(_modal, overlay)) return;
                AppearancePaletteService.Apply(starryBackground.Resources, false, surface, accent);
                starryBackground.RefreshTheme();
                starryBackground.StyleId = ConsoleAmbientBackground.NormalizeStyle(style);
                profileBackground.Source = image;
                profileBackground.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
                starryBackground.Visibility = image is null && mode != "solid" ? Visibility.Visible : Visibility.Collapsed;
            }
            overlay.Unloaded += (_, _) => starryBackground.Dispose();
            starryBackground.SetPlaybackEnabled(MotionEnabled && _accessibilitySettings.AnimateBackground);
            var clickSurface = new Border { Background = Brushes.Transparent };
            clickSurface.MouseLeftButtonDown += (_, e) =>
            {
                if (ReferenceEquals(e.OriginalSource, clickSurface) && !_consoleProfileEntryRequired) { Dismiss(); e.Handled = true; }
            };
            overlay.Children.Add(clickSurface);

            var content = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(42, 28, 42, 28)
            };
            var heading = QuickMenuText(LocalizationService.TranslateKey("QuickProfilesHeading"), 42);
            heading.Tag = "console-profile-heading";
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
                card.GotKeyboardFocus += (_, _) => { _consoleSelectedProfile = profile; _ = Safe(() => ShowProfileBackgroundAsync(profile)); };
                cards.Children.Add(card);
                if (isActive) activeCard = card;
                if (cancellationToken.CanBeCanceled && cards.Children.Count % 4 == 0)
                {
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, cancellationToken);
                    if (_closed) return;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            _quickProfileAddButton = CreateQuickAddProfileCard();
            _quickProfileAddButton.Click += (_, _) => ShowQuickProfileCreationDialog();
            cards.Children.Add(_quickProfileAddButton);

            var scroll = new ScrollViewer
            {
                Content = new Border { Padding = new Thickness(10), Child = cards },
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MaxHeight = 420
            };
            content.Children.Add(scroll);
            overlay.Children.Add(content);
            AddConsoleProfileActions(overlay);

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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            if (cancellationToken.CanBeCanceled) throw;
            Fail(error);
            if (_modal is null) QuickMenu();
        }
    }

    private Button CreateQuickProfileCard(LocalProfileInfo profile, bool active, Func<Task> select)
    {
        var button = RawButton(profile.Name, () => _ = Safe(select));
        button.Tag = "quick-profile-card:" + profile.Id;
        button.Width = 190;
        button.Height = 270;
        button.Margin = new Thickness(12, 4, 12, 4);
        button.Padding = new Thickness(16, 20, 16, 16);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Top;
        button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleQuickMenuButton");
        button.Background = Brushes.Transparent;
        button.BorderThickness = new Thickness(0);

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var avatar = (FrameworkElement)CreateQuickProfileAvatar(profile, 142);
        avatar.Tag = "console-profile-avatar";
        var avatarHost = new Grid { Width = 142, Height = 142, ClipToBounds = false };
        avatarHost.Children.Add(avatar);
        _ = Safe(async () =>
        {
            var framePath = await SteamAvatarSyncService.GetAvatarFramePathAsync(_store, profile.Id);
            if (_closed || string.IsNullOrWhiteSpace(framePath)) return;
            if (ProfileAvatarFrame.DecodeFrame(framePath, 220) is not { } frameBmp) return;
            var frameSize = 142 * 1.22;
            var overlay = new Image
            {
                Source = frameBmp, Width = frameSize, Height = frameSize, Stretch = Stretch.Uniform,
                IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness((142 - frameSize) / 2)
            };
            avatarHost.Children.Add(overlay);
        });
        stack.Children.Add(avatarHost);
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
        return button;
    }

    private Button CreateQuickAddProfileCard()
    {
        var button = RawButton(LocalizationService.TranslateKey("StartupProfileAdd"), static () => { });
        button.Tag = "quick-profile-add";
        button.Width = 190;
        button.Height = 270;
        button.Margin = new Thickness(12, 4, 12, 4);
        button.Padding = new Thickness(16, 20, 16, 16);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Top;
        button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleQuickMenuButton");
        button.Background = Brushes.Transparent;
        button.BorderThickness = new Thickness(0);
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Border
        {
            Tag = "console-profile-avatar",
            Width = 142,
            Height = 142,
            CornerRadius = new CornerRadius(71),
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
        return button;
    }

    private UIElement CreateQuickProfileAvatar(LocalProfileInfo profile, double size)
    {
        try
        {
            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                var path = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile);
                if (AnimatedGifDecoder.IsGif(path))
                {
                    var animated = new Ellipse { Width = size, Height = size, SnapsToDevicePixels = false, CacheMode = null };
                    AnimatedAvatar.Fill(animated, path, 256, () => !_reducedMotion && !SystemParameters.HighContrast);
                    if (animated.Fill is not null) return animated;
                }
                var bitmap = PreparedImageCache.Get(path, 256);
                if (bitmap is null)
                {
                    if (_loadingScreen is not null) throw new FileNotFoundException();
                    using var input = File.OpenRead(path);
                    bitmap = new BitmapImage(); bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = 256;
                    bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
                    PreparedImageCache.Remember(path, 256, bitmap);
                }
                var picture = new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill },
                    SnapsToDevicePixels = true
                };
                if (IsPixelArtProfileAvatar(bitmap))
                    RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.NearestNeighbor);
                return picture;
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

    private static bool IsPixelArtProfileAvatar(BitmapSource source)
    {
        if (source.PixelWidth < 64 || source.PixelHeight < 64) return false;
        var pixels = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = pixels.PixelWidth * 4;
        var bytes = new byte[stride * pixels.PixelHeight];
        pixels.CopyPixels(bytes, stride, 0);
        var equal = 0; var samples = 0;
        for (var y = 8; y < pixels.PixelHeight - 8; y += 8)
        for (var x = 8; x < pixels.PixelWidth - 9; x += 4)
        {
            var offset = y * stride + x * 4;
            if (bytes[offset] == bytes[offset + 4] && bytes[offset + 1] == bytes[offset + 5]
                && bytes[offset + 2] == bytes[offset + 6] && bytes[offset + 3] == bytes[offset + 7]) equal++;
            samples++;
        }
        return samples > 0 && equal >= samples * .92;
    }

    private void ShowQuickProfileCreationDialog(LocalProfileInfo? editing = null)
    {
        if (_quickMenuOverlay is not null) return;
        var overlay = _modal as Grid;
        if (overlay is null) return;
        var layer = new Grid { Tag = "quick-profile-create", Background = Brushes.Black };
        var stars = new ConsoleAmbientBackground { StyleId = "black-stars", ParticleDensity = 1, IsHitTestVisible = false };
        layer.Children.Add(stars);
        layer.Unloaded += (_, _) => stars.Dispose();
        stars.SetPlaybackEnabled(_accessibilitySettings.AnimateBackground && MotionEnabled);
        var dimmer = new Border { Background = Brushes.Transparent };
        dimmer.MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, dimmer)) { CloseQuickProfileCreationDialog(); e.Handled = true; }
        };
        layer.Children.Add(dimmer);
        var panel = new Border
        {
            Padding = new Thickness(44, 28, 44, 28),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        panel.Background = Brushes.Transparent;
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var content = new StackPanel { Margin = new Thickness(0, 0, 24, 0), VerticalAlignment = VerticalAlignment.Center };
        var right = new StackPanel { Margin = new Thickness(24, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(right, 1);
        layout.Children.Add(content);
        layout.Children.Add(right);
        var title = QuickMenuText(LocalizationService.TranslateKey(editing is null ? "QuickAddProfileHeading" : "ConsoleEditProfileHeading"), 30);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 0, 8);
        content.Children.Add(title);
        var progressDots = BuildProfileWizardProgressDots(activeStep: 0, totalSteps: 2);
        progressDots.Margin = new Thickness(0, 0, 0, 14);
        content.Children.Add(progressDots);
        content.Children.Add(QuickMenuText(LocalizationService.TranslateKey("QuickProfileName"), 18));
        _quickProfileNameInput = new TextBox { MaxLength = 32, MinHeight = 54, Margin = new Thickness(0, 8, 0, 14) };
        ConsoleComponents.StyleTextBox(_quickProfileNameInput, modern: true);
        _quickProfileNameInput.Text = editing?.Name ?? "";
        content.Children.Add(_quickProfileNameInput);
        AddProfileNameKeyboard(content, _quickProfileNameInput);
        var avatarSelection = AddConsoleAvatarPicker(right, editing);
        // the avatar list grows until the right column is as tall as the name and keyboard column
        if (right.Children.OfType<ScrollViewer>().FirstOrDefault() is { } avatarList)
            content.SizeChanged += (_, _) =>
            {
                var around = right.ActualHeight - avatarList.ActualHeight;
                if (content.ActualHeight > 0 && around >= 0) avatarList.Height = Math.Max(220, content.ActualHeight - around);
            };
        var status = QuickMenuText("", 16);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(0, 0, 0, 10);
        content.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 20, 0, 8) };
        var cancel = RawButton(LocalizationService.TranslateKey("QuickCancel"), CloseQuickProfileCreationDialog);
        cancel.MinHeight = 60; cancel.Height = 60; cancel.MinWidth = 180;
        cancel.Margin = new Thickness(0);
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleProfileActionButton");
        actions.Children.Add(cancel);
        // Next: the look of the profile (background, palette and a preview of Home); the profile is saved from there
        Button? next = null;
        next = RawButton(LocalizationService.TranslateKey("ProfileLookNext"), () => _ = Safe(async () =>
        {
            var name = _quickProfileNameInput?.Text.Trim() ?? "";
            if (name.Length == 0)
            {
                status.Text = LocalizationService.TranslateKey("QuickProfileNameRequired");
                _quickProfileNameInput?.Focus();
                return;
            }
            if (next is null || _profileLookBack is not null) return;
            status.Text = "";
            next.IsEnabled = false;
            try
            {
                await ShowProfileLookStepAsync(panel, layout, next, editing, showProgressDots: true, save: async (initial, look) =>
                {
                    var profile = editing ?? await _store.CreateLocalProfileAsync(name);
                    try
                    {
                        await SaveConsoleProfileIdentityAsync(profile, name, avatarSelection());
                        await SaveProfileLookAsync(profile.Id, initial, look, newProfile: editing is null);
                    }
                    catch
                    {
                        if (editing is null) await _store.DeleteLocalProfileAsync(profile.Id);
                        throw;
                    }
                    _profileLookBack = null;
                    _consoleProfileReloadRequired = true;
                    _quickProfileCreationLayer = null;
                    PlayConsoleSound(Services.Media.UiSound.Success);
                    await OpenQuickProfileSelectorAsync();
                });
            }
            finally { next.IsEnabled = true; }
        }));
        _quickProfileCreateButton = next;
        _quickProfileCreateButton.MinHeight = 60; _quickProfileCreateButton.Height = 60; _quickProfileCreateButton.MinWidth = 180;
        _quickProfileCreateButton.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleProfileActionButton");
        // the same line as Cancel (the console buttons carry a bottom margin of their own)
        _quickProfileCreateButton.Margin = new Thickness(10, 0, 0, 0);
        actions.Children.Add(_quickProfileCreateButton);
        Grid.SetRow(actions, 1);
        Grid.SetColumnSpan(actions, 2);
        layout.Children.Add(actions);
        panel.Child = layout;
        layer.Children.Add(panel);
        foreach (UIElement sibling in overlay.Children) sibling.IsEnabled = false;
        overlay.Children.Add(layer);
        _quickProfileCreationLayer = layer;
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var firstKey = Descendants(layer).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "console-profile-name-key"));
            if (firstKey is not null) firstKey.Focus(); else _quickProfileNameInput?.Focus();
        }));
    }

    private void CloseQuickProfileCreationDialog()
    {
        if (_quickProfileCreationLayer is null) return;
        _profileLookBack = null;
        (_modal as Grid)?.Children.Remove(_quickProfileCreationLayer);
        if (_modal is Grid overlay)
            foreach (UIElement sibling in overlay.Children) sibling.IsEnabled = true;
        _quickProfileCreationLayer = null;
        _quickProfileNameInput = null;
        _quickProfileCreateButton = null;
        _quickProfileAddButton?.Focus();
    }

    private async Task SelectQuickProfileAsync(string profileId) => await EnterConsoleProfileAsync(profileId);

    private bool HandleConsoleProfileSwitcherDirectionalInput(ControllerAction action, FrameworkElement? focused)
    {
        if (_modal?.Tag is not string tag || tag != "console-profile-switcher"
            || _quickProfileCreationLayer is not null
            || action is not (ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)
            || focused is not Button current || current.Tag is not string currentTag)
            return false;

        var profiles = Descendants(_modal).OfType<Button>()
            .Where(button => button.IsVisible && button.IsEnabled
                && (button.Tag is string itemTag
                    && (itemTag.StartsWith("quick-profile-card:", StringComparison.Ordinal) || itemTag == "quick-profile-add")))
            .OrderBy(CenterX)
            .ToList();
        var actions = Descendants(_modal).OfType<Button>()
            .Where(button => button.IsVisible && button.IsEnabled
                && button.Tag is string itemTag
                && itemTag.StartsWith("console-profile-action:", StringComparison.Ordinal))
            .OrderBy(CenterX)
            .ToList();

        var isProfile = currentTag.StartsWith("quick-profile-card:", StringComparison.Ordinal) || currentTag == "quick-profile-add";
        var row = isProfile ? profiles : actions;
        if (!row.Contains(current)) return false;

        if (action is ControllerAction.Left or ControllerAction.Right)
        {
            var index = row.IndexOf(current);
            var nextIndex = Math.Clamp(index + (action == ControllerAction.Right ? 1 : -1), 0, row.Count - 1);
            if (nextIndex != index) FocusSwitcherButton(row[nextIndex]);
            return true;
        }

        var targetRow = isProfile ? actions : profiles;
        if ((isProfile && action == ControllerAction.Up) || (!isProfile && action == ControllerAction.Down))
            return true;

        if (targetRow.Count > 0)
        {
            var center = CenterX(current);
            var target = targetRow.MinBy(button => Math.Abs(CenterX(button) - center));
            if (target is not null) FocusSwitcherButton(target);
        }
        return true;

        double CenterX(Button button)
        {
            var bounds = button.TransformToAncestor(_root).TransformBounds(new Rect(button.RenderSize));
            return bounds.Left + bounds.Width / 2;
        }
    }

    private void FocusSwitcherButton(Button button)
    {
        button.Focus();
        BringConsoleFocusIntoView(button);
    }

    private void BackQuickMenu()
    {
        if (_quickProfileCreationLayer is not null)
        {
            // from the look page, B returns to the name and avatar page with everything kept
            if (_profileLookBack is { } back) { back(); return; }
            CloseQuickProfileCreationDialog();
            return;
        }
        if (_modal?.Tag is string tag && tag == "console-profile-switcher")
        {
            if (_consoleProfileSigningIn) return;
            if (_consoleProfileEntryRequired) { Close(); return; }
            Dismiss();
            return;
        }
        if (_modal?.Tag is string quickTag && quickTag == "console-quick-menu")
        {
            if (_quickMenuPanel == QuickMenuPanel.Sound && _quickAudioOutputSelector is { IsDropDownOpen: true } selector)
            {
                selector.IsDropDownOpen = false;
                return;
            }
            if (_quickAudioVolumeEditing)
            {
                SetQuickAudioVolumeEditing(false);
                return;
            }
            if (_quickMusicEditingSlider is not null)
            {
                SetQuickMusicEditingSlider(null);
                return;
            }
            if (_quickMenuPanel is not null)
            {
                var focus = _quickMenuPanel switch
                {
                    QuickMenuPanel.Power => _quickMenuPowerButton,
                    QuickMenuPanel.Sound => _quickMenuSoundButton,
                    QuickMenuPanel.Music => _quickMenuMusicButton,
                    QuickMenuPanel.Device => _quickMenuDeviceButton,
                    _ => null
                };
                CloseQuickMenuPanel();
                focus?.Focus();
            }
            else Dismiss();
        }
    }

    private void SetQuickAudioVolumeEditing(bool editing)
    {
        _quickAudioVolumeEditing = editing;
        if (_quickAudioVolumeFrame is not { } frame) return;
        if (editing) frame.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        else frame.ClearValue(Border.BorderBrushProperty);
    }

    private bool HandleQuickMenuDirectionalInput(ControllerAction action, FrameworkElement? focused)
    {
        if (_modal?.Tag is not string tag || tag != "console-quick-menu") return false;
        if (HandleQuickMusicDirectionalInput(action, focused)) return true;
        if (_quickMenuPanel == QuickMenuPanel.Sound && _quickAudioVolumeSlider is { } volume)
        {
            if (ReferenceEquals(focused, volume) && action == ControllerAction.Confirm)
            {
                SetQuickAudioVolumeEditing(!_quickAudioVolumeEditing);
                return true;
            }
            if (action is ControllerAction.Left or ControllerAction.Right)
            {
                if (ReferenceEquals(focused, volume) && !_quickAudioVolumeEditing)
                {
                    if (_quickAudioOutputSelector is { IsEnabled: true } output) output.Focus();
                    return true;
                }
                if (ReferenceEquals(focused, _quickAudioOutputSelector) && _quickAudioOutputSelector is { IsDropDownOpen: false })
                {
                    volume.Focus();
                    return true;
                }
            }
        }
        if (ReferenceEquals(focused, _quickAudioOutputSelector) && _quickAudioOutputSelector is { IsDropDownOpen: true } selector
            && action is ControllerAction.Up or ControllerAction.Down)
        {
            if (selector.Items.Count > 0)
                selector.SelectedIndex = Math.Clamp(selector.SelectedIndex + (action == ControllerAction.Down ? 1 : -1), 0, selector.Items.Count - 1);
            return true;
        }
        if (_quickMenuPanel is null && action is (ControllerAction.Up or ControllerAction.Down))
        {
            if (_quickMenuRailButtons.Count == 0) return true;
            var index = _quickMenuRailButtons.FindIndex(button => ReferenceEquals(button, focused));
            if (index >= 0)
                _quickMenuRailButtons[(index + (action == ControllerAction.Down ? 1 : _quickMenuRailButtons.Count - 1))
                    % _quickMenuRailButtons.Count].Focus();
            return true;
        }
        if (_quickMenuPanel is null && action is (ControllerAction.Left or ControllerAction.Right))
        {
            if (action == ControllerAction.Left && ReferenceEquals(focused, _quickMenuPowerButton))
                ToggleQuickMenuPanel(QuickMenuPanel.Power);
            else if (action == ControllerAction.Left && ReferenceEquals(focused, _quickMenuSoundButton))
                ToggleQuickMenuPanel(QuickMenuPanel.Sound);
            else if (action == ControllerAction.Left && ReferenceEquals(focused, _quickMenuMusicButton))
                ToggleQuickMenuPanel(QuickMenuPanel.Music);
            else if (action == ControllerAction.Left && ReferenceEquals(focused, _quickMenuDeviceButton))
                ToggleQuickMenuPanel(QuickMenuPanel.Device);
            return true;
        }
        if (action is ControllerAction.Up or ControllerAction.Down)
        {
            if (_quickMenuPanel is null) return true;
            var items = _quickMenuPopup is null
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
        if (action is (ControllerAction.Left or ControllerAction.Right)
            && _quickMenuPanel is not null && focused is ButtonBase)
        {
            BackQuickMenu();
            return true;
        }
        return false;
    }

}
