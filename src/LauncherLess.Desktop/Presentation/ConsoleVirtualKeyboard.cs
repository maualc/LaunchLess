using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

internal sealed class ConsoleVirtualKeyboard : Border
{
    private sealed record KeyboardKey(Button Button, int Row, int Column, int ColumnSpan, Action Activate);

    private static bool _layoutInitialized;
    private static bool _spanishLayout;
    private readonly Grid _content = new();
    private readonly Grid _keyGrid = new();
    private Button _closeButton = null!;
    private Button? _submitButton;
    private readonly TextBlock _context = new() { FontSize = 16, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly List<KeyboardKey> _keys = [];
    private int _selectedIndex;
    private bool _shifted;
    private bool _symbols;
    private bool _playStation;
    private bool _showBadges = true;
    private string _contextSource = "";
    private string _submitSource = "Search";

    public event Action<string>? TextEntered;
    public event Action? BackspaceRequested;
    public event Action? CursorLeftRequested;
    public event Action? CursorRightRequested;
    public event Action? ClearRequested;
    public event Action? SubmitRequested;
    public event Action? DismissRequested;
    public event Action? LayoutChanged;

    public bool PlayStation
    {
        get => _playStation;
        set { if (_playStation == value) return; _playStation = value; RenderKeyboard(); }
    }

    // The labels of the pad's buttons on the keys: left out when the keys are pressed with a mouse.
    public bool ShowBadges
    {
        get => _showBadges;
        set { if (_showBadges == value) return; _showBadges = value; RenderKeyboard(); }
    }

    public ConsoleVirtualKeyboard()
    {
        if (!_layoutInitialized)
        {
            _spanishLayout = true;
            _layoutInitialized = true;
        }

        Tag = "console-keyboard";
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        MaxWidth = 940;
        Padding = new Thickness(12);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(BorderBrushProperty, "LineBrush");
        SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        _content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { Margin = new Thickness(2, 0, 2, 7) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _context.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        Grid.SetColumn(_context, 0);
        header.Children.Add(_context);
        _closeButton = CreateButton("×", "Close", _playStation ? "○" : "B", Close, primary: false, minHeight: 34, fontSize: 22);
        _closeButton.Width = 54;
        _closeButton.Padding = new Thickness(4);
        Grid.SetColumn(_closeButton, 1);
        header.Children.Add(_closeButton);
        Grid.SetRow(header, 0);
        _content.Children.Add(header);

        for (var column = 0; column < 10; column++) _keyGrid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var row = 0; row < 6; row++) _keyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_keyGrid, 1);
        _content.Children.Add(_keyGrid);
        Child = _content;
        RenderKeyboard();
    }

    public void Open(string context, string submitLabel, bool playStation)
    {
        SetLabels(context, submitLabel, playStation);
        _shifted = false;
        _symbols = false;
        _selectedIndex = 0;
        Visibility = Visibility.Visible;
        RenderKeyboard();
    }

    private string _submitLabel = LocalizationService.Translate("Search");

    public void SetLabels(string context, string submitLabel, bool playStation)
    {
        _contextSource = context;
        _submitSource = submitLabel;
        _context.Text = LocalizationService.Translate(context);
        _submitLabel = LocalizationService.Translate(submitLabel);
        _playStation = playStation;
        RenderKeyboard();
    }

    public void Refresh()
    {
        _context.Text = LocalizationService.Translate(_contextSource);
        _submitLabel = LocalizationService.Translate(_submitSource);
        RenderKeyboard();
    }

    public void Submit() => SubmitRequested?.Invoke();

    public void ToggleShift()
    {
        _shifted = !_shifted;
        RenderKeyboard();
    }

    public void FitToViewport(double viewportWidth) =>
        Width = Math.Min(MaxWidth, Math.Max(1, viewportWidth - 24));

