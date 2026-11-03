using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

// Routes the virtual pointer to native browser chrome without moving the Windows cursor.
internal sealed class VirtualPointer
{
    private const double TextDragThresholdSquared = 4;
    private static readonly TimeSpan DoubleClickInterval = TimeSpan.FromMilliseconds(500);
    private FrameworkElement? _pressed;
    private TextBox? _pressedTextBox;
    private TextBox? _lastClickedTextBox;
    private Point _textPressPoint;
    private int _textSelectionAnchor, _lastClickedTextIndex = -1;
    private DateTime _lastTextClickUtc;
    private bool _textDragged, _selectAllOnPress;
    private bool _down;

    public bool IsSelectingText => _down && _pressedTextBox is not null;

    public bool Update(FrameworkElement surface, Point point, bool down)
    {
        var current = surface.InputHitTest(point) as DependencyObject;
        FrameworkElement? target = null;
        while (current is not null && current != surface)
        {
            if (current is ButtonBase or TextBox) { target = (FrameworkElement)current; break; }
            current = VisualTreeHelper.GetParent(current);
        }
        var handled = target is not null || _pressed is not null;
        if (down && !_down)
        {
            _pressed = target;
            target?.Focus();
            if (target is TextBox textBox)
            {
                var index = CharacterIndexAt(surface, textBox, point);
                var now = DateTime.UtcNow;
                var elapsed = now - _lastTextClickUtc;
                var isDoubleClick = _lastClickedTextBox == textBox && _lastClickedTextIndex == index
                    && elapsed >= TimeSpan.Zero && elapsed <= DoubleClickInterval;
                _pressedTextBox = textBox;
                _textSelectionAnchor = index;
                _textPressPoint = point;
                _textDragged = false;
                _selectAllOnPress = isDoubleClick;
                if (isDoubleClick) textBox.SelectAll();
                else { textBox.CaretIndex = index; textBox.SelectionLength = 0; }
            }
        }
        else if (down && _pressedTextBox is { } selectedTextBox)
            UpdateTextSelection(surface, selectedTextBox, point);
        if (!down && _down)
        {
            if (_pressed is ButtonBase button && button == target && button.IsEnabled)
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (_pressedTextBox is { } textBox)
            {
                UpdateTextSelection(surface, textBox, point);
                if (!_textDragged && !_selectAllOnPress)
                {
                    _lastClickedTextBox = textBox;
                    _lastClickedTextIndex = _textSelectionAnchor;
                    _lastTextClickUtc = DateTime.UtcNow;
                }
                else ClearLastTextClick();
            }
            _pressed = null;
            _pressedTextBox = null;
            _selectAllOnPress = false;
        }
        _down = down;
        return handled;
    }

    private void UpdateTextSelection(FrameworkElement surface, TextBox textBox, Point point)
    {
        var deltaX = point.X - _textPressPoint.X;
        var deltaY = point.Y - _textPressPoint.Y;
        if (!_textDragged && deltaX * deltaX + deltaY * deltaY <= TextDragThresholdSquared) return;
        _textDragged = true;
        _selectAllOnPress = false;
        var index = CharacterIndexAt(surface, textBox, point);
        textBox.Select(Math.Min(_textSelectionAnchor, index), Math.Abs(index - _textSelectionAnchor));
    }

    private static int CharacterIndexAt(FrameworkElement surface, TextBox textBox, Point point)
    {
        var localPoint = surface.TranslatePoint(point, textBox);
        return Math.Clamp(textBox.GetCharacterIndexFromPoint(localPoint, snapToText: true), 0, textBox.Text.Length);
    }

    private void ClearLastTextClick() { _lastClickedTextBox = null; _lastClickedTextIndex = -1; _lastTextClickUtc = default; }

    public void Reset()
    {
        _pressed = null; _pressedTextBox = null; _down = false; _textDragged = false; _selectAllOnPress = false; ClearLastTextClick();
    }
}
