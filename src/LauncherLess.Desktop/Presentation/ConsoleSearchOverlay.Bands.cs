using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;

namespace LauncherLess.Desktop.Presentation;

// A row of matches of one kind (games, offers, settings) in the column beside the search.
internal sealed record ConsoleSearchBand(string Title, IReadOnlyList<ConsoleSearchHit> Hits);

// The searches listed under the field: the recent ones, or what the typed text may be completing. Removable ones (the recent
// searches) go away with Delete or the top face button.
internal sealed record ConsoleSearchSuggestions(string Title, string Icon, IReadOnlyList<string> Queries, bool Removable = false);

// The search with bands: the field, the suggested searches and the keyboard on the left; on the right the matches in
// bands, one under another like the bands of a game's page. Each band is a grid as wide as the column (its tiles as many to
// a row as fit), so every match is in sight; the pad moves over the grids as over one, and the column scrolls only when
// the bands are taller than it.
internal sealed partial class ConsoleSearchOverlay
{
    private const double SearchColumnWidth = 820, BandGap = 90, BandWidth = 760, BandViewportHeight = 846;
    private const double SuggestionHeight = 52, SuggestionGap = 12, SuggestionColumnGap = 12, SuggestionWidth = (SearchColumnWidth - 40 - SuggestionColumnGap) / 2, BandTileGap = 12, BandEdge = 10;
    public const double BandInnerWidth = BandWidth - BandEdge * 2;
    private const int MaxSuggestions = 4, SuggestionColumns = 2;

    private enum Zone { Keys, Suggestions, Bands }

    private sealed class BandView
    {
        public required FrameworkElement Section { get; init; }
        public required int Columns { get; init; }
        public required double Pitch { get; init; }
        public List<SearchTile> Tiles { get; } = [];
        public List<ConsoleSearchHit> Hits { get; } = [];
        public int Focus { get; set; }
        public int Rows => (Tiles.Count + Columns - 1) / Columns;
        public double Center(int index) => index % Columns * Pitch + Tiles[index].Width / 2;

        // The tile of a row nearest to a point across the band.
        public int Nearest(int row, double x)
        {
            var best = row * Columns;
            for (var index = best; index < Math.Min(Tiles.Count, (row + 1) * Columns); index++)
                if (Math.Abs(Center(index) - x) < Math.Abs(Center(best) - x)) best = index;
            return best;
        }
    }

