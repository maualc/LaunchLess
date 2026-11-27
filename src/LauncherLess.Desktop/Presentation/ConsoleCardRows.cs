using LauncherLess.Desktop.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace LauncherLess.Desktop.Presentation;

public enum ConsoleCardMove { None, Moved, UpOutOfTop }

// Rows of cards that show two at a time, as the pages of Console's Home panels draw them. The page lays the rows one under the
// other and slides them: sideways, one row at a time, to keep the focused card in view (the next card stays in view too), and
// up or down only when the focus leaves the two rows that show. The cards are buttons, so the focus frame, the mouse and the
// keyboard keep working; this keeps where each card is and what moves.
internal sealed class ConsoleCardRows
{
    internal sealed class Row(string key, string title)
    {
        public string Key { get; } = key;
        public string Title { get; } = title;
        public List<Button> Cards { get; } = [];
        public TranslateTransform Shift { get; } = new();
        public int FirstColumn { get; set; }
        // cards of the row are out of sight at its left / at its right
        public bool HiddenLeft { get; set; }
        public bool HiddenRight { get; set; }
        public Rectangle? LeftFade { get; set; }
        public Rectangle? RightFade { get; set; }
        public Canvas? Lane { get; set; }
        public double LaneWidth { get; set; }
    }

    // What a row takes besides its cards: the room under the lane and the gap to the next row (the heading and the caption are the page's).
    public const double LaneClearance = 14;
    public const double RowGap = 18;

    // The height of the cards, so that the rows shown fit in full and the heading and the top of the cards of the next row peek in
    // under them: a page that shows a row less tells there is more below. `peek` is the share of the next row's cards that shows.
    public static double CardHeightFor(double rowsHeight, int rowsShown, double headingHeight, double captionHeight,
        double minimum, double maximum, double peek = .4)
    {
        var extra = headingHeight + captionHeight + LaneClearance + RowGap;
        return Math.Clamp((rowsHeight - rowsShown * extra - headingHeight) / (rowsShown + peek), minimum, maximum);
    }

    public static double PitchFor(double cardHeight, double headingHeight, double captionHeight) =>
        cardHeight + headingHeight + captionHeight + LaneClearance + RowGap;

    private Grid? _bottomFadeHost;
    private double _bottomFadeHeight;

    private readonly Dictionary<Button, (int Row, int Column)> _at = [];

    public List<Row> Rows { get; } = [];
    public TranslateTransform PageShift { get; } = new();
    public int FirstRow { get; private set; }
    // rows are out of sight under the ones that show, and the fade at the bottom of the page that tells so
    public bool HiddenBelow { get; private set; }
    public Rectangle? BottomFade { get; private set; }
    // the height of one row, the width of one card with its gap, and the margin at both sides where the cards fade out
    public double Pitch { get; set; }
    public double ItemPitch { get; set; }
    public double Edge { get; set; }
    public double Gap { get; set; }
    public int RowsShown { get; set; } = 2;
    public double EstimatedWidth { get; set; }
    public Func<double>? HostWidth { get; set; }
    public Func<bool> MotionEnabled { get; set; } = () => true;
    public Action<int>? Follow { get; set; }

    public int Count => _at.Count;
    public IEnumerable<Button> AllCards => _at.Keys;

    public void Clear()
    {
        Rows.Clear();
        _at.Clear();
        if (_bottomFadeHost is not null) _bottomFadeHost.OpacityMask = null;
        _bottomFadeHost = null;
        _bottomFadeHeight = 0;
        BottomFade = null;
        HiddenBelow = false;
        PageShift.BeginAnimation(TranslateTransform.YProperty, null);
        PageShift.Y = 0;
        FirstRow = 0;
    }

    public Row AddRow(string key, string title)
    {
        var row = new Row(key, title);
        Rows.Add(row);
        return row;
    }

    public void Add(Row row, Button card)
    {
        _at[card] = (Rows.IndexOf(row), row.Cards.Count);
        row.Cards.Add(card);
    }

