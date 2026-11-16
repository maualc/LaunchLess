using LauncherLess.Desktop.Models;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

/// <summary>
/// The "Surprise me" wheel: the covers of the games on an open arc that turns like a wheel and stops on the winner, with a mark at the
/// top. A fixed set of covers is reused as the reel goes by (nothing is created per game), each is only moved, tilted and faded once per
/// frame, and the frames follow the clock rather than a counter, so a slow frame never makes the spin last longer.
/// </summary>
internal sealed class SurpriseWheelView : Canvas
{
    private sealed class Slot
    {
        public required Border Root { get; init; }
        public required CenteredCoverImage Cover { get; init; }
        public required TextBlock Title { get; init; }
        public required System.Windows.Shapes.Rectangle Dim { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required RotateTransform Rotate { get; init; }
        public required TranslateTransform Move { get; init; }
        public int Index = int.MinValue;
        public Game? Game;
    }

    private readonly SurpriseWheelGeometry _geometry;
    private readonly Func<Game, ImageSource?> _artwork;
    private readonly List<Slot> _slots = [];
    private readonly Stopwatch _clock = new();
    private readonly System.Windows.Shapes.Path _pointer;
    private SurpriseWheelSpin<Game>? _spin;
    private Action? _landed;
    private double _lastOffset;
    private bool _rendering, _landing;
    private double _landedAt;
    private TimeSpan _lastRender = TimeSpan.MinValue;
    private DateTime _lastClick = DateTime.MinValue;

    public SurpriseWheelView(SurpriseWheelGeometry geometry, Func<Game, ImageSource?> artwork)
    {
        _geometry = geometry;
        _artwork = artwork;
        Width = geometry.Width;
        Height = geometry.Height;
        ClipToBounds = true;
        IsHitTestVisible = false;
        AutomationProperties.SetName(this, Services.LocalizationService.TranslateKey("SurpriseWheelName"));
        var count = geometry.VisibleEachSide * 2 + 3;
        for (var index = 0; index < count; index++) _slots.Add(CreateSlot());
        _pointer = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M -20,0 L 20,0 L 0,26 Z"), Width = 40, Height = 26, Stretch = Stretch.Fill, IsHitTestVisible = false
        };
        _pointer.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
        SetZIndex(_pointer, 5000);
        SetLeft(_pointer, geometry.Width / 2 - 20);
        SetTop(_pointer, Math.Max(0, geometry.TopInset - 14));
        Children.Add(_pointer);
        Unloaded += (_, _) => StopRendering();
    }

    /// <summary>Raised once for every cover that goes by the top of the arc while the wheel turns (the click).</summary>
    public event Action<int>? CoversCrossed;

    /// <summary>Raised when another cover is at the top of the arc.</summary>
    public event Action<Game>? CenterChanged;

    public bool IsSpinning => _spin is not null && _rendering && !_landing;
    public Game? Center { get; private set; }

    private Slot CreateSlot()
    {
        var scale = new ScaleTransform(1, 1);
        var rotate = new RotateTransform(0);
        var move = new TranslateTransform();
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(rotate);
        group.Children.Add(move);
        var cover = new CenteredCoverImage();
        var title = new TextBlock
        {
            FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10)
        };
        var dim = new System.Windows.Shapes.Rectangle { Fill = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
        var face = new Grid();
        face.Children.Add(title);
        face.Children.Add(cover);
        face.Children.Add(dim);
        var root = new Border
        {
            Width = _geometry.CoverWidth, Height = _geometry.CoverHeight, CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = face,
            RenderTransform = group, RenderTransformOrigin = new Point(.5, .5), Visibility = Visibility.Collapsed,
            BorderThickness = new Thickness(0), IsHitTestVisible = false
        };
        root.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        Children.Add(root);
        return new Slot { Root = root, Cover = cover, Title = title, Dim = dim, Scale = scale, Rotate = rotate, Move = move };
    }

    /// <summary>Shows the wheel at rest with a game at the top, and the others around it.</summary>
    public void ShowResting(IReadOnlyList<Game> candidates, Game center, Random random)
    {
        StopRendering();
        _spin = SurpriseWheelSpin<Game>.CreateResting(candidates, center, random, _geometry.VisibleEachSide);
        _lastOffset = _spin.WinnerIndex;
        _landing = false;
        Draw(_spin.WinnerIndex, highlight: 1, spinning: false);
    }

