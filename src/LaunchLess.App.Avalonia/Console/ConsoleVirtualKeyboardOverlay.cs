using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Compact Windows-parity bottom-anchored on-screen keyboard for Console Browser and Stores.
/// Opens automatically when clicking or focusing a web input field or address bar, and types live.
/// </summary>
public sealed class ConsoleVirtualKeyboardOverlay : Border
{
    private const double KeySize = 54.0;
    private const double KeyGap = 6.0;
    private static readonly string[] LetterRows = ["1234567890", "qwertyuiop", "asdfghjkl'", "/zxcvbnm-."];
    private static readonly string[] SymbolRows = ["!\"·$%&/()=", "?¿¡^*¨Çç@#", "áéíóúñü€[]", "/{}<>|\\_+~"];

    private sealed record KeyEntry(Border Tile, double CenterX, Action Press);

    private readonly TextBlock _contextLabel;
    private readonly StackPanel _rowsHost;
    private readonly List<List<KeyEntry>> _rows = [];
    private int _row = 1;
    private int _column;
    private bool _shifted;
    private bool _symbols;
    private string _contextTitle = "Type on this page";
    private string _submitLabel = "Enter";

    public event Action<string>? TextEntered;
    public event Action? BackspaceRequested;
    public event Action? CursorLeftRequested;
    public event Action? CursorRightRequested;
    public event Action? SubmitRequested;
    public event Action? DismissRequested;