    public bool HandleAction(ControllerAction action, bool leftTriggerHeld, bool searchButtonHeld)
    {
        switch (action)
        {
            case ControllerAction.Up: MoveSelection(action); return true;
            case ControllerAction.Down: MoveSelection(action); return true;
            case ControllerAction.Left: MoveSelection(action); return true;
            case ControllerAction.Right: MoveSelection(action); return true;
            case ControllerAction.Confirm: ActivateSelected(); return true;
            case ControllerAction.Back: DismissRequested?.Invoke(); return true;
            case ControllerAction.Context: BackspaceRequested?.Invoke(); return true;
            case ControllerAction.Search:
                if (leftTriggerHeld) ToggleSymbols();
                else TextEntered?.Invoke(" ");
                return true;
            case ControllerAction.Previous: CursorLeftRequested?.Invoke(); return true;
            case ControllerAction.Next: CursorRightRequested?.Invoke(); return true;
            case ControllerAction.Menu:
            case ControllerAction.RightTrigger:
                SubmitRequested?.Invoke(); return true;
            case ControllerAction.LeftTrigger:
                if (!searchButtonHeld) ToggleShift();
                return true;
            case ControllerAction.LeftStickClick:
                TextEntered?.Invoke(_shifted ? "Á" : "á"); return true;
            case ControllerAction.RightStickClick:
                ToggleLayout(); return true;
            default: return false;
        }
    }

    public bool HandleAction(ControllerAction action) => HandleAction(action, false, false);

