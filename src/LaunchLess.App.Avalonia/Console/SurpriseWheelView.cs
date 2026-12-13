using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Interactive open-arc spinning cover wheel for Console Mode ("Surprise me"), matching Windows
/// ControllerWindow.HomeSurprise + SurpriseWheelView: reusable cover slots orbiting along a wide arc,
/// top pointer triangle, Stopwatch-driven deceleration, tick audio per cover crossing center, and HLTB filters.
/// </summary>
public sealed class SurpriseWheelView : Border
{
    private sealed class Slot
    {
        public required Border Root { get; init; }
        public required Image Cover { get; init; }
        public required TextBlock Title { get; init; }
        public required Rectangle Dim { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required RotateTransform Rotate { get; init; }
        public required TranslateTransform Move { get; init; }
        public int Index = int.MinValue;
        public Game? Game;
    }

    private readonly SurpriseWheelGeometry _geometry;
    private readonly Canvas _wheelCanvas;
    private readonly List<Slot> _slots = [];
    private readonly global::Avalonia.Controls.Shapes.Path _pointer;
    private readonly TextBlock _selectedText;
    private readonly TextBlock _metaText;
    private readonly TextBlock _hltbText;
    private readonly Button _spinButton;
    private readonly Button _playButton;
    private readonly Button _detailsButton;
    private readonly WrapPanel _poolRow;
    private readonly WrapPanel _durationRow;
    private readonly DispatcherTimer _frameTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Stopwatch _clock = new();
    private readonly Random _random = new();
    private readonly Dictionary<long, GameHowLongToBeat> _hltbCache = [];

    private LibraryStore? _store;
    private IReadOnlyList<Game> _allGames = [];
    private IReadOnlyList<Game> _pool = [];
    private SurprisePoolKind _activePool = SurprisePoolKind.All;
    private SurpriseDurationBucket _activeDuration = SurpriseDurationBucket.Any;
    private SurpriseWheelSpin<Game>? _spin;
    private Game? _selectedGame;
    private long? _lastPickedId;
    private double _lastOffset;
    private bool _landing;
    private double _landedAt;
    private DateTime _lastTickSound = DateTime.MinValue;
    private CancellationTokenSource? _hltbCts;

    public event Action<Game>? PlayRequested;
    public event Action<Game>? DetailsRequested;
    public event Action? TickSoundRequested;

    public Game? SelectedGame => _selectedGame;

    public SurpriseWheelView()
    {
        Classes.Add("card");
        Padding = new Thickness(24, 18);

        _geometry = new SurpriseWheelGeometry(width: 960, coverHeight: 228, topInset: 18);
        _wheelCanvas = new Canvas
        {
            Width = _geometry.Width,
            Height = _geometry.Height,
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var slotCount = _geometry.VisibleEachSide * 2 + 3;
        for (var i = 0; i < slotCount; i++)
            _slots.Add(CreateSlot());

        _pointer = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M 0,0 L 34,0 L 17,22 Z"),
            Width = 34,
            Height = 22,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            ZIndex = 5000
        };
        _pointer[!global::Avalonia.Controls.Shapes.Shape.FillProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        Canvas.SetLeft(_pointer, _geometry.Width / 2 - 17);
        Canvas.SetTop(_pointer, Math.Max(0, _geometry.TopInset - 12));
        _wheelCanvas.Children.Add(_pointer);

        _selectedText = new TextBlock
        {
            FontSize = 26,
            FontWeight = FontWeight.Bold,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2
        };
        _metaText = new TextBlock
        {
            FontSize = 14,
            Opacity = 0.85,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        _hltbText = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        _hltbText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

        var captionHost = new StackPanel
        {
            Width = 520,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _selectedText, _metaText, _hltbText }
        };
        Canvas.SetLeft(captionHost, (_geometry.Width - 520) / 2);
        Canvas.SetTop(captionHost, _geometry.TextTop);
        _wheelCanvas.Children.Add(captionHost);

        _poolRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, ItemSpacing = 8, LineSpacing = 6 };
        _durationRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, ItemSpacing = 8, LineSpacing = 6 };
        RebuildFilterChips();

        _spinButton = new Button { Content = LocalizationService.TranslateKey("SurpriseSpinAgain"), Classes = { "accent" }, MinWidth = 148, Height = 42, Padding = new Thickness(18, 8) };
        _spinButton.Click += (_, _) => StartSpin();
        _playButton = new Button { Content = LocalizationService.TranslateKey("UiPlay"), MinWidth = 140, Height = 42, Padding = new Thickness(18, 8), IsEnabled = false };
        _playButton.Click += (_, _) => { if (_selectedGame is { } g) PlayRequested?.Invoke(g); };
        _detailsButton = new Button { Content = LocalizationService.TranslateKey("SurpriseOpenDetails"), MinWidth = 156, Height = 42, Padding = new Thickness(16, 8), IsEnabled = false };
        _detailsButton.Click += (_, _) => { if (_selectedGame is { } g) DetailsRequested?.Invoke(g); };

