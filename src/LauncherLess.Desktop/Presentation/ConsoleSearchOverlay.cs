using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;

namespace LauncherLess.Desktop.Presentation;

// One match of a search: its tile and what choosing it does.
internal sealed record ConsoleSearchHit(string Title, double Width, double Height, Func<FrameworkElement> Build, Action Open);

// What a search looks for: the words around the field and the matches for a query. Without Find the field filters a list
// instead: Open hands the typed text to Submit.
internal sealed class ConsoleSearchOptions
{
    public string Title { get; init; } = "";
    public string Placeholder { get; init; } = "";
    public string EmptyNote { get; init; } = "";
    public string NoneNote { get; init; } = "";
    public string InitialText { get; init; } = "";
    public string DoneLabel { get; init; } = "";
    public int MaxResults { get; init; } = 8;
    public Func<string, IReadOnlyList<ConsoleSearchHit>>? Find { get; init; }
    public Action<string>? Submit { get; init; }
    // (with bands: the matches of each kind in a column on the right, the suggested searches under the field, and the
    // searches that led somewhere remembered)
    public Func<string, IReadOnlyList<ConsoleSearchBand>>? FindBands { get; init; }
    public Func<string, ConsoleSearchSuggestions>? Suggest { get; init; }
    public Action<string>? Remember { get; init; }
    public Action<string>? Forget { get; init; }
}

// The search of Console: the field and the matches over a blurred, darkened copy of the screen, and below them an on-screen
// keyboard. The pad moves over the keys (rows wrap at the ends) and up into the matches; A presses, X erases, Y types a
// space, Menu opens the first match and B closes. A physical keyboard types straight into the field.
internal sealed partial class ConsoleSearchOverlay : Grid
{
    public const string OverlayTag = "console-search";
    private static readonly string[] Rows = ["1234567890", "qwertyuiop", "asdfghjkl'", "zxcvbnm-."];
    private const int MaxLength = 30;
    private const double KeySize = 70, KeyGap = 10;

    private readonly ConsoleSearchOptions _options;
    private readonly bool _motion;
    private readonly Image _backdrop = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly BlurEffect _blur = new() { Radius = 0, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
    private readonly Border _scrim = new() { Background = Brushes.Black, IsHitTestVisible = false };
    private readonly Grid _content = new();
    private readonly StackPanel _letters = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _field;
    private readonly Rectangle _caret;
    private readonly TextBlock _placeholder;
    private readonly StackPanel _resultsPanel = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _resultsNote = new() { FontSize = 19, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 760 };
    private readonly TextBlock _resultTitle = new() { FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 900 };
    private readonly StackPanel _board = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };
    private readonly DockPanel _prompts = new() { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(46, 0, 46, 30), LastChildFill = false };
    private readonly List<List<SearchTile>> _keys = [];
    private readonly List<List<string>> _values = [];
    private readonly List<List<double>> _centers = [];
    private readonly List<(SearchTile Tile, ConsoleControl Control)> _badgedKeys = [];
    private readonly List<SearchTile> _resultTiles = [];
    private readonly List<ConsoleSearchHit> _results = [];
    private readonly DispatcherTimer _later = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private Brush _focusBrush;
    private string _query = "";
    private int _row = 1, _column, _result = -1;
    private bool _closing;
    private bool _selectKeyWithEnter;

    public event Action<UiSound>? SoundRequested;
    public event Action? CloseRequested;

