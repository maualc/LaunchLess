using System.Diagnostics;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services.Media;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    // A focus change counts as moving only right after a direction was pressed; focus set by the screen itself stays silent.
    private static readonly TimeSpan DirectionalSoundWindow = TimeSpan.FromMilliseconds(300);
    private bool _controllerAudioIntegrationInitialized;
    private HwndSource? _controllerAudioHwndSource;
    private long _lastDirectionalInput;

    private void InitializeControllerAudioIntegration()
    {
        if (_controllerAudioIntegrationInitialized) return;
        _controllerAudioIntegrationInitialized = true;
        _vm.Audio.SetApplicationFocusProbe(ApplicationAudioFocus.IsApplicationFocused);
        Activated += ControllerAudioWindow_Activated;
        Deactivated += ControllerAudioWindow_Deactivated;
        StateChanged += ControllerAudioWindow_StateChanged;
        IsVisibleChanged += ControllerAudioWindow_IsVisibleChanged;
        SourceInitialized += ControllerAudioWindow_SourceInitialized;
        AttachControllerAudioHwndHook();
        PreviewKeyDown += ControllerAudioWindow_PreviewKeyDown;
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ControllerAudioWindow_Click), true);
        AddHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ControllerAudioWindow_GotKeyboardFocus), true);
        AddHandler(System.Windows.Input.Keyboard.PreviewKeyDownEvent, new KeyEventHandler(ControllerAudioWindow_DirectionKey), true);
        Closed += ControllerAudioWindow_Closed;
        ScheduleControllerAudioFocusRefresh();
        _vm.Audio.EnterConsole();
    }

    private void DisposeControllerAudioIntegration()
    {
        if (!_controllerAudioIntegrationInitialized) return;
        _controllerAudioIntegrationInitialized = false;
        Activated -= ControllerAudioWindow_Activated;
        Deactivated -= ControllerAudioWindow_Deactivated;
        StateChanged -= ControllerAudioWindow_StateChanged;
        IsVisibleChanged -= ControllerAudioWindow_IsVisibleChanged;
        SourceInitialized -= ControllerAudioWindow_SourceInitialized;
        if (_controllerAudioHwndSource is not null)
        {
            _controllerAudioHwndSource.RemoveHook(ControllerAudioWindow_WndProc);
            _controllerAudioHwndSource = null;
        }
        PreviewKeyDown -= ControllerAudioWindow_PreviewKeyDown;
        RemoveHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ControllerAudioWindow_Click));
        RemoveHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ControllerAudioWindow_GotKeyboardFocus));
        RemoveHandler(System.Windows.Input.Keyboard.PreviewKeyDownEvent, new KeyEventHandler(ControllerAudioWindow_DirectionKey));
        Closed -= ControllerAudioWindow_Closed;
    }

    private void AttachControllerAudioHwndHook()
    {
        if (_controllerAudioHwndSource is not null) return;
        if (PresentationSource.FromVisual(this) is not HwndSource source) return;
        _controllerAudioHwndSource = source;
        source.AddHook(ControllerAudioWindow_WndProc);
    }

    private void ControllerAudioWindow_SourceInitialized(object? sender, EventArgs e) => AttachControllerAudioHwndHook();

    private IntPtr ControllerAudioWindow_WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == ApplicationAudioFocus.WmActivateApp && _controllerAudioIntegrationInitialized)
        {
            if (wParam == IntPtr.Zero) _vm.Audio.SetApplicationFocused(false);
            ScheduleControllerAudioFocusRefresh();
        }
        return IntPtr.Zero;
    }

    private void ControllerAudioWindow_Closed(object? sender, EventArgs e) => DisposeControllerAudioIntegration();
    private void ControllerAudioWindow_Activated(object? sender, EventArgs e) => ScheduleControllerAudioFocusRefresh();

    private void ControllerAudioWindow_Deactivated(object? sender, EventArgs e)
    {
        if (!ApplicationAudioFocus.IsProcessForeground()) _vm.Audio.SetApplicationFocused(false);
        ScheduleControllerAudioFocusRefresh();
    }

    private void ControllerAudioWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && !ApplicationAudioFocus.IsApplicationFocused())
            _vm.Audio.SetApplicationFocused(false);
        ScheduleControllerAudioFocusRefresh();
    }

    private void ControllerAudioWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible && !ApplicationAudioFocus.IsApplicationFocused())
            _vm.Audio.SetApplicationFocused(false);
        ScheduleControllerAudioFocusRefresh();
    }

    private void ScheduleControllerAudioFocusRefresh()
    {
        if (!_controllerAudioIntegrationInitialized || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!_controllerAudioIntegrationInitialized) return;
            _vm.Audio.SetApplicationFocused(ApplicationAudioFocus.IsApplicationFocused());
        }));
    }

    // Back, cancel and close buttons sound like going back instead of confirming.
    private static readonly HashSet<string> BackSoundLabels = new(StringComparer.Ordinal)
    {
        "Volver", "Back", "Atrás", "Cancel", "Cancelar", "Close", "Cerrar", "ConsoleMediaConfirmCancel"
    };
    // A button with its own press sound in place of confirm (back, cancel, a section of the navigation bar).
    private static readonly DependencyProperty ClickSoundProperty =
        DependencyProperty.RegisterAttached("ClickSound", typeof(UiSound?), typeof(ControllerWindow), new PropertyMetadata(null));
    // A back button whose action is Back() would otherwise sound twice for one press.
    private static readonly TimeSpan BackSoundRepeatWindow = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan SectionSoundRepeatWindow = TimeSpan.FromMilliseconds(150);
    private long _lastBackSound;
    private long _lastSectionSound;

    private static void SetClickSound(DependencyObject button, UiSound sound) => button.SetValue(ClickSoundProperty, sound);

    private void PlayConsoleSound(UiSound sound)
    {
        if (sound == UiSound.Back)
        {
            if (_lastBackSound != 0 && Stopwatch.GetElapsedTime(_lastBackSound) < BackSoundRepeatWindow) return;
            _lastBackSound = Stopwatch.GetTimestamp();
        }
        else if (sound == UiSound.Section)
        {
            _lastDirectionalInput = 0;
            _lastSectionSound = Stopwatch.GetTimestamp();
        }
        else if (sound == UiSound.Confirm && _lastSectionSound != 0
            && Stopwatch.GetElapsedTime(_lastSectionSound) < SectionSoundRepeatWindow)
        {
            return;
        }
        _vm.Audio.PlayUiSound(sound);
    }

    private void MarkDirectionalInput() => _lastDirectionalInput = Stopwatch.GetTimestamp();

    // Every button, toggle and card press (mouse, keyboard or pad) confirms, except back, cancel and section buttons; a key of the on-screen keyboard taps instead,
    // and choosing a profile has its own sound, so it does not confirm on top of it.
    private void ControllerAudioWindow_Click(object sender, RoutedEventArgs e)
    {
        for (var current = e.OriginalSource as DependencyObject; current is not null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is ConsoleVirtualKeyboard) { PlayConsoleSound(UiSound.Key); return; }
            if (current is FrameworkElement { Tag: string tag } && tag.StartsWith("quick-profile-card:", StringComparison.Ordinal)) return;
            if (current.GetValue(ClickSoundProperty) is UiSound own) { PlayConsoleSound(own); return; }
        }
        PlayConsoleSound(UiSound.Confirm);
    }

    private void ControllerAudioWindow_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.OldFocus, e.NewFocus) || _lastDirectionalInput == 0
            || Stopwatch.GetElapsedTime(_lastDirectionalInput) > DirectionalSoundWindow) return;
        PlayConsoleSound(UiSound.Navigate);
    }

    private void ControllerAudioWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.MediaPlayPause: _vm.Audio.PlayPause(); e.Handled = true; return;
            case Key.MediaStop: _vm.Audio.StopByUser(); e.Handled = true; return;
            case Key.MediaNextTrack: _vm.Audio.Next(); e.Handled = true; return;
            case Key.MediaPreviousTrack: _vm.Audio.Previous(); e.Handled = true; return;
        }
    }

    // Seen even when Console's own key handling already took the key.
    private void ControllerAudioWindow_DirectionKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab) MarkDirectionalInput();
    }

    private void RefreshConsoleAudioSettings(string focusId)
    {
        if (_closed || _screen != "Ajustes" || _settingsCategory != "audio" || _modal is not null) return;
        StoreSettingsPagePosition();
        _settingsFocusId = focusId;
        Render();
        FocusSettingsElement(focusId);
    }

    private static string TrackDisplayModeLabel(LauncherLess.Desktop.Models.MusicTrackDisplayNameMode mode) => mode switch
    {
        LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.FileName => "AudioTrackNameModeFileName",
        LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Custom => "AudioTrackNameModeCustom",
        _ => "AudioTrackNameModeClean"
    };

    private void OpenConsoleTrackDisplayNameModal(LauncherLess.Desktop.Models.LocalMusicTrack track)
    {
        var selectedMode = track.DisplayNameMode;
        var panel = new System.Windows.Controls.StackPanel { MaxWidth = 920 };
        panel.Children.Add(Text("AudioEditTrackName", 34));

        var description = Text("AudioEditTrackNameDescription", 20);
        description.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedBrush");
        description.Margin = new Thickness(0, 6, 0, 16);
        panel.Children.Add(description);

        var modeButtons = new System.Windows.Controls.WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        System.Windows.Controls.Button? cleanButton = null;
        System.Windows.Controls.Button? fileNameButton = null;
        System.Windows.Controls.Button? customButton = null;

        var customSection = new System.Windows.Controls.StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        var customLabel = Text("AudioTrackNameCustomLabel", 20);
        customLabel.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedBrush");
        customLabel.Margin = new Thickness(0, 0, 0, 6);
        customSection.Children.Add(customLabel);

        var customInput = new System.Windows.Controls.TextBox
        {
            Text = track.CustomTitle ?? track.ResolvedCleanTitle,
            MaxLength = MusicTrackTitleCleaner.MaximumTitleLength,
            FontSize = 24,
            MinHeight = 54,
            Margin = new Thickness(0, 0, 0, 10)
        };
        ConsoleComponents.StyleTextBox(customInput, UsesModernConsolePresentation);
        System.Windows.Automation.AutomationProperties.SetName(customInput, Services.LocalizationService.TranslateKey("AudioTrackNameCustomLabel"));
        customSection.Children.Add(customInput);

        var keyboardButton = Button("AudioTrackNameOpenKeyboard", () =>
            Keyboard(Services.LocalizationService.TranslateKey("AudioTrackNameCustomLabel"), customInput.Text, value =>
            {
                customInput.Text = value;
            }, extraCharacters: " -()&'.,!?", pushCurrentModal: true));
        customSection.Children.Add(keyboardButton);

        var previewCard = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 14)
        };
        previewCard.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SurfaceBrush");
        previewCard.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "LineBrush");

        var previewPanel = new System.Windows.Controls.StackPanel();
        var previewLabel = Text("AudioTrackNamePreviewLabel", 18);
        previewLabel.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedBrush");
        previewLabel.Margin = new Thickness(0, 0, 0, 6);
        previewPanel.Children.Add(previewLabel);

        var previewValue = RawText(track.AvailabilityLabel, 24);
        previewValue.FontWeight = FontWeights.SemiBold;
        previewValue.Margin = new Thickness(0);
        System.Windows.Automation.AutomationProperties.SetName(previewValue, Services.LocalizationService.TranslateKey("AudioTrackNamePreviewLabel"));
        previewPanel.Children.Add(previewValue);
        previewCard.Child = previewPanel;

        var errorText = RawText(string.Empty, 19);
        errorText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ErrorBrush");
        errorText.Margin = new Thickness(0, 0, 0, 12);
        errorText.Visibility = Visibility.Collapsed;

        void RefreshModalState()
        {
            static string ModeCaption(string key, bool active) =>
                (active ? "✓ " : "") + Services.LocalizationService.TranslateKey(key);

            if (cleanButton is not null) cleanButton.Content = ModeCaption("AudioTrackNameModeClean", selectedMode == LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Clean);
            if (fileNameButton is not null) fileNameButton.Content = ModeCaption("AudioTrackNameModeFileName", selectedMode == LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.FileName);
            if (customButton is not null) customButton.Content = ModeCaption("AudioTrackNameModeCustom", selectedMode == LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Custom);

            var isCustom = selectedMode == LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Custom;
            customSection.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;

            var previewTitle = selectedMode switch
            {
                LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.FileName => track.ResolvedFileNameTitle,
                LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Custom => MusicTrackTitleCleaner.NormalizeCustomTitle(customInput.Text)
                    ?? track.ResolvedCleanTitle,
                _ => track.ResolvedCleanTitle
            };
            previewValue.Text = track.IsAvailable
                ? previewTitle
                : previewTitle + " · " + Services.LocalizationService.TranslateKey("AudioMissingFile");

            if (!isCustom || MusicTrackTitleCleaner.NormalizeCustomTitle(customInput.Text) is not null)
            {
                errorText.Text = string.Empty;
                errorText.Visibility = Visibility.Collapsed;
            }
        }

        cleanButton = Button("AudioTrackNameModeClean", () => { selectedMode = LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Clean; RefreshModalState(); });
        cleanButton.Tag = "audio-name-mode-clean";
        fileNameButton = Button("AudioTrackNameModeFileName", () => { selectedMode = LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.FileName; RefreshModalState(); });
        fileNameButton.Tag = "audio-name-mode-filename";
        customButton = Button("AudioTrackNameModeCustom", () => { selectedMode = LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Custom; RefreshModalState(); customInput.Focus(); });
        customButton.Tag = "audio-name-mode-custom";

        modeButtons.Children.Add(cleanButton);
        modeButtons.Children.Add(fileNameButton);
        modeButtons.Children.Add(customButton);
        panel.Children.Add(modeButtons);
        panel.Children.Add(customSection);
        panel.Children.Add(previewCard);
        panel.Children.Add(errorText);

        customInput.TextChanged += (_, _) => RefreshModalState();

        var actions = new System.Windows.Controls.WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Button("CommonCancel", Dismiss));
        actions.Children.Add(AsyncButton("CommonSave", async () =>
        {
            string? customTitle = null;
            if (selectedMode == LauncherLess.Desktop.Models.MusicTrackDisplayNameMode.Custom)
            {
                customTitle = MusicTrackTitleCleaner.NormalizeCustomTitle(customInput.Text);
                if (customTitle is null)
                {
                    errorText.Text = Services.LocalizationService.TranslateKey("AudioTrackNameCustomRequired");
                    errorText.Visibility = Visibility.Visible;
                    customInput.Focus();
                    return;
                }
            }
            await _vm.Audio.UpdateTrackDisplayNameAsync(track, selectedMode, customTitle);
            Dismiss();
            RefreshConsoleAudioSettings("audio-edit-track-name");
        }));
        panel.Children.Add(actions);

        RefreshModalState();
        ShowModal(panel, width: 920);
    }
}