    // Seamless alpha dissolve at each end of a row's lane, so cards fade into the background without a hard edge cut.
    public void AddEdgeFades(Canvas lane, Row row, double width, double height)
    {
        var left = new Rectangle { Width = Edge, Height = height, Fill = Brushes.Transparent, IsHitTestVisible = false, Opacity = 0 };
        var right = new Rectangle { Width = Edge, Height = height, Fill = Brushes.Transparent, IsHitTestVisible = false, Opacity = 0 };
        Canvas.SetLeft(right, Math.Max(0, width - Edge));
        lane.Children.Add(left);
        lane.Children.Add(right);
        row.LeftFade = left;
        row.RightFade = right;
        row.Lane = lane;
        row.LaneWidth = width;
        UpdateLaneMask(row);
    }

    // Seamless alpha dissolve at the bottom of the page, over the top of the next row that peeks in.
    public void AddBottomFade(Grid host, double height)
    {
        _bottomFadeHost = host;
        _bottomFadeHeight = Math.Max(48, height);
        BottomFade = new Rectangle
        {
            Height = _bottomFadeHeight, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false, Opacity = 0,
            Fill = Brushes.Transparent
        };
        host.Children.Add(BottomFade);
        host.SizeChanged += (_, _) => UpdateBottomMask();
        UpdateBottomMask();
    }

