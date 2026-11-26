using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

// The on-screen keyboard of the browser and the stores, with the keys of the search: four rows of characters (a slash
// before the z), then a key for the symbols, the space, erase and the key that sends. The symbols key swaps the rows for
// punctuation, accents and signs. The pad moves over the keys (rows wrap at the ends); A presses, X erases, Y types a
// space, LT toggles the capitals (LT+Y or R3 the symbols), LB and RB move the cursor, Menu or RT sends and B closes.
internal sealed class ConsoleVirtualKeyboard : Border
{
    private const double KeySize = 60, KeyGap = 8;
    private static readonly string[] LetterRows = ["1234567890", "qwertyuiop", "asdfghjkl'", "/zxcvbnm-."];
    private static readonly string[] SymbolRows = ["!\"·$%&/()=", "?¿¡^*¨Çç@#", "áéíóúñü€[]", "/{}<>|\\_+~"];

    private sealed record KeyboardKey(ConsoleSearchOverlay.SearchTile Tile, double Center, Action Press);

    private readonly TextBlock _context = new() { FontSize = 16, Margin = new Thickness(4, 0, 4, 10), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _board = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ContentControl _field = new() { Focusable = false, IsTabStop = false, Visibility = Visibility.Collapsed, Margin = new Thickness(4, 0, 4, 12) };
    private readonly List<List<KeyboardKey>> _rows = [];
    private readonly List<(ConsoleSearchOverlay.SearchTile Tile, ConsoleControl Control)> _badgedKeys = [];
    private int _row = 1, _column;
    private bool _shifted, _symbols, _playStation, _showBadges = true;
    private bool _selectKeyWithEnter;
    private Brush _focusBrush = Brushes.White;
    private string _contextSource = "", _submitSource = "Search", _submitLabel = "";

    public event Action<string>? TextEntered;
    public event Action? BackspaceRequested;
    public event Action? CursorLeftRequested;
    public event Action? CursorRightRequested;
#pragma warning disable CS0067 // (kept for the pages that clear their field; no key of this keyboard asks for it)
    public event Action? ClearRequested;
#pragma warning restore CS0067
    public event Action? SubmitRequested;
    public event Action? DismissRequested;
    public event Action? LayoutChanged;

    public bool PlayStation
    {
        get => _playStation;
        set { if (_playStation == value) return; _playStation = value; UpdateBadges(); }
    }

    // The buttons of the pad on the keys: left out when the keys are pressed with a mouse or a keyboard.
    public bool ShowBadges
    {
        get => _showBadges;
        set { if (_showBadges == value) return; _showBadges = value; UpdateBadges(); }
    }

    public ConsoleVirtualKeyboard()
    {
        Tag = "console-keyboard";
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        MaxWidth = 940;
        Padding = new Thickness(14, 10, 14, 6);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(BorderBrushProperty, "LineBrush");
        SetResourceReference(StyleProperty, "ConsoleDialogSurface");
        _context.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var layout = new StackPanel();
        layout.Children.Add(_context);
        layout.Children.Add(_field);
        // (a narrow page shrinks the keys to fit)
        layout.Children.Add(new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = _board });
        Child = layout;
        RenderKeyboard();
    }

    public void Open(string context, string submitLabel, bool playStation)
    {
        _shifted = false;
        _symbols = false;
        _selectKeyWithEnter = false;
        _row = 1; _column = 0;
        Visibility = Visibility.Visible;
        SetLabels(context, submitLabel, playStation);
    }

    public void SetLabels(string context, string submitLabel, bool playStation)
    {
        _contextSource = context;
        _submitSource = submitLabel;
        _playStation = playStation;
        Refresh();
    }

    public void Refresh()
    {
        _context.Text = LocalizationService.Translate(_contextSource);
        _submitLabel = LocalizationService.Translate(_submitSource);
        RenderKeyboard();
    }