    /// <summary>Turns the wheel; <paramref name="landed"/> runs once, when the winner has settled at the top.</summary>
    public void Spin(SurpriseWheelSpin<Game> spin, Action landed)
    {
        StopRendering();
        _spin = spin;
        _landed = landed;
        _landing = false;
        _lastOffset = spin.StartOffset;
        // the covers that will be seen first and last are prepared before the wheel starts, so it never shows empty cards
        Draw(spin.StartOffset, highlight: 0, spinning: true);
        foreach (var slot in _slots) slot.Root.CacheMode = new BitmapCache(1);
        _clock.Restart();
        _rendering = true;
        _lastRender = TimeSpan.MinValue;
        CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>Makes a spin in progress settle on its winner at once (but smoothly).</summary>
    public void Skip() => _spin?.Skip(_clock.Elapsed.TotalSeconds);

    public void Cancel()
    {
        StopRendering();
        _landed = null;
    }

    private void StopRendering()
    {
        if (_rendering) CompositionTarget.Rendering -= OnRendering;
        _rendering = false;
        _clock.Stop();
        foreach (var slot in _slots) slot.Root.CacheMode = null;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs rendering || rendering.RenderingTime == _lastRender || _spin is null) return;
        _lastRender = rendering.RenderingTime;
        var now = _clock.Elapsed.TotalSeconds;
        var offset = _spin.OffsetAt(now);
        var finished = _spin.IsFinished(now);
        if (!_landing)
        {
            var crossed = SurpriseWheelSpin<Game>.CrossedCovers(_lastOffset, offset);
            _lastOffset = offset;
            if (crossed > 0 && !finished && (DateTime.UtcNow - _lastClick).TotalMilliseconds >= 45)
            {
                _lastClick = DateTime.UtcNow;
                CoversCrossed?.Invoke(crossed);
            }
            if (finished)
            {
                _landing = true;
                _landedAt = now;
                foreach (var slot in _slots) slot.Root.CacheMode = null;   // sharp text and edges once it has stopped
                _landed?.Invoke();
            }
        }
        var highlight = _landing ? Math.Clamp((now - _landedAt) / .24, 0, 1) : 0;
        Draw(offset, EaseOut(highlight), spinning: !_landing);
        if (_landing && highlight >= 1) StopRendering();
    }

    private static double EaseOut(double value) => 1 - Math.Pow(1 - value, 3);

    // positions every cover for a reel offset; the cover at the top grows and gets its frame as `highlight` goes to 1
    private void Draw(double offset, double highlight, bool spinning)
    {
        if (_spin is null) return;
        var reel = _spin.Reel;
        var each = _geometry.VisibleEachSide;
        var first = (int)Math.Floor(offset) - each - 1;
        Game? top = null;
        for (var index = first; index < first + _slots.Count; index++)
        {
            var slot = _slots[((index % _slots.Count) + _slots.Count) % _slots.Count];
            if (index < 0 || index >= reel.Count) { slot.Root.Visibility = Visibility.Collapsed; slot.Index = int.MinValue; continue; }
            if (slot.Index != index)
            {
                slot.Index = index;
                Assign(slot, reel[index]);
            }
            var position = index - offset;
            var place = _geometry.Place(position);
            if (!place.Visible) { slot.Root.Visibility = Visibility.Collapsed; continue; }
            var atTop = Math.Abs(position) < .5;
            if (atTop) top = reel[index];
            var grow = atTop ? 1 + .12 * highlight * (1 - Math.Min(1, Math.Abs(position) * 2)) : 1;
            slot.Root.Visibility = Visibility.Visible;
            slot.Move.X = place.X - _geometry.CoverWidth / 2;
            slot.Move.Y = place.Y - _geometry.CoverHeight / 2;
            slot.Rotate.Angle = place.AngleDegrees;
            slot.Scale.ScaleX = slot.Scale.ScaleY = place.Scale * grow;
            slot.Root.Opacity = place.Opacity;
            slot.Dim.Opacity = place.Dim * (atTop ? 1 - highlight : 1);
            SetZIndex(slot.Root, atTop && highlight > 0 ? 3000 : place.ZIndex);
            if (atTop && highlight > 0)
            {
                slot.Root.BorderThickness = new Thickness(4 * highlight);
                slot.Root.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            }
            else if (slot.Root.BorderThickness.Left != 0) slot.Root.BorderThickness = new Thickness(0);
        }
        if (top is not null && !ReferenceEquals(top, Center))
        {
            Center = top;
            CenterChanged?.Invoke(top);
        }
    }

    private void Assign(Slot slot, Game game)
    {
        slot.Game = game;
        var source = _artwork(game);
        slot.Cover.Source = source;
        slot.Cover.Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
        slot.Title.Text = source is null ? game.Title : "";
        if (source is System.Windows.Media.Imaging.BitmapImage { IsDownloading: true } downloading)
            downloading.DownloadCompleted += (_, _) => { slot.Cover.InvalidateVisual(); if (ReferenceEquals(slot.Game, game)) slot.Title.Text = ""; };
    }

    /// <summary>The artwork of the games around the top of the arc and around where the spin will stop, to have them ready.</summary>
    public IEnumerable<Game> GamesToPrepare(SurpriseWheelSpin<Game> spin)
    {
        var each = _geometry.VisibleEachSide;
        for (var index = 0; index <= each * 2 && index < spin.Reel.Count; index++) yield return spin.Reel[index];
        for (var index = Math.Max(0, spin.WinnerIndex - each); index <= spin.WinnerIndex + each && index < spin.Reel.Count; index++) yield return spin.Reel[index];
    }
}