    public ConsoleVirtualKeyboardOverlay()
    {
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(12, 8, 12, 18);
        Padding = new Thickness(14, 10, 14, 10);
        Background = new SolidColorBrush(Color.FromRgb(6, 7, 10));
        BorderBrush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255));
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(3);

        _contextLabel = new TextBlock
        {
            Text = _contextTitle,
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.Parse("#EAECEF")),
            Margin = new Thickness(4, 0, 4, 10),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _rowsHost = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = KeyGap
        };

        var root = new StackPanel
        {
            Children =
            {
                _contextLabel,
                new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    Child = _rowsHost
                }
            }
        };
        Child = root;
        RebuildKeys();
    }

    public void Open(string contextTitle, string submitLabel = "Enter")
    {
        _contextTitle = string.IsNullOrWhiteSpace(contextTitle) ? "Type on this page" : contextTitle;
        _submitLabel = string.IsNullOrWhiteSpace(submitLabel) ? "Enter" : submitLabel;
        _contextLabel.Text = _contextTitle;
        _shifted = false;
        _symbols = false;
        _row = 1;
        _column = 0;
        RebuildKeys();
        IsVisible = true;
    }

    public void Close()
    {
        IsVisible = false;
    }

    public void ToggleShift()
    {
        _shifted = !_shifted;
        RebuildKeys();
    }

    public void ToggleSymbols()
    {
        _symbols = !_symbols;
        _shifted = false;
        RebuildKeys();
    }

    public bool HandleGamepad(GamepadNavigationAction action)
    {
        if (!IsVisible) return false;
        switch (action)
        {
            case GamepadNavigationAction.Up:
            case GamepadNavigationAction.Down:
            case GamepadNavigationAction.Left:
            case GamepadNavigationAction.Right:
                Move(action);
                return true;
            case GamepadNavigationAction.Play:
                PressSelected();
                return true;
            case GamepadNavigationAction.Back:
                DismissRequested?.Invoke();
                return true;
            case GamepadNavigationAction.Search:
                TextEntered?.Invoke(" ");
                return true;
            case GamepadNavigationAction.QuickMenu:
                BackspaceRequested?.Invoke();
                return true;
            case GamepadNavigationAction.PrevTab:
                CursorLeftRequested?.Invoke();
                return true;
            case GamepadNavigationAction.NextTab:
                CursorRightRequested?.Invoke();
                return true;
            case GamepadNavigationAction.PageUp:
                ToggleShift();
                return true;
            case GamepadNavigationAction.PageDown:
                SubmitRequested?.Invoke();
                return true;
            default:
                return false;
        }
    }

    public bool HandleKeyDown(KeyEventArgs e)
    {
        if (!IsVisible) return false;
        switch (e.Key)
        {
            case Key.Escape:
                DismissRequested?.Invoke();
                e.Handled = true;
                return true;
            case Key.CapsLock:
                ToggleShift();
                e.Handled = true;
                return true;
            default:
                return false;
        }
    }

    private void RebuildKeys()
    {
        _rowsHost.Children.Clear();
        _rows.Clear();
        var widest = 10 * (KeySize + KeyGap);

        foreach (var chars in _symbols ? SymbolRows : LetterRows)
        {
            AddRow(widest, chars.Select(ch =>
            {
                var text = (_shifted && !_symbols ? char.ToUpperInvariant(ch) : ch).ToString();
                return (Label: text, Span: 1.0, IsErase: false, Press: (Action)(() => TextEntered?.Invoke(text)));
            }).ToArray());
        }

        AddRow(widest,
        [
            (_symbols ? "abc" : "#+=", 2.1, false, ToggleSymbols),
            (Loc.T("ConsoleSearchKeySpace", "Space"), 3.8, false, () => TextEntered?.Invoke(" ")),
            ("erase", 1.9, true, () => BackspaceRequested?.Invoke()),
            (_submitLabel, 2.1, false, () => SubmitRequested?.Invoke())
        ]);

        _row = Math.Clamp(_row, 0, Math.Max(0, _rows.Count - 1));
        _column = Math.Clamp(_column, 0, Math.Max(0, _rows[_row].Count - 1));
        UpdateFocusVisuals();
    }

    private void AddRow(double widest, (string Label, double Span, bool IsErase, Action Press)[] keys)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = KeyGap
        };
        var rowEntries = new List<KeyEntry>();
        static double WidthOf(double span) => span * KeySize + (span - 1) * KeyGap;
        var totalWidth = keys.Sum(k => WidthOf(k.Span)) + Math.Max(0, keys.Length - 1) * KeyGap;
        var x = (widest - totalWidth) / 2.0;

        for (var i = 0; i < keys.Length; i++)
        {
            var spec = keys[i];
            var width = WidthOf(spec.Span);
            var rowIndex = _rows.Count;
            var colIndex = i;

            Control content;
            if (spec.IsErase)
            {
                content = ConsoleThemeHelper.MakeNormalizedIcon(
                    "M9,5 H21 V19 H9 L3,12 Z M12,9 L17,15 M17,9 L12,15",
                    22,
                    Brushes.White,
                    1.8);
            }
            else
            {
                content = new TextBlock
                {
                    Text = spec.Label,
                    FontSize = spec.Span > 1 ? 16 : 21,
                    FontWeight = spec.Span > 1 && spec.Label is not ("#+=" or "abc") ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var tile = new Border
            {
                Width = width,
                Height = KeySize - 4,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromRgb(22, 23, 27)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = content
            };

            tile.PointerEntered += (_, _) =>
            {
                _row = rowIndex;
                _column = colIndex;
                UpdateFocusVisuals();
            };
            tile.PointerPressed += (_, e) =>
            {
                _row = rowIndex;
                _column = colIndex;
                UpdateFocusVisuals();
                spec.Press();
                e.Handled = true;
            };

            panel.Children.Add(tile);
            rowEntries.Add(new KeyEntry(tile, x + width / 2.0, spec.Press));
            x += width + KeyGap;
        }

        _rowsHost.Children.Add(panel);
        _rows.Add(rowEntries);
    }

    private void Move(GamepadNavigationAction direction)
    {
        if (_rows.Count == 0) return;
        var row = _row;
        var col = _column;
        if (direction == GamepadNavigationAction.Left)
            col = col > 0 ? col - 1 : _rows[row].Count - 1;
        else if (direction == GamepadNavigationAction.Right)
            col = col < _rows[row].Count - 1 ? col + 1 : 0;
        else
        {
            row += direction == GamepadNavigationAction.Up ? -1 : 1;
            if (row < 0 || row >= _rows.Count) return;
            var currentX = _rows[_row][_column].CenterX;
            col = 0;
            for (var i = 1; i < _rows[row].Count; i++)
                if (Math.Abs(_rows[row][i].CenterX - currentX) < Math.Abs(_rows[row][col].CenterX - currentX))
                    col = i;
        }
        _row = row;
        _column = col;
        UpdateFocusVisuals();
    }

    private void PressSelected()
    {
        if (_row >= 0 && _row < _rows.Count && _column >= 0 && _column < _rows[_row].Count)
            _rows[_row][_column].Press();
    }

    private void UpdateFocusVisuals()
    {
        var focusedBg = new SolidColorBrush(Color.FromRgb(46, 48, 56));
        var idleBg = new SolidColorBrush(Color.FromRgb(22, 23, 27));
        var focusedBorder = new SolidColorBrush(Color.Parse("#D8DCE6"));
        var idleBorder = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255));

        for (var r = 0; r < _rows.Count; r++)
        {
            for (var c = 0; c < _rows[r].Count; c++)
            {
                var selected = r == _row && c == _column;
                var tile = _rows[r][c].Tile;
                tile.Background = selected ? focusedBg : idleBg;
                tile.BorderBrush = selected ? focusedBorder : idleBorder;
                tile.BorderThickness = new Thickness(selected ? 2 : 1);
            }
        }
    }
}