    // What is being typed, shown between the title and the keys, for a page whose own field the keyboard would cover.
    public void SetField(FrameworkElement? field)
    {
        _field.Content = field;
        _field.Visibility = field is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetFocusBrush(Brush brush)
    {
        if (ReferenceEquals(_focusBrush, brush)) return;
        _focusBrush = brush;
        foreach (var key in _rows.SelectMany(row => row)) key.Tile.SetRingBrush(brush);
    }

    public void ToggleShift()
    {
        _shifted = !_shifted;
        RenderKeyboard();
    }

    // The panel is as wide as its keys; only a page narrower than that shrinks it (and the keys with it).
    public void FitToViewport(double viewportWidth) =>
        MaxWidth = Math.Min(940, Math.Max(1, viewportWidth - 24));

    public void SetCompactLayout(double maxWidth)
    {
        MaxWidth = Math.Max(220, maxWidth);
        Padding = new Thickness(10, 7, 10, 5);
        _context.FontSize = 12;
        _context.Margin = new Thickness(4, 0, 4, 6);
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1.5);
    }

    public bool HandleAction(ControllerAction action, bool leftTriggerHeld, bool searchButtonHeld)
    {
        switch (action)
        {
            case ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right: Move(action); return true;
            case ControllerAction.Confirm: Press(); return true;
            case ControllerAction.Back: DismissRequested?.Invoke(); return true;
            case ControllerAction.Context: BackspaceRequested?.Invoke(); return true;
            case ControllerAction.Search:
                if (leftTriggerHeld) ToggleSymbols();
                else TextEntered?.Invoke(" ");
                return true;
            case ControllerAction.Previous: CursorLeftRequested?.Invoke(); return true;
            case ControllerAction.Next: CursorRightRequested?.Invoke(); return true;
            case ControllerAction.Menu or ControllerAction.RightTrigger: SubmitRequested?.Invoke(); return true;
            case ControllerAction.LeftTrigger:
                if (!searchButtonHeld) ToggleShift();
                return true;
            case ControllerAction.RightStickClick: ToggleSymbols(); return true;
            default: return false;
        }
    }

    public bool HandleAction(ControllerAction action) => HandleAction(action, false, false);

    public void UsePhysicalTyping() => _selectKeyWithEnter = false;

    public void TrackPhysicalTyping(TextBox input)
    {
        input.PreviewTextInput += (_, e) =>
        {
            if (e.Text.Any(character => !char.IsControl(character))) UsePhysicalTyping();
        };
        DataObject.AddPastingHandler(input, (_, _) => UsePhysicalTyping());
    }

    public bool HandleNavigationKey(KeyEventArgs e, bool submitInHost = true)
    {
        switch (e.Key)
        {
            case Key.Up or Key.Down or Key.Left or Key.Right:
                e.Handled = true;
                _selectKeyWithEnter = true;
                Move(e.Key switch
                {
                    Key.Up => ControllerAction.Up,
                    Key.Down => ControllerAction.Down,
                    Key.Left => ControllerAction.Left,
                    _ => ControllerAction.Right
                });
                return true;
            case Key.Enter when _selectKeyWithEnter:
                e.Handled = true;
                Press();
                return true;
            case Key.Enter when submitInHost:
                e.Handled = true;
                SubmitRequested?.Invoke();
                return true;
            case Key.Back or Key.Delete when submitInHost:
                UsePhysicalTyping();
                return false;
            default:
                return false;
        }
    }

    // ---- the keys ----

    private void RenderKeyboard()
    {
        _board.Children.Clear();
        _rows.Clear();
        _badgedKeys.Clear();
        var widest = 10 * (KeySize + KeyGap);
        foreach (var characters in _symbols ? SymbolRows : LetterRows)
            AddRow(widest, characters.Select(character =>
            {
                var text = (_shifted && !_symbols ? char.ToUpperInvariant(character) : character).ToString();
                return (text, 1d, (ConsoleControl?)null, (Action)(() => TextEntered?.Invoke(text)));
            }).ToArray());
        AddRow(widest,
        [
            (_symbols ? "abc" : "#+=", 2.1, ConsoleControl.RightStickClick, ToggleSymbols),
            (LocalizationService.TranslateKey("ConsoleSearchKeySpace"), 3.8, ConsoleControl.Search, () => TextEntered?.Invoke(" ")),
            ("erase", 1.9, ConsoleControl.Context, () => BackspaceRequested?.Invoke()),
            (_submitLabel, 2.1, ConsoleControl.Menu, () => SubmitRequested?.Invoke())
        ]);
        _row = Math.Clamp(_row, 0, _rows.Count - 1);
        _column = Math.Clamp(_column, 0, _rows[_row].Count - 1);
        UpdateBadges();
        ShowFocus();
    }

