using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

// Which device the player is using (pad, keyboard or mouse) decides the hints along the bottom, the arrows beside the sections and whether
// the pointer is shown. Everything that arrives from a device goes through here; the actions it triggers are the same for the three.
public sealed partial class ControllerWindow
{
    private readonly ConsoleInputModeTracker _inputMode = new();
    private bool _gamepadAnalogActive;
    private bool _initialInputModeChecked;
    private string _hintSignature = "";

    private ControllerFamily ControllerFamilyInUse => PlayStationControllerLabels ? ControllerFamily.PlayStation : ControllerFamily.Xbox;

    private void InitializeInputMode()
    {
        _inputMode.Changed += InputModeChanged;
        _input.Action += GamepadAction;
        _input.Sampled += InputModeSampled;
        PreviewMouseMove += (_, e) => { if (_inputMode.ObservePointer(e.GetPosition(this), DateTime.UtcNow, _gamepadAnalogActive)) { } };
        // Only the left button does anything in Console (the button events a right click raises are direct ones, so the generic
        // preview events are the place to stop it); web pages keep their own context menus.
        PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Right) { if (!IsWebSurface(e.OriginalSource)) e.Handled = true; return; }
            if (e.ChangedButton is MouseButton.Left or MouseButton.Middle) _inputMode.ObserveMouseButton();
        };
        PreviewMouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Right && !IsWebSurface(e.OriginalSource)) e.Handled = true; };
        PreviewMouseWheel += (_, _) => _inputMode.ObserveMouseButton();
        AddHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, _) => UpdateControllerHints(HintsForBrowser)), true);
        Activated += (_, _) => { _inputMode.Quiet(DateTime.UtcNow); ApplyInputCursor(); };
        Deactivated += (_, _) => Mouse.OverrideCursor = null;
        UpdateNavigationShoulderHints();
        ApplyInputCursor();
    }

    private bool HintsForBrowser => _screen is "Navegador" or "Tiendas";

    private bool IsWebSurface(object? source) => source is DependencyObject node
        && (IsInside(node, _browserRoot) || IsInside(node, _storefrontRoot));

    private void GamepadAction(ControllerAction action)
    {
        _inputMode.ObserveGamepad();
        Input(action);
    }

    private void InputModeSampled(ControllerSample sample)
    {
        _gamepadAnalogActive = sample.AnalogInUse;
        if (!_initialInputModeChecked)
        {
            // With no pad connected Console starts for the keyboard; the first button pressed on a pad switches it back.
            _initialInputModeChecked = true;
            if (!_inputMode.HasObserved && !_input.HasGamepad) _inputMode.Set(ConsoleInputMode.Keyboard);
        }
        if (sample.HasInput) _inputMode.ObserveGamepad();
    }

    private void InputModeChanged()
    {
        if (_closed) return;
        ApplyInputCursor();
        RefreshInputPresentation();
    }

    // The pointer is only shown while the mouse is the device in use; the window that has the focus owns it.
    private void ApplyInputCursor()
    {
        if (_closed) return;
        Mouse.OverrideCursor = !IsActive || _inputMode.Mode == ConsoleInputMode.Mouse ? null : Cursors.None;
    }

    // Labels that depend on the device or on the family of pad: the hints, the section arrows and the virtual keyboards.
    private void RefreshInputPresentation()
    {
        UpdateNavigationShoulderHints();
        UpdateControllerHints(HintsForBrowser);
        _idleScreen?.UpdateControlHints(_inputMode.Mode, ControllerFamilyInUse);
    }

    // ---- section arrows (beside the tabs) ----

    private Border NavigationShoulderHint(ConsoleControl control)
    {
        var text = new TextBlock { FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var hint = new Border { Child = text, MinWidth = 26, Padding = new Thickness(3, 4, 3, 4),
            Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center, Tag = control, Cursor = Cursors.Hand };
        hint.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        hint.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        hint.MouseLeftButtonUp += (_, e) =>
        {
            if (ConsoleButtonGlyphs.ToAction(control) is { } action) Input(action);
            e.Handled = true;
        };
        AutomationProperties.SetName(hint, LocalizationService.Translate("L1 / R1 · Cambiar pantalla"));
        return hint;
    }

    private void UpdateNavigationShoulderHints()
    {
        foreach (var shoulder in new[] { _leftNavigationShoulder, _rightNavigationShoulder })
        {
            if (shoulder is not Border { Tag: ConsoleControl control, Child: TextBlock text }) continue;
            text.Text = ConsoleButtonGlyphs.Label(control, _inputMode.Mode, ControllerFamilyInUse) ?? "";
            text.FontSize = _inputMode.Mode == ConsoleInputMode.Mouse ? 18 : 11;
        }
    }

    // ---- hints along the bottom ----

    // What the bottom bar offers right now: the same actions for every device, named with that device's buttons.
    private List<ConsoleHint> BuildHints(bool browser)
    {
        if (_modal?.Tag is OfferCurrencyPicker)
            return [new(ConsoleControl.Back, LocalizationService.Translate("Volver")),
                new(ConsoleControl.Confirm, LocalizationService.TranslateKey("OfferCurrencyConfirm"))];

        var mode = _inputMode.Mode;
        var keyboardVisible = _searchOpen || (_screen == "Tiendas" ? _storefrontView?.KeyboardVisible == true : _browserKeyboard.Visibility == Visibility.Visible);
        var hints = new List<ConsoleHint>();
        if (keyboardVisible)
        {
            var typedOnKeyboard = mode == ConsoleInputMode.Keyboard;
            hints.Add(new(ConsoleControl.Confirm, LocalizationService.Translate(typedOnKeyboard && _searchOpen ? "Buscar" : "Escribir")));
            hints.Add(new(ConsoleControl.Back, LocalizationService.Translate("Cerrar")));
            if (mode == ConsoleInputMode.Gamepad)
            {
                hints.Add(new(ConsoleControl.Context, LocalizationService.Translate("Borrar")));
                hints.Add(new(ConsoleControl.Search, LocalizationService.Translate("Espacio")));
                if (!_searchOpen) hints.Add(new(ConsoleControl.LeftTrigger, LocalizationService.Translate("Shift")));
            }
            return hints;
        }
        hints.Add(new(ConsoleControl.Confirm, LocalizationService.Translate(browser ? "Clic" : "Aceptar")));
        hints.Add(new(ConsoleControl.Back, LocalizationService.Translate(browser ? "Atrás" : "Volver")));
        if (browser)
        {
            if (mode == ConsoleInputMode.Gamepad)
            {
                hints.Add(new(ConsoleControl.Context, LocalizationService.Translate("Controles")));
                hints.Add(new(ConsoleControl.Search, LocalizationService.Translate("Buscar/teclado")));
                if (_screen == "Navegador") hints.Add(new(ConsoleControl.Menu, LocalizationService.TranslateKey("ConsoleHintMenu")));
            }
            return hints;
        }
        if (_modal is not null) return hints;
        if (_screen == "Ofertas") hints.Add(new(ConsoleControl.Context, LocalizationService.TranslateKey("OfferCurrencyShort")));
        else if (ContextHintAvailable()) hints.Add(new(ConsoleControl.Context, LocalizationService.TranslateKey("ConsoleHintOptions")));
        if (!IsHomeTileScreen(_screen)) hints.Add(new(ConsoleControl.Search, LocalizationService.TranslateKey("ConsoleHintSearch")));
        hints.Add(new(ConsoleControl.Menu, LocalizationService.TranslateKey("ConsoleHintMenu")));
        if (CanToggleHomeTrailerAudio)
            hints.Add(new(ConsoleControl.TrailerAudio, LocalizationService.Translate(_homeTrailerAudioEnabled ? "Mute" : "Unmute")));
        if (ScrollHintControl() is { } scroll) hints.Add(new(scroll, LocalizationService.Translate("Desplazarse")));
        return hints;
    }

    private bool ContextHintAvailable()
    {
        if (_screen == "Capturas") return true;
        if (_detail is not null) return true;
        return _screen is "Inicio" or "Biblioteca" && System.Windows.Input.Keyboard.FocusedElement is Button { Tag: long };
    }

    // The control that scrolls the screen: the right trigger where it does (Offers and the achievement lists), the right stick
    // elsewhere, and the wheel for the mouse. A keyboard moves the page with the focus.
    private ConsoleControl? ScrollHintControl()
    {
        var scrolls = _screen is "Perfil" or "Ofertas" || _achievementPage || _screen == "Ajustes" && _bodyScroll.ScrollableHeight > 0;
        if (!scrolls) return null;
        return _inputMode.Mode switch
        {
            ConsoleInputMode.Gamepad when _achievementPage || _screen == "Ofertas" => ConsoleControl.RightTrigger,
            ConsoleInputMode.Gamepad when _screen == "Perfil" => ConsoleControl.RightStick,
            ConsoleInputMode.Mouse => ConsoleControl.RightStick,
            _ => null
        };
    }

    private void UpdateControllerHints(bool browser = false)
    {
        var playStation = PlayStationControllerLabels;
        var showBadges = _inputMode.Mode == ConsoleInputMode.Gamepad;
        RefreshSearchOverlayInput();
        _browserKeyboard.PlayStation = playStation; _browserKeyboard.ShowBadges = showBadges;
        _browserKeyboard.SetFocusBrush(CurrentConsoleFocusBrush);
        _storefrontView?.SetControllerLabels(playStation, showBadges, CurrentConsoleFocusBrush);
        var hints = BuildHints(browser);
        var family = ControllerFamilyInUse;
        var currencyFooter = (_modal?.Tag as OfferCurrencyPicker)?.Hints;
        Panel target = currencyFooter is not null ? currencyFooter : _hints;
        var signature = $"{_inputMode.Mode}|{family}|{currencyFooter is not null}|" + string.Join('|', hints.Select(hint => $"{hint.Control}:{hint.Label}"));
        if (signature == _hintSignature && target.Children.Count == hints.Count(hint => ConsoleButtonGlyphs.Label(hint.Control, _inputMode.Mode, family) is not null)) return;
        _hintSignature = signature;
        target.Children.Clear();
        foreach (var hint in hints)
        {
            if (CreateHintElement(hint) is not { } element) continue;
            if (currencyFooter is not null)
                DockPanel.SetDock(element, hint.Control == ConsoleControl.Confirm ? Dock.Right : Dock.Left);
            target.Children.Add(element);
        }
    }

    // A glyph of the device in use followed by what it does. Clicking it does what pressing that button would.
    private StackPanel? CreateHintElement(ConsoleHint hint)
    {
        var glyph = ConsoleButtonGlyphs.Create(hint.Control, _inputMode.Mode, ControllerFamilyInUse);
        if (glyph is null) return null;
        var group = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 5),
            Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = hint
        };
        glyph.VerticalAlignment = VerticalAlignment.Center;
        group.Children.Add(glyph);
        var hintText = new TextBlock { Text = hint.Label, FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) };
        hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        group.Children.Add(hintText);
        var name = ConsoleButtonGlyphs.Label(hint.Control, _inputMode.Mode, ControllerFamilyInUse);
        AutomationProperties.SetName(group, $"{hint.Label} ({name})");
        var action = ConsoleButtonGlyphs.ToAction(hint.Control);
        group.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (action is { } pressed) Input(pressed);
        };
        return group;
    }

    // The hints of a keyboard key or a text: the picture viewer names its own two controls.
    private static StackPanel CreateTextActionHint(string control, string action)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 5) };
        var controlText = new TextBlock { Text = control, FontSize = 17, FontWeight = FontWeights.Bold, MinWidth = 30, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        controlText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        group.Children.Add(controlText);
        var actionText = new TextBlock { Text = LocalizationService.Translate(action), FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        actionText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        group.Children.Add(actionText);
        return group;
    }
}