    public ConsoleSearchOverlay(ConsoleSearchOptions options, ImageSource? backdrop, Brush focusBrush, bool motion)
    {
        _options = options;
        _motion = motion;
        _focusBrush = focusBrush;
        Tag = OverlayTag;
        Focusable = true;
        FocusVisualStyle = null;
        Background = Brushes.Transparent;
        AutomationProperties.SetName(this, options.Title);

        // what was on the screen, blurred and darkened behind the search
        _backdrop.Source = backdrop;
        _backdrop.Effect = _blur;
        _backdrop.RenderTransformOrigin = new Point(.5, .5);
        _backdrop.RenderTransform = new ScaleTransform(1.06, 1.06);   // (the blur fades at the edges: they stay outside the screen)
        Children.Add(_backdrop);
        Children.Add(_scrim);

        var layout = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 70, 0, 0) };
        var title = new TextBlock { Text = options.Title, FontSize = 40, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 24) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        layout.Children.Add(title);

        // the field: the typed letters rise in one by one after a magnifier, with a blinking caret
        _caret = new Rectangle { Width = 2, Height = 30, Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _caret.SetResourceReference(Shape.FillProperty, "AccentBrush");
        _caret.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            RepeatBehavior = RepeatBehavior.Forever, Duration = TimeSpan.FromMilliseconds(1100),
            KeyFrames = { new DiscreteDoubleKeyFrame(1, KeyTime.FromPercent(0)), new DiscreteDoubleKeyFrame(0, KeyTime.FromPercent(.55)) }
        });
        Unloaded += (_, _) => _caret.BeginAnimation(OpacityProperty, null);
        var magnifier = ControllerIcons.Create("Buscar", 22);
        magnifier.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
        magnifier.VerticalAlignment = VerticalAlignment.Center;
        magnifier.Margin = new Thickness(0, 0, 14, 0);
        var typed = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        typed.Children.Add(magnifier);
        typed.Children.Add(_letters);
        typed.Children.Add(_caret);
        var line = new Grid { Margin = new Thickness(24, 0, 24, 0), ClipToBounds = true };
        line.Children.Add(typed);
        _placeholder = new TextBlock { Text = options.Placeholder, FontSize = 24, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(41, 0, 0, 0), IsHitTestVisible = false };
        _placeholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        line.Children.Add(_placeholder);
        _field = new Border { Width = 780, Height = 68, CornerRadius = new CornerRadius(6), Child = line, HorizontalAlignment = HorizontalAlignment.Center, BorderThickness = new Thickness(2) };
        _field.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        _field.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        layout.Children.Add(_field);

        // the matches, or a note while there are none (with bands: the suggested searches)
        var resultsArea = new Grid { Height = 250, Margin = new Thickness(0, 26, 0, 0) };
        resultsArea.Children.Add(_resultsPanel);
        _resultsNote.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        resultsArea.Children.Add(_resultsNote);
        _resultTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        resultsArea.Children.Add(_resultTitle);
        if (!Banded) layout.Children.Add(resultsArea);

        BuildKeyboard();
        layout.Children.Add(_board);
        var whole = Banded ? BuildBandedLayout(layout, title, layout.Children.IndexOf(_board)) : layout;

        // (on a small window the whole search shrinks to fit above the hints)
        var fit = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = whole, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 0, 16, 84) };
        _content.Children.Add(fit);
        _content.Children.Add(_prompts);
        Children.Add(_content);

        _later.Tick += (_, _) => { _later.Stop(); Search(); };
        foreach (var character in options.InitialText.Take(MaxLength)) AddLetter(character, animate: false);
        UpdatePlaceholder();
        Search();
        Loaded += (_, _) => Appear();
    }

    public string Query => _query;

    public void SetFocusBrush(Brush brush)
    {
        _focusBrush = brush;
        foreach (var tile in _keys.SelectMany(row => row).Concat(_resultTiles).Concat(BandedTiles)) tile.SetRingBrush(brush);
    }

    // The hints along the bottom and the buttons on the keys follow the device in use.
    public void SetPrompts(IEnumerable<FrameworkElement> left, IEnumerable<FrameworkElement> right, Func<ConsoleControl, FrameworkElement?> badge)
    {
        _prompts.Children.Clear();
        var leftRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var element in left) leftRow.Children.Add(element);
        var rightRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var element in right) rightRow.Children.Add(element);
        DockPanel.SetDock(leftRow, Dock.Left);
        DockPanel.SetDock(rightRow, Dock.Right);
        _prompts.Children.Add(leftRow);
        _prompts.Children.Add(rightRow);
        foreach (var (tile, control) in _badgedKeys) tile.SetBadge(badge(control));
    }

    // The matches again (the list they come from finished loading or changed).
    public void Refresh() => Search();

    // ---- typing ----

    public void TypeFromKeyboard(string text)
    {
        if (text.Any(character => !char.IsControl(character))) _selectKeyWithEnter = false;
        Type(text);
    }

    public void Type(string text)
    {
        var typedAny = false;
        foreach (var character in text)
        {
            if (char.IsControl(character)) continue;
            if (_query.Length >= MaxLength) { Shake(); break; }
            if (character == ' ' && (_query.Length == 0 || _query.EndsWith(' '))) continue;
            AddLetter(character, _motion);
            typedAny = true;
        }
        if (!typedAny) return;
        SoundRequested?.Invoke(UiSound.Key);
        Changed();
    }

    public void Erase()
    {
        if (_query.Length == 0) { Shake(); return; }
        _query = _query[..^1];
        _letters.Children.RemoveAt(_letters.Children.Count - 1);
        SoundRequested?.Invoke(UiSound.Key);
        Changed();
    }

    private void AddLetter(char character, bool animate)
    {
        _query += character;
        var letter = new TextBlock { Text = character.ToString(), FontSize = 28, VerticalAlignment = VerticalAlignment.Center };
        letter.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _letters.Children.Add(letter);
        if (animate) Rise(letter, 0, 6, 160);
    }

    private void Changed()
    {
        UpdatePlaceholder();
        _later.Stop();
        _later.Start();
    }

    private void UpdatePlaceholder() => _placeholder.Visibility = _query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---- the matches ----

    private void Search()
    {
        if (Banded) { SearchBanded(); return; }
        _results.Clear();
        _resultTiles.Clear();
        _resultsPanel.Children.Clear();
        _result = -1;
        var query = _query.Trim();
        if (_options.Find is { } find && query.Length > 0)
        {
            try { _results.AddRange(find(query).Take(_options.MaxResults)); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException) { }
        }
        for (var index = 0; index < _results.Count; index++)
        {
            var hit = _results[index];
            var tile = new SearchTile(hit.Width, hit.Height, 1.06, _focusBrush) { Margin = new Thickness(8, 0, 8, 0) };
            tile.Face.Child = hit.Build();
            AutomationProperties.SetName(tile, hit.Title);
            var position = index;
            tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; Open(position); };
            _resultsPanel.Children.Add(tile);
            _resultTiles.Add(tile);
            Rise(tile, index * 30, 10, 220);
        }
        _resultsNote.Text = _options.Find is null ? _options.EmptyNote
            : query.Length == 0 ? _options.EmptyNote
            : _results.Count == 0 ? _options.NoneNote : "";
        _resultsNote.Visibility = _resultsNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowFocus();
    }

    private void Open(int index)
    {
        if (_options.Find is null)
        {
            SoundRequested?.Invoke(UiSound.Confirm);
            _options.Submit?.Invoke(_query.Trim());
            return;
        }
        if (index < 0 || index >= _results.Count) { Shake(); return; }
        SoundRequested?.Invoke(UiSound.Confirm);
        _results[index].Open();
    }

    // Open on the keyboard: the first match of what was typed.
    private void OpenFirst()
    {
        if (_later.IsEnabled)
        {
            _later.Stop();
            Search();
        }
        if (Banded) { OpenFirstBandHit(); return; }
        Open(0);
    }

    // ---- the keyboard ----

    private void BuildKeyboard()
    {
        var allRows = Rows.Select(row => row.Select(character => character.ToString()).ToList()).ToList();
        allRows.Add(["space", "erase", "done"]);
        var widest = Rows.Max(row => row.Length) * (KeySize + KeyGap);
        foreach (var values in allRows)
        {
            var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, KeyGap) };
            var rowKeys = new List<SearchTile>();
            var rowCenters = new List<double>();
            var x = (widest - values.Sum(value => KeyWidth(value) + KeyGap)) / 2;
            foreach (var value in values)
            {
                var width = KeyWidth(value);
                var key = new SearchTile(width, KeySize - 6, 1.1, _focusBrush) { Margin = new Thickness(KeyGap / 2, 0, KeyGap / 2, 0) };
                key.Face.Child = KeyLabel(value);
                AutomationProperties.SetName(key, KeyName(value));
                var row = _keys.Count; var column = rowKeys.Count;
                key.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    _selectKeyWithEnter = true;
                    _result = -1; _zone = Zone.Keys; _row = row; _column = column;
                    ShowFocus();
                    Press();
                };
                if (value == "space") _badgedKeys.Add((key, ConsoleControl.Search));
                else if (value == "erase") _badgedKeys.Add((key, ConsoleControl.Context));
                else if (value == "done") _badgedKeys.Add((key, ConsoleControl.Menu));
                rowPanel.Children.Add(key);
                rowKeys.Add(key);
                rowCenters.Add(x + width / 2);
                x += width + KeyGap;
            }
            _board.Children.Add(rowPanel);
            Rise(rowPanel, 80 + (_board.Children.Count - 1) * 45, 14, 260);   // (the rows come up one after another)
            _keys.Add(rowKeys);
            _values.Add(values);
            _centers.Add(rowCenters);
        }
    }

    private static double KeyWidth(string value) => value == "space" ? KeySize * 4.4 : value.Length > 1 ? KeySize * 2.1 : KeySize;

    private FrameworkElement KeyLabel(string value)
    {
        if (value == "erase")
        {
            var glyph = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M9,4 H21 V18 H9 L3,11 Z M12,8 L17,14 M17,8 L12,14"),
                Width = 26, Height = 20, Stretch = Stretch.Uniform, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            glyph.SetResourceReference(Shape.StrokeProperty, "TextBrush");
            return glyph;
        }
        var text = new TextBlock
        {
            Text = value switch
            {
                "space" => LocalizationService.TranslateKey("ConsoleSearchKeySpace"),
                "done" => _options.DoneLabel,
                _ => value
            },
            FontSize = value.Length == 1 ? 24 : 19,
            FontWeight = value == "done" ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return text;
    }

    private string KeyName(string value) => value switch
    {
        "space" => LocalizationService.TranslateKey("ConsoleSearchKeySpace"),
        "erase" => LocalizationService.TranslateKey("ConsoleSearchKeyErase"),
        "done" => _options.DoneLabel,
        _ => value
    };

    private void Press()
    {
        var value = _values[_row][_column];
        Pop(_keys[_row][_column]);
        switch (value)
        {
            case "done": OpenFirst(); break;
            case "erase": Erase(); break;
            case "space": Type(" "); break;
            default: Type(value); break;
        }
    }

    // ---- moving ----

    private void Move(ControllerAction direction)
    {
        if (Banded && MoveBanded(direction)) return;
        if (_result >= 0)
        {
            if (direction == ControllerAction.Down) { _result = -1; _row = 0; Moved(); return; }
            if (direction == ControllerAction.Up) return;
            var next = _result + (direction == ControllerAction.Right ? 1 : -1);
            if (next < 0 || next >= _resultTiles.Count) return;
            _result = next;
            Moved();
            return;
        }
        int row = _row, column = _column;
        if (direction == ControllerAction.Left) column = column > 0 ? column - 1 : _keys[row].Count - 1;   // (past an end, round to the other)
        else if (direction == ControllerAction.Right) column = column < _keys[row].Count - 1 ? column + 1 : 0;
        else
        {
            row += direction == ControllerAction.Up ? -1 : 1;
            if (row < 0)
            {
                if (_resultTiles.Count == 0) return;
                _result = 0;   // up from the top row: into the matches
                Moved();
                return;
            }
            if (row >= _keys.Count) return;
            var x = _centers[_row][_column];
            column = 0;
            for (var index = 1; index < _centers[row].Count; index++)
                if (Math.Abs(_centers[row][index] - x) < Math.Abs(_centers[row][column] - x)) column = index;
        }
        _row = row; _column = column;
        Moved();
    }

    private void Moved()
    {
        SoundRequested?.Invoke(UiSound.Navigate);
        ShowFocus();
    }

    private void ShowFocus()
    {
        for (var row = 0; row < _keys.Count; row++)
            for (var column = 0; column < _keys[row].Count; column++)
                _keys[row][column].SetFocused(_zone == Zone.Keys && _result < 0 && row == _row && column == _column, _motion);
        for (var index = 0; index < _resultTiles.Count; index++) _resultTiles[index].SetFocused(index == _result, _motion);
        _resultTitle.Text = _result >= 0 && _result < _results.Count ? _results[_result].Title : "";
        ShowBandedFocus();
    }

    // ---- input ----

    public bool HandleAction(ControllerAction action)
    {
        if (_closing) return true;
        switch (action)
        {
            case ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right: Move(action); return true;
            case ControllerAction.Back: CloseRequested?.Invoke(); return true;
            case ControllerAction.Context: Erase(); return true;
            case ControllerAction.Search:
                if (CanForget) ForgetFocused();
                else Type(" ");
                return true;
            case ControllerAction.Menu: OpenFirst(); return true;
            case ControllerAction.Confirm:
                if (Banded) ConfirmBanded();
                else if (_result >= 0) Open(_result);
                else Press();
                return true;
            default: return true;   // (nothing behind the search reacts while it is open)
        }
    }

    // A physical keyboard: letters arrive as text; these keys move, erase, open and close.
    public bool HandleKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Escape: CloseRequested?.Invoke(); break;
            case Key.Back: _selectKeyWithEnter = false; Erase(); break;
            case Key.Delete when CanForget: ForgetFocused(); break;
            case Key.Enter: HandleAction(_selectKeyWithEnter ? ControllerAction.Confirm : ControllerAction.Menu); break;
            case Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab:
                _selectKeyWithEnter = true;
                Move(key switch
                {
                    Key.Up => ControllerAction.Up,
                    Key.Down => ControllerAction.Down,
                    Key.Left => ControllerAction.Left,
                    Key.Tab when System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) => ControllerAction.Left,
                    _ => ControllerAction.Right
                });
                break;
            default: return false;
        }
        e.Handled = true;
        return true;
    }

    // ---- appearing and leaving ----

    private void Appear()
    {
        if (!_motion)
        {
            _blur.Radius = 28; _scrim.Opacity = .72;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(0, 28, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        _scrim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, .72, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        Rise(_content, 0, 18, 280);
    }

    public void Close(Action removed)
    {
        if (_closing) return;
        _closing = true;
        _later.Stop();
        _caret.BeginAnimation(OpacityProperty, null);
        IsHitTestVisible = false;
        if (!_motion) { removed(); return; }
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        _blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        _scrim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        fade.Completed += (_, _) => removed();
        _content.BeginAnimation(OpacityProperty, fade);
        _backdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)));
    }

    // ---- motion ----

    private void Rise(UIElement element, int delay, double from, int milliseconds)
    {
        if (!_motion) return;
        element.Opacity = 0;
        var begin = TimeSpan.FromMilliseconds(delay);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(milliseconds)) { BeginTime = begin, EasingFunction = ease });
        TranslateTransform shift;
        if (element is SearchTile tile) shift = tile.Shift;
        else { shift = new TranslateTransform(); element.RenderTransform = shift; }
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(milliseconds)) { BeginTime = begin, EasingFunction = ease });
    }

    private void Pop(SearchTile tile)
    {
        if (!_motion) return;
        tile.Pop();
    }

    // "Nothing there": the field's border flashes once.
    private void Shake()
    {
        if (!_motion) return;
        var shift = new TranslateTransform();
        _field.RenderTransform = shift;
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(240),
            KeyFrames =
            {
                new LinearDoubleKeyFrame(-7, KeyTime.FromPercent(.2)), new LinearDoubleKeyFrame(6, KeyTime.FromPercent(.45)),
                new LinearDoubleKeyFrame(-3, KeyTime.FromPercent(.7)), new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
            }
        });
    }

    // A key or a match: a raised face that grows a little and shows a ring of the focus color while it has the focus.
    // (also the key of the on-screen keyboards of the browser and the stores)
    internal sealed class SearchTile : Grid
    {
        private readonly Border _ring;
        private readonly Grid _badgeHost = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 5, 0), IsHitTestVisible = false };
        private readonly ScaleTransform _scale = new(1, 1);
        public TranslateTransform Shift { get; } = new();
        private readonly double _focusScale;
        private bool _focused;
        public Border Face { get; }

        public SearchTile(double width, double height, double focusScale, Brush ringBrush)
        {
            _focusScale = focusScale;
            Width = width; Height = height;
            Cursor = Cursors.Hand;
            RenderTransformOrigin = new Point(.5, .5);
            RenderTransform = new TransformGroup { Children = { _scale, Shift } };
            Face = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), ClipToBounds = true };
            Face.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            Face.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            Face.SizeChanged += (_, e) => Face.Clip = new RectangleGeometry(new Rect(e.NewSize), 6, 6);
            _ring = new Border { CornerRadius = new CornerRadius(9), Margin = new Thickness(-4), BorderThickness = new Thickness(3), BorderBrush = ringBrush, Opacity = 0, IsHitTestVisible = false };
            Children.Add(Face);
            Children.Add(_badgeHost);
            Children.Add(_ring);
            MouseEnter += (_, _) => { if (!_focused) Face.SetResourceReference(Border.BackgroundProperty, "HoverBrush"); };
            MouseLeave += (_, _) => { if (!_focused) Face.SetResourceReference(Border.BackgroundProperty, "RaisedBrush"); };
        }

        public void SetRingBrush(Brush brush) => _ring.BorderBrush = brush;

        public void SetBadge(FrameworkElement? badge)
        {
            _badgeHost.Children.Clear();
            if (badge is null) return;
            badge.HorizontalAlignment = HorizontalAlignment.Right;
            badge.VerticalAlignment = VerticalAlignment.Top;
            _badgeHost.Children.Add(badge);
        }

        public void SetFocused(bool focused, bool motion)
        {
            if (focused == _focused) return;
            _focused = focused;
            Panel.SetZIndex(this, focused ? 1 : 0);
            Face.SetResourceReference(Border.BackgroundProperty, focused ? "SelectedBrush" : IsMouseOver ? "HoverBrush" : "RaisedBrush");
            var scale = focused ? _focusScale : 1;
            if (!motion)
            {
                _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null); _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                _scale.ScaleX = _scale.ScaleY = scale; _ring.BeginAnimation(OpacityProperty, null); _ring.Opacity = focused ? 1 : 0;
                return;
            }
            var duration = TimeSpan.FromMilliseconds(focused ? 200 : 160);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });
            _ring.BeginAnimation(OpacityProperty, new DoubleAnimation(focused ? 1 : 0, TimeSpan.FromMilliseconds(focused ? 180 : 140)));
        }

        public void Pop()
        {
            var settle = _focused ? _focusScale : 1;
            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.86 * settle, settle, duration) { EasingFunction = ease });
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.86 * settle, settle, duration) { EasingFunction = ease });
        }
    }
}