    private void UpdateBadges()
    {
        var family = _playStation ? ControllerFamily.PlayStation : ControllerFamily.Xbox;
        foreach (var (tile, control) in _badgedKeys)
            tile.SetBadge(_showBadges ? ConsoleButtonGlyphs.Create(control, ConsoleInputMode.Gamepad, family, 18) : null);
    }

    private void AddRow(double widest, (string Label, double Span, ConsoleControl? Badge, Action Press)[] keys)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, KeyGap) };
        var row = new List<KeyboardKey>();
        static double WidthOf(double span) => span * KeySize + (span - 1) * KeyGap;
        var x = (widest - keys.Sum(key => WidthOf(key.Span) + KeyGap)) / 2;
        foreach (var (label, span, badge, press) in keys)
        {
            var width = WidthOf(span);
            var tile = new ConsoleSearchOverlay.SearchTile(width, KeySize - 6, 1.1, _focusBrush) { Margin = new Thickness(KeyGap / 2, 0, KeyGap / 2, 0) };
            tile.Face.Child = KeyLabel(label, span > 1);
            AutomationProperties.SetName(tile, label == "erase" ? LocalizationService.TranslateKey("ConsoleSearchKeyErase") : label);
            if (badge is { } control) _badgedKeys.Add((tile, control));
            int rowIndex = _rows.Count, columnIndex = row.Count;
            tile.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _selectKeyWithEnter = true;
                _row = rowIndex; _column = columnIndex;
                ShowFocus();
                Press();
            };
            panel.Children.Add(tile);
            row.Add(new KeyboardKey(tile, x + width / 2, press));
            x += width + KeyGap;
        }
        _board.Children.Add(panel);
        _rows.Add(row);
    }

    private static FrameworkElement KeyLabel(string label, bool wide)
    {
        if (label == "erase")
        {
            var glyph = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M9,4 H21 V18 H9 L3,11 Z M12,8 L17,14 M17,8 L12,14"),
                Width = 24, Height = 18, Stretch = Stretch.Uniform, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            glyph.SetResourceReference(Shape.StrokeProperty, "TextBrush");
            return glyph;
        }
        var text = new TextBlock
        {
            Text = label, FontSize = wide ? 17 : 22, FontWeight = wide && label is not ("#+=" or "abc") ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return text;
    }

    // ---- moving and pressing ----

    private void Move(ControllerAction direction)
    {
        var row = _row;
        var column = _column;
        if (direction == ControllerAction.Left) column = column > 0 ? column - 1 : _rows[row].Count - 1;   // (past an end, round to the other)
        else if (direction == ControllerAction.Right) column = column < _rows[row].Count - 1 ? column + 1 : 0;
        else
        {
            row += direction == ControllerAction.Up ? -1 : 1;
            if (row < 0 || row >= _rows.Count) return;
            var x = _rows[_row][_column].Center;
            column = 0;
            for (var index = 1; index < _rows[row].Count; index++)
                if (Math.Abs(_rows[row][index].Center - x) < Math.Abs(_rows[row][column].Center - x)) column = index;
        }
        _row = row; _column = column;
        ShowFocus();
    }

    private void Press()
    {
        var key = _rows[_row][_column];
        key.Tile.Pop();
        key.Press();
    }

    private void ShowFocus()
    {
        for (var row = 0; row < _rows.Count; row++)
            for (var column = 0; column < _rows[row].Count; column++)
                _rows[row][column].Tile.SetFocused(row == _row && column == _column, motion: true);
    }

    private void ToggleSymbols()
    {
        _symbols = !_symbols;
        _shifted = false;
        RenderKeyboard();
        LayoutChanged?.Invoke();
    }
}