    private Zone _zone = Zone.Keys;
    private readonly TextBlock _suggestHeading = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(20, 0, 0, 12) };
    private readonly WrapPanel _suggestList = new() { Orientation = Orientation.Horizontal };
    private readonly List<SearchTile> _suggestTiles = [];
    private readonly List<string> _suggestQueries = [];
    private readonly StackPanel _bandStack = new() { VerticalAlignment = VerticalAlignment.Top };
    private readonly TranslateTransform _bandScroll = new();
    private readonly TextBlock _bandNote = new() { FontSize = 19, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(BandEdge, 4, 0, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly List<BandView> _bands = [];
    private int _suggestion, _band;
    private bool _suggestRemovable, _couldForget;

    // The hints along the bottom change while a removable search has the focus.
    public event Action? PromptsChanged;

    public bool CanForget => Banded && _zone == Zone.Suggestions && _suggestRemovable && _suggestion >= 0 && _suggestion < _suggestQueries.Count;

    // The focused recent search is forgotten; the focus stays on the one that takes its place.
    public void ForgetFocused()
    {
        if (!CanForget) { Shake(); return; }
        var text = _suggestQueries[_suggestion];
        _options.Forget?.Invoke(text);
        SoundRequested?.Invoke(UiSound.Key);
        BuildSuggestions(_query.Trim(), animate: false);
        if (_suggestTiles.Count == 0) { _zone = Zone.Keys; _row = 0; }
        else _suggestion = Math.Min(_suggestion, _suggestTiles.Count - 1);
        ShowFocus();
    }
    private double _bandScrollTarget;

    private bool Banded => _options.FindBands is not null;

    // The suggested searches take the place of the matches under the field; the bands stand in a column on the right.
    private FrameworkElement BuildBandedLayout(StackPanel layout, TextBlock title, int keyboardIndex)
    {
        layout.Width = SearchColumnWidth;
        title.HorizontalAlignment = HorizontalAlignment.Left;
        title.Margin = new Thickness(20, 0, 0, 24);

        var suggestArea = new StackPanel { Height = MaxSuggestions / SuggestionColumns * (SuggestionHeight + SuggestionGap) + 42, Margin = new Thickness(0, 26, 0, 0) };
        _suggestHeading.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        suggestArea.Children.Add(_suggestHeading);
        _suggestList.Margin = new Thickness(20, 0, 20, 0);
        suggestArea.Children.Add(_suggestList);
        layout.Children.Insert(keyboardIndex, suggestArea);

        var viewport = new Grid { Height = BandViewportHeight, ClipToBounds = true, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 70 + 77, 0, 0) };
        _bandStack.RenderTransform = _bandScroll;
        viewport.Children.Add(_bandStack);
        _bandNote.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        viewport.Children.Add(_bandNote);
        viewport.MouseWheel += (_, e) => { e.Handled = true; ScrollBandsTo(_bandScrollTarget - e.Delta * .8); };

        var columns = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SearchColumnWidth) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(BandGap) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(BandWidth) });
        columns.Children.Add(layout);
        Grid.SetColumn(viewport, 2);
        columns.Children.Add(viewport);
        return columns;
    }

    // ---- what the query finds ----

    private void SearchBanded()
    {
        var query = _query.Trim();
        BuildSuggestions(query);
        BuildBands(query);
        if (_zone == Zone.Suggestions && _suggestTiles.Count == 0 || _zone == Zone.Bands && _bands.Count == 0) _zone = Zone.Keys;
        _suggestion = Math.Clamp(_suggestion, 0, Math.Max(0, _suggestTiles.Count - 1));
        _band = Math.Clamp(_band, 0, Math.Max(0, _bands.Count - 1));
        ShowFocus();
        if (_zone == Zone.Bands) Dispatcher.BeginInvoke(() => KeepBandInSight(animate: false), System.Windows.Threading.DispatcherPriority.Loaded);
        else ScrollBandsTo(0, animate: false);
    }

    private void BuildSuggestions(string query, bool animate = true)
    {
        _suggestList.Children.Clear();
        _suggestTiles.Clear();
        _suggestQueries.Clear();
        ConsoleSearchSuggestions? found = null;
        try { found = _options.Suggest?.Invoke(query); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException) { }
        var queries = (found?.Queries ?? []).Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Take(MaxSuggestions).ToArray();
        _suggestHeading.Text = found?.Title ?? "";
        _suggestRemovable = found?.Removable == true;
        _suggestHeading.Visibility = queries.Length > 0 ? Visibility.Visible : Visibility.Hidden;
        for (var index = 0; index < queries.Length; index++)
        {
            var text = queries[index];
            // (two to a row: the recent searches in a grid of two by two)
            var tile = new SearchTile(SuggestionWidth, SuggestionHeight, 1.03, _focusBrush)
                { Margin = new Thickness(0, 0, index % SuggestionColumns == 0 ? SuggestionColumnGap : 0, SuggestionGap) };
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 18, 0) };
            var icon = ControllerIcons.Create(found!.Icon, 20);
            icon.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
            icon.VerticalAlignment = VerticalAlignment.Center;
            icon.Margin = new Thickness(0, 0, 16, 0);
            row.Children.Add(icon);
            var label = new TextBlock { Text = text, FontSize = 20, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = SuggestionWidth - 80 };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            row.Children.Add(label);
            tile.Face.Child = row;
            AutomationProperties.SetName(tile, text);
            var position = index;
            tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; _zone = Zone.Suggestions; _suggestion = position; ShowFocus(); UseSuggestion(); };
            _suggestList.Children.Add(tile);
            _suggestTiles.Add(tile);
            _suggestQueries.Add(text);
            if (animate) Rise(tile, index * 25, 6, 180);
        }
    }

    private void BuildBands(string query)
    {
        var previous = _bands.Select(band => band.Focus).ToArray();
        _bandStack.Children.Clear();
        _bands.Clear();
        IReadOnlyList<ConsoleSearchBand> found = [];
        try { found = _options.FindBands!(query); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException) { }
        foreach (var band in found.Where(band => band.Hits.Count > 0))
        {
            var heading = new TextBlock { Text = band.Title, FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new Thickness(BandEdge, 0, 0, 2) };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            // (as many to a row as fit the column: the tiles of a band are all the same size)
            var tileWidth = band.Hits.Max(hit => hit.Width);
            var columns = Math.Max(1, (int)((BandInnerWidth + BandTileGap + .5) / (tileWidth + BandTileGap)));
            var grid = new WrapPanel { Orientation = Orientation.Horizontal, Width = BandInnerWidth, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(BandEdge, 12, 0, 0) };
            var section = new StackPanel { Margin = new Thickness(0, _bandStack.Children.Count == 0 ? 0 : 20, 0, 0), Children = { heading, grid } };
            var view = new BandView { Section = section, Columns = columns, Pitch = tileWidth + BandTileGap };
            var bandIndex = _bands.Count;
            for (var index = 0; index < band.Hits.Count; index++)
            {
                var hit = band.Hits[index];
                var lastColumn = index % columns == columns - 1;
                var lastRow = index / columns == (band.Hits.Count - 1) / columns;
                var tile = new SearchTile(hit.Width, hit.Height, 1.05, _focusBrush) { Margin = new Thickness(0, 0, lastColumn ? 0 : BandTileGap, lastRow ? 0 : BandTileGap) };
                tile.Face.Child = hit.Build();
                AutomationProperties.SetName(tile, hit.Title);
                var position = index;
                tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; _zone = Zone.Bands; _band = bandIndex; view.Focus = position; ShowFocus(); OpenBandHit(); };
                grid.Children.Add(tile);
                view.Tiles.Add(tile);
                view.Hits.Add(hit);
                Rise(tile, bandIndex * 60 + index * 20, 10, 220);
            }
            view.Focus = bandIndex < previous.Length ? Math.Min(previous[bandIndex], view.Tiles.Count - 1) : 0;
            _bandStack.Children.Add(section);
            _bands.Add(view);
        }
        _bandNote.Text = _bands.Count > 0 ? "" : query.Length == 0 ? _options.EmptyNote : _options.NoneNote;
        _bandNote.Visibility = _bandNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- choosing ----

    // A suggested search becomes the query and its matches are looked for at once.
    private void UseSuggestion()
    {
        if (_suggestion < 0 || _suggestion >= _suggestQueries.Count) return;
        var text = _suggestQueries[_suggestion];
        Pop(_suggestTiles[_suggestion]);
        SoundRequested?.Invoke(UiSound.Confirm);
        _query = "";
        _letters.Children.Clear();
        foreach (var character in text.Take(MaxLength)) AddLetter(character, _motion);
        UpdatePlaceholder();
        _later.Stop();
        _zone = Zone.Keys;
        Search();
    }

    private void OpenBandHit()
    {
        if (_band < 0 || _band >= _bands.Count) { Shake(); return; }
        var view = _bands[_band];
        if (view.Focus < 0 || view.Focus >= view.Hits.Count) { Shake(); return; }
        Pop(view.Tiles[view.Focus]);
        SoundRequested?.Invoke(UiSound.Confirm);
        if (_query.Trim().Length > 0) _options.Remember?.Invoke(_query.Trim());
        view.Hits[view.Focus].Open();
    }

    private void OpenFirstBandHit()
    {
        if (_query.Trim().Length == 0 || _bands.Count == 0) { Shake(); return; }
        _band = 0;
        _bands[0].Focus = 0;
        OpenBandHit();
    }

    private void ConfirmBanded()
    {
        switch (_zone)
        {
            case Zone.Suggestions: UseSuggestion(); break;
            case Zone.Bands: OpenBandHit(); break;
            default: Press(); break;
        }
    }

    // ---- moving ----

    // True when the move was the banded search's own; the rest moves over the keys as in the plain search.
    private bool MoveBanded(ControllerAction direction)
    {
        switch (_zone)
        {
            case Zone.Suggestions:
            {
                var count = _suggestTiles.Count;
                var column = _suggestion % SuggestionColumns;
                var lastRow = (count - 1) / SuggestionColumns;
                if (direction == ControllerAction.Up) { if (_suggestion < SuggestionColumns) return true; _suggestion -= SuggestionColumns; }
                else if (direction == ControllerAction.Down)
                {
                    if (_suggestion / SuggestionColumns < lastRow) _suggestion = Math.Min(_suggestion + SuggestionColumns, count - 1);
                    else { _zone = Zone.Keys; _row = 0; _column = column == 0 ? Math.Min(_column, 4) : Math.Max(_column, 5); }
                }
                else if (direction == ControllerAction.Right)
                {
                    if (column + 1 < SuggestionColumns && _suggestion + 1 < count) _suggestion++;
                    else if (!EnterBands()) return true;
                }
                else if (direction == ControllerAction.Left && column > 0) _suggestion--;
                else return true;
                Moved();
                return true;
            }
            case Zone.Bands:
                MoveInBands(direction);
                return true;
            default:
                if (direction == ControllerAction.Up && _row == 0 && _suggestTiles.Count > 0)
                {
                    _zone = Zone.Suggestions;
                    // (up from the numbers: the last row of the searches, on the side of the key left)
                    var lastStart = (_suggestTiles.Count - 1) / SuggestionColumns * SuggestionColumns;
                    _suggestion = Math.Min(lastStart + (_column * 2 >= _keys[0].Count ? 1 : 0), _suggestTiles.Count - 1);
                    Moved();
                    return true;
                }
                if (direction == ControllerAction.Right && _column == _keys[_row].Count - 1 && _bands.Count > 0)
                {
                    EnterBands();
                    Moved();
                    return true;
                }
                return false;
        }
    }

    private bool EnterBands()
    {
        if (_bands.Count == 0) return false;
        _zone = Zone.Bands;
        _band = Math.Clamp(_band, 0, _bands.Count - 1);
        KeepBandInSight(_motion);
        return true;
    }

    // Over the grids as over one: up and down go row by row and on into the band above or below, to the tile nearest across.
    private void MoveInBands(ControllerAction direction)
    {
        var view = _bands[_band];
        var row = view.Focus / view.Columns;
        var column = view.Focus % view.Columns;
        var x = view.Center(view.Focus);
        switch (direction)
        {
            case ControllerAction.Left when column == 0:
                _zone = Zone.Keys;
                break;
            case ControllerAction.Left: view.Focus--; break;
            case ControllerAction.Right when column + 1 < view.Columns && view.Focus + 1 < view.Tiles.Count: view.Focus++; break;
            case ControllerAction.Up when row > 0: view.Focus = view.Nearest(row - 1, x); break;
            case ControllerAction.Up when _band > 0:
                _band--;
                _bands[_band].Focus = _bands[_band].Nearest(_bands[_band].Rows - 1, x);
                break;
            case ControllerAction.Down when row + 1 < view.Rows: view.Focus = view.Nearest(row + 1, x); break;
            case ControllerAction.Down when _band + 1 < _bands.Count:
                _band++;
                _bands[_band].Focus = _bands[_band].Nearest(0, x);
                break;
            default: return;
        }
        Moved();
        if (_zone == Zone.Bands) KeepBandInSight(_motion);
    }

    // The band in use at the top of the column (as far as the column scrolls: with the bands in sight it stays still).
    private void KeepBandInSight(bool animate)
    {
        if (_band < 0 || _band >= _bands.Count) return;
        var view = _bands[_band];
        var top = view.Section.TranslatePoint(new Point(), _bandStack).Y - view.Section.Margin.Top;
        ScrollBandsTo(_band == 0 ? 0 : top, animate);
    }

    private void ScrollBandsTo(double offset, bool animate = true)
    {
        _bandStack.UpdateLayout();
        var most = Math.Max(0, _bandStack.ActualHeight - BandViewportHeight + 20);
        _bandScrollTarget = Math.Clamp(offset, 0, most);
        Slide(_bandScroll, TranslateTransform.YProperty, -_bandScrollTarget, animate && _motion);
    }

    private static void Slide(TranslateTransform transform, DependencyProperty property, double to, bool animate)
    {
        if (!animate) { transform.BeginAnimation(property, null); transform.SetValue(property, to); return; }
        transform.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(280)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void ShowBandedFocus()
    {
        if (CanForget != _couldForget) { _couldForget = CanForget; PromptsChanged?.Invoke(); }
        for (var index = 0; index < _suggestTiles.Count; index++) _suggestTiles[index].SetFocused(_zone == Zone.Suggestions && index == _suggestion, _motion);
        for (var band = 0; band < _bands.Count; band++)
            for (var index = 0; index < _bands[band].Tiles.Count; index++)
                _bands[band].Tiles[index].SetFocused(_zone == Zone.Bands && band == _band && index == _bands[band].Focus, _motion);
    }

    private IEnumerable<SearchTile> BandedTiles => _suggestTiles.Concat(_bands.SelectMany(band => band.Tiles));
}