    private void UpdateBottomMask()
    {
        if (_bottomFadeHost is null) return;
        if (!HiddenBelow)
        {
            _bottomFadeHost.OpacityMask = null;
            return;
        }
        var hostHeight = _bottomFadeHost.ActualHeight > 0 ? _bottomFadeHost.ActualHeight : Math.Max(200, Pitch * (RowsShown + .5));
        var fadeFraction = Math.Clamp(_bottomFadeHeight / hostHeight, .12, .45);
        var start = Math.Clamp(1d - fadeFraction, 0d, 1d);
        var mid = Math.Clamp(1d - fadeFraction * .45, start, 1d);
        var mask = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.White, 0),
            new(Colors.White, start),
            new(Color.FromArgb(140, 255, 255, 255), mid),
            new(Color.FromArgb(0, 255, 255, 255), 1)
        }, new Point(0, 0), new Point(0, 1));
        mask.Freeze();
        _bottomFadeHost.OpacityMask = mask;
    }

    private void UpdateLaneMask(Row row)
    {
        if (row.Lane is null) return;
        if (!row.HiddenLeft && !row.HiddenRight)
        {
            row.Lane.OpacityMask = null;
            return;
        }
        var laneWidth = Math.Max(Edge * 2.5, row.LaneWidth);
        var edgeFrac = Math.Clamp((Edge * 1.15) / laneWidth, .04, .25);
        var stops = new GradientStopCollection();
        if (row.HiddenLeft)
        {
            stops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0));
            stops.Add(new GradientStop(Color.FromArgb(140, 255, 255, 255), edgeFrac * .45));
            stops.Add(new GradientStop(Colors.White, edgeFrac));
        }
        else
        {
            stops.Add(new GradientStop(Colors.White, 0));
        }
        if (row.HiddenRight)
        {
            stops.Add(new GradientStop(Colors.White, 1d - edgeFrac));
            stops.Add(new GradientStop(Color.FromArgb(140, 255, 255, 255), 1d - edgeFrac * .45));
            stops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
        }
        else
        {
            stops.Add(new GradientStop(Colors.White, 1));
        }
        var mask = new LinearGradientBrush(stops, new Point(0, 0), new Point(1, 0));
        mask.Freeze();
        row.Lane.OpacityMask = mask;
    }

    private void RefreshBelow(bool animate)
    {
        HiddenBelow = FirstRow + RowsShown < Rows.Count;
        Fade(BottomFade, HiddenBelow, animate);
        UpdateBottomMask();
    }

    // Shows or hides the fades of a row by what is out of sight at each of its sides.
    private void RefreshEdges(Row row, bool animate)
    {
        row.HiddenLeft = row.FirstColumn > 0;
        row.HiddenRight = row.FirstColumn + VisibleColumns < row.Cards.Count;
        Fade(row.LeftFade, row.HiddenLeft, animate);
        Fade(row.RightFade, row.HiddenRight, animate);
        UpdateLaneMask(row);
    }

    public void RefreshAllEdges()
    {
        foreach (var row in Rows) RefreshEdges(row, animate: false);
        RefreshBelow(animate: false);
    }

    private void Fade(Rectangle? fade, bool shown, bool animate)
    {
        if (fade is null) return;
        var target = shown ? 1d : 0d;
        var current = fade.Opacity;
        fade.BeginAnimation(UIElement.OpacityProperty, null);
        fade.Opacity = target;
        if (!animate || !MotionEnabled() || Math.Abs(current - target) < .01) return;
        fade.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
    }

    public bool TryGet(Button card, out (int Row, int Column) at) => _at.TryGetValue(card, out at);

    public int VisibleColumns
    {
        get
        {
            var host = HostWidth?.Invoke() ?? 0;
            var width = host > 0 ? host : EstimatedWidth;
            return Math.Max(2, (int)Math.Floor((width - Edge * 2 + Gap) / ItemPitch));
        }
    }

    // Moves what has to move so that the card at (row, column) shows.
    public void ScrollTo(int row, int column, bool animate)
    {
        if (row < 0 || row >= Rows.Count) return;
        var firstRow = FirstRow;
        if (row < firstRow) firstRow = row;
        else if (row > firstRow + RowsShown - 1) firstRow = row - (RowsShown - 1);
        firstRow = Math.Clamp(firstRow, 0, Math.Max(0, Rows.Count - RowsShown));
        var view = Rows[row];
        var visible = VisibleColumns;
        var count = view.Cards.Count;
        var firstColumn = view.FirstColumn;
        if (column >= firstColumn + visible - 1) firstColumn = column - visible + 2;
        if (column < firstColumn + 1) firstColumn = column - 1;
        firstColumn = Math.Clamp(firstColumn, 0, Math.Max(0, count - visible));

        var moved = false;
        if (firstRow != FirstRow)
        {
            FirstRow = firstRow;
            Slide(PageShift, TranslateTransform.YProperty, -firstRow * Pitch, 300, animate);
            moved = true;
        }
        if (firstColumn != view.FirstColumn)
        {
            view.FirstColumn = firstColumn;
            Slide(view.Shift, TranslateTransform.XProperty, -firstColumn * ItemPitch, 220, animate);
            moved = true;
        }
        RefreshEdges(view, animate);
        RefreshBelow(animate);
        if (moved && animate && MotionEnabled()) Follow?.Invoke(340);
    }

    private void Slide(TranslateTransform transform, DependencyProperty property, double target, int milliseconds, bool animate)
    {
        var current = (double)transform.GetValue(property);
        transform.BeginAnimation(property, null);
        transform.SetValue(property, target);
        if (!animate || !MotionEnabled() || Math.Abs(current - target) < .5) return;
        transform.BeginAnimation(property, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(milliseconds))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
    }

    // Puts the focus on the neighbour of a card: left or right in its row, up or down in the same place on screen of the next row.
    public ConsoleCardMove Move(Button card, ControllerAction action)
    {
        if (!_at.TryGetValue(card, out var at)) return ConsoleCardMove.None;
        var view = Rows[at.Row];
        switch (action)
        {
            case ControllerAction.Left or ControllerAction.Right:
            {
                var next = Math.Clamp(at.Column + (action == ControllerAction.Right ? 1 : -1), 0, view.Cards.Count - 1);
                if (next == at.Column) return ConsoleCardMove.None;
                view.Cards[next].Focus();
                return ConsoleCardMove.Moved;
            }
            case ControllerAction.Up when at.Row == 0:
                return ConsoleCardMove.UpOutOfTop;
            case ControllerAction.Up or ControllerAction.Down:
            {
                var nextRow = at.Row + (action == ControllerAction.Down ? 1 : -1);
                if (nextRow < 0 || nextRow >= Rows.Count) return ConsoleCardMove.None;
                var slot = at.Column - view.FirstColumn;
                var target = Rows[nextRow];
                target.Cards[Math.Clamp(target.FirstColumn + slot, 0, target.Cards.Count - 1)].Focus();
                return ConsoleCardMove.Moved;
            }
            default:
                return ConsoleCardMove.None;
        }
    }

    public Button? Find(string? tag) => tag is null ? null : _at.Keys.FirstOrDefault(card => Equals(card.Tag, tag));
}
