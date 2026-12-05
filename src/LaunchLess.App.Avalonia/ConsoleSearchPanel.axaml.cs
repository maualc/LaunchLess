using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class ConsoleSearchPanel : UserControl
{
    private readonly List<Button[]> _rows = [];
    private readonly List<Grid> _symbolRows = [];
    private readonly List<(Button Button, char Character)> _letters = [];
    private readonly TextBox _query;
    private int _row;
    private int _column;
    private int _rowCount;
    private bool _upper = true;

    public ConsoleSearchPanel()
    {
        AvaloniaXamlLoader.Load(this);
        _query = this.FindControl<TextBox>("QueryBox")!;
        _query.KeyDown += QueryKeyDown;
        AddRow("1234567890".Select(key => (key.ToString(), (Action)(() => Append(key)))));
        AddLetters("QWERTYUIOP");
        AddLetters("ASDFGHJKL");
        AddLetters("ZXCVBNM");
        AddRow([("Space", () => Append(' ')), ("Backspace", DeleteLastCharacter), ("Clear", () => _query.Text = ""),
            ("Cancel", () => Submit(null)), ("Apply", () => Submit(_query.Text ?? "")), ("Shift", ToggleCase)]);
        foreach (var symbols in new[] { "!@#$%^&*()-_", "=+[]{}|\\;:'", "\",.<>/?~" })
            _symbolRows.Add(AddRow(symbols.Select(key => (key.ToString(), (Action)(() => Append(key))))));
    }

    internal event Action<string?>? Closed;

    internal void Open(string text, string prompt = "Search library", int maxLength = 256, bool password = false, bool extended = false)
    {
        this.FindControl<TextBlock>("PromptText")!.Text = prompt;
        AutomationProperties.SetName(_query, prompt);
        _query.MaxLength = maxLength;
        _query.PasswordChar = password ? '●' : '\0';
        _query.Text = text;
        _rowCount = extended ? _rows.Count : _rows.Count - _symbolRows.Count;
        foreach (var row in _symbolRows) row.IsVisible = extended;
        if (_upper == extended) ToggleCase();
        IsVisible = true;
        _row = 1;
        _column = 0;
        _rows[_row][_column].Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Up: _row = Math.Max(0, _row - 1); break;
            case GamepadNavigationAction.Down: _row = Math.Min(_rowCount - 1, _row + 1); break;
            case GamepadNavigationAction.Left: _column = Math.Max(0, _column - 1); break;
            case GamepadNavigationAction.Right: _column = Math.Min(_rows[_row].Length - 1, _column + 1); break;
            case GamepadNavigationAction.Play:
                _rows[_row][_column].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return;
            case GamepadNavigationAction.Back:
            case GamepadNavigationAction.Search:
                Submit(null);
                return;
            case GamepadNavigationAction.ToggleConsole:
                ToggleCase();
                return;
        }
        _column = Math.Min(_column, _rows[_row].Length - 1);
        _rows[_row][_column].Focus();
    }

    private void AddLetters(string letters)
    {
        AddRow(letters.Select(key => (key.ToString(), (Action)(() => Append(_upper ? key : char.ToLowerInvariant(key))))));
        _letters.AddRange(_rows[^1].Zip(letters));
    }

    private void ToggleCase()
    {
        _upper = !_upper;
        foreach (var (button, character) in _letters)
            button.Content = (_upper ? character : char.ToLowerInvariant(character)).ToString();
    }

    private Grid AddRow(IEnumerable<(string Label, Action Press)> keys)
    {
        var row = _rows.Count;
        var keyboard = this.FindControl<StackPanel>("KeyboardRows")!;
        var buttons = keys.Select((key, column) =>
        {
            var button = new Button { Content = key.Label, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.GotFocus += (_, _) => { _row = row; _column = column; };
            button.Click += (_, _) => key.Press();
            return button;
        }).ToArray();
        var grid = new Grid { ColumnSpacing = 5, ColumnDefinitions = new(string.Join(',', buttons.Select(_ => "*"))) };
        for (var index = 0; index < buttons.Length; index++)
        {
            Grid.SetColumn(buttons[index], index);
            buttons[index].HorizontalAlignment = HorizontalAlignment.Stretch;
            grid.Children.Add(buttons[index]);
        }
        keyboard.Children.Add(grid);
        _rows.Add(buttons);
        return grid;
    }

    private void Append(char character)
    {
        if ((_query.Text?.Length ?? 0) < _query.MaxLength) _query.Text += character;
    }

    private void DeleteLastCharacter()
    {
        if (_query.Text is not { Length: > 0 } text) return;
        var count = Rune.DecodeLastFromUtf16(text.AsSpan(), out _, out var consumed) == System.Buffers.OperationStatus.Done ? consumed : 1;
        _query.Text = text[..^count];
    }

    private void QueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Submit(_query.Text ?? "");
    }

    private void Submit(string? value)
    {
        if (_query.PasswordChar != '\0') _query.Clear();
        Closed?.Invoke(value);
    }
}