    private void RenderKeyboard()
    {
        _keyGrid.Children.Clear();
        _keys.Clear();
        var alphabetRows = _symbols
            ? new[] { "!?\"'#%()/\\", "-_,.:;*+=&", "<>@[]{}|^~", "\\$€£`'~<>?" }
            : new[] { "1234567890", "qwertyuiop", _spanishLayout ? "asdfghjklñ" : "asdfghjkl;", "zxcvbnm-_/" };

        for (var row = 0; row < alphabetRows.Length; row++)
        {
            var characters = alphabetRows[row];
            for (var column = 0; column < characters.Length && column < 10; column++)
            {
                var character = characters[column];
                if (!_symbols && row > 0 && _shifted && char.IsLetter(character)) character = char.ToUpperInvariant(character);
                var value = character.ToString();
                PlaceKey(value, null, row, column, 1, () => TextEntered?.Invoke(value));
            }
        }

        var shiftBadge = _playStation ? "L2" : "LT";
        var searchBadge = _playStation ? "△" : "Y";
        var backspaceBadge = _playStation ? "□" : "X";
        var spaceBadge = _playStation ? "△" : "Y";
        var leftBadge = _playStation ? "L1" : "LB";
        var rightBadge = _playStation ? "R1" : "RB";
        var rightTriggerBadge = _playStation ? "R2" : "RT";
        var leftStickBadge = _playStation ? "L3" : "LS";
        var rightStickBadge = _playStation ? "R3" : "RS";

        PlaceKey(LocalizationService.Translate("Shift"), shiftBadge, 4, 0, 2, ToggleShift);
        PlaceKey(_symbols ? "ABC" : "@#", $"{shiftBadge}+{searchBadge}", 4, 2, 2, ToggleSymbols);
        PlaceKey(_shifted ? "Á" : "á", leftStickBadge, 4, 4, 1, () => TextEntered?.Invoke(_shifted ? "Á" : "á"));
        PlaceKey(LocalizationService.Translate("Space"), spaceBadge, 4, 5, 3, () => TextEntered?.Invoke(" "));
        PlaceKey("⌫", backspaceBadge, 4, 8, 2, () => BackspaceRequested?.Invoke());

        PlaceKey("↓", null, 5, 0, 1, () => MoveSelection(ControllerAction.Down));
        PlaceKey("↑", null, 5, 1, 1, () => MoveSelection(ControllerAction.Up));
        PlaceKey("◀", leftBadge, 5, 2, 2, () => CursorLeftRequested?.Invoke());
        PlaceKey("▶", rightBadge, 5, 4, 2, () => CursorRightRequested?.Invoke());
        PlaceKey("…", LocalizationService.Translate("Clear"), 5, 6, 1, () => ClearRequested?.Invoke(), automationName: "Clear", padBadge: false);
        PlaceKey(_spanishLayout ? "ES" : "EN", rightStickBadge, 5, 7, 1, ToggleLayout, automationName: "Keyboard language");
        _closeButton.Content = KeyContent("×", _showBadges ? _playStation ? "○" : "B" : null, 22);
        AutomationProperties.SetName(_closeButton, LocalizationService.Translate("Close"));
        PlaceKey(_submitLabel, rightTriggerBadge, 5, 8, 2, () => SubmitRequested?.Invoke(), primary: true);
        _keys.Add(new KeyboardKey(_closeButton, -1, 9, 1, Close));

        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _keys.Count - 1));
        UpdateSelection();
    }

    private void PlaceKey(string label, string? badge, int row, int column, int columnSpan, Action activate, bool primary = false, string? automationName = null, bool padBadge = true)
    {
        if (!_showBadges && padBadge) { automationName ??= label; badge = null; }
        var button = CreateButton(label, automationName ?? AccessibleName(label, badge), badge, activate, primary, minHeight: row < 4 ? 42 : 50, fontSize: row < 4 ? 19 : 15);
        if (primary) _submitButton = button;
        Grid.SetRow(button, row);
        Grid.SetColumn(button, column);
        Grid.SetColumnSpan(button, columnSpan);
        _keyGrid.Children.Add(button);
        _keys.Add(new KeyboardKey(button, row, column, columnSpan, activate));
    }

    private Button CreateButton(string label, string automationName, string? badge, Action activate, bool primary, double minHeight, double fontSize)
    {
        var button = new Button
        {
            Content = KeyContent(label, badge, fontSize),
            MinHeight = minHeight,
            Margin = new Thickness(2),
            Padding = new Thickness(4),
            FontSize = fontSize,
            Focusable = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleKeyboardKey");
        button.SetResourceReference(Control.ForegroundProperty, primary ? "AccentTextBrush" : "TextBrush");
        if (primary) button.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
        AutomationProperties.SetName(button, LocalizationService.Translate(automationName));
        button.Click += (_, _) => activate();
        return button;
    }

    private static FrameworkElement KeyContent(string label, string? badge, double fontSize)
    {
        var content = new Grid();
        if (badge is not null)
        {
            var badgeText = new TextBlock
            {
                Text = badge,
                FontSize = badge.Length > 5 ? 9 : 10,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            content.Children.Add(badgeText);
        }
        var main = new TextBlock
        {
            Text = label,
            FontSize = fontSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        content.Children.Add(main);
        return content;
    }

    private void UpdateSelection()
    {
        for (var index = 0; index < _keys.Count; index++)
        {
            var button = _keys[index].Button;
            button.BorderThickness = index == _selectedIndex ? new Thickness(2) : new Thickness(1);
            button.SetResourceReference(Control.BorderBrushProperty, index == _selectedIndex ? "AccentBrush" : "LineBrush");
            if (!ReferenceEquals(button, _submitButton) || _submitLabel.Length == 0)
                button.SetResourceReference(Control.BackgroundProperty, index == _selectedIndex ? "SelectedBrush" : "RaisedBrush");
        }
    }

    private void MoveSelection(ControllerAction direction)
    {
        if (_keys.Count == 0) return;
        var current = _keys[_selectedIndex];
        var targetRow = direction switch
        {
            ControllerAction.Up => current.Row - 1,
            ControllerAction.Down => current.Row + 1,
            _ => current.Row
        };
        var currentCenter = current.Column + current.ColumnSpan / 2d;
        var candidates = _keys.Where(key => key != current
            && key.Row <= targetRow
            && key.Row >= targetRow
            && (direction is not (ControllerAction.Left or ControllerAction.Right) || key.Row == current.Row)).ToArray();
        if (direction == ControllerAction.Left)
        {
            var left = candidates.Where(key => key.Column + key.ColumnSpan / 2d < currentCenter).ToArray();
            candidates = left.Length > 0 ? left : candidates;
        }
        else if (direction == ControllerAction.Right)
        {
            var right = candidates.Where(key => key.Column + key.ColumnSpan / 2d > currentCenter).ToArray();
            candidates = right.Length > 0 ? right : candidates;
        }
        if (candidates.Length == 0) return;
        var closest = candidates.MinBy(key => Math.Abs(key.Column + key.ColumnSpan / 2d - currentCenter));
        if (closest is not null) _selectedIndex = _keys.IndexOf(closest);
        UpdateSelection();
    }

    private void ActivateSelected()
    {
        if (_selectedIndex >= 0 && _selectedIndex < _keys.Count) _keys[_selectedIndex].Activate();
    }

    private void ToggleSymbols()
    {
        _symbols = !_symbols;
        _shifted = false;
        RenderKeyboard();
    }

    private void ToggleLayout()
    {
        _spanishLayout = !_spanishLayout;
        RenderKeyboard();
        LayoutChanged?.Invoke();
    }

    private void Close() => DismissRequested?.Invoke();

    private static string AccessibleName(string label, string? badge) => badge is null ? label : $"{label}, {badge}";
}