        Child = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = LocalizationService.TranslateKey("SurprisePageTitle"),
                    FontSize = 26,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                },
                _poolRow,
                _durationRow,
                new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    MaxWidth = _geometry.Width,
                    Child = _wheelCanvas
                },
                new WrapPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    ItemSpacing = 12,
                    LineSpacing = 8,
                    Children = { _spinButton, _playButton, _detailsButton }
                }
            }
        };

        _frameTimer.Tick += (_, _) => OnAnimationFrame();
        DetachedFromVisualTree += (_, _) => StopAnimation();
    }

    private Slot CreateSlot()
    {
        var scale = new ScaleTransform(1, 1);
        var rotate = new RotateTransform(0);
        var move = new TranslateTransform();
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(rotate);
        group.Children.Add(move);

        var title = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10)
        };
        var cover = new Image { Stretch = Stretch.UniformToFill };
        var dim = new Rectangle { Fill = Brushes.Black, Opacity = 0, IsHitTestVisible = false };

        var face = new Grid();
        face.Children.Add(title);
        face.Children.Add(cover);
        face.Children.Add(dim);

        var root = new Border
        {
            Width = _geometry.CoverWidth,
            Height = _geometry.CoverHeight,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            BorderThickness = new Thickness(0),
            IsVisible = false,
            IsHitTestVisible = false,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = group,
            Child = face
        };
        root[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
        root[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        title[!TextBlock.ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();
        _wheelCanvas.Children.Add(root);

        return new Slot
        {
            Root = root,
            Cover = cover,
            Title = title,
            Dim = dim,
            Scale = scale,
            Rotate = rotate,
            Move = move
        };
    }

    public void AttachStore(LibraryStore store)
    {
        _store = store;
        _ = LoadCachedHltbAsync();
    }

    public void SetPool(IReadOnlyList<Game> games)
    {
        _allGames = games ?? [];
        ApplyFilter(showResting: true);
        if (_store is not null) _ = LoadCachedHltbAsync();
    }

    public void StartSpin(Game? preset = null)
    {
        if (_pool.Count == 0)
        {
            ApplyFilter(showResting: true);
            if (_pool.Count == 0) return;
        }

        // If already spinning, skip to fast settle like Windows.
        if (_frameTimer.IsEnabled && _spin is not null && !_landing)
        {
            _spin.Skip(_clock.Elapsed.TotalSeconds);
            return;
        }

        var eligible = _pool.Count > 1 && _lastPickedId is { } prev
            ? _pool.Where(g => g.Id != prev).ToArray()
            : _pool;
        var winner = preset is null ? null : _pool.FirstOrDefault(game => game.Id == preset.Id);
        winner ??= eligible[_random.Next(eligible.Count)];
        _lastPickedId = winner.Id;

        _spin = SurpriseWheelSpin<Game>.Create(_pool, winner, _random, _geometry.VisibleEachSide, travel: 30, seconds: 3.2);
        _lastOffset = _spin.StartOffset;
        _landing = false;
        _spinButton.IsEnabled = true;
        _playButton.IsEnabled = false;
        _detailsButton.IsEnabled = false;

        // Warm all unique covers in this spin reel from local cache off the UI thread for jitter-free spinning.
        var reelBatch = _spin.Reel
            .DistinctBy(g => g.Id)
            .Select(g => (AvaloniaArtworkCache.GetCoverCandidates(g), AvaloniaArtworkCache.ConsoleCoverDecodeWidth, false))
            .Where(item => item.Item1.Count > 0)
            .ToArray();
        if (reelBatch.Length > 0)
            _ = AvaloniaArtworkCache.PreloadBatchAsync(reelBatch, allowNetwork: false, priority: ArtworkLoadPriority.Normal);

        ResetSlotIndices();
        _clock.Restart();
        Draw(_spin.StartOffset, highlight: 0, spinning: true);
        _frameTimer.Start();
    }

    private void OnAnimationFrame()
    {
        if (_spin is null)
        {
            StopAnimation();
            return;
        }

        var elapsed = _clock.Elapsed.TotalSeconds;
        if (!_landing)
        {
            var offset = _spin.OffsetAt(elapsed);
            var crossed = (int)Math.Floor(offset + 0.5) - (int)Math.Floor(_lastOffset + 0.5);
            if (crossed > 0 && (DateTime.UtcNow - _lastTickSound).TotalMilliseconds >= 38)
            {
                _lastTickSound = DateTime.UtcNow;
                TickSoundRequested?.Invoke();
            }
            _lastOffset = offset;

            if (elapsed >= _spin.Duration)
            {
                _landing = true;
                _landedAt = elapsed;
                Draw(_spin.WinnerIndex, highlight: 0.4, spinning: false);
                var winner = _spin.Reel[_spin.WinnerIndex];
                _selectedGame = winner;
                UpdateCaption(winner, settled: true);
                _playButton.IsEnabled = true;
                _detailsButton.IsEnabled = true;
                return;
            }

            Draw(offset, highlight: 0, spinning: true);
            return;
        }

        var settleT = Math.Clamp((elapsed - _landedAt) / 0.32, 0, 1);
        Draw(_spin.WinnerIndex, highlight: settleT, spinning: false);
        if (settleT >= 1)
            StopAnimation();
    }

    private void Draw(double offset, double highlight, bool spinning)
    {
        if (_spin is null || _spin.Reel.Count == 0) return;

        var centerIdx = (int)Math.Floor(offset + 0.5);
        var half = _geometry.VisibleEachSide + 1;
        var first = Math.Max(0, centerIdx - half);
        var last = Math.Min(_spin.Reel.Count - 1, centerIdx + half);

        var slotCount = _slots.Count;
        Span<bool> usedSlots = stackalloc bool[slotCount];
        for (var i = first; i <= last; i++)
        {
            // Modulo slot assignment keeps every still-visible tile on the same visual slot while spinning,
            // so only the single newly entering tile rebinds its cover image instead of all slots every step.
            var slotIdx = i % slotCount;
            if (usedSlots[slotIdx]) continue;
            usedSlots[slotIdx] = true;

            var slot = _slots[slotIdx];
            var game = _spin.Reel[i];
            if (slot.Index != i || !ReferenceEquals(slot.Game, game))
            {
                slot.Index = i;
                slot.Game = game;
                slot.Title.Text = game.Title;
                var candidates = AvaloniaArtworkCache.GetCoverCandidates(game);
                if (candidates.Count > 0
                    && AvaloniaArtworkCache.TryGetCachedBitmap(candidates, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, out var warm)
                    && warm is not null)
                {
                    AvaloniaArtworkCache.CancelImageLoad(slot.Cover);
                    slot.Cover.Source = warm;
                    slot.Title.IsVisible = false;
                }
                else
                {
                    slot.Title.IsVisible = true;
                    slot.Cover.Source = null;
                    if (candidates.Count > 0)
                    {
                        var capturedSlot = slot;
                        AvaloniaArtworkCache.LoadIntoImage(slot.Cover, candidates, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, loaded =>
                        {
                            if (ReferenceEquals(capturedSlot.Game, game))
                                capturedSlot.Title.IsVisible = !loaded;
                        }, priority: ArtworkLoadPriority.High);
                    }
                }
            }

            var rel = i - offset;
            var p = _geometry.Place(rel);
            slot.Root.IsVisible = p.Visible;
            if (!p.Visible) continue;

            var isCenter = i == centerIdx;
            var boost = isCenter ? 1.0 + 0.08 * highlight : 1.0;
            slot.Scale.ScaleX = p.Scale * boost;
            slot.Scale.ScaleY = p.Scale * boost;
            slot.Rotate.Angle = p.AngleDegrees;
            slot.Move.X = p.X - _geometry.CoverWidth / 2;
            slot.Move.Y = p.Y - _geometry.CoverHeight / 2;
            slot.Root.Opacity = p.Opacity;
            slot.Dim.Opacity = isCenter ? 0 : p.Dim;
            slot.Root.ZIndex = isCenter ? p.ZIndex + 100 : p.ZIndex;
            slot.Root.BorderThickness = isCenter && highlight > 0.2 ? new Thickness(2.5) : new Thickness(0);
        }

        for (var s = 0; s < slotCount; s++)
        {
            if (!usedSlots[s])
                _slots[s].Root.IsVisible = false;
        }

        var clampedCenter = Math.Clamp(centerIdx, 0, _spin.Reel.Count - 1);
        var centerGame = _spin.Reel[clampedCenter];
        if (!ReferenceEquals(_selectedGame, centerGame))
        {
            _selectedGame = centerGame;
            UpdateCaption(centerGame, settled: !spinning);
        }
    }

    private void UpdateCaption(Game game, bool settled)
    {
        _selectedText.Text = game.Title;
        var source = !string.IsNullOrWhiteSpace(game.SourcesLabel) ? game.SourcesLabel : game.Platform;
        _metaText.Text = game.PlaytimeSeconds > 0
            ? $"{source} · {game.PlaytimeLabel}"
            : $"{source} · Unplayed";

        if (_hltbCache.TryGetValue(game.Id, out var hltb) && hltb.HasAnyEstimate)
        {
            var parts = new List<string>();
            if (hltb.MainStoryMinutes is > 0) parts.Add($"Main {hltb.MainStoryLabel}");
            if (hltb.MainExtraMinutes is > 0) parts.Add($"Main+Extra {hltb.MainExtraLabel}");
            _hltbText.Text = string.Join(" · ", parts);
        }
        else
        {
            _hltbText.Text = settled ? "" : "";
        }
    }

    private void RebuildFilterChips()
    {
        _poolRow.Children.Clear();
        foreach (var pool in new[] { SurprisePoolKind.Installed, SurprisePoolKind.NotPlayed, SurprisePoolKind.All })
        {
            var captured = pool;
            var btn = new Button
            {
                Content = SurpriseSelectionService.PoolLabel(pool),
                Padding = new Thickness(14, 6),
                FontSize = 13
            };
            if (_activePool == pool) btn.Classes.Add("accent");
            btn.Click += (_, _) =>
            {
                _activePool = captured;
                RebuildFilterChips();
                ApplyFilter(showResting: true);
            };
            _poolRow.Children.Add(btn);
        }

        _durationRow.Children.Clear();
        foreach (var bucket in new[] { SurpriseDurationBucket.Any, SurpriseDurationBucket.Short, SurpriseDurationBucket.Medium, SurpriseDurationBucket.Long })
        {
            var captured = bucket;
            var btn = new Button
            {
                Content = SurpriseSelectionService.DurationBucketLabel(bucket),
                Padding = new Thickness(12, 5),
                FontSize = 12
            };
            if (_activeDuration == bucket) btn.Classes.Add("accent");
            btn.Click += (_, _) =>
            {
                _activeDuration = captured;
                RebuildFilterChips();
                ApplyFilter(showResting: true);
            };
            _durationRow.Children.Add(btn);
        }
    }

    private void ApplyFilter(bool showResting)
    {
        StopAnimation();
        var visible = _allGames.Where(g => !g.IsHidden).ToArray();
        IEnumerable<Game> seq = _activePool switch
        {
            SurprisePoolKind.Installed => visible.Where(g => g.IsInstalled),
            SurprisePoolKind.NotPlayed => visible.Where(g => g.PlaytimeSeconds <= 0),
            _ => visible
        };

        if (_activeDuration != SurpriseDurationBucket.Any)
        {
            seq = seq.Where(g =>
            {
                if (!_hltbCache.TryGetValue(g.Id, out var h) || h.MainStoryMinutes is not { } mins || mins <= 0)
                    return false;
                var hours = mins / 60.0;
                return _activeDuration switch
                {
                    SurpriseDurationBucket.Short => hours <= 5,
                    SurpriseDurationBucket.Medium => hours > 5 && hours <= 15,
                    SurpriseDurationBucket.Long => hours > 15 && hours <= 40,
                    _ => true
                };
            });
        }

        _pool = seq.ToArray();
        if (_pool.Count == 0 && _activePool != SurprisePoolKind.All && _activeDuration == SurpriseDurationBucket.Any)
            _pool = visible;

        _spinButton.IsEnabled = _pool.Count > 0;
        if (_pool.Count == 0)
        {
            foreach (var slot in _slots) slot.Root.IsVisible = false;
            _selectedGame = null;
            _selectedText.Text = "No games match this filter";
            _metaText.Text = "Try another pool or duration filter.";
            _hltbText.Text = "";
            _playButton.IsEnabled = false;
            _detailsButton.IsEnabled = false;
            return;
        }

        if (showResting)
        {
            var center = _pool[0];
            _selectedGame = center;
            _spin = SurpriseWheelSpin<Game>.CreateResting(_pool, center, _random, _geometry.VisibleEachSide);
            _lastOffset = _spin.WinnerIndex;
            _landing = false;
            ResetSlotIndices();
            Draw(_spin.WinnerIndex, highlight: 1, spinning: false);
            UpdateCaption(center, settled: true);
            _playButton.IsEnabled = true;
            _detailsButton.IsEnabled = true;
        }
    }

    private void ResetSlotIndices()
    {
        foreach (var slot in _slots)
        {
            slot.Index = int.MinValue;
            slot.Game = null;
        }
    }

    private void StopAnimation()
    {
        _frameTimer.Stop();
        _clock.Stop();
    }

    private async Task LoadCachedHltbAsync()
    {
        if (_store is null || _allGames.Count == 0) return;
        _hltbCts?.Cancel();
        _hltbCts?.Dispose();
        _hltbCts = new CancellationTokenSource();
        var ct = _hltbCts.Token;
        try
        {
            var ids = _allGames.Select(g => g.Id).ToArray();
            var map = await _store.GetHowLongToBeatMapAsync(ids, ct).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested) return;
                _hltbCache.Clear();
                foreach (var kv in map) _hltbCache[kv.Key] = kv.Value;
                if (_selectedGame is { } g && !_frameTimer.IsEnabled)
                    UpdateCaption(g, settled: true);
            });
        }
        catch { }
    }
}
